using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Concerts;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string ConcertArtistSource = "ext-deezer-artist-release-artist";

    [Fact]
    public async Task ClientApiV2_ConcertsSayNotSetUpAndAskNothingWithoutAKey()
    {
        var asked = 0;
        using var factory = ClientReleaseFactory(ClientReleaseMetadata(), new(), library: request =>
        {
            if (request.RequestUri!.Host != "app.ticketmaster.com") return null;
            Interlocked.Increment(ref asked);
            return Json(500, "{}");
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        await factory.Services.GetRequiredService<NewReleasesService>().FollowAsync(owner, new("deezer", "release-artist", "Sigur Rós"));

        Assert.False((await client.GetFromJsonAsync<JsonElement>("/allstarr/v1/session")).GetProperty("features").GetProperty("concerts").GetBoolean());
        var list = await client.GetFromJsonAsync<JsonElement>("/allstarr/v1/concerts");
        Assert.Equal("notSetUp", list.GetProperty("status").GetString());
        Assert.Equal("ticketmaster", list.GetProperty("source").GetString());
        Assert.Equal((1, 0, 0), (list.GetProperty("followed").GetInt32(), list.GetProperty("pending").GetInt32(), list.GetProperty("artists").GetArrayLength()));
        Assert.Equal(JsonValueKind.Null, list.GetProperty("place").ValueKind);
        var artist = await client.GetFromJsonAsync<JsonElement>($"/allstarr/v1/artists/{V2Ids.Artist(ConcertArtistSource)}/concerts");
        Assert.Equal("notSetUp", artist.GetProperty("status").GetString());
        Assert.Equal(("Sigur Rós", "pending"), (artist.GetProperty("artist").GetProperty("name").GetString(), artist.GetProperty("artist").GetProperty("state").GetString()));
        Assert.Equal((0, 0), (artist.GetProperty("nearby").GetArrayLength(), artist.GetProperty("other").GetArrayLength()));

        // A listener's own place is saved without a key, for that listener only.
        var places = await client.GetFromJsonAsync<JsonElement>("/allstarr/v1/concerts/place");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (places.GetProperty("household").ValueKind, places.GetProperty("personal").ValueKind));
        using var saved = await client.PutAsJsonAsync("/allstarr/v1/concerts/place", new { countryCode = "de", latitude = 52.5204, longitude = 13.4049, radiusKm = 80 });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var personal = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("personal");
        Assert.Equal(("DE", 52.52, 13.4, 80), (personal.GetProperty("countryCode").GetString(), personal.GetProperty("latitude").GetDouble(),
            personal.GetProperty("longitude").GetDouble(), personal.GetProperty("radiusKm").GetInt32()));
        using var refused = await client.PutAsJsonAsync("/allstarr/v1/concerts/place", new { countryCode = "Germany" });
        await AssertClientApiError(refused, 400, "invalid_request");
        using var tooMany = await client.GetAsync("/allstarr/v1/concerts?lookups=11");
        await AssertClientApiError(tooMany, 400, "invalid_request");
        using var unknown = await client.GetAsync("/allstarr/v1/artists/not-an-artist/concerts");
        await AssertClientApiError(unknown, 404, "not_found");
        client.DefaultRequestHeaders.Authorization = new("Bearer", "other-token");
        Assert.Equal(JsonValueKind.Null, (await client.GetFromJsonAsync<JsonElement>("/allstarr/v1/concerts/place")).GetProperty("personal").ValueKind);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var cleared = await client.DeleteAsync("/allstarr/v1/concerts/place");
        Assert.Equal(JsonValueKind.Null, (await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("personal").ValueKind);
        Assert.Equal(0, Volatile.Read(ref asked));
    }

    [Fact]
    public async Task ClientApiV2_ConcertsListFollowedArtistsAndOneArtistFromTicketmaster()
    {
        const string key = "private-ticket-key";
        var asked = new List<Uri>();
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "not-followed"))
            .ReturnsAsync(new Artist { Name = "Sigur Ros" });
        using var factory = ClientReleaseFactory(ClientReleaseMetadata(), gateway, library: request =>
        {
            if (request.RequestUri!.Host != "app.ticketmaster.com") return null;
            lock (asked) asked.Add(request.RequestUri);
            return Json(200, ConcertTests.Fixture.Capture(request.RequestUri.AbsolutePath.EndsWith("/attractions.json", StringComparison.Ordinal)
                ? "attractions-sigur-ros" : "events-sigur-ros"));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        await factory.Services.GetRequiredService<NewReleasesService>().FollowAsync(owner, new("deezer", "release-artist", "Sigur Rós"));
        await factory.Services.GetRequiredService<FileSecretKeyRingProvider>().CreateIfMissingAsync(false);
        var reference = await factory.Services.GetRequiredService<EncryptedSecretStore>().StoreAsync(null, ConcertSettings.Purpose, Encoding.UTF8.GetBytes(key));
        await factory.Services.GetRequiredService<IDurableRuntimeSettings>().ApplyBatchAsync([new(ConcertSettings.ReferenceKey, reference.Id.ToString("D")),
            new(ConcertSettings.CountryKey, "DE"), new(ConcertSettings.CityKey, "Berlin")], "fixture");

        Assert.True((await client.GetFromJsonAsync<JsonElement>("/allstarr/v1/session")).GetProperty("features").GetProperty("concerts").GetBoolean());
        using var listed = await client.GetAsync("/allstarr/v1/concerts");
        var text = await listed.Content.ReadAsStringAsync();
        Assert.True(listed.StatusCode == HttpStatusCode.OK, text);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        var list = JsonDocument.Parse(text).RootElement;
        Assert.Equal(("ready", 1, 0, 0), (list.GetProperty("status").GetString(), list.GetProperty("followed").GetInt32(),
            list.GetProperty("pending").GetInt32(), list.GetProperty("notFound").GetInt32()));
        Assert.Equal(("DE", "Berlin", false), (list.GetProperty("place").GetProperty("countryCode").GetString(),
            list.GetProperty("place").GetProperty("city").GetString(), list.GetProperty("placeIsPersonal").GetBoolean()));
        var followed = Assert.Single(list.GetProperty("artists").EnumerateArray());
        Assert.Equal((V2Ids.Artist(ConcertArtistSource), "Sigur Rós", 3), (followed.GetProperty("artist").GetProperty("id").GetString(),
            followed.GetProperty("artist").GetProperty("name").GetString(), followed.GetProperty("otherCount").GetInt32()));
        var near = Assert.Single(followed.GetProperty("nearby").EnumerateArray());
        Assert.Equal(("EfixtureBerlin01", "2027-03-14", "20:00", "onSale", "Berlin", "DE"), (near.GetProperty("id").GetString(), near.GetProperty("date").GetString(),
            near.GetProperty("time").GetString(), near.GetProperty("status").GetString(), near.GetProperty("venue").GetProperty("city").GetString(),
            near.GetProperty("venue").GetProperty("countryCode").GetString()));
        Assert.Equal("https://www.ticketmaster.example/event/EfixtureBerlin01", near.GetProperty("url").GetString());
        Assert.Equal(2, asked.Count);
        Assert.All(asked, uri => Assert.Contains("apikey=" + key, uri.Query, StringComparison.Ordinal));

        // The followed artist's own list comes from what the first answer kept.
        var artist = await client.GetFromJsonAsync<JsonElement>($"/allstarr/v1/artists/{V2Ids.Artist(ConcertArtistSource)}/concerts");
        Assert.Equal(("ready", "ready", 1, 3, false), (artist.GetProperty("status").GetString(), artist.GetProperty("artist").GetProperty("state").GetString(),
            artist.GetProperty("nearby").GetArrayLength(), artist.GetProperty("other").GetArrayLength(), artist.GetProperty("moreDates").GetBoolean()));
        Assert.Equal("https://www.ticketmaster.example/sigur-ros-tickets/artist/900003", artist.GetProperty("artist").GetProperty("url").GetString());
        // An artist that is not followed is read by its id and found by the same name.
        var other = await client.GetFromJsonAsync<JsonElement>($"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-not-followed")}/concerts");
        Assert.Equal(("Sigur Ros", "ready", 1), (other.GetProperty("artist").GetProperty("name").GetString(),
            other.GetProperty("artist").GetProperty("state").GetString(), other.GetProperty("nearby").GetArrayLength()));
        Assert.Equal(2, asked.Count);

        client.DefaultRequestHeaders.Authorization = new("Bearer", "other-token");
        var theirs = await client.GetFromJsonAsync<JsonElement>("/allstarr/v1/concerts");
        Assert.Equal(("ready", 0, 0), (theirs.GetProperty("status").GetString(), theirs.GetProperty("followed").GetInt32(), theirs.GetProperty("artists").GetArrayLength()));
    }
}
