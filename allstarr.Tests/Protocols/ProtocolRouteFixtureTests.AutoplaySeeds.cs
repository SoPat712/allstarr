using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("tag")]
    [InlineData("recording")]
    [InlineData("search")]
    [InlineData("elsewhere")]
    public async Task ClientApiV2_AutoplayLibrarySeedUsesItsServiceCopyRadioWithLibraryCopiesAndInstantMixBlended(string route)
    {
        var seedSong = AutoplaySeedSong("seedsong", "Seed Song", "Seed Artist", "USSEE1200001");
        var owned = AutoplaySeedSong("ownedsong", "Owned Song", "Other Artist", "USOWN1200001");
        var service = AutoplaySeedSong("servicesong", "Service Song", "Service Artist", "USSER1200001");
        var gateway = AutoplaySeedGateway([seedSong, owned, service]);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>()))
            .ReturnsAsync([owned, service]);
        gateway.Setup(value => value.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success(route is "search" or "elsewhere" ? [seedSong] : []));
        using var factory = AutoplaySeedLibraryFactory(new()
        {
            ["seed"] = ["seed", "mixA"]
        }, services => services.AddSingleton(gateway.Object));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var recording = await SeedClientDetailsAsync(factory, "listener", "servicesong", personal: false);
        await StoreAutoplaySongAsync(factory, service);
        var seedRecording = route is "recording" or "elsewhere"
            ? await SeedClientDetailsAsync(factory, "listener", "seedsong", personal: false) : (Guid?)null;
        // The song came from a playlist of a service that can't be searched or played.
        if (route == "elsewhere") await MoveIdentityAsync(factory, seedRecording!.Value, "spotify");
        await SeedAutoplayLibraryAsync(factory, ("seed", "USSEE1200001", seedRecording, route == "tag" ? """{"Deezer":"seedsong"}""" : "{}"),
            ("owned1", "USOWN1200001", null, "{}"), ("mixA", null, null, "{}"));

        var page = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=3"))!;
        var tracks = page["tracks"]!.AsArray();
        // Two songs of the service radio, then one of the library's own mix; a radio song in the library is its library copy.
        Assert.Equal(["Owned Song", "Service Song", "Mix Song"], AutoplayTitles(page));
        Assert.Equal("owned1", tracks[0]!["libraryItemId"]!.GetValue<string>());
        Assert.Equal(V2Ids.Track(recording), tracks[1]!["id"]!.GetValue<string>());
        Assert.Equal("mixA", tracks[2]!["libraryItemId"]!.GetValue<string>());
        gateway.Verify(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>()), Times.AtLeastOnce);
        // The copy found by a search is kept, so the next page does not search again.
        var next = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=3&cursor=" + page["next"]!.GetValue<string>()))!;
        Assert.DoesNotContain("Seed Song", AutoplayTitles(next));
        gateway.Verify(value => value.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), It.IsAny<int>()),
            route is "search" or "elsewhere" ? Times.Once() : Times.Never());
    }

    private static async Task MoveIdentityAsync(ProtocolFactory factory, Guid recording, string provider)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        await db.ProviderTrackIdentities.Where(item => item.CanonicalRecordingId == recording)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.ProviderId, provider));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientApiV2_AutoplayLibrarySeedOnATestClockBlendsLibraryCopiesOrAnswersWithinTheRadioBudget(bool slow)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seedSong = AutoplaySeedSong("seedsong", "Seed Song", "Seed Artist", "USSEE1200001");
        var owned = AutoplaySeedSong("ownedsong", "Owned Song", "Other Artist", "USOWN1200001");
        var service = AutoplaySeedSong("servicesong", "Service Song", "Service Artist", "USSER1200001");
        var gateway = AutoplaySeedGateway([seedSong, owned, service]);
        var pending = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!slow) pending.SetResult([owned, service]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The radio's similar songs (50) hang or answer at once; the similar-songs source asked after it (200) has nothing.
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>()))
            .ReturnsAsync([]);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", 50))
            .Returns(() => { started.TrySetResult(); return pending.Task; });
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "mixA", "b", "c"] }, services =>
        {
            services.AddSingleton(gateway.Object);
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "servicesong", personal: false);
        await StoreAutoplaySongAsync(factory, service);
        await SeedAutoplayLibraryAsync(factory, ("seed", "USSEE1200001", null, """{"Deezer":"seedsong"}"""),
            ("owned1", "USOWN1200001", null, "{}"), ("mixA", null, null, "{}"));
        // The library rows are dated by the wall clock and a song indexed after "now" is not offered yet, so the test
        // clock first catches up with them; without this the radio's library copy was left out on a test clock.
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow() + TimeSpan.FromSeconds(1));

        var request = client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=5&exclude=b");
        if (slow)
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The service never answers in time: once its first answer is due the page is the library's own mix,
            // still without the excluded song.
            clock.Advance(TimeSpan.FromSeconds(1.5));
            var page = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;
            Assert.Equal(["Mix Song", "C song"], AutoplayTitles(page));
            pending.SetResult([]);
            return;
        }
        var blended = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;
        // Two radio songs, the one in the library as its library copy, then the library's own mix.
        Assert.Equal(["Owned Song", "Service Song", "Mix Song", "C song"], AutoplayTitles(blended));
        Assert.Equal("owned1", blended["tracks"]![0]!["libraryItemId"]!.GetValue<string>());
    }

    // A slow service held the first page of a library song for the whole radio budget; now the page answers with the
    // library's mix once its short wait is over, and the radio, finished in the background, leads the next page.
    [Fact]
    public async Task ClientApiV2_AutoplayFirstPageDoesNotWaitOutASlowServiceAndTheNextPageGetsItsSongs()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seedSong = AutoplaySeedSong("seedsong", "Seed Song", "Seed Artist", "USSEE1200001");
        var owned = AutoplaySeedSong("ownedsong", "Owned Song", "Other Artist", "USOWN1200001");
        var service = AutoplaySeedSong("servicesong", "Service Song", "Service Artist", "USSER1200001");
        var gateway = AutoplaySeedGateway([seedSong, owned, service]);
        var pending = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>()))
            .ReturnsAsync([]);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", 50))
            .Returns(() => { started.TrySetResult(); return pending.Task; });
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "mixA", "b", "c"] }, services =>
        {
            services.AddSingleton(gateway.Object);
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "servicesong", personal: false);
        await StoreAutoplaySongAsync(factory, service);
        await SeedAutoplayLibraryAsync(factory, ("seed", "USSEE1200001", null, """{"Deezer":"seedsong"}"""),
            ("owned1", "USOWN1200001", null, "{}"), ("mixA", null, null, "{}"));
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow() + TimeSpan.FromSeconds(1));

        var request = client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=2");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // A second and a half passes, not the 2.5 seconds the page used to wait.
        clock.Advance(TimeSpan.FromSeconds(1.5));
        var first = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["Mix Song", "B song"], AutoplayTitles(first));

        // The service answers after the page; the next page joins that lookup and starts the blended list from its top,
        // so the radio's songs come before the rest of the library's mix and nothing repeats.
        pending.SetResult([owned, service]);
        var next = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=5&cursor=" + first["next"]!.GetValue<string>())
            .WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["Owned Song", "Service Song", "C song"], AutoplayTitles(next));
        gateway.Verify(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", 50), Times.Once);
    }

    [Fact]
    public async Task ClientApiV2_AutoplayLibrarySeedWithoutAServiceCopyKeepsTheInstantMix()
    {
        var gateway = AutoplaySeedGateway([]);
        gateway.Setup(value => value.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "a", "b"] }, services => services.AddSingleton(gateway.Object));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedAutoplayLibraryAsync(factory, ("seed", "USSEE1200001", null, "{}"));

        var page = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=5"))!;
        Assert.Equal(["A song", "B song"], AutoplayTitles(page));
        gateway.Verify(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never());
    }

    [Fact]
    public async Task ClientApiV2_AutoplaySeedsRaiseSharedNeighboursAndAreNeverSuggested()
    {
        using var factory = AutoplaySeedLibraryFactory(new()
        {
            ["seed"] = ["seed", "a", "b", "c", "d", "s1"],
            ["s1"] = ["c", "x"],
            ["s2"] = ["c", "d", "x"]
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        var plain = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=5"))!;
        Assert.Equal(["A song", "B song", "C song", "D song", "S1 song"], AutoplayTitles(plain));
        // c and x are near both other songs, d near one; x joins although the seed's own mix missed it.
        var seeded = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=5&seed=s1&seed=s2"))!;
        Assert.Equal(["C song", "X song", "D song", "A song", "B song"], AutoplayTitles(seeded));
        var batch = await ReadV2Batch(client, "/allstarr/v1/tracks/seed/autoplay?limit=5&seed=s1,s2");
        Assert.Equal(200, batch["status"]!.GetValue<int>());
        Assert.Equal(AutoplayTitles(seeded), AutoplayTitles(batch["body"]!));
    }

    [Fact]
    public async Task ClientApiV2_AutoplayNeverReturnsExcludedSongsInAnySpellingOrOnLaterPages()
    {
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "a", "b", "c", "d", "e"] });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var exclude = "exclude=a&exclude=" + Uri.EscapeDataString(V2Ids.TrackSource("c")) + ",e";

        var first = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=1&" + exclude))!;
        Assert.Equal(["B song"], AutoplayTitles(first));
        var second = JsonNode.Parse(await client.GetStringAsync($"/allstarr/v1/tracks/seed/autoplay?limit=5&{exclude}&cursor={first["next"]!.GetValue<string>()}"))!;
        Assert.Equal(["D song"], AutoplayTitles(second));
    }

    [Theory]
    [InlineData("seed=a&seed=b&seed=c&seed=d")]
    [InlineData("seed=a,b,c,d")]
    [InlineData("seed=")]
    [InlineData("exclude=a,,b")]
    [InlineData("exclude=not%2Fa%2Fsong")]
    [InlineData("many")]
    public async Task ClientApiV2_AutoplayRejectsTooManyOrMalformedSeedsAndExclusions(string query)
    {
        if (query == "many") query = "exclude=" + string.Join(',', Enumerable.Range(0, V2AutoplayReader.MaximumExcluded + 1).Select(index => "song" + index));
        using var factory = ClientDetailsFactory(_ => Json(200, """{"Id":"listener"}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var response = await client.GetAsync("/allstarr/v1/tracks/seed/autoplay?" + query);
        await AssertClientApiError(response, 400, "invalid_request");
    }

    [Fact]
    public async Task ClientApiV2_AutoplayWithSeedsAndExclusionsStillHonoursCleanOnly()
    {
        using var factory = AutoplayLibraryFactory([], cleanOnly: true);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var page = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?seed=artist&exclude=album"))!;
        Assert.Equal(["mix", "similar"], AutoplayTitles(page));
        Assert.All(page["tracks"]!.AsArray(), track => Assert.False(track!["explicit"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task ClientApiV2_AutoplayRanksTheLibraryMixByTasteAndLeavesOutNeverPlayArtists()
    {
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "a", "b", "c", "d"] });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var user = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var taste = factory.Services.GetRequiredService<TasteService>();
        await taste.PutNudgeAsync(user, new("artist", "B artist", "never"));
        await taste.PutNudgeAsync(user, new("artist", "D artist", "more"));

        var page = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/tracks/seed/autoplay?limit=10"))!;
        Assert.Equal(["D song", "A song", "C song"], AutoplayTitles(page));
    }

    private static Song AutoplaySeedSong(string id, string title, string artist, string isrc) => new()
    {
        Id = "ext-deezer-song-" + id,
        ExternalId = id,
        ExternalProvider = "deezer",
        Title = title,
        Artist = artist,
        Artists = [artist],
        Isrc = isrc,
        Duration = 200,
        ExplicitContentLyrics = 0
    };

    private static Mock<IProtocolProviderGateway> AutoplaySeedGateway(IReadOnlyList<Song> songs)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns(["deezer"]);
        gateway.Setup(value => value.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => songs.FirstOrDefault(song => song.ExternalId == id));
        gateway.Setup(value => value.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => songs.FirstOrDefault(song => song.ExternalId == id));
        gateway.Setup(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        return gateway;
    }

    // The stored service metadata a track read shows for a service song.
    private static async Task StoreAutoplaySongAsync(ProtocolFactory factory, Song song)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var snapshot = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash(song.ExternalId!));
        snapshot.Id = Guid.NewGuid();
        snapshot.SnapshotVersion++;
        snapshot.PayloadJson = JsonSerializer.Serialize(song);
        snapshot.PayloadSha256 = CanonicalCatalogKeys.Hash(snapshot.PayloadJson);
        db.ExternalMetadataSnapshots.Add(snapshot);
        await db.SaveChangesAsync();
    }

    private static async Task SeedAutoplayLibraryAsync(ProtocolFactory factory, params (string Id, string? Isrc, Guid? Recording, string ProviderIds)[] songs)
    {
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        foreach (var song in songs)
            db.LibraryTracks.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendLibraryId = "library-open",
                BackendItemId = song.Id,
                CanonicalRecordingId = song.Recording,
                Title = AutoplaySeedName(song.Id) + " song",
                Artist = AutoplaySeedName(song.Id) + " artist",
                Isrc = song.Isrc,
                ProviderIdsJson = song.ProviderIds,
                IndexedAt = DateTimeOffset.UtcNow,
                SourceModifiedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
        await db.SaveChangesAsync();
    }

    private static string AutoplaySeedName(string id) => id switch
    {
        "seed" => "Seed",
        "owned1" => "Owned",
        "mixA" => "Mix",
        _ => id.ToUpperInvariant()
    };

    // Library songs named after their ids ("a" is "A song" by "A artist"); each id's InstantMix is given, Similar is empty
    // unless given.
    private static ProtocolFactory AutoplaySeedLibraryFactory(Dictionary<string, string[]> mixes, Action<IServiceCollection>? configure = null, Action? onMix = null,
        string[]? similar = null)
    {
        object Item(string id) => new
        {
            Id = id,
            Type = "Audio",
            Name = id == "owned1" ? "Owned Song" : id == "mixA" ? "Mix Song" : id == "seed" ? "Seed Song" : AutoplaySeedName(id) + " song",
            Artists = new[] { id == "owned1" ? "Other Artist" : AutoplaySeedName(id) + " artist" },
            ArtistItems = new[] { new { Id = "artist-" + id, Name = id == "owned1" ? "Other Artist" : AutoplaySeedName(id) + " artist" } },
            OfficialRating = "Clean"
        };
        return ClientDetailsFactory(request =>
        {
            var uri = request.RequestUri!;
            if (BackendRoute(uri) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (BackendRoute(uri) == "/UserViews")
                return Json(200, """{"Items":[{"Id":"library-open","Name":"Music","Type":"CollectionFolder","CollectionType":"music"}]}""");
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query.TryGetValue("ids", out var ids))
                return Json(200, JsonSerializer.Serialize(new { Items = ids.ToString().Split(',').Select(Item).ToArray() }));
            var segments = BackendRoute(uri).Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments is ["Users", "listener", "Items", var single]) return Json(200, JsonSerializer.Serialize(Item(single)));
            if (segments is ["Items", _, "InstantMix"]) onMix?.Invoke();
            if (segments is ["Items", var seed, "InstantMix"])
                return Json(200, JsonSerializer.Serialize(new { Items = (mixes.GetValueOrDefault(seed) ?? []).Select(Item).ToArray() }));
            if (segments is ["Items", _, "Similar"] && similar != null)
                return Json(200, JsonSerializer.Serialize(new { Items = similar.Select(Item).ToArray() }));
            if (segments is ["Items", _, "Similar"] || query.ContainsKey("artistIds") || query.ContainsKey("parentId"))
                return Json(200, """{"Items":[]}""");
            return Json(404, "{}");
        }, configure);
    }
}
