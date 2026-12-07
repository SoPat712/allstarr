using System.Net;
using allstarr.Core.Capabilities;
using allstarr.Core.Playlists;
using allstarr.Core.Providers.Charts;
using allstarr.Core.Providers.Deezer;
using Moq;

namespace allstarr.Tests;

public sealed class PublicChartsPlaylistCapabilityAdapterTests
{
    private const string Genres = """{"data":[{"id":0,"name":"All"},{"id":152,"name":"Rock"}]}""";
    private const string ChartPlaylists = """
        {"data":[
          {"id":1109887481,"title":"Favourite tracks","nb_tracks":0},
          {"id":1111143121,"title":"Top Germany","nb_tracks":100},
          {"id":14591664001,"title":"Top Germany 2025","nb_tracks":97},
          {"id":3155776842,"title":"Top Worldwide","nb_tracks":100}]}
        """;
    private const string Playlist = """
        {"id":3155776842,"title":"Top Worldwide","tracks":{"data":[
          {"id":1,"title":"First hit","isrc":"USXX12600001","duration":201,"artist":{"name":"First singer"},"album":{"title":"First album"}},
          {"id":2,"title":"Second hit","duration":180,"artist":{"name":"Second singer"},"album":{"title":"Second album"}},
          {"id":3,"title":"Third hit","artist":{"name":"Third singer"}}]}}
        """;
    private const string AppleFeed = """
        {"feed":{"title":"Top Songs","results":[{"artistName":"Apple singer","name":"Apple hit (Single Version)","id":"100"}]}}
        """;

