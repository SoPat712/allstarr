using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    // A play no source could serve says what each source answered and when it takes requests again; the next play
    // within that wait names the same sources as paused, with the time still to wait, without asking them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlaybackAttemptsNameEachRefusalAndThenThePauses(bool startPreference)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var healthClock = new PlaybackHealthClock(clock.GetUtcNow());
        var health = new ProviderRuntimeHealth(clock: healthClock);
        var first = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(30))));
        var second = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(20))));
        var (gateway, _) = FailoverGateway(first, second, outcomes: health, clock: clock);
        ProtocolExecutionContext Play() => startPreference ? StartPreferenceContext("Balanced", clock) : ClientContext();

        using (var timing = new PlaybackStartTimings(clock))
        {
            timing.Enter(); timing.Enable();
            await Assert.ThrowsAnyAsync<Exception>(() => gateway.OpenStreamAsync(Play(), "deezer", "source-track", ProviderAudioQuality.Any, null));
            var attempts = timing.Snapshot("failed").Attempts!;
            Assert.Equal([("deezer", "rate-limited", (int?)30), ("qobuz", "rate-limited", (int?)20)],
                attempts.Select(attempt => (attempt.Provider, attempt.Outcome, attempt.RetryAfterSeconds)));
            Assert.Equal(20, PlaybackAttemptOutcome.SoonestRetry(attempts, clock.GetUtcNow()));
        }

        clock.Advance(TimeSpan.FromSeconds(12));
        healthClock.UtcNow = clock.GetUtcNow();
        using (var timing = new PlaybackStartTimings(clock))
        {
            timing.Enter(); timing.Enable();
            await Assert.ThrowsAnyAsync<Exception>(() => gateway.OpenStreamAsync(Play(), "deezer", "source-track", ProviderAudioQuality.Any, null));
            var attempts = timing.Snapshot("failed").Attempts!;
            Assert.Equal([("deezer", "paused", (int?)18), ("qobuz", "paused", (int?)8)],
                attempts.Select(attempt => (attempt.Provider, attempt.Outcome, attempt.RetryAfterSeconds)));
            Assert.Equal(8, PlaybackAttemptOutcome.SoonestRetry(attempts, clock.GetUtcNow()));
        }
        first.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Once);
        second.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASourceWithOnlyAPreviewIsNamedUnplayableOnEveryPlay(bool startPreference)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var preview = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.IncompatibleMedia)));
        var (gateway, _) = FailoverGateway(preview, Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse())),
            outcomes: new ProviderRuntimeHealth(clock: new PlaybackHealthClock(clock.GetUtcNow())), clock: clock);
        for (var play = 0; play < 2; play++)
        {
            using var timing = new PlaybackStartTimings(clock);
            timing.Enter(); timing.Enable();
            using var response = (await gateway.OpenStreamAsync(startPreference ? StartPreferenceContext("Balanced", clock) : ClientContext(),
                "deezer", "source-track", ProviderAudioQuality.Any, null))!.Response;
            var attempt = Assert.Single(timing.Snapshot("completed").Attempts!);
            Assert.Equal(("deezer", "unplayable", (int?)null), (attempt.Provider, attempt.Outcome, attempt.RetryAfterSeconds));
        }
        preview.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlaybackAttemptsKeepTheSourcesThatFailedBeforeOneServed(bool startPreference)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var first = Streaming("deezer", (_, _) => Task.FromResult(AudioResponse(HttpStatusCode.BadGateway)));
        var second = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse()));
        var (gateway, _) = FailoverGateway(first, second, clock: clock);
        using var timing = new PlaybackStartTimings(clock);
        timing.Enter(); timing.Enable();

        using var response = (await gateway.OpenStreamAsync(startPreference ? StartPreferenceContext("Balanced", clock) : ClientContext(),
            "deezer", "source-track", ProviderAudioQuality.Any, null))!.Response;

        var attempt = Assert.Single(timing.Snapshot("completed").Attempts!);
        Assert.Equal(("deezer", "unavailable", (int?)null), (attempt.Provider, attempt.Outcome, attempt.RetryAfterSeconds));
        Assert.Equal(clock.GetUtcNow(), attempt.At);
    }

    // Only the play that began a song knows which sources failed, and an app fetches the rest in requests of their own.
    [Fact]
    public void TheRestOfASongBelongsToThePlayThatBeganIt()
    {
        using var activity = new PlaybackDeliveryActivityStore();
        var context = ClientContext();
        var began = Open("deezer", 0);
        Assert.NotNull(began);
        Assert.Equal(began, Open("deezer", 40));
        Assert.NotEqual(began, Open("qobuz", 40));
        Assert.NotEqual(began, Open("deezer", 0));

        Guid? Open(string provider, long from)
        {
            using var timing = new PlaybackStartTimings(TimeProvider.System);
            timing.Enter(); timing.Enable();
            using var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[4]) };
            response.Content.Headers.ContentRange = new(from, from + 3, 100);
            activity.StreamOpened(context, "ext-deezer-song-1", ProviderAudioQuality.Any, new(response, new ProviderStreamLease("fixture",
                new Uri("https://fixture.invalid/audio"), DateTimeOffset.UtcNow.AddMinutes(5), true, true,
                new ProviderMediaFormat("audio/flac", "flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry), provider, "42"));
            return activity.StreamFor(context, "ext-deezer-song-1", ProviderAudioQuality.Any)!.PlaybackRequestId;
        }
    }

    [Theory]
    [InlineData("rate-limited", "rate-limited")]
    [InlineData("not-found", "not-found")]
    [InlineData("track-forbidden", "blocked")]
    [InlineData("reauthentication", "blocked")]
    [InlineData("challenge", "blocked")]
    [InlineData("verification", "blocked")]
    [InlineData("unplayable", "unplayable")]
    [InlineData("transient", "unavailable")]
    [InlineData("canceled", null)]
    [InlineData("local-capacity", null)]
    public void PlaybackAttemptOutcomesUseFixedWords(string failure, string? expected)
    {
        var error = failure switch
        {
            "rate-limited" => new ProviderError(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(30)),
            "not-found" => ProviderError.TrackUnavailable(),
            "track-forbidden" => ProviderError.TrackUnavailable(ProviderErrorKind.Forbidden),
            "reauthentication" => new ProviderError(ProviderErrorKind.AccountNeedsReauthentication),
            "challenge" => ProviderError.BlockedByChallenge(),
            "verification" => ProviderError.DownloadVerificationRequired(),
            "unplayable" => new ProviderError(ProviderErrorKind.IncompatibleMedia),
            "transient" => new ProviderError(ProviderErrorKind.TransientFailure),
            "canceled" => new ProviderError(ProviderErrorKind.Canceled),
            _ => ProviderError.LocalCapacity()
        };
        Assert.Equal(expected, PlaybackAttemptOutcome.Of(error));
        if (expected != null) Assert.Equal("timed-out", PlaybackAttemptOutcome.Of(error, timedOut: true));
        // A song a source lacks never asks the listener to wait.
        if (failure == "not-found") Assert.Null(PlaybackAttemptOutcome.RetryAfterSeconds(error));
        if (failure == "rate-limited") Assert.Equal(30, PlaybackAttemptOutcome.RetryAfterSeconds(error));
    }

    [Fact]
    public void PlaybackAttemptsGiveARetryOnlyWhenEverySourceSaidWhen()
    {
        var at = DateTimeOffset.UtcNow;
        PlaybackSourceAttempt Attempt(string provider, int? wait) => new(provider, "rate-limited", wait, at);
        Assert.Null(PlaybackAttemptOutcome.SoonestRetry([], at));
        Assert.Null(PlaybackAttemptOutcome.SoonestRetry([Attempt("deezer", 30), Attempt("qobuz", null)], at));
        Assert.Equal(25, PlaybackAttemptOutcome.SoonestRetry([Attempt("deezer", 30), Attempt("qobuz", 40)], at.AddSeconds(5)));
        Assert.Equal(0, PlaybackAttemptOutcome.SoonestRetry([Attempt("deezer", 30)], at.AddMinutes(1)));
    }

    [Fact]
    public void PlaybackAttemptsKeepOneEntryPerSourceAndAreBounded()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var timing = new PlaybackStartTimings(clock);
        timing.Attempt("deezer", "rate-limited", 30);
        Assert.Empty(timing.Attempts);
        timing.Enable();
        timing.Attempt("deezer", "rate-limited", 30);
        timing.Attempt("deezer", "paused", 20);
        for (var index = 0; index < 40; index++) timing.Attempt($"source-{index}", "unavailable", null);
        var attempts = timing.Snapshot("failed", complete: true).Attempts!;
        Assert.Equal(PlaybackSourceAttempt.MaximumPerRequest, attempts.Count);
        Assert.Equal(("deezer", "rate-limited"), (attempts[0].Provider, attempts[0].Outcome));
        timing.Attempt("later", "unavailable", null);
        Assert.Equal(PlaybackSourceAttempt.MaximumPerRequest, timing.Attempts.Count);
    }
}
