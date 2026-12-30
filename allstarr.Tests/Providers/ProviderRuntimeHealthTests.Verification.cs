using allstarr.Providers.Contracts;
using allstarr.Core.Providers;

namespace allstarr.Tests;

public sealed partial class ProviderRuntimeHealthTests
{
    // A download source whose sign-in has to be verified again refuses every song, not this one: one refusal pauses the
    // source for the wait it carries, so search and other plays stop offering it, and its next good check ends the pause.
    [Fact]
    public void ASourceNeedingVerificationIsPausedAtOnceUntilItsNextGoodCheck()
    {
        var store = Store();
        var context = Context();
        var track = new ProviderExternalResourceId("deezer", ProviderResourceKind.Track, "needs-verification");
        var refused = ProviderError.DownloadVerificationRequired();

        store.Observe(context, ProviderCapabilityKind.Streaming, refused, TimeSpan.FromSeconds(1));
        store.ObservePlayback(context, track, ProviderAudioQuality.Lossless, refused, TimeSpan.FromSeconds(1));

        Assert.Equal(ProviderError.VerificationRetryAfter, refused.RetryAfter);
        Assert.True(store.GetRouteStatus("deezer", _account, ProviderCapabilityKind.Streaming).CircuitOpen);
        Assert.Equal(ProviderError.VerificationRetryAfter, store.GetPauseRemaining("deezer", _account, ProviderCapabilityKind.Streaming));
        Assert.Equal(ProviderError.VerificationRetryAfter, store.GetPlaybackCooldownRemaining(context, track, ProviderAudioQuality.Lossless));
        var paused = store.Get(Key(), 4)!;
        Assert.Equal(ProviderHealthState.Degraded, paused.Health);
        Assert.Equal(ProviderError.VerificationRequiredCode, paused.ReasonCode);

        // The sign-in helper verified it and the check that follows passed.
        _clock.UtcNow += TimeSpan.FromSeconds(40);
        store.Record(Key(), 4, true, 120, null);

        Assert.False(store.GetRouteStatus("deezer", _account, ProviderCapabilityKind.Streaming).CircuitOpen);
        Assert.Null(store.GetPauseRemaining("deezer", _account, ProviderCapabilityKind.Streaming));
    }
}
