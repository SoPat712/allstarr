using allstarr.Core.Capabilities;
using allstarr.Core.Caching;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System.Net;
using System.Text;

namespace allstarr.Tests;

public sealed class SearchLinkTests
{
    private readonly ProtocolExecutionContext _context = new(
        ProtocolKind.Jellyfin, "backend", "principal", null, "search-link-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    [Theory]
    [InlineData("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC?si=abc", "spotify", SearchLinkKind.Song, "4uLU6hMCjMI75M1A2tKUQC")]
    [InlineData("spotify:album:1A2GTWGtFfWp7KSQTwWOyo", "spotify", SearchLinkKind.Album, "1A2GTWGtFfWp7KSQTwWOyo")]
    [InlineData("https://open.spotify.com/intl-de/artist/4tZwfgrHOc3mvqYlEYSvVi", "spotify", SearchLinkKind.Artist, "4tZwfgrHOc3mvqYlEYSvVi")]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", "spotify", SearchLinkKind.Playlist, "37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://music.apple.com/us/album/discovery/697194953?i=697195787", "apple-musickit", SearchLinkKind.Song, "697195787")]
    [InlineData("https://music.apple.com/us/album/discovery/697194953", "apple-musickit", SearchLinkKind.Album, "697194953")]
    [InlineData("https://music.apple.com/us/artist/daft-punk/5468295", "apple-musickit", SearchLinkKind.Artist, "5468295")]
    [InlineData("https://www.deezer.com/en/track/67238735", "deezer", SearchLinkKind.Song, "67238735")]
    [InlineData("https://www.deezer.com/artist/27", "deezer", SearchLinkKind.Artist, "27")]
    [InlineData("https://open.qobuz.com/album/0060253780968", "qobuz", SearchLinkKind.Album, "0060253780968")]
    [InlineData("https://tidal.com/browse/track/1781887", "tidal", SearchLinkKind.Song, "1781887")]
    [InlineData("https://listen.tidal.com/album/1781877", "tidal", SearchLinkKind.Album, "1781877")]
    [InlineData("https://music.youtube.com/watch?v=5NV6Rdv1a3I&feature=share", "youtube", SearchLinkKind.Song, "5NV6Rdv1a3I")]
    [InlineData("https://youtu.be/5NV6Rdv1a3I", "youtube", SearchLinkKind.Song, "5NV6Rdv1a3I")]
    [InlineData("https://music.youtube.com/playlist?list=PLexample123", "youtube", SearchLinkKind.Playlist, "PLexample123")]
    [InlineData("https://music.youtube.com/browse/MPREb_example", "youtube", SearchLinkKind.Album, "MPREb_example")]
    [InlineData("https://music.youtube.com/channel/UCexample", "youtube", SearchLinkKind.Artist, "UCexample")]
    public void ALinkToASongAlbumArtistOrPlaylistIsRecognised(string query, string service, SearchLinkKind kind, string id)
    {
        var link = SearchLink.Parse("  " + query + " ");
        Assert.NotNull(link);
        Assert.Equal(service, link.Service);
        Assert.Equal(kind, link.Kind);
        Assert.Equal(id, link.Id);
    }

    [Theory]
    [InlineData("daft punk get lucky")]
    [InlineData("https://example.com/track/123")]
    [InlineData("https://open.spotify.com/track/abc def")]
    [InlineData("https://user@open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC")]
    [InlineData("https://open.spotify.com:8443/track/4uLU6hMCjMI75M1A2tKUQC")]
    [InlineData("https://www.youtube.com/results?search_query=get+lucky")]
    [InlineData("ftp://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC")]
    public void OrdinaryWordsAndUnknownOrUnsafeLinksStayOrdinarySearches(string query) =>
        Assert.Null(SearchLink.Parse(query));

    [Fact]
    public async Task ASongLinkFindsTheSameRecordingByIsrcAndLeavesEverythingElseOut()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns(["deezer"]);
        gateway.Setup(item => item.GetSongAsync(_context, "deezer", "67238735")).ReturnsAsync(new Song
        { Id = "ext-deezer-song-67238735", Title = "Get Lucky (feat. Pharrell Williams)", Artist = "Daft Punk", Isrc = "USQX91300108", Duration = 369 });
        string? searched = null;
        gateway.Setup(item => item.SearchAsync(_context, It.IsAny<string>(), 20, 20, 20, null))
            .Callback<ProtocolExecutionContext, string, int, int, int, string?>((_, query, _, _, _, _) => searched = query)
            .ReturnsAsync(new SearchResult
            {
                Songs =
                [
                    new Song { Id = "radio-edit", Title = "Get Lucky (Radio Edit)", Artist = "Daft Punk", Isrc = "USQX91300109", Duration = 248 },
                    new Song { Id = "same", Title = "Get Lucky", Artist = "Daft Punk", Isrc = "USQX91300108", Duration = 369 },
                    new Song { Id = "cover", Title = "Get Lucky", Artist = "Example Covers", Duration = 369 }
                ],
                Albums = [new Album { Id = "album", Title = "Random Access Memories", Artist = "Daft Punk" }],
                Artists = [new Artist { Id = "artist", Name = "Daft Punk" }]
            });
        var native = new Native();
        var service = new MusicSearchService(gateway.Object, searchLinks: new SearchLinkResolver(gateway.Object));

        var result = await service.SearchAsync(_context, Request("https://www.deezer.com/track/67238735"), native);

        Assert.Equal("Daft Punk Get Lucky (feat. Pharrell Williams)", searched);
        Assert.Equal("same", Assert.Single(result.Songs).Song!.Id);
        Assert.Empty(result.Albums);
        Assert.Empty(result.Artists);
        Assert.False(native.Searched);
    }

