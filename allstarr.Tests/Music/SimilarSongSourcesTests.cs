using allstarr.Core.ListeningHistory;
using allstarr.Core.Identity;
using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Providers.Deezer;
using allstarr.Models.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed class SimilarSongSourcesTests
{
    private const string Mbid = "8a49dba0-253a-4535-b87f-78bb035336ce";
    private const string RadioTrack = "f3bba4cd-8018-468b-902e-bc8f029593e5";

    private static readonly string LastFmSimilar = JsonSerializer.Serialize(new
    {
        similartracks = new { track = Enumerable.Range(1, 5).Select(song => new { name = $"Last song {song}", artist = new { name = "Last artist" } }) }
    });
    private const string LastFmRefusal = """{"message":"Pro Required","error":33}""";
    private const string DeezerArtist = """{"data":[{"id":7,"name":"Other band"},{"id":42,"name":"Seed Band"}]}""";
    private const string DeezerRadio = """
        {"data":[
          {"id":1,"title":"Seed Song","artist":{"name":"Seed Band"}},
          {"id":2,"title":"Own deep cut","artist":{"name":"Seed Band"}},
          {"id":3,"title":"Neighbour song","artist":{"name":"Neighbour"}},
          {"id":4,"title":"Second neighbour song","artist":{"name":"Second neighbour"}}]}
        """;

    [Fact]
    public async Task Deezer_artist_radio_answers_when_lastfm_refuses_and_listenbrainz_has_nothing()
    {
        var handler = new RouteHandler()
            .On("ws.audioscrobbler.com", HttpStatusCode.Forbidden, LastFmRefusal)
            .On("labs.api.listenbrainz.org", HttpStatusCode.OK, "[]")
            .On("/search/artist", HttpStatusCode.OK, DeezerArtist)
            .On("/artist/42/radio", HttpStatusCode.OK, DeezerRadio);
        var status = new SimilarSourceStatus();
        var sources = Create(handler, status, lastFm: true, listenBrainz: true);

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Equal("Deezer", answer.Source);
        Assert.Null(answer.Error);
        Assert.Equal(new[] { "Neighbour song", "Second neighbour song", "Own deep cut" }, answer.Suggestions.Select(item => item.Title));
        Assert.Equal("lastfm: pro-required; listenbrainz: empty; deezer: ok", answer.Outcome);
        var states = status.Snapshot().ToDictionary(item => item.Id, item => item.State);
        Assert.Equal("refused", states["lastfm"]);
        Assert.Equal("empty", states["listenbrainz"]);
        Assert.Equal("ok", states["deezer"]);
        Assert.All(handler.Requests.Where(item => item.Host == "api.deezer.com"),
            item => Assert.Contains("allstarr@joshpatra.me", item.UserAgent, StringComparison.Ordinal));
    }

    // ListenBrainz had three seconds of its own before Deezer was asked, which was all a radio's budget, so a slow
    // ListenBrainz left the radio with no suggestions at all.
    [Fact]
    public async Task Slow_listenbrainz_leaves_deezer_time_within_the_callers_budget()
    {
        var routes = new RouteHandler()
            .On("/search/artist", HttpStatusCode.OK, DeezerArtist)
            .On("/artist/42/radio", HttpStatusCode.OK, DeezerRadio);
        using var handler = new StalledHostHandler("labs.api.listenbrainz.org", routes);
        var sources = Create(handler, new SimilarSourceStatus(), listenBrainz: true);
        var linked = MusicObservationsTests.Context();
        var context = new ProtocolExecutionContext(linked.Protocol, linked.BackendInstanceId, linked.VerifiedBackendPrincipalId,
            linked.Principal, linked.CorrelationId, DateTimeOffset.UtcNow.AddSeconds(2), default);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var answer = await sources.FindAsync(context, "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Equal("Deezer", answer.Source);
        Assert.Equal("listenbrainz: timeout; deezer: ok", answer.Outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.8), $"The suggestions took {watch.Elapsed}");
    }

    [Fact]
    public async Task Lastfm_suggestions_are_used_without_asking_the_other_sources()
    {
        var handler = new RouteHandler().On("ws.audioscrobbler.com", HttpStatusCode.OK, LastFmSimilar);
        var sources = Create(handler, new SimilarSourceStatus(), lastFm: true, listenBrainz: true);

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Equal("Last.fm", answer.Source);
        Assert.Equal(Enumerable.Range(1, 5).Select(song => new SimilarTrackSuggestion("Last artist", $"Last song {song}")), answer.Suggestions);
        Assert.Equal(new[] { "ws.audioscrobbler.com" }, handler.Requests.Select(item => item.Host));
    }

    [Fact]
    public async Task A_lastfm_failure_other_than_the_pro_refusal_is_kept_when_no_later_source_has_songs()
    {
        var handler = new RouteHandler()
            .On("ws.audioscrobbler.com", HttpStatusCode.ServiceUnavailable, "{}")
            .On("/search/artist", HttpStatusCode.OK, """{"data":[]}""");
        var sources = Create(handler, new SimilarSourceStatus(), lastFm: true);

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Empty(answer.Suggestions);
        Assert.Equal(ProviderErrorKind.TransientFailure, answer.Error!.Kind);
        Assert.Equal("lastfm: http-503; deezer: no-artist", answer.Outcome);
    }

    [Fact]
    public async Task Listenbrainz_similar_recordings_come_before_deezer()
    {
        var handler = new RouteHandler().On("labs.api.listenbrainz.org", HttpStatusCode.OK, SimilarRecordings(5));
        var sources = Create(handler, new SimilarSourceStatus(), listenBrainz: true);

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Equal("ListenBrainz", answer.Source);
        Assert.Equal(Enumerable.Range(1, 5).Select(song => $"Brainz song {song}"), answer.Suggestions.Select(item => item.Title));
        Assert.DoesNotContain(handler.Requests, item => item.Host == "api.deezer.com");
    }

    // ListenBrainz knew one similar song for an album's first song, and that one song was the whole mix.
    [Fact]
    public async Task A_source_with_only_a_song_or_two_is_added_to_by_the_next()
    {
        var handler = new RouteHandler()
            .On("labs.api.listenbrainz.org", HttpStatusCode.OK, SimilarRecordings(1))
            .On("/search/artist", HttpStatusCode.OK, DeezerArtist)
            .On("/artist/42/radio", HttpStatusCode.OK, DeezerRadio);
        var sources = Create(handler, new SimilarSourceStatus(), listenBrainz: true);

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 3, default);

        Assert.Equal("ListenBrainz", answer.Source);
        Assert.Equal(["Brainz song 1", "Neighbour song", "Second neighbour song"], answer.Suggestions.Select(item => item.Title));
        Assert.Equal("listenbrainz: ok; deezer: ok", answer.Outcome);
    }

    private static string SimilarRecordings(int count) => JsonSerializer.Serialize(Enumerable.Range(1, count).Select(song => new
    {
        reference_mbid = Mbid,
        recording_mbid = Guid.CreateVersion7(),
        recording_name = $"Brainz song {song}",
        artist_credit_name = "Brainz artist"
    }));

    [Fact]
    public async Task Deezer_quota_answer_is_shown_as_rate_limited()
    {
        var handler = new RouteHandler().On("/search/artist", HttpStatusCode.OK, """{"error":{"type":"Exception","message":"Quota limit exceeded","code":4}}""");
        var status = new SimilarSourceStatus();
        var sources = Create(handler, status);

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Empty(answer.Suggestions);
        Assert.Equal("deezer: rate-limited", answer.Outcome);
        Assert.Equal("rate-limited", status.Snapshot().Single(item => item.Id == "deezer").State);
    }

    [Fact]
    public async Task Turning_deezer_off_sends_no_deezer_reads()
    {
        var handler = new RouteHandler();
        var sources = Create(handler, new SimilarSourceStatus(), playback: new PlaybackSettings { DeezerSimilarEnabled = false });

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);

        Assert.Equal("deezer: disabled", answer.Outcome);
        Assert.Empty(handler.Requests);
        Assert.False(await sources.CanReadTagChartsAsync(MusicObservationsTests.Context(), default));
    }

    // Services print two artists as one name, and no artist is called that: such a song's mix held the song alone.
    [Theory]
    [InlineData("""{"data":[{"id":7,"name":"Other band"},{"id":42,"name":"Seed Band"}]}""")]
    // Deezer has a page without any songs for some pairs.
    [InlineData("""{"data":[{"id":7,"name":"Seed Band & Guest Singer"},{"id":42,"name":"Seed Band"}]}""")]
    public async Task A_song_by_two_artists_gets_the_first_ones_deezer_radio(string artists)
    {
        var handler = new RouteHandler()
            .On("/search/artist", HttpStatusCode.OK, artists)
            .On("/artist/7/radio", HttpStatusCode.OK, """{"data":[]}""")
            .On("/artist/42/radio", HttpStatusCode.OK, DeezerRadio);
        var sources = Create(handler, new SimilarSourceStatus());

        var answer = await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band & Guest Singer [A]", "Seed Song", "seed", 10, default);

        Assert.Equal(["Neighbour song", "Second neighbour song", "Own deep cut"], answer.Suggestions.Select(item => item.Title));
        Assert.Equal(["?q=Seed%20Band%20%26%20Guest%20Singer&limit=5", "?q=Seed%20Band&limit=5"],
            handler.Requests.Where(item => item.Path.EndsWith("/search/artist", StringComparison.Ordinal)).Select(item => item.Query));
    }

    [Fact]
    public async Task Deezer_answers_are_cached_between_seeds()
    {
        var handler = new RouteHandler()
            .On("/search/artist", HttpStatusCode.OK, DeezerArtist)
            .On("/artist/42/radio", HttpStatusCode.OK, DeezerRadio);
        var sources = Create(handler, new SimilarSourceStatus());

        await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Seed Song", "seed", 10, default);
        await sources.FindAsync(MusicObservationsTests.Context(), "Seed Band", "Own deep cut", "seed", 10, default);

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A_tag_that_names_a_deezer_genre_reads_that_genres_chart()
    {
        var handler = new RouteHandler()
            .On("/genre", HttpStatusCode.OK, """{"data":[{"id":0,"name":"All"},{"id":116,"name":"Rap/Hip Hop"},{"id":152,"name":"Rock"}]}""")
            .On("/chart/116/tracks", HttpStatusCode.OK, """{"data":[{"id":9,"title":"Chart song","artist":{"name":"Chart artist"}}]}""");
        var sources = Create(handler, new SimilarSourceStatus());

        var answer = await sources.TagTracksAsync(MusicObservationsTests.Context(), "hip hop", default);

        Assert.Equal("Deezer", answer.Source);
        Assert.Equal(new SimilarTrackSuggestion("Chart artist", "Chart song"), Assert.Single(answer.Suggestions));
    }

    [Fact]
    public async Task A_mood_tag_reads_the_first_public_deezer_playlist_named_for_it()
    {
        var handler = new RouteHandler()
            .On("/genre", HttpStatusCode.OK, """{"data":[{"id":152,"name":"Rock"}]}""")
            .On("/search/playlist", HttpStatusCode.OK, """{"data":[{"id":5,"title":"Workout","nb_tracks":10},{"id":6,"title":"Chill evening","nb_tracks":20}]}""")
            .On("/playlist/6", HttpStatusCode.OK, """{"id":6,"title":"Chill evening","tracks":{"data":[{"id":1,"title":"Calm song","artist":{"name":"Calm artist"}}]}}""");
        var sources = Create(handler, new SimilarSourceStatus());

        var answer = await sources.TagTracksAsync(MusicObservationsTests.Context(), "chill", default);

        Assert.Equal("Calm song", Assert.Single(answer.Suggestions).Title);
        Assert.Contains(handler.Requests, item => item.Path == "/search/playlist" && item.Query.Contains("q=chill", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Listenbrainz_tag_radio_names_its_recordings_and_sends_the_listeners_own_token()
    {
        var handler = new RouteHandler()
            .On("/1/lb-radio/tags", HttpStatusCode.OK, $$"""[{"recording_mbid":"{{RadioTrack}}","percent":100}]""")
            .On("/1/metadata/recording/", HttpStatusCode.OK,
                "{\"" + RadioTrack + "\":{\"artist\":{\"name\":\"Tagged artist\"},\"recording\":{\"name\":\"Tagged song\"}}}");
        var sources = Create(handler, new SimilarSourceStatus(), listenBrainz: true,
            listenBrainzAccounts: new Accounts("listenbrainz", """{"token":"fixture-listenbrainz-token"}"""));

        var answer = await sources.TagTracksAsync(MusicObservationsTests.Context(), "shoegaze", default);

        Assert.Equal("ListenBrainz", answer.Source);
        Assert.Equal(new SimilarTrackSuggestion("Tagged artist", "Tagged song"), Assert.Single(answer.Suggestions));
        Assert.All(handler.Requests, item => Assert.Equal("Token fixture-listenbrainz-token", item.Authorization));
        Assert.Contains(handler.Requests, item => item.Query.Contains("tag=shoegaze", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Listenbrainz_asking_for_a_token_moves_on_to_deezer_and_says_so()
    {
        var handler = new RouteHandler()
            .On("/1/lb-radio/tags", HttpStatusCode.Unauthorized, """{"code":401,"error":"A token is required"}""")
            .On("/genre", HttpStatusCode.OK, """{"data":[{"id":152,"name":"Rock"}]}""")
            .On("/chart/152/tracks", HttpStatusCode.OK, """{"data":[{"id":9,"title":"Rock song","artist":{"name":"Rock artist"}}]}""");
        var status = new SimilarSourceStatus();
        var sources = Create(handler, status, listenBrainz: true);

        var answer = await sources.TagTracksAsync(null, "rock", default);

        Assert.Equal("Deezer", answer.Source);
        Assert.Equal("listenbrainz: token-required; deezer: ok", answer.Outcome);
        Assert.Equal("token-required", status.Snapshot().Single(item => item.Id == "listenbrainz").State);
        Assert.Null(handler.Requests.First().Authorization);
    }

    [Fact]
    public void Every_source_is_listed_before_it_is_first_asked()
    {
        var snapshot = new SimilarSourceStatus().Snapshot();

        Assert.Equal(new[] { "lastfm", "listenbrainz", "deezer" }, snapshot.Select(item => item.Id));
        Assert.All(snapshot, item => Assert.Equal("not-used-yet", item.State));
    }

    private static SimilarSongSources Create(HttpMessageHandler handler, SimilarSourceStatus status, bool lastFm = false,
        bool listenBrainz = false, PlaybackSettings? playback = null, IScopedRecommendationAccountAccessor? listenBrainzAccounts = null)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var options = Options.Create(playback ?? new PlaybackSettings());
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), "seed", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CanonicalRecordingIdentity(Guid.NewGuid(), Guid.NewGuid(), null, Mbid, 1));
        return new SimilarSongSources(
            lastFm ? new LastFmSimilarTracks(clients.Object, new Accounts("lastfm", """{"apiKey":"fixture-key"}"""),
                NullLogger<LastFmSimilarTracks>.Instance, options) : null,
            listenBrainz ? new ListenBrainzSimilarTracks(clients.Object, identities.Object, new TestMemoryApplicationCache(),
                NullLogger<ListenBrainzSimilarTracks>.Instance, options, listenBrainzAccounts) : null,
            new DeezerPublicCatalog(clients.Object, new TestMemoryApplicationCache()),
            status: status, playback: options);
    }

    private sealed class Accounts(string providerId, string secretJson) : IScopedRecommendationAccountAccessor
    {
        public Task<bool> HasAccountAsync(IntelligenceScope scope, string provider, CancellationToken cancellationToken) =>
            Task.FromResult(provider == providerId);

        public async Task<T> UseAsync<T>(IntelligenceScope scope, string provider,
            Func<JsonElement, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            using var secret = JsonDocument.Parse(secretJson);
            return await operation(secret.RootElement, cancellationToken);
        }
    }

    /// <summary>Never answers one host until the request is cancelled; every other request goes to the routes.</summary>
    private sealed class StalledHostHandler(string host, HttpMessageHandler routes) : DelegatingHandler(routes)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != host) return await base.SendAsync(request, cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("A cancelled wait does not end normally.");
        }
    }

    internal sealed record SeenRequest(string Host, string Path, string Query, string UserAgent, string? Authorization);

    /// <summary>Answers by host or path; an unknown request is a failure the source must survive.</summary>
    internal sealed class RouteHandler : HttpMessageHandler
    {
        private readonly List<(string Match, HttpStatusCode Status, string Body)> _routes = [];
        public List<SeenRequest> Requests { get; } = [];

        public RouteHandler On(string match, HttpStatusCode status, string body)
        {
            _routes.Add((match, status, body));
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (Requests)
                Requests.Add(new(uri.Host, uri.AbsolutePath, uri.Query, request.Headers.UserAgent.ToString(),
                    request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null));
            var route = _routes.FirstOrDefault(item => item.Match == uri.Host || item.Match == uri.AbsolutePath);
            return Task.FromResult(route.Match == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                : new HttpResponseMessage(route.Status) { Content = new StringContent(route.Body) });
        }
    }
}
