using System.Net;
using System.Text.Json;
using allstarr.Core.Music;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Playlists;
using Microsoft.Extensions.DependencyInjection.Extensions;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApi_ServiceMixArtworkUsesOnlyTheSourceCoverAndCachesIt(bool synced)
    {
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        var playlist = new ProviderExternalResourceId("spotify", ProviderResourceKind.Playlist, "37i9dQZweekly");
        capability.Setup(item => item.GetUserPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderUserPlaylistsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(new("spotify",
                [new(playlist, "Discover Weekly", new("spotify"), "revision", artwork: new(playlist, revision: "cover"), trackCount: 30)])));
        var picture = MixPicture();
        Guid owner = default, account = default;
        capability.Setup(item => item.ResolveArtworkAsync(It.Is<ProviderExecutionContext>(context => context.Actor.EffectiveUserId == owner && context.Account!.AccountId == account),
                It.Is<ProviderPlaylistArtworkRequest>(request => request.Artwork.ResourceId == playlist && request.Artwork.Revision == "cover" && request.MaximumBytes == 4 * 1024 * 1024)))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistArtwork>.Success(new(picture, "image/png")));
        var registry = new Mock<IProviderRegistry>();
        IProviderPlaylistCapability? implementation = capability.Object;
        registry.Setup(item => item.TryGetCapability("spotify", ProviderCapabilityKind.Playlist, out implementation)).Returns(true);
        ProviderDescriptor? descriptor = new("spotify", "Spotify", "Playlist fixture", ProviderOrigin.BuiltIn, "1", "1",
            [new(ProviderCapabilityKind.Playlist, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.Required,
                "1", ["getUserPlaylists"], [ProviderAccountScope.Personal])], new());
        registry.Setup(item => item.TryGet("spotify", out descriptor)).Returns(true);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        using var factory = ClientMixFactory(gateway, configure: services =>
        {
            services.RemoveAll<IProviderRegistry>();
            services.AddSingleton(registry.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        account = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.ProviderAccounts.Add(new() { Id = account, OwnerUserId = owner, ProviderId = "spotify", Enabled = true, Revision = 1 });
            if (synced)
            {
                db.PlaylistLinks.Add(new()
                {
                    Id = linkId,
                    OwnerUserId = owner,
                    ProviderAccountId = account,
                    Enabled = true,
                    SourceProviderId = "spotify",
                    SourcePlaylistId = playlist.Value,
                    SourcePlaylistIdHash = new('a', 64),
                    TargetProtocol = "jellyfin",
                    TargetBackendInstanceId = "primary",
                    Mode = PlaylistLinkMode.Virtual,
                    RuleVersion = "1",
                    PolicyVersion = "1"
                });
                db.PlaylistSourceSnapshots.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    PlaylistLinkId = linkId,
                    ProviderAccountId = account,
                    SnapshotVersion = 1,
                    ProviderRevision = "revision",
                    Name = "Discover Weekly",
                    SourceKind = PlaylistSourceKinds.Feed,
                    ArtworkReferenceKey = "source-cover",
                    PayloadSha256 = new('b', 64),
                    CorrelationId = "fixture",
                    PublishedAt = DateTimeOffset.UtcNow
                });
            }
            await db.SaveChangesAsync();
        }
        using var response = await client.GetAsync("/allstarr/v1/mixes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (synced)
        {
            var card = Assert.Single(body.RootElement.GetProperty("mixes").EnumerateArray(), item => item.GetProperty("kind").GetString() == "external");
            Assert.True(card.GetProperty("inApps").GetBoolean());
            Assert.Equal(30, card.GetProperty("itemCount").GetInt32());
            Assert.Equal("spotify", card.GetProperty("source").GetString());
            Assert.Equal("Spotify", card.GetProperty("sourceName").GetString());
            var cover = card.GetProperty("coverUrl").GetString()!;
            Assert.StartsWith("/allstarr/v1/mixes/mix_", cover);
            // The feed has a cover of its own, so there are no song covers to tile.
            Assert.Empty(card.GetProperty("artworkUrls").EnumerateArray());
            using var image = await client.GetAsync(cover);
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
            Assert.Equal(picture, await image.Content.ReadAsByteArrayAsync());
            using var conditional = new HttpRequestMessage(HttpMethod.Get, cover);
            conditional.Headers.IfNoneMatch.Add(image.Headers.ETag!);
            using var cached = await client.SendAsync(conditional);
            Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
            capability.Verify(item => item.ResolveArtworkAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistArtworkRequest>()), Times.Once);
            capability.Verify(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()), Times.Never);
            gateway.Verify(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce());
            gateway.VerifyNoOtherCalls();
        }
        else
        {
            Assert.DoesNotContain(body.RootElement.GetProperty("mixes").EnumerateArray(), item => item.GetProperty("kind").GetString() == "external");
            var unadded = (await factory.Services.GetRequiredService<PersonalMixService>().ListCardsAsync(owner)).Single(mix => mix.Kind == "external");
            using var coverResponse = await client.GetAsync($"/allstarr/v1/mixes/{unadded.Id}/cover");
            Assert.Equal(HttpStatusCode.NotFound, coverResponse.StatusCode);
            // The background cover warm-up may already have fetched the feed's cover once, on a slow machine before this
            // point; what this protects is that apps are never handed the cover of a feed nobody added.
            capability.Verify(item => item.ResolveArtworkAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistArtworkRequest>()), Times.AtMostOnce());
            capability.Verify(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()), Times.Never);
            gateway.Verify(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()), Times.Never);
            gateway.VerifyNoOtherCalls();
        }
    }

    [Theory]
    [InlineData("\"ImageTags\":{\"Primary\":\"song-art\"},\"AlbumPrimaryImageTag\":\"album-art\"", "native-mix-song", "song-art")]
    [InlineData("\"ImageTags\":{},\"AlbumPrimaryImageTag\":\"album-art\"", "native-album", "album-art")]
    [InlineData("\"ImageTags\":{}", null, null)]
    public async Task ClientApi_MixSummaryArtworkMatchesItemArtworkWithoutProviderLookups(string nativeArtwork, string? expectedItem, string? expectedTag)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        using var factory = ClientMixFactory(gateway, nativeArtwork: nativeArtwork);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory);
        using var response = await client.GetAsync("/allstarr/v1/mixes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var cards = body.RootElement.GetProperty("mixes").EnumerateArray().ToArray();
        var card = Assert.Single(cards, row => row.GetProperty("id").GetString() == V2Ids.Mix(mix.Id));
        var external = ClientMixArtworkUrl("ext-deezer-song-mix-song", "ext-deezer-song-mix-song-art-v3");
        Assert.Equal(expectedItem == null ? [external] : new[] { external, ClientMixArtworkUrl(expectedItem, expectedTag!) },
            card.GetProperty("artworkUrls").EnumerateArray().Select(url => url.GetString()));
        Assert.All(cards.Where(row => row.GetProperty("itemCount").GetInt32() == 0),
            row => Assert.Empty(row.GetProperty("artworkUrls").EnumerateArray()));
        Assert.False(card.TryGetProperty("sourceName", out _));
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClientApi_MixSummaryArtworkIsEmptyWhenLibrarySongsHaveNoImages()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        using var factory = ClientMixFactory(gateway, nativeArtwork: "\"ImageTags\":{}");
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory, serviceSong: new() { Id = "native-mix-song", IsLocal = true, ExternalProvider = "library" });
        using var response = await client.GetAsync("/allstarr/v1/mixes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var card = Assert.Single(body.RootElement.GetProperty("mixes").EnumerateArray(), item => item.GetProperty("id").GetString() == V2Ids.Mix(mix.Id));
        Assert.Equal(1, card.GetProperty("itemCount").GetInt32());
        Assert.Empty(card.GetProperty("artworkUrls").EnumerateArray());
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClientApi_MixSummaryArtworkKeepsImageOrderAndTakesFourDistinctImages()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        var nativeItems = "\"ImageTags\":{},\"AlbumPrimaryImageTag\":\"album-art\"";
        using var factory = ClientMixFactory(gateway, nativeArtwork: nativeItems, duplicateAlbum: true);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var row = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ResourceKind == "personal-mixes");
        var document = JsonSerializer.Deserialize<PersonalMixDocument>(row.PayloadJson)!;
        Song External(string id) => new() { Id = "ext-deezer-song-" + id, ExternalProvider = "deezer", ExternalId = id };
        Song[] songs = [new() { Id = "native-mix-song", IsLocal = true }, External("first"),
            new() { Id = "native-second-song", IsLocal = true }, External("first"), External("second"), External("third"), External("fourth")];
        document.Mixes["custom"] = mix with { Songs = songs.Select(song => new PersonalMixItem(mix.Id, 2, song, "library", "Picked for you", 1)).ToArray() };
        row.Id = Guid.NewGuid(); row.SnapshotVersion++;
        row.PayloadJson = JsonSerializer.Serialize(document);
        db.ExternalMetadataSnapshots.Add(row);
        db.LibraryTracks.Add(new() { Id = Guid.NewGuid(), OwnerUserId = row.OwnerUserId, Protocol = "jellyfin", BackendInstanceId = "primary", BackendItemId = "native-second-song", BackendLibraryId = "library", Revision = 1 });
        await db.SaveChangesAsync();
        using var response = await client.GetAsync("/allstarr/v1/mixes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var card = Assert.Single(body.RootElement.GetProperty("mixes").EnumerateArray(), item => item.GetProperty("id").GetString() == V2Ids.Mix(mix.Id));
        Assert.Equal(new[] { ClientMixArtworkUrl("native-album", "album-art"),
            ClientMixArtworkUrl("ext-deezer-song-first", "ext-deezer-song-first-art-v3"),
            ClientMixArtworkUrl("ext-deezer-song-second", "ext-deezer-song-second-art-v3"),
            ClientMixArtworkUrl("ext-deezer-song-third", "ext-deezer-song-third-art-v3") },
            card.GetProperty("artworkUrls").EnumerateArray().Select(url => url.GetString()));
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("ext-deezer-album-mix-album")]
    [InlineData(null)]
    [InlineData("")]
    public async Task ClientApi_MixItemsUseStoredRecordingAlbumAndLibraryAlbumArtwork(string? albumId)
    {
        var song = ClientMixSong();
        song.Id = "ext-allstarr-song-recording";
        song.AlbumId = null;
        var metadata = ClientMixSong();
        metadata.Id = song.Id;
        metadata.AlbumId = albumId;
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", "recording"))
            .ReturnsAsync(metadata);
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory, serviceSong: song, includeLibrary: true);

        using var response = await client.GetAsync($"/allstarr/v1/mixes/{mix.Id}/rows");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        var external = items[0];
        var jellyfin = new JellyfinResponseBuilder().ConvertSongToJellyfinItem(metadata);
        Assert.Equal(string.IsNullOrWhiteSpace(albumId) ? null : V2Ids.Album((string)jellyfin["AlbumId"]!),
            external.GetProperty("album").GetProperty("id").GetString());
        Assert.Equal(song.Id, ClientMixRowPlayableId(external));
        var tag = ((Dictionary<string, string>)jellyfin["ImageTags"]!)["Primary"];
        Assert.Equal(ClientMixArtworkUrl(song.Id, tag), external.GetProperty("artwork").GetProperty("url").GetString());
        Assert.Equal(V2Ids.Album("native-album"), items[1].GetProperty("album").GetProperty("id").GetString());
        Assert.Equal(ClientMixArtworkUrl("native-album", "native-album-art"), items[1].GetProperty("artwork").GetProperty("url").GetString());
        gateway.Verify(service => service.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", "recording"), Times.Once);
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ClientApi_MixItemsKeepKnownAlbumWhenStoredSourceHasNoRelationship(string? albumId)
    {
        var metadata = ClientMixSong();
        metadata.AlbumId = albumId;
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "mix-song"))
            .ReturnsAsync(metadata);
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory, serviceSong: ClientMixSong());

        using var response = await client.GetAsync($"/allstarr/v1/mixes/{mix.Id}/rows");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var item = Assert.Single(body.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(V2Ids.Album("ext-deezer-album-mix-album"), item.GetProperty("album").GetProperty("id").GetString());
        Assert.Equal(ClientMixArtworkUrl("ext-deezer-song-mix-song", "ext-deezer-song-mix-song-art-v3"), item.GetProperty("artwork").GetProperty("url").GetString());
        gateway.Verify(service => service.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "mix-song"), Times.Once);
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("\"ImageTags\":{\"Primary\":\"song-art\"},\"AlbumPrimaryImageTag\":\"album-art\"", "native-mix-song", "song-art")]
    [InlineData("\"ImageTags\":{},\"AlbumPrimaryImageTag\":\"album-art\"", "native-album", "album-art")]
    [InlineData("\"ImageTags\":{\"Primary\":\"\"},\"AlbumPrimaryImageTag\":\"album-art\"", "native-album", "album-art")]
    [InlineData("\"ImageTags\":{}", null, null)]
    public async Task ClientApi_MixItemsPreferLibraryItemArtworkThenKnownAlbumArtwork(string nativeArtwork, string? expectedItem, string? expectedTag)
    {
        using var factory = ClientMixFactory(new(), nativeArtwork: nativeArtwork);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory);

        using var response = await client.GetAsync($"/allstarr/v1/mixes/{mix.Id}/rows");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var item = Assert.Single(body.RootElement.GetProperty("rows").EnumerateArray(), row => !row.GetProperty("isExternal").GetBoolean());
        Assert.Equal(V2Ids.Album("native-album"), item.GetProperty("album").GetProperty("id").GetString());
        var artwork = item.GetProperty("artwork");
        Assert.Equal(expectedItem == null ? null : ClientMixArtworkUrl(expectedItem, expectedTag!),
            artwork.ValueKind == JsonValueKind.Null ? null : artwork.GetProperty("url").GetString());
    }

    [Fact]
    public async Task ClientApi_MixRowsFromAServiceListTakeCreditsAlbumAndLengthFromTheSongItself()
    {
        // A service's list keeps one artist and no album or length; the library and the stored service song know better.
        var listed = ClientMixSong();
        listed.Album = "";
        listed.Duration = 0;
        var stored = ClientMixSong();
        stored.Album = "Stored album";
        stored.Duration = 200;
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "mix-song")).ReturnsAsync(stored);
        const string native = """{"Id":"native-mix-song","Type":"Audio","Name":"Library song","Album":"Server album","AlbumId":"native-album","RunTimeTicks":2230000000,"ArtistItems":[{"Id":"native-artist","Name":"Library artist"},{"Id":"featured-artist","Name":"Featured artist"}]}""";
        using var factory = ClientMixFactory(gateway, nativeResponse: request => BackendRoute(request) == "/Users/listener/Items"
            ? Json(200, "{\"Items\":[" + native + "]}") : null);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory, serviceSong: listed, includeLibrary: true,
            librarySong: new() { Id = "native-mix-song", Title = "Library song", Artist = "Library artist", IsLocal = true, Duration = 0 });

        using var response = await client.GetAsync($"/allstarr/v1/mixes/{mix.Id}/rows");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = body.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        var service = Assert.Single(rows, row => row.GetProperty("isExternal").GetBoolean());
        Assert.Equal("Stored album", service.GetProperty("album").GetProperty("name").GetString());
        Assert.Equal(200_000, service.GetProperty("durationMs").GetInt64());
        var library = Assert.Single(rows, row => !row.GetProperty("isExternal").GetBoolean());
        Assert.Equal(["Library artist", "Featured artist"], library.GetProperty("artists").EnumerateArray().Select(artist => artist.GetProperty("name").GetString()));
        Assert.Equal(V2Ids.ArtistRef("featured-artist"), library.GetProperty("artists")[1].GetProperty("id").GetString());
        Assert.Equal("Server album", library.GetProperty("album").GetProperty("name").GetString());
        Assert.Equal(223_000, library.GetProperty("durationMs").GetInt64());
    }

    // The client API names a media-server picture by its own artwork url, keyed by the item and its picture tag.
    private static string ClientMixArtworkUrl(string itemId, string tag) => V2ArtworkUrls.For(itemId, tag)!.Url;
}
