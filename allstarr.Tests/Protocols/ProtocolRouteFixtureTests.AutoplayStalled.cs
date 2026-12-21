using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A service song's radio that never answered in time gave an empty page pointing back at the radio, page after page.
    [Fact]
    public async Task ClientApiV2_AutoplayEmptyTimedOutPageMovesPastTheStalledSource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seed = AutoplaySong("seed", "USABC1200001");
        var ready = AutoplaySong("ready", "USABC1200002");
        var stalled = true;
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(() =>
        {
            // The first read of the seed outlasts the whole page.
            if (stalled) clock.Advance(TimeSpan.FromSeconds(6));
            stalled = false;
            return seed;
        });
        gateway.Setup(value => value.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => new[] { seed, ready }.Single(song => song.ExternalId == id));
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>())).ReturnsAsync([ready]);
        gateway.Setup(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist")).ReturnsAsync([]);
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : throw new InvalidOperationException("Unexpected library request"), services =>
            {
                services.AddSingleton(gateway.Object);
                services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        foreach (var song in new[] { seed, ready })
        {
            await SeedClientDetailsAsync(factory, "listener", song.ExternalId!, personal: false);
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
            var snapshot = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash(song.ExternalId!));
            snapshot.Id = Guid.NewGuid();
            snapshot.SnapshotVersion++;
            snapshot.PayloadJson = JsonSerializer.Serialize(song);
            snapshot.PayloadSha256 = CanonicalCatalogKeys.Hash(snapshot.PayloadJson);
            db.ExternalMetadataSnapshots.Add(snapshot);
            await db.SaveChangesAsync();
        }

        var page = JsonNode.Parse(await client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5"))!;

        Assert.Empty(AutoplayTitles(page));
        Assert.True(V2AutoplayReader.TryCursor(seed.Id, page["next"]!.GetValue<string>(), out var position));
        Assert.Equal(1, position.Source);
        var next = JsonNode.Parse(await client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5&cursor=" + page["next"]!.GetValue<string>()))!;
        Assert.Equal(["ready"], AutoplayTitles(next));
        Assert.Null(next["next"]);
    }

    // A service song's radio that ran out of time ended the page with only the seed, which the page leaves out, though
    // the page still had time for the seed's artist.
    [Fact]
    public async Task ClientApiV2_AutoplayRadioOutOfTimeGoesOnToTheSeedsOtherSources()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seed = AutoplaySong("seed", "USABC1200001");
        Song[] songs = [seed, AutoplaySong("one", "USABC1200002"), AutoplaySong("two", "USABC1200003"), AutoplaySong("three", "USABC1200004")];
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(seed);
        gateway.Setup(value => value.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => songs.Single(song => song.ExternalId == id));
        // The radio's service never answers: its whole budget passes while it waits.
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50)).Returns(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(2.5));
            return new TaskCompletionSource<List<Song>>().Task;
        });
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 200)).ReturnsAsync([]);
        gateway.Setup(value => value.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(new allstarr.Models.Search.SearchResult());
        gateway.Setup(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist")).ReturnsAsync(songs.ToList());
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : throw new InvalidOperationException("Unexpected library request"), services =>
            {
                services.AddSingleton(gateway.Object);
                services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        foreach (var song in songs)
        {
            await SeedClientDetailsAsync(factory, "listener", song.ExternalId!, personal: false);
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
            var snapshot = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash(song.ExternalId!));
            snapshot.Id = Guid.NewGuid();
            snapshot.SnapshotVersion++;
            snapshot.PayloadJson = JsonSerializer.Serialize(song);
            snapshot.PayloadSha256 = CanonicalCatalogKeys.Hash(snapshot.PayloadJson);
            db.ExternalMetadataSnapshots.Add(snapshot);
            await db.SaveChangesAsync();
        }

        var page = JsonNode.Parse(await client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5"))!;

        Assert.Equal(["one", "two", "three"], AutoplayTitles(page));
        gateway.Verify(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist"), Times.AtLeastOnce);
    }
}
