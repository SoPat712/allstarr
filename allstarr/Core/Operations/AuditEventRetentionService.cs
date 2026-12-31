using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Migrations;
using allstarr.Core.Playback;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using allstarr.Providers.ArtistGrid;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Operations;

/// <summary>
/// Deletes old audit events, extension logs and finished jobs a few times a day, except those another record refers to.
/// </summary>
public sealed class AuditEventRetentionService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<AuditEventRetentionService> logger, BackgroundTaskActivity? taskActivity = null) : BackgroundService
{
    private readonly TimeSpan retention = TimeSpan.FromDays(Math.Clamp(
        configuration.GetValue("Operations:EventLog:RetentionDays", 30), 1, 3650));
    private readonly TimeSpan interval = TimeSpan.FromMinutes(Math.Clamp(
        configuration.GetValue("Operations:EventLog:CleanupIntervalMinutes", 360), 5, 10080));
    private readonly int batchSize = Math.Clamp(
        configuration.GetValue("Operations:EventLog:CleanupBatchSize", 1000), 100, 10000);
    private readonly int maximumRows = Math.Clamp(
        configuration.GetValue("Operations:EventLog:MaximumRows", 250000), 1000, 5000000);
    // Job attempt history is high-volume; it expires sooner and is trimmed first so it
    // cannot crowd administrator and security events out of the shared row limit.
    // Per-file storage verification follows the same short-lived detail policy.
    private readonly TimeSpan jobHistoryRetention = TimeSpan.FromDays(Math.Clamp(
        configuration.GetValue("Operations:EventLog:JobHistoryRetentionDays", 7), 1, 3650));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        taskActivity?.Register("event-retention", "Activity retention", interval);
        await PruneNowAsync(stoppingToken);

