using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Protocols;

namespace allstarr.Tests;

// What real plays taught about each source decides who starts first and who starts alone.
public sealed partial class ProtocolProviderStreamingGatewayTests
{
    // Two sources that are quick when they work but usually don't, and a third that nearly always does. The two used to
    // go first and held the play up for 19 seconds.
    [Fact]
    public async Task SourceTrust_ASourceThatUsuallyFailsDoesNotHoldUpOneThatWorks()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("Balanced", clock, "deezer", "qobuz", "tidal");
        var health = new ProviderRuntimeHealth();
        foreach (var name in new[] { "deezer", "qobuz" })
        {
            Played(health, context, name, 1, 0.2);
            Played(health, context, name, 4, 7, failed: true);
        }
        Played(health, context, "tidal", 4, 0.9);
        var gateway = RaceGateway(clock, health, Slow("deezer", clock, 8), Slow("qobuz", clock, 16), Slow("tidal", clock, 0.9));

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("tidal", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
    }

    // Nothing is known about either source yet, so neither is waited on alone.
    [Fact]
    public async Task SourceTrust_SourcesNobodyCanVouchForStartTogether()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, new ProviderRuntimeHealth(), Slow("deezer", clock, 600), Slow("qobuz", clock, 0.5));

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"), "deezer", "source-track",
            ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1.25));
    }

    // A source that delivers gets the play to itself: asking the others as well would only cost them requests.
    [Fact]
    public async Task SourceTrust_AProvenSourceStartsAlone()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        Played(health, context, "deezer", 3, 0.5);
        var asked = 0;
        var other = Streaming("qobuz", (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(AudioResponse()); });
        var gateway = RaceGateway(clock, health, Slow("deezer", clock, 0.5), other);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("deezer", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal(0, Volatile.Read(ref asked));
    }

    // A source that had its full time and lost never fails outright, so the play that left it behind is what counts.
    [Fact]
    public async Task SourceTrust_BeingLeftBehindCountsAgainstASource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var health = new ProviderRuntimeHealth();
        ProtocolExecutionContext context = null!;
        for (var play = 0; play < 2; play++)
        {
            context = RaceContext("Balanced", clock, "deezer", "qobuz");
            var gateway = RaceGateway(clock, health, Slow("deezer", clock, 600), Slow("qobuz", clock, 7));
            var opening = gateway.OpenStreamAsync(context, "deezer", $"source-track-{play}", ProviderAudioQuality.Any, null);
            await AdvanceUntilAsync(clock, opening);
            using var response = (await opening)!.Response;
            Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        }

        Assert.Equal(PlaybackTrust.Weak, health.GetPlaybackTrust(TrustContext(context, "deezer")));
        Assert.NotEqual(PlaybackTrust.Weak, health.GetPlaybackTrust(TrustContext(context, "qobuz")));
        Assert.False(health.IsPlaybackCoolingDown(TrustContext(context, "deezer"),
            new("deezer", ProviderResourceKind.Track, "source-track-1"), ProviderAudioQuality.Any));
    }

    // Different songs a source played or failed, each remembered as one play.
    private static void Played(ProviderRuntimeHealth health, ProtocolExecutionContext context, string provider, int songs,
        double seconds, bool failed = false)
    {
        for (var song = 0; song < songs; song++)
            health.ObservePlayback(TrustContext(context, provider), new(provider, ProviderResourceKind.Track, $"song-{failed}-{song}"),
                ProviderAudioQuality.HighResolution, failed ? new ProviderError(ProviderErrorKind.TransientFailure) : null,
                TimeSpan.FromSeconds(seconds),
                failed ? null : new("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16));
    }

    private static ProviderExecutionContext TrustContext(ProtocolExecutionContext protocol, string provider) =>
        new(protocol.RequireActor(), provider, null,
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, true, true, true, [provider]), "playback", "trust-test", protocol.Deadline, default);
}
