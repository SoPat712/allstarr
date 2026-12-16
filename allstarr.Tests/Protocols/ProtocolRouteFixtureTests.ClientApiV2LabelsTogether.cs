using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Core.Storage;
using allstarr.Services.MusicBrainz;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string FixtureLabelId = "10000000-0000-0000-0000-0000000000aa", OtherFixtureLabelId = "10000000-0000-0000-0000-0000000000bb";

    private static ProtocolFactory ClientLabelFactory(Mock<IMusicBrainzCatalogClient> musicBrainz) =>
        ClientReleaseFactory(ClientReleaseMetadata(), new Mock<IProtocolProviderGateway>(), configure: services =>
        {
            services.RemoveAll<IMusicBrainzCatalogClient>();
            services.AddSingleton(musicBrainz.Object);
        });

    [Fact]
    public async Task ClientApiV2_LabelsSearchFollowAndUnfollowOnlyForTheListener()
    {
        var musicBrainz = new Mock<IMusicBrainzCatalogClient>();
        musicBrainz.Setup(service => service.SearchLabelsAsync("Example", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicBrainzLabel> { new() { Id = FixtureLabelId.ToUpperInvariant(), Name = "Example Records", Country = "GB" } });
        using var factory = ClientLabelFactory(musicBrainz);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var resolver = factory.Services.GetRequiredService<BackendIdentityResolver>();
        var owner = (await resolver.ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var other = (await resolver.ResolveAsync(new("Jellyfin", "other")))!.UserId;
        var releases = factory.Services.GetRequiredService<NewReleasesService>();
        await releases.FollowLabelAsync(other, new(OtherFixtureLabelId, "Other Records"), true);

        using (var empty = await client.GetAsync("/allstarr/v1/labels/followed"))
        {
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Empty((await empty.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("labels").EnumerateArray());
        }
        using (var search = await client.GetAsync("/allstarr/v1/labels?query=Example"))
        {
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            var found = Assert.Single((await search.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("labels").EnumerateArray());
            Assert.Equal((FixtureLabelId, "Example Records", "GB", false), (found.GetProperty("label").GetProperty("id").GetString(),
                found.GetProperty("label").GetProperty("name").GetString(), found.GetProperty("label").GetProperty("country").GetString(),
                found.GetProperty("followed").GetBoolean()));
        }

        foreach (var _ in new[] { 1, 2 })
        {
            using var follow = await client.PutAsJsonAsync($"/allstarr/v1/labels/{FixtureLabelId.ToUpperInvariant()}/follow",
                new { name = " Example Records ", country = "GB" });
            Assert.Equal(HttpStatusCode.OK, follow.StatusCode);
            var body = await follow.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.GetProperty("followed").GetBoolean());
            Assert.Equal((FixtureLabelId, "Example Records"), (body.GetProperty("label").GetProperty("id").GetString(),
                body.GetProperty("label").GetProperty("name").GetString()));
        }
        Assert.Equal(FixtureLabelId, Assert.Single(await releases.ListLabelsAsync(owner)).Label.MusicBrainzLabelId);
        Assert.Equal(OtherFixtureLabelId, Assert.Single(await releases.ListLabelsAsync(other)).Label.MusicBrainzLabelId);

        using (var followed = await client.GetAsync("/allstarr/v1/labels/followed"))
        {
            var item = Assert.Single((await followed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("labels").EnumerateArray());
            Assert.Equal(("Example Records", "unknown", 0), (item.GetProperty("label").GetProperty("name").GetString(),
                item.GetProperty("status").GetString(), item.GetProperty("releases").GetInt32()));
            await AssertV2LibraryConditionalAsync(client, "/allstarr/v1/labels/followed", followed);
            await AssertV2LibraryBatchAsync(client, "/allstarr/v1/labels/followed", followed);
        }
        using (var search = await client.GetAsync("/allstarr/v1/labels?query=Example"))
            Assert.True(Assert.Single((await search.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("labels").EnumerateArray())
                .GetProperty("followed").GetBoolean());

        // Another listener sees only their own follows and cannot remove this one.
        client.DefaultRequestHeaders.Authorization = new("Bearer", "other-token");
        using (var theirs = await client.GetAsync("/allstarr/v1/labels/followed"))
            Assert.Equal(OtherFixtureLabelId, Assert.Single((await theirs.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("labels")
                .EnumerateArray()).GetProperty("label").GetProperty("id").GetString());
        using (var notTheirs = await client.DeleteAsync($"/allstarr/v1/labels/{FixtureLabelId}/follow"))
        {
            Assert.Equal(HttpStatusCode.OK, notTheirs.StatusCode);
            Assert.False((await notTheirs.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("label").TryGetProperty("name", out _));
        }
        Assert.Single(await releases.ListLabelsAsync(owner));

        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        foreach (var known in new[] { true, false })
        {
            using var unfollow = await client.DeleteAsync($"/allstarr/v1/labels/{FixtureLabelId}/follow");
            Assert.Equal(HttpStatusCode.OK, unfollow.StatusCode);
            var body = await unfollow.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.GetProperty("followed").GetBoolean());
            Assert.Equal(FixtureLabelId, body.GetProperty("label").GetProperty("id").GetString());
            Assert.Equal(known, body.GetProperty("label").TryGetProperty("name", out _));
        }
        Assert.Empty(await releases.ListLabelsAsync(owner));
        Assert.Single(await releases.ListLabelsAsync(other));
    }

    [Theory]
    [InlineData("GET", "/allstarr/v1/labels", null)]
    [InlineData("GET", "/allstarr/v1/labels?query=%20", null)]
    [InlineData("PUT", "/allstarr/v1/labels/not-an-id/follow", "{\"name\":\"Example Records\"}")]
    [InlineData("PUT", "/allstarr/v1/labels/" + FixtureLabelId + "/follow", "{}")]
    [InlineData("PUT", "/allstarr/v1/labels/" + FixtureLabelId + "/follow", "{\"name\":\"Example\\u0001Records\"}")]
    [InlineData("PUT", "/allstarr/v1/labels/" + FixtureLabelId + "/follow", "{\"name\":\"Example Records\",\"country\":\"G\\u0001B\"}")]
    [InlineData("DELETE", "/allstarr/v1/labels/not-an-id/follow", null)]
    [InlineData("PUT", "/allstarr/v1/me/preferences/together/not-a-listener", "{\"enabled\":true}")]
    [InlineData("PUT", "/allstarr/v1/me/preferences/together/10000000-0000-0000-0000-000000000001", "{}")]
    public async Task ClientApiV2_LabelsAndTogetherRejectInvalidInput(string method, string path, string? body)
    {
        using var factory = ClientLabelFactory(new Mock<IMusicBrainzCatalogClient>(MockBehavior.Strict));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var request = new HttpRequestMessage(new(method), path);
        if (body != null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        await AssertClientApiError(response, 400, "invalid_request");
        var resolver = factory.Services.GetRequiredService<BackendIdentityResolver>();
        var owner = (await resolver.ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        Assert.Empty(await factory.Services.GetRequiredService<NewReleasesService>().ListLabelsAsync(owner));
    }

    [Fact]
    public async Task ClientApiV2_LabelSearchSaysWhenMusicBrainzIsUnavailable()
    {
        var musicBrainz = new Mock<IMusicBrainzCatalogClient>();
        musicBrainz.Setup(service => service.SearchLabelsAsync("Example", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MusicBrainzLookupException("catalog_source_temporarily_unavailable", "Try later.", true));
        using var factory = ClientLabelFactory(musicBrainz);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var response = await client.GetAsync("/allstarr/v1/labels?query=Example");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task ClientApiV2_TogetherChangesOnlyTheListenersOwnAgreementWithinTheHousehold()
    {
        using var factory = ClientLabelFactory(new Mock<IMusicBrainzCatalogClient>(MockBehavior.Strict));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var resolver = factory.Services.GetRequiredService<BackendIdentityResolver>();
        var owner = (await resolver.ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var other = (await resolver.ResolveAsync(new("Jellyfin", "other")))!.UserId;
        var stranger = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            var mine = await db.Users.AsNoTracking().SingleAsync(item => item.Id == owner);
            db.Users.Add(new UserRecord
            {
                Id = stranger,
                BackendType = mine.BackendType,
                BackendInstanceId = "another-household",
                BackendPrincipalId = "stranger",
                DisplayName = "Stranger",
                Enabled = true,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var mixes = factory.Services.GetRequiredService<PersonalMixService>();

        using (var read = await client.GetAsync("/allstarr/v1/me/preferences/together"))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var listener = Assert.Single((await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("listeners").EnumerateArray());
            Assert.Equal((other, false, false), (listener.GetProperty("id").GetGuid(), listener.GetProperty("youShare").GetBoolean(),
                listener.GetProperty("theyShare").GetBoolean()));
            await AssertV2LibraryConditionalAsync(client, "/allstarr/v1/me/preferences/together", read);
            await AssertV2LibraryBatchAsync(client, "/allstarr/v1/me/preferences/together", read);
        }
        foreach (var _ in new[] { 1, 2 })
        {
            using var agree = await client.PutAsJsonAsync($"/allstarr/v1/me/preferences/together/{other}", new { enabled = true });
            Assert.Equal(HttpStatusCode.OK, agree.StatusCode);
            var listener = Assert.Single((await agree.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("listeners").EnumerateArray());
            Assert.True(listener.GetProperty("youShare").GetBoolean());
            Assert.False(listener.GetProperty("theyShare").GetBoolean());
        }
        // The other listener's own agreement is theirs to give.
        var theirs = Assert.Single(await mixes.TogetherListenersAsync(other));
        Assert.Equal((owner, false, true), (theirs.Id, theirs.YouShare, theirs.TheyShare));

        foreach (var outside in new[] { stranger, owner, Guid.NewGuid() })
        {
            using var refused = await client.PutAsJsonAsync($"/allstarr/v1/me/preferences/together/{outside}", new { enabled = true });
            await AssertClientApiError(refused, 404, "not_found");
        }
        Assert.Empty(await mixes.TogetherListenersAsync(stranger));

        client.DefaultRequestHeaders.Authorization = new("Bearer", "other-token");
        using (var read = await client.GetAsync("/allstarr/v1/me/preferences/together"))
        {
            var listener = Assert.Single((await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("listeners").EnumerateArray());
            Assert.Equal((owner, false, true), (listener.GetProperty("id").GetGuid(), listener.GetProperty("youShare").GetBoolean(),
                listener.GetProperty("theyShare").GetBoolean()));
        }

        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using (var stop = await client.PutAsJsonAsync($"/allstarr/v1/me/preferences/together/{other:N}", new { enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
            Assert.False(Assert.Single((await stop.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("listeners").EnumerateArray())
                .GetProperty("youShare").GetBoolean());
        }
        Assert.False(Assert.Single(await mixes.TogetherListenersAsync(owner)).YouShare);
    }
}
