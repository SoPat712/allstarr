using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using allstarr.Core.Favorites;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("jellyfin", "json")]
    [InlineData("subsonic", "json")]
    [InlineData("subsonic", "xml")]
    public async Task HeartShowsOnlyOnItsExactProviderAndExternalId(string protocol, string format)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new TestDbContextFactory(database.Options);
        await SeedHeartAsync(storage, protocol);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext context, string provider, string id) => new Song
            { Id = $"ext-{provider}-song-{id}", ExternalProvider = provider, ExternalId = id, Title = "Own current title", Artist = "Own artist" });
        using var factory = HeartFactory(protocol == "jellyfin" ? "Jellyfin" : "Subsonic", storage, gateway.Object);
        using var client = factory.CreateClient();
        foreach (var (id, expected) in new[]
        {
            ("ext-apple-download-song-AbC", true), ("ext-applemusic-song-AbC", false),
            ("ext-apple-musickit-song-abc", false), ("ext-deezer-song-AbC", false)
        })
        {
            var path = protocol == "jellyfin" ? $"/Users/user-1/Items/{id}?ApiKey=fixture" :
                $"/rest/getSong.view?u=fixture&p=secret&v=1.16.1&c=fixture&f={format}&id={id}";
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            if (protocol == "jellyfin")
            {
                using var json = JsonDocument.Parse(body);
                Assert.Equal(expected, json.RootElement.GetProperty("UserData").GetProperty("IsFavorite").GetBoolean());
                using var played = await client.PostAsync($"/UserPlayedItems/{id}?ApiKey=fixture&UserId=user-1", null);
                Assert.Equal(HttpStatusCode.OK, played.StatusCode);
                using var data = JsonDocument.Parse(await played.Content.ReadAsStringAsync());
                Assert.Equal(expected, data.RootElement.GetProperty("IsFavorite").GetBoolean());
            }
            else if (format == "json")
            {
                using var json = JsonDocument.Parse(body);
                Assert.Equal(expected, json.RootElement.GetProperty("subsonic-response").GetProperty("song").TryGetProperty("starred", out _));
            }
            else Assert.Equal(expected, XDocument.Parse(body).Descendants().Single(item => item.Name.LocalName == "song").Attribute("starred") != null);
        }
        await using var saved = storage.CreateDbContext();
        Assert.All(await saved.ProviderUserData.ToArrayAsync(), item => Assert.Equal(FavoriteViewer, item.OwnerUserId));
    }

    [Fact]
    public async Task FavoriteQueryKeepsOpaqueExternalIdCaseExact()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new TestDbContextFactory(database.Options);
        await SeedHeartAsync(storage, "jellyfin");
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((ProtocolExecutionContext context, string query, int songs, int albums, int artists, string? provider) => new SearchResult
            {
                Songs = [new() { Id = "ext-apple-download-song-" + (query == "heart upper" ? "AbC" : "abc"), ExternalProvider = "apple-download",
                ExternalId = query == "heart upper" ? "AbC" : "abc", Title = query, Artist = "Artist" }]
            });
        gateway.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync([]);
        using var factory = HeartFactory("Jellyfin", storage, gateway.Object);
        using var client = factory.CreateClient();
        foreach (var upper in new[] { true, false })
        {
            using var response = await client.GetAsync("/Items?ApiKey=fixture&SearchTerm=heart%20" + (upper ? "upper" : "lower") + "&IncludeItemTypes=Audio&Limit=20");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var row = Assert.Single(json.RootElement.GetProperty("Items").EnumerateArray());
            Assert.Equal(upper, row.GetProperty("UserData").GetProperty("IsFavorite").GetBoolean());
        }
    }

    private static async Task SeedHeartAsync(TestDbContextFactory storage, string protocol)
    {
        var principal = protocol == "jellyfin" ? "user-1" : "fixture";
        await using (var db = storage.CreateDbContext())
        {
            db.Users.Add(TestRows.User(FavoriteViewer, principal, "Viewer", at: DateTimeOffset.UtcNow, admin: true, backend: protocol, instance: "primary"));
            await db.SaveChangesAsync();
        }
        var clock = new SystemPlatformClock();
        var execution = new ProtocolExecutionContext(protocol == "jellyfin" ? ProtocolKind.Jellyfin : ProtocolKind.Subsonic, "primary", principal,
            new(FavoriteViewer, protocol, "primary", principal, "Viewer", true), "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default);
        await new FavoriteActionPipeline(storage, new DurableJobQueue(storage, new(), new JobPayloadPolicy(new()), clock), clock)
            .RecordAsync(new(execution, "ext-apple-download-song-AbC", FavoriteOperation.Favorite, "heart"));
    }
}
