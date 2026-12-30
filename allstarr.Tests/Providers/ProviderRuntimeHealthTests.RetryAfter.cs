using allstarr.Providers.Contracts;

namespace allstarr.Tests;

public sealed partial class ProviderRuntimeHealthTests
{
    // A download ticket refused with retry_after_seconds=30 twice, three seconds apart, as a play and its retry saw it.
    // The source is back for playback 30 seconds after the last refusal, not after the minute a failing source pauses.
    [Fact]
    public void ARateLimitedSourceIsBackExactlyWhenTheServiceSaid()
    {
        var store = Store();
        var context = Context();
        var track = new ProviderExternalResourceId("deezer", ProviderResourceKind.Track, "ticketed");
        var asked = new ProviderError(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(30));
        store.Observe(context, ProviderCapabilityKind.Streaming, asked, TimeSpan.FromSeconds(1));
        store.ObservePlayback(context, track, ProviderAudioQuality.Lossless, asked, TimeSpan.FromSeconds(1));
        _clock.UtcNow += TimeSpan.FromSeconds(3);
        store.Observe(context, ProviderCapabilityKind.Streaming, asked, TimeSpan.FromSeconds(1));
        store.ObservePlayback(context, track, ProviderAudioQuality.Lossless, asked, TimeSpan.FromSeconds(1));

        Assert.Equal(TimeSpan.FromSeconds(30), store.GetPauseRemaining(context.ProviderId, context.Account?.AccountId, ProviderCapabilityKind.Streaming));
        Assert.Equal(TimeSpan.FromSeconds(30), store.GetPlaybackCooldownRemaining(context, track, ProviderAudioQuality.Lossless));
        _clock.UtcNow += TimeSpan.FromSeconds(29);
        Assert.True(store.GetRouteStatus("deezer", _account, ProviderCapabilityKind.Streaming).CircuitOpen);
        Assert.True(store.IsPlaybackCoolingDown(context, track, ProviderAudioQuality.Lossless));
        _clock.UtcNow += TimeSpan.FromSeconds(1);
        Assert.False(store.GetRouteStatus("deezer", _account, ProviderCapabilityKind.Streaming).CircuitOpen);
        Assert.False(store.IsPlaybackCoolingDown(context, track, ProviderAudioQuality.Lossless));
        Assert.Null(store.GetPauseRemaining(context.ProviderId, context.Account?.AccountId, ProviderCapabilityKind.Streaming));
    }

    [Fact]
    public void ARateLimitedDownloadSourceIsNotHeldByTheOutagePause()
    {
        var store = Store();
        var key = Key(capability: "download");
        // A real outage first, so the next pause would double.
        for (var index = 0; index < 3; index++) store.Record(key, 1, false, 10, "transient-failure");
        _clock.UtcNow = store.Get(key, 1)!.RetryAfter!.Value + TimeSpan.FromSeconds(1);
        store.Record(key, 1, false, 10, "rate-limited", retryAfter: TimeSpan.FromSeconds(20));
        Assert.Equal(_clock.UtcNow + TimeSpan.FromSeconds(20), store.Get(key, 1)!.RetryAfter);
        // A longer ask is honoured too.
        store.Record(key, 1, false, 10, "rate-limited", retryAfter: TimeSpan.FromMinutes(15));
        Assert.Equal(_clock.UtcNow + TimeSpan.FromMinutes(15), store.Get(key, 1)!.RetryAfter);
    }
}
