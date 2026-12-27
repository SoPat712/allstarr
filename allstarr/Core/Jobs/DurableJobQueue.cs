using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Jobs;

public sealed record DurableJobEnqueueRequest<T>(
    string Type,
    string IdempotencyKey,
    T Payload,
    Guid? OwnerUserId = null,
    int Priority = 0,
    int? MaxAttempts = null,
    DateTimeOffset? AvailableAt = null,
    int? MaxDeferrals = null,
    Guid? ProviderAccountId = null,
    string? Capability = null,
    string? CorrelationId = null);

public sealed record DurableJobEnqueueResult(Guid JobId, bool Created);

public sealed class DurableJobExecutionChangedException() : InvalidOperationException("The execution is no longer current for this job.");

public sealed record DurableJobClaim(
    Guid JobId,
    int AttemptNumber,
    string Type,
    JsonElement Payload,
    Guid? OwnerUserId,
    Guid? ProviderAccountId,
    string? ProviderCapability,
    JsonElement PolicySnapshot,
    string CorrelationId,
    string? RequestFingerprint = null,
    DateTimeOffset? FirstStartedAt = null);

public enum DurableJobCompletionKind
{
    Succeeded,
    Retry,
    Failed,
    Deferred,
    Cancelled
}

public sealed record DurableJobCompletion(
    DurableJobCompletionKind Kind,
    string? ErrorCode = null,
    string? SafeMessage = null,
    TimeSpan? RetryDelay = null,
    bool IsContinuation = false,
    bool UseDeferralBackoff = false)
{
    /// <summary>A source inside the job took too long to answer; its retries are spaced in minutes, not seconds.</summary>
    internal const string TimedOutCode = "handler_timeout";

    public static DurableJobCompletion Success() => new(DurableJobCompletionKind.Succeeded);
    public static DurableJobCompletion Retry(string code, string? message, TimeSpan? delay = null) =>
        new(DurableJobCompletionKind.Retry, code, message, delay);
    public static DurableJobCompletion Failure(string code, string? message) =>
        new(DurableJobCompletionKind.Failed, code, message);
    public static DurableJobCompletion Defer(string code, string? message, TimeSpan? delay = null, bool useBackoff = false) =>
        new(DurableJobCompletionKind.Deferred, code, message, delay, UseDeferralBackoff: useBackoff);
    public static DurableJobCompletion Continue(TimeSpan delay) =>
        new(DurableJobCompletionKind.Deferred, RetryDelay: delay, IsContinuation: true);
    public static DurableJobCompletion Cancelled() => new(DurableJobCompletionKind.Cancelled);

    // Waiting for a known moment never spends the failure budget, and its reason stays readable on the job until it
    // runs again. A planned wait, such as a download's turn on a paced account, spends no deferral either; a wait for
    // a paused service does, so work for a service that never comes back stops in the end.
    public static DurableJobCompletion WaitUntil(string code, string? message, DateTimeOffset until, bool countsDeferral = false) =>
        new(DurableJobCompletionKind.Deferred, code, message) { WaitingUntil = until, CountsDeferral = countsDeferral };

    public DateTimeOffset? WaitingUntil { get; init; }
    public bool CountsDeferral { get; init; }
}

public sealed record DurableJobProgressUpdate(
    string Stage,
    string Message,
    int? Completed = null,
    int? Total = null,
    string? Provider = null,
    string? Playlist = null,
    string? Track = null,
    string? DeferralReason = null,
    double? ThroughputPerSecond = null);

public sealed partial class DurableJobQueue
{
    private readonly IDbContextFactory<AllstarrDbContext> _contextFactory;
    private readonly DurableJobOptions _options;
    private readonly JobPayloadPolicy _payloadPolicy;
    private readonly IPlatformClock _clock;
    private readonly DurableJobContextAuthorizer _contextAuthorizer;

    private readonly allstarr.Core.ClientEvents.IClientEventChanges? _clientEvents;

    public DurableJobQueue(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        DurableJobOptions options,
        JobPayloadPolicy payloadPolicy,
        IPlatformClock clock,
        DurableJobContextAuthorizer? contextAuthorizer = null,
        allstarr.Core.ClientEvents.IClientEventChanges? clientEvents = null)
    {
        _clientEvents = clientEvents;
        _contextFactory = contextFactory;
        _options = options;
        _payloadPolicy = payloadPolicy;
        _clock = clock;
        _contextAuthorizer = contextAuthorizer ?? new DurableJobContextAuthorizer(
            contextFactory);
    }

