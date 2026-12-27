using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed partial class DurableJobQueueTests
{
    // An HTTP client that gives up on a slow source throws a cancellation of its own. Nobody asked the job to stop, so
    // the job must retry like any other source failure instead of ending as if the listener had cancelled it.
    [Fact]
    public async Task Worker_RetriesAHandlerWhoseSourceTimedOutInsteadOfCancellingTheJob()
    {
        _options.PollIntervalMilliseconds = 25;
        var queued = await Enqueue("timing-out", "source-timeout");
        var storageState = new DurableStorageState(StorageOptions());
        storageState.Set(DurableStorageReadiness.Ready, "fixture");
        await using var services = new ServiceCollection().BuildServiceProvider();
        var handler = new TimingOutHandler();
        var worker = new DurableJobWorker(_queue, _options, storageState, services, [handler],
            NullLogger<DurableJobWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await WaitForState(queued.JobId, DurableJobState.RetryScheduled);
        await worker.StopAsync(CancellationToken.None);

        await using var context = await _factory.CreateDbContextAsync();
        var job = await context.Jobs.SingleAsync(item => item.Id == queued.JobId);
        Assert.Null(job.CancellationRequestedAt);
        Assert.Null(job.CompletedAt);
        Assert.Equal(1, job.FailureCount);
        Assert.Equal("handler_timeout", job.LastErrorCode);
        Assert.Equal("retry_scheduled", job.LastAttemptOutcome);
    }

    [Fact]
    public async Task Timeouts_WaitLongerEachTimeWhileOtherFailuresKeepTheirShortWait()
    {
        async Task<TimeSpan> Wait(string key, string code, int failures)
        {
            var queued = await Enqueue("waits", key);
            var claim = (await _queue.ClaimNextAsync("process", ["waits"]))!;
            await using (var before = await _factory.CreateDbContextAsync())
            {
                var job = await before.Jobs.SingleAsync(item => item.Id == queued.JobId);
                job.FailureCount = failures - 1;
                job.MaxAttempts = 20;
                await before.SaveChangesAsync();
            }
            var now = _clock.UtcNow;
            await _queue.CompleteAsync(claim, DurableJobCompletion.Retry(code, "Too slow."));
            await using var context = await _factory.CreateDbContextAsync();
            return (await context.Jobs.SingleAsync(item => item.Id == queued.JobId)).AvailableAt - now;
        }

        Assert.Equal(TimeSpan.FromSeconds(30), await Wait("first", DurableJobCompletion.TimedOutCode, 1));
        Assert.Equal(TimeSpan.FromMinutes(1), await Wait("second", DurableJobCompletion.TimedOutCode, 2));
        Assert.Equal(TimeSpan.FromMinutes(4), await Wait("fourth", DurableJobCompletion.TimedOutCode, 4));
        Assert.Equal(TimeSpan.FromMinutes(10), await Wait("tenth", DurableJobCompletion.TimedOutCode, 10));
        Assert.Equal(TimeSpan.FromSeconds(2), await Wait("other", "source_busy", 1));
    }

    private sealed class TimingOutHandler : IDurableJobHandler
    {
        public string JobType => "timing-out";

        public Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                new TimeoutException("The operation was canceled."));
    }
}
