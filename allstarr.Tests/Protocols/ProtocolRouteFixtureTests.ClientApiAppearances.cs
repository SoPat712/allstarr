using System.Net;
using System.Text.Json;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("native-mix-song")]
    [InlineData("ext-deezer-song-mix-song")]
    public async Task ClientApi_AppearancesListTheMixesHoldingAnItemsSongs(string itemId)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "mix-album"))
            .ReturnsAsync(new Album { Id = "ext-deezer-album-mix-album", Title = "Service album", Songs = [ClientMixSong()] });
        gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "mix-song"))
            .ReturnsAsync(ClientMixSong());
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory);

        using var response = await client.GetAsync($"/allstarr/v1/tracks/{itemId}/appearances");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(V2Ids.TrackSource(itemId), body.RootElement.GetProperty("trackId").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("songCount").GetInt32());
        var appearance = Assert.Single(body.RootElement.GetProperty("appearances").EnumerateArray());
        Assert.Equal("mix", appearance.GetProperty("kind").GetString());
        Assert.Equal(V2Ids.Mix(mix.Id), appearance.GetProperty("id").GetString());
        Assert.Equal("Saved favourites", appearance.GetProperty("title").GetString());
        Assert.Equal($"/allstarr/v1/mixes/{V2Ids.Mix(mix.Id)}/cover", appearance.GetProperty("coverUrl").GetString());
        Assert.Equal(1, appearance.GetProperty("matchedSongCount").GetInt32());
        Assert.Equal(V2Ids.Playlist(PlaylistVirtualizationService.CreateProtocolId(mix.Id)), appearance.GetProperty("playlistId").GetString());
    }

    [Fact]
    public async Task ClientApi_AnAlbumsAppearancesListTheMixesHoldingItsSongs()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "mix-album"))
            .ReturnsAsync(new Album { Id = "ext-deezer-album-mix-album", Title = "Service album", Songs = [ClientMixSong()] });
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory);

        // An album page's "featured on": the album id, how many of its songs were looked for, and where they are.
        foreach (var albumId in new[] { "ext-deezer-album-mix-album", V2Ids.Album("ext-deezer-album-mix-album") })
        {
            using var response = await client.GetAsync($"/allstarr/v1/albums/{albumId}/appearances");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            using var body = JsonDocument.Parse(text);
            Assert.Equal(V2Ids.Album("ext-deezer-album-mix-album"), body.RootElement.GetProperty("albumId").GetString());
            Assert.Equal(1, body.RootElement.GetProperty("songCount").GetInt32());
            var appearance = Assert.Single(body.RootElement.GetProperty("appearances").EnumerateArray());
            Assert.Equal(V2Ids.Mix(mix.Id), appearance.GetProperty("id").GetString());
            Assert.Equal(1, appearance.GetProperty("matchedSongCount").GetInt32());
        }
        // A song or playlist id is not an album.
        foreach (var itemId in new[] { "ext-deezer-song-mix-song", "ext-deezer-playlist-mix" })
        {
            using var response = await client.GetAsync($"/allstarr/v1/albums/{itemId}/appearances");
            await AssertClientApiError(response, 400, "invalid_request");
        }
    }

    [Fact]
    public async Task ClientApi_AppearancesAreOnlyForSongs()
    {
        using var factory = ClientMixFactory(new());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        await SeedClientMixAsync(factory);

        // Appearances belong to a track; a playlist or album id can never name one.
        foreach (var itemId in new[] { "ext-deezer-playlist-mix", "ext-deezer-album-missing" })
        {
            using var response = await client.GetAsync($"/allstarr/v1/tracks/{itemId}/appearances");
            await AssertClientApiError(response, 400, "invalid_request");
        }
    }

    [Fact]
    public async Task ClientApi_AppearancesOfAnUnknownExternalSongAreNotFound()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "never-heard"))
            .ReturnsAsync((Song?)null);
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/tracks/ext-deezer-song-never-heard/appearances");
        await AssertClientApiError(response, 404, "not_found");
    }

    [Fact]
    public async Task ClientApi_AppearancesCountAProjectedLibraryCopyOfTheRequestedSong()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var recording = await SeedClientDetailsAsync(factory, "listener", "mix-song", personal: false);
        var mix = await SeedClientMixAsync(factory, serviceSong: ClientMixSong());
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            var local = await db.LibraryTracks.SingleAsync(track => track.BackendItemId == "native-mix-song");
            local.CanonicalRecordingId = recording;
            await db.SaveChangesAsync();
        }

        using var items = await client.GetAsync($"/allstarr/v1/mixes/{V2Ids.Mix(mix.Id)}/rows");
        var itemsText = await items.Content.ReadAsStringAsync();
        Assert.True(items.StatusCode == HttpStatusCode.OK, itemsText);
        using var listed = JsonDocument.Parse(itemsText);
        var song = Assert.Single(listed.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal("native-mix-song", song.GetProperty("libraryItemId").GetString());
        Assert.False(song.GetProperty("isExternal").GetBoolean());

        using var response = await client.GetAsync("/allstarr/v1/tracks/ext-deezer-song-mix-song/appearances");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(1, body.RootElement.GetProperty("songCount").GetInt32());
        var appearance = Assert.Single(body.RootElement.GetProperty("appearances").EnumerateArray());
        Assert.Equal(V2Ids.Mix(mix.Id), appearance.GetProperty("id").GetString());
        Assert.Equal(1, appearance.GetProperty("matchedSongCount").GetInt32());
    }
}
