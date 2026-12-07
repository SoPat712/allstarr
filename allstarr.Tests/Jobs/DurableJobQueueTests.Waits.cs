using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class DurableJobQueueTests
{
    [Fact]
    public async Task APlannedWaitRunsAtItsTimeWithoutSpendingFailuresOrDeferrals()
    {
        var enqueued = await _queue.EnqueueAsync(new DurableJobEnqueueRequest<object>(
            "provider.download", "planned-wait", new { trackId = "fixture" }, _userId, MaxAttempts: 1, MaxDeferrals: 1));
        var until = _clock.UtcNow.AddHours(5);
        for (var turn = 0; turn < 3; turn++)
        {
            var claim = (await _queue.ClaimNextAsync($"worker-{turn}"))!;
            await _queue.CompleteAsync(claim, DurableJobCompletion.WaitUntil("managed_download_waiting_turn",
                "Waiting its turn on Qobuz.", until));
            Assert.Null(await _queue.ClaimNextAsync("early"));
            _clock.Advance(TimeSpan.FromHours(5));
            until = _clock.UtcNow.AddHours(5);
        }

        await using var context = await _factory.CreateDbContextAsync();
        var job = await context.Jobs.SingleAsync(item => item.Id == enqueued.JobId);
        Assert.Equal(DurableJobState.RetryScheduled, job.State);
        Assert.Equal(0, job.FailureCount);
        Assert.Equal(0, job.DeferralCount);
        Assert.Equal("deferred", job.LastAttemptOutcome);
        Assert.Equal("Waiting its turn on Qobuz.", job.LastErrorMessage);
    }

    [Fact]
    public async Task ACountedWaitStopsTheJobOnceItsDeferralsAreSpent()
    {
        var enqueued = await _queue.EnqueueAsync(new DurableJobEnqueueRequest<object>(
            "provider.download", "counted-wait", new { trackId = "fixture" }, _userId, MaxAttempts: 3, MaxDeferrals: 1));
        var first = (await _queue.ClaimNextAsync("worker-a"))!;
        await _queue.CompleteAsync(first, DurableJobCompletion.WaitUntil("managed_download_provider_paused",
            "The service is paused.", _clock.UtcNow.AddMinutes(2), countsDeferral: true));
        _clock.Advance(TimeSpan.FromMinutes(2));
        var second = (await _queue.ClaimNextAsync("worker-b"))!;
        await _queue.CompleteAsync(second, DurableJobCompletion.WaitUntil("managed_download_provider_paused",
            "The service is paused.", _clock.UtcNow.AddMinutes(2), countsDeferral: true));

        await using var context = await _factory.CreateDbContextAsync();
        var job = await context.Jobs.SingleAsync(item => item.Id == enqueued.JobId);
        Assert.Equal(DurableJobState.Failed, job.State);
        Assert.Equal(0, job.FailureCount);
        Assert.Equal("deferral_limit_exceeded", job.LastErrorCode);
    }
}
