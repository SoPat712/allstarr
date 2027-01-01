using System.Net;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task JellyfinServiceAlbumChildren_TwoPlacesOfOneRecordingAreBothListed()
    {
        // Both places' service songs are linked to one recording, so the gateway gives both that recording's id.
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(() =>
        {
            var album = ServiceAlbumOfEleven();
            album.Songs[8].Id = album.Songs[3].Id;
            album.Songs[8].CanonicalRecordingId = album.Songs[3].CanonicalRecordingId;
            return album;
        });
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();
        var body = JsonNode.Parse(await client.GetStringAsync("/Items?userId=user-1&parentId=ext-deezer-album-192713912&includeItemTypes=Audio&api_key=fixture-key"))!;
        Assert.Equal(11, body["TotalRecordCount"]!.GetValue<int>());
        var ids = body["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()).ToArray();
        Assert.Equal("ext-allstarr-song-0199a468-3ac7-799c-8f10-914282c0e604", ids[3]);
        // An app tells rows apart by id, so the second place goes by the service's own.
        Assert.Equal("ext-deezer-song-11746050132", ids[8]);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(0)]
    public async Task JellyfinServiceAlbum_EveryReadOfTheItemCountsTheSongsItsListShows(int visible)
    {
        // The listener's explicit choice hides some songs; the service still says eleven.
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(() =>
        {
            var album = ServiceAlbumOfEleven();
            album.Songs = album.Songs.Take(visible).ToList();
            return album;
        });
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();
        var one = JsonNode.Parse(await client.GetStringAsync("/Items/ext-deezer-album-192713912?userId=user-1&api_key=fixture-key"))!;
        var listed = JsonNode.Parse(await client.GetStringAsync("/Items?userId=user-1&Ids=ext-deezer-album-192713912&Fields=ChildCount&api_key=fixture-key"))!;
        var children = JsonNode.Parse(await client.GetStringAsync("/Items?userId=user-1&parentId=ext-deezer-album-192713912&includeItemTypes=Audio&api_key=fixture-key"))!;
        Assert.Equal($"{visible}/{visible}/{visible}", $"{children["TotalRecordCount"]}/{one["ChildCount"]}/{listed["Items"]![0]!["ChildCount"]}");
    }

    private static ProtocolFactory CopiesFactory(int owned, Func<HttpRequestMessage, HttpResponseMessage> items, Mock<IProtocolProviderGateway> gateway, bool clean = false)
    {
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.ResolveKnownTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<LibraryRecordingLookup> songs, CancellationToken _) =>
                songs.Take(owned).Select((song, at) => (song.PublicId, Copy: $"5e110c0de25a1b2c3d4e5f6a7b8c9d{at:x2}")).ToDictionary(item => item.PublicId, item => item.Copy));
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(() =>
        {
            var album = ServiceAlbumOfEleven();
            album.IsExplicit = false;
            foreach (var song in album.Songs) song.ExplicitContentLyrics = 0;
            return album;
        });
        return new ProtocolFactory("Jellyfin", request => BackendRoute(request) == "/Users/Me" ? Json(200, """{"Id":"user-1"}""") : items(request), services =>
        {
            if (clean) CleanOnlyServices("Jellyfin")(services);
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
    }

    private static HttpResponseMessage CopyRows(HttpRequestMessage request)
    {
        var ids = QueryHelpers.ParseQuery(request.RequestUri!.Query).GetValueOrDefault("Ids").ToString();
        if (ids.Length == 0) ids = request.RequestUri.AbsolutePath.Split('/').Last();
        var rows = ids.Split(',').Reverse().Select(id => $$"""{"Id":"{{id}}","Name":"Copy {{id[^2..]}}","Type":"Audio","AlbumId":"other","ParentIndexNumber":9,"IndexNumber":1,"OfficialRating":"Clean"}""").ToArray();
        return request.RequestUri.AbsolutePath.EndsWith("/Items", StringComparison.Ordinal)
            ? Json(200, $$"""{"Items":[{{string.Join(',', rows)}}],"TotalRecordCount":{{rows.Length}}}""") : Json(200, rows[0]);
    }

    private const string ElevenChildren = "/Items?userId=user-1&parentId=ext-deezer-album-192713912&recursive=true&includeItemTypes=Audio&api_key=fixture-key";

    [Fact]
    public async Task JellyfinServiceAlbumChildren_AMediaServerThatTimesOutLeavesTheServicesSongs()
    {
        using var factory = CopiesFactory(1, _ => throw new TaskCanceledException("The request timed out.", new TimeoutException()), new());
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(ElevenChildren);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JellyfinServiceAlbumChildren_OwnedSongsAreReadTogether(bool clean)
    {
        var asked = 0;
        using var factory = CopiesFactory(11, request => { Interlocked.Increment(ref asked); return CopyRows(request); }, new(), clean);
        using var client = factory.CreateClient();
        var text = await client.GetStringAsync(ElevenChildren);
        Assert.Equal(11, JsonNode.Parse(text)!["TotalRecordCount"]!.GetValue<int>());
        Assert.Equal(1, asked);
        Assert.All(JsonNode.Parse(text)!["Items"]!.AsArray(), item => Assert.StartsWith("5e11", item!["Id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task JellyfinServiceArtist_SongsTheListenerHasAreTheLibrarysOwnAndListedOnce()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(
            new[] { "single", "album", "other" }.Select(id => new Song
            {
                Id = "ext-deezer-song-" + id,
                ExternalProvider = "deezer",
                ExternalId = id,
                Title = id == "other" ? "Gabriela" : "Animal",
                Artist = "Artist",
                ArtistId = "ext-deezer-artist-7",
                Album = id,
                Duration = 158
            }).ToList());
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync([]);
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.ResolveKnownTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<LibraryRecordingLookup> songs, CancellationToken _) =>
                songs.Where(song => song.Facts?.Title == "Animal").ToDictionary(song => song.PublicId, _ => "5e110c0de25a1b2c3d4e5f6a7b8c9d00"));
        using var factory = new ProtocolFactory("Jellyfin", request => BackendRoute(request) == "/Users/Me" ? Json(200, """{"Id":"user-1"}""") : CopyRows(request), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
        using var client = factory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/Items?userId=user-1&artistIds=ext-deezer-artist-7&recursive=true&includeItemTypes=Audio&api_key=fixture-key"))!;

        // The library's row is the media server's own, so it has no mark of a service.
        Assert.Equal(["Copy 00", "Gabriela [A]"], body["Items"]!.AsArray().Select(item => item!["Name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Theory]
    // One song of six is in the library. The list keeps all six with and without the barcode every song shares, and
    // before (no copy known) and after the library copy stands in for its song.
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task JellyfinServiceAlbumChildren_AnAlbumOfSixWithOneOwnedSongListsAllSix(bool sharedBarcode, bool copyKnown)
    {
        const string copy = "5e110c0de25a1b2c3d4e5f6a7b8c9d00";
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "spotiflac-tidal", "tidal:21")).ReturnsAsync(() => new Album
        {
            Id = "ext-spotiflac-tidal-album-tidal:21",
            ExternalProvider = "spotiflac-tidal",
            ExternalId = "tidal:21",
            Title = "Say What You See",
            Artist = "Say Now",
            SongCount = 6,
            Songs = Enumerable.Range(1, 6).Select(number => new Song
            {
                Id = $"ext-spotiflac-tidal-song-tidal:{number}",
                ExternalProvider = "spotiflac-tidal",
                ExternalId = $"tidal:{number}",
                Title = $"Song {number}",
                Artist = "Say Now",
                Album = "Say What You See",
                Track = number,
                Isrc = $"QZTWN26{number:D5}",
                Upc = sharedBarcode ? "00050087246662" : null
            }).ToList()
        });
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.ResolveKnownTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(copyKnown ? new Dictionary<string, string> { ["ext-spotiflac-tidal-song-tidal:4"] = copy } : []);
        // The copy names the same album, barcode and artist as every song of it.
        using var factory = new ProtocolFactory("Jellyfin", request => BackendRoute(request) == "/Users/Me" ? Json(200, """{"Id":"user-1"}""")
            : Json(200, $$"""{"Items":[{"Id":"{{copy}}","Name":"Song 4","Type":"Audio","Album":"Say What You See","ProviderIds":{"Upc":"00050087246662","Barcode":"00050087246662","MusicBrainzAlbum":"a","MusicBrainzArtist":"b"} }],"TotalRecordCount":1}"""), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
        using var client = factory.CreateClient();
        foreach (var scope in new[] { "parentId", "AlbumIds" })
        {
            var body = JsonNode.Parse(await client.GetStringAsync(
                $"/Items?userId=user-1&{scope}=ext-spotiflac-tidal-album-tidal:21&recursive=true&includeItemTypes=Audio&api_key=fixture-key"))!;
            var ids = body["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()).ToArray();
            Assert.Equal(Enumerable.Range(1, 6).Select(number => number == 4 && copyKnown ? copy : $"ext-spotiflac-tidal-song-tidal:{number}"), ids);
            Assert.Equal(6, body["TotalRecordCount"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task JellyfinServiceAlbumChildren_PagesOfAMixedAlbumJoinToTheWholeList()
    {
        using var factory = CopiesFactory(4, CopyRows, new());
        using var client = factory.CreateClient();
        async Task<string[]> Ids(string query) => [.. JsonNode.Parse(await client.GetStringAsync(ElevenChildren + query))!["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>())];
        foreach (var sort in new[] { "", "&SortBy=ParentIndexNumber,IndexNumber,SortName", "&SortBy=SortName" })
        {
            var whole = await Ids(sort);
            Assert.Equal(11, whole.Distinct().Count());
            string[] joined = [.. await Ids(sort + "&StartIndex=0&Limit=4"), .. await Ids(sort + "&StartIndex=4&Limit=4"), .. await Ids(sort + "&StartIndex=8&Limit=4")];
            Assert.Equal(whole, joined);
            // The library copies are the album's first four songs, whatever number the library gives them.
            Assert.All(whole.Take(4), id => Assert.StartsWith("5e11", id));
        }
    }

    [Fact]
    public async Task JellyfinServiceAlbumChildren_AnArtistsSongsOnAnAlbumKeepTheOwnedOnes()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(() => ServiceAlbumOfEleven().Songs);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync([]);
        using var factory = CopiesFactory(2, CopyRows, gateway);
        using var client = factory.CreateClient();
        var body = JsonNode.Parse(await client.GetStringAsync("/Items?userId=user-1&ArtistIds=ext-deezer-artist-9&AlbumIds=ext-deezer-album-192713912&IncludeItemTypes=Audio&Recursive=true&api_key=fixture-key"))!;
        Assert.Equal(11, body["TotalRecordCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task JellyfinServiceAlbumChildren_DifferentSongsThatLookAlikeAllStay()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        Song At(int id, string title, int? disc, int? track, string? isrc, int? rating) => new()
        {
            Id = $"ext-deezer-song-{id}",
            ExternalProvider = "deezer",
            ExternalId = $"{id}",
            Title = title,
            Artist = "Adele",
            Album = "25",
            DiscNumber = disc,
            Track = track,
            Isrc = isrc,
            ExplicitContentLyrics = rating,
            Upc = "191404113950",
            Duration = 200,
            ProviderIds = new Dictionary<string, string> { ["MusicBrainzAlbum"] = "a", ["MusicBrainzReleaseGroup"] = "g", ["MusicBrainzAlbumArtist"] = "x", ["MusicBrainzArtist"] = "x" }
        };
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "5")).ReturnsAsync(() => new Album
        {
            Id = "ext-deezer-album-5",
            ExternalProvider = "deezer",
            ExternalId = "5",
            Title = "25",
            Artist = "Adele",
            SongCount = 9,
            Songs = [At(1, "Intro", 1, 1, "USAAA2600001", 1), At(2, "Intro", 1, 2, "USAAA2600002", 0), At(3, "Song", 1, 3, null, 1), At(4, "Song", 1, 4, null, null),
                At(5, "Same", 1, 5, "USAAA2600003", null), At(6, "Same", 2, 1, "USAAA2600003", null), At(7, "Disc two", 2, 2, "", null), At(8, "Bare", null, null, null, null), At(9, "Bare", null, null, null, null)]
        });
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();
        var body = JsonNode.Parse(await client.GetStringAsync("/Items?userId=user-1&parentId=ext-deezer-album-5&includeItemTypes=Audio&api_key=fixture-key"))!;
        Assert.Equal("1,2,3,4,5,8,9,6,7", string.Join(',', body["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>().Split('-').Last())));
    }

    [Theory]
    // Rated explicit, not rated, or rated some other way: none of them is verified clean.
    [InlineData("\"OfficialRating\":\"Explicit\"")]
    [InlineData("\"OfficialRating\":null")]
    [InlineData("\"OfficialRating\":\"PG\"")]
    public async Task JellyfinServiceAlbumChildren_ACleanOnlyListenerGetsOnlyCopiesVerifiedClean(string rating)
    {
        using var factory = CopiesFactory(2, request =>
        {
            var rows = (JsonNode.Parse(CopyRows(request).Content.ReadAsStringAsync().Result)!)["Items"]!.AsArray();
            var first = rows.Single(row => row!["Id"]!.GetValue<string>().EndsWith("00", StringComparison.Ordinal))!.ToJsonString().Replace("\"OfficialRating\":\"Clean\"", rating, StringComparison.Ordinal);
            var second = rows.Single(row => row!["Id"]!.GetValue<string>().EndsWith("01", StringComparison.Ordinal))!.ToJsonString();
            return Json(200, $$"""{"Items":[{{first}},{{second}}],"TotalRecordCount":2}""");
        }, new(), clean: true);
        using var client = factory.CreateClient();
        var ids = JsonNode.Parse(await client.GetStringAsync(ElevenChildren))!["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()).ToArray();
        Assert.Equal(11, ids.Length);
        Assert.StartsWith("ext-deezer-song-", ids[0]);
        Assert.StartsWith("5e11", ids[1]);
    }

    [Fact]
    public async Task JellyfinServiceAlbumChildren_ASlowCopyLookupIsGivenUpAndEndsWithTheListenersRequest()
    {
        var ended = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(ServiceAlbumOfEleven);
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.ResolveKnownTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, IReadOnlyList<LibraryRecordingLookup> _, CancellationToken token) =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
                finally { ended.TrySetResult(watch.Elapsed); }
                return new Dictionary<string, string>();
            });
        using var factory = new ProtocolFactory("Jellyfin", _ => Json(200, """{"Id":"user-1"}"""), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
        using var client = factory.CreateClient();
        // The media server is slow: the album opens as the service lists it.
        var body = JsonNode.Parse(await client.GetStringAsync(ElevenChildren))!;
        Assert.Equal(11, body["TotalRecordCount"]!.GetValue<int>());
        Assert.InRange(await ended.Task, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(10));

        // The listener left: the request ends then, without waiting out the limit.
        ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var left = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(ElevenChildren, left.Token));
        Assert.InRange(await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)), TimeSpan.Zero, TimeSpan.FromSeconds(2.5));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public async Task SubsonicServiceAlbum_ASourceCoolingDownGivesWayToTheServicesOtherSource(string format)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "spotiflac-deezer", "deezer:192713912"))
            .ThrowsAsync(new ProtocolProviderUnavailableException(new ProviderError(ProviderErrorKind.TransientFailure, TimeSpan.FromMinutes(1))));
        gateway.Setup(item => item.GetAlbumSourcesAsync(It.IsAny<ProtocolExecutionContext>()))
            .ReturnsAsync([new("spotiflac-deezer", true, false), new("deezer", true, true)]);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(ServiceAlbumOfEleven);
        using var factory = CatalogFactory([], gateway.Object, _ => throw new HttpRequestException("Library unavailable"));
        using var client = factory.CreateClient();
        foreach (var (route, element) in new[] { ("getAlbum", "song"), ("getMusicDirectory", "child") })
        {
            using var response = await client.GetAsync(
                $"/rest/{route}.view?u=fixture&p=secret&v=1.16.1&c=fixture&f={format}&id=ext-spotiflac-deezer-album-deezer:192713912");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            var songs = format == "json"
                ? JsonNode.Parse(text)!["subsonic-response"]![route == "getAlbum" ? "album" : "directory"]![element]!.AsArray().Count
                : System.Xml.Linq.XDocument.Parse(text).Descendants().Count(node => node.Name.LocalName == element);
            Assert.True(songs == 11, text);
        }
    }
}
