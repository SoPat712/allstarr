using System.Data;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApiV2;

/// <param name="UserId">The administrator who asked.</param>
/// <param name="NewOnly">Only the albums no check has looked at yet.</param>
public sealed record LibraryAlbumReviewPayload(Guid UserId, bool NewOnly = false);

/// <summary>
/// Looks for the library's albums on the services, one at a time with a pause between them, so the dashboard can show
/// which are linked and ask about the rest. What each check saves is its progress: after a restart the next album is
/// the next one without a result.
/// </summary>
public sealed class LibraryAlbumReviewJob(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs, IBackendLibraryAccessResolver libraryAccess) : IDurableJobHandler
{
    public const string Type = "library-album.review";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    public string JobType => Type;

    /// <summary>Whether a check is going on, and otherwise why the last one stopped before it was done.</summary>
    public async Task<(bool Running, string? Problem)> StateAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        if (await Active(db).AnyAsync(token)) return (true, null);
        var last = await db.Jobs.AsNoTracking().Where(job => job.Type == Type).OrderByDescending(job => job.Id)
            .Select(job => new { job.State, job.LastErrorMessage }).FirstOrDefaultAsync(token);
        return (false, last?.State == DurableJobState.Failed ? last.LastErrorMessage ?? "The check failed." : null);
    }

    private static IQueryable<DurableJobRecord> Active(AllstarrDbContext db) => db.Jobs.AsNoTracking().Where(job => job.Type == Type &&
        (job.State == DurableJobState.Pending || job.State == DurableJobState.Running || job.State == DurableJobState.RetryScheduled));

    public async Task<(bool Queued, bool Running)> RequestAsync(Guid owner, bool newOnly, CancellationToken token)
    {
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context?.Principal?.IsAdministrator != true)
            throw new UnauthorizedAccessException("An administrator is required to review library albums.");
        if (!access.Access.Succeeded) throw new BackendLibraryAccessException(access.Access);
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            if (await Active(db).AnyAsync(token)) return (false, true);
            var result = await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<LibraryAlbumReviewPayload>(
                Type, $"library-albums:{Guid.CreateVersion7():N}", new(owner, newOnly), owner, Priority: -60, CorrelationId: "library-album-review"), token);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return (result.Created, !result.Created);
        }
        finally { Gate.Release(); }
    }

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        LibraryAlbumReviewPayload? payload;
        try { payload = execution.Claim.Payload.Deserialize<LibraryAlbumReviewPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload == null || payload.UserId == Guid.Empty || execution.Claim.OwnerUserId != payload.UserId)
            return DurableJobCompletion.Failure("library_album_review_invalid", "The saved album review request is invalid.");
        var access = await libraryAccess.ResolveUserAsync(payload.UserId, token);
        if (access.Context?.Principal?.IsAdministrator != true)
            return DurableJobCompletion.Failure("library_album_review_denied", "The album review administrator is unavailable.");
        if (!access.Access.Succeeded)
        {
            var error = new BackendLibraryAccessException(access.Access);
            return error.Retryable ? DurableJobCompletion.Defer(error.ErrorCode, error.Message, TimeSpan.FromSeconds(30))
                : DurableJobCompletion.Failure(error.ErrorCode, error.Message);
        }
        if (!await jobs.IsExecutionCurrentAsync(execution.Claim, token)) return DurableJobCompletion.Cancelled();
        DateTimeOffset started;
        await using (var db = await factory.CreateDbContextAsync(token))
            started = await db.Jobs.AsNoTracking().Where(job => job.Id == execution.Claim.JobId).Select(job => job.CreatedAt).SingleAsync(token);
        await using var scope = execution.Services.CreateAsyncScope();
        var review = scope.ServiceProvider.GetRequiredService<LibraryAlbumReview>();
        var (left, done) = await review.DueAsync(access.Context, started, payload.NewOnly, token);
        if (left.Count == 0) return DurableJobCompletion.Success();
        await review.CheckOneAsync(access.Context, left[0], token);
        await execution.ReportProgressAsync(new("reviewing", $"Checked {done + 1} of {done + left.Count} library albums.", done + 1, done + left.Count), token);
        return left.Count > 1 ? DurableJobCompletion.Continue(Interval) : DurableJobCompletion.Success();
    }
}
