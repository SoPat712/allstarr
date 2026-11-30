using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Version 2 saved ids from its default source, which used another service's catalogue numbers. No source here
    // reads those numbers, so every route has to answer for the one item and leave the rest of a request working.
    private const string RetiredPlaylist = "ext-squidwtf-playlist-0d2bd1a0-7f0a-4b6c-9a51-0c1e2b3c4d5e";

    [Fact]
    public async Task RetiredSourceIds_JellyfinRoutesAnswerEachOldIdAsUnavailable()
    {
        using var factory = await RetiredSourceFactoryAsync("Jellyfin");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emby-Authorization",
            "MediaBrowser Client=\"Finamp\", Device=\"fixture\", DeviceId=\"fixture-device\", Version=\"1\", Token=\"fixture-key\"");
        (string Path, HttpStatusCode Status, string? Text)[] reads =
        [
            ("/Users/user-1/Items/ext-squidwtf-song-123456", HttpStatusCode.NotFound, "Song not found"),
            ("/Users/user-1/Items/ext-squidwtf-123456", HttpStatusCode.NotFound, "Song not found"),
            ("/Users/user-1/Items/ext-squidwtf-album-1001", HttpStatusCode.NotFound, "Album not found"),
            ("/Users/user-1/Items/ext-squidwtf-artist-2002", HttpStatusCode.NotFound, "Artist not found"),
            ($"/Users/user-1/Items/{RetiredPlaylist}", HttpStatusCode.NotFound, "Playlist not found"),
            ("/Items?ParentId=ext-squidwtf-album-1001&UserId=user-1", HttpStatusCode.NotFound, "Album not found"),
            ($"/Playlists/{RetiredPlaylist}/Items?UserId=user-1", HttpStatusCode.OK, "\"TotalRecordCount\":0"),
            ("/Artists/ext-squidwtf-artist-2002", HttpStatusCode.NotFound, "Artist not found"),
            ("/Audio/ext-squidwtf-song-123456/stream?static=true&DeviceId=fixture-device", HttpStatusCode.NotFound, "not_playable"),
            ("/Audio/ext-squidwtf-123456/universal?DeviceId=fixture-device", HttpStatusCode.NotFound, "not_playable"),
            ("/Items/ext-squidwtf-song-123456/Download", HttpStatusCode.NotFound, "not_playable"),
            ("/Items/ext-squidwtf-song-123456/Images/Primary", HttpStatusCode.OK, null),
            ("/Items/ext-squidwtf-album-1001/Images/Primary", HttpStatusCode.OK, null),
            ("/Items/ext-squidwtf-artist-2002/Images/Primary", HttpStatusCode.NotFound, null),
            ($"/Items/{RetiredPlaylist}/Images/Primary", HttpStatusCode.NotFound, null),
            ("/Audio/ext-squidwtf-song-123456/Lyrics", HttpStatusCode.NotFound, "Song not found"),
            ("/Items/ext-squidwtf-song-123456/InstantMix?UserId=user-1", HttpStatusCode.OK, "\"TotalRecordCount\":0"),
            ("/Items/ext-squidwtf-song-123456/Similar?UserId=user-1", HttpStatusCode.OK, "\"TotalRecordCount\":0")
        ];
        foreach (var (path, status, text) in reads)
        {
            using var response = await client.GetAsync(path + (path.Contains('?') ? "&" : "?") + "api_key=fixture-key");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(status == response.StatusCode, $"{path} answered {(int)response.StatusCode}: {body}");
            if (text != null) Assert.Contains(text, body, StringComparison.Ordinal);
            if (path.Contains("/Images/", StringComparison.Ordinal) && status == HttpStatusCode.OK)
                Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        }

        using (var list = await client.GetAsync("/Items?Ids=ext-squidwtf-song-123456,native-one,ext-squidwtf-123456," +
            "ext-squidwtf-album-1001,ext-squidwtf-artist-2002&UserId=user-1&api_key=fixture-key"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "native-one" }, body.RootElement.GetProperty("Items").EnumerateArray().Select(row => row.GetProperty("Id").GetString()));
            Assert.Equal(1, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        }

        // A saved heart on an old id stays visible and removable, so a favourites sync never stalls on it.
        foreach (var favorite in new[] { true, false })
        {
            foreach (var id in new[] { "ext-squidwtf-song-123456", "ext-squidwtf-album-1001" })
            {
                using var mutation = await client.SendAsync(new HttpRequestMessage(favorite ? HttpMethod.Post : HttpMethod.Delete,
                    $"/Users/user-1/FavoriteItems/{id}?api_key=fixture-key"));
                Assert.Equal(HttpStatusCode.OK, mutation.StatusCode);
                using var data = JsonDocument.Parse(await mutation.Content.ReadAsStringAsync());
                Assert.Equal(id, data.RootElement.GetProperty("ItemId").GetString());
                Assert.Equal(favorite, data.RootElement.GetProperty("IsFavorite").GetBoolean());
            }
            using var favorites = await client.GetAsync(
                "/Users/user-1/Items?Filters=IsFavorite&IncludeItemTypes=Audio&Recursive=true&api_key=fixture-key");
            Assert.Equal(HttpStatusCode.OK, favorites.StatusCode);
            using var rows = JsonDocument.Parse(await favorites.Content.ReadAsStringAsync());
            var ids = rows.RootElement.GetProperty("Items").EnumerateArray().Select(row => row.GetProperty("Id").GetString()).ToArray();
            Assert.Contains("native-one", ids);
            Assert.Equal(favorite, ids.Contains("ext-squidwtf-song-123456"));
        }

        using var played = await client.PostAsync("/UserPlayedItems/ext-squidwtf-song-123456?api_key=fixture-key", null);
        Assert.Equal(HttpStatusCode.OK, played.StatusCode);
    }

    [Fact]
    public async Task RetiredSourceIds_SubsonicRoutesAnswerEachOldIdAsUnavailable()
    {
        using var factory = await RetiredSourceFactoryAsync("Subsonic");
        using var client = factory.CreateClient();
        (string Method, HttpStatusCode Status, string Text)[] reads =
        [
            ("getSong.view?id=ext-squidwtf-song-123456", HttpStatusCode.OK, "\"code\":70"),
            ("getSong.view?id=ext-squidwtf-123456", HttpStatusCode.OK, "\"code\":70"),
            ("getAlbum.view?id=ext-squidwtf-album-1001", HttpStatusCode.OK, "\"code\":70"),
            ("getArtist.view?id=ext-squidwtf-artist-2002", HttpStatusCode.OK, "\"code\":70"),
            ("stream.view?id=ext-squidwtf-song-123456", HttpStatusCode.NotFound, "not_playable"),
            ("download.view?id=ext-squidwtf-song-123456", HttpStatusCode.NotFound, "\"code\":70"),
            ("getLyricsBySongId.view?id=ext-squidwtf-song-123456", HttpStatusCode.OK, "\"lyricsList\":{}"),
            ("star.view?id=ext-squidwtf-song-123456&albumId=ext-squidwtf-album-1001&artistId=ext-squidwtf-artist-2002", HttpStatusCode.OK, "\"status\":\"ok\""),
            ("unstar.view?id=ext-squidwtf-song-123456&albumId=ext-squidwtf-album-1001&artistId=ext-squidwtf-artist-2002", HttpStatusCode.OK, "\"status\":\"ok\""),
            ("scrobble.view?id=ext-squidwtf-song-123456&submission=true", HttpStatusCode.OK, "\"status\":\"ok\""),
            // Saving a queue refuses as a whole, as it does for any song that cannot be described.
            ("savePlayQueue.view?id=ext-squidwtf-song-123456&current=ext-squidwtf-song-123456", HttpStatusCode.OK, "\"code\":70"),
            ("getSimilarSongs2.view?id=ext-squidwtf-artist-2002", HttpStatusCode.OK, "\"song\":[]")
        ];
        foreach (var (method, status, text) in reads)
        {
            using var response = await client.GetAsync($"/rest/{method}&u=fixture&p=secret&v=1.16.1&c=fixture&f=json");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(status == response.StatusCode, $"{method} answered {(int)response.StatusCode}: {body}");
            Assert.Contains(text, body, StringComparison.Ordinal);
        }
        foreach (var id in new[] { "ext-squidwtf-song-123456", "ext-squidwtf-album-1001" })
        {
            using var cover = await client.GetAsync($"/rest/getCoverArt.view?id={id}&u=fixture&p=secret&v=1.16.1&c=fixture&f=json");
            Assert.Equal(HttpStatusCode.OK, cover.StatusCode);
            Assert.Equal("image/png", cover.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task RetiredSourceIds_MixedOldIdListKeepsEveryResolvableItemInOrder()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        static Song ProviderSong(string provider, string id) => new()
        {
            Id = $"ext-{provider}-song-{id}",
            ExternalProvider = provider,
            ExternalId = id,
            Title = id,
            Artist = "Fixture artist",
            Duration = 180
        };
        // Old Deezer and Qobuz ids, in both spellings, reach the same source under the same number.
        foreach (var (provider, id) in new[] { ("deezer", "3135556"), ("deezer", "908604612"), ("qobuz", "64868955") })
            gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), provider, id))
                .ReturnsAsync(ProviderSong(provider, id));
        foreach (var id in new[] { "77646169", "123456" })
            gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "squidwtf", id))
                .ReturnsAsync((Song?)null);
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "squidwtf", "77646168"))
            .ReturnsAsync((Album?)null);
        gateway.Setup(service => service.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "squidwtf", "3346"))
            .ReturnsAsync((Artist?)null);
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "0060253780968"))
            .ReturnsAsync(new Album
            {
                Id = "ext-qobuz-album-0060253780968",
                Title = "Fixture record",
                Artist = "Fixture artist",
                ExternalProvider = "qobuz",
                ExternalId = "0060253780968",
                SongCount = 3
            });
        var nativeRequests = new List<string>();
        using var factory = ItemIdsFactory(gateway.Object, nativeRequests,
            """{"Items":[{"Id":"native-one","Name":"Owned","Type":"Audio"}],"TotalRecordCount":1}""");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items?Ids=ext-deezer-song-3135556,ext-squidwtf-song-77646169,native-one," +
            "ext-deezer-908604612,ext-squidwtf-123456,ext-qobuz-song-64868955,ext-squidwtf-album-77646168," +
            "ext-qobuz-album-0060253780968,ext-squidwtf-artist-3346&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "ext-deezer-song-3135556", "native-one", "ext-deezer-song-908604612", "ext-qobuz-song-64868955",
                "ext-qobuz-album-0060253780968" },
            body.RootElement.GetProperty("Items").EnumerateArray().Select(row => row.GetProperty("Id").GetString()));
        Assert.Equal(5, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal("native-one", Assert.Single(nativeRequests).Split("Ids=")[1].Split('&')[0]);
        gateway.VerifyAll();
        gateway.VerifyNoOtherCalls();
    }

    private async Task<ProtocolFactory> RetiredSourceFactoryAsync(string backend)
    {
        var factory = new ProtocolFactory(backend, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
            if (path.StartsWith("/rest/", StringComparison.Ordinal))
                return path is "/rest/ping.view" or "/rest/ping"
                    ? Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""")
                    : Json(200, """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":70,"message":"not found"}}}""");
            return path.EndsWith("/Items", StringComparison.Ordinal)
                ? Json(200, """{"Items":[{"Id":"native-one","Name":"Owned","Type":"Audio"}],"TotalRecordCount":1}""")
                : Json(404, "{}");
        }, services =>
        {
            services.AddSingleton<IStartupFilter, SonicPrincipalStartupFilter>();
            var policies = new Mock<IEffectiveProviderPolicyResolver>();
            policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(
                    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                    ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                { UserId = user });
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton(policies.Object);
        });
        factory.Services.GetRequiredService<DurableStorageState>().Set(DurableStorageReadiness.Ready);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        db.Users.Add(new UserRecord
        {
            Id = Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd"),
            BackendType = backend.ToLowerInvariant(),
            BackendInstanceId = "primary",
            BackendPrincipalId = backend == "Jellyfin" ? "user-1" : "fixture",
            DisplayName = "Fixture User",
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return factory;
    }
}
