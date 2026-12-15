using System.Data;
using System.Text.Json;
using allstarr.Core.Intelligence;
using allstarr.Core.Configuration;
using allstarr.Core.Health;
using allstarr.Core.Operations;
using allstarr.Core.Releases;
using allstarr.Core.Storage;
using allstarr.Core.Music;
using allstarr.Core.Capabilities;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Core.Jobs;

public sealed record PlaylistSyncScheduledPayload(
    Guid ScheduleId,
    Guid PlaylistLinkId,
    DateTimeOffset ScheduledFor,
    long ScheduleRevision,
    string RetryPolicyReference,
    string CancellationPolicyReference);

public sealed record RecommendationScheduleTemplate(
    int Version,
    Guid IntelligencePolicyId,
    int Limit,
    string GeneratedSetName);

internal sealed record RecommendationScheduleOccurrence(
    RecommendationScheduleTemplate Template,
    IntelligencePolicyRecord Policy);

public sealed record DurableScheduleTickResult(int Claimed, int Enqueued, int SkippedOverlap, int SkippedMisfire,
    int Failed = 0, int SkippedUnavailable = 0);

// Why a schedule's last occurrence didn't start; shown with the schedule.
public static class ScheduleFailureCodes
{
    // Skipped: the occurrence passes and the next one runs as usual once the cause is gone.
    public const string AccountDisabled = "account_disabled";
    public const string OwnerDisabled = "owner_disabled";
    public const string AccountUnavailable = "account_unavailable";
    // Failed: the schedule backs off and tries again.
    public const string Invalid = "schedule_invalid";
    public const string StartFailed = "start_failed";
}

public sealed class DurableScheduleEngine
{
    public const string PlaylistSyncJobType = "playlist.materialize";
    public const string RecommendationJobType = "recommendation.generate";
    private readonly IDbContextFactory<AllstarrDbContext> _contextFactory;
    private readonly DurableJobQueue _queue;
    private readonly IPlatformClock _clock;
    private readonly ReleaseComposition _releaseComposition;
    private readonly DurableBackupService? _backups;
    private readonly allstarr.Core.Music.PersonalMixService? _mixes;
    private readonly allstarr.Core.Playlists.PlaylistOrchestrationService? _playlists;
    private readonly LyricsRefreshSchedule? _lyrics;
    private readonly UpkeepSchedules? _upkeep;
    private readonly ILogger _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _preparationFailures = new(StringComparer.Ordinal);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromHours(6);

    public DurableScheduleEngine(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        DurableJobQueue queue,
        IPlatformClock clock,
        ReleaseComposition releaseComposition,
        DurableBackupService? backups = null,
        allstarr.Core.Music.PersonalMixService? mixes = null,
        allstarr.Core.Playlists.PlaylistOrchestrationService? playlists = null,
        LyricsRefreshSchedule? lyrics = null,
        ILogger<DurableScheduleEngine>? logger = null,
        UpkeepSchedules? upkeep = null)
    {
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _contextFactory = contextFactory;
        _queue = queue;
        _clock = clock;
        _releaseComposition = releaseComposition;
        _backups = backups;
        _mixes = mixes;
        _playlists = playlists;
        _lyrics = lyrics;
        _upkeep = upkeep;
    }

    public DurableScheduleEngine(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        DurableJobQueue queue,
        IPlatformClock clock)
        : this(contextFactory, queue, clock, ReleaseComposition.Development)
    {
    }

    public static DateTimeOffset? GetNextOccurrence(string expression, string timeZoneId, DateTimeOffset after)
    {
        var cron = ParseCron(expression);
        var zone = ResolveTimeZone(timeZoneId);
        return cron.GetNextOccurrence(after.UtcDateTime, zone, inclusive: false);
    }

    public static void Validate(string expression, string timeZoneId)
    {
        _ = ParseCron(expression);
        _ = ResolveTimeZone(timeZoneId);
    }

