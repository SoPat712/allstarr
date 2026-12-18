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

    private sealed class TimingOutHandler : IDurableJobHandler
    {
        public string JobType => "timing-out";

        public Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                new TimeoutException("The operation was canceled."));
    }
}
