using System.Data;
using System.Globalization;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Services.Admin;

public readonly record struct AdminUpdateScope(Guid? UserId, bool IsAdministrator, bool Everyone = false)
{
    internal bool SeesEveryone => IsAdministrator && Everyone;
}

public readonly record struct AdminUpdateCursor(
    DateTimeOffset OccurredAt,
    int Source,
    Guid ResourceId,
    long Revision)
{
    private const int LastSource = 5;

    public static AdminUpdateCursor Now() =>
        new(DateTimeOffset.UtcNow, LastSource, new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"), long.MaxValue);

    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"{OccurredAt.UtcTicks}:{Source}:{ResourceId:N}:{Revision}");

    public static bool TryParse(string? value, out AdminUpdateCursor cursor)
    {
        cursor = default;
        var parts = value?.Split(':');
        if (parts is not { Length: 4 } ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks < DateTimeOffset.MinValue.UtcTicks ||
            ticks > DateTimeOffset.MaxValue.UtcTicks ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var source) ||
            source is < 0 or > LastSource ||
            !Guid.TryParseExact(parts[2], "N", out var resourceId) ||
            !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            revision < 0)
        {
            return false;
        }

        cursor = new AdminUpdateCursor(new DateTimeOffset(ticks, TimeSpan.Zero), source, resourceId, revision);
        return true;
    }
}

public sealed record AdminUpdateEvent(
    string EventId,
    string Resource,
    string Action,
    Guid ResourceId,
    long Revision,
    DateTimeOffset OccurredAt,
    string? CorrelationId,
    Guid? JobId,
    object Data,
    bool RequiresAdministrator = false);

public sealed class AdminUpdateFeed(IDbContextFactory<AllstarrDbContext> contextFactory)
{
    private const int AuditSource = 0;
    private const int JobSource = 1;
    // Source 2 is retired outbox data; keep later source IDs stable for cursors.
    private const int TrackMatchSource = 3;
    private const int PlaylistSnapshotSource = 4;
    private const int ReservedSource = 5;