    [Fact]
    public async Task Listing_shows_the_live_deezer_charts_and_apple_storefronts_without_an_account()
    {
        var handler = new SimilarSongSourcesTests.RouteHandler()
            .On("/genre", HttpStatusCode.OK, Genres)
            .On("/user/637006841/playlists", HttpStatusCode.OK, ChartPlaylists);

        var outcome = await Adapter(handler).GetUserPlaylistsAsync(PublicContext(), new(new(100)));

        var ids = outcome.RequireValue().Items.Select(item => item.Id.Value).ToArray();
        Assert.Contains("deezer-genre:0", ids);
        Assert.Contains("deezer-genre:152", ids);
        Assert.Contains("deezer:3155776842", ids);
        Assert.Contains("deezer:1111143121", ids);
        Assert.DoesNotContain("deezer:1109887481", ids);
        Assert.DoesNotContain("deezer:14591664001", ids);
        Assert.Contains("apple:us", ids);
        var apple = await Adapter(handler).GetUserPlaylistsAsync(PublicContext(), new(new(100), "apple"));
        Assert.All(apple.RequireValue().Items, item => Assert.StartsWith("apple:", item.Id.Value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Searching_finds_a_chart_by_its_name()
    {
        var handler = new SimilarSongSourcesTests.RouteHandler()
            .On("/genre", HttpStatusCode.OK, Genres)
            .On("/user/637006841/playlists", HttpStatusCode.OK, ChartPlaylists);

        var outcome = await Adapter(handler).SearchPlaylistsAsync(PublicContext(), new("top germany", new(20)));

        Assert.Equal("Deezer Top Germany", Assert.Single(outcome.RequireValue().Items).Name);
    }

    [Fact]
    public async Task A_deezer_chart_playlist_reads_its_songs_with_isrc_and_duration_in_pages()
    {
        var handler = new SimilarSongSourcesTests.RouteHandler().On("/playlist/3155776842", HttpStatusCode.OK, Playlist);
        var adapter = Adapter(handler);

        var first = (await adapter.GetPlaylistTracksAsync(PublicContext(), new(Id("deezer:3155776842"), new(2)))).RequireValue();
        var second = (await adapter.GetPlaylistTracksAsync(PublicContext(), new(Id("deezer:3155776842"), new(2, first.Tracks.NextCursor)))).RequireValue();

        Assert.Equal("Deezer Top Worldwide", first.Playlist.Name);
        Assert.Equal(3, first.Playlist.TrackCount);
        var hit = first.Tracks.Items[0].Metadata!;
        Assert.Equal("First hit", hit.Title);
        Assert.Equal("First singer", Assert.Single(hit.Artists).Name);
        Assert.Equal("USXX12600001", hit.Isrc);
        Assert.Equal(TimeSpan.FromSeconds(201), hit.Duration);
        Assert.Equal("Third hit", Assert.Single(second.Tracks.Items).Metadata!.Title);
        Assert.Equal(2, Assert.Single(second.Tracks.Items).Position);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Apple_most_played_is_read_again_after_a_gateway_error()
    {
        var handler = new FlakyAppleHandler(AppleFeed);

        var page = (await Adapter(new SimilarSongSourcesTests.RouteHandler(), handler)
            .GetPlaylistTracksAsync(PublicContext(), new(Id("apple:gb"), new(10)))).RequireValue();

        Assert.Equal("Apple Music Top Songs (GB)", page.Playlist.Name);
        var song = Assert.Single(page.Tracks.Items).Metadata!;
        Assert.Equal("Apple hit (Single Version)", song.Title);
        Assert.Equal(2, handler.Calls);
        Assert.Equal("/api/v2/gb/music/most-played/100/songs.json", handler.Path);
        Assert.Contains("allstarr@joshpatra.me", handler.UserAgent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apple:zz")]
    [InlineData("deezer:not-a-number")]
    [InlineData("spotify:123")]
    public async Task An_unknown_chart_is_not_found_without_a_request(string id)
    {
        var handler = new SimilarSongSourcesTests.RouteHandler();

        var outcome = await Adapter(handler).GetPlaylistTracksAsync(PublicContext(), new(Id(id), new(10)));

        Assert.Equal(ProviderErrorKind.NotFound, outcome.Error!.Kind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void A_followed_chart_is_a_feed_and_the_source_needs_no_account()
    {
        Assert.Equal(PlaylistSourceKinds.Feed, PlaylistSourceKinds.Classify("charts", "deezer:3155776842", null, null));
        var descriptor = PublicChartsPlaylistCapabilityAdapter.CreateRegistration(Adapter(new SimilarSongSourcesTests.RouteHandler())).Descriptor;
        var playlist = Assert.Single(descriptor.Capabilities);
        Assert.Equal(ProviderAccountRequirement.None, playlist.AccountRequirement);
        Assert.True(playlist.SupportsPublicRead);
    }

    private static PublicChartsPlaylistCapabilityAdapter Adapter(HttpMessageHandler deezer, HttpMessageHandler? apple = null)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(DeezerPublicCatalog.ClientName)).Returns(() => new HttpClient(deezer, false));
        clients.Setup(item => item.CreateClient(PublicChartsPlaylistCapabilityAdapter.AppleClientName))
            .Returns(() => new HttpClient(apple ?? new SimilarSongSourcesTests.RouteHandler(), false));
        return new(new DeezerPublicCatalog(clients.Object, new TestMemoryApplicationCache()), clients.Object, new TestMemoryApplicationCache());
    }

    private static ProviderExternalResourceId Id(string value) => new("charts", ProviderResourceKind.Playlist, value);

    private static ProviderExecutionContext PublicContext() => new(new ProviderActorContext(ProviderActorKind.PublicRead, null),
        "charts", null, new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
            ProviderExplicitContentPolicy.Allow, true, false, false, ["charts"]),
        "public-chart", "correlation", DateTimeOffset.UtcNow.AddMinutes(1), default);

    private sealed class FlakyAppleHandler(string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string Path { get; private set; } = "";
        public string UserAgent { get; private set; } = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Path = request.RequestUri!.AbsolutePath;
            UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(Calls == 1
                ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>502</html>") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
