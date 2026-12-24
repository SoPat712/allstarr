using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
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
}