    public async Task<DurableScheduleTickResult> TickAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        if (_backups != null) await PrepareAsync("backups", _backups.ReconcileScheduleAsync, cancellationToken);
        if (_mixes != null) await PrepareAsync("mixes", _mixes.EnsureSchedulesAsync, cancellationToken);
        if (_playlists != null) await PrepareAsync("artwork", _playlists.EnsureSpotifyArtworkRepairsAsync, cancellationToken);
        if (_lyrics != null) await PrepareAsync("lyrics", _lyrics.EnsureAsync, cancellationToken);
        if (_upkeep != null) await PrepareAsync("upkeep", _upkeep.EnsureAsync, cancellationToken);
        await using var scan = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var dueSchedules = scan.JobSchedules.AsNoTracking()
            .Where(item => item.Enabled && item.NextRunAt != null && item.NextRunAt <= now)
            .AsQueryable();
        if (!_releaseComposition.IncludesScheduledJob(RecommendationJobType))
        {
            dueSchedules = dueSchedules.Where(item => item.JobType != RecommendationJobType);
        }
        var dueIds = await dueSchedules.OrderBy(item => item.NextRunAt).ThenBy(item => item.Id)
            .Select(item => item.Id).ToListAsync(cancellationToken);

        var claimed = 0;
        var enqueued = 0;
        var overlap = 0;
        var misfire = 0;
        var failed = 0;
        var unavailable = 0;
        // Each schedule stands alone: one that can't start records why and backs off, and the rest still run.
        foreach (var id in dueIds)
        {
            DueOutcome outcome;
            try { outcome = await ProcessDueAsync(id, now, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                failed++;
                await RecordFailureAsync(id, now, exception, cancellationToken);
                continue;
            }
            claimed += outcome.Claimed;
            enqueued += outcome.Enqueued;
            overlap += outcome.Overlap;
            misfire += outcome.Misfire;
            if (outcome.Skipped == null) continue;
            unavailable++;
            if (outcome.NewSkip)
                _logger.LogInformation("Schedule {ScheduleId} ({JobType}) skipped its run: {Reason}; it runs again when that changes",
                    id, outcome.JobType, outcome.Skipped);
        }
        return new DurableScheduleTickResult(claimed, enqueued, overlap, misfire, failed, unavailable);
    }

    // Keeping a built-in schedule in step with its settings is one feature's business: when it fails, the other schedules
    // still run. The failure is logged when it starts or changes, not every tick.
    private async Task PrepareAsync(string step, Func<CancellationToken, Task> prepare, CancellationToken cancellationToken)
    {
        try
        {
            await prepare(cancellationToken);
            _preparationFailures.TryRemove(step, out _);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var kind = exception.GetType().Name;
            if (_preparationFailures.TryGetValue(step, out var previous) && previous == kind)
                _logger.LogDebug("Schedule upkeep for {Step} still fails ({ExceptionType})", step, kind);
            else
            {
                _preparationFailures[step] = kind;
                _logger.LogWarning(exception, "Schedule upkeep for {Step} failed ({ExceptionType}); other schedules still run", step, kind);
            }
        }
    }

    private readonly record struct DueOutcome(int Claimed, int Enqueued, int Overlap, int Misfire,
        string? JobType = null, string? Skipped = null, bool NewSkip = false);

