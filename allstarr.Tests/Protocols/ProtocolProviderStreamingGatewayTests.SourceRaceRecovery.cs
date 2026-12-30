using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using Moq;

namespace allstarr.Tests;

// A play on a bad line, and the rest of a song after its source broke: slow sources keep their chance, a stopped source
// is not blamed, and the bytes of one file are never continued with another's.
public sealed partial class ProtocolProviderStreamingGatewayTests
{
    // Two sources that usually start in under a second need eight on a slow line, and a third lacks the song. Giving
    // each up at its own limit would leave none.
    [Fact]
    public async Task SourceRaceRecovery_ASlowLineStillPlaysTheFirstSourceToAnswer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var context = RaceContext("Balanced", clock, "deezer", "qobuz", "tidal");
        var health = new ProviderRuntimeHealth();
        foreach (var name in new[] { "deezer", "qobuz" })
            for (var index = 0; index < 4; index++) ObserveStart(health, context, name, TimeSpan.FromMilliseconds(800), 44100, 16);
        var gateway = RaceGateway(clock, health, Slow("deezer", clock, 8), Slow("qobuz", clock, 8), Missing("tidal"));

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("deezer", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(9.5));
    }

    // Three sources that hang hold every place in the race. Past their limit the next ones start beside them.
    [Fact]
    public async Task SourceRaceRecovery_HangingSourcesGiveUpTheirPlaceToTheNext()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, null, Slow("deezer", clock, 600), Slow("qobuz", clock, 600), Slow("tidal", clock, 600),
            Slow("amazon", clock, 0));
        using var timing = new PlaybackStartTimings(clock);
        timing.Enter(); timing.Enable();

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz", "tidal", "amazon"),
            "deezer", "source-track", ProviderAudioQuality.Any, null);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("amazon", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8));
        var attempt = Assert.Single(timing.Snapshot("completed").Attempts!);
        Assert.Equal(("deezer", "timed-out"), (attempt.Provider, attempt.Outcome));
    }

    // Every source hangs for the whole play: the answer says when to ask again.
    [Theory]
    [InlineData(null, 30)]
    [InlineData("bytes=1-", 8)]
    public async Task SourceRaceRecovery_WhenEverySourceHangsTheAnswerSaysWhenToAskAgain(string? range, int seconds)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, null, Slow("deezer", clock, 600), Slow("qobuz", clock, 600));

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"),
            "deezer", "source-track", ProviderAudioQuality.Any, range);
        var elapsed = await AdvanceUntilAsync(clock, opening);

        var error = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => opening);
        Assert.Equal(TimeSpan.FromSeconds(15), error.RetryAfter);
        Assert.InRange(elapsed, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds + 1.5));
    }

    // No free conversion place says nothing about a source, so the play goes on to the next and is refused as busy only
    // when no source serves.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceRaceRecovery_ABusyServerCountsAgainstOneSourceOnly(bool anotherServes)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var health = new ProviderRuntimeHealth();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var second = anotherServes ? Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse())) : Missing("qobuz");
        var gateway = RecoveryGateway(clock, health, null, new BusyVerifier(), Streaming("deezer", (_, _) => Task.FromResult(AudioResponse())), second);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);

        if (anotherServes)
        {
            using var response = (await opening)!.Response;
            Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        }
        else await Assert.ThrowsAsync<LocalCapacityException>(() => opening);
        Assert.False(CoolingDown(health, context, "deezer"));
    }

    // A source stopped because another won did not fail. When the winner then breaks, it can still be asked, and serves
    // the rest when its file is the same.
    [Fact]
    public async Task SourceRaceRecovery_ASourceStoppedByTheWinnerIsNotPaused()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        for (var index = 0; index < 4; index++) ObserveStart(health, context, "deezer", TimeSpan.FromMilliseconds(300), 44100, 16);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Streaming("deezer", async (request, token) =>
        {
            if (request.Headers.Range != null) return AudioResponse(HttpStatusCode.BadGateway);
            await Task.Delay(TimeSpan.FromSeconds(1.5), clock, token);
            var start = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StopsAfterOneByte()) };
            start.Content.Headers.ContentLength = 4;
            return start;
        });
        var second = Streaming("qobuz", async (request, token) =>
        {
            if (request.Headers.Range != null) return RestOf(request, 4);
            try { await Task.Delay(TimeSpan.FromSeconds(60), clock, token); }
            finally { stopped.TrySetResult(); }
            return AudioResponse();
        });
        var gateway = RecoveryGateway(clock, health, activity, null, first, second);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        await AdvanceUntilAsync(clock, opening);
        using (var response = (await opening)!.Response)
        {
            Assert.Equal("deezer", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var body = await response.Content.ReadAsStreamAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => body.CopyToAsync(Stream.Null));
        }
        await Task.Delay(100);
        Assert.False(CoolingDown(health, context, "qobuz"));

        var resuming = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        await AdvanceUntilAsync(clock, resuming);
        using var rest = (await resuming)!.Response;
        Assert.Equal("qobuz", Assert.Single(rest.Headers.GetValues("X-Allstarr-Provider")));
    }

    // Sources that each fail for good, but for different reasons: the answer is the one someone can act on, in whatever
    // order the sources failed.
    [Theory]
    [InlineData("not-found", "sign-in", typeof(UnauthorizedAccessException))]
    [InlineData("not-found", "forbidden", typeof(UnauthorizedAccessException))]
    [InlineData("not-found", "format", typeof(ProviderAudioProfileException))]
    [InlineData("sign-in", "format", typeof(ProviderAudioProfileException))]
    [InlineData("sign-in", "forbidden", typeof(UnauthorizedAccessException))]
    [InlineData("not-found", "not-found", typeof(FileNotFoundException))]
    [InlineData("not-found", "transient", typeof(ProtocolProviderUnavailableException))]
    [InlineData("sign-in", "transient", typeof(ProtocolProviderUnavailableException))]
    [InlineData("format", "transient", typeof(ProtocolProviderUnavailableException))]
    [InlineData("not-found", "rate-limited", typeof(ProtocolProviderUnavailableException))]
    [InlineData("not-found", "busy", typeof(LocalCapacityException))]
    public async Task SourceRaceRecovery_MixedFailuresAlwaysHaveADefinedAnswer(string one, string other, Type expected)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        foreach (var (first, second) in new[] { (one, other), (other, one) })
        {
            var gateway = RaceGateway(clock, null, Failing("deezer", first), Failing("qobuz", second));
            var error = await Record.ExceptionAsync(() => gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"),
                "deezer", "source-track", ProviderAudioQuality.Any, null));
            Assert.IsType(expected, error);
        }
    }

    [Fact]
    public async Task SourceRaceRecovery_ThreeDifferentLastingFailuresHaveADefinedAnswer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, null, Failing("deezer", "not-found"), Failing("qobuz", "sign-in"), Failing("tidal", "format"));
        await Assert.ThrowsAsync<ProviderAudioProfileException>(() => gateway.OpenStreamAsync(
            RaceContext("Balanced", clock, "deezer", "qobuz", "tidal"), "deezer", "source-track", ProviderAudioQuality.Any, null));
    }

    // After a restart nothing says which file the listener has. The usual source is given half a seek's time before the
    // others are asked, so hanging sources do not use the seek up.
    [Fact]
    public async Task SourceRaceRecovery_ASeekAfterARestartOutlastsHangingSources()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, null, Slow("deezer", clock, 600), Slow("qobuz", clock, 600), Rest("tidal", 4));

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz", "tidal"),
            "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("tidal", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7));
    }

    // A source nobody can vouch for may come first in a start, since a proven one starts right beside it. The rest of a
    // song asks its sources in turn, so there the proven one goes first.
    [Fact]
    public async Task SourceRaceRecovery_ASeekAfterARestartAsksTheSourceThatDeliversFirst()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var health = new ProviderRuntimeHealth();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        Played(health, context, "deezer", 1, 1, media: new("audio/flac", "flac", "flac", sampleRate: 96000, bitDepth: 24));
        Played(health, context, "qobuz", 3, 1);
        var gateway = RaceGateway(clock, health, Slow("deezer", clock, 600), Rest("qobuz", 4));

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        var elapsed = await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    // The usual source is only slow after a restart: it is likeliest to hold the listener's file, so it still serves.
    [Fact]
    public async Task SourceRaceRecovery_ASeekAfterARestartWaitsForTheUsualSource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, null, Rest("deezer", 4, clock: clock, seconds: 3), Rest("qobuz", 5));

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"),
            "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("deezer", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
    }

    // An offset past one source's file is no answer for the play when that source did not serve the start.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceRaceRecovery_AShorterFileElsewhereDoesNotEndTheSeek(bool startIsKnown)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz", "tidal");
        var health = new ProviderRuntimeHealth();
        var gateway = RecoveryGateway(clock, health, startIsKnown ? activity : null, null,
            Breaking("deezer", declared: 4, restTotal: null), Rest("qobuz", 1), Rest("tidal", 4));
        await PlayUntilItBreaksAsync(gateway, context);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        await AdvanceUntilAsync(clock, opening);

        using var response = (await opening)!.Response;
        Assert.Equal("tidal", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal([2, 3, 4], await response.Content.ReadAsByteArrayAsync());
        Assert.False(CoolingDown(health, context, "qobuz"));
    }

    // After a restart, the source the song was asked from most likely holds the listener's file: its end is the answer.
    [Fact]
    public async Task SourceRaceRecovery_AfterARestartTheUsualSourcesEndIsTheAnswer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = RaceGateway(clock, null, Rest("deezer", 4), Rest("qobuz", 40));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => gateway.OpenStreamAsync(
            RaceContext("Balanced", clock, "deezer", "qobuz"), "deezer", "source-track", ProviderAudioQuality.Any, "bytes=9-"));

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, error.StatusCode);
    }

    // The file the listener is hearing really ends there: that is the answer, without asking the others.
    [Fact]
    public async Task SourceRaceRecovery_TheServedFilesOwnEndIsTheAnswer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var other = Rest("qobuz", 40);
        var gateway = RecoveryGateway(clock, null, activity, null, Breaking("deezer", declared: 4, restTotal: 4), other);
        await PlayUntilItBreaksAsync(gateway, context);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => gateway.OpenStreamAsync(context, "deezer", "source-track",
            ProviderAudioQuality.Any, "bytes=9-"));

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, error.StatusCode);
        other.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Never);
    }

    // The source that broke is asked again first, although its failure paused the song there: its file is the only one
    // sure to fit.
    [Fact]
    public async Task SourceRaceRecovery_TheRestComesFromTheSourceThatServedTheStart()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        // A proven source starts alone, so any request to the other one is for the rest.
        Played(health, context, "deezer", 3, 0.5);
        var other = Rest("qobuz", 4);
        var gateway = RecoveryGateway(clock, health, activity, null, Breaking("deezer", declared: 4, restTotal: 4), other);
        await PlayUntilItBreaksAsync(gateway, context);
        Assert.True(CoolingDown(health, context, "deezer"));

        var rest = (await gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-"))!;

        using var response = rest.Response;
        Assert.Equal("deezer", rest.ServingProviderId);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        other.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Never);
    }

    // With the first source gone, another source's file carries on only when it is as long and in the same format. A
    // start of unknown length proves nothing, so then nothing else may carry on.
    [Theory]
    [InlineData(4L, 4, "flac", true)]
    [InlineData(4L, 5, "flac", false)]
    [InlineData(4L, 4, "mp3", false)]
    [InlineData(null, 4, "flac", false)]
    public async Task SourceRaceRecovery_AnotherSourceCarriesOnOnlyWithTheSameFile(long? served, int total, string codec, bool carriesOn)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var gateway = RecoveryGateway(clock, new ProviderRuntimeHealth(), activity, null,
            Breaking("deezer", served, restTotal: null), Rest("qobuz", total, codec));
        await PlayUntilItBreaksAsync(gateway, context);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        await AdvanceUntilAsync(clock, opening);

        if (carriesOn)
        {
            using var response = (await opening)!.Response;
            Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        }
        else Assert.NotNull((await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => opening)).RetryAfter);

        // Starting the song again plays it from the source that still works.
        using var again = (await gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null))!.Response;
        Assert.Equal("qobuz", Assert.Single(again.Headers.GetValues("X-Allstarr-Provider")));
    }

    // The first source answers again, but with a file of another length: joining the two would be heard.
    [Fact]
    public async Task SourceRaceRecovery_AFileThatChangedAtItsOwnSourceIsNotContinued()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var gateway = RecoveryGateway(clock, new ProviderRuntimeHealth(), activity, null,
            Breaking("deezer", declared: 4, restTotal: 6), Missing("qobuz"));
        await PlayUntilItBreaksAsync(gateway, context);

        await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => gateway.OpenStreamAsync(context, "deezer", "source-track",
            ProviderAudioQuality.Any, "bytes=1-"));
    }

    // The same rules without a listener's start preference, where sources are tried one after another.
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task SourceRaceRecovery_SourcesTriedInTurnAlsoCarryOnOnlyWithTheSameFile(int total, bool carriesOn)
    {
        using var activity = new PlaybackDeliveryActivityStore();
        var (gateway, _) = FailoverGateway(Breaking("deezer", declared: 4, restTotal: null), Rest("qobuz", total), activity,
            outcomes: new ProviderRuntimeHealth());
        var context = Context();
        await PlayUntilItBreaksAsync(gateway, context);

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, "bytes=1-");
        if (carriesOn)
        {
            using var response = (await opening)!.Response;
            Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        }
        else await Assert.ThrowsAnyAsync<HttpRequestException>(() => opening);
    }

    // Both protocols tell the app the same wait, in whole seconds and never none.
    [Theory]
    [InlineData(15_000, "15")]
    [InlineData(1_200, "2")]
    [InlineData(10, "1")]
    [InlineData(null, "")]
    public void SourceRaceRecovery_TheWaitIsSentAsRetryAfter(int? milliseconds, string header)
    {
        var response = new Microsoft.AspNetCore.Http.DefaultHttpContext().Response;
        new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure,
            milliseconds is { } wait ? TimeSpan.FromMilliseconds(wait) : null)).MarkResponse(response);
        Assert.Equal(header, response.Headers.RetryAfter.ToString());
    }

    private static async Task PlayUntilItBreaksAsync(ProtocolProviderGateway gateway, ProtocolExecutionContext context)
    {
        var opened = (await gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null))!;
        Assert.Equal("deezer", opened.ServingProviderId);
        using var response = opened.Response;
        await using var body = await response.Content.ReadAsStreamAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => body.CopyToAsync(Stream.Null));
    }

    // Lets the fake sources answer, a quarter second at a time, and says how long the play took on their clock.
    private static async Task<TimeSpan> AdvanceUntilAsync(ManualTimeProvider clock, Task opening)
    {
        var started = clock.GetTimestamp();
        for (var step = 0; step < 160 && !opening.IsCompleted; step++)
        {
            await Task.WhenAny(opening, Task.Delay(30));
            if (!opening.IsCompleted) clock.Advance(TimeSpan.FromMilliseconds(250));
        }
        await Task.WhenAny(opening, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(opening.IsCompleted, "The play never ended.");
        return clock.GetElapsedTime(started);
    }

    private static bool CoolingDown(ProviderRuntimeHealth health, ProtocolExecutionContext context, string provider) =>
        new[] { ProviderAudioQuality.Any, ProviderAudioQuality.Lossless, ProviderAudioQuality.HighResolution }.Any(quality =>
            health.IsPlaybackCoolingDown(new(context.RequireActor(), provider, null,
                new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                    ProviderExplicitContentPolicy.Allow, true, true, true, [provider]), "playback", "check", context.Deadline, default),
                new(provider, ProviderResourceKind.Track, "source-track"), quality));

    private static Mock<IProviderStreamingCapability> Slow(string provider, TimeProvider clock, double seconds) =>
        Streaming(provider, async (_, token) =>
        {
            if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), clock, token);
            return AudioResponse();
        });

    private static Mock<IProviderStreamingCapability> Missing(string provider) => Failing(provider, "not-found");

    private static Mock<IProviderStreamingCapability> Failing(string provider, string failure) =>
        Capability(provider, ProviderOutcome<ProviderStreamLease>.Failure(failure switch
        {
            "not-found" => new(ProviderErrorKind.NotFound),
            "sign-in" => new(ProviderErrorKind.AccountNeedsReauthentication),
            "forbidden" => new(ProviderErrorKind.Forbidden),
            "format" => ProviderError.AudioProfileUnavailable(),
            "rate-limited" => new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(20)),
            "busy" => ProviderError.LocalCapacity(),
            _ => new(ProviderErrorKind.TransientFailure)
        }));

    // A source whose whole file starts and then breaks. Asked for the rest it is gone, or has a file of restTotal bytes.
    private static Mock<IProviderStreamingCapability> Breaking(string provider, long? declared, int? restTotal) =>
        Streaming(provider, (request, _) =>
        {
            if (request.Headers.Range != null)
                return Task.FromResult(restTotal is { } total ? RestOf(request, total) : AudioResponse(HttpStatusCode.BadGateway));
            var start = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StopsAfterOneByte()) };
            start.Content.Headers.ContentLength = declared;
            return Task.FromResult(start);
        });

    private static Mock<IProviderStreamingCapability> Rest(string provider, int total, string codec = "flac", TimeProvider? clock = null,
        double seconds = 0) => Capability(provider, ProviderOutcome<ProviderStreamLease>.Success(new ProviderStreamLease(
            "lease", new Uri("https://media.example.test/audio"), DateTimeOffset.UtcNow.AddMinutes(1), true, true,
            new ProviderMediaFormat($"audio/{codec}", codec, codec), ProviderStreamRetryBehavior.DoNotRetry,
            async (request, token) =>
            {
                if (clock != null && seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), clock, token);
                return request.Headers.Range == null ? AudioResponse() : RestOf(request, total);
            })));

    private static HttpResponseMessage RestOf(HttpRequestMessage request, int total)
    {
        var from = (int)request.Headers.Range!.Ranges.Single().From!.Value;
        var bytes = Enumerable.Range(1, total).Select(value => (byte)value).ToArray();
        var response = new HttpResponseMessage(from < total ? HttpStatusCode.PartialContent : HttpStatusCode.RequestedRangeNotSatisfiable)
        { Content = new ByteArrayContent(from < total ? bytes[from..] : []) };
        response.Content.Headers.ContentRange = from < total ? new(from, total - 1, total) : new(total);
        return response;
    }

    // Finds no free conversion place for the first source it checks.
    private sealed class BusyVerifier : IProviderAudioVerifier
    {
        private int calls;
        public Task<ProviderOutcome<TrackMediaFacts>> VerifyPrefixAsync(HttpResponseMessage response, ProviderMediaFormat expected,
            double? recordingSeconds, CancellationToken token, Func<long, long?, CancellationToken, Task<HttpResponseMessage>>? openRange = null) =>
            Interlocked.Increment(ref calls) == 1 ? throw new LocalCapacityException()
                : FixtureAudioVerifier.Instance.VerifyPrefixAsync(response, expected, recordingSeconds, token, openRange);
        public Task<TrackMediaFacts> VerifyFileAsync(string path, ProviderMediaFormat expected, double? recordingSeconds,
            CancellationToken token, bool derivedDuration = false) =>
            FixtureAudioVerifier.Instance.VerifyFileAsync(path, expected, recordingSeconds, token, derivedDuration);
    }
}
