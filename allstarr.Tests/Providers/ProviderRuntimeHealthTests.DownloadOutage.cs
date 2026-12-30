using allstarr.Providers.Contracts;

namespace allstarr.Tests;

public sealed partial class ProviderRuntimeHealthTests
{
    [Fact]
    public void ADownloadSourceThatKeepsFailingPausesLongerEachTimeUpToFifteenMinutes()
    {
        var store = Store();
        var key = Key(capability: "download");
        TimeSpan Fail()
        {
            for (var index = 0; index < 3; index++) store.Record(key, 1, false, 10, "transient-failure");
            var paused = store.Get(key, 1)!.RetryAfter!.Value - _clock.UtcNow;
            _clock.UtcNow += paused + TimeSpan.FromSeconds(1);
            return paused;
        }

        Assert.Equal(TimeSpan.FromSeconds(60), Fail());
        Assert.Equal(TimeSpan.FromSeconds(120), Fail());
        Assert.Equal(TimeSpan.FromSeconds(240), Fail());
        Assert.Equal(TimeSpan.FromSeconds(480), Fail());
        Assert.Equal(TimeSpan.FromMinutes(15), Fail());
        Assert.Equal(TimeSpan.FromMinutes(15), Fail());
        store.Record(key, 1, true, 10, null);
        Assert.Equal(TimeSpan.FromSeconds(60), Fail());
    }

    [Fact]
    public void AStreamingSourceKeepsItsShortPauseAfterRepeatedFailures()
    {
        var store = Store();
        var key = Key(capability: "streaming");
        for (var round = 0; round < 3; round++)
        {
            for (var index = 0; index < 3; index++) store.Record(key, 1, false, 10, "transient-failure");
            var paused = store.Get(key, 1)!.RetryAfter!.Value - _clock.UtcNow;
            Assert.Equal(TimeSpan.FromSeconds(60), paused);
            _clock.UtcNow += paused + TimeSpan.FromSeconds(1);
        }
        Assert.False(store.GetRouteStatus("deezer", _account, ProviderCapabilityKind.Streaming).CircuitOpen);
    }
}
