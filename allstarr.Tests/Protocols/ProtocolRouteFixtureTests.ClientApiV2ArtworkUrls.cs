using System.Net;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string ArtworkSongId = "0f8fad5bd9cb469fa165708677289b01";
    private const string ArtworkAlbumId = "7c9e6679742540de944be07fc1f90ae7";

    /// <summary>
    /// An app keeps a cover by its url, so a song lists and plays with one url: an album's tracks, a list read, a single
    /// read and a batched read of any spelling of the song name the same picture the same way.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApiV2_EveryRouteGivesASongOneArtworkUrl(bool external)
    {
        var albumSource = external ? "ext-deezer-album-7" : ArtworkAlbumId;
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(new Album
        {
            Id = albumSource,
            Title = "Stored album",
            Artist = "Stored artist",
            ArtistId = "ext-deezer-artist-9",
            Songs = [V2BatchSong("known")]
        });
        var song = $$"""
            {"Id":"{{ArtworkSongId}}","Type":"Audio","Name":"Library song","ArtistItems":[{"Name":"Library artist","Id":"artist1"}],
            "AlbumArtists":[{"Name":"Library artist","Id":"artist1"}],"Album":"Library album","AlbumId":"{{ArtworkAlbumId}}",
            "AlbumPrimaryImageTag":"albumtag","ImageTags":{"Primary":"songtag"},"RunTimeTicks":2000000000}
            """;
        using var factory = ClientDetailsFactory(request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (BackendRoute(request) == "/UserViews") return Json(200, """{"Items":[]}""");
            Assert.Equal("/Users/listener/Items", BackendRoute(request));
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (query.GetValueOrDefault("includeItemTypes") == "MusicAlbum")
                return Json(200, $$"""
                    {"Items":[{"Id":"{{ArtworkAlbumId}}","Name":"Library album","Type":"MusicAlbum","ImageTags":{"Primary":"albumtag"},
                    "AlbumArtists":[{"Id":"artist1","Name":"Library artist"}]}]}
                    """);
            return Json(200, $$"""{"Items":[{{song}}]}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        // A service song that was played has a recording, and the app reads it by that id once it starts.
        var spellings = external
            ? new[] { V2Ids.Track(await SeedV2DetailsAsync(factory, "listener", "known", personal: true)), "ext-deezer-song-known" }
            : new[] { Guid.Parse(ArtworkSongId).ToString("D"), ArtworkSongId, V2Ids.TrackSource(ArtworkSongId) };
        var expected = external
            ? V2ArtworkUrls.For("ext-deezer-song-known", "ext-deezer-song-known-art-v3")!.Url
            : V2ArtworkUrls.For(ArtworkSongId, "songtag")!.Url;

        var albumPath = $"/allstarr/v1/albums/{V2Ids.Album(albumSource)}?include=tracks";
        var albumRead = await ReadJsonAsync(client, albumPath);
        var listed = Assert.Single(albumRead["tracks"]!.AsArray())!;
        Assert.Equal(expected, Artwork(listed));
        var albumArtwork = Artwork(albumRead["album"]!);
        Assert.Equal(Artwork((await ReadV2Batch(client, albumPath))["body"]!["tracks"]![0]!), expected);

        foreach (var spelling in spellings)
        {
            var single = await ReadJsonAsync(client, $"/allstarr/v1/tracks/{spelling}?include=album");
            Assert.Equal(expected, Artwork(single["track"]!));
            // The album a track read includes is the album the album route shows, cover and all.
            Assert.Equal(albumArtwork, Artwork(single["albums"]![V2Ids.Album(albumSource)]!));
            Assert.Equal(expected, Artwork((await ReadV2Batch(client, $"/allstarr/v1/tracks/{spelling}"))["body"]!["track"]!));
            var list = await ReadJsonAsync(client, $"/allstarr/v1/tracks?ids={spelling}");
            Assert.Equal(expected, Artwork(Assert.Single(list["tracks"]!.AsArray())!));
        }

        static string? Artwork(JsonNode node) => node["artwork"]?["url"]?.GetValue<string>();
    }

    private static async Task<JsonNode> ReadJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, path + "\n" + text);
        return JsonNode.Parse(text)!;
    }
}
