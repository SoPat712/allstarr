using allstarr.Core.Caching;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Collections.Immutable;
using allstarr.Core.Capabilities;
using allstarr.Core.Settings;
using allstarr.Models.Settings;
using allstarr.Services.MusicBrainz;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed class MusicBrainzServiceTests
{
    [Theory]
    [InlineData(ProviderUseMode.ManualOnly, 1)]
    [InlineData(ProviderUseMode.Off, 0)]
    public async Task SourcePolicyBlocksAutomaticLinksAndOffBlocksDirectReads(ProviderUseMode mode, int expectedReads)
    {
        var handler = new QueueHandler(_ => Json("{\"recordings\":[]}"));
        var policy = new EffectiveProviderPolicySnapshot(
            ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
            ImmutableHashSet<string>.Empty, "lossless", 0)
        {
            ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("musicbrainz", mode)
        };
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(policy);
        var service = Create(new RecordingFactory(handler), providerPolicies: policies.Object);

        Assert.Empty(await service.LookupPlatformLinksAsync("USABC1234567", null, null));
        Assert.Null(await service.LookupArtistAddressesAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833"));
        Assert.Null(await service.LookupAddressArtistsAsync(["https://tidal.com/artist/3"]));
        Assert.Equal(0, handler.Calls);
        Assert.Null(await service.LookupByIsrcAsync("USABC1234567"));
        Assert.Equal(expectedReads, handler.Calls);
    }

    [Fact]
    public async Task ArtistAddresses_LeaveOutTheEndedOnesAndSayWhoElseAPageIsListedFor()
    {
        const string artist = "31e68c1d-31f9-432c-a3a4-13aef4a53833", other = "41e68c1d-31f9-432c-a3a4-13aef4a53833";
        const string deezer = "https://www.deezer.com/artist/1", tidal = "https://tidal.com/artist/3";
        var handler = new QueueHandler(
            _ => Json($$$"""
                {"id":"{{{artist}}}","name":"Artist","relations":[
                {"type":"free streaming","ended":false,"url":{"resource":"{{{deezer}}}"}},{"type":"streaming","ended":false,"url":{"resource":"{{{tidal}}}"}},
                {"type":"purchase for download","ended":false,"url":{"resource":"{{{tidal}}}"}},{"type":"streaming","ended":true,"url":{"resource":"https://tidal.com/artist/4"}}]}
                """),
            _ => Json($$$"""
                {"url-count":2,"url-offset":0,"urls":[
                {"resource":"{{{deezer}}}","relations":[{"ended":false,"artist":{"id":"{{{artist}}}","name":"Artist"}},{"ended":true,"artist":{"id":"{{{other}}}","name":"Old"}}]},
                {"resource":"{{{tidal}}}","relations":[{"ended":false,"artist":{"id":"{{{artist}}}","name":"Artist"}},{"ended":false,"artist":{"id":"{{{other}}}","name":"Other"}}]}]}
                """),
            // One address alone is answered as itself, not as a list.
            _ => Json($$$"""{"id":"51e68c1d-31f9-432c-a3a4-13aef4a53833","resource":"{{{deezer}}}","relations":[{"ended":false,"artist":{"id":"{{{artist}}}","name":"Artist"}}]}"""),
            _ => new(HttpStatusCode.NotFound));
        var service = Create(new RecordingFactory(handler));

        var listed = await service.LookupArtistAddressesAsync(artist);
        Assert.Equal((artist, 2), (listed!.ArtistId, listed.Addresses.Count));
        Assert.Equal([deezer, tidal], listed.Addresses);
        var artists = (await service.LookupAddressArtistsAsync([tidal, deezer]))!;
        Assert.Equal([artist], artists[deezer]);
        Assert.Equal([artist, other], artists[tidal]);
        Assert.Equal([artist], (await service.LookupAddressArtistsAsync([deezer]))![deezer]);
        Assert.Empty((await service.LookupAddressArtistsAsync(["https://www.deezer.com/artist/999"]))!);
        Assert.Equal(4, handler.Calls);
        // Asked again in any order, the answers are the saved ones.
        await service.LookupArtistAddressesAsync(artist);
        await service.LookupAddressArtistsAsync([deezer, tidal]);
        Assert.Equal(4, handler.Calls);
        Assert.Equal("?fmt=json&inc=artist-rels&resource=https%3A%2F%2Ftidal.com%2Fartist%2F3&resource=https%3A%2F%2Fwww.deezer.com%2Fartist%2F1",
            handler.RequestUris.ElementAt(1).Query);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"id\":\"31e68c1d-31f9-432c-a3a4-13aef4a53833\",\"isrcs\":[\"GBAYE0601498\"]}]")]
    [InlineData("[{\"id\":\"31e68c1d-31f9-432c-a3a4-13aef4a53833\",\"isrcs\":[\"USABC1234567\"]},{\"id\":\"41e68c1d-31f9-432c-a3a4-13aef4a53833\",\"isrcs\":[\"USABC1234567\"]}]")]
    public async Task IsrcLookup_RejectsMissingMismatchedOrAmbiguousEvidence(string recordings)
    {
        var handler = new QueueHandler(_ => Json("{\"recordings\":" + recordings + "}"));
        var service = Create(new RecordingFactory(handler));
        Assert.Null(await service.LookupByIsrcAsync("USABC1234567"));
        Assert.Null(await service.LookupByIsrcAsync("USABC1234567"));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task IsrcLookup_UsesNamedCurrentClientWithoutCredentialsAndCachesHits()
    {
        var handler = new QueueHandler(
            _ => Json("""{"recordings":[{"id":"31e68c1d-31f9-432c-a3a4-13aef4a53833","isrcs":["USABC1234567"]}]}"""));
        var factory = new RecordingFactory(handler);
        factory.Client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", "must-not-leave");
        var service = Create(factory);

        Assert.NotNull(await service.LookupByIsrcAsync("us-abc-12-34567"));
        Assert.NotNull(await service.LookupByIsrcAsync("USABC1234567"));

        Assert.Equal(MusicBrainzService.HttpClientName, factory.ClientName);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("/ws/2/isrc/USABC1234567", handler.RequestUris.Single().AbsolutePath);
        // MusicBrainz answers 400 to an ISRC read that asks for release groups, genres or tags.
        Assert.Equal("?fmt=json&inc=artists+releases+isrcs", handler.RequestUris.Single().Query);
        Assert.Null(handler.Authorizations.Single());
        Assert.Equal(MusicBrainzService.UserAgent, handler.UserAgents.Single());
    }

    [Fact]
    public async Task ResolveRecording_EscapesLuceneAndSelectsIdentityEvidenceInsteadOfFirstResult()
    {
        const string selectedId = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        var clock = new ManualTimeProvider();
        var handler = new QueueHandler(
            _ => Json("""
                {"recordings":[
                  {"id":"41e68c1d-31f9-432c-a3a4-13aef4a53833","score":100,"title":"Wrong","length":180000,"artist-credit":[{"name":"Artist (US)"}]},
                  {"id":"31e68c1d-31f9-432c-a3a4-13aef4a53833","score":95,"title":"AC/DC: Live?","length":181000,"artist-credit":[{"name":"Artist (US)"}]}
                ]}
                """),
            request =>
            {
                Assert.EndsWith($"/recording/{selectedId}", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
                return Json($$$"""{"id":"{{{selectedId}}}","title":"AC/DC: Live?","length":181000,"artist-credit":[{"name":"Artist","joinphrase":" & ","artist":{"name":"Artist","aliases":[{"name":"Artist alias","primary":true}]}},{"name":"Guest"}],"aliases":[{"name":"Alternate title","locale":"en"}],"releases":[{"id":"51e68c1d-31f9-432c-a3a4-13aef4a53833","title":"Live release","artist-credit":[{"name":"Artist & Guest"}]}],"genres":[{"name":"Rock","count":4}]}""");
            })
        { Clock = clock };
        var service = Create(new RecordingFactory(handler), timeProvider: clock);

        var matchTask = service.ResolveRecordingAsync(
            null, null, "AC/DC: Live?", "Artist (US)", 180000);
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.NextTimerAsync());
        clock.Advance(TimeSpan.FromSeconds(1));
        var match = await matchTask;

        Assert.NotNull(match);
        Assert.Equal(selectedId, match.Recording.Id);
        Assert.InRange(match.Confidence, .9, 1);
        Assert.Equal("Alternate title", Assert.Single(match.Recording.Aliases!).Name);
        Assert.Equal(" & ", match.Recording.ArtistCredit![0].JoinPhrase);
        Assert.Equal("Artist alias", Assert.Single(match.Recording.ArtistCredit[0].Artist!.Aliases!).Name);
        Assert.Equal("Live release", Assert.Single(match.Recording.Releases!).Title);
        Assert.Equal(TimeSpan.FromSeconds(1), handler.RequestTimes[1] - handler.RequestTimes[0]);
        var query = Uri.UnescapeDataString(handler.RequestUris[0].Query);
        Assert.Contains("recording:\"AC\\/DC\\: Live\\?\"", query, StringComparison.Ordinal);
        Assert.Contains("artist:\"Artist \\(US\\)\"", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveRecording_PrefersMbidThenIsrcBeforeTextSearch()
    {
        const string mbid = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        var mbidHandler = new QueueHandler(_ => Json($$"""{"id":"{{mbid}}","title":"MBID hit"}"""));
        var mbidMatch = await Create(new RecordingFactory(mbidHandler)).ResolveRecordingAsync(
            mbid, "USABC1234567", "Text title", "Text artist", 180_000);

        Assert.Equal(1, mbidMatch!.Confidence);
        Assert.Single(mbidHandler.RequestUris);
        Assert.Contains($"/recording/{mbid}", mbidHandler.RequestUris[0].AbsolutePath, StringComparison.Ordinal);

        var isrcHandler = new QueueHandler(
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => Json("""{"recordings":[{"id":"41e68c1d-31f9-432c-a3a4-13aef4a53833","isrcs":["USABC1234567"]}]}"""));
        var isrcMatch = await Create(new RecordingFactory(isrcHandler)).ResolveRecordingAsync(
            mbid, "USABC1234567", "Text title", "Text artist", 180_000);

        Assert.Equal(.98, isrcMatch!.Confidence);
        Assert.Equal(2, isrcHandler.Calls);
        Assert.Contains($"/recording/{mbid}", isrcHandler.RequestUris[0].AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("/ws/2/isrc/USABC1234567", isrcHandler.RequestUris[1].AbsolutePath);
        Assert.DoesNotContain(isrcHandler.RequestUris, uri => uri.Query.Contains("recording", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BrainzMashSource_IsolatedAndLoadsCanonicalHierarchy()
    {
        const string artistId = "11e68c1d-31f9-432c-a3a4-13aef4a53833";
        const string releaseGroupId = "21e68c1d-31f9-432c-a3a4-13aef4a53833";
        const string releaseId = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        var handler = new QueueHandler(
            _ => Json($$$"""{"id":"{{{artistId}}}","name":"Artist","sort-name":"Artist"}"""),
            _ => Json($$$"""{"id":"{{{releaseGroupId}}}","title":"Album","primary-type":"Album","artist-credit":[{"name":"Artist","artist":{"id":"{{{artistId}}}","name":"Artist"}}]}"""),
            _ => Json($$$"""{"id":"{{{releaseId}}}","title":"Album","release-group":{"id":"{{{releaseGroupId}}}","title":"Album"},"media":[{"position":1,"track-count":1,"tracks":[{"id":"41e68c1d-31f9-432c-a3a4-13aef4a53833","position":1,"title":"Song","recording":{"id":"51e68c1d-31f9-432c-a3a4-13aef4a53833","title":"Song"}}]}]}"""));
        var service = Create(
            new RecordingFactory(handler),
            new MusicBrainzSettings
            {
                Enabled = true,
                SourceId = "BrainzMash",
                BaseUrl = "https://api.brainzmash.test/ws/2",
                RateLimitMs = 1000
            });

        Assert.Equal("Artist", (await service.LookupArtistByMbidAsync(artistId))!.Name);
        Assert.Equal("Album", (await service.LookupReleaseGroupByMbidAsync(releaseGroupId))!.Title);
        var release = await service.LookupReleaseByMbidAsync(releaseId);

        Assert.Equal("brainzmash", service.ConfiguredSourceId);
        Assert.Equal("brainzmash:ws2", service.ConfiguredSourceRevision);
        Assert.Equal("Song", Assert.Single(Assert.Single(release!.Media!).Tracks!).Recording!.Title);
        Assert.Collection(
            handler.RequestUris,
            uri => Assert.EndsWith($"/artist/{artistId}", uri.AbsolutePath, StringComparison.Ordinal),
            uri => Assert.EndsWith($"/release-group/{releaseGroupId}", uri.AbsolutePath, StringComparison.Ordinal),
            uri => Assert.EndsWith($"/release/{releaseId}", uri.AbsolutePath, StringComparison.Ordinal));
        Assert.All(handler.RequestUris, uri => Assert.Equal("api.brainzmash.test", uri.Host));
        Assert.Equal(
            $"Allstarr/{AppVersion.Version} (+https://github.com/SoPat712/allstarr)",
            MusicBrainzService.UserAgent);
        Assert.All(handler.UserAgents, userAgent => Assert.Equal(MusicBrainzService.UserAgent, userAgent));
    }

    [Fact]
    public async Task AuthorizedUserAgentOverride_ReplacesFactoryHeaderWithoutChangingSourceIdentity()
    {
        const string temporaryIdentity = "DroppedNeedleApp/backend-test";
        var handler = new QueueHandler(_ => Json("""{"recordings":[]}"""));
        var factory = new RecordingFactory(handler);
        factory.Client.DefaultRequestHeaders.UserAgent.ParseAdd("stale/header");
        var service = Create(
            factory,
            new MusicBrainzSettings
            {
                Enabled = true,
                SourceId = "brainzmash",
                BaseUrl = "https://api.brainzmash.test/ws/2",
                AuthorizedUserAgentOverride = temporaryIdentity
            });

        Assert.Empty(await service.SearchRecordingsAsync("Missing song", "Missing artist"));

        Assert.Equal(temporaryIdentity, service.ConfiguredUserAgent);
        Assert.Equal("brainzmash:ws2", service.ConfiguredSourceRevision);
        Assert.Equal(temporaryIdentity, Assert.Single(handler.UserAgents));
    }

    [Theory]
    [InlineData("bad\rheader")]
    [InlineData("bad\nheader")]
    public void AuthorizedUserAgentOverride_RejectsHeaderInjection(string value)
    {
        Assert.Throws<InvalidOperationException>(() => Create(
            new RecordingFactory(new QueueHandler(_ => Json("{}"))),
            new MusicBrainzSettings
            {
                Enabled = true,
                AuthorizedUserAgentOverride = value
            }));
    }

    [Fact]
    public async Task AmbiguousTextCandidatesRemainUnresolvedWithoutDetailLookup()
    {
        var handler = new QueueHandler(_ => Json("""
            {"recordings":[
              {"id":"31e68c1d-31f9-432c-a3a4-13aef4a53833","score":95,"title":"Same","length":180000,"artist-credit":[{"name":"Artist"}]},
              {"id":"41e68c1d-31f9-432c-a3a4-13aef4a53833","score":95,"title":"Same","length":180000,"artist-credit":[{"name":"Artist"}]}
            ]}
            """));

        var match = await Create(new RecordingFactory(handler)).ResolveRecordingAsync(
            null, null, "Same", "Artist", 180_000);

        Assert.Null(match);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task SearchBoundsAreRejectedBeforeNetworkUse()
    {
        var handler = new QueueHandler(_ => throw new InvalidOperationException("must not request"));
        var service = Create(new RecordingFactory(handler));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SearchRecordingsAsync(new string('x', 501), "Artist"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.SearchRecordingsAsync("Title", "Artist", 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.SearchRecordingsAsync("Title", "Artist", 26));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Lookup_RejectsOversizedResponsesAndHonorsRetryAfter()
    {
        var oversized = Json("{}");
        oversized.Content.Headers.ContentLength = MusicBrainzService.MaximumResponseBytes + 1;
        var oversizedError = await Assert.ThrowsAsync<MusicBrainzLookupException>(() =>
            Create(new RecordingFactory(new QueueHandler(_ => oversized)))
                .LookupByMbidAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833"));
        Assert.False(oversizedError.Retryable);
        Assert.Equal("catalog_source_response_too_large", oversizedError.Code);

        var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        unavailable.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        var retryError = await Assert.ThrowsAsync<MusicBrainzLookupException>(() =>
            Create(new RecordingFactory(new QueueHandler(_ => unavailable)))
                .LookupByMbidAsync("41e68c1d-31f9-432c-a3a4-13aef4a53833"));
        Assert.True(retryError.Retryable);
        Assert.Equal(MusicBrainzService.BusyCode, retryError.Code);
        Assert.Equal(TimeSpan.FromSeconds(7), retryError.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Busy_SaysSoInPlainWordsAndPausesEveryRequestUntilRetryAfter(HttpStatusCode status)
    {
        const string first = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        const string second = "41e68c1d-31f9-432c-a3a4-13aef4a53833";
        var clock = new ManualTimeProvider();
        var handler = new QueueHandler(
            _ =>
            {
                var answer = new HttpResponseMessage(status);
                answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                return answer;
            },
            _ => Json($$"""{"id":"{{second}}","title":"After the pause"}"""))
        { Clock = clock };
        var service = Create(new RecordingFactory(handler), timeProvider: clock);

        var busy = await Assert.ThrowsAsync<MusicBrainzLookupException>(() => service.LookupByMbidAsync(first));
        Assert.True(busy.Retryable);
        Assert.Equal(MusicBrainzService.BusyCode, busy.Code);
        Assert.Equal("MusicBrainz is busy; Allstarr will try again later.", busy.Message);
        Assert.Equal("MusicBrainz", busy.ServiceName);
        Assert.Equal(TimeSpan.FromSeconds(30), busy.RetryAfter);

        // Another question during the pause is answered "busy" at once, without asking MusicBrainz.
        clock.Advance(TimeSpan.FromSeconds(10));
        var paused = await Assert.ThrowsAsync<MusicBrainzLookupException>(() => service.LookupByMbidAsync(second));
        Assert.Equal(MusicBrainzService.BusyCode, paused.Code);
        Assert.Equal(TimeSpan.FromSeconds(20), paused.RetryAfter);
        Assert.Equal(1, handler.Calls);

        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal("After the pause", (await service.LookupByMbidAsync(second))?.Title);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(TimeSpan.FromSeconds(30), handler.RequestTimes[1] - handler.RequestTimes[0]);
    }

    [Fact]
    public async Task Busy_WithoutRetryAfterWaitsBrieflyInPlaceThenAsksAgain()
    {
        const string mbid = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        var clock = new ManualTimeProvider();
        var handler = new QueueHandler(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => Json($$"""{"id":"{{mbid}}","title":"Second try"}"""))
        { Clock = clock };
        var service = Create(new RecordingFactory(handler), timeProvider: clock);

        var busy = await Assert.ThrowsAsync<MusicBrainzLookupException>(() => service.LookupByMbidAsync(mbid));
        Assert.Null(busy.RetryAfter);

        var retry = service.LookupByMbidAsync(mbid);
        Assert.Equal(TimeSpan.FromSeconds(2), await clock.NextTimerAsync());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("Second try", (await retry)?.Title);
        Assert.Equal(TimeSpan.FromSeconds(2), handler.RequestTimes[1] - handler.RequestTimes[0]);
    }

    [Fact]
    public async Task Busy_ForHoursIsNotedOnceEveryTenMinutes()
    {
        var clock = new ManualTimeProvider();
        var handler = new QueueHandler([.. Enumerable.Repeat<Func<HttpRequestMessage, HttpResponseMessage>>(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), 5)])
        { Clock = clock };
        var logger = new Mock<ILogger<MusicBrainzService>>();
        logger.Setup(item => item.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var service = Create(new RecordingFactory(handler), timeProvider: clock, logger: logger.Object);
        string[] Notes() => logger.Invocations.Where(item => item.Method.Name == nameof(ILogger.Log))
            .Select(item => item.Arguments[2].ToString()!).Where(text => text.Contains("is busy")).ToArray();

        foreach (var minutes in new[] { 0, 3, 3, 3 })
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            await Assert.ThrowsAsync<MusicBrainzLookupException>(() => service.LookupByMbidAsync(Guid.NewGuid().ToString("D")));
        }
        Assert.Contains("since the last note: 1;", Assert.Single(Notes()));

        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<MusicBrainzLookupException>(() => service.LookupByMbidAsync(Guid.NewGuid().ToString("D")));
        Assert.Contains("since the last note: 4;", Notes()[^1]);
        Assert.Equal(2, Notes().Length);
        Assert.Equal(5, handler.Calls);
    }

    private const string FirstServer = "musicbrainz.org", SecondServer = "mirror.example.test";

    private static MusicBrainzSettings TwoServers(string first = "https://musicbrainz.org/ws/2",
        string second = "https://mirror.example.test/ws/2") => new() { BaseUrl = first, SecondBaseUrl = second, RateLimitMs = 200 };

    private static QueueHandler ByHost(ManualTimeProvider clock, Func<string, HttpResponseMessage> answer) =>
        new([.. Enumerable.Repeat<Func<HttpRequestMessage, HttpResponseMessage>>(request => answer(request.RequestUri!.Host), 20)])
        { Clock = clock };

    private static string NewId() => Guid.NewGuid().ToString("D");

    [Fact]
    public async Task TwoServers_ShareTheLookupsAndEachKeepsItsOwnPace()
    {
        var clock = new ManualTimeProvider();
        var handler = ByHost(clock, _ => Json("{}"));
        var service = Create(new RecordingFactory(handler), TwoServers(), clock);

        await service.LookupByMbidAsync(NewId());
        await service.LookupByMbidAsync(NewId());
        Assert.Equal([FirstServer, SecondServer], handler.RequestUris.Select(item => item.Host));
        Assert.Equal(handler.RequestTimes[0], handler.RequestTimes[1]);

        // Both have had their request of this second.
        var third = service.LookupByMbidAsync(NewId());
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.NextTimerAsync());
        Assert.Equal(2, handler.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        await third;
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("https://musicbrainz.org/ws/2", "mb.videolan.org")]
    [InlineData("https://mirror.example.test/ws/2", null)]
    public async Task TheDefaultSecondServer_JoinsMusicBrainzOrgAndNoServerSomebodyChose(string first, string? second)
    {
        var clock = new ManualTimeProvider();
        var handler = ByHost(clock, _ => Json("{}"));
        var service = Create(new RecordingFactory(handler), new MusicBrainzSettings { BaseUrl = first, RateLimitMs = 1000 }, clock);

        await service.LookupByMbidAsync(NewId());
        var next = service.LookupByMbidAsync(NewId());
        if (second == null)
        {
            await clock.NextTimerAsync();
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await next;

        Assert.Equal(second ?? new Uri(first).Host, handler.RequestUris[1].Host);
    }

    [Fact]
    public async Task TwoServers_TheOtherOneAnswersWhileOneIsBusy()
    {
        var clock = new ManualTimeProvider();
        var bothBusy = false;
        var handler = ByHost(clock, host =>
        {
            if (host == SecondServer && !bothBusy) return Json("""{"title":"From the mirror"}""");
            var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return busy;
        });
        var service = Create(new RecordingFactory(handler), TwoServers(), clock);

        Assert.Equal("From the mirror", (await service.LookupByMbidAsync(NewId()))?.Title);
        Assert.Equal([FirstServer, SecondServer], handler.RequestUris.Select(item => item.Host));

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("From the mirror", (await service.LookupByMbidAsync(NewId()))?.Title);
        Assert.Equal(SecondServer, handler.RequestUris[^1].Host);
        Assert.Equal(3, handler.Calls);

        bothBusy = true;
        clock.Advance(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAsync<MusicBrainzLookupException>(() => service.LookupByMbidAsync(NewId()));
        Assert.Equal(MusicBrainzService.BusyCode, failure.Code);
        Assert.Equal("MusicBrainz is busy; Allstarr will try again later.", failure.Message);
    }

    [Fact]
    public async Task TwoServers_AServerThatAsksForABrowserIsLeftAloneForAnHour()
    {
        var clock = new ManualTimeProvider();
        var handler = ByHost(clock, host => host == FirstServer ? Json("""{"title":"From MusicBrainz"}""") :
            new(HttpStatusCode.OK) { Content = new StringContent("<html>Making sure you're not a bot!</html>", Encoding.UTF8, "text/html") });
        var service = Create(new RecordingFactory(handler), TwoServers(), clock);
        await service.LookupByMbidAsync(NewId());

        // The second server is free sooner, refuses, and the first one answers a second later.
        var lookup = service.LookupByMbidAsync(NewId());
        await clock.NextTimerAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("From MusicBrainz", (await lookup)?.Title);
        Assert.Equal(1, handler.RequestUris.Count(item => item.Host == SecondServer));

        var next = service.LookupByMbidAsync(NewId());
        await clock.NextTimerAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        await next;
        Assert.Equal(1, handler.RequestUris.Count(item => item.Host == SecondServer));

        clock.Advance(MusicBrainzService.RefusedRest);
        await service.LookupByMbidAsync(NewId());
        var again = service.LookupByMbidAsync(NewId());
        await clock.NextTimerAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        await again;
        Assert.Equal(2, handler.RequestUris.Count(item => item.Host == SecondServer));
    }

    [Theory]
    [InlineData("https://musicbrainz.org/ws/2/")]
    [InlineData("https://beta.musicbrainz.org/ws/2")]
    [InlineData("")]
    public async Task TwoServers_TheSameServerTwiceCountsOnce(string second)
    {
        var clock = new ManualTimeProvider();
        var handler = ByHost(clock, _ => Json("{}"));
        var service = Create(new RecordingFactory(handler), TwoServers(second: second), clock);

        await service.LookupByMbidAsync(NewId());
        var next = service.LookupByMbidAsync(NewId());
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.NextTimerAsync());
        clock.Advance(TimeSpan.FromSeconds(1));
        await next;
        Assert.All(handler.RequestUris, item => Assert.Equal(FirstServer, item.Host));
    }

    [Theory]
    [InlineData("https://musicbrainz.org/ws/2", 1000)]
    [InlineData("https://beta.musicbrainz.org/ws/2", 1000)]
    [InlineData("https://MusicBrainz.org/ws/2", 1000)]
    [InlineData("https://musicbrainz.example.test/ws/2", 100)]
    [InlineData("https://notmusicbrainz.org/ws/2", 100)]
    [InlineData("not a url", 1000)]
    public void Pacing_FloorIsOneSecondOnlyForMusicBrainzOrg(string baseUrl, int expected) =>
        Assert.Equal(expected, MusicBrainzService.MinimumIntervalMs(baseUrl));

    [Theory]
    [InlineData("https://musicbrainz.org/ws/2", 1)]
    [InlineData("https://mirror.example.test/ws/2", 0.2)]
    public async Task Pacing_ShortIntervalAppliesOnlyToAMirror(string baseUrl, double expectedSeconds)
    {
        var clock = new ManualTimeProvider();
        var handler = new QueueHandler(_ => Json("{}"), _ => Json("{}")) { Clock = clock };
        var service = Create(new RecordingFactory(handler), new MusicBrainzSettings { BaseUrl = baseUrl, SecondBaseUrl = "", RateLimitMs = 200 }, clock);

        await service.LookupByMbidAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833");
        var next = service.LookupByMbidAsync("41e68c1d-31f9-432c-a3a4-13aef4a53833");
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), await clock.NextTimerAsync());
        clock.Advance(TimeSpan.FromSeconds(expectedSeconds));
        await next;
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), handler.RequestTimes[1] - handler.RequestTimes[0]);
    }

    [Fact]
    public async Task Pacing_LongConfiguredIntervalWaitsInsteadOfAnsweringBusy()
    {
        var clock = new ManualTimeProvider();
        var handler = new QueueHandler(_ => Json("{}"), _ => Json("{}")) { Clock = clock };
        var service = Create(new RecordingFactory(handler), new MusicBrainzSettings
        {
            BaseUrl = "https://musicbrainz.test/ws/2",
            RateLimitMs = 10_000
        }, clock);

        await service.LookupByMbidAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833");
        var next = service.LookupByMbidAsync("41e68c1d-31f9-432c-a3a4-13aef4a53833");
        Assert.Equal(TimeSpan.FromSeconds(10), await clock.NextTimerAsync());
        clock.Advance(TimeSpan.FromSeconds(10));
        await next;
        Assert.Equal(TimeSpan.FromSeconds(10), handler.RequestTimes[1] - handler.RequestTimes[0]);
    }

    [Fact]
    public async Task ServerErrorsAndUnreachableSourceSayItCouldNotBeReached()
    {
        var failing = Create(new RecordingFactory(new QueueHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))));
        var error = await Assert.ThrowsAsync<MusicBrainzLookupException>(() =>
            failing.LookupByMbidAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833"));
        Assert.True(error.Retryable);
        Assert.Equal(MusicBrainzService.UnreachableCode, error.Code);
        Assert.Equal("MusicBrainz could not be reached; Allstarr will try again later.", error.Message);

        var offline = Create(new RecordingFactory(new QueueHandler(_ => throw new HttpRequestException("fixture offline"))));
        var unreachable = await Assert.ThrowsAsync<MusicBrainzLookupException>(() =>
            offline.LookupByMbidAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833"));
        Assert.Equal(MusicBrainzService.UnreachableCode, unreachable.Code);
        Assert.DoesNotContain("Canonical", unreachable.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture offline", unreachable.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task CatalogSourceAccessDenial_IsExplicitAndNotRetryable(HttpStatusCode statusCode)
    {
        var service = Create(
            new RecordingFactory(new QueueHandler(_ => new HttpResponseMessage(statusCode))),
            new MusicBrainzSettings
            {
                Enabled = true,
                SourceId = "brainzmash",
                BaseUrl = "https://api.brainzmash.test/ws/2"
            });

        var error = await Assert.ThrowsAsync<MusicBrainzLookupException>(() =>
            service.LookupByMbidAsync("31e68c1d-31f9-432c-a3a4-13aef4a53833"));

        Assert.Equal("catalog_source_access_denied", error.Code);
        Assert.False(error.Retryable);
        Assert.Contains("brainzmash", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdenticalLookupsAreCoalescedAndCancellationIsPropagated()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new QueueHandler(async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return Json("""{"recordings":[]}""");
        });
        var service = Create(new RecordingFactory(handler));

        var first = service.LookupByIsrcAsync("USABC1234567");
        var second = service.LookupByIsrcAsync("USABC1234567");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        release.TrySetResult();
        await Task.WhenAll(first, second);
        Assert.Null(await service.LookupByIsrcAsync("USABC1234567"));
        Assert.Equal(1, handler.Calls);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.LookupByMbidAsync(
                "31e68c1d-31f9-432c-a3a4-13aef4a53833",
                new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("US-ABC-1")]
    public async Task InvalidIdentifiersAreRejectedBeforeNetworkUse(string value)
    {
        var handler = new QueueHandler(_ => throw new InvalidOperationException("must not request"));
        var service = Create(new RecordingFactory(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => service.LookupByMbidAsync(value));
        await Assert.ThrowsAsync<ArgumentException>(() => service.LookupByIsrcAsync(value));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ReleaseGroupAndLabelSearchesPageThroughTheSearchApiAndCacheEachPage()
    {
        var handler = new QueueHandler(
            _ => Json("""{"count":1,"release-groups":[{"id":"31e68c1d-31f9-432c-a3a4-13aef4a53833","title":"Next Album","primary-type":"Album","first-release-date":"2026-12-01"}]}"""),
            _ => Json("""{"labels":[{"id":"41e68c1d-31f9-432c-a3a4-13aef4a53833","name":"Example Records","country":"GB"}]}"""));
        var service = Create(new RecordingFactory(handler));

        var page = await service.SearchReleaseGroupsAsync("arid:(a OR b)", 100);
        Assert.Equal("Next Album", Assert.Single(page!.ReleaseGroups!).Title);
        Assert.Equal("2026-12-01", page.ReleaseGroups![0].FirstReleaseDate);
        await service.SearchReleaseGroupsAsync("arid:(a OR b)", 100);
        var label = Assert.Single((await service.SearchLabelsAsync("Example: Records"))!);
        Assert.Equal(("Example Records", "GB"), (label.Name, label.Country));

        Assert.Equal(2, handler.Calls);
        Assert.Equal("/ws/2/release-group", handler.RequestUris[0].AbsolutePath);
        Assert.Contains("limit=100&offset=100", handler.RequestUris[0].Query);
        Assert.Equal("arid:(a OR b)", Uri.UnescapeDataString(handler.RequestUris[0].Query.Split('&')[0]["?query=".Length..]));
        Assert.Equal("label:\"Example\\: Records\"", Uri.UnescapeDataString(handler.RequestUris[1].Query.Split('&')[0]["?query=".Length..]));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SearchReleaseGroupsAsync(" "));
    }

    [Fact]
    public async Task RecordingRelations_AskForSamplesAndWorksOnceAndCacheTheAnswer()
    {
        const string mbid = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        var handler = new QueueHandler(_ => Json("""
            {"id":"31e68c1d-31f9-432c-a3a4-13aef4a53833","title":"Song","relations":[
              {"type":"samples material","direction":"forward","attributes":[],"target-type":"recording",
               "recording":{"id":"41e68c1d-31f9-432c-a3a4-13aef4a53833","title":"Sampled","artist-credit":[{"name":"Older Band","joinphrase":""}]}},
              {"type":"performance","direction":"forward","attributes":["cover"],"target-type":"work",
               "work":{"id":"51e68c1d-31f9-432c-a3a4-13aef4a53833","title":"Song"}}]}
            """));
        var service = Create(new RecordingFactory(handler));

        var relations = await service.LookupRecordingRelationsAsync(mbid.ToUpperInvariant());
        Assert.NotNull(await service.LookupRecordingRelationsAsync(mbid));

        Assert.Equal(1, handler.Calls);
        Assert.Equal($"/ws/2/recording/{mbid}", handler.RequestUris.Single().AbsolutePath);
        Assert.Equal("?fmt=json&inc=artists+recording-rels+work-rels", handler.RequestUris.Single().Query);
        Assert.Equal(MusicBrainzService.UserAgent, handler.UserAgents.Single());
        var sample = relations!.Relations![0];
        Assert.Equal(("samples material", "forward"), (sample.Type, sample.Direction));
        Assert.Equal("Older Band", sample.Recording!.ArtistCredit!.Single().Name);
        Assert.Equal(["cover"], relations.Relations[1].Attributes);
        Assert.Equal("51e68c1d-31f9-432c-a3a4-13aef4a53833", relations.Relations[1].Work!.Id);
    }

    [Fact]
    public async Task WorkRecordings_AreReadWithTheirRecordingRelationships()
    {
        const string work = "51e68c1d-31f9-432c-a3a4-13aef4a53833";
        var handler = new QueueHandler(_ => Json("""{"id":"51e68c1d-31f9-432c-a3a4-13aef4a53833","relations":[]}"""));

        Assert.NotNull(await Create(new RecordingFactory(handler)).LookupWorkRecordingsAsync(work));

        Assert.Equal($"/ws/2/work/{work}", handler.RequestUris.Single().AbsolutePath);
        Assert.Equal("?fmt=json&inc=recording-rels", handler.RequestUris.Single().Query);
    }

    [Fact]
    public async Task MergedIdLookup_FollowsTheSourcesRedirectToTheIdItWasMergedInto_AndNoOtherRedirect()
    {
        const string old = "2f1c1f2e-62e4-4b3f-9a3e-6b2a3c8f0d11";
        const string merged = "8a9e3b44-0c3f-4d5e-a2b1-9f6e7d8c5b22";
        HttpResponseMessage Moved(string location) => new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(location) } };
        var handler = new QueueHandler(
            _ => Moved($"https://musicbrainz.test/ws/2/recording/{merged}?fmt=json&inc=artists+releases+release-groups+isrcs+genres+tags"),
            _ => Json($$"""{"id":"{{merged}}","title":"Merged Song"}"""));
        var service = Create(new RecordingFactory(handler));

        var recording = await service.LookupByMbidAsync(old);

        Assert.Equal(merged, recording?.Id);
        Assert.Equal([$"/ws/2/recording/{old}", $"/ws/2/recording/{merged}"], handler.RequestUris.Select(uri => uri.AbsolutePath));
        Assert.Equal("musicbrainz.test", handler.RequestUris[1].Host);

        // A redirect to another host or outside the web service is not followed.
        const string other = "3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f";
        const string elsewhere = "4d5e6f7a-8b9c-4d0e-9f1a-2b3c4d5e6f70";
        var refused = new QueueHandler(
            _ => Moved($"https://other.example.com/ws/2/recording/{merged}?fmt=json"),
            _ => Moved("https://musicbrainz.test/private/file"));
        var guarded = Create(new RecordingFactory(refused));
        Assert.Null(await guarded.LookupByMbidAsync(other));
        Assert.Null(await guarded.LookupByMbidAsync(elsewhere));
        Assert.Equal(2, refused.Calls);
    }

    private static MusicBrainzService Create(
        RecordingFactory factory,
        MusicBrainzSettings? settings = null,
        TimeProvider? timeProvider = null,
        IEffectiveProviderPolicyResolver? providerPolicies = null,
        ILogger<MusicBrainzService>? logger = null) => new(
        factory,
        Options.Create(settings ?? new MusicBrainzSettings
        {
            Enabled = true,
            BaseUrl = "https://musicbrainz.test/ws/2",
            RateLimitMs = 1000
        }),
        Options.Create(new CacheSettings()),
        new TestMemoryApplicationCache(),
        new ApplicationCacheRequestCoalescer(new ApplicationCacheActivityMetrics()),
        logger ?? NullLogger<MusicBrainzService>.Instance,
        timeProvider,
        providerPolicies);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient Client { get; } = new(handler);
        public string? ClientName { get; private set; }
        public HttpClient CreateClient(string name)
        {
            ClientName = name;
            return Client;
        }
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses;
        public int Calls { get; private set; }
        public List<Uri> RequestUris { get; } = [];
        public List<AuthenticationHeaderValue?> Authorizations { get; } = [];
        public List<string> UserAgents { get; } = [];
        public List<DateTimeOffset> RequestTimes { get; } = [];
        public TimeProvider Clock { get; init; } = TimeProvider.System;

        public QueueHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : this(
            responses.Select<Func<HttpRequestMessage, HttpResponseMessage>, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>(
                response => (request, _) => Task.FromResult(response(request))).ToArray())
        { }

        public QueueHandler(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] responses) =>
            _responses = new(responses);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            RequestUris.Add(request.RequestUri!);
            Authorizations.Add(request.Headers.Authorization);
            UserAgents.Add(request.Headers.UserAgent.ToString());
            RequestTimes.Add(Clock.GetUtcNow());
            return await _responses.Dequeue()(request, cancellationToken);
        }
    }
}
