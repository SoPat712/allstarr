using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.NewReleases;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApi_UpcomingReleasesCanBeAddedOnReleaseDayAndShownInAPrivateCalendar()
    {
        var metadata = ClientReleaseMetadata();
        var soon = DateTimeOffset.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        metadata.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new("deezer",
                [new(new("deezer", ProviderResourceKind.Album, "future-album"), "Coming record", [new("Release artist", new("deezer", ProviderResourceKind.Artist, "release-artist"))],
                    releaseDate: soon, releaseType: "album", isExplicit: false)])));
        using var factory = ClientReleaseFactory(metadata, new(), library: request => request.RequestUri!.AbsolutePath == "/UserViews"
            ? Json(200, """{"Items":[{"Id":"library","CollectionType":"music"}]}""") : null);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var releases = factory.Services.GetRequiredService<NewReleasesService>();
        await releases.FollowAsync(owner, new("deezer", "release-artist", "Release artist"));
        await releases.PollAsync(owner, Guid.NewGuid(), default);

        using (var listed = JsonDocument.Parse(await (await client.GetAsync("/allstarr/v1/releases")).Content.ReadAsStringAsync()))
        {
            Assert.Empty(listed.RootElement.GetProperty("releases").EnumerateArray());
            var upcoming = Assert.Single(listed.RootElement.GetProperty("upcoming").EnumerateArray());
            Assert.Equal(("Coming record", soon, "day", false), (upcoming.GetProperty("title").GetString(), upcoming.GetProperty("releaseDate").GetString(),
                upcoming.GetProperty("datePrecision").GetString(), upcoming.GetProperty("preAdded").GetBoolean()));
            Assert.Equal(V2Ids.Album("ext-deezer-album-future-album"), upcoming.GetProperty("albumId").GetString());
            var id = upcoming.GetProperty("id").GetString()!;
            using var preAdd = await client.PutAsync($"/allstarr/v1/releases/upcoming/{id}/pre-add", null);
            Assert.Equal(HttpStatusCode.OK, preAdd.StatusCode);
            Assert.True(JsonDocument.Parse(await preAdd.Content.ReadAsStringAsync()).RootElement.GetProperty("preAdded").GetBoolean());
        }
        using (var listed = JsonDocument.Parse(await (await client.GetAsync("/allstarr/v1/releases")).Content.ReadAsStringAsync()))
            Assert.True(Assert.Single(listed.RootElement.GetProperty("upcoming").EnumerateArray()).GetProperty("preAdded").GetBoolean());
        await AssertClientApiError(await client.PutAsync("/allstarr/v1/releases/upcoming/not-a-release/pre-add", null), 400, "invalid_request");
        await AssertClientApiError(await client.PutAsync($"/allstarr/v1/releases/upcoming/{new string('a', 64)}/pre-add", null), 404, "not_found");

        var artist = V2Ids.Artist("ext-deezer-artist-release-artist");
        using (var rule = JsonDocument.Parse(await (await client.GetAsync($"/allstarr/v1/artists/{artist}/follow/rule")).Content.ReadAsStringAsync()))
        {
            Assert.True(rule.RootElement.GetProperty("householdDefault").GetBoolean());
            Assert.Equal("notify", rule.RootElement.GetProperty("rule").GetProperty("action").GetString());
        }
        using (var set = await client.PutAsync($"/allstarr/v1/artists/{artist}/follow/rule", new StringContent(
            """{"rule":{"action":"addToLibrary","types":["single","album"],"includeLive":true,"includeRemixes":false,"includeCompilations":false}}""",
            System.Text.Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
            using var saved = JsonDocument.Parse(await set.Content.ReadAsStringAsync());
            Assert.False(saved.RootElement.GetProperty("householdDefault").GetBoolean());
            Assert.Equal(["album", "single"], saved.RootElement.GetProperty("rule").GetProperty("types").EnumerateArray().Select(item => item.GetString()));
        }
        await AssertClientApiError(await client.PutAsync($"/allstarr/v1/artists/{artist}/follow/rule", new StringContent(
            """{"rule":{"action":"download","types":["album"],"includeLive":false,"includeRemixes":false,"includeCompilations":false}}""",
            System.Text.Encoding.UTF8, "application/json")), 400, "invalid_request");
        await AssertClientApiError(await client.GetAsync($"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-someone-else")}/follow/rule"), 404, "not_found");
        using (var preview = await client.PostAsync($"/allstarr/v1/artists/{artist}/follow/rule/preview", null))
        {
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Equal("known", JsonDocument.Parse(await preview.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        }

        using var calendar = JsonDocument.Parse(await (await client.GetAsync("/allstarr/v1/releases/calendar")).Content.ReadAsStringAsync());
        var path = calendar.RootElement.GetProperty("path").GetString()!;
        Assert.EndsWith(path, calendar.RootElement.GetProperty("url").GetString());
        using var anonymous = CreateClientApiClient(factory);
        using var feed = await anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, feed.StatusCode);
        Assert.Equal("text/calendar", feed.Content.Headers.ContentType?.MediaType);
        Assert.Contains("SUMMARY:Release artist – Coming record", await feed.Content.ReadAsStringAsync());

        using var reset = await client.PostAsync("/allstarr/v1/releases/calendar/reset", null);
        var newPath = JsonDocument.Parse(await reset.Content.ReadAsStringAsync()).RootElement.GetProperty("path").GetString();
        Assert.NotEqual(path, newPath);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(newPath)).StatusCode);
    }
}
