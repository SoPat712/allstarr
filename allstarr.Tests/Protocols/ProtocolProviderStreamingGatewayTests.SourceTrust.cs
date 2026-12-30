using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using Moq;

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

    // A better copy that never comes is waited for on the first plays only. The quick copy ended each wait before the
    // better source had used its full time, so nothing was remembered and every play waited the four seconds again.
    [Fact]
    public async Task SourceTrust_ABetterSourceThatNeverStartsIsNotWaitedForEveryTime()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var health = new ProviderRuntimeHealth();
        var waits = new List<TimeSpan>();
        for (var play = 0; play < 3; play++)
        {
            var better = Slow("deezer", clock, 600);
            better.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
                .Returns(new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 96000, bitDepth: 24));
            // The quick source's answer says it is MP3 too, so it stays the lower quality one on the next play.
            var mp3 = new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 320000, 44100);
            var quick = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Success(new ProviderStreamLease(
                "qobuz", new Uri("https://media.example.test/audio"), DateTimeOffset.UtcNow.AddMinutes(1), true, true, mp3,
                ProviderStreamRetryBehavior.DoNotRetry, async (_, token) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(0.5), clock, token);
                    return AudioResponse();
                })));
            quick.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>())).Returns(mp3);
            var gateway = RaceGateway(clock, health, better, quick);

            var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"), "deezer", $"source-track-{play}",
                ProviderAudioQuality.Any, null);
            waits.Add(await AdvanceUntilAsync(clock, opening));

            using var response = (await opening)!.Response;
            Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        }

        Assert.All(waits.Take(2), wait => Assert.InRange(wait, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5.25)));
        Assert.InRange(waits[2], TimeSpan.Zero, TimeSpan.FromSeconds(3.25));
    }

    // A source that usually fails and never said what it delivers is no better copy to wait for: the lossy source that
    // works used to be held back two seconds for it on every play.
    [Fact]
    public async Task SourceTrust_ASourceThatUsuallyFailsAndNeverSaidItsQualityDoesNotHoldBackALossyOneThatWorks()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        var mp3 = new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 320000, 44100);
        Played(health, context, "deezer", 4, 7, failed: true);
        Played(health, context, "qobuz", 4, 0.5, media: mp3);
        var works = Slow("qobuz", clock, 0.5);
        works.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>())).Returns(mp3);
        var gateway = RaceGateway(clock, health, Slow("deezer", clock, 600), works);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1.25));
    }

    // A source that says it has the song lossless but hasn't played one yet held every play of a lossy source back for two
    // seconds. One that works now and then still gets them.
    [Theory]
    [InlineData(0, 0, 1.25)]
    [InlineData(2, 2, 3.25)]
    public async Task SourceTrust_ABetterSourceThatNeverDeliversGetsNoHeadStart(int delivered, double notBefore, double within)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        if (delivered > 0) Played(health, context, "deezer", delivered, 1);
        Played(health, context, "deezer", 5, 7, failed: true);
        var mp3 = new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 320000, 44100);
        Played(health, context, "qobuz", 4, 0.5, media: mp3);
        var better = Slow("deezer", clock, 600);
        better.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16));
        var works = Slow("qobuz", clock, 0.5);
        works.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(mp3);
        var gateway = RaceGateway(clock, health, better, works);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(notBefore), TimeSpan.FromSeconds(within));
    }

    // With best quality first, a source that says it has the song in 24 bits stood before the lossless one that works on
    // every play, although it had never delivered anything.
    [Fact]
    public async Task SourceTrust_BestQualityDoesNotBeginWithASourceThatOnlyClaimsMore()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("BestQuality", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        Played(health, context, "deezer", 3, 7, failed: true);
        Played(health, context, "qobuz", 4, 0.5, media: new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16));
        var claims = Slow("deezer", clock, 600);
        claims.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 96000, bitDepth: 24));
        var gateway = RaceGateway(clock, health, claims, Slow("qobuz", clock, 0.5));

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1.25));
    }

    // Three sources that say they have the song lossless took every place in the race and hung for six seconds each, while
    // the one that nearly always works waited behind them. It gets a place of its own once the wait for a better copy is over:
    // two seconds when all they did yesterday was fail, four when nothing is known about them.
    [Theory]
    [InlineData(3, 2, 3.25)]
    [InlineData(0, 4, 5.25)]
    public async Task SourceTrust_SourcesThatHangCannotHoldEveryPlaceAgainstOneThatDelivers(int failedBefore, double notBefore, double within)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("Balanced", clock, "deezer", "qobuz", "tidal", "spotify");
        var now = DateTimeOffset.UtcNow;
        var today = new Mock<IPlatformClock>();
        today.SetupGet(item => item.UtcNow).Returns(() => now);
        var health = new ProviderRuntimeHealth(clock: today.Object);
        var flac = new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16);
        var mp3 = new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 320000, 44100);
        var hanging = new[] { "deezer", "qobuz", "tidal" };
        foreach (var name in hanging) Played(health, context, name, failedBefore, 7, failed: true);
        now += TimeSpan.FromHours(30);
        Played(health, context, "spotify", 4, 0.5, media: mp3);
        var gateway = RaceGateway(clock, health, [.. hanging.Select(name => Offering(name, 600, flac)), Offering("spotify", 0.5, mp3)]);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("spotify", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(notBefore), TimeSpan.FromSeconds(within));

        Mock<IProviderStreamingCapability> Offering(string name, double seconds, ProviderMediaFormat media)
        {
            var source = Slow(name, clock, seconds);
            source.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>())).Returns(media);
            return source;
        }
    }

    // A listener who skips a song that isn't starting tells as much about its source as another source winning does, once
    // the source had its full time. One who skips sooner tells nothing.
    [Theory]
    [InlineData(8, PlaybackTrust.Weak)]
    [InlineData(3, PlaybackTrust.Unproven)]
    public async Task SourceTrust_ASongSkippedWhileItsSourceHangsCountsAgainstTheSource(int skippedAfter, PlaybackTrust expected)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var health = new ProviderRuntimeHealth();
        ProtocolExecutionContext context = null!;
        for (var play = 0; play < 2; play++)
        {
            using var listener = new CancellationTokenSource();
            context = RaceContext("Balanced", clock, listener.Token, "deezer");
            var gateway = RaceGateway(clock, health, Slow("deezer", clock, 600));
            var opening = gateway.OpenStreamAsync(context, "deezer", $"source-track-{play}", ProviderAudioQuality.Any, null);
            for (var second = 0; second < skippedAfter; second++)
            {
                await Task.Delay(50);
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            await Task.Delay(50);
            listener.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.Equal(expected, health.GetPlaybackTrust(TrustContext(context, "deezer")));
    }

    // Different songs a source played or failed, each remembered as one play.
    private static void Played(ProviderRuntimeHealth health, ProtocolExecutionContext context, string provider, int songs,
        double seconds, bool failed = false, ProviderMediaFormat? media = null)
    {
        for (var song = 0; song < songs; song++)
            health.ObservePlayback(TrustContext(context, provider), new(provider, ProviderResourceKind.Track, $"song-{failed}-{song}"),
                ProviderAudioQuality.HighResolution, failed ? new ProviderError(ProviderErrorKind.TransientFailure) : null,
                TimeSpan.FromSeconds(seconds),
                failed ? null : media ?? new("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16));
    }

    private static ProviderExecutionContext TrustContext(ProtocolExecutionContext protocol, string provider) =>
        new(protocol.RequireActor(), provider, null,
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, true, true, true, [provider]), "playback", "trust-test", protocol.Deadline, default);
}
