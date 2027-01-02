using System.Data;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.NewReleases;
using allstarr.Core.Storage;
using allstarr.Core.Playlists;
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
    private readonly IDbContextFactory<AllstarrDbContext> _contextFactory;
    private readonly DurableJobQueue _queue;
    private readonly IPlatformClock _clock;
    private readonly DurableBackupService? _backups;
    private readonly PersonalMixService? _mixes;
    private readonly PlaylistOrchestrationService? _playlists;
    private readonly LyricsRefreshSchedule? _lyrics;
    private readonly UpkeepSchedules? _upkeep;
    private readonly ILogger _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _preparationFailures = new(StringComparer.Ordinal);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromHours(6);
    // Keeping the built-in schedules in step reads settings that rarely change, so a step that went well runs again a minute
    // later. Due schedules are looked for on every tick.
    private static readonly TimeSpan PreparationInterval = TimeSpan.FromMinutes(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _prepared = new(StringComparer.Ordinal);

    public DurableScheduleEngine(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        DurableJobQueue queue,
        IPlatformClock clock,
        DurableBackupService? backups = null,
        PersonalMixService? mixes = null,
        PlaylistOrchestrationService? playlists = null,
        LyricsRefreshSchedule? lyrics = null,
        ILogger<DurableScheduleEngine>? logger = null,
        UpkeepSchedules? upkeep = null)
    {
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _contextFactory = contextFactory;
        _queue = queue;
        _clock = clock;
        _backups = backups;
        _mixes = mixes;
        _playlists = playlists;
        _lyrics = lyrics;
        _upkeep = upkeep;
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

    /// <summary>A schedule with one fixed minute can't run more than once an hour.</summary>
    public static bool RunsAtMostHourly(string expression) =>
        expression.Trim() is "@hourly" or "@daily" or "@midnight" or "@weekly" or "@monthly" or "@yearly" or "@annually" ||
        expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var minute, ..] && minute.All(char.IsAsciiDigit);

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
        var now = _clock.UtcNow;
        if (_prepared.TryGetValue(step, out var last) && now >= last && now - last < PreparationInterval) return;
        try
        {
            await prepare(cancellationToken);
            _prepared[step] = now;
            _preparationFailures.TryRemove(step, out _);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _prepared.TryRemove(step, out _);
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
            var health = ParseHealthSchedule(schedule, jobType);
            var (following, isMisfire) = NextRun(schedule, health, dueAt, now);
            var (link, skipped, enabled) = await CheckJobAsync(context, schedule, jobType, cancellationToken);
            if (!enabled)
            {
                schedule.Enabled = false;
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return default;
            }

            var shouldEnqueue = skipped == null && !(isMisfire && schedule.MisfirePolicy == ScheduleMisfirePolicy.Skip);
            var skippedOverlap = false;
            if (shouldEnqueue && schedule.OverlapPolicy == ScheduleOverlapPolicy.Skip)
            {
                skippedOverlap = await HasActiveRunAsync(context, schedule, jobType, cancellationToken);
                shouldEnqueue = !skippedOverlap;
            }
            if (shouldEnqueue)
                shouldEnqueue = await EnqueueAsync(context, schedule, jobType, link, health, dueAt, cancellationToken);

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

    private static HealthSmokeSchedule? ParseHealthSchedule(JobScheduleRecord schedule, string jobType)
    {
        if (jobType != HealthSmokeService.JobType) return null;
        return HealthSmokeService.Parse<HealthSmokeSchedule>(schedule.PayloadTemplateJson) is { Version: 1 or 2, IntervalMinutes: >= 1 and <= 1440 } health
            ? health : throw new InvalidOperationException("The health schedule configuration is invalid.");
    }

    /// <summary>The first run after <paramref name="now"/>, and whether the due run is late enough to have missed its turn.</summary>
    private static (DateTimeOffset Following, bool IsMisfire) NextRun(
        JobScheduleRecord schedule, HealthSmokeSchedule? health, DateTimeOffset dueAt, DateTimeOffset now)
    {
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
        return (following, isMisfire);
    }

    /// <summary>Checks that the schedule may start this job. A task whose listener is gone comes back as not enabled.</summary>
    private async Task<(PlaylistLinkRecord? Link, string? Skipped, bool Enabled)> CheckJobAsync(
        AllstarrDbContext context, JobScheduleRecord schedule, string jobType, CancellationToken cancellationToken)
    {
        if (jobType == PlaylistSyncJobType)
        {
            var link = await context.PlaylistLinks.SingleOrDefaultAsync(
                item => item.OwnerUserId == schedule.OwnerUserId && item.ScheduleId == schedule.Id,
                cancellationToken)
                ?? throw new InvalidOperationException("Enabled playlist schedules must reference exactly one scoped playlist link.");
            return (link, await PlaylistSkipReasonAsync(context, schedule, link, cancellationToken), true);
        }
        if (jobType is NewReleasesService.JobType or PersonalMixService.JobType or SmartPlaylistService.JobType)
            return (null, null, await context.Users.AnyAsync(item => item.Id == schedule.OwnerUserId && item.Enabled &&
                (jobType == NewReleasesService.JobType || !item.IsSynthetic), cancellationToken));
        if (jobType == DurableBackupService.JobType)
        {
            if (_backups == null || schedule.OwnerUserId != null || schedule.Id != DurableBackupService.ScheduleId)
                throw new InvalidOperationException("The backup schedule is invalid.");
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
        return (null, null, true);
    }

    private static async Task<bool> HasActiveRunAsync(
        AllstarrDbContext context, JobScheduleRecord schedule, string jobType, CancellationToken cancellationToken)
    {
        if (jobType == DurableBackupService.JobType)
            return await DurableBackupService.ActiveJobAsync(context, cancellationToken) != null;
        if (jobType == HealthSmokeService.JobType)
            return await HealthSmokeService.HasActiveRunAsync(context, cancellationToken);
        var idempotencyPrefix = $"schedule:{schedule.Id:N}:";
        return await context.Jobs.AnyAsync(item =>
            item.OwnerUserId == schedule.OwnerUserId &&
            item.Type == jobType && item.IdempotencyKey.StartsWith(idempotencyPrefix) &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled || item.State == DurableJobState.Running),
            cancellationToken);
    }

    /// <summary>Returns false when it is a backup and none was reserved for this run.</summary>
    private async Task<bool> EnqueueAsync(AllstarrDbContext context, JobScheduleRecord schedule, string jobType,
        PlaylistLinkRecord? link, HealthSmokeSchedule? health, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        if (jobType == DurableBackupService.JobType)
            return await _backups!.ReserveScheduledAsync(context, schedule, dueAt, cancellationToken);

        var idempotencyKey = $"schedule:{schedule.Id:N}:{dueAt.UtcTicks}";
        var correlationId = $"schedule-{schedule.Id:N}-{dueAt.UtcTicks}";
        if (link != null)
            await _queue.EnqueueInExistingTransactionAsync(context, new DurableJobEnqueueRequest<PlaylistSyncScheduledPayload>(
                PlaylistSyncJobType, idempotencyKey,
                new PlaylistSyncScheduledPayload(schedule.Id, link.Id, dueAt, schedule.Revision,
                    $"job-schedule:{schedule.Id:N}:revision:{schedule.Revision}", $"durable-job:schedule:{schedule.Id:N}"),
                schedule.OwnerUserId, ProviderAccountId: link.ProviderAccountId, Capability: "playlist",
                CorrelationId: correlationId), cancellationToken);
        else if (jobType == NewReleasesService.JobType)
            await _queue.EnqueueInExistingTransactionAsync(context, new DurableJobEnqueueRequest<object>(
                jobType, idempotencyKey, new { }, schedule.OwnerUserId, MaxDeferrals: 10000), cancellationToken);
        else if (jobType is PersonalMixService.JobType or SmartPlaylistService.JobType)
            await _queue.EnqueueInExistingTransactionAsync(context, new DurableJobEnqueueRequest<Guid>(
                jobType, idempotencyKey, JsonSerializer.Deserialize<Guid>(schedule.PayloadTemplateJson), schedule.OwnerUserId), cancellationToken);
        else if (jobType == LyricsRefreshService.Type)
            await _queue.EnqueueInExistingTransactionAsync(context, new DurableJobEnqueueRequest<LyricsRefreshRequest>(
                jobType, idempotencyKey, new LyricsRefreshRequest(), OwnerUserId: null, MaxDeferrals: 10000,
                CorrelationId: correlationId), cancellationToken);
        else if (UpkeepSchedules.IsUpkeep(jobType))
            await _queue.EnqueueInExistingTransactionAsync(context, new DurableJobEnqueueRequest<object>(
                jobType, idempotencyKey, new { }, OwnerUserId: null, MaxAttempts: 1, CorrelationId: correlationId), cancellationToken);
        else if (health != null)
            await _queue.EnqueueInExistingTransactionAsync(context, new DurableJobEnqueueRequest<HealthSmokeJobPayload>(
                HealthSmokeService.JobType, idempotencyKey, new(schedule.Id, health.Revision), schedule.OwnerUserId,
                MaxAttempts: 1), cancellationToken);
        return true;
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
