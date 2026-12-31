using allstarr.Core.Caching;

namespace allstarr.Tests;

public sealed class ApplicationCacheRequestCoalescerTests
{
    [Fact]
    public async Task ConcurrentRequests_RunOneFetch()
    {
        var metrics = new ApplicationCacheActivityMetrics();
        var coalescer = new ApplicationCacheRequestCoalescer(metrics);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        async Task<string> Fetch()
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task;
            return "page";
        }

        var requests = Enumerable.Range(0, 8)
            .Select(_ => coalescer.RunAsync("playlist:discovery:fixture", Fetch, CancellationToken.None))
            .ToArray();
        await started.Task;
        release.SetResult();

        Assert.All(await Task.WhenAll(requests), value => Assert.Equal("page", value));
        Assert.Equal(1, calls);
        Assert.Equal(7, metrics.Snapshot().CoalescedRequests);
    }

    [Fact]
    public async Task SomebodyLeavingDoesNotStartTheFetchAgainForTheNext()
    {
        var coalescer = new ApplicationCacheRequestCoalescer(new());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<string> Fetch()
        {
            calls++;
            await release.Task;
            return "page";
        }

        var first = coalescer.RunAsync("page", Fetch, CancellationToken.None);
        using var leaving = new CancellationTokenSource();
        var second = coalescer.RunAsync("page", Fetch, leaving.Token);
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        var third = coalescer.RunAsync("page", Fetch, CancellationToken.None);
        release.SetResult();

        Assert.Equal(["page", "page"], await Task.WhenAll(first, third));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TheFirstCallerLeavingDoesNotFailTheOthers()
    {
        var coalescer = new ApplicationCacheRequestCoalescer(new());
        using var leaving = new CancellationTokenSource();
        var first = coalescer.RunAsync("page", () => Page(leaving.Token), leaving.Token);
        var second = coalescer.RunAsync("page", () => Task.FromResult("page"), CancellationToken.None);
        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal("page", await second);

        static async Task<string> Page(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "never";
        }
    }
}