    public async Task<DurableJobEnqueueResult> EnqueueAsync<T>(
        DurableJobEnqueueRequest<T> request,
        CancellationToken cancellationToken = default)
    {
        ValidateEnqueueRequest(
            request.Type,
            request.IdempotencyKey,
            request.Priority,
            request.MaxAttempts,
            request.MaxDeferrals);
        var payloadJson = _payloadPolicy.SerializeAndValidate(request.Payload);
        var savedContext = await _contextAuthorizer.AuthorizeEnqueueAsync(
            request.OwnerUserId,
            request.ProviderAccountId,
            request.Capability,
            request.CorrelationId,
            cancellationToken, request.Type.Trim().ToLowerInvariant());
        var scopeKey = CreateSavedScopeKey(savedContext);
        var type = request.Type.Trim().ToLowerInvariant();
        var idempotencyKey = request.IdempotencyKey.Trim();
        var now = _clock.UtcNow;
        var maxAttempts = request.MaxAttempts ?? _options.DefaultMaxAttempts;
        var maxDeferrals = request.MaxDeferrals ?? _options.DefaultMaxDeferrals;
        var requestFingerprint = CreateRequestFingerprint(
            payloadJson,
            request.Priority,
            maxAttempts,
            maxDeferrals,
            request.AvailableAt);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await context.Jobs.AsNoTracking().SingleOrDefaultAsync(
            item => item.ScopeKey == scopeKey &&
                    item.Type == type &&
                    item.IdempotencyKey == idempotencyKey,
            cancellationToken);
        if (existing != null)
        {
            EnsureIdempotentRequestMatches(existing, savedContext, requestFingerprint);
            return new DurableJobEnqueueResult(existing.Id, false);
        }

        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = new DurableJobRecord
        {
            Id = Guid.CreateVersion7(),
            ScopeKey = scopeKey,
            OwnerUserId = savedContext.OwnerUserId,
            ProviderAccountId = savedContext.ProviderAccountId,
            ProviderCapability = savedContext.ProviderCapability,
            PolicySnapshotJson = savedContext.PolicySnapshotJson,
            RequestFingerprint = requestFingerprint,
            CorrelationId = savedContext.CorrelationId,
            Type = type,
            PayloadJson = payloadJson,
            IdempotencyKey = idempotencyKey,
            State = DurableJobState.Pending,
            Priority = request.Priority,
            MaxAttempts = maxAttempts,
            MaxDeferrals = maxDeferrals,
            AvailableAt = request.AvailableAt ?? now,
            CreatedAt = now,
            UpdatedAt = now
        };
        context.Jobs.Add(job);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new DurableJobEnqueueResult(job.Id, true);
        }
        // Only a duplicate key means another caller enqueued the same work first; any other refusal, such as a busy
        // database, is passed on so callers can retry it.
        catch (DbUpdateException exception) when (DbErrors.IsUniqueViolation(exception))
        {
            await transaction.RollbackAsync(cancellationToken);
            await using var retryContext = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var concurrent = await retryContext.Jobs.AsNoTracking().SingleAsync(
                item => item.ScopeKey == scopeKey &&
                        item.Type == type &&
                        item.IdempotencyKey == idempotencyKey,
                cancellationToken);
            EnsureIdempotentRequestMatches(concurrent, savedContext, requestFingerprint);
            return new DurableJobEnqueueResult(concurrent.Id, false);
        }
    }

    internal async Task<DurableJobEnqueueResult> EnqueueInExistingTransactionAsync<T>(
        AllstarrDbContext context, DurableJobEnqueueRequest<T> request, CancellationToken cancellationToken = default) =>
        (await EnqueueManyInExistingTransactionAsync(context, [request], cancellationToken))[0];

    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        Guid[] ids;
        await using (var read = await _contextFactory.CreateDbContextAsync(cancellationToken))
            ids = await read.Jobs.AsNoTracking().Where(item => item.State == DurableJobState.Running)
                .OrderBy(item => item.Id).Select(item => item.Id).ToArrayAsync(cancellationToken);
        var recovered = 0;
        foreach (var batch in ids.Chunk(25))
        {
            bool changed;
            do
            {
                changed = false;
                await using (var context = await _contextFactory.CreateDbContextAsync(cancellationToken))
                {
                    var candidates = await context.Jobs.AsNoTracking().Where(item => batch.Contains(item.Id) &&
                        item.State == DurableJobState.Running).ToArrayAsync(cancellationToken);
                    var interruptions = new Dictionary<Guid, (long Revision, bool Exhausted)>();
                    foreach (var job in candidates)
                        interruptions[job.Id] = (job.Revision, !job.CancellationRequestedAt.HasValue &&
                            await ConsecutiveInterruptionsAsync(context, job.Id, cancellationToken) + 1 >= _options.MaxConsecutiveInterruptions);
                    if (interruptions.Count == 0) continue;
                    await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                    var interrupted = await context.Jobs.Where(item => batch.Contains(item.Id) && item.State == DurableJobState.Running)
                        .OrderBy(item => item.Id).ToArrayAsync(cancellationToken);
                    foreach (var job in interrupted)
                    {
                        if (!interruptions.TryGetValue(job.Id, out var previous) || previous.Revision != job.Revision)
                        {
                            changed = true;
                            continue;
                        }
                        var cancelled = job.CancellationRequestedAt.HasValue;
                        var exhausted = previous.Exhausted;
                        // A restart does not spend the failure budget, but work that keeps being
                        // interrupted without ever finishing an attempt (for example because it
                        // takes the process down) must stop instead of looping on every restart.
                        job.LastAttemptStartedAt ??= job.StartedAt ?? job.UpdatedAt;
                        job.LastAttemptCompletedAt = now;
                        job.LastAttemptOutcome = cancelled ? "cancelled" : "interrupted";
                        job.LastErrorCode = cancelled ? null : exhausted ? "worker_interrupted_repeatedly" : "worker_interrupted";
                        job.LastErrorMessage = cancelled ? null : exhausted
                            ? "Work was interrupted by restarts too many times in a row and was stopped."
                            : "Work was interrupted by a restart and is ready to resume.";
                        DurableJobHistory.Append(context, job, now);
                        job.State = cancelled ? DurableJobState.Cancelled : exhausted ? DurableJobState.Failed : DurableJobState.Pending;
                        job.CompletedAt = cancelled || exhausted ? now : null;
                        if (!cancelled && !exhausted) job.AvailableAt = now;
                        job.UpdatedAt = now;
                        job.Revision++;
                        recovered++;
                    }
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                await Task.Delay(10, cancellationToken);
            } while (changed);
        }
        return recovered;
    }

    private async Task<int> ConsecutiveInterruptionsAsync(AllstarrDbContext context, Guid jobId,
        CancellationToken cancellationToken)
    {
        var subject = jobId.ToString("D");
        var outcomes = await context.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "job-attempt" && item.SubjectType == "job" && item.SubjectId == subject)
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Take(_options.MaxConsecutiveInterruptions)
            .Select(item => item.Outcome)
            .ToListAsync(cancellationToken);
        return outcomes.TakeWhile(outcome => outcome == "interrupted").Count();
    }

    public async Task<bool> IsExecutionCurrentAsync(DurableJobClaim claim, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Jobs.AsNoTracking().AnyAsync(item => item.Id == claim.JobId &&
            item.State == DurableJobState.Running && item.AttemptCount == claim.AttemptNumber &&
            item.CancellationRequestedAt == null, cancellationToken);
    }

    public async Task<DurableJobClaim?> ClaimNextAsync(
        string workerId,
        IReadOnlyCollection<string>? supportedTypes = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workerId) || workerId.Length > 200)
        {
            throw new ArgumentException("Worker ID is required and must be at most 200 characters.", nameof(workerId));
        }

        var normalizedTypes = supportedTypes?
            .Select(type => type.Trim().ToLowerInvariant())
            .ToArray();
        for (var retry = 0; retry < 3; retry++)
        {
            try
            {
                return await ClaimOnceAsync(normalizedTypes, cancellationToken);
            }
            catch (Exception exception) when (retry < 2 && DbErrors.IsTransientConflict(exception))
            {
            }
        }

        return null;
    }

    private async Task<DurableJobClaim?> ClaimOnceAsync(
        string[]? supportedTypes,
        CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var query = context.Jobs.Where(item =>
            (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled) &&
            item.AvailableAt <= now);
        if (supportedTypes is { Length: > 0 })
        {
            query = query.Where(item => supportedTypes.Contains(item.Type));
        }

        query = query.Where(item => item.Type != allstarr.Core.Downloads.AudioQualityCheckJobHandler.Type ||
            !context.Jobs.Any(running => running.Type == allstarr.Core.Downloads.AudioQualityCheckJobHandler.Type &&
                running.State == DurableJobState.Running));

        var job = await query
            .OrderByDescending(item => item.Priority)
            .ThenBy(item => item.AvailableAt)
            .ThenBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (job == null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        if (job.CancellationRequestedAt.HasValue)
        {
            job.State = DurableJobState.Cancelled;
            job.CompletedAt = now;
            job.UpdatedAt = now;
            job.Revision++;
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        job.AttemptCount++;
        job.State = DurableJobState.Running;
        job.StartedAt ??= now;
        job.LastAttemptStartedAt = now;
        job.LastAttemptCompletedAt = null;
        job.LastAttemptOutcome = "running";
        job.UpdatedAt = now;
        job.Revision++;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        using var payload = JsonDocument.Parse(job.PayloadJson);
        using var policySnapshot = JsonDocument.Parse(job.PolicySnapshotJson);
        return new DurableJobClaim(
            job.Id,
            job.AttemptCount,
            job.Type,
            payload.RootElement.Clone(),
            job.OwnerUserId,
            job.ProviderAccountId,
            job.ProviderCapability,
            policySnapshot.RootElement.Clone(),
            job.CorrelationId,
            job.RequestFingerprint,
            job.StartedAt);
    }

    public Task<DurableJobContextAuthorization> ReauthorizeAsync(
        DurableJobClaim claim,
        CancellationToken cancellationToken = default) =>
        _contextAuthorizer.ReauthorizeAsync(claim, cancellationToken);

    public async Task<bool> ReportProgressAsync(
        DurableJobClaim claim,
        DurableJobProgressUpdate update,
        CancellationToken cancellationToken = default)
    {
        var stage = SafeOperationalText.Sanitize(update.Stage, 100) ?? "progress";
        var message = SafeOperationalText.Sanitize(update.Message, stage == "history-resolution" ? 8000 : 500) ?? "Work is continuing.";
        var provider = SafeOperationalText.Sanitize(update.Provider, 100);
        var playlist = SafeOperationalText.Sanitize(update.Playlist, 300);
        var track = SafeOperationalText.Sanitize(update.Track, 500);
        var deferralReason = SafeOperationalText.Sanitize(update.DeferralReason, 500);
        var throughputPerSecond = update.ThroughputPerSecond is >= 0 and < 10000
            ? update.ThroughputPerSecond
            : null;
        int? total = update.Total.HasValue ? Math.Max(0, update.Total.Value) : null;
        int? completed = update.Completed.HasValue ? Math.Max(0, update.Completed.Value) : null;
        if (total is > 0 && completed > total)
        {
            completed = total;
        }

        var now = _clock.UtcNow;
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var job = await context.Jobs.SingleOrDefaultAsync(
            item => item.Id == claim.JobId &&
                    item.State == DurableJobState.Running &&
                    item.AttemptCount == claim.AttemptNumber &&
                    item.CancellationRequestedAt == null,
            cancellationToken);
        if (job == null)
        {
            return false;
        }

        var currentSnapshot = job.Type == "listening-history.resolve" && stage == "history-resolution";
        var action = currentSnapshot ? "history-resolution-current" : stage;
        var subjectId = job.Id.ToString("D");
        var progress = currentSnapshot
            ? await context.AuditEvents.SingleOrDefaultAsync(item => item.Category == "job-progress" &&
                item.Action == action && item.SubjectType == "job" && item.SubjectId == subjectId &&
                item.ActorUserId == job.OwnerUserId, cancellationToken)
            : null;
        if (progress == null)
        {
            progress = new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = job.OwnerUserId,
                Category = "job-progress",
                Action = action,
                Outcome = "running",
                CorrelationId = job.CorrelationId,
                SubjectType = "job",
                SubjectId = subjectId
            };
            context.AuditEvents.Add(progress);
        }
        progress.DetailsJson = JsonSerializer.Serialize(new
        {
            jobId = job.Id,
            attempt = job.AttemptCount,
            stage,
            message,
            completed,
            total,
            provider,
            playlist,
            track,
            deferralReason,
            throughputPerSecond,
            currentSnapshot
        });
        progress.CreatedAt = now;
        await context.SaveChangesAsync(cancellationToken);
        if (_clientEvents != null && job.Type == allstarr.Core.Favorites.FavoriteActionPipeline.JobType)
            await _clientEvents.KeepProgressAsync(job.Id, total > 0 && completed.HasValue ? (double)completed.Value / total.Value : null);
        return true;
    }

    public async Task CompleteAsync(
        DurableJobClaim claim,
        DurableJobCompletion completion,
        CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var job = await context.Jobs.SingleAsync(item => item.Id == claim.JobId, cancellationToken);
        if (job.State != DurableJobState.Running ||
            job.AttemptCount != claim.AttemptNumber)
        {
            throw new DurableJobExecutionChangedException();
        }

        var effectiveKind = job.CancellationRequestedAt.HasValue
            ? DurableJobCompletionKind.Cancelled
            : completion.Kind;
        var errorCode = SafeOperationalText.Sanitize(completion.ErrorCode, 100);
        var safeMessage = SafeOperationalText.Sanitize(completion.SafeMessage);
        if (effectiveKind != DurableJobCompletionKind.Cancelled && claim.RequestFingerprint != null &&
            job.RequestFingerprint != claim.RequestFingerprint)
        {
            effectiveKind = DurableJobCompletionKind.Succeeded;
            errorCode = null;
            safeMessage = null;
        }
        var continuation = effectiveKind == DurableJobCompletionKind.Deferred && completion.IsContinuation;
        switch (effectiveKind)
        {
            case DurableJobCompletionKind.Succeeded:
                if (claim.RequestFingerprint != null && job.RequestFingerprint != claim.RequestFingerprint)
                {
                    job.State = DurableJobState.Pending;
                    job.AvailableAt = now;
                    job.LastAttemptOutcome = "superseded";
                    break;
                }
                job.State = DurableJobState.Succeeded;
                job.CompletedAt = now;
                job.LastAttemptOutcome = "succeeded";
                break;
            case DurableJobCompletionKind.Cancelled:
                job.State = DurableJobState.Cancelled;
                job.CompletedAt = now;
                job.LastAttemptOutcome = "cancelled";
                break;
            case DurableJobCompletionKind.Retry:
                job.FailureCount++;
                if (job.FailureCount < job.MaxAttempts)
                {
                    job.State = DurableJobState.RetryScheduled;
                    job.AvailableAt = now.Add(completion.RetryDelay ?? (completion.ErrorCode == DurableJobCompletion.TimedOutCode
                        ? TimeoutRetryDelay(job.FailureCount) : RetryDelay(job.FailureCount)));
                    job.LastAttemptOutcome = "retry_scheduled";
                }
                else
                {
                    job.State = DurableJobState.Failed;
                    job.CompletedAt = now;
                    job.LastAttemptOutcome = "failed";
                }
                break;
            case DurableJobCompletionKind.Deferred:
                if (completion.WaitingUntil is { } waitingUntil)
                {
                    if (completion.CountsDeferral && ++job.DeferralCount > job.MaxDeferrals)
                    {
                        job.State = DurableJobState.Failed;
                        job.CompletedAt = now;
                        job.LastAttemptOutcome = "failed";
                        errorCode = "deferral_limit_exceeded";
                        safeMessage = "The job remained blocked beyond its configured deferral budget.";
                        break;
                    }
                    job.State = DurableJobState.RetryScheduled;
                    job.AvailableAt = waitingUntil > now ? waitingUntil : now;
                    // A service that stays down is asked less and less often, so the budget outlasts a long outage.
                    if (completion.CountsDeferral && now.Add(RetryDelay(job.DeferralCount)) is var later && later > job.AvailableAt)
                        job.AvailableAt = later;
                    job.LastAttemptOutcome = "deferred";
                    break;
                }
                if (continuation)
                {
                    job.State = DurableJobState.RetryScheduled;
                    job.AvailableAt = now.Add(completion.RetryDelay ?? TimeSpan.Zero);
                    job.LastAttemptOutcome = "deferred";
                    job.DeferralCount = 0;
                    errorCode = null;
                    safeMessage = null;
                    break;
                }
                if (completion.UseDeferralBackoff)
                    job.MaxDeferrals = Math.Min(job.MaxDeferrals, _options.DefaultMaxDeferrals);
                job.DeferralCount++;
                if (job.DeferralCount <= job.MaxDeferrals)
                {
                    job.State = DurableJobState.RetryScheduled;
                    var delay = completion.RetryDelay ?? (completion.UseDeferralBackoff
                        ? TimeSpan.Zero : TimeSpan.FromMinutes(5));
                    if (completion.UseDeferralBackoff && RetryDelay(job.DeferralCount) > delay)
                        delay = RetryDelay(job.DeferralCount);
                    job.AvailableAt = now.Add(delay);
                    job.LastAttemptOutcome = "deferred";
                }
                else
                {
                    job.State = DurableJobState.Failed;
                    job.CompletedAt = now;
                    job.LastAttemptOutcome = "failed";
                    errorCode = "deferral_limit_exceeded";
                    safeMessage = "The job remained blocked beyond its configured deferral budget.";
                }
                break;
            default:
                if (effectiveKind == DurableJobCompletionKind.Failed)
                {
                    job.FailureCount++;
                }
                job.State = DurableJobState.Failed;
                job.CompletedAt = now;
                job.LastAttemptOutcome = "failed";
                break;
        }

        job.LastAttemptCompletedAt = now;
        job.LastErrorCode = errorCode;
        job.LastErrorMessage = safeMessage;
        job.UpdatedAt = now;
        job.Revision++;
        if (!continuation) DurableJobHistory.Append(context, job, now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> RequestCancellationAsync(
        Guid jobId,
        Guid? ownerUserId,
        CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var job = await context.Jobs.SingleOrDefaultAsync(
            item => item.Id == jobId && item.OwnerUserId == ownerUserId,
            cancellationToken);
        if (job == null)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (job.State == DurableJobState.Cancelled && job.CancellationRequestedAt.HasValue)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        if (job.State is DurableJobState.Succeeded or DurableJobState.Failed or DurableJobState.Cancelled)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        if (job.CancellationRequestedAt.HasValue)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        job.CancellationRequestedAt = now;
        if (job.State is DurableJobState.Pending or DurableJobState.RetryScheduled)
        {
            job.State = DurableJobState.Cancelled;
            job.CompletedAt = now;
        }

        job.UpdatedAt = now;
        job.Revision++;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static void ValidateEnqueueRequest(
        string type,
        string idempotencyKey,
        int priority,
        int? maxAttempts,
        int? maxDeferrals)
    {
        if (string.IsNullOrWhiteSpace(type) || type.Length > 200)
        {
            throw new ArgumentException("Job type is required and must be at most 200 characters.", nameof(type));
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 300)
        {
            throw new ArgumentException(
                "Job idempotency key is required and must be at most 300 characters.",
                nameof(idempotencyKey));
        }

        if (priority is < -1000 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(priority));
        }

        if (maxAttempts is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }


        if (maxDeferrals is < 1 or > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDeferrals));
        }
    }

    private static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(attempt, 8))));

    // A source too slow to answer is rarely quick again seconds later: 30 s, then 1, 2, 4 and 8 minutes, and at most 10.
    private static TimeSpan TimeoutRetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 8))));

    private static void EnsureIdempotentRequestMatches(
        DurableJobRecord existing,
        DurableJobSavedContext requested,
        string requestFingerprint)
    {
        // Correlation IDs identify individual requests and are intentionally not part of the semantic
        // idempotency context. All authorization, account and policy fields must match exactly.
        if (existing.OwnerUserId != requested.OwnerUserId ||
            existing.ProviderAccountId != requested.ProviderAccountId ||
            !string.Equals(existing.ProviderCapability, requested.ProviderCapability, StringComparison.Ordinal) ||
            !string.Equals(existing.PolicySnapshotJson, requested.PolicySnapshotJson, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The idempotency key is already bound to a different durable job execution context.");
        }

        if (!string.Equals(
                existing.RequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The idempotency key is already bound to a different durable job request payload or execution policy.");
        }
    }

    private static string CreateRequestFingerprint(
        string canonicalPayloadJson,
        int priority,
        int maxAttempts,
        int maxDeferrals,
        DateTimeOffset? availableAt)
    {
        using var payload = JsonDocument.Parse(canonicalPayloadJson);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("payload");
            payload.RootElement.WriteTo(writer);
            writer.WriteNumber("priority", priority);
            writer.WriteNumber("maxAttempts", maxAttempts);
            writer.WriteNumber("maxDeferrals", maxDeferrals);
            if (availableAt.HasValue)
            {
                writer.WriteString("availableAt", availableAt.Value.ToUniversalTime());
            }
            else
            {
                writer.WriteNull("availableAt");
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    internal static string CreateUserScopeKey(Guid ownerUserId) =>
        $"user:{ownerUserId:N}";

    private static string CreateSavedScopeKey(DurableJobSavedContext context) =>
        context.OwnerUserId is { } user ? CreateUserScopeKey(user)
        : context.ProviderAccountId is { } account ? $"account:{account:N}" : "system:managed-storage";
}