    public async Task<IReadOnlyList<AdminUpdateEvent>> ReadAsync(
        AdminUpdateScope scope,
        AdminUpdateCursor cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 250);
        if (scope.UserId == null || scope.UserId == Guid.Empty) return [];
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken);
        List<AdminUpdateEvent> events =
        [
            .. await JobsAsync(context, scope, cursor, limit, cancellationToken),
            .. await AuditsAsync(context, scope, cursor, limit, cancellationToken),
            .. await TrackMatchesAsync(context, scope, cursor, limit, cancellationToken),
            .. await PlaylistSnapshotsAsync(context, scope, cursor, limit, cancellationToken)
        ];
        await transaction.CommitAsync(cancellationToken);

        return events
            .OrderBy(item => item.OccurredAt)
            .ThenBy(item => SourceOf(item.Resource))
            .ThenBy(item => item.ResourceId)
            .ThenBy(item => item.Revision)
            .Take(limit)
            .ToList();
    }

    private static async Task<IEnumerable<AdminUpdateEvent>> JobsAsync(AllstarrDbContext context, AdminUpdateScope scope,
        AdminUpdateCursor cursor, int limit, CancellationToken cancellationToken)
    {
        var everyone = scope.SeesEveryone;
        var jobs = await context.Jobs.AsNoTracking()
            .Where(item => (everyone || item.OwnerUserId == scope.UserId || scope.IsAdministrator &&
                    (item.State == DurableJobState.Failed || item.State == DurableJobState.RetryScheduled && (item.LastAttemptOutcome == "failed" || item.LastAttemptOutcome == "retry_scheduled"))) &&
                (item.UpdatedAt > cursor.OccurredAt ||
                 item.UpdatedAt == cursor.OccurredAt &&
                 (JobSource > cursor.Source ||
                  JobSource == cursor.Source &&
                  (item.Id.CompareTo(cursor.ResourceId) > 0 ||
                   item.Id == cursor.ResourceId && item.Revision > cursor.Revision))))
            .OrderBy(item => item.UpdatedAt).ThenBy(item => item.Id).ThenBy(item => item.Revision)
            .Take(limit)
            .Select(item => new
            {
                item.Id,
                item.OwnerUserId,
                item.UpdatedAt,
                item.Revision,
                item.CorrelationId,
                item.Type,
                item.State,
                item.LastErrorCode,
                item.AttemptCount,
                item.DeferralCount
            })
            .ToListAsync(cancellationToken);
        return jobs.Select(item => Event(
            JobSource,
            item.Id,
            item.Revision,
            item.UpdatedAt,
            "job",
            "changed",
            item.CorrelationId,
            item.Id,
            new
            {
                item.Type,
                state = item.State.ToString(),
                errorCode = item.LastErrorCode,
                item.AttemptCount,
                item.DeferralCount
            },
            scope.IsAdministrator && !everyone && item.OwnerUserId != scope.UserId));
    }

    private static async Task<IEnumerable<AdminUpdateEvent>> AuditsAsync(AllstarrDbContext context, AdminUpdateScope scope,
        AdminUpdateCursor cursor, int limit, CancellationToken cancellationToken)
    {
        var everyone = scope.SeesEveryone;
        var audits = await context.AuditEvents.AsNoTracking()
            .Where(item => item.Category != allstarr.Core.Playback.PlaybackStartTimingStore.Category)
            .Where(item => (everyone || item.ActorUserId == scope.UserId || scope.IsAdministrator &&
                    (item.Outcome == "failed" || item.Outcome == "error" || item.Outcome == "unhealthy")) &&
                (item.CreatedAt > cursor.OccurredAt ||
                 item.CreatedAt == cursor.OccurredAt &&
                 (AuditSource > cursor.Source ||
                  AuditSource == cursor.Source &&
                  item.Id.CompareTo(cursor.ResourceId) > 0)))
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            .Take(limit)
            .Select(item => new
            {
                item.Id,
                item.CreatedAt,
                item.ActorUserId,
                item.Category,
                item.Action,
                item.Outcome,
                item.CorrelationId
            })
            .ToListAsync(cancellationToken);

        var auditCorrelations = audits.Select(item => item.CorrelationId).Distinct().ToArray();
        var auditJobs = auditCorrelations.Length == 0
            ? new Dictionary<(Guid? Owner, string Correlation), Guid>()
            : (await context.Jobs.AsNoTracking()
                .Where(item => (scope.IsAdministrator || item.OwnerUserId == scope.UserId) &&
                    auditCorrelations.Contains(item.CorrelationId))
                .Select(item => new { item.OwnerUserId, item.CorrelationId, item.Id })
                .ToListAsync(cancellationToken))
                .GroupBy(item => (item.OwnerUserId, item.CorrelationId))
                .ToDictionary(
                    group => group.Key,
                    group => group.MinBy(item => item.Id)!.Id);
        return audits.Select(item => Event(
            AuditSource,
            item.Id,
            0,
            item.CreatedAt,
            "audit",
            item.Action,
            item.CorrelationId,
            auditJobs.TryGetValue((item.ActorUserId, item.CorrelationId), out var linkedJob) ? linkedJob : null,
            new { item.Category, item.Outcome },
            scope.IsAdministrator && !everyone && item.ActorUserId != scope.UserId));
    }

    private static async Task<IEnumerable<AdminUpdateEvent>> TrackMatchesAsync(AllstarrDbContext context, AdminUpdateScope scope,
        AdminUpdateCursor cursor, int limit, CancellationToken cancellationToken)
    {
        var everyone = scope.SeesEveryone;
        var matches = await context.TrackMatches.AsNoTracking()
            .Where(item => (everyone || item.OwnerUserId == scope.UserId) &&
                (item.DecidedAt > cursor.OccurredAt ||
                 item.DecidedAt == cursor.OccurredAt &&
                 (TrackMatchSource > cursor.Source ||
                  TrackMatchSource == cursor.Source &&
                  (item.Id.CompareTo(cursor.ResourceId) > 0 ||
                   item.Id == cursor.ResourceId && item.Revision > cursor.Revision))))
            .OrderBy(item => item.DecidedAt).ThenBy(item => item.Id).ThenBy(item => item.Revision)
            .Take(limit)
            .Select(item => new
            {
                item.Id,
                item.DecidedAt,
                item.Revision,
                item.CorrelationId,
                item.State,
                item.Confidence,
                item.Threshold,
                item.DecisionVersion
            })
            .ToListAsync(cancellationToken);
        return matches.Select(item => Event(
            TrackMatchSource,
            item.Id,
            item.Revision,
            item.DecidedAt,
            "track-match",
            "decided",
            item.CorrelationId,
            null,
            new
            {
                state = item.State.ToString(),
                item.Confidence,
                item.Threshold,
                item.DecisionVersion
            }));
    }

    private static async Task<IEnumerable<AdminUpdateEvent>> PlaylistSnapshotsAsync(AllstarrDbContext context, AdminUpdateScope scope,
        AdminUpdateCursor cursor, int limit, CancellationToken cancellationToken)
    {
        var everyone = scope.SeesEveryone;
        var snapshots = await context.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => (everyone || item.OwnerUserId == scope.UserId) &&
                (item.RetrievedAt > cursor.OccurredAt ||
                 item.RetrievedAt == cursor.OccurredAt &&
                 (PlaylistSnapshotSource > cursor.Source ||
                  PlaylistSnapshotSource == cursor.Source &&
                  item.Id.CompareTo(cursor.ResourceId) > 0)))
            .OrderBy(item => item.RetrievedAt).ThenBy(item => item.Id)
            .Take(limit)
            .Select(item => new
            {
                item.Id,
                item.RetrievedAt,
                item.CorrelationId,
                item.SourceJobId,
                item.PlaylistLinkId,
                item.SnapshotVersion,
                item.PublishedAt
            })
            .ToListAsync(cancellationToken);

        return snapshots.Select(item => Event(
            PlaylistSnapshotSource,
            item.Id,
            0,
            item.RetrievedAt,
            "playlist-source",
            item.PublishedAt.HasValue ? "published" : "retrieved",
            item.CorrelationId,
            item.SourceJobId,
            new { item.PlaylistLinkId, item.SnapshotVersion }));
    }

    private static AdminUpdateEvent Event(
        int source,
        Guid resourceId,
        long revision,
        DateTimeOffset occurredAt,
        string resource,
        string action,
        string? correlationId,
        Guid? jobId,
        object data,
        bool requiresAdministrator = false)
    {
        var cursor = new AdminUpdateCursor(occurredAt, source, resourceId, revision);
        return new AdminUpdateEvent(
            cursor.ToString(),
            resource,
            action,
            resourceId,
            revision,
            occurredAt,
            string.IsNullOrWhiteSpace(correlationId) ? null : correlationId,
            jobId,
            data,
            requiresAdministrator);
    }

    private static int SourceOf(string resource) => resource switch
    {
        "audit" => AuditSource,
        "job" => JobSource,
        "track-match" => TrackMatchSource,
        "playlist-source" => PlaylistSnapshotSource,
        _ => ReservedSource
    };
}
