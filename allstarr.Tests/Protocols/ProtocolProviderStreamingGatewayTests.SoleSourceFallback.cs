using System.Collections.Immutable;
using System.Diagnostics;
using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests;

// A song known at only one source, a community download source that stops after its time limit: the play moves on to a
// household source that has the same song, and the failing source stays paused.
public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Theory]
    [InlineData(1800)]
    [InlineData(4000)]
    public async Task SoleSourceFallback_FailingOnlySourceMovesToAnotherSourceWithinTheRequest(int sourceFailsAfterMs)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(sourceFailsAfterMs));
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromMilliseconds(1500));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal("matched", opened.ServingExternalId);
        Assert.Equal("matched", Assert.Single(fixture.Links).ExternalId.Value);
        Assert.Equal(1, fixture.SourceStarts);
        // A source still starting after the hedge delay is raced by the one found for it, not waited out.
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(Math.Min(sourceFailsAfterMs, 3000) + 2000));
        Assert.Contains(fixture.Log.Lines, line => line.StartsWith("Playback moved from community-source to qobuz", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SoleSourceFallback_SecondPlayDuringTheSourcePauseOpensTheRememberedSourceAtOnce()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(1800));
        fixture.ProveSource();
        using (var first = (await fixture.Open(TimeSpan.FromMilliseconds(1500)))!.Response) { }
        var searches = fixture.Searches;
        var started = Stopwatch.StartNew();

        var second = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(second);
        using var response = second.Response;
        Assert.Equal("qobuz", second.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.Equal(searches, fixture.Searches);
        // The failing source stays paused: it is not tried again.
        Assert.Equal(1, fixture.SourceStarts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoleSourceFallback_PausedOnlySourceSearchesForAnotherBeforeRefusing(bool routeRejected)
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, sourceRejected: routeRejected);
        fixture.PauseSource();
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Single(fixture.Links);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    // A song only ever listed at the source and requested while that source is paused: it never opened, so nothing was
    // stored about it. It is named from the source's own page and found at another source instead of refused at once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoleSourceFallback_PausedSongNeverOpenedIsNamedFromItsSourceAndFoundElsewhere(bool routeRejected)
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, sourceRejected: routeRejected, sourceKnown: false);
        fixture.PauseSource();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal("matched", Assert.Single(fixture.Links).ExternalId.Value);
        Assert.Equal(1, fixture.RememberedSongs);
        Assert.Equal(1, fixture.SourceReads);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.Contains(fixture.Log.Lines, line => line.StartsWith("Found a community-source song at qobuz", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SoleSourceFallback_FailedSongNeverOpenedIsNamedFromItsSourceAndFoundElsewhere()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(1800), sourceKnown: false);

        var opened = await fixture.Open(TimeSpan.FromMilliseconds(1500));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Single(fixture.Links);
        Assert.Equal(1, fixture.RememberedSongs);
        Assert.Equal(1, fixture.SourceStarts);
    }

    // A song a mix or a playlist brought in has Allstarr's own id and may never have been opened anywhere. The service it
    // is linked to says what it is, so the others can be asked for it. Its own id names no service, and that ended the search.
    [Fact]
    public async Task SoleSourceFallback_ASongUnderAllstarrsOwnIdIsNamedByAServiceItIsLinkedTo()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, sourceKnown: false) { PlaysOwnId = true };

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal("matched", Assert.Single(fixture.Links).ExternalId.Value);
        Assert.Equal(1, fixture.RememberedSongs);
        Assert.Equal(1, fixture.SourceReads);
    }

    // A remaster or another release has a code of its own, and another source can have the song under any of them.
    [Theory]
    [InlineData("GBAYE1600192", "USUG12400910")]
    [InlineData("USUG12400910", "GBAYE1600192")]
    public async Task SoleSourceFallback_ASongKnownByTwoCodesIsFoundUnderEither(string first, string second)
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero) { Codes = [first, second] };

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        opened.Response.Dispose();
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal("matched", Assert.Single(fixture.Links).ExternalId.Value);
    }

    [Fact]
    public async Task SoleSourceFallback_ACopyWithACodeTheSongIsNotKnownByIsNotPlayed()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero) { Codes = ["GBAYE1600192", "GBAYE1600193"] };

        await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => fixture.Open(TimeSpan.FromSeconds(30)));
        Assert.Empty(fixture.Links);
    }

    // A song an app saves comes from its own source, and from another only when that one gives nothing. The rest of the
    // file then comes from where its beginning came from, so two files are never joined.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoleSourceFallback_ASavedSongComesFromAnotherSourceWhenItsOwnGivesNothing(bool routeRejected)
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, sourceRejected: routeRejected);

        var opened = await fixture.Open(TimeSpan.FromSeconds(30), download: true);

        Assert.NotNull(opened);
        opened.Response.Dispose();
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal(routeRejected ? 0 : 1, fixture.SourceStarts);
        var rest = await fixture.Open(TimeSpan.FromSeconds(30), download: true, range: "bytes=2-");
        Assert.NotNull(rest);
        Assert.Equal(System.Net.HttpStatusCode.PartialContent, rest.Response.StatusCode);
        rest.Response.Dispose();
        Assert.Equal("qobuz", rest.ServingProviderId);
        Assert.Equal(routeRejected ? 0 : 1, fixture.SourceStarts);
    }

    [Fact]
    public async Task SoleSourceFallback_ASavedSongStaysWithItsOwnSourceWhenThatDelivers()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(2500), sourceDelivers: true);

        var opened = await fixture.Open(TimeSpan.FromSeconds(30), download: true);

        Assert.NotNull(opened);
        opened.Response.Dispose();
        Assert.Equal("community-source", opened.ServingProviderId);
        Assert.Equal(0, fixture.Searches);
    }

    // Several players start one new song in the same second: the first to look finds it at another source and links it.
    // The others chose their sources before that, so the link is news to them too, whether their source is slow or failed.
    [Theory]
    [InlineData(30000)]
    [InlineData(0)]
    public async Task SoleSourceFallback_ACopyAnotherPlayFoundMeanwhileServesThisPlayToo(int sourceFailsAfterMs)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(sourceFailsAfterMs));
        fixture.BeforeAsking = fixture.LinkAsAnotherPlayWould;
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(10)).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal("matched", opened.ServingExternalId);
        // The other play's search is enough: this one neither searches the source again nor links it a second time.
        Assert.Equal(0, fixture.Searches);
        Assert.Single(fixture.Links);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));
        Assert.Contains(fixture.Log.Lines, line => line.StartsWith("Found a community-source song at qobuz by its link", StringComparison.Ordinal));
    }

    // A failure that may clear by itself is the 503 an app skips the song on, with a short Retry-After, not a 502.
    [Fact]
    public async Task SoleSourceFallback_NoOtherSourceAnswersTheOriginalFailureWithoutLongWaits()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(1800), found: false);
        var started = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => fixture.Open(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.NotNull(error.RetryAfter);

        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(6));
        Assert.Empty(fixture.Links);
        Assert.True(fixture.Searches > 0);
        Assert.Contains(fixture.Log.Lines, line => line.StartsWith("No other source found for a community-source song", StringComparison.Ordinal));

        // While the source is paused, the refusal comes back at once.
        started.Restart();
        await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => fixture.Open(TimeSpan.FromSeconds(30)));
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.Equal(1, fixture.SourceStarts);
    }

    // A community source whose sign-in has to be verified again refuses at once. The play moves to another source's
    // copy of the same recording, as for any other refusal.
    [Fact]
    public async Task SoleSourceFallback_SourceNeedingVerificationMovesToAnotherSourceWithinTheRequest()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(200), failure: ProviderError.DownloadVerificationRequired());
        fixture.ProveSource();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal("matched", Assert.Single(fixture.Links).ExternalId.Value);
        Assert.Equal(1, fixture.SourceStarts);
        Assert.Contains(fixture.Log.Lines, line => line.StartsWith("Playback moved from community-source to qobuz (verification-required)", StringComparison.Ordinal));
    }

    // With no other copy, the refusal is the 503 an app skips the song on, with the source's wait as Retry-After, not a
    // 502; a second play within the wait gets the same answer at once without asking the source again.
    [Fact]
    public async Task SoleSourceFallback_SourceNeedingVerificationWithNoOtherCopyAnswersWhenToAskAgain()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(200), found: false, failure: ProviderError.DownloadVerificationRequired());

        var error = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => fixture.Open(TimeSpan.FromSeconds(30)));

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(ProviderError.VerificationRetryAfter, error.RetryAfter);
        Assert.False(error.Lasting);
        Assert.Equal(503, allstarr.Controllers.JellyfinController.MapExternalStreamException(error).statusCode);
        Assert.Empty(fixture.Links);

        var started = Stopwatch.StartNew();
        var again = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => fixture.Open(TimeSpan.FromSeconds(30)));
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(ProviderError.VerificationRetryAfter, again.RetryAfter);
        Assert.Equal(1, fixture.SourceStarts);
    }

    // A source known to start slowly is not waited on for the usual hedge delay: another source that has the song
    // is found as the play begins and starts at once.
    [Fact]
    public async Task SoleSourceFallback_SourceKnownToStartSlowlyIsRacedAtOnceByAnotherThatHasTheSong()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromSeconds(8));
        fixture.RecordStarts(TimeSpan.FromSeconds(9));
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(1500));
        Assert.Contains(fixture.Log.Lines, line => line.StartsWith("Playback moved from community-source to qobuz (slow-start)", StringComparison.Ordinal));
    }

    // Search listed the song at several community sources, and all of them hang. They are no better than a sole source that
    // does: a source that delivers is looked for at once while they start, and doesn't queue behind them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoleSourceFallback_SeveralSlowSourcesAreRacedByOneThatDelivers(bool knownToBeSlow)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromSeconds(12), alsoHanging: ["community-two", "community-three", "community-four"]);
        fixture.ProveHousehold();
        if (knownToBeSlow) fixture.RecordStarts(TimeSpan.FromSeconds(9));
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(1500));
        // The sources already asked are not searched again.
        Assert.Equal(1, fixture.Searches);
    }

    // A source that is quick as a rule but paused for this song starts nothing: the song is looked for elsewhere all the
    // same, and the copy found is raced even though the paused source stands before it.
    [Fact]
    public async Task SoleSourceFallback_AQuickSourcePausedForTheSongDoesNotHideTheOneFound()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromSeconds(12), alsoHanging: ["community-two"], foundLast: true);
        fixture.ProveHousehold();
        fixture.ProveSource();
        fixture.RecordStarts(TimeSpan.FromMilliseconds(400));
        fixture.PauseSource();
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(6));
        Assert.Equal(0, fixture.SourceStarts);
    }

    // A source among the known ones that delivers and starts quickly is enough: nobody else is asked about the song.
    [Fact]
    public async Task SoleSourceFallback_NobodyElseIsAskedWhenAKnownSourceIsQuick()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(2600), alsoHanging: ["community-two"], sourceDelivers: true);
        fixture.ProveSource();
        fixture.RecordStarts(TimeSpan.FromMilliseconds(400));

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("community-source", opened.ServingProviderId);
        Assert.Equal(0, fixture.Searches);
    }

    // The quick source has the song only as an MP3. It plays at once, and a service that delivers is asked for the song
    // beside the audio, so the next play has a better copy to start from. One that doesn't have it isn't asked again today,
    // and one that only has lossy audio itself isn't asked at all.
    [Theory]
    [InlineData(true, false, 1, 1)]
    [InlineData(false, false, 0, 2)]
    [InlineData(true, true, 0, 0)]
    public async Task SoleSourceFallback_ASongThatPlayedInLowerQualityIsLookedForBesideTheAudio(bool found, bool onlyLossy, int links, int searches)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(100), found: found, alsoHanging: ["community-two"],
            sourceDelivers: true, lossy: true, householdOnlyLossy: onlyLossy);
        fixture.ProveSource();
        fixture.ProveHousehold();
        fixture.RecordStarts(TimeSpan.FromMilliseconds(400));

        for (var play = 0; play < 2; play++)
        {
            var opened = await fixture.Open(TimeSpan.FromSeconds(30));
            Assert.NotNull(opened);
            opened.Response.Dispose();
            if (play == 0 || links == 0) Assert.Equal("community-source", opened.ServingProviderId);
            await fixture.WhenRememberedAsync();
        }

        Assert.True(links == fixture.Links.Count, string.Join('\n', fixture.Log.Lines));
        Assert.Equal(searches, fixture.Searches);
    }

    // The quick source is known to have only an MP3, and the play waits for one that may have better but hangs. A service
    // that delivers is asked for the song meanwhile, so the better copy plays right away instead of the next time.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SoleSourceFallback_ABetterCopyIsLookedForWhileTheQuickLowerOneWaits(bool found)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(100), found: found, alsoHanging: ["community-two"],
            sourceDelivers: true, lossy: true);
        fixture.ProveSource();
        fixture.ProveHousehold();
        fixture.RecordStarts(TimeSpan.FromMilliseconds(400), new("audio/mpeg", "mp3", "mp3", 320000, 44100));
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        opened.Response.Dispose();
        Assert.Equal(found ? "qobuz" : "community-source", opened.ServingProviderId);
        if (found) Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        await fixture.WhenRememberedAsync();
        // By its code, and by its name when that finds nothing. The search beside the audio doesn't ask again.
        Assert.Equal(found ? 1 : 2, fixture.Searches);
    }

    // The MP3 waits two seconds for a source that rarely works. A service that delivers was found to have the song and
    // is almost ready by then, so it gets the time it usually needs, and no more than that.
    [Theory]
    [InlineData(2300, "qobuz")]
    [InlineData(20000, "community-source")]
    public async Task SoleSourceFallback_ALowerCopyDoesNotStartAMomentBeforeTheBetterOneFoundIsReady(int readyAfterMs, string served)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromMilliseconds(100), alsoHanging: ["community-two"], sourceDelivers: true,
            lossy: true, householdStartsAfterMs: readyAfterMs);
        fixture.ProveSource();
        fixture.ProveHousehold();
        fixture.RarelyDelivers("community-two");
        fixture.RecordStarts(TimeSpan.FromMilliseconds(400), new("audio/mpeg", "mp3", "mp3", 320000, 44100));
        fixture.RecordHouseholdStarts(TimeSpan.FromMilliseconds(2600), new("audio/flac", "flac", "flac", null, 44100, 16));
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        opened.Response.Dispose();
        Assert.Equal(served, opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3.9));
    }

    // Services that take long to say whether they have the song come before the one that does. Asked in turn they would
    // use up the search's time and the play would fail.
    [Fact]
    public async Task SoleSourceFallback_ServicesSlowToAnswerDoNotHoldUpTheOneThatHasTheSong()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, slowToAnswer: ["slow-one", "slow-two"]);
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    // The first copy found can't play either: the search goes on from what it has. No service is asked twice, and a copy
    // found while the first one was starting is played.
    [Fact]
    public async Task SoleSourceFallback_ACopyFoundMeanwhileIsPlayedWhenTheFirstOneFoundFails()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, failsAfterFound: "found-first");

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.Equal(["found-first", "qobuz"], fixture.Links.Select(link => link.ExternalId.ProviderId).Order());
        Assert.Equal(1, fixture.Searches);
        Assert.Equal(1, fixture.FirstFoundSearches);
    }

    // The first copy found opens slowly, at a source nobody can vouch for. The search goes on beside it, so the listener
    // doesn't wait for a second failure before anyone looks further.
    [Fact]
    public async Task SoleSourceFallback_TheSearchGoesOnWhileAnUnprovenCopyStarts()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, failsAfterFound: "found-first", foundFailsAfterMs: 8000);
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2.5));
        Assert.Equal(1, fixture.Searches);
    }

    // The song's only known source hangs, and so does the first copy found while it does. One nobody can vouch for doesn't
    // end the search: the next service that has the song starts beside both, long before either gives up.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoleSourceFallback_ACopyThatHangsTooDoesNotEndTheSearch(bool householdKnownToDeliver)
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromSeconds(12), slowToAnswer: ["slow-one"],
            failsAfterFound: "found-first", foundFailsAfterMs: 12_000);
        if (householdKnownToDeliver) fixture.ProveHousehold();
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("qobuz", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2.5));
        Assert.Equal(1, fixture.Searches);
    }

    // One lookup can name several sources, as a song page that lists every service does. The first of them hangs like the
    // known one, and the next starts beside both without waiting for a failure.
    [Fact]
    public async Task SoleSourceFallback_EverySourceALookupNamesJoins()
    {
        var fixture = new SoleSourceFixture(TimeSpan.FromSeconds(12), found: false, slowToAnswer: ["named-too"],
            failsAfterFound: "found-first", foundFailsAfterMs: 12_000, namesToo: "named-too");
        var started = Stopwatch.StartNew();

        var opened = await fixture.Open(TimeSpan.FromSeconds(30));

        Assert.NotNull(opened);
        using var response = opened.Response;
        Assert.Equal("named-too", opened.ServingProviderId);
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2.5));
    }

    // Search can name a song by a source that is set to Manual only, and that source may have no more than a preview of it.
    // Pressing the song used to end there, though another service had it.
    [Fact]
    public async Task ManualPick_ASongItsSourceCannotPlayPlaysFromAnotherServiceWithoutBeingLinkedToIt()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, failure: new ProviderError(ProviderErrorKind.IncompatibleMedia), manual: true);

        using var opened = (await fixture.Open(TimeSpan.FromSeconds(20)))!.Response;

        Assert.Equal("qobuz", Assert.Single(opened.Headers.GetValues("X-Allstarr-Provider")));
        Assert.Equal(1, fixture.SourceStarts);
        Assert.Empty(fixture.Links);
        await fixture.WhenRememberedAsync();
        Assert.Equal(["ext-qobuz-song-matched"], fixture.RememberedAs);
    }

    [Fact]
    public async Task ManualPick_AnotherVersionNeverPlaysInstead()
    {
        var fixture = new SoleSourceFixture(TimeSpan.Zero, found: false, failure: new ProviderError(ProviderErrorKind.IncompatibleMedia), manual: true);

        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Open(TimeSpan.FromSeconds(20)));

        Assert.Equal(1, fixture.SourceStarts);
        Assert.Empty(fixture.RememberedAs);
    }

    private sealed class SoleSourceFixture
    {
        private const string Source = "community-source";
        public string[] Codes { get; init; } = ["USUG12400910"];
        /// <summary>Plays the song by Allstarr's own id for it, which the source is linked to.</summary>
        public bool PlaysOwnId { get; init; }
        private readonly Guid recording = Guid.NewGuid();
        private int sourceStarts;
        private int searches;
        private int firstFoundSearches;
        private int sourceReads;
        internal int SourceReads => Volatile.Read(ref sourceReads);
        internal int RememberedSongs { get; private set; }
        /// <summary>The ids the household source's song was remembered by once it played.</summary>
        internal List<string> RememberedAs { get; } = [];
        internal Task WhenRememberedAsync() => gateway.WhenPlayedTracksRememberedAsync();
        internal List<TrackIdentityLinkRequest> Links { get; } = [];
        internal int SourceStarts => Volatile.Read(ref sourceStarts);
        internal int Searches => Volatile.Read(ref searches);
        internal int FirstFoundSearches => Volatile.Read(ref firstFoundSearches);
        internal FallbackLog Log { get; } = new();
        /// <summary>Runs as the play starts asking another source about the song, after it chose its own sources.</summary>
        internal Action? BeforeAsking { get; set; }
        /// <summary>The household source's copy, linked by another play of the same song.</summary>
        internal void LinkAsAnotherPlayWould()
        {
            lock (Links)
                if (Links.Count == 0)
                    Links.Add(new(recording, new("qobuz", ProviderResourceKind.Track, "matched"), ProviderIdentityScope.Catalog,
                        ProviderIdentityVerification.Verified, "availability", 1));
        }
        private readonly ProviderRuntimeHealth health = new();
        private readonly allstarr.Core.Playback.PlaybackDeliveryActivityStore remembersServed = new();
        private readonly ProtocolExecutionContext listener = ClientContext();
        private readonly ProtocolProviderGateway gateway;
        private readonly Mock<IProviderStreamingCapability> source;
        private readonly string[] others;

        internal SoleSourceFixture(TimeSpan sourceFailsAfter, bool found = true, bool sourceRejected = false, bool sourceKnown = true,
            ProviderError? failure = null, string[]? alsoHanging = null, bool sourceDelivers = false, bool foundLast = false,
            string[]? slowToAnswer = null, string? failsAfterFound = null, bool manual = false,
            int foundFailsAfterMs = 600, string? namesToo = null, bool lossy = false, bool householdOnlyLossy = false, int householdStartsAfterMs = 0)
        {
            others = alsoHanging ?? [];
            source = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
            source.As<IProviderDownloadStreamingCapability>();
            source.SetupGet(item => item.ProviderId).Returns(Source);
            source.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
            source.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
                .Returns(async (ProviderExecutionContext context, ProviderStreamLeaseRequest request) =>
                {
                    Interlocked.Increment(ref sourceStarts);
                    try { await Task.Delay(sourceFailsAfter, context.CancellationToken); }
                    catch (OperationCanceledException)
                    { return ProviderOutcome<ProviderStreamLease>.Failure(new ProviderError(ProviderErrorKind.Canceled)); }
                    if (sourceDelivers && lossy)
                        return ProviderOutcome<ProviderStreamLease>.Success(new("lease", new("https://media.example.test/audio"),
                            DateTimeOffset.UtcNow.AddMinutes(1), true, true, new("audio/mpeg", "mp3", "mp3", 320000, 44100),
                            ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(AudioResponse())));
                    if (sourceDelivers)
                        return await Streaming(Source, (_, _) => Task.FromResult(AudioResponse())).Object.GetStreamLeaseAsync(context, request);
                    // What the community download source answers once its download stops by its time limit.
                    return ProviderOutcome<ProviderStreamLease>.Failure(failure ?? ProviderError.ServiceUnavailable());
                });
            var household = Streaming("qobuz", async (request, token) =>
            {
                if (householdStartsAfterMs > 0) await Task.Delay(householdStartsAfterMs, token);
                if (request.Headers.Range == null) return AudioResponse();
                var rest = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = new ByteArrayContent([3, 4]) };
                rest.Content.Headers.ContentRange = new(2, 3, 4);
                return rest;
            });
            if (householdOnlyLossy)
                household.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
                    .Returns(new ProviderMediaFormat("audio/ogg", "ogg", "opus"));
            var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
            metadata.SetupGet(item => item.ProviderId).Returns("qobuz");
            metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            var matched = new ProviderTrackMetadata(new("qobuz", ProviderResourceKind.Track, "matched"),
                found ? "The Black Dog" : "The Black Dog (Piano Cover)", [new ProviderArtistCredit(found ? "Taylor Swift" : "Piano Covers")],
                duration: TimeSpan.FromSeconds(238), isrc: found ? "USUG12400910" : null, isExplicit: false);
            metadata.Setup(item => item.LookupByIsrcAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderIsrcLookupRequest>()))
                .Callback(() => Interlocked.Increment(ref searches))
                .Returns(async (ProviderExecutionContext _, ProviderIsrcLookupRequest asked) =>
                {
                    if (failsAfterFound != null) await Task.Delay(500);
                    return found && asked.Isrc == "USUG12400910" ? ProviderOutcome<ProviderTrackMetadata>.Success(matched)
                        : ProviderOutcome<ProviderTrackMetadata>.Failure(new ProviderError(ProviderErrorKind.NotFound));
                });
            metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .Callback(() => Interlocked.Increment(ref searches))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("qobuz", [matched])));
            // The source's own page, which still answers while its downloads fail.
            var sourceMetadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
            sourceMetadata.SetupGet(item => item.ProviderId).Returns(Source);
            sourceMetadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            sourceMetadata.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(),
                    It.Is<ProviderTrackLookupRequest>(request => request.Id.ProviderId == Source && request.Id.Value == "tidal:1")))
                .Callback(() => Interlocked.Increment(ref sourceReads))
                .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(new(new(Source, ProviderResourceKind.Track, "tidal:1"),
                    "The Black Dog", [new ProviderArtistCredit("Taylor Swift")], duration: TimeSpan.FromSeconds(238),
                    isrc: "USUG12400910", isExplicit: false)));
            var hanging = others.Select(id =>
            {
                var pages = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
                pages.SetupGet(item => item.ProviderId).Returns(id);
                pages.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
                var stream = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
                stream.As<IProviderDownloadStreamingCapability>();
                stream.SetupGet(item => item.ProviderId).Returns(id);
                stream.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
                stream.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
                    .Returns(async (ProviderExecutionContext context, ProviderStreamLeaseRequest _) =>
                    {
                        try { await Task.Delay(Timeout.Infinite, context.CancellationToken); }
                        catch (OperationCanceledException) { }
                        return ProviderOutcome<ProviderStreamLease>.Failure(new ProviderError(ProviderErrorKind.Canceled));
                    });
                return (Id: id, Pages: pages.Object, Stream: stream.Object);
            }).ToArray();
            // Services that are asked about the song but never say whether they have it.
            var silent = (slowToAnswer ?? []).Select(id => (Id: id, Pages: Pages(id, async context =>
            {
                await Task.Delay(Timeout.Infinite, context.CancellationToken);
                throw new InvalidOperationException();
            }), Stream: Streaming(id, (_, _) => Task.FromResult(AudioResponse())).Object)).ToArray();
            // One that has the song and says so before the household source does, but can't play it.
            var broken = failsAfterFound == null ? [] : new[] { (Id: failsAfterFound, Pages: Pages(failsAfterFound, async _ =>
            {
                Interlocked.Increment(ref firstFoundSearches);
                await Task.Delay(400);
                return ProviderOutcome<ProviderTrackMetadata>.Success(new(new(failsAfterFound, ProviderResourceKind.Track, "matched"), "The Black Dog",
                    [new ProviderArtistCredit("Taylor Swift")], duration: TimeSpan.FromSeconds(238), isrc: "USUG12400910", isExplicit: false));
            }), Stream: Streaming(failsAfterFound, async (_, cancellation) =>
            {
                await Task.Delay(foundFailsAfterMs, cancellation);
                throw new HttpRequestException("The copy can't be read.");
            }).Object) };
            var asked = silent.Concat(broken).Append((Id: "qobuz", Pages: metadata.Object, Stream: household.Object)).ToArray();
            var known = new[] { source.Object }.Concat(hanging.Select(item => item.Stream)).ToArray();
            var descriptors = MetadataRegistry([metadata.Object, sourceMetadata.Object, .. hanging.Concat(silent).Concat(broken).Select(item => item.Pages)]);
            var registry = new ProviderRegistry([
                new(descriptors.GetRequired(Source), [sourceMetadata.Object, source.Object]),
                .. hanging.Concat(silent).Concat(broken).Select(item => new ProviderRegistration(descriptors.GetRequired(item.Id), [item.Pages, item.Stream])),
                new(descriptors.GetRequired("qobuz"), [metadata.Object, household.Object])]);
            var router = new Mock<IProviderRouter>(MockBehavior.Strict);
            router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
                .ReturnsAsync((ProviderRouteRequest request) =>
                {
                    // Like the real router, an expired request is refused rather than planned.
                    if (request.Deadline <= DateTimeOffset.UtcNow) throw new TimeoutException("The provider route deadline has expired.");
                    if (request.SourceTrackId == null)
                    {
                        BeforeAsking?.Invoke();
                        return Plan(request, registry, asked.Single(item => item.Id == request.ProviderPriority.Single()).Stream);
                    }
                    if (request.SourceTrackId.ProviderId != Source && !PlaysOwnId) return Matched(Plan(request, registry, household.Object));
                    var linked = Links.Count > 0;
                    var copies = asked.Where(item => Linked(item.Id)).Select(item => item.Stream).ToArray();
                    // Asked whether one source has a copy of the song, the router names that source or none. Like the real
                    // one, it reads the song's links through the song's own source and names nothing when that is left out.
                    if (request.OperationId == "playback-alternative")
                        return Matched(Plan(request, registry, request.ProviderPriority.Contains(request.SourceTrackId.ProviderId)
                            ? copies.Where(copy => request.ProviderPriority.Contains(copy.ProviderId)).ToArray() : []));
                    if (sourceRejected)
                    {
                        if (!linked) return SourceRejectedPlan(request);
                        return Matched(Plan(request, registry, copies));
                    }
                    return linked || PlaysOwnId ? Matched(Plan(request, registry, foundLast ? [.. known, .. copies] : [.. copies, .. known]))
                        : Plan(request, registry, known);
                });
            router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
                .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry,
                    request.ProviderPriority.SequenceEqual([Source]) ? sourceMetadata.Object
                        : asked.Single(item => item.Id == request.ProviderPriority.Single()).Pages));
            router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(), It.IsAny<int>(), It.IsAny<ProviderError>()))
                .Returns((ProviderRoutePlan<IProviderStreamingCapability> plan, int index, ProviderError error) => new ProviderFallbackDecision<IProviderStreamingCapability>(
                    index + 1 < plan.Candidates.Count ? ProviderFallbackDisposition.Advance : ProviderFallbackDisposition.Exhausted, error.Code, null));
            var identities = new Mock<ITrackIdentityService>();
            // A song only ever listed at the source and never opened has no recording and no stored metadata, so nothing
            // names it until it is remembered from what is known about it.
            var sourceRemembered = false;
            identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(),
                    It.Is<ProviderExternalResourceId>(track => track.ProviderId == Source && track.Value == "tidal:1"),
                    It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback(() => sourceRemembered = true).ReturnsAsync(recording);
            identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(),
                    It.Is<ProviderExternalResourceId>(track => track.ProviderId == "qobuz"),
                    It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback<ProviderExecutionContext, ProviderExternalResourceId, string, ProviderIdentityScope, string?, CancellationToken>(
                    (_, _, publicId, _, _, _) => RememberedAs.Add(publicId)).ReturnsAsync(recording);
            identities.Setup(item => item.RememberPlaybackMetadataAsync(It.IsAny<ProviderExecutionContext>(),
                    It.Is<ProviderExternalResourceId>(track => track.ProviderId == Source && track.Value == "tidal:1"),
                    It.IsAny<Song>(), It.IsAny<CancellationToken>()))
                .Callback<ProviderExecutionContext, ProviderExternalResourceId, Song, CancellationToken>((_, _, song, _) =>
                {
                    if (sourceRemembered && song.Title == "The Black Dog" && song.Isrc == "USUG12400910") RememberedSongs++;
                })
                .Returns(Task.CompletedTask);
            identities.Setup(item => item.GetRecordingAvailabilityAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => !sourceKnown && RememberedSongs == 0 ? null : new ProviderRecordingAvailabilityRequest(recording.ToString("D"),
                    "The Black Dog", ["Taylor Swift"], Codes[0], 238000,
                    asked.Where(item => Linked(item.Id)).ToDictionary(item => item.Id, _ => "matched").Append(new(Source, "tidal:1")).ToDictionary())
                { ExplicitContentLyrics = 0, Isrcs = Codes });
            identities.Setup(item => item.LinkAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<TrackIdentityLinkRequest>(), It.IsAny<CancellationToken>()))
                .Callback<ProviderExecutionContext, TrackIdentityLinkRequest, CancellationToken>((_, request, _) =>
                {
                    lock (Links)
                    {
                        Links.Add(request);
                        if (namesToo != null) Links.Add(request with { ExternalId = new(namesToo, ProviderResourceKind.Track, "matched") });
                    }
                })
                .ReturnsAsync(new TrackIdentityLinkResult(TrackIdentityLinkStatus.Created, recording, Guid.NewGuid(), null));
            identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Song { ExternalProvider = Source, ExternalId = "tidal:1", ExplicitContentLyrics = 0 },
                    new Song { ExternalProvider = "qobuz", ExternalId = "matched", ExplicitContentLyrics = 0 }]);
            var policies = new Mock<IEffectiveProviderPolicyResolver>();
            policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EffectiveProviderPolicySnapshot(
                    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty.Add(ProviderCapabilityKind.Streaming,
                        [Source, .. others, .. asked.Select(item => item.Id)]),
                    ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                {
                    ProviderModes = manual ? ImmutableDictionary<string, ProviderUseMode>.Empty.Add(Source, ProviderUseMode.ManualOnly)
                        : ImmutableDictionary<string, ProviderUseMode>.Empty
                });
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Providers:StreamingOrder"] = string.Join(',', [Source, .. others, .. asked.Select(item => item.Id)]),
                ["Cache:SearchBudgetMilliseconds"] = "3500",
                ["ProtocolExecution:DownloadStreamTimeoutSeconds"] = "30"
            }).Build();
            gateway = new(router.Object, registry, new HttpClientFactory(), configuration, identities: identities.Object,
                applicationCache: lossy ? new TestMemoryApplicationCache() : null, effectivePolicies: policies.Object, outcomes: health, audioVerifier: FixtureAudioVerifier.Instance, logger: Log,
                playbackActivity: remembersServed);

            bool Linked(string provider) { lock (Links) return Links.Any(link => link.ExternalId.ProviderId == provider); }

            static IProviderMetadataCapability Pages(string id, Func<ProviderExecutionContext, Task<ProviderOutcome<ProviderTrackMetadata>>> lookup)
            {
                var pages = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
                pages.SetupGet(item => item.ProviderId).Returns(id);
                pages.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
                pages.Setup(item => item.LookupByIsrcAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderIsrcLookupRequest>()))
                    .Returns((ProviderExecutionContext context, ProviderIsrcLookupRequest _) => lookup(context));
                return pages.Object;
            }

            ProviderRoutePlan<IProviderStreamingCapability> Matched(ProviderRoutePlan<IProviderStreamingCapability> plan) => plan with
            {
                Candidates = plan.Candidates.Select(candidate => Linked(candidate.Provider.Id)
                    ? candidate with { TrackId = new(candidate.Provider.Id, ProviderResourceKind.Track, "matched") }
                    : PlaysOwnId && candidate.Provider.Id == Source ? candidate with { TrackId = new(Source, ProviderResourceKind.Track, "tidal:1") }
                    : candidate).ToArray()
            };

            static ProviderRoutePlan<IProviderStreamingCapability> SourceRejectedPlan(ProviderRouteRequest request) => new(request, [],
                new ProviderRouteDecisionRecord(request.CorrelationId, ProviderCapabilityKind.Streaming, null, null,
                [
                    new ProviderRouteCandidateDecision(Source, null, ProviderRouteDecisionStatus.Rejected, "circuit-open", 0),
                    new ProviderRouteCandidateDecision("qobuz", null, ProviderRouteDecisionStatus.Rejected, "verified-identity-required", 1)
                ]));
        }

        // The pause a failed start leaves on the song at this source.
        internal void PauseSource() => health.ObservePlayback(
            new ProviderExecutionContext(ClientContext().RequireActor(), Source, null,
                new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                    ProviderExplicitContentPolicy.Allow, true, true, true, [Source]),
                "pause", "pause", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None),
            new(Source, ProviderResourceKind.Track, "tidal:1"), PausedQuality(), ProviderError.ServiceUnavailable(), TimeSpan.FromSeconds(15));

        // Starts the source made earlier, which the start order and hedge read.
        internal void RecordStarts(TimeSpan elapsed, ProviderMediaFormat? sourceMedia = null)
        {
            foreach (var provider in others.Prepend(Source))
                for (var index = 0; index < 3; index++)
                    health.ObservePlaybackStart(ContextOf(provider), PausedQuality(), elapsed, provider == Source ? sourceMedia : null);
        }

        internal void RecordHouseholdStarts(TimeSpan elapsed, ProviderMediaFormat media)
        {
            for (var index = 0; index < 5; index++)
                health.ObservePlaybackStart(ContextOf("qobuz"), PausedQuality(), elapsed, media);
        }

        /// <summary>The source played one song lately, losslessly, and kept the listener waiting for the others.</summary>
        internal void RarelyDelivers(string provider)
        {
            health.ObservePlaybackStart(ContextOf(provider), PausedQuality(), TimeSpan.FromSeconds(8),
                new("audio/flac", "flac", "flac", null, 44100, 16));
            health.ObservePlayback(ContextOf(provider), new(provider, ProviderResourceKind.Track, "played"), PausedQuality(), null,
                TimeSpan.FromSeconds(8), null);
            for (var song = 0; song < 5; song++)
                health.ObserveSlowPlayback(ContextOf(provider), new(provider, ProviderResourceKind.Track, $"slow-{song}"), PausedQuality(),
                    TimeSpan.FromSeconds(6));
        }

        internal void ProveHousehold()
        {
            for (var song = 0; song < 3; song++)
                health.ObservePlayback(ContextOf("qobuz"), new("qobuz", ProviderResourceKind.Track, $"played-{song}"), PausedQuality(), null,
                    TimeSpan.FromMilliseconds(400), null);
        }

        /// <summary>The source has played songs lately, so it starts alone instead of beside another source.</summary>
        internal void ProveSource()
        {
            for (var song = 0; song < 3; song++)
                health.ObservePlayback(SourceContext(), new(Source, ProviderResourceKind.Track, $"played-{song}"), PausedQuality(), null,
                    TimeSpan.FromMilliseconds(400), null);
        }

        private static ProviderExecutionContext SourceContext() => ContextOf(Source);

        private static ProviderExecutionContext ContextOf(string provider) => new(ClientContext().RequireActor(), provider, null,
            new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, true, true, true, [provider]),
            "start", "start", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

        private static ProviderAudioQuality PausedQuality() => AudioQualityPolicy.Limit(
            AudioQualityPolicy.RequestedQuality(AudioQualityPolicy.DefaultStep), AudioQualityPolicy.DefaultStep);

        internal Task<ProtocolProviderStream?> Open(TimeSpan deadline, bool download = false, string? range = null)
        {
            var context = new ProtocolExecutionContext(listener.Protocol, listener.BackendInstanceId, listener.VerifiedBackendPrincipalId,
                listener.Principal, listener.CorrelationId, DateTimeOffset.UtcNow.Add(deadline), CancellationToken.None, listener.Client)
            { IsOriginalDownload = download, RetainOriginalMedia = download };
            return PlaysOwnId ? gateway.OpenStreamAsync(context, "allstarr", recording.ToString("D"), ProviderAudioQuality.Any, range)
                : gateway.OpenStreamAsync(context, Source, "tidal:1", ProviderAudioQuality.Any, range);
        }
    }

    private sealed class FallbackLog : ILogger<ProtocolProviderGateway>
    {
        private readonly object sync = new();
        private readonly List<string> lines = [];
        public IReadOnlyList<string> Lines { get { lock (sync) return lines.ToArray(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level < LogLevel.Information) return;
            lock (sync) lines.Add(formatter(state, exception));
        }
    }
}
