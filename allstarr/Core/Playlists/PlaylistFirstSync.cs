using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public static class PlaylistFirstSyncStates
{
    public const string Running = "running";
    public const string Queued = "queued";
    public const string Failed = "failed";
    public const string NotSynced = "notSynced";
}

// What the dashboard can say about a link whose first snapshot is not published yet. Its counts are unknown, not zero.
public sealed record PlaylistFirstSyncStatus(string? Name, string State, DateTimeOffset? ScheduledAt,
    DateTimeOffset? StartedAt, string? FailureCode, DateTimeOffset? FailedAt);

internal static class PlaylistFirstSync
{
    // A link has no name of its own until its first snapshot is published. The name known when the link is made (the
    // version 2 name on upgrade, or the name the dashboard showed) is kept beside the link's other markers until then.
    private const string NameKind = "playlist-link-name";
    private const int MaximumNameLength = 300;

    public static ExternalMetadataSnapshotRecord? NameMarker(PlaylistLinkRecord link, string? name,
        string backendPrincipalId, string correlationId, DateTimeOffset now)
    {
        var value = name?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > MaximumNameLength) value = value[..MaximumNameLength];
        var payload = JsonSerializer.Serialize(new { name = value });
        return new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = link.OwnerUserId,
            Protocol = link.TargetProtocol,
            BackendInstanceId = link.TargetBackendInstanceId,
            BackendPrincipalId = backendPrincipalId,
            ProviderId = "allstarr",
            ResourceKind = NameKind,
            ExternalIdHash = PlaylistAppRemoval.Key(link.Id),
            SnapshotVersion = 1,
            ProviderRevision = "named",
            PayloadJson = payload,
            PayloadSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant(),
            CorrelationId = correlationId.Length > 100 ? correlationId[..100] : correlationId,
            RetrievedAt = now
        };
    }

    // Reads only stored rows: no streaming service or media server is asked, so the playlist list stays cheap.
    public static async Task<IReadOnlyDictionary<Guid, PlaylistFirstSyncStatus>> ReadAsync(AllstarrDbContext db,
        IReadOnlyCollection<PlaylistLinkRecord> links, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, PlaylistFirstSyncStatus>();
        if (links.Count == 0) return result;
        var ids = links.Select(link => link.Id).Distinct().ToArray();
        var owners = links.Select(link => link.OwnerUserId).Distinct().ToArray();
        var jobOwners = owners.Select(owner => (Guid?)owner).ToArray();
        var keys = ids.ToDictionary(id => PlaylistAppRemoval.Key(id), id => id, StringComparer.Ordinal);
        var keyValues = keys.Keys.ToArray();

        // A sync that is still running may already have read the source; its name is the source's own.
        var sourceNames = (await db.PlaylistSourceSnapshots.AsNoTracking()
                .Where(item => EF.Parameter(ids).Contains(item.PlaylistLinkId))
                .Select(item => new { item.PlaylistLinkId, item.OwnerUserId, item.SnapshotVersion, item.Name })
                .ToArrayAsync(cancellationToken))
            .GroupBy(item => item.PlaylistLinkId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.SnapshotVersion).ToArray());
        var storedNames = (await db.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => item.ProviderId == "allstarr" && item.ResourceKind == NameKind &&
                               EF.Parameter(owners).Contains(item.OwnerUserId) &&
                               EF.Parameter(keyValues).Contains(item.ExternalIdHash))
                .Select(item => new { item.OwnerUserId, item.ExternalIdHash, item.SnapshotVersion, item.PayloadJson })
                .ToArrayAsync(cancellationToken))
            .GroupBy(item => keys[item.ExternalIdHash])
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.SnapshotVersion).ToArray());

        var scheduleIds = links.Where(link => link.ScheduleId.HasValue).Select(link => link.ScheduleId!.Value).Distinct().ToArray();
        var schedules = await db.JobSchedules.AsNoTracking()
            .Where(item => EF.Parameter(scheduleIds).Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);

        // Only jobs made since the oldest of these links can be about them.
        var since = links.Min(link => link.CreatedAt);
        var jobs = (await db.Jobs.AsNoTracking()
                .Where(job => job.Type == DurableScheduleEngine.PlaylistSyncJobType &&
                              EF.Parameter(jobOwners).Contains(job.OwnerUserId) && job.CreatedAt >= since)
                .Select(job => new FirstSyncJob(job.PayloadJson, job.State, job.AvailableAt, job.StartedAt,
                    job.LastAttemptStartedAt, job.CompletedAt, job.UpdatedAt, job.LastErrorCode, job.OwnerUserId))
                .ToArrayAsync(cancellationToken))
            .Select(job => (Link: SyncedLink(job.PayloadJson), Job: job))
            .Where(item => item.Link.HasValue)
            .ToLookup(item => item.Link!.Value, item => item.Job);

        foreach (var link in links)
        {
            var name = sourceNames.GetValueOrDefault(link.Id)?.FirstOrDefault(item => item.OwnerUserId == link.OwnerUserId &&
                    !string.IsNullOrWhiteSpace(item.Name))?.Name ??
                storedNames.GetValueOrDefault(link.Id)?.Where(item => item.OwnerUserId == link.OwnerUserId)
                    .Select(item => StoredName(item.PayloadJson)).FirstOrDefault(item => item != null);
            var linkJobs = jobs[link.Id].Where(job => job.OwnerUserId == link.OwnerUserId).ToArray();
            var schedule = link.ScheduleId is { } scheduleId ? schedules.GetValueOrDefault(scheduleId) : null;
            var nextScheduled = link.Enabled && schedule is { Enabled: true, NextRunAt: not null } &&
                                schedule.OwnerUserId == link.OwnerUserId
                ? schedule.NextRunAt
                : null;
            var running = linkJobs.Where(job => job.State == DurableJobState.Running)
                .OrderBy(job => job.StartedAt ?? job.LastAttemptStartedAt).FirstOrDefault();
            var waiting = linkJobs.Where(job => job.State is DurableJobState.Pending or DurableJobState.RetryScheduled)
                .OrderBy(job => job.AvailableAt).FirstOrDefault();
            var finished = linkJobs.Where(job => job.State is DurableJobState.Succeeded or DurableJobState.Failed or DurableJobState.Cancelled)
                .OrderByDescending(job => job.CompletedAt ?? job.UpdatedAt).FirstOrDefault();
            result[link.Id] = running != null
                ? new PlaylistFirstSyncStatus(name, PlaylistFirstSyncStates.Running, null,
                    running.StartedAt ?? running.LastAttemptStartedAt, null, null)
                : waiting != null
                    ? new PlaylistFirstSyncStatus(name, PlaylistFirstSyncStates.Queued, waiting.AvailableAt, null, null, null)
                    : finished is { State: DurableJobState.Failed }
                        ? new PlaylistFirstSyncStatus(name, PlaylistFirstSyncStates.Failed, nextScheduled, null,
                            finished.LastErrorCode ?? "playlist_sync_failed", finished.CompletedAt ?? finished.UpdatedAt)
                        : new PlaylistFirstSyncStatus(name,
                            nextScheduled.HasValue ? PlaylistFirstSyncStates.Queued : PlaylistFirstSyncStates.NotSynced,
                            nextScheduled, null, null, null);
        }
        return result;
    }

    private static string? StoredName(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(name.GetString())
                ? name.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    // Cover repairs share the job type but never publish a snapshot, so they say nothing about the first sync.
    private static Guid? SyncedLink(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("ArtworkOnly", out var artwork) && artwork.ValueKind == JsonValueKind.True)
                return null;
            return root.TryGetProperty("PlaylistLinkId", out var id) && id.ValueKind == JsonValueKind.String &&
                   id.TryGetGuid(out var linkId) ? linkId : null;
        }
        catch (JsonException) { return null; }
    }

    private sealed record FirstSyncJob(string PayloadJson, DurableJobState State, DateTimeOffset AvailableAt,
        DateTimeOffset? StartedAt, DateTimeOffset? LastAttemptStartedAt, DateTimeOffset? CompletedAt,
        DateTimeOffset UpdatedAt, string? LastErrorCode, Guid? OwnerUserId);
}
