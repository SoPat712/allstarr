using System.Net;
using System.Text.Json;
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
    private static readonly string[] TwentyFive =
    [
        "Hello", "Send My Love (To Your New Lover)", "I Miss You", "When We Were Young", "Remedy", "Water Under the Bridge",
        "River Lea", "Love in the Dark", "Million Years Ago", "All I Ask", "Sweetest Devotion"
    ];

    // Every song of a service album carries its album's barcode; one whose display came from another service's copy
    // (a recording the listener played before) carries none.
    private static Album ServiceAlbumOfEleven() => new()
    {
        Id = "ext-deezer-album-192713912",
        ExternalProvider = "deezer",
        ExternalId = "192713912",
        Title = "25",
        Artist = "Adele",
        SongCount = 11,
        Songs = TwentyFive.Select((title, index) => new Song
        {
            Id = index == 3 ? "ext-allstarr-song-0199a468-3ac7-799c-8f10-914282c0e604" : $"ext-deezer-song-11746050{index + 5}2",
            ExternalProvider = "deezer",
            ExternalId = $"11746050{index + 5}2",
            CanonicalRecordingId = index == 3 ? Guid.Parse("0199a468-3ac7-799c-8f10-914282c0e604") : null,
            Title = title,
            Artist = "Adele",
            Album = "25",
            AlbumId = "ext-deezer-album-192713912",
            Track = index + 1,
            DiscNumber = 1,
            Duration = 240,
            Isrc = $"GBBKS15002{14 + index}",
            Upc = index == 3 ? null : "191404113950"
        }).ToList()
    };

    [Theory]
    [InlineData("/Items?userId=user-1&parentId=ext-deezer-album-192713912&recursive=true&includeItemTypes=Audio&fields=MediaSources,MediaStreams&enableUserData=true&enableTotalRecordCount=true&limit=200&startIndex=0&api_key=fixture-key")]
    [InlineData("/Users/user-1/Items?ParentId=ext-deezer-album-192713912&IncludeItemTypes=Audio&Recursive=true&SortBy=ParentIndexNumber,IndexNumber,SortName&api_key=fixture-key")]
    [InlineData("/Items?AlbumIds=ext-deezer-album-192713912&IncludeItemTypes=Audio&Recursive=true&api_key=fixture-key")]
    // Jellyfin Web's play button. It names no numbers: in Jellyfin a song's sort name begins with its disc and track.
    [InlineData("/Users/user-1/Items?ParentId=ext-deezer-album-192713912&Filters=IsNotFolder&Recursive=true&SortBy=SortName&MediaTypes=Audio,Video&Limit=300&Fields=Chapters&ExcludeLocationTypes=Virtual&EnableTotalRecordCount=false&CollapseBoxSetItems=false&api_key=fixture-key")]
    public async Task JellyfinServiceAlbumChildren_ListEverySongThoughTheyShareTheAlbumBarcode(string children)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(() => ServiceAlbumOfEleven());
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();

        using var album = await client.GetAsync("/Items/ext-deezer-album-192713912?userId=user-1&api_key=fixture-key");
        using var albumBody = JsonDocument.Parse(await album.Content.ReadAsStringAsync());
        using var response = await client.GetAsync(children);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, album.StatusCode);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The album page said "2 songs" for an album of eleven: the songs sharing the barcode were read as one song.
        Assert.Equal(11, albumBody.RootElement.GetProperty("ChildCount").GetInt32());
        Assert.Equal(11, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        // Service rows carry the external mark after their names.
        Assert.Equal(TwentyFive.Select(title => title + " [A]"), body.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Name").GetString()));
        Assert.Equal(Enumerable.Range(1, 11), body.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("IndexNumber").GetInt32()));
    }

    [Theory]
    // The Deezer extension is cooling down. The built-in Deezer has the same album stored, so the page opens from it;
    // with no other copy the page answers at once that the source is unavailable instead of waiting on it.
    [InlineData(true)]
    [InlineData(false)]
    public async Task JellyfinServiceAlbum_ASourceCoolingDownGivesWayToAnotherCopyOrAQuickAnswer(bool stored)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "spotiflac-deezer", "deezer:192713912"))
            .ThrowsAsync(new ProtocolProviderUnavailableException(new ProviderError(ProviderErrorKind.TransientFailure, TimeSpan.FromMinutes(1))));
        gateway.Setup(item => item.GetAlbumSourcesAsync(It.IsAny<ProtocolExecutionContext>()))
            .ReturnsAsync([new("spotiflac-deezer", true, false), new("deezer", true, false)]);
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912"))
            .ReturnsAsync(() => stored ? ServiceAlbumOfEleven() : null);
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var album = await client.GetAsync("/Items/ext-spotiflac-deezer-album-deezer:192713912?userId=user-1&api_key=fixture-key");
        using var children = await client.GetAsync(
            "/Items?userId=user-1&parentId=ext-spotiflac-deezer-album-deezer:192713912&recursive=true&includeItemTypes=Audio&enableTotalRecordCount=true&api_key=fixture-key");
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"The page waited {watch.Elapsed} on a source that is cooling down.");
        if (!stored)
        {
            // The source's own answer, at once, with the time to ask again.
            Assert.All([album, children], answer =>
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
                Assert.Equal(TimeSpan.FromMinutes(1), answer.Headers.RetryAfter?.Delta);
            });
            return;
        }
        Assert.True(album.StatusCode == HttpStatusCode.OK, $"{album.StatusCode}: {await album.Content.ReadAsStringAsync()}; asked {string.Join(", ", gateway.Invocations.Select(call => call.Method.Name))}");
        Assert.Equal(HttpStatusCode.OK, children.StatusCode);
        using var albumBody = JsonDocument.Parse(await album.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await children.Content.ReadAsStringAsync());
        Assert.Equal(11, albumBody.RootElement.GetProperty("ChildCount").GetInt32());
        Assert.Equal(11, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        // The page's own album id stays the one the app opened.
        Assert.Equal("ext-spotiflac-deezer-album-deezer:192713912", albumBody.RootElement.GetProperty("Id").GetString());
        Assert.All(body.RootElement.GetProperty("Items").EnumerateArray(),
            item => Assert.Equal("ext-spotiflac-deezer-album-deezer:192713912", item.GetProperty("AlbumId").GetString()));
    }

    [Fact]
    public async Task JellyfinServiceAlbumChildren_AnOwnedSongIsTheLibraryCopyWithItsPlaysAndHeart()
    {
        const string copy = """{"Id":"5e110c0de25a1b2c3d4e5f6a7b8c9d0e","Name":"Hello","Type":"Audio","AlbumId":"library-album","ParentIndexNumber":2,"IndexNumber":7,"UserData":{"PlayCount":3,"IsFavorite":true,"Played":true},"Future":{"keep":true}}""";
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(() => ServiceAlbumOfEleven());
        var index = new Mock<ILibraryIndexService>(MockBehavior.Strict);
        index.Setup(item => item.ResolveKnownTracksAsync(It.IsAny<ProtocolExecutionContext>(),
                It.Is<IReadOnlyList<LibraryRecordingLookup>>(songs => songs.Count == 11 && songs[0].PublicId == "ext-deezer-song-1174605052" &&
                    songs[0].Isrc == "GBBKS1500214" && songs[0].ProviderId == "deezer" && songs[3].RecordingId == Guid.Parse("0199a468-3ac7-799c-8f10-914282c0e604")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["ext-deezer-song-1174605052"] = "5e110c0de25a1b2c3d4e5f6a7b8c9d0e" });
        var asked = 0;
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
            Assert.EndsWith("/Items", BackendRoute(request), StringComparison.Ordinal);
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal("user-1", query["userId"].ToString());
            Assert.Equal("5e110c0de25a1b2c3d4e5f6a7b8c9d0e", query["Ids"].ToString());
            // The copy carries what the app asked of the album's songs.
            Assert.Equal("MediaSources,MediaStreams", query["fields"].ToString());
            Assert.Equal("true", query["enableUserData"].ToString());
            asked++;
            return Json(200, $$"""{"Items":[{{copy}}],"TotalRecordCount":1}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            "/Items?userId=user-1&parentId=ext-deezer-album-192713912&recursive=true&includeItemTypes=Audio&fields=MediaSources,MediaStreams&enableUserData=true&enableTotalRecordCount=true&limit=200&startIndex=0&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(11, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        // The copy keeps its own place on the library's album, and still stands where the song is on this one.
        // The library album showed "Played 3×" and the service album "Not played yet": it is the same copy now.
        Assert.Equal(copy, items[0].GetRawText());
        // The library copy is named as the library names it; service rows carry the external mark.
        Assert.Equal(TwentyFive.Select((title, index) => index == 0 ? title : title + " [A]"), items.Select(item => item.GetProperty("Name").GetString()));
        Assert.All(items.Skip(1), item => Assert.StartsWith("ext-", item.GetProperty("Id").GetString(), StringComparison.Ordinal));
        Assert.Equal(1, asked);
        index.VerifyAll();
    }

    [Fact]
    public async Task JellyfinServiceAlbumChildren_ListAllFifteenSongsOfAnAlbumWhoseSongsAllCarryItsBarcode()
    {
        string[] titles =
        [
            "All Night Long", "Who's That Boy", "You're My Only Shorty", "Together", "Lightweight", "Unbroken", "Fix a Heart", "Hold Up",
            "Mistake", "Give Your Heart a Break", "Skyscraper", "In Real Life", "My Love Is Like a Star", "For the Love of a Daughter", "Skyscraper (Wizz Dumb Remix)"
        ];
        // The third and fourteenth places are one recording: an album still lists every place it has.
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "spotiflac-tidal", "tidal:13096139")).ReturnsAsync(() => new Album
        {
            Id = "ext-spotiflac-tidal-album-tidal:13096139",
            ExternalProvider = "spotiflac-tidal",
            ExternalId = "tidal:13096139",
            Title = "Unbroken",
            Artist = "Demi Lovato",
            SongCount = 15,
            Songs = titles.Select((title, index) => new Song
            {
                Id = $"ext-spotiflac-tidal-song-tidal:{500 + index}",
                ExternalProvider = "spotiflac-tidal",
                ExternalId = $"tidal:{500 + index}",
                Title = title,
                Artist = "Demi Lovato",
                Album = "Unbroken",
                Track = index + 1,
                Isrc = index == 13 ? "QZTWN2600002" : $"QZTWN26{index:D5}",
                Upc = "00050087246662"
            }).ToList()
        });
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();
        using var album = await client.GetAsync("/Items/ext-spotiflac-tidal-album-tidal:13096139?userId=user-1&api_key=fixture-key");
        using var albumBody = JsonDocument.Parse(await album.Content.ReadAsStringAsync());
        foreach (var scope in new[] { "parentId", "AlbumIds" })
        {
            using var response = await client.GetAsync(
                $"/Items?userId=user-1&{scope}=ext-spotiflac-tidal-album-tidal:13096139&recursive=true&includeItemTypes=Audio&api_key=fixture-key");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(titles.Select(title => title + " [A]"), body.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Name").GetString()));
            Assert.Equal(albumBody.RootElement.GetProperty("ChildCount").GetInt32(), body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        }
    }

    [Theory]
    // An ordinary failure, a refused sign-in and a timeout inside the source all give way to the same album's other
    // source, which is asked for it when nothing is stored.
    [InlineData("failed")]
    [InlineData("refused")]
    [InlineData("timed out")]
    public async Task JellyfinServiceAlbum_ASourceThatFailsGivesWayToTheServicesOtherSource(string trouble)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "spotiflac-deezer", "deezer:192713912"))
            .ThrowsAsync(trouble switch
            {
                "failed" => new HttpRequestException("The service is unavailable."),
                "refused" => new UnauthorizedAccessException("The service refused the sign-in."),
                _ => new TaskCanceledException()
            });
        gateway.Setup(item => item.GetAlbumSourcesAsync(It.IsAny<ProtocolExecutionContext>()))
            .ReturnsAsync([new("spotiflac-deezer", true, true), new("deezer", true, true)]);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "192713912")).ReturnsAsync(() => ServiceAlbumOfEleven());
        using var factory = ProviderQueryFactory(gateway.Object);
        using var client = factory.CreateClient();
        using var children = await client.GetAsync(
            "/Items?userId=user-1&parentId=ext-spotiflac-deezer-album-deezer:192713912&recursive=true&includeItemTypes=Audio&api_key=fixture-key");
        using var body = JsonDocument.Parse(await children.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, children.StatusCode);
        Assert.Equal(11, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        // Its phases are on the answer, for a page that felt slow.
        var timing = string.Join(",", children.Headers.GetValues("Server-Timing"));
        Assert.Contains("merge;dur=", timing, StringComparison.Ordinal);
        Assert.Contains("library;dur=", timing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASlowAlbumReadLeavesOneLineWithoutIds()
    {
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger>();
        logger.Setup(item => item.IsEnabled(It.IsAny<Microsoft.Extensions.Logging.LogLevel>())).Returns(true);
        using (Core.Music.ServiceAlbumReads.Watch(logger.Object, "album songs", "deezer")) { }
        Assert.Empty(logger.Invocations);

        using (Core.Music.ServiceAlbumReads.Watch(logger.Object, "album songs", "deezer"))
            await Task.Delay(Core.Music.ServiceAlbumReads.Slow + TimeSpan.FromMilliseconds(100));
        var line = Assert.Single(logger.Invocations, call => call.Method.Name == "Log").Arguments[2].ToString()!;
        Assert.StartsWith("Slow album songs from deezer took ", line, StringComparison.Ordinal);
        Assert.DoesNotContain("ext-", line, StringComparison.Ordinal);
        Assert.DoesNotContain("http", line, StringComparison.OrdinalIgnoreCase);
    }
}
