using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Matching;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_ASongsShareLinksComeFromTheCopiesAlreadyLinkedToIt()
    {
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
        {
            var policies = new Mock<IEffectiveProviderPolicyResolver>();
            var policy = new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty
                .Add(ProviderCapabilityKind.Metadata, ["spotiflac-qobuz-web", "deezer"]), ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07);
            policies.Setup(item => item.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(policy);
            policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(policy);
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton(policies.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var recording = await SeedClientDetailsAsync(factory, "listener", "908604612", personal: false);
        await LinkSongAsync(factory, recording, "spotify", "0VjIjW4GlUZAMYd2vXMi3b");
        await LinkSongAsync(factory, recording, "spotiflac-qobuz-web", "qobuz:51234567");
        await LinkSongAsync(factory, recording, "apple-musickit", "i.uploadedByTheListener");
        await LinkSongAsync(factory, recording, "spotiflac-tidal-web", "111", "automatic-suggestion");

        var share = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/ext-deezer-song-908604612/share");

        Assert.Equal([
            "Qobuz https://open.qobuz.com/track/51234567",
            "Deezer https://www.deezer.com/track/908604612",
            "Spotify https://open.spotify.com/track/0VjIjW4GlUZAMYd2vXMi3b"
        ], share["services"]!.AsArray().Select(service => $"{service!["name"]} {service["url"]}"));
    }

    [Fact]
    public async Task ClientApiV2_ASongNoPublicServiceHasCannotBeShared()
    {
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "-uploaded", personal: false);

        using var answer = await client.GetAsync("/allstarr/v1/tracks/ext-deezer-song--uploaded/share");

        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
        Assert.Equal("no_link", (await answer.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApiV2_WhatAListenerSaysAboutASongIsKeptAndTakenBack()
    {
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "song", personal: false);
        const string path = "/allstarr/v1/tracks/ext-deezer-song-song/feedback";
        async Task<string> SetAsync(object body)
        {
            using var answer = await client.PutAsJsonAsync(path, body);
            return answer.IsSuccessStatusCode ? Said(await answer.Content.ReadFromJsonAsync<JsonObject>()) : answer.StatusCode.ToString();
        }
        static string Said(JsonNode? feedback) => $"{feedback!["kind"]}|{feedback["about"]}|{(feedback["until"] == null ? "" : "today")}";

        Assert.Equal("||", Said(await ReadClientLyricsJsonAsync(client, path)));
        Assert.Equal("less||", await SetAsync(new { kind = "less" }));
        Assert.Equal("less||", Said(await ReadClientLyricsJsonAsync(client, path)));
        Assert.Equal("more|Stored artist|today", await SetAsync(new { kind = "more", todayOnly = true, timeZoneId = "Europe/Berlin" }));
        Assert.Equal("BadRequest", await SetAsync(new { kind = "more", todayOnly = true }));
        Assert.Equal("BadRequest", await SetAsync(new { kind = "never" }));

        using (var cleared = await client.DeleteAsync(path))
            Assert.Equal("||", Said(await cleared.Content.ReadFromJsonAsync<JsonObject>()));
        Assert.Equal("||", Said(await ReadClientLyricsJsonAsync(client, path)));
    }

    private static async Task LinkSongAsync(ProtocolFactory factory, Guid recording, string provider, string id, string method = "isrc")
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        db.ProviderTrackIdentities.Add(new()
        {
            Id = Guid.NewGuid(),
            CanonicalRecordingId = recording,
            ProviderId = provider,
            ExternalId = id,
            ExternalIdHash = CanonicalCatalogKeys.Hash(id),
            ResourceKind = ProviderResourceKind.Track,
            Scope = ProviderIdentityScope.Catalog,
            Verification = ProviderIdentityVerification.Verified,
            VerificationMethod = method,
            DecisionVersion = 1,
            Revision = 1
        });
        await db.SaveChangesAsync();
    }
}
