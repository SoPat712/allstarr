using System.Collections.Immutable;
using System.Net;
using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Music;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

// Fake sources that hang, fail, refuse or answer late, on a manual clock: a play races its sources until one serves,
// and fails only when every one has, with an answer an app can act on.
public sealed partial class ProtocolProviderStreamingGatewayTests
{
    // The first source hangs and the source racing it fails at once: the next source starts at once instead of the
    // play waiting on the hung one.
    [Fact]
    public async Task SourceRace_AHungSourceAndAFailingRacerDoNotEndThePlay()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.TransientFailure)));
        first.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns(async (ProviderExecutionContext context, ProviderStreamLeaseRequest _) =>
            {
                using var registration = context.PlaybackAbandonment.Register(() => abandoned.TrySetResult());
                hung.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                return ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.Canceled));
            });
        var second = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse(HttpStatusCode.BadGateway)));
        var third = Streaming("tidal", (_, _) => Task.FromResult(AudioResponse()));
        var gateway = RaceGateway(clock, null, first, second, third);
        using var timing = new PlaybackStartTimings(clock);
        timing.Enter(); timing.Enable();
        var started = clock.GetTimestamp();

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz", "tidal"),
            "deezer", "source-track", ProviderAudioQuality.Any, null);
        await hung.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        using var response = (await opening.WaitAsync(TimeSpan.FromSeconds(5)))!.Response;

        Assert.Equal("tidal", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal(TimeSpan.FromSeconds(2), clock.GetElapsedTime(started));
        await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var attempt = Assert.Single(timing.Snapshot("completed").Attempts!);
        Assert.Equal(("qobuz", "unavailable"), (attempt.Provider, attempt.Outcome));
        Assert.Equal(0d, attempt.ElapsedMs);
    }

    // Every source down: a rate limit, another with a shorter wait and a server error. The play fails once all have,
    // as a 503 with the soonest wait any source asked for, naming each source and how long it took.
    [Fact]
    public async Task SourceRace_EverySourceDownAnswersA503WithTheSoonestWait()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var first = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(40))));
        var second = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(8))));
        var third = Streaming("tidal", (_, _) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(300));
            return Task.FromResult(AudioResponse(HttpStatusCode.BadGateway));
        });
        var gateway = RaceGateway(clock, null, first, second, third);
        using var timing = new PlaybackStartTimings(clock);
        timing.Enter(); timing.Enable();

        var error = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => gateway.OpenStreamAsync(
            RaceContext("Balanced", clock, "deezer", "qobuz", "tidal"), "deezer", "source-track", ProviderAudioQuality.Any, null));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(8), error.RetryAfter);
        Assert.Equal(503, allstarr.Controllers.JellyfinController.MapExternalStreamException(error).statusCode);
        var attempts = timing.Snapshot("failed").Attempts!;
        Assert.Equal([("deezer", "rate-limited", 0d), ("qobuz", "rate-limited", 0d), ("tidal", "unavailable", 300d)],
            attempts.Select(attempt => (attempt.Provider, attempt.Outcome, attempt.ElapsedMs ?? -1)));
        foreach (var source in new[] { first, second, third })
            source.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Once);
    }

    // A song every source lacks keeps its lasting "not found" answer rather than a wait that will not help.
    [Fact]
    public async Task SourceRace_ASongNoSourceHasStaysNotFound()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var missing = ProviderOutcome<ProviderStreamLease>.Failure(ProviderError.TrackUnavailable(ProviderErrorKind.NotFound));
        var gateway = RaceGateway(clock, null, Capability("deezer", missing), Capability("qobuz", missing));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => gateway.OpenStreamAsync(
            RaceContext("Balanced", clock, "deezer", "qobuz"), "deezer", "source-track", ProviderAudioQuality.Any, null));

        Assert.IsNotType<ProtocolProviderUnavailableException>(error);
    }

    // A fast lower-quality copy beats a better source that hangs, but only after the better one has had a fair chance:
    // twice what it usually needs, and not long at all when it is always slower than anyone waits.
    [Theory]
    [InlineData(null, 4)]
    [InlineData(1, 4)]
    [InlineData(3, 6)]
    [InlineData(12, 4)]
    public async Task SourceRace_AFastLowerQualityCopyServesWhenTheBetterSourceHangs(int? usualSeconds, int waitSeconds)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var wait = TimeSpan.FromSeconds(waitSeconds);
        var health = new ProviderRuntimeHealth();
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Streaming("deezer", async (_, token) =>
        {
            hung.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return AudioResponse();
        });
        first.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 96000, bitDepth: 24));
        var second = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse()));
        second.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 128000, 44100));
        var protocol = RaceContext("Balanced", clock, "deezer", "qobuz");
        if (usualSeconds is { } usual) ObserveStart(health, protocol, "deezer", TimeSpan.FromSeconds(usual), 96000, 24);
        var gateway = RaceGateway(clock, health, first, second);
        var started = clock.GetTimestamp();

        var opening = gateway.OpenStreamAsync(protocol, "deezer", "source-track", ProviderAudioQuality.Any, null);
        await hung.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimersAsync(wait);
        clock.Advance(wait - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        second.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Never);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var response = (await opening.WaitAsync(TimeSpan.FromSeconds(5)))!.Response;

        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal(wait, clock.GetElapsedTime(started));
    }

    // A source that usually starts in a few hundred milliseconds is raced after a second, not the usual two.
    [Fact]
    public async Task SourceRace_AQuickSourceThatStallsIsRacedSooner()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Streaming("deezer", async (_, token) =>
        {
            hung.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return AudioResponse();
        });
        var second = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse()));
        var context = RaceContext("Balanced", clock, "deezer", "qobuz");
        var health = new ProviderRuntimeHealth();
        for (var index = 0; index < 4; index++) ObserveStart(health, context, "deezer", TimeSpan.FromMilliseconds(300), 44100, 16);
        var gateway = RaceGateway(clock, health, first, second);
        var started = clock.GetTimestamp();

        var opening = gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null);
        await hung.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        using var response = (await opening.WaitAsync(TimeSpan.FromSeconds(5)))!.Response;

        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal(TimeSpan.FromSeconds(1), clock.GetElapsedTime(started));
    }

    // A source that answers after another has won has its answer closed, not left open.
    [Fact]
    public async Task SourceRace_ALateAnswerFromALosingSourceIsClosed()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Streaming("deezer", (_, _) =>
        {
            asked.TrySetResult();
            return late.Task;
        });
        var second = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse()));
        var gateway = RaceGateway(clock, null, first, second);

        var opening = gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"),
            "deezer", "source-track", ProviderAudioQuality.Any, null);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        using var response = (await opening.WaitAsync(TimeSpan.FromSeconds(5)))!.Response;
        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));

        var content = new ObservedContent([1, 2, 3, 4]);
        late.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!content.Disposed && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(content.Disposed);
    }

    // A source that refuses at once is skipped at once: verification, a sign-in problem or a lasting failure there
    // moves the play on without any wait.
    [Theory]
    [InlineData("verification")]
    [InlineData("account")]
    [InlineData("permanent")]
    public async Task SourceRace_ARefusalMovesOnAtOnce(string refusal)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var failure = refusal switch
        {
            "verification" => ProviderError.DownloadVerificationRequired(),
            "account" => new ProviderError(ProviderErrorKind.AccountNeedsReauthentication),
            _ => new ProviderError(ProviderErrorKind.PermanentFailure)
        };
        var first = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Failure(failure));
        var second = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse()));
        var gateway = RaceGateway(clock, null, first, second);
        var started = clock.GetTimestamp();

        using var response = (await gateway.OpenStreamAsync(RaceContext("Balanced", clock, "deezer", "qobuz"),
            "deezer", "source-track", ProviderAudioQuality.Any, null))!.Response;

        Assert.Equal("qobuz", Assert.Single(response.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal(TimeSpan.Zero, clock.GetElapsedTime(started));
    }

    private sealed class StopsAfterOneByte : MemoryStream
    {
        private bool delivered;
        public override bool CanSeek => false;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (delivered) throw new IOException("The source stopped delivering audio.");
            delivered = true;
            buffer[0] = 1;
            return 1;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));
    }

    private static ProtocolProviderGateway RaceGateway(TimeProvider clock, IProviderOutcomeObserver? outcomes,
        params Mock<IProviderStreamingCapability>[] sources) => RecoveryGateway(clock, outcomes, null, null, sources);

    private static ProtocolProviderGateway RecoveryGateway(TimeProvider clock, IProviderOutcomeObserver? outcomes,
        PlaybackDeliveryActivityStore? activity, IProviderAudioVerifier? verifier, params Mock<IProviderStreamingCapability>[] sources)
    {
        var capabilities = sources.Select(source => source.Object).ToArray();
        var registry = Registry(capabilities);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, capabilities
                .Where(item => request.ProviderPriority.Contains(item.ProviderId))
                .OrderBy(item => request.ProviderPriority.ToList().IndexOf(item.ProviderId))
                .ToArray()));
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(),
                It.IsAny<int>(), It.IsAny<ProviderError>()))
            .Returns((ProviderRoutePlan<IProviderStreamingCapability> plan, int index, ProviderError error) =>
                new ProviderFallbackDecision<IProviderStreamingCapability>(
                    index + 1 == plan.Candidates.Count ? ProviderFallbackDisposition.StopFailure : ProviderFallbackDisposition.Advance,
                    error.Code, index + 1 < plan.Candidates.Count ? plan.Candidates[index + 1] : null));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Providers:StreamingOrder"] = string.Join(',', capabilities.Select(item => item.ProviderId))
        }).Build();
        return new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), configuration,
            playbackActivity: activity, outcomes: outcomes, timeProvider: clock, audioVerifier: verifier ?? FixtureAudioVerifier.Instance);
    }

    private static ProtocolExecutionContext RaceContext(string mode, TimeProvider clock, params string[] order) =>
        RaceContext(mode, clock, CancellationToken.None, order);

    private static ProtocolExecutionContext RaceContext(string mode, TimeProvider clock, CancellationToken listener, params string[] order)
    {
        var original = Context();
        return new(original.Protocol, original.BackendInstanceId, original.VerifiedBackendPrincipalId, original.Principal,
            original.CorrelationId, clock.GetUtcNow().AddSeconds(30), listener, original.Client)
        {
            Policy = new(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty.Add(
                    ProviderCapabilityKind.Streaming, [.. order]), ImmutableHashSet<string>.Empty,
                AudioQualityPolicy.DefaultStep, 0.07)
            {
                UserId = original.RequireActor().EffectiveUserId,
                Preferences = new(PlaybackStart: mode)
            }
        };
    }
}
