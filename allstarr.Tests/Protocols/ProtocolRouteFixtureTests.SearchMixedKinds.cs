using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    // Jellyfin Web's search page, which sends every kind it knows in one request.
    [InlineData("/Items?userId=user-1&isMissing=false&limit=800&recursive=true&searchTerm=Clairo&fields=PrimaryImageAspectRatio&fields=CanDelete&includeItemTypes=Movie&includeItemTypes=Series&includeItemTypes=Episode&includeItemTypes=Playlist&includeItemTypes=MusicAlbum&includeItemTypes=Audio&includeItemTypes=TvChannel&includeItemTypes=PhotoAlbum&includeItemTypes=AudioBook&includeItemTypes=BoxSet&imageTypeLimit=1&enableTotalRecordCount=false", 200, true)]
    [InlineData("/Users/user-1/Items?SearchTerm=Clairo&IncludeItemTypes=Playlist,MusicAlbum,Audio&Recursive=true&Limit=20", 200, true)]
    // The library's playlists can't be read: the music is still found.
    [InlineData("/Users/user-1/Items?SearchTerm=Clairo&IncludeItemTypes=Playlist,MusicAlbum,Audio&Recursive=true&Limit=20", 500, false)]
    public async Task SearchMixedKinds_FindsTheServicesMusicBesideThePlaylists(string path, int playlistStatus, bool playlistListed)
    {
        var asked = new ConcurrentQueue<string>();
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Clairo", It.Is<int>(songs => songs > 0), It.Is<int>(albums => albums > 0), 0, null))
            .ReturnsAsync(new SearchResult
            {
                Songs = [new Song { Id = "ext-deezer-song-1", ExternalProvider = "deezer", ExternalId = "1", Title = "Bags", Artist = "Clairo", Duration = 260 }],
                Albums = [new Album { Id = "ext-deezer-album-2", ExternalProvider = "deezer", ExternalId = "2", Title = "Immunity", Artist = "Clairo" }]
            });
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
            if (!BackendRoute(request).EndsWith("/Items", StringComparison.Ordinal)) return Json(200, """{"Items":[],"TotalRecordCount":0}""");
            var kinds = QueryHelpers.ParseQuery(request.RequestUri!.Query).GetValueOrDefault("IncludeItemTypes").ToString();
            asked.Enqueue(kinds);
            return kinds == "Playlist"
                ? Json(playlistStatus, """{"Items":[{"Id":"library-playlist","Name":"Clairo mix","SortName":"clairo mix","Type":"Playlist","ParentId":"playlists-folder"}],"TotalRecordCount":1}""")
                : Json(200, """{"Items":[{"Id":"library-song","Name":"Sofia","Type":"Audio","Artists":["Clairo"],"AlbumArtist":"Clairo"}],"TotalRecordCount":1}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["Jellyfin:EnableExternalPlaylists"] = "false" });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path + "&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var found = body.RootElement.GetProperty("Items").EnumerateArray()
            .Select(item => (Type: item.GetProperty("Type").GetString(), Id: item.GetProperty("Id").GetString())).ToArray();
        Assert.Equal(["ext-deezer-album-2"], found.Where(item => item.Type == "MusicAlbum").Select(item => item.Id));
        Assert.Equal(["ext-deezer-song-1", "library-song"], found.Where(item => item.Type == "Audio").Select(item => item.Id).Order(StringComparer.Ordinal));
        Assert.Equal(playlistListed ? ["library-playlist"] : [], found.Where(item => item.Type == "Playlist").Select(item => item.Id));
        Assert.Equal(found.Length, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        // The library is asked for music and playlists apart, so neither half lists the other's rows again.
        Assert.Equal(["MusicAlbum,Audio", "Playlist"], asked.Distinct().Order(StringComparer.Ordinal));
    }

    [Theory]
    // Jellify's search page: every kind with one limit for all of them.
    [InlineData("/Items?userId=user-1&searchTerm=igor&recursive=true&includeItemTypes=MusicArtist&includeItemTypes=Audio&includeItemTypes=MusicAlbum&includeItemTypes=Playlist&limit=12&sortBy=IsFolder&sortOrder=Descending&enableUserData=true", "Items")]
    [InlineData("/Users/user-1/Items?SearchTerm=igor&IncludeItemTypes=Audio,MusicAlbum,MusicArtist&Recursive=true&Limit=12", "Items")]
    [InlineData("/Search/Hints?userId=user-1&searchTerm=igor&limit=12", "SearchHints")]
    public async Task SearchMixedKinds_StartWithWhatWasMeantAndHaveSomeOfEveryKindOnAPage(string path, string rows)
    {
        // Strangers called Igor and their songs called Igor fit the word as well as the album people mean.
        string[] services = ["deezer", "qobuz", "tidal"];
        SearchResult Found()
        {
            var reader = new SearchReader("igor");
            var albums = new List<Album> { new() { Id = "ext-deezer-album-meant", ExternalProvider = "deezer", ExternalId = "meant", Title = "IGOR", Artist = "Tyler, The Creator", SongCount = 12 } };
            var songs = new List<Song>();
            foreach (var number in Enumerable.Range(1, 30))
            {
                albums.Add(new() { Id = $"ext-deezer-album-{number}", ExternalProvider = "deezer", ExternalId = $"{number}", Title = $"Igor {number}", Artist = $"Somebody {number}", SongCount = 9 });
                // The services put the artist's own songs first, then the strangers'.
                var (title, artist, album) = number < 4 ? ($"Track {number}", "Tyler, The Creator", "IGOR") : (number < 8 ? "Igor" : $"Igor {number}", $"Somebody {number}", "");
                songs.Add(new() { Id = $"ext-deezer-song-{number}", ExternalProvider = "deezer", ExternalId = $"{number}", Title = title, Artist = artist, Album = album, Duration = 180 });
            }
            var artists = Enumerable.Range(1, 30).Select(number => new Artist { Id = $"ext-deezer-artist-{number}", ExternalProvider = "deezer", ExternalId = $"{number}", Name = $"Igor {(char)('A' + number % 26)}{number}" }).ToList();
            foreach (var service in services) reader.Add(service, SearchListing.Of(new SearchResult { Albums = albums, Songs = songs, Artists = artists }));
            return new() { Songs = songs, Albums = albums, Artists = artists, Reading = reader.Read() };
        }
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "igor", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), null))
            .ReturnsAsync(Found);
        using var factory = new ProtocolFactory("Jellyfin", request => BackendRoute(request) == "/Users/Me" ? Json(200, """{"Id":"user-1"}""")
            : Json(200, """{"Items":[],"SearchHints":[],"TotalRecordCount":0}"""), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["Jellyfin:EnableExternalPlaylists"] = "false" });
        using var client = factory.CreateClient();
        async Task<(string Type, string Id)[]> ReadAsync(string page)
        {
            using var response = await client.GetAsync(path + page + "&api_key=fixture-key");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty(rows).EnumerateArray()
                .Select(item => (item.GetProperty("Type").GetString()!, item.GetProperty("Id").GetString()!)).ToArray();
        }

        var first = await ReadAsync("");
        Assert.Equal("ext-deezer-album-meant", first[0].Id);
        Assert.Equal(12, first.Length);
        // Hints are one list for a search box, best first.
        if (rows != "Items") return;
        Assert.Equal([4, 4, 4], first.GroupBy(row => row.Type).Select(kind => kind.Count()));
        var second = await ReadAsync("&startIndex=12");
        Assert.Equal([4, 4, 4], second.GroupBy(row => row.Type).Select(kind => kind.Count()));
        Assert.Empty(first.Intersect(second));
    }
}
