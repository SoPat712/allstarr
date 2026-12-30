using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

// The link was removed while its work was running.
public sealed class PlaylistLinkRemovedException() : InvalidOperationException("The playlist link was removed.");

public sealed record PlaylistMaterializationJobPayload(Guid PlaylistLinkId, long Generation, Guid? SourceSnapshotId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ArtworkOnly = false);

public sealed class PlaylistMaterializationJobHandler(
    IDbContextFactory<AllstarrDbContext> factory,
    IPlaylistOrchestrationService orchestration,
    IPlatformClock clock,
    IPlaylistTrackRetentionQueue? retention = null,
    allstarr.Core.Music.PersonalMixService? mixes = null) : IDurableJobHandler
{
    public string JobType => "playlist.materialize";

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        PlaylistMaterializationJobPayload? payload;
        try { payload = context.Claim.Payload.Deserialize<PlaylistMaterializationJobPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload == null || payload.Generation <= 0)
        {
            PlaylistSyncScheduledPayload? scheduled;
            try { scheduled = context.Claim.Payload.Deserialize<PlaylistSyncScheduledPayload>(); }
            catch (JsonException) { scheduled = null; }
            if (scheduled != null)
                payload = new PlaylistMaterializationJobPayload(
                    scheduled.PlaylistLinkId,
                    scheduled.ScheduledFor.UtcTicks);
        }
        if (payload == null || payload.PlaylistLinkId == Guid.Empty || payload.Generation <= 0 ||
            !context.Claim.OwnerUserId.HasValue)
            return DurableJobCompletion.Failure("playlist_payload_invalid", "The playlist materialization payload is invalid.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == payload.PlaylistLinkId &&
            item.OwnerUserId == context.Claim.OwnerUserId, cancellationToken);
        // Work for a link that was removed ends quietly: there is nothing left to match or write.
        if (link == null) return DurableJobCompletion.Cancelled();
        if (context.Claim.ProviderAccountId.HasValue && link.ProviderAccountId != context.Claim.ProviderAccountId)
            return DurableJobCompletion.Failure("playlist_link_unavailable", "The playlist link is unavailable.");
        if (link.ProviderAccountId.HasValue && !context.Claim.ProviderAccountId.HasValue &&
            (link.ImportMode != PlaylistImportMode.OneTime ||
             !await db.PlaylistSourceSnapshots.AnyAsync(item => item.PlaylistLinkId == link.Id &&
                 item.OwnerUserId == link.OwnerUserId && item.PublishedAt.HasValue, cancellationToken)))
            return DurableJobCompletion.Failure("playlist_payload_invalid", "A source account is required before the playlist snapshot is imported.");
        if (!link.Enabled) return DurableJobCompletion.Success();
        var playlistName = await db.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id)
            .OrderByDescending(item => item.SnapshotVersion)
            .Select(item => item.Name)
            .FirstOrDefaultAsync(cancellationToken) ?? link.SourcePlaylistId;
        var started = Stopwatch.GetTimestamp();
        await context.ReportProgressAsync(
            new("playlist.prepare", "Preparing playlist synchronization.",
                Provider: link.SourceProviderId, Playlist: playlistName), cancellationToken);
        var protocol = link.TargetProtocol == "jellyfin" ? ProtocolKind.Jellyfin : ProtocolKind.Subsonic;
        var backendType = protocol.ToString().ToLowerInvariant();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == link.OwnerUserId &&
            item.Enabled && item.BackendType == backendType &&
            item.BackendInstanceId == link.TargetBackendInstanceId, cancellationToken);
        if (user == null) return DurableJobCompletion.Failure("playlist_backend_identity_unavailable", "The target backend identity is unavailable.");
        var execution = new ProtocolExecutionContext(protocol, link.TargetBackendInstanceId, user.BackendPrincipalId,
            new AllstarrPrincipal(link.OwnerUserId, user.BackendType,
                user.BackendInstanceId, user.BackendPrincipalId, user.DisplayName, user.IsAdmin),
            context.Claim.CorrelationId, clock.UtcNow.AddMinutes(10), cancellationToken);
        try
        {
            if (payload.ArtworkOnly)
                return await orchestration.RepairSpotifyArtworkAsync(execution, link.Id, cancellationToken);
            await context.ReportProgressAsync(
                new("playlist.match", "Matching and materializing playlist tracks.",
                    Provider: link.SourceProviderId, Playlist: playlistName), cancellationToken);
            var result = await orchestration.RunAsync(execution,
                new PlaylistOrchestrationRequest(link.Id, payload.Generation, payload.SourceSnapshotId,
                    context.Claim.JobId, link.ScheduleId,
                    async (completed, total, track, token) =>
                    {
                        await context.ReportProgressAsync(
                            new("playlist.match", $"Matched {track}.", completed, total,
                                link.SourceProviderId, playlistName, track,
                                ThroughputPerSecond: completed / Math.Max(
                                    Stopwatch.GetElapsedTime(started).TotalSeconds, .001)),
                            token);
                    }), cancellationToken);
            var completed = result.Plan?.Entries.Count;
            var retry = result.State is PlaylistSyncState.Failed or PlaylistSyncState.Conflicted;
            // The sync doesn't wait for pictures.
            if (!retry && mixes != null && allstarr.Core.Music.PersonalMixService.IsExternalLink(link))
                _ = mixes.WarmFeedCoverAsync(link.OwnerUserId, link.Id);
            if (!retry && result.Plan != null && retention != null)
            {
                var queued = await retention.EnqueueAsync(
                    link, result.Plan, context.Claim.CorrelationId, cancellationToken);
                if (queued > 0)
                    await context.ReportProgressAsync(new(
                        "playlist.retain",
                        $"Queued {queued} downloadable playlist tracks for permanent storage.",
                        Completed: 0,
                        Total: queued,
                        Provider: link.SourceProviderId,
                        Playlist: playlistName), cancellationToken);
            }
            await context.ReportProgressAsync(
                new(retry ? "playlist.retry" : "playlist.complete",
                    retry ? "Playlist synchronization requires retry." : "Playlist synchronization completed.",
                    completed, completed, link.TargetProtocol, playlistName,
                    ThroughputPerSecond: completed / Math.Max(
                        Stopwatch.GetElapsedTime(started).TotalSeconds, .001)), cancellationToken);
            return retry
                ? DurableJobCompletion.Retry(result.ErrorCode ?? "playlist_materialization_failed", result.ErrorCode == allstarr.Core.Configuration.BackendAccessMissingException.Code ? allstarr.Core.Configuration.BackendAccessMissingException.MessageText : "Playlist materialization did not complete.")
                : DurableJobCompletion.Success();
        }
        catch (PlaylistLinkRemovedException)
        {
            return DurableJobCompletion.Cancelled();
        }
        catch (PlaylistSourceEmptyException exception)
        {
            return DurableJobCompletion.Failure(PlaylistSourceEmptyException.Code, exception.Message);
        }
        catch (PlaylistSourceUnavailableException exception)
        {
            if (payload.ArtworkOnly)
                return DurableJobCompletion.Retry(exception.Code, exception.Message, exception.Error?.RetryAfter ?? TimeSpan.FromMinutes(2));
            if (exception.Error is { Code: ProviderError.LastFmProRequiredCode } refused)
                return DurableJobCompletion.Failure(refused.Code, refused.SafeMessage);
            if (link.SourceProviderId == "listenbrainz" && exception.Error is { } error)
                return error.Kind is ProviderErrorKind.AccountNeedsReauthentication or ProviderErrorKind.AccountNeedsConfiguration or ProviderErrorKind.Forbidden
                    ? DurableJobCompletion.Failure(error.Code, error.SafeMessage)
                    : DurableJobCompletion.Retry(error.Code, error.SafeMessage, error.RetryAfter);
            return DurableJobCompletion.Retry(exception.Code, exception.Message, exception.Error?.RetryAfter);
        }
    }
}