        using var timer = new PeriodicTimer(interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await PruneNowAsync(stoppingToken);
        }
    }

    public async Task PruneNowAsync(CancellationToken cancellationToken = default)
    {
        taskActivity?.Register("event-retention", "Activity retention", interval);
        taskActivity?.Started("event-retention");
        try
        {
            var now = timeProvider.GetUtcNow();
            var cutoff = now - retention;
            var deleted = await PruneJobHistoryAsync(
                now - (jobHistoryRetention < retention ? jobHistoryRetention : retention), [JobHistoryCategory, "managed-storage"], cancellationToken);
            deleted += await PruneJobHistoryAsync(now - JobProgressRetention, ["job-progress"], cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
                var candidates = await Deletable(database)
                    .Where(item => item.CreatedAt < cutoff)
                    .OrderBy(item => item.CreatedAt)
                    .ThenBy(item => item.Id)
                    .Select(item => item.Id)
                    .Take(batchSize)
                    .ToListAsync(cancellationToken);

                if (candidates.Count == 0)
                {
                    break;
                }

                deleted += await DeleteAsync(database, candidates, cancellationToken);

                if (candidates.Count < batchSize)
                {
                    break;
                }
            }

            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
                var overflow = Math.Max(0, await database.AuditEvents.CountAsync(cancellationToken) - maximumRows);

                while (overflow > 0 && !cancellationToken.IsCancellationRequested)
                {
                    var take = Math.Min(batchSize, overflow);
                    var candidates = await Deletable(database)
                        .OrderBy(item => item.Category == JobHistoryCategory || item.Category == "managed-storage" ? 0 : 1)
                        .ThenBy(item => item.CreatedAt)
                        .ThenBy(item => item.Id)
                        .Select(item => item.Id)
                        .Take(take)
                        .ToListAsync(cancellationToken);

                    if (candidates.Count == 0)
                    {
                        break;
                    }

                    deleted += await DeleteAsync(database, candidates, cancellationToken);
                    // A row another owner removed meanwhile still leaves the table that much smaller.
                    overflow -= candidates.Count;
                }
            }

            if (deleted > 0)
            {
                logger.LogInformation(
                    "Pruned {Count} unreferenced event-log records older than {Cutoff} or beyond the {MaximumRows} row limit.",
                    deleted,
                    cutoff,
                    maximumRows);
            }

            var deletedLogs = await PruneExtensionLogsAsync(cutoff, cancellationToken);
            if (deletedLogs > 0) logger.LogInformation("Pruned {Count} extension log lines older than {Cutoff}.", deletedLogs, cutoff);

            var deletedJobs = await PruneJobsAsync(RoutineJobs,
                now - (JobProgressRetention < retention ? JobProgressRetention : retention), cancellationToken);
            deletedJobs += await PruneJobsAsync(FinishedJobs, cutoff, cancellationToken);
            if (deletedJobs > 0) logger.LogInformation("Pruned {Count} finished jobs nothing refers to.", deletedJobs);
            await using (var scope = scopeFactory.CreateAsyncScope())
                await PlaylistSnapshotRetention.PruneSourcesAsync(scope.ServiceProvider.GetRequiredService<AllstarrDbContext>(), null, cancellationToken);
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var repeats = await SongMetadataRetention.PruneRepeatsAsync(scope.ServiceProvider.GetRequiredService<AllstarrDbContext>(), cancellationToken);
                if (repeats > 0) logger.LogInformation("Pruned {Count} song descriptions that were stored more than once.", repeats);
            }
            if (taskActivity != null) await taskActivity.CompletedAsync("event-retention", true, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Event-log retention failed; cleanup will retry at the next interval.");
            if (taskActivity != null) await taskActivity.CompletedAsync("event-retention", false, cancellationToken);
        }
    }

    private const string JobHistoryCategory = "job-attempt";
    // Progress only matters while a job runs and shortly after. It's also the one thing keeping a finished routine job's record around.
    private static readonly TimeSpan JobProgressRetention = TimeSpan.FromDays(2);

    private async Task<int> PruneJobHistoryAsync(DateTimeOffset cutoff, string[] categories, CancellationToken cancellationToken)
    {
        var deleted = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
            var candidates = await Deletable(database)
                .Where(item => categories.Contains(item.Category) && item.CreatedAt < cutoff)
                .OrderBy(item => item.CreatedAt)
                .ThenBy(item => item.Id)
                .Select(item => item.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            if (candidates.Count == 0) break;

            deleted += await DeleteAsync(database, candidates, cancellationToken);
            if (candidates.Count < batchSize) break;
        }
        return deleted;
    }

    private async Task<int> PruneExtensionLogsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
        var deleted = 0;
        // Extension by extension, since that is how the index has them in order of time.
        foreach (var extension in await database.ExtensionPackages.Select(item => item.ExtensionId).Distinct().ToArrayAsync(cancellationToken))
        {
            for (int removed; ; deleted += removed)
            {
                var ids = await database.ExtensionLogs.Where(item => item.ExtensionId == extension && item.CreatedAt < cutoff)
                    .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).Select(item => item.Id).Take(batchSize).ToListAsync(cancellationToken);
                if (ids.Count == 0) break;
                removed = await database.ExtensionLogs.Where(item => ids.Contains(item.Id)).ExecuteDeleteAsync(cancellationToken);
            }
        }
        return deleted;
    }

    private async Task<int> PruneJobsAsync(Func<AllstarrDbContext, IQueryable<DurableJobRecord>> jobs, DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        var deleted = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
            var candidates = WithoutReferences(database, jobs(database)).Where(item => item.CompletedAt < cutoff);
            var ids = await candidates.AsNoTracking()
                .OrderBy(item => item.Id)
                .Select(item => item.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            if (ids.Count == 0) break;

            deleted += await candidates.Where(item => ids.Contains(item.Id)).ExecuteDeleteAsync(cancellationToken);
            if (ids.Count < batchSize) break;
        }
        return deleted;
    }

    // Other owners, such as provider checks and coverage, prune their own rows at the same time. Deleting by id lets a
    // row one of them removed first simply be gone; removing loaded rows instead failed the whole run, which left the
    // cleanup until the next interval.
    private static Task<int> DeleteAsync(AllstarrDbContext database, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        database.AuditEvents.Where(item => ids.Contains(item.Id)).ExecuteDeleteAsync(cancellationToken);

    private static IQueryable<DurableJobRecord> RoutineJobs(AllstarrDbContext database) => database.Jobs.Where(job =>
        (job.Type == PlaybackSignalPipeline.JobType || job.Type == SharedTagQueue.JobType) &&
        (job.State == DurableJobState.Succeeded || job.State == DurableJobState.Cancelled));

    private static IQueryable<DurableJobRecord> FinishedJobs(AllstarrDbContext database) => database.Jobs.Where(job =>
        (job.State == DurableJobState.Succeeded || job.State == DurableJobState.Failed || job.State == DurableJobState.Cancelled) &&
        !LastingJobTypes.Contains(job.Type) &&
        !job.IdempotencyKey.StartsWith(RecordingKeptFiles.DeletionKeyPrefix) &&
        !job.IdempotencyKey.StartsWith(PlaylistOrchestrationService.ArtworkRepairKeyPrefix) &&
        !job.IdempotencyKey.StartsWith(RecordingOdesliEnrichmentQueue.OnceKeyPrefix));

    // A song added to the library names its jobs in its own saved steps, an import counts its earlier runs, and a
    // collection being moved over asks how its job ended. The other two show when they last ran.
    private static readonly string[] LastingJobTypes = [PromotionAcquisition.JobType, BackendLibraryRefreshJobHandler.Type,
        LibraryRecordingLinkQueue.JobType, LegacyMediaImport.JobType, CollectionMigrationService.Type, "favorite.link-union", ArtistGridIndexJobHandler.Type];

    private static IQueryable<DurableJobRecord> WithoutReferences(AllstarrDbContext database, IQueryable<DurableJobRecord> jobs) =>
        jobs.Where(job =>
            !database.ExternalMetadataSnapshots.Any(item => item.SourceJobId == job.Id) &&
            !database.PlaylistSourceSnapshots.Any(item => item.SourceJobId == job.Id) &&
            !database.PlaylistSyncRuns.Any(item => item.JobId == job.Id) &&
            !database.FavoriteEvents.Any(item => item.JobId == job.Id) &&
            !database.ManagedFiles.Any(item => item.SourceJobId == job.Id) &&
            !database.Set<RecordingKeptRouteEntity>().Any(item => item.PublicationJobId == job.Id) &&
            !database.Set<ManagedStorageIdentityRecord>().Any(item => item.VerificationJobId == job.Id) &&
            !database.ProviderDownloadWorkspaces.Any(item => item.DurableJobId == job.Id) &&
            !database.ProviderDownloadArtifacts.Any(item => item.DurableJobId == job.Id) &&
            !database.MetadataEnrichmentPlans.Any(item => item.LineageJobId == job.Id) &&
            !database.MetadataEnrichmentApplications.Any(item => item.LineageJobId == job.Id) &&
            !database.BackupArtifacts.Any(item => item.JobId == job.Id) &&
            !database.Set<PromotionRunRecord>().Any(item => item.JobId == job.Id) &&
            !database.ListeningHistoryImports.Any(item => item.JobId == job.Id) &&
            !database.NotificationDeliveries.Any(item => item.JobId == job.Id) &&
            !database.SongReplacements.Any(item => item.JobId == job.Id) &&
            !database.AuditEvents.Any(item => item.SubjectType == "job" &&
                (item.SubjectId == job.Id.ToString().ToLower() || item.SubjectId == job.Id.ToString().ToUpper())));

    private IQueryable<AuditEventRecord> Deletable(AllstarrDbContext database)
    {
        var retryCutoff = timeProvider.GetUtcNow().AddHours(-24);
        return database.AuditEvents.Where(audit =>
            (audit.Action != "library-addition.accepted" || audit.CreatedAt <= retryCutoff) &&
            (audit.Category != CatalogIdentityMaintenance.Category ||
             audit.Action != CatalogIdentityMaintenance.CompletionAction && audit.Action != CatalogIdentityMaintenance.LegacyCompletionAction) &&
            audit.Action != LibraryRecordingLinkQueue.CompletionAction && audit.Action != LibraryRecordingLinkQueue.LegacyCompletionAction &&
            audit.Action != IsrcRecordingMergeQueue.CompletionAction &&
            !database.LegacyEnvImports.Any(importRecord => importRecord.AuditEventId == audit.Id));
    }
}
