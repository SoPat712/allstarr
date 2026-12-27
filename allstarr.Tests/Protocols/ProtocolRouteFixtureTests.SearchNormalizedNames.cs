using System.Net;
using System.Text.Json;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string NativeCharliAlbum = """{"Id":"native-charli","Type":"MusicAlbum","Name":"Charli","AlbumArtists":[{"Id":"native-artist","Name":"Charli xcx"}],"ChildCount":15,"UnknownFutureField":{"Keep":true}}""";

    [Theory]
    [InlineData("Charli xcx")]
    [InlineData("Charli-xcx")]
    public async Task Search_NormalizedNativeAlbumNamesPreferTheLibraryCopyWhileAnUnlinkedArtistStays(string nativeArtist)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "charli", 0, 20, 20, null))
            .ReturnsAsync(new SearchResult
            {
                Albums =
                [
                    new Album { Id = "ext-deezer-album-charli", Title = "Charli", Artist = "Charli XCX", SongCount = 15 },
                    new Album { Id = "ext-deezer-album-deluxe", Title = "Charli", Artist = "Charli XCX", Edition = "Deluxe", SongCount = 18 }
                ],
                Artists = [new Artist { Id = "ext-deezer-artist-charli", Name = "Charli XCX" }]
            });
        gateway.Setup(service => service.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "charli", 0, 0, 200, null))
            .ReturnsAsync(new SearchResult { Artists = [new Artist { Id = "ext-deezer-artist-charli", Name = "Charli XCX" }] });
        var nativeArtistJson = JsonSerializer.Serialize(new { Id = "native-artist", Type = "MusicArtist", Name = nativeArtist });
        using var factory = new ProtocolFactory("Jellyfin", request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"user-1"}"""),
            "/Artists" => Json(200, "{\"Items\":[" + nativeArtistJson + "],\"TotalRecordCount\":1}"),
            _ => Json(200, "{\"Items\":[" + NativeCharliAlbum + "," + nativeArtistJson + "],\"TotalRecordCount\":2}")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["Jellyfin:EnableExternalPlaylists"] = "false" });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/Items?api_key=fixture&SearchTerm=charli&IncludeItemTypes=MusicAlbum,MusicArtist&Limit=20");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        // The library's album called just that leads. The same-named service artist has no matched songs behind it, so it
        // stays beside the library artist.
        Assert.Equal(new[] { "native-charli", "ext-deezer-album-deluxe", "native-artist", "ext-deezer-artist-charli" },
            rows.Select(row => row.GetProperty("Id").GetString()));
        Assert.Equal(NativeCharliAlbum, rows[0].GetRawText());
        using var artistsResponse = await client.GetAsync("/Artists?api_key=fixture&SearchTerm=charli&Limit=20");
        Assert.Equal(HttpStatusCode.OK, artistsResponse.StatusCode);
        using var artistsBody = JsonDocument.Parse(await artistsResponse.Content.ReadAsStringAsync());
        Assert.Equal(["ext-deezer-artist-charli", "native-artist"], artistsBody.RootElement.GetProperty("Items").EnumerateArray()
            .Select(row => row.GetProperty("Id").GetString()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("/Artists?api_key=fixture&SearchTerm=")]
    [InlineData("/Artists/AlbumArtists?api_key=fixture&SortBy=SortName&SearchTerm=")]
    [InlineData("/Items?api_key=fixture&IncludeItemTypes=MusicArtist&Recursive=true&SearchTerm=")]
    public async Task Search_AServiceArtistIsFoundTheWayItsNameIsTyped(string route)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        void Answers(string query, string? spelling, params string[] names) =>
            gateway.Setup(service => service.SearchAsync(It.IsAny<ProtocolExecutionContext>(), query, 0, 0, 200, null)).ReturnsAsync(new SearchResult
            {
                Artists = [.. names.Select(name => new Artist { Id = "ext-deezer-artist-" + name, Name = name, ExternalProvider = "deezer", ExternalId = name })],
                Reading = new(query, spelling)
            });
        Answers("pink", null, "P!nk", "Pink Floyd", "Somebody Else");
        Answers("beyonce", null, "Beyoncé");
        Answers("olivia rodrgio", "olivia rodrigo", "Olivia Rodrigo");
        using var factory = new ProtocolFactory("Jellyfin", request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"user-1"}"""),
            // The library knows no typos; it is asked again for what the services took the search for.
            _ => Json(200, Uri.UnescapeDataString(request.RequestUri!.Query).Contains("olivia rodrigo", StringComparison.OrdinalIgnoreCase)
                ? """{"Items":[{"Id":"native-olivia","Type":"MusicArtist","Name":"Olivia Rodrigo"}],"TotalRecordCount":1}"""
                : """{"Items":[],"TotalRecordCount":0}""")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();
        async Task<string[]> NamesAsync(string query)
        {
            using var response = await client.GetAsync(route + Uri.EscapeDataString(query));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("Items").EnumerateArray().Select(row => row.GetProperty("Id").GetString()!).ToArray();
        }

        Assert.Equal(["ext-deezer-artist-P!nk", "ext-deezer-artist-Pink Floyd"], await NamesAsync("pink"));
        Assert.Equal(["ext-deezer-artist-Beyoncé"], await NamesAsync("beyonce"));
        Assert.Equal(["native-olivia", "ext-deezer-artist-Olivia Rodrigo"], await NamesAsync("olivia rodrgio"));
    }

    [Fact]
    public async Task ClientApiV2_SearchKeepsSameNamedServiceReleasesBesideTheLibraryAndLabelsTheirSource()
    {
        var gateway = V2BatchGateway();
        gateway.Setup(service => service.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "charli", 20,
                false, true, true, false,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext context, string query, int limit, bool songs, bool albums, bool artists, bool playlists,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("deezer", new SearchResult
                {
                    Albums =
                    [
                        new Album { Id = "ext-deezer-album-charli", Title = "Charli", Artist = "Charli XCX", SongCount = 14 },
                        new Album { Id = "ext-deezer-album-fresh", Title = "Fresh", Artist = "Charli XCX" }
                    ],
                    Artists = [new Artist { Id = "ext-deezer-artist-charli", Name = "Charli XCX" }]
                }, [], token);
                await write("qobuz", new SearchResult
                {
                    Albums = [new Album { Id = "ext-qobuz-album-fresh", Title = "Fresh", Artist = "charli xcx" }]
                }, [], token);
                return (IReadOnlyList<string>)[];
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, "{\"Items\":[" + NativeCharliAlbum + "," +
            """{"Id":"native-artist","Type":"MusicArtist","Name":"Charli-xcx"}]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var response = await client.GetAsync("/allstarr/v1/search?q=charli&limit=20&types=albums,artists");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var final = SearchV2Lines(text)[^1];
        Assert.True(final["done"]!.GetValue<bool>());
        var albums = final["sections"]!["albums"]!.AsArray().Select(hit => hit!).ToArray();
        var artists = final["sections"]!["artists"]!.AsArray().Select(hit => hit!).ToArray();
        // The library's Charli album and artist don't hide Deezer's; a second service's repeat of Fresh joins Deezer's
        // instead of being a hit of its own.
        Assert.Equal(new[] { "ext-deezer-album-charli", "ext-deezer-album-fresh", "native-charli" }.Select(V2Ids.Album).Order(StringComparer.Ordinal),
            albums.Select(hit => hit["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { V2Ids.Artist("ext-deezer-artist-charli"), V2Ids.Artist("native-artist") }.Order(StringComparer.Ordinal),
            artists.Select(hit => hit["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        var fresh = albums.Single(hit => hit["id"]!.GetValue<string>() == V2Ids.Album("ext-deezer-album-fresh"));
        Assert.Equal(["deezer", "qobuz"], fresh["alsoOn"]!.AsArray().Select(part => part!["source"]!.GetValue<string>()));
        var deezer = albums.Concat(artists).Where(hit => V2Ids.ServiceSource(hit["id"]!.GetValue<string>()) != null).ToArray();
        Assert.Equal(3, deezer.Length);
        Assert.All(deezer, hit => Assert.Equal("deezer", hit["source"]!.GetValue<string>()));
        Assert.All(albums.Concat(artists), hit => Assert.False(string.IsNullOrWhiteSpace(hit["sourceName"]!.GetValue<string>())));
        // Album hits say how many songs they have when that is known: the library's from the songs it holds.
        int? Songs(string id) => albums.Single(hit => hit["id"]!.GetValue<string>() == V2Ids.Album(id))["album"]!["songCount"]?.GetValue<int>();
        Assert.Equal(15, Songs("native-charli"));
        Assert.Equal(14, Songs("ext-deezer-album-charli"));
        Assert.Null(Songs("ext-deezer-album-fresh"));
    }
}