    [Fact]
    public async Task ASongLinkToAServiceTheHouseholdDoesNotUseIsFoundOnOneItDoesByTitleArtistAndLength()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns(["deezer"]);
        gateway.Setup(item => item.GetSongAsync(_context, "deezer", "67238735")).ReturnsAsync(new Song
        { Id = "ext-deezer-song-67238735", Title = "Get Lucky", Artist = "Daft Punk, Pharrell Williams", Duration = 369 });
        gateway.Setup(item => item.SearchAsync(_context, "Daft Punk Get Lucky", 20, 20, 20, null)).ReturnsAsync(new SearchResult
        {
            Songs =
            [
                new Song { Id = "longer", Title = "Get Lucky", Artist = "Daft Punk", Duration = 600 },
                new Song { Id = "same", Title = "Get Lucky", Artist = "Daft Punk", Duration = 368 }
            ]
        });
        var answer = new Answer("""{"linksByPlatform":{"deezer":{"url":"https://www.deezer.com/track/67238735"},"spotify":{"url":"https://open.spotify.com/track/69kOkLUCkxIZYexIgSG8rq"}}}""");
        var odesli = Odesli(answer);
        var log = new RecordingLog();
        var service = new MusicSearchService(gateway.Object, searchLinks: new SearchLinkResolver(gateway.Object, odesli, logger: log));

        var result = await service.SearchAsync(_context, Request("https://open.spotify.com/track/69kOkLUCkxIZYexIgSG8rq"), new Native());

