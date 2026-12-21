using System.Data;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Jobs;

public sealed partial class DurableJobQueue
{
    public async Task<DurableJobEnqueueResult> EnqueueManualPlaylistMaterializationAsync(
        PlaylistLinkRecord link, long generation, Guid? snapshotId = null, string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        if (!link.Enabled || link.ImportMode != PlaylistImportMode.Linked || link.TargetProtocol != "jellyfin")
        {
            // A one-time import whose first read of the source never finished has nothing frozen yet: trying again reads
            // the source, which needs its account, as the first import did.
            var firstRead = link.ImportMode == PlaylistImportMode.OneTime && link.ProviderAccountId.HasValue &&
                !await HasPublishedSnapshotAsync(link, cancellationToken);
            return await EnqueueAsync(CreateManualPlaylistMaterializationRequest(link, generation, snapshotId, correlationId, firstRead),
                cancellationToken);
        }
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var result = await EnqueueManualPlaylistMaterializationInExistingTransactionAsync(
            context, link, generation, snapshotId, correlationId, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<int> EnqueueJellyfinPlaylistConsentSyncsAsync(
        Guid ownerUserId, string? correlationId = null, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var candidates = await context.PlaylistLinks.AsNoTracking()
            .Where(link => link.OwnerUserId == ownerUserId && link.Enabled &&
                link.ImportMode == PlaylistImportMode.Linked && link.TargetProtocol == "jellyfin")
            .Select(link => new
            {
                Link = link,
                LastRunCode = context.PlaylistSyncRuns
                    .Where(run => run.PlaylistLinkId == link.Id && run.OwnerUserId == ownerUserId &&
                        run.State != PlaylistSyncState.Pending && run.State != PlaylistSyncState.Running &&
                        run.PlaylistSourceSnapshotId == context.PlaylistSourceSnapshots
                            .Where(snapshot => snapshot.PlaylistLinkId == link.Id &&
                                snapshot.OwnerUserId == ownerUserId && snapshot.PublishedAt.HasValue)
                            .OrderByDescending(snapshot => snapshot.SnapshotVersion)
                            .ThenByDescending(snapshot => snapshot.RetrievedAt)
                            .Select(snapshot => (Guid?)snapshot.Id).FirstOrDefault())
                    .OrderByDescending(run => run.Generation).ThenByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id).Select(run => run.ConflictCode).FirstOrDefault()
            }).ToArrayAsync(cancellationToken);
        var count = 0;
        foreach (var candidate in candidates)
        {
            if (candidate.LastRunCode?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Any(code => code.Equals("order", StringComparison.OrdinalIgnoreCase) ||
                        code.Equals("credential_expired", StringComparison.OrdinalIgnoreCase)) != true)
                continue;
            var result = await EnqueueManualPlaylistMaterializationInExistingTransactionAsync(
                context, candidate.Link, _clock.UtcNow.UtcTicks, null, correlationId, cancellationToken);
            if (result.Created) count++;
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return count;
    }

    private async Task<DurableJobEnqueueResult> EnqueueManualPlaylistMaterializationInExistingTransactionAsync(
        AllstarrDbContext context, PlaylistLinkRecord link, long generation, Guid? snapshotId,
        string? correlationId, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Playlist work requires the caller's transaction.");
        if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        var active = await context.Jobs.AsNoTracking().Where(item =>
            item.OwnerUserId == link.OwnerUserId && item.Type == "playlist.materialize" &&
            item.CancellationRequestedAt == null &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.Running ||
             item.State == DurableJobState.RetryScheduled)).ToArrayAsync(cancellationToken);
        foreach (var job in active)
        {
            try
            {
                if (JsonSerializer.Deserialize<PlaylistMaterializationJobPayload>(job.PayloadJson)?.PlaylistLinkId == link.Id)
                    return new(job.Id, false);
            }
            catch (JsonException) { }
        }
        return await EnqueueInExistingTransactionAsync(context,
            CreateManualPlaylistMaterializationRequest(link, generation, snapshotId, correlationId), cancellationToken);
    }

    private static readonly string[] PlaylistLinkWorkTypes =
        ["playlist.materialize", TrackRematchJobHandler.Type, "playlist.provider-source-update"];

    private sealed record PlaylistLinkWorkPayload(Guid? PlaylistLinkId);

    // Work queued for one playlist link means nothing once that link is removed. Waiting work ends as cancelled and running
    // work is asked to stop, as a cancellation from the dashboard does; the worker then closes it as cancelled.
    internal static async Task<int> CancelPlaylistLinkWorkInExistingTransactionAsync(
        AllstarrDbContext context, Guid ownerUserId, Guid playlistLinkId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Playlist work requires the caller's transaction.");
        var active = await context.Jobs.Where(item => item.OwnerUserId == ownerUserId &&
            PlaylistLinkWorkTypes.Contains(item.Type) && item.CancellationRequestedAt == null &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.Running ||
             item.State == DurableJobState.RetryScheduled)).ToArrayAsync(cancellationToken);
        var cancelled = 0;
        foreach (var job in active)
        {
            PlaylistLinkWorkPayload? payload;
            try { payload = JsonSerializer.Deserialize<PlaylistLinkWorkPayload>(job.PayloadJson); }
            catch (JsonException) { continue; }
            if (payload?.PlaylistLinkId != playlistLinkId) continue;
            job.CancellationRequestedAt = now;
            if (job.State is DurableJobState.Pending or DurableJobState.RetryScheduled)
            {
                job.State = DurableJobState.Cancelled;
                job.CompletedAt = now;
            }
            job.UpdatedAt = now;
            job.Revision++;
            cancelled++;
        }
        return cancelled;
    }

    private async Task<bool> HasPublishedSnapshotAsync(PlaylistLinkRecord link, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.PlaylistSourceSnapshots.AsNoTracking().AnyAsync(item => item.PlaylistLinkId == link.Id &&
            item.OwnerUserId == link.OwnerUserId && item.PublishedAt.HasValue, cancellationToken);
    }

    private static DurableJobEnqueueRequest<PlaylistMaterializationJobPayload> CreateManualPlaylistMaterializationRequest(
        PlaylistLinkRecord link, long generation, Guid? snapshotId, string? correlationId, bool readsSource = false)
    {
        var withAccount = link.ImportMode == PlaylistImportMode.Linked || readsSource;
        return new("playlist.materialize", $"manual:{link.Id:N}:generation:{generation}",
            new(link.Id, generation, snapshotId), link.OwnerUserId,
            ProviderAccountId: withAccount ? link.ProviderAccountId : null,
            Capability: withAccount ? "playlist" : null,
            CorrelationId: correlationId);
    }
}