    // A playlist schedule whose service account or listener is turned off has nothing it may run as. Its occurrences
    // pass with the reason shown, and it resumes by itself when the account or listener is turned back on.
    private static async Task<string?> PlaylistSkipReasonAsync(AllstarrDbContext context, JobScheduleRecord schedule,
        PlaylistLinkRecord link, CancellationToken cancellationToken)
    {
        if (!await context.Users.AsNoTracking().AnyAsync(item => item.Id == schedule.OwnerUserId && item.Enabled, cancellationToken))
            return ScheduleFailureCodes.OwnerDisabled;
        if (link.ProviderAccountId is not { } accountId) return null;
        var account = await context.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == accountId, cancellationToken);
        return account is not { Enabled: true } || ProviderAccountSettings.IsRemoved(account) ? ScheduleFailureCodes.AccountDisabled : null;
    }

    private async Task RecordFailureAsync(Guid scheduleId, DateTimeOffset now, Exception exception, CancellationToken cancellationToken)
    {
        var code = exception switch
        {
            UnauthorizedAccessException => ScheduleFailureCodes.AccountUnavailable,
            ArgumentException or InvalidOperationException or JsonException or FormatException => ScheduleFailureCodes.Invalid,
            _ => ScheduleFailureCodes.StartFailed
        };
        try
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var schedule = await context.JobSchedules.SingleOrDefaultAsync(item => item.Id == scheduleId, cancellationToken);
            if (schedule == null) return;
            var repeated = schedule.ConsecutiveFailures > 0 && schedule.LastFailureCode == code;
            schedule.ConsecutiveFailures++;
            schedule.LastFailureCode = code;
            schedule.LastFailureAt = now;
            // Refused authority won't change by retrying sooner, so that occurrence passes; anything else backs off.
            schedule.NextRunAt = code == ScheduleFailureCodes.AccountUnavailable
                ? FollowingOccurrence(schedule, now) ?? now + Backoff(schedule.ConsecutiveFailures)
                : now + Backoff(schedule.ConsecutiveFailures);
            schedule.UpdatedAt = now;
            schedule.Revision++;
            await context.SaveChangesAsync(cancellationToken);
            if (repeated)
                _logger.LogDebug("Schedule {ScheduleId} still can't start ({FailureCode}); next try at {NextRunAt}",
                    scheduleId, code, schedule.NextRunAt);
            else
                _logger.LogWarning("Schedule {ScheduleId} ({JobType}) could not start ({FailureCode}, {ExceptionType}); next try at {NextRunAt}",
                    scheduleId, schedule.JobType, code, exception.GetType().Name, schedule.NextRunAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception recordFailure)
        {
            // Another tick changed the schedule first, or storage is failing; the next tick sees the current state.
            _logger.LogDebug("Schedule {ScheduleId} failure could not be recorded ({ExceptionType})", scheduleId, recordFailure.GetType().Name);
        }
    }

    internal static TimeSpan Backoff(int consecutiveFailures)
    {
        var minutes = Math.Pow(2, Math.Clamp(consecutiveFailures - 1, 0, 16));
        return TimeSpan.FromMinutes(Math.Min(minutes, MaximumBackoff.TotalMinutes));
    }

    private static DateTimeOffset? FollowingOccurrence(JobScheduleRecord schedule, DateTimeOffset now)
    {
        try
        {
            if (schedule.JobType.Trim().ToLowerInvariant() == HealthSmokeService.JobType)
                return HealthSmokeService.Parse<HealthSmokeSchedule>(schedule.PayloadTemplateJson) is { IntervalMinutes: >= 1 and <= 1440 } health
                    ? now.AddMinutes(health.IntervalMinutes) : null;
            return GetNextOccurrence(schedule.CronExpression, schedule.TimeZoneId, now);
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException) { return null; }
    }

    private async Task<DueOutcome> ProcessDueAsync(
        Guid scheduleId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var schedule = await context.JobSchedules.SingleOrDefaultAsync(item => item.Id == scheduleId, cancellationToken);
            if (schedule is not { Enabled: true, NextRunAt: not null } || schedule.NextRunAt > now)
            {
                await transaction.CommitAsync(cancellationToken);
                return default;
            }

            Validate(schedule.CronExpression, schedule.TimeZoneId);
            ValidateRetryPolicy(schedule.RetryPolicyJson);
            var dueAt = schedule.NextRunAt.Value;
            var jobType = schedule.JobType.Trim().ToLowerInvariant();
            var health = jobType == HealthSmokeService.JobType
                ? HealthSmokeService.Parse<HealthSmokeSchedule>(schedule.PayloadTemplateJson) : null;
            if (jobType == HealthSmokeService.JobType && health is not { Version: 1 or 2, IntervalMinutes: >= 1 and <= 1440 })
                throw new InvalidOperationException("The health schedule configuration is invalid.");
            var following = health != null ? dueAt.AddMinutes(health.IntervalMinutes) :
                GetNextOccurrence(schedule.CronExpression, schedule.TimeZoneId, dueAt)
                ?? throw new InvalidOperationException("The schedule has no future occurrence.");
            var isMisfire = following <= now;
            if (health != null && following <= now)
                following = dueAt.AddMinutes((Math.Floor((now - dueAt).TotalMinutes / health.IntervalMinutes) + 1) * health.IntervalMinutes);
            while (following <= now)
            {
                following = GetNextOccurrence(schedule.CronExpression, schedule.TimeZoneId, following)
                    ?? throw new InvalidOperationException("The schedule has no future occurrence.");
            }

            PlaylistLinkRecord? link = null;
            RecommendationScheduleOccurrence? recommendation = null;
            string? skipped = null;
            if (jobType == PlaylistSyncJobType)
            {
                link = await context.PlaylistLinks.SingleOrDefaultAsync(
                    item => item.OwnerUserId == schedule.OwnerUserId && item.ScheduleId == schedule.Id,
                    cancellationToken);
                if (link == null)
                    throw new InvalidOperationException("Enabled playlist schedules must reference exactly one scoped playlist link.");
                skipped = await PlaylistSkipReasonAsync(context, schedule, link, cancellationToken);
            }
            else if (jobType == RecommendationJobType)
                recommendation = await ReadRecommendationTemplateAsync(context, schedule, cancellationToken);
            else if (jobType == DurableBackupService.JobType)
            {
                if (_backups == null || schedule.OwnerUserId != null || schedule.Id != DurableBackupService.ScheduleId)
                    throw new InvalidOperationException("The backup schedule is invalid.");
            }
            else if (jobType == NewReleasesService.JobType || jobType == allstarr.Core.Music.PersonalMixService.JobType ||
                jobType == allstarr.Core.Playlists.Smart.SmartPlaylistService.JobType)
            {
                if (!await context.Users.AnyAsync(item => item.Id == schedule.OwnerUserId && item.Enabled &&
                    (jobType == NewReleasesService.JobType || !item.IsSynthetic), cancellationToken))
                {
                    schedule.Enabled = false;
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return default;
                }
            }
            else if (jobType == LyricsRefreshService.Type)
            {
                if (_lyrics == null || schedule.Id != LyricsRefreshSchedule.ScheduleId || schedule.OwnerUserId != null)
                    throw new InvalidOperationException("The lyrics refresh schedule is invalid.");
            }
            else if (UpkeepSchedules.IsUpkeep(jobType))
            {
                if (_upkeep?.Owns(schedule) != true)
                    throw new InvalidOperationException("The housekeeping schedule is invalid.");
            }
            else if (jobType != HealthSmokeService.JobType)
                throw new InvalidOperationException("The enabled schedule job type is unsupported.");

            var shouldEnqueue = skipped == null && !(isMisfire && schedule.MisfirePolicy == ScheduleMisfirePolicy.Skip);
            var skippedOverlap = false;
            var idempotencyPrefix = $"schedule:{schedule.Id:N}:";
            if (shouldEnqueue && schedule.OverlapPolicy == ScheduleOverlapPolicy.Skip)
            {
                skippedOverlap = jobType == DurableBackupService.JobType
                    ? await DurableBackupService.ActiveJobAsync(context, cancellationToken) != null
                    : jobType == HealthSmokeService.JobType ? await HealthSmokeService.HasActiveRunAsync(context, cancellationToken)
                    : await context.Jobs.AnyAsync(item =>
                    item.OwnerUserId == schedule.OwnerUserId &&
                    (item.Type == jobType && item.IdempotencyKey.StartsWith(idempotencyPrefix) ||
                     jobType == RecommendationJobType && item.Type == "smart-playlist.materialize" &&
                     item.IdempotencyKey.StartsWith($"schedule:{schedule.Id:N}:materialize:")) &&
                    (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled || item.State == DurableJobState.Running),
                    cancellationToken);
                shouldEnqueue = !skippedOverlap;
            }

            if (shouldEnqueue)
            {
                if (link != null)
                {
                    var retryReference = $"job-schedule:{schedule.Id:N}:revision:{schedule.Revision}";
                    var cancellationReference = $"durable-job:schedule:{schedule.Id:N}";
                    var request = new DurableJobEnqueueRequest<PlaylistSyncScheduledPayload>(
                        PlaylistSyncJobType,
                        $"{idempotencyPrefix}{dueAt.UtcTicks}",
                        new PlaylistSyncScheduledPayload(
                            schedule.Id,
                            link.Id,
                            dueAt,
                            schedule.Revision,
                            retryReference,
                            cancellationReference),
                        schedule.OwnerUserId,
                        ProviderAccountId: link.ProviderAccountId,
                        Capability: "playlist",
                        CorrelationId: $"schedule-{schedule.Id:N}-{dueAt.UtcTicks}");
                    await _queue.EnqueueInExistingTransactionAsync(context, request, cancellationToken);
                }
                else if (jobType == DurableBackupService.JobType)
                    shouldEnqueue = await _backups!.ReserveScheduledAsync(context, schedule, dueAt, cancellationToken);
                else if (jobType == NewReleasesService.JobType)
                    await _queue.EnqueueInExistingTransactionAsync(context,
                        new DurableJobEnqueueRequest<object>(jobType, $"{idempotencyPrefix}{dueAt.UtcTicks}",
                            new { }, schedule.OwnerUserId, MaxDeferrals: 10000), cancellationToken);
                else if (jobType == allstarr.Core.Music.PersonalMixService.JobType || jobType == allstarr.Core.Playlists.Smart.SmartPlaylistService.JobType)
                    await _queue.EnqueueInExistingTransactionAsync(context,
                        new DurableJobEnqueueRequest<Guid>(jobType, $"{idempotencyPrefix}{dueAt.UtcTicks}",
                            JsonSerializer.Deserialize<Guid>(schedule.PayloadTemplateJson), schedule.OwnerUserId), cancellationToken);
                else if (jobType == LyricsRefreshService.Type)
                    await _queue.EnqueueInExistingTransactionAsync(context,
                        new DurableJobEnqueueRequest<LyricsRefreshRequest>(jobType, $"{idempotencyPrefix}{dueAt.UtcTicks}",
                            new LyricsRefreshRequest(), OwnerUserId: null, MaxDeferrals: 10000,
                            CorrelationId: $"schedule-{schedule.Id:N}-{dueAt.UtcTicks}"), cancellationToken);
                else if (UpkeepSchedules.IsUpkeep(jobType))
                    await _queue.EnqueueInExistingTransactionAsync(context,
                        new DurableJobEnqueueRequest<object>(jobType, $"{idempotencyPrefix}{dueAt.UtcTicks}",
                            new { }, OwnerUserId: null, MaxAttempts: 1,
                            CorrelationId: $"schedule-{schedule.Id:N}-{dueAt.UtcTicks}"), cancellationToken);
                else if (health != null)
                    await _queue.EnqueueInExistingTransactionAsync(context,
                        new DurableJobEnqueueRequest<HealthSmokeJobPayload>(HealthSmokeService.JobType,
                            $"{idempotencyPrefix}{dueAt.UtcTicks}", new(schedule.Id, health.Revision), schedule.OwnerUserId,
                            MaxAttempts: 1), cancellationToken);
                else
                    await EnqueueRecommendationAsync(context, schedule, dueAt, recommendation!, idempotencyPrefix,
                        cancellationToken);
            }

            var newSkip = skipped != null && schedule.LastFailureCode != skipped;
            schedule.NextRunAt = following;
            schedule.UpdatedAt = now;
            schedule.Revision++;
            schedule.LastFailureCode = skipped;
            schedule.LastFailureAt = skipped == null ? null : now;
            schedule.ConsecutiveFailures = skipped == null ? 0 : schedule.ConsecutiveFailures + 1;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new(1, shouldEnqueue ? 1 : 0, skippedOverlap ? 1 : 0,
                    skipped == null && isMisfire && schedule.MisfirePolicy == ScheduleMisfirePolicy.Skip ? 1 : 0,
                    jobType, skipped, newSkip);
            }
            catch (Exception exception) when (attempt < 2 && DbErrors.IsTransientConflict(exception))
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }
        return default;
    }

    private async Task EnqueueRecommendationAsync(AllstarrDbContext context, JobScheduleRecord schedule,
        DateTimeOffset dueAt, RecommendationScheduleOccurrence occurrence, string idempotencyPrefix,
        CancellationToken cancellationToken)
    {
        var template = occurrence.Template;
        var policy = occurrence.Policy;
        if (policy?.Enabled != true)
            throw new InvalidOperationException("Scheduled recommendations require an enabled exact-scope intelligence policy.");
        var providers = JsonSerializer.Deserialize<string[]>(policy.EnabledProvidersJson) ?? [];
        if (providers.Length == 0)
            throw new InvalidOperationException("Scheduled recommendations require at least one enabled source.");

        var runId = Guid.CreateVersion7();
        var idempotencyKey = $"{idempotencyPrefix}{dueAt.UtcTicks}";
        var job = await _queue.EnqueueInExistingTransactionAsync(context,
            new DurableJobEnqueueRequest<RecommendationRunPayload>(RecommendationJobType, idempotencyKey,
                new(runId), schedule.OwnerUserId,
                CorrelationId: $"schedule-{schedule.Id:N}-{dueAt.UtcTicks}"), cancellationToken);
        context.RecommendationRuns.Add(new()
        {
            Id = runId,
            OwnerUserId = schedule.OwnerUserId!.Value,
            Protocol = policy.Protocol,
            BackendInstanceId = policy.BackendInstanceId,
            JobId = job.JobId,
            IdempotencyKey = idempotencyKey,
            PolicySnapshotJson = JsonSerializer.Serialize(new RecommendationPolicySnapshot(
                policy.Revision, providers, policy.RetentionDays, policy.TargetCredentialReferenceId,
                new(schedule.Id, dueAt, template.GeneratedSetName))),
            SeedTrackKeysJson = "[]",
            Limit = template.Limit,
            TargetCredentialReferenceId = policy.TargetCredentialReferenceId,
            ScheduleId = schedule.Id,
            ScheduledFor = dueAt,
            State = RecommendationRunState.Pending,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        });
    }

    private static async Task<RecommendationScheduleOccurrence> ReadRecommendationTemplateAsync(
        AllstarrDbContext context, JobScheduleRecord schedule, CancellationToken cancellationToken)
    {
        RecommendationScheduleTemplate? template;
        try { template = JsonSerializer.Deserialize<RecommendationScheduleTemplate>(schedule.PayloadTemplateJson); }
        catch (JsonException exception) { throw new InvalidOperationException("The recommendation schedule template is invalid.", exception); }
        if (template == null || template.Version != 1 || template.IntelligencePolicyId == Guid.Empty ||
            template.Limit is < 1 or > 500 || string.IsNullOrWhiteSpace(template.GeneratedSetName) ||
            template.GeneratedSetName.Length > 200)
            throw new InvalidOperationException("The recommendation schedule template is invalid.");
        var policy = await context.IntelligencePolicies.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == template.IntelligencePolicyId &&
            item.OwnerUserId == schedule.OwnerUserId,
            cancellationToken);
        if (policy == null || !await context.Users.AsNoTracking().AnyAsync(item =>
                item.Enabled && item.Id == schedule.OwnerUserId &&
                item.BackendType == policy.Protocol && item.BackendInstanceId == policy.BackendInstanceId,
                cancellationToken))
            throw new InvalidOperationException("The recommendation schedule backend identity is unavailable.");
        return new(template with
        {
            GeneratedSetName = template.GeneratedSetName.Trim()
        }, policy);
    }

    private static CronExpression ParseCron(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) throw new ArgumentException("Cron expression is required.", nameof(expression));
        try { return CronExpression.Parse(expression.Trim(), CronFormat.Standard); }
        catch (CronFormatException exception) { throw new ArgumentException("Cron expression is invalid.", nameof(expression), exception); }
    }

    private static TimeZoneInfo ResolveTimeZone(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Time zone ID is required.", nameof(id));
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
        catch (TimeZoneNotFoundException exception) { throw new ArgumentException("Time zone ID is invalid.", nameof(id), exception); }
        catch (InvalidTimeZoneException exception) { throw new ArgumentException("Time zone data is invalid.", nameof(id), exception); }
    }

    private static void ValidateRetryPolicy(string json)
    {
        try { using var document = JsonDocument.Parse(json); if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException(); }
        catch (JsonException exception) { throw new InvalidOperationException("Retry policy must be a JSON object.", exception); }
    }
}

public sealed class DurableScheduleWorker(
    DurableScheduleEngine engine,
    DurableJobOptions options,
    ILogger<DurableScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(1000, options.PollIntervalMilliseconds)));
        // A failure that repeats every tick (storage unavailable, say) is logged when it starts and then every few
        // minutes, not once a second.
        string? lastFailure = null;
        var lastLoggedAt = DateTimeOffset.MinValue;
        do
        {
            try
            {
                await engine.TickAsync(stoppingToken);
                if (lastFailure != null) logger.LogInformation("Durable schedules are running again.");
                lastFailure = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                var kind = exception.GetType().Name;
                var now = DateTimeOffset.UtcNow;
                if (kind != lastFailure || now - lastLoggedAt >= TimeSpan.FromMinutes(5))
                {
                    logger.LogError(exception, "Durable schedule tick failed.");
                    lastLoggedAt = now;
                }
                lastFailure = kind;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
