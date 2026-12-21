using System.Data;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Jobs;

public sealed partial class DurableJobQueue
{
    // Work that a run redoes in full for one listener's service account, such as preparing its service playlists,
    // needs only one job waiting at a time. A request joins the job already waiting instead of queuing a copy beside
    // it; a running job can still have one waiting behind it, which is how it carries on. An idempotency key that was
    // already used returns its job, as with any other enqueue.
    internal async Task<DurableJobEnqueueResult> EnqueueOneWaitingPerAccountAsync<T>(
        DurableJobEnqueueRequest<T> request, CancellationToken cancellationToken = default)
    {
        ValidateEnqueueRequest(request.Type, request.IdempotencyKey, request.Priority, request.MaxAttempts, request.MaxDeferrals);
        if (request.OwnerUserId == null || request.ProviderAccountId == null)
            throw new ArgumentException("Work kept to one job per account needs its listener and account.", nameof(request));
        var payloadJson = _payloadPolicy.SerializeAndValidate(request.Payload);
        var type = request.Type.Trim().ToLowerInvariant();
        var saved = await _contextAuthorizer.AuthorizeEnqueueAsync(request.OwnerUserId, request.ProviderAccountId,
            request.Capability, request.CorrelationId, cancellationToken, type);
        var scopeKey = CreateSavedScopeKey(saved);
        var idempotencyKey = request.IdempotencyKey.Trim();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var used = await db.Jobs.AsNoTracking().Where(job => job.ScopeKey == scopeKey && job.Type == type &&
                    job.IdempotencyKey == idempotencyKey).Select(job => (Guid?)job.Id).FirstOrDefaultAsync(cancellationToken);
                if (used is { } usedId)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(usedId, false);
                }
                var waiting = await db.Jobs.Where(job => job.ScopeKey == scopeKey && job.Type == type &&
                        job.ProviderAccountId == saved.ProviderAccountId && job.CancellationRequestedAt == null &&
                        (job.State == DurableJobState.Pending || job.State == DurableJobState.RetryScheduled))
                    .OrderBy(job => job.AvailableAt).ThenBy(job => job.CreatedAt).ThenBy(job => job.Id).FirstOrDefaultAsync(cancellationToken);
                DurableJobEnqueueResult result;
                if (waiting == null)
                    result = await EnqueueInExistingTransactionAsync(db, request, cancellationToken);
                else
                {
                    var now = _clock.UtcNow;
                    var due = request.AvailableAt ?? now;
                    // A job queued after the requested work fell due already covers it. One queued before it doesn't,
                    // so when it would run later it takes the requested work and runs then instead.
                    var moved = waiting.CreatedAt < due && due < waiting.AvailableAt;
                    if (moved)
                    {
                        waiting.PayloadJson = payloadJson;
                        waiting.AvailableAt = due;
                    }
                    // The job carries the context authorized just now, so it never runs on an older policy.
                    if (moved || waiting.PolicySnapshotJson != saved.PolicySnapshotJson || waiting.ProviderCapability != saved.ProviderCapability)
                    {
                        waiting.ProviderCapability = saved.ProviderCapability;
                        waiting.PolicySnapshotJson = saved.PolicySnapshotJson;
                        waiting.RequestFingerprint = CreateRequestFingerprint(waiting.PayloadJson, waiting.Priority,
                            waiting.MaxAttempts, waiting.MaxDeferrals, waiting.AvailableAt);
                        waiting.UpdatedAt = now;
                        waiting.Revision++;
                    }
                    result = new(waiting.Id, false);
                }
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (Exception error) when (attempt < 2 && DbErrors.IsTransientConflict(error)) { }
        }
    }
}
