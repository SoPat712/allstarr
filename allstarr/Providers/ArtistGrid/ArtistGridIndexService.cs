using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Providers.ArtistGrid;

/// <param name="State"><c>not_built</c>, <c>building</c> (an earlier index stays in use meanwhile) or <c>built</c>.</param>
/// <param name="StoredLists">Lists on disk, those of an unfinished build included; the next build goes on from them.</param>
public sealed record ArtistGridIndexStatus(string State, ArtistGridBuiltIndex? Index, ArtistGridIndexBuild? Build,
    ArtistGridIndexLastBuild? LastBuild, int StoredLists, long Bytes);

/// <param name="UnreadLists">Lists ArtistGrid did not supply in the build; an earlier copy of one stays in use.</param>
public sealed record ArtistGridBuiltIndex(DateTimeOffset BuiltAt, int Lists, int Songs, int UnreadLists, bool SizeLimitReached);

/// <param name="Done">Null until the job has reported, for example while it waits for its turn.</param>
public sealed record ArtistGridIndexBuild(Guid JobId, bool Refresh, bool Cancelling, int? Done, int? Total, string? Message,
    DateTimeOffset? StartedAt);

/// <param name="State"><c>succeeded</c>, <c>failed</c> or <c>cancelled</c>.</param>
public sealed record ArtistGridIndexLastBuild(string State, DateTimeOffset At, string? Code, string? Message);

/// <summary>Starts, describes and removes the stored ArtistGrid index for an administrator. Nothing else starts a build.</summary>
public sealed class ArtistGridIndexService(ArtistGridStoredLists store, DurableJobQueue jobs,
    IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock)
{
    // Starting and deleting take turns, so a build can't start on files that are being deleted.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Queues a build, or returns the one that is already queued or running.</summary>
    public async Task<Guid> StartAsync(Guid administrator, bool refresh, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await ActiveAsync(cancellationToken) is { CancellationRequestedAt: null } active) return active.Id;
            return (await jobs.EnqueueAsync(new DurableJobEnqueueRequest<ArtistGridIndexPayload>(ArtistGridIndexJobHandler.Type,
                $"artistgrid-index:{clock.UtcNow.UtcTicks}", new(refresh), administrator, Priority: -100, MaxAttempts: 3),
                cancellationToken)).JobId;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Deletes the stored index, or answers false while a build is queued or running.</summary>
    public async Task<bool> DeleteAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // A cancelled build counts until it has stopped, since it may still be writing a list.
            if (await ActiveAsync(cancellationToken) != null) return false;
            await store.DeleteAsync(cancellationToken);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<ArtistGridIndexStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var active = await ActiveAsync(cancellationToken);
        var index = await store.GetIndexAsync();
        var (lists, bytes) = store.Measure();
        return new(active != null ? "building" : index != null ? "built" : "not_built",
            index == null ? null : new(index.BuiltAt, index.Lists, index.Songs, index.UnreadLists, index.SizeLimitReached),
            active == null ? null : await DescribeAsync(active, cancellationToken),
            await LastAsync(cancellationToken), lists, bytes);
    }

    private async Task<ArtistGridIndexBuild> DescribeAsync(DurableJobRecord job, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var subject = job.Id.ToString("D");
        var details = await db.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "job-progress" && item.SubjectType == "job" && item.SubjectId == subject)
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Select(item => item.DetailsJson).FirstOrDefaultAsync(cancellationToken);
        var progress = details == null ? null : JsonSerializer.Deserialize<Progress>(details, JsonSerializerOptions.Web);
        var refresh = JsonSerializer.Deserialize<ArtistGridIndexPayload>(job.PayloadJson)?.Refresh == true;
        return new(job.Id, refresh, job.CancellationRequestedAt != null, progress?.Completed, progress?.Total, progress?.Message, job.StartedAt);
    }

    private async Task<ArtistGridIndexLastBuild?> LastAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs.AsNoTracking().Where(item => item.Type == ArtistGridIndexJobHandler.Type && item.CompletedAt != null)
            .OrderByDescending(item => item.CompletedAt).FirstOrDefaultAsync(cancellationToken);
        return job == null ? null : new(job.State.ToString().ToLowerInvariant(), job.CompletedAt!.Value,
            SafeOperationalText.Sanitize(job.LastErrorCode, 100), SafeOperationalText.Sanitize(job.LastErrorMessage, 500));
    }

    private async Task<DurableJobRecord?> ActiveAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Jobs.AsNoTracking().Where(item => item.Type == ArtistGridIndexJobHandler.Type &&
                (item.State == DurableJobState.Pending || item.State == DurableJobState.Running || item.State == DurableJobState.RetryScheduled))
            .OrderBy(item => item.CancellationRequestedAt != null).ThenBy(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
    }

    private sealed record Progress(string? Message, int? Completed, int? Total);
}