        // This has failed now and then on shared CI runners only; say which step came back empty when it does.
        var calls = string.Join("; ", gateway.Invocations.Select(call => call.Method.Name + "(" +
            string.Join(", ", call.Arguments.Skip(1).Select(argument => argument?.ToString() ?? "null")) + ")"));
        Assert.True(result.Songs.Count == 1,
            $"{result.Songs.Count} songs; link service asked {answer.Count} times ({string.Join(", ", answer.Paths)}); gateway: {calls}; log: {string.Join(" | ", log.Lines)}");
        Assert.Equal("same", result.Songs[0].Song!.Id);
    }

    [Fact]
    public async Task ALinkNothingCanReadFindsNothingInsteadOfSearchingForTheLinkText()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Loose);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns([]);
        var service = new MusicSearchService(gateway.Object, searchLinks: new SearchLinkResolver(gateway.Object));
        var result = await service.SearchAsync(_context, Request("https://tidal.com/browse/track/1781887"), new Native());
        Assert.Empty(result.Songs);
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task APlaylistLinkOffersOnlyThatPlaylistAndNeverSearchesForWords()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        var service = new MusicSearchService(gateway.Object, searchLinks: new SearchLinkResolver(gateway.Object));
        var request = Request("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M") with { Playlists = new MusicSearchWindow(20) };
        var result = await service.SearchAsync(_context, request, new Native());
        Assert.Empty(result.Songs);
        Assert.Empty(result.Albums);
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AnAlbumOrArtistLinkKeepsOnlyThatAlbumOrArtist()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns(["qobuz"]);
        gateway.Setup(item => item.GetAlbumAsync(_context, "qobuz", "0060253780968"))
            .ReturnsAsync(new Album { Id = "q", Title = "Discovery", Artist = "Daft Punk" });
        gateway.Setup(item => item.GetArtistAsync(_context, "qobuz", "36819")).ReturnsAsync(new Artist { Id = "a", Name = "Daft Punk" });
        gateway.Setup(item => item.SearchAsync(_context, It.IsAny<string>(), 20, 20, 20, null)).ReturnsAsync(new SearchResult
        {
            Songs = [new Song { Id = "song", Title = "One More Time", Artist = "Daft Punk", Duration = 320 }],
            Albums =
            [
                new Album { Id = "other", Title = "Homework", Artist = "Daft Punk" },
                new Album { Id = "discovery", Title = "Discovery", Artist = "Daft Punk" }
            ],
            Artists = [new Artist { Id = "tribute", Name = "Daft Punk Tribute" }, new Artist { Id = "daft", Name = "Daft Punk" }]
        });
        var service = new MusicSearchService(gateway.Object, searchLinks: new SearchLinkResolver(gateway.Object));

        var album = await service.SearchAsync(_context, Request("https://open.qobuz.com/album/0060253780968"), new Native());
        var artist = await service.SearchAsync(_context, Request("https://open.qobuz.com/artist/36819"), new Native());

        Assert.Equal("discovery", Assert.Single(album.Albums).Album!.Id);
        Assert.Empty(album.Songs);
        Assert.Equal("daft", Assert.Single(artist.Artists).Artist!.Id);
    }

    [Fact]
    public async Task AResolvedLinkIsRememberedSoTheServiceIsAskedOnce()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns(["deezer"]);
        gateway.Setup(item => item.GetArtistAsync(_context, "deezer", "27")).ReturnsAsync(new Artist { Id = "a", Name = "Daft Punk" });
        var cache = new TestMemoryApplicationCache();
        var resolver = new SearchLinkResolver(gateway.Object, cache: cache);
        var link = SearchLink.Parse("https://www.deezer.com/artist/27")!;
        Assert.Equal("Daft Punk", (await resolver.ResolveAsync(_context, link, default))!.Text);
        Assert.Equal("Daft Punk", (await resolver.ResolveAsync(_context, link, default))!.Text);
        gateway.Verify(item => item.GetArtistAsync(_context, "deezer", "27"), Times.Once);
    }

    [Fact]
    public void ALibraryCopyWithTheSameTitleArtistAndLengthIsKeptAheadOfAServiceCopyWithoutTheIsrc()
    {
        var target = new SearchLinkTarget(SearchLinkKind.Song, "Daft Punk Get Lucky", "Get Lucky", "Daft Punk", "USQX91300108", 369);
        var result = new MusicSearchResult<string>(
        [
            new() { Song = new Song { Id = "service", Title = "Get Lucky", Artist = "Daft Punk", Duration = 371 } },
            new() { Native = new(MusicItemKind.Song, "library", "Get Lucky", "Daft Punk", "row") { DurationSeconds = 369.4 } },
            new() { Native = new(MusicItemKind.Song, "live", "Get Lucky (Live)", "Daft Punk", "row") { DurationSeconds = 500 } }
        ], [], []);
        Assert.Equal(["library", "service"], SearchLinkResolver.Keep(result, target).Songs
            .Select(entry => entry.Native?.Id ?? entry.Song!.Id));
    }

    private static MusicSearchRequest Request(string query) => new(query, new MusicSearchWindow(20), new MusicSearchWindow(20),
        new MusicSearchWindow(20), MusicSearchWindow.None);

    private static OdesliService Odesli(string answer) => Odesli(new Answer(answer));

    private static OdesliService Odesli(Answer answer)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(item => item.CreateClient("Odesli")).Returns(new HttpClient(answer));
        // Link services' rate limits are kept per clock; a clock of its own keeps other tests' lookups from using this one's turn.
        return new OdesliService(factory.Object, NullLogger<OdesliService>.Instance, new TestMemoryApplicationCache(),
            Options.Create(new OdesliSettings { Enabled = true, ApiKey = "example-key", RateLimitMs = 1000 }), timeProvider: new OwnClock());
    }

    private sealed class OwnClock : TimeProvider;

    private sealed class Answer(string body) : HttpMessageHandler
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            Paths.Enqueue(request.RequestUri!.Host + request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class RecordingLog : ILogger<SearchLinkResolver>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + (exception == null ? "" : ": " + exception.Message + " at " +
                string.Join(" < ", (exception.StackTrace ?? "").Split('\n').Take(4).Select(line => line.Trim()))));
    }

    private sealed class Native : INativeMusicSearch<string>
    {
        public bool Searched { get; private set; }

        public Task<IReadOnlyList<NativeMusicItem<string>>> SearchAsync(CancellationToken cancellationToken)
        {
            Searched = true;
            return Task.FromResult<IReadOnlyList<NativeMusicItem<string>>>([]);
        }

        public Task<NativeMusicItem<string>?> GetSongAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<NativeMusicItem<string>?>(null);
    }
}
