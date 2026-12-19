using System.Diagnostics;
using System.Net;
using allstarr.Core.Providers;

namespace allstarr.Tests;

public sealed partial class ProviderStatusManagerTests
{
    [Fact]
    public async Task ConnectionCheck_ProbesCapabilitiesSideBySide()
    {
        // Each sign-in request waits until all three account capabilities have asked; checked one after another,
        // the first would give up waiting.
        using var handler = new SideBySideDeezerHandler(expected: 3);
        var manager = CreateManager(new Dictionary<string, string?>(), httpClientFactory: new HandlerHttpClientFactory(handler));
        var accountId = Guid.CreateVersion7();

        var result = await manager.TestManagedProviderConnectionDetailsAsync("deezer", accountId,
            new Dictionary<string, string> { ["arl"] = "fixture-arl-value" });

        Assert.Equal(3, handler.MostAtOnce);
        Assert.True(result.Healthy);
        Assert.True(result.SignInProven);
        var health = result.Statuses.ToDictionary(item => item.Capability, item => item.Health);
        Assert.Equal(ProviderHealthState.Healthy, health[ProviderCapabilities.Metadata]);
        Assert.Equal(ProviderHealthState.Healthy, health[ProviderCapabilities.Playlist]);
        Assert.Equal(ProviderHealthState.Healthy, health[ProviderCapabilities.Streaming]);
        // A download that only answers availability stays neutral.
        Assert.Equal(ProviderHealthState.Unknown, health[ProviderCapabilities.Download]);
    }

    [Fact]
    public async Task ConnectionCheck_FinishesWithinItsLimitWhenOneProbeHangs()
    {
        using var handler = new SideBySideDeezerHandler(expected: 0) { HangSignIn = true };
        var manager = CreateManager(new Dictionary<string, string?>(), httpClientFactory: new HandlerHttpClientFactory(handler));
        manager.ConnectionCheckBudget = TimeSpan.FromMilliseconds(400);
        var accountId = Guid.CreateVersion7();
        var secrets = new Dictionary<string, string> { ["arl"] = "fixture-arl-value" };

        var timer = Stopwatch.StartNew();
        var result = await manager.TestManagedProviderConnectionDetailsAsync("deezer", accountId, secrets)
            .WaitAsync(TimeSpan.FromSeconds(20));
        timer.Stop();

        // The hanging sign-in requests ignore cancellation; the check still answers soon after its limit.
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"The check took {timer.Elapsed}.");
        Assert.False(result.Healthy);
        var statuses = result.Statuses.ToDictionary(item => item.Capability);
        Assert.Equal(ProviderHealthState.Healthy, statuses[ProviderCapabilities.Metadata].Health);
        foreach (var capability in new[] { ProviderCapabilities.Playlist, ProviderCapabilities.Streaming, ProviderCapabilities.Download })
        {
            Assert.Equal(ProviderHealthState.Degraded, statuses[capability].Health);
            Assert.Equal("timeout", statuses[capability].ReasonCode);
            Assert.False(statuses[capability].SignInExpired);
            Assert.Equal("timeout", manager.GetManagedStatus("deezer", capability, accountId, secrets).ReasonCode);
        }
        handler.Release();
    }

    private sealed class SideBySideDeezerHandler(int expected) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _mostAtOnce;
        public bool HangSignIn { get; init; }
        public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

        public void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/ajax/gw-light.php")
                return Json(HttpStatusCode.OK, """{"data":[{"id":3135556}]}""");
            if (HangSignIn)
            {
                // Ignores cancellation on purpose, like a stuck extension.
                await _released.Task;
                throw new HttpRequestException("Fixture released.");
            }
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            do seen = Volatile.Read(ref _mostAtOnce);
            while (now > seen && Interlocked.CompareExchange(ref _mostAtOnce, now, seen) != seen);
            if (now >= expected) _allArrived.TrySetResult();
            try
            {
                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
                return Json(HttpStatusCode.OK, """{"results":{"USER":{"USER_ID":42}}}""");
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        protected override void Dispose(bool disposing)
        {
            Release();
            base.Dispose(disposing);
        }
    }
}
