using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

// The client API moved from /allstarr/v2 to /allstarr/v1. Installed apps still call /allstarr/v2 for now, so those paths
// must answer exactly as the current ones do, with the same sign-in rules.
public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApi_LegacyPathsAnswerAsTheCurrentRoutesWithTheSameSignIn()
    {
        using var factory = ClientDetailsFactory(request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, V2LibrarySong));
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);

        foreach (var path in new[] { "/allstarr/v2/session", "/allstarr/v2/tracks/native1" })
        {
            using var anonymous = await client.GetAsync(path);
            await AssertClientApiError(anonymous, 401, "unauthorized");
            using var queryToken = await client.GetAsync(path + "?api_key=listener-token");
            await AssertClientApiError(queryToken, 401, "unauthorized");
        }

        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        foreach (var (current, legacy) in new[]
                 {
                     ("/allstarr/v1/session", "/allstarr/v2/session"),
                     ("/allstarr/v1/tracks/native1", "/allstarr/v2/tracks/native1"),
                     ("/allstarr/v1/tracks/native1", "/Allstarr/V2/tracks/native1")
                 })
        {
            using var expected = await client.GetAsync(current);
            using var actual = await client.GetAsync(legacy);
            var body = await actual.Content.ReadAsStringAsync();
            Assert.True(actual.StatusCode == HttpStatusCode.OK, $"{legacy}: {body}");
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(await expected.Content.ReadAsStringAsync()), JsonNode.Parse(body)), legacy);
            Assert.Equal(expected.Headers.ETag, actual.Headers.ETag);
        }
        // Links in the answers name the current prefix only.
        using var track = await client.GetAsync("/allstarr/v2/tracks/native1");
        var text = await track.Content.ReadAsStringAsync();
        Assert.Contains("/allstarr/v1/", text);
        Assert.DoesNotContain("/allstarr/v2/", text);

        using var unknown = await client.GetAsync("/allstarr/v2/capabilities");
        await AssertClientApiError(unknown, 404, "not_found");
        using var bare = await client.GetAsync("/allstarr/v2");
        await AssertClientApiError(bare, 404, "not_found");
    }

    [Fact]
    public async Task ClientApi_LegacySearchStreamAnswersAsTheCurrentRoute()
    {
        var gateway = SearchV2Gateway(new() { Songs = [V2BatchSong("fresh")] });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""));
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        using var anonymous = await client.GetAsync("/allstarr/v2/search?q=stored&types=songs");
        await AssertClientApiError(anonymous, 401, "unauthorized");

        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var finals = new List<JsonNode>();
        foreach (var path in new[] { "/allstarr/v1/search?q=stored&types=songs", "/allstarr/v2/search?q=stored&types=songs" })
        {
            using var response = await client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {text}");
            Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
            finals.Add(SearchV2Lines(text)[^1]);
        }
        var track = Assert.Single(finals[1]["sections"]!["songs"]!.AsArray())!["track"]!;
        Assert.Equal(V2Ids.TrackSource("ext-deezer-song-fresh"), track["id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(finals[0]["sections"], finals[1]["sections"]));
    }

    [Fact]
    public async Task ClientApi_LegacyWritesChangeTheSameStateAsTheCurrentRoutes()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "release-artist"))
            .ReturnsAsync(new Artist { Name = "Release artist" });
        using var factory = ClientReleaseFactory(ClientReleaseMetadata(), gateway);
        using var client = CreateClientApiClient(factory);
        var artist = V2Ids.Artist("ext-deezer-artist-release-artist");
        using (var anonymous = await client.PutAsync($"/allstarr/v2/artists/{artist}/follow", null))
            await AssertClientApiError(anonymous, 401, "unauthorized");

        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var releases = factory.Services.GetRequiredService<NewReleasesService>();
        Assert.Empty(await releases.ListAsync(owner));
        using (var follow = await client.PutAsync($"/allstarr/v2/artists/{artist}/follow", null))
        {
            var body = await follow.Content.ReadAsStringAsync();
            Assert.True(follow.StatusCode == HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            Assert.True(json.RootElement.GetProperty("followed").GetBoolean());
            Assert.Equal(artist, json.RootElement.GetProperty("artist").GetProperty("id").GetString());
        }
        Assert.Single(await releases.ListAsync(owner));
        // The current route sees the follow made through the older prefix, and undoes it.
        using (var unfollow = await client.DeleteAsync($"/allstarr/v1/artists/{artist}/follow"))
        {
            Assert.Equal(HttpStatusCode.OK, unfollow.StatusCode);
            using var json = JsonDocument.Parse(await unfollow.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.GetProperty("followed").GetBoolean());
        }
        Assert.Empty(await releases.ListAsync(owner));
    }

    // Jellyfin apps get each similar album's service with icon links from the client API; those links must still load.
    [Fact]
    public async Task ClientApi_ProviderIconLinksGivenToJellyfinAppsStillLoad()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed-album"))
            .ReturnsAsync(new Album { Id = "ext-deezer-album-seed-album", Title = "Seed album", Artist = "Seed Artist", ArtistId = "ext-deezer-artist-seed" });
        gateway.Setup(service => service.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>()))
            .ReturnsAsync([new Artist { Name = "Service Friend", ExternalProvider = "deezer", ExternalId = "other" }]);
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "other", It.IsAny<int>()))
            .ReturnsAsync([new Album { Id = "ext-deezer-album-other-album", Title = "Other album", Artist = "Service Friend", ArtistId = "ext-deezer-artist-other", Year = 2020, SongCount = 10, ExternalProvider = "deezer", ExternalId = "other-album" }]);
        using var factory = ClientDetailsFactory(request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[],"TotalRecordCount":0}"""), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var response = await client.GetAsync("/Albums/ext-deezer-album-seed-album/Similar?Limit=11");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        var provider = Assert.Single(body.RootElement.GetProperty("Items").EnumerateArray()).GetProperty("AllstarrProvider");
        Assert.Equal("deezer", provider.GetProperty("id").GetString());
        var links = new[] { provider.GetProperty("iconUrl").GetString(), provider.GetProperty("glyphUrl").GetString() }.OfType<string>().ToArray();
        Assert.Contains("/allstarr/v1/providers/deezer/icon", links);
        foreach (var link in links)
        {
            using var icon = await client.GetAsync(link);
            Assert.True(icon.StatusCode == HttpStatusCode.OK, $"{link}: {(int)icon.StatusCode}");
            Assert.StartsWith("image/", icon.Content.Headers.ContentType!.MediaType);
            Assert.NotEmpty(await icon.Content.ReadAsByteArrayAsync());
        }
    }
}
