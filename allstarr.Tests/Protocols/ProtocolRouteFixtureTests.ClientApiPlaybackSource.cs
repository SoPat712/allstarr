using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

// The service a song is said to play from is one that can deliver its audio. A song found through a service that only
// lists songs (a ListenBrainz mix) never names that service, and a kept copy names the service it was downloaded from.
public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_TrackFactsNameTheServiceASongPlaysFromNeverTheOneItWasFoundThrough()
    {
        string? route = null;
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetStreamingProviderAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(() => route);
        var kept = new FixtureKeptCopySources();
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IKeptRecordingSources>();
                services.AddSingleton<IKeptRecordingSources>(kept);
            });
        var registry = factory.Services.GetRequiredService<IProviderRegistry>();
        Assert.True(registry.TryGet("listenbrainz", out _));
        Assert.False(registry.DeliversAudio("listenbrainz"));
        Assert.True(registry.DeliversAudio("deezer") && registry.DeliversAudio("qobuz"));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var recording = await SeedListenBrainzFoundSongAsync(factory, "lb-match");
        var ids = new[] { V2Ids.Track(recording), "ext-listenbrainz-song-lb-match" };

        // No service is known to play it: no provider, rather than the service that only listed it.
        foreach (var id in ids)
        {
            var fact = Assert.Single((await ReadClientLyricsJsonAsync(client, TrackFactsPath(id)))["tracks"]!.AsArray())!;
            Assert.Equal(V2Ids.Track(recording), fact["id"]!.GetValue<string>());
            Assert.True(fact["isExternal"]!.GetValue<bool>());
            Assert.Null(fact["provider"]);
        }
        // The metadata route still says where the song was found.
        var track = (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/" + V2Ids.Track(recording)))["track"]!;
        Assert.Equal("listenbrainz", track["provider"]!["id"]!.GetValue<string>());

        // With a route, the service the route plays from, asked for the recording.
        route = "deezer";
        foreach (var id in ids)
        {
            var fact = Assert.Single((await ReadClientLyricsJsonAsync(client, TrackFactsPath(id)))["tracks"]!.AsArray())!;
            Assert.Equal("deezer", fact["provider"]!["id"]!.GetValue<string>());
        }
        gateway.Verify(item => item.GetStreamingProviderAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", recording.ToString("D")),
            Times.AtLeast(2));
        gateway.Verify(item => item.GetStreamingProviderAsync(It.IsAny<ProtocolExecutionContext>(), "listenbrainz", It.IsAny<string>()), Times.Never);

        // A kept copy plays from the server: the service it was downloaded from, without planning a route.
        gateway.Invocations.Clear();
        kept.Sources[recording] = "qobuz";
        foreach (var id in ids)
        {
            var fact = Assert.Single((await ReadClientLyricsJsonAsync(client, TrackFactsPath(id)))["tracks"]!.AsArray())!;
            Assert.Equal("qobuz", fact["provider"]!["id"]!.GetValue<string>());
        }
        gateway.Verify(item => item.GetStreamingProviderAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ClientApi_AKeptCopysPlaybackNamesTheServiceItWasDownloadedFrom()
    {
        var recording = Guid.NewGuid();
        var id = recording.ToString("D");
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", id))
            .ReturnsAsync(new Song { Id = "ext-allstarr-song-" + id, ExternalProvider = "allstarr", ExternalId = id, Title = "Met my match", Duration = 165 });
        gateway.Setup(service => service.OpenStreamAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", id,
            It.IsAny<ProviderAudioQuality>(), It.IsAny<string?>(), It.IsAny<bool>())).ReturnsAsync(() =>
        {
            // As the gateway serves a household kept copy: Allstarr itself, the recording as the id, from the server.
            var timing = PlaybackStartTimings.Current!;
            timing.Select("allstarr", true, null);
            timing.Route("allstarr", true, "household-kept", "Lossless", null, id);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DeliveryBytes("flac")) };
            response.Content.Headers.ContentType = new("audio/flac");
            return new ProtocolProviderStream(response, new ProviderStreamLease("household-kept",
                new Uri("https://kept.invalid/audio"), DateTimeOffset.UtcNow.AddMinutes(1), true, true,
                DeliveryMedia("flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry), "allstarr", id, IsCached: true,
                SelectionReason: "household-kept");
        });
        var kept = new FixtureKeptCopySources();
        using var factory = ClientPlaybackFactory(gateway, services =>
        {
            services.RemoveAll<IKeptRecordingSources>();
            services.AddSingleton<IKeptRecordingSources>(kept);
        });
        using var client = CreateClientApiClient(factory);

        async Task<JsonElement> PlayAsync()
        {
            using var request = ClientPlaybackRequest($"/Audio/ext-allstarr-song-{id}/stream");
            using var stream = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            await stream.Content.ReadAsByteArrayAsync();
            using var json = JsonDocument.Parse(await ReadFinishedPlaybackAsync(client, stream.Headers.GetValues("X-Allstarr-Playback-Request").Single()));
            return json.RootElement.Clone();
        }

        // A copy whose source is no longer known names no service, never Allstarr or the service that only listed it.
        var unknown = await PlayAsync();
        Assert.Equal("played", unknown.GetProperty("outcome").GetString());
        Assert.True(unknown.GetProperty("cached").GetBoolean());
        Assert.False(unknown.TryGetProperty("provider", out var named) && named.ValueKind != JsonValueKind.Null, named.ToString());

        kept.Sources[recording] = "qobuz";
        var played = await PlayAsync();
        Assert.True(played.GetProperty("cached").GetBoolean());
        Assert.Equal("household-kept", played.GetProperty("routeReason").GetString());
        Assert.Equal("flac", played.GetProperty("delivered").GetProperty("codec").GetString());
        Assert.Equal("qobuz", played.GetProperty("provider").GetProperty("id").GetString());
        Assert.Equal(factory.Services.GetRequiredService<IProviderRegistry>().GetRequired("qobuz").DisplayName,
            played.GetProperty("provider").GetProperty("name").GetString());
    }

    [Fact]
    public async Task ClientApiV2_ResolvingAKeptCopyNamesTheServiceItWasDownloadedFrom()
    {
        var kept = new FixtureKeptCopySources();
        Guid? recording = null;
        using var factory = V2PlaybackFactory(configure: services =>
        {
            services.RemoveAll<IKeptRecordingSources>();
            services.AddSingleton<IKeptRecordingSources>(kept);
        }, source: () => new(V2AudioResponse(), new("household-kept", new("https://kept.invalid/audio"), DateTimeOffset.UtcNow.AddMinutes(1),
            true, true, new("audio/flac", "flac", "flac", 1194741, 44100, 16, 2), ProviderStreamRetryBehavior.DoNotRetry),
            "allstarr", recording!.Value.ToString("D"), IsCached: true, SelectionReason: "household-kept"));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        recording = await SeedV2DetailsAsync(factory, "listener", "known", personal: true);
        kept.Sources[recording.Value] = "qobuz";
        var body = await ResolveV2Playback(client, "ext-deezer-song-known", "lossless", diagnostics: factory);
        Assert.Equal("qobuz", body["provider"]!["id"]!.GetValue<string>());
        Assert.Equal(factory.Services.GetRequiredService<IProviderRegistry>().GetRequired("qobuz").DisplayName,
            body["provider"]!["name"]!.GetValue<string>());
    }

    // A recording found through a ListenBrainz list: its only stored song is ListenBrainz's own listing of it.
    private static async Task<Guid> SeedListenBrainzFoundSongAsync(ProtocolFactory factory, string externalId)
    {
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var recording = Guid.NewGuid();
        var identity = Guid.NewGuid();
        var hash = CanonicalCatalogKeys.Hash(externalId);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Title = "Met my match", Revision = 1 });
        db.ProviderTrackIdentities.Add(new()
        {
            Id = identity,
            CanonicalRecordingId = recording,
            ProviderId = "listenbrainz",
            ExternalId = externalId,
            ExternalIdHash = hash,
            ResourceKind = ProviderResourceKind.Track,
            Scope = ProviderIdentityScope.Catalog,
            Verification = ProviderIdentityVerification.Verified,
            VerificationMethod = "isrc",
            DecisionVersion = 1,
            Revision = 1
        });
        var payload = JsonSerializer.Serialize(new Song
        {
            Id = "ext-listenbrainz-song-" + externalId,
            Title = "Met my match",
            Artist = "Say Now",
            Album = "Met my match",
            Duration = 165,
            ExternalProvider = "listenbrainz",
            ExternalId = externalId
        });
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            Protocol = "jellyfin",
            BackendInstanceId = "primary",
            BackendPrincipalId = "listener",
            ProviderId = "listenbrainz",
            ProviderTrackIdentityId = identity,
            ResourceKind = "track",
            ExternalIdHash = hash,
            SnapshotVersion = 1,
            PayloadJson = payload,
            PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
            RetrievedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return recording;
    }

    private sealed class FixtureKeptCopySources : IKeptRecordingSources
    {
        public System.Collections.Concurrent.ConcurrentDictionary<Guid, string> Sources { get; } = new();

        public Task<IReadOnlyDictionary<Guid, string>> FindAsync(IReadOnlyCollection<Guid> recordingIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(recordingIds.Where(Sources.ContainsKey).Distinct()
                .ToDictionary(recording => recording, recording => Sources[recording]));
    }
}
