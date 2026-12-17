using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApi;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task Jellyfin_SimilarBatchesRankedAlbumsAndPreservesNativeFieldsAndProviderOrder()
    {
        var reads = new SimilarLibraryReads();
        var gateway = SimilarPerformanceGateway();
        using var factory = SimilarPerformanceFactory(reads, gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var response = await client.GetAsync("/Items/native-seed/Similar?Limit=3&Fields=Genres,Overview,PrimaryImageAspectRatio,ProductionYear,ChildCount");
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "quartz-best", "velvet-best", "ext-deezer-album-cedar-new" }, items.Select(item => item.GetProperty("Id").GetString()));
        Assert.Equal("deezer", body.RootElement.GetProperty("AllstarrBasedOn").GetString());
        Assert.Equal("native-overview", items[0].GetProperty("Overview").GetString());
        Assert.Equal("native-art", items[0].GetProperty("ImageTags").GetProperty("Primary").GetString());
        Assert.Equal("backdrop-art", items[0].GetProperty("BackdropImageTags")[0].GetString());
        Assert.Equal(1.25, items[0].GetProperty("PrimaryImageAspectRatio").GetDouble());
        Assert.Equal("Rock", items[0].GetProperty("Genres")[0].GetString());
        Assert.Equal(2010, items[0].GetProperty("ProductionYear").GetInt32());
        Assert.Equal(9, items[0].GetProperty("ChildCount").GetInt32());
        Assert.Equal(19, items[0].GetProperty("UserData").GetProperty("PlayCount").GetInt32());
        Assert.Equal("library", items[0].GetProperty("AllstarrSource").GetString());
        Assert.Equal("jellyfin", items[0].GetProperty("AllstarrProvider").GetProperty("id").GetString());
        Assert.Equal("Newest full album [A]", items[2].GetProperty("Name").GetString());
        // Jellyfin 12 marks the Artists routes obsolete; the album listing's credits name the library's album artists.
        Assert.DoesNotContain(reads.Requests, uri => uri.AbsolutePath.StartsWith("/Artists", StringComparison.OrdinalIgnoreCase));
        var library = reads.Requests.Where(uri => BackendRoute(uri) is "/Users/listener/Items").ToArray();
        Assert.Single(library);
        var bulk = Assert.Single(library, uri => QueryHelpers.ParseQuery(uri.Query).ContainsKey("includeItemTypes"));
        Assert.Equal("PlayCount,CommunityRating,ProductionYear", QueryHelpers.ParseQuery(bulk.Query)["sortBy"].ToString());
        Assert.Equal("Descending", QueryHelpers.ParseQuery(bulk.Query)["sortOrder"].ToString());
        Assert.DoesNotContain(library, uri => QueryHelpers.ParseQuery(uri.Query).ContainsKey("albumArtistIds"));
        Assert.DoesNotContain(library, uri => QueryHelpers.ParseQuery(uri.Query).ContainsKey("Ids"));
        gateway.Verify(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "quartz", It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Jellyfin_SimilarOverlapsSourcesAndLibraryAndReusesOnlyMatchingFreshResults()
    {
        var reads = new SimilarLibraryReads { Delay = 25 };
        var gateway = SimilarPerformanceGateway();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceCalls = 0;
        // Each side waits for the other, so the first request completes only when the source lookup and the library
        // read really overlap; done one after the other, one of them gives up after ten seconds. No timing guess.
        reads.BulkStarted = started;
        reads.BulkMayFinish = sourceAsked.Task;
        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed", It.IsAny<int>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref sourceCalls) == 1)
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.False(reads.BulkFinished);
                    sourceAsked.TrySetResult();
                }
                await Task.Delay(30);
                return SimilarPerformanceArtists();
            });
        var clock = new SimilarClock();
        using var factory = SimilarPerformanceFactory(reads, gateway, services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        const string path = "/Items/ext-deezer-album-performance-seed/Similar?Limit=3";
        using var first = await client.GetAsync(path);
        first.EnsureSuccessStatusCode();
        var expected = await first.Content.ReadAsStringAsync();
        Assert.Contains("AllstarrBasedOn", expected);
        var calls = reads.Requests.Count;
        using var cached = await client.GetAsync(path);
        cached.EnsureSuccessStatusCode();
        Assert.Equal(expected, await cached.Content.ReadAsStringAsync());
        Assert.Equal(calls, reads.Requests.Count);
        gateway.Verify(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed", It.IsAny<int>()), Times.Once);

        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed", It.IsAny<int>()))
            .ReturnsAsync(SimilarPerformanceArtists());
        using var fields = await client.GetAsync(path + "&Fields=Genres");
        fields.EnsureSuccessStatusCode();
        Assert.True(reads.Requests.Count > calls);
        calls = reads.Requests.Count;
        reads.VisibleLibraries = ["other-music"];
        using var visibility = await client.GetAsync(path);
        visibility.EnsureSuccessStatusCode();
        Assert.True(reads.Requests.Count > calls);
        calls = reads.Requests.Count;
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.LibraryTracks.Add(new() { Id = Guid.NewGuid(), OwnerUserId = owner, Protocol = "jellyfin", BackendInstanceId = "primary", BackendItemId = "similar-added" });
            await db.SaveChangesAsync();
        }
        using var libraryChanged = await client.GetAsync(path);
        libraryChanged.EnsureSuccessStatusCode();
        Assert.True(reads.Requests.Count > calls);
        calls = reads.Requests.Count;
        var other = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "other")))!.UserId;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = other,
                ProviderId = "allstarr",
                ResourceKind = "library-artist-fix",
                ExternalIdHash = CanonicalCatalogKeys.Hash("similar-household-fix"),
                PayloadSha256 = CanonicalCatalogKeys.Hash("[]"),
                SnapshotVersion = 1,
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendPrincipalId = "other",
                PayloadJson = "[]",
                RetrievedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        using var householdChanged = await client.GetAsync(path);
        householdChanged.EnsureSuccessStatusCode();
        Assert.True(reads.Requests.Count > calls);
        calls = reads.Requests.Count;
        clock.Now = clock.Now.AddMinutes(3);
        using var expired = await client.GetAsync(path);
        expired.EnsureSuccessStatusCode();
        Assert.True(reads.Requests.Count > calls);
    }

    [Fact]
    public async Task Jellyfin_SimilarReportsSyntheticBeforeAndAfterRequestTiming()
    {
        RequestTiming.Result before;
        JsonElement[] previous;
        using (var timing = RequestTiming.Begin())
        using (var handler = new RequestTimingHandler(true) { InnerHandler = new SimilarLibraryReads { Delay = 15 } })
        using (var backend = new HttpClient(handler) { BaseAddress = new Uri("http://backend") })
        {
            previous = await PreviousSimilarNativePicksAsync(backend);
            before = timing.Snapshot("similar-synthetic-before");
        }
        var reads = new SimilarLibraryReads { Delay = 15 };
        using var factory = SimilarPerformanceFactory(reads, SimilarPerformanceGateway());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        using var cold = await client.GetAsync("/Items/native-seed/Similar?Limit=3");
        cold.EnsureSuccessStatusCode();
        using var warm = await client.GetAsync("/Items/native-seed/Similar?Limit=3");
        warm.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await cold.Content.ReadAsStringAsync());
        var native = body.RootElement.GetProperty("Items").EnumerateArray()
            .Where(item => item.GetProperty("AllstarrSource").GetString() == "library").Select(item =>
            {
                var row = JsonNode.Parse(item.GetRawText())!.AsObject();
                row.Remove("AllstarrSource");
                row.Remove("AllstarrProvider");
                return JsonSerializer.SerializeToElement(row);
            }).ToArray();
        Assert.Equal(previous.Select(item => item.GetRawText()), native.Select(item => item.GetRawText()));
        _lyricsSearchOutput.WriteLine("Synthetic old lookup loop: same seed and related artists, 15 ms per backend call, concurrency 4; " + before.Header);
        _lyricsSearchOutput.WriteLine("Synthetic optimized cold: " + Assert.Single(cold.Headers.GetValues("Server-Timing")));
        _lyricsSearchOutput.WriteLine("Synthetic optimized warm: " + Assert.Single(warm.Headers.GetValues("Server-Timing")));
        foreach (var concurrent in await ReadConcurrentTimingAsync(client, "/Items/native-seed/Similar?Limit=3"))
            Assert.Equal(await cold.Content.ReadAsByteArrayAsync(), concurrent);
        Assert.Equal(7, before.JellyfinCalls);
        Assert.InRange(reads.Requests.Count(uri => BackendRoute(uri) is "/Users/listener/Items" or "/Artists/AlbumArtists"), 1, 2);
        Assert.Equal(await cold.Content.ReadAsStringAsync(), await warm.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jellyfin_SimilarDoesNotRepeatLookupsForAnArtistWithoutLibraryAlbums(bool emptyAlbums)
    {
        RequestTiming.Result before;
        JsonElement[] previous;
        using (var timing = RequestTiming.Begin())
        using (var handler = new RequestTimingHandler(true)
        { InnerHandler = new SimilarLibraryReads { Delay = 15, ArtistWithoutAlbums = true, EmptyAlbums = emptyAlbums } })
        using (var backend = new HttpClient(handler) { BaseAddress = new Uri("http://backend") })
        {
            previous = await PreviousSimilarNativePicksAsync(backend, readNativeSeed: false);
            before = timing.Snapshot("similar-no-album-before");
        }
        var reads = new SimilarLibraryReads { Delay = 15, ArtistWithoutAlbums = true, EmptyAlbums = emptyAlbums };
        var gateway = SimilarPerformanceGateway();
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "velvet", It.IsAny<int>()))
            .ReturnsAsync([new() { Id = "ext-deezer-album-velvet-remote", Title = "Velvet remote", Artist = "Velvet" }]);
        using var factory = SimilarPerformanceFactory(reads, gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        const string path = "/Items/ext-deezer-album-performance-seed/Similar?Limit=3";
        using var cold = await client.GetAsync(path);
        cold.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await cold.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(emptyAlbums
            ? new[] { "ext-deezer-album-quartz-remote", "ext-deezer-album-velvet-remote", "ext-deezer-album-cedar-new" }
            : new[] { "quartz-best", "velvet-best", "ext-deezer-album-cedar-new" },
            items.Select(item => item.GetProperty("Id").GetString()));
        var native = items.Where(item => item.GetProperty("AllstarrSource").GetString() == "library").Select(item =>
        {
            var row = JsonNode.Parse(item.GetRawText())!.AsObject();
            row.Remove("AllstarrSource");
            row.Remove("AllstarrProvider");
            return JsonSerializer.SerializeToElement(row);
        }).ToArray();
        Assert.Equal(previous.Select(item => item.GetRawText()), native.Select(item => item.GetRawText()));
        Assert.Equal("Newest full album [A]", items[^1].GetProperty("Name").GetString());
        Assert.Equal("deezer", items[^1].GetProperty("AllstarrSource").GetString());
        Assert.Equal("deezer", items[^1].GetProperty("AllstarrProvider").GetProperty("id").GetString());
        var libraryCalls = reads.Requests.Where(uri => BackendRoute(uri) is "/Users/listener/Items" or "/Artists/AlbumArtists").ToArray();
        var calls = reads.Requests.Count;
        using var warm = await client.GetAsync(path);
        warm.EnsureSuccessStatusCode();
        Assert.Equal(await cold.Content.ReadAsByteArrayAsync(), await warm.Content.ReadAsByteArrayAsync());
        _lyricsSearchOutput.WriteLine($"Synthetic no-album lookup loop (empty albums: {emptyAlbums}), 15 ms per backend call, concurrency 4: " + before.Header);
        _lyricsSearchOutput.WriteLine("Synthetic no-album optimized cold: " + Assert.Single(cold.Headers.GetValues("Server-Timing")));
        _lyricsSearchOutput.WriteLine("Synthetic no-album optimized warm: " + Assert.Single(warm.Headers.GetValues("Server-Timing")));
        // Only the album listing: its album credits are the library's album artists, and none of them is Cedar.
        var listing = Assert.Single(libraryCalls);
        Assert.Equal("MusicAlbum", QueryHelpers.ParseQuery(listing.Query)["includeItemTypes"].ToString());
        Assert.DoesNotContain(libraryCalls, uri => QueryHelpers.ParseQuery(uri.Query).ContainsKey("searchTerm"));
        Assert.DoesNotContain(libraryCalls, uri => QueryHelpers.ParseQuery(uri.Query).ContainsKey("albumArtistIds"));
        Assert.Equal(7, before.JellyfinCalls);
        Assert.Equal(1, reads.Requests.Count(uri => BackendRoute(uri) != "/Users/Me"));
        Assert.Equal(calls, reads.Requests.Count);
        gateway.Verify(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "cedar", It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task Jellyfin_SimilarCachesSuccessfulArtistFallbackWhenBulkCreditsAreMissing()
    {
        var reads = new SimilarLibraryReads { Delay = 15, MissingCredits = true, ArtistWithoutAlbums = true };
        var gateway = SimilarPerformanceGateway();
        using var factory = SimilarPerformanceFactory(reads, gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        const string path = "/Items/ext-deezer-album-performance-seed/Similar?Limit=3";
        using var cold = await client.GetAsync(path);
        cold.EnsureSuccessStatusCode();
        var expected = await cold.Content.ReadAsStringAsync();
        var calls = reads.Requests.Count;
        var coldLibraryCalls = reads.Requests.Count(uri => BackendRoute(uri) != "/Users/Me");
        var providerCalls = SimilarUpstreamProviderCalls(gateway);
        using var warm = await client.GetAsync(path);
        warm.EnsureSuccessStatusCode();
        var timing = Assert.Single(warm.Headers.GetValues("Server-Timing"));
        var warmCalls = reads.Requests.Count - calls;
        var warmProviderCalls = SimilarUpstreamProviderCalls(gateway) - providerCalls;
        Assert.Equal(expected, await warm.Content.ReadAsStringAsync());
        _lyricsSearchOutput.WriteLine("Synthetic missing-credit cold, 15 ms per backend call, concurrency 4: " + Assert.Single(cold.Headers.GetValues("Server-Timing")));
        _lyricsSearchOutput.WriteLine($"Synthetic missing-credit warm, backend calls {warmCalls}, provider calls {warmProviderCalls}: " + timing);
        using var body = JsonDocument.Parse(expected);
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "quartz-best", "velvet-best", "ext-deezer-album-cedar-new" }, items.Select(item => item.GetProperty("Id").GetString()));
        Assert.Equal("native-overview", items[0].GetProperty("Overview").GetString());
        Assert.Equal("native-art", items[0].GetProperty("ImageTags").GetProperty("Primary").GetString());
        // The album listing, then a search and an album lookup for each of the three artists it could not settle.
        Assert.Equal(7, coldLibraryCalls);
        Assert.True(warmCalls == 0 && warmProviderCalls == 0,
            $"Expected no warm upstream calls; backend calls {warmCalls}, provider calls {warmProviderCalls}. {timing}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jellyfin_SimilarRetriesFailedArtistFallbackAndRecoversTheLibraryAlbum(bool albumLookup)
    {
        var reads = new SimilarLibraryReads
        {
            MissingCredits = true,
            ArtistWithoutAlbums = true,
            ArtistLookupUnavailable = !albumLookup,
            AlbumLookupUnavailable = albumLookup
        };
        var gateway = SimilarPerformanceGateway();
        using var factory = SimilarPerformanceFactory(reads, gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        const string path = "/Items/ext-deezer-album-performance-seed/Similar?Limit=3";
        using var failed = await client.GetAsync(path);
        failed.EnsureSuccessStatusCode();
        using var first = JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "ext-deezer-album-quartz-remote", "velvet-best", "ext-deezer-album-cedar-new" },
            first.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()));
        reads.ArtistLookupUnavailable = reads.AlbumLookupUnavailable = false;
        using var recovered = await client.GetAsync(path);
        recovered.EnsureSuccessStatusCode();
        var expected = await recovered.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(expected);
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "quartz-best", "velvet-best", "ext-deezer-album-cedar-new" }, items.Select(item => item.GetProperty("Id").GetString()));
        Assert.Equal("native-art", items[0].GetProperty("ImageTags").GetProperty("Primary").GetString());
        gateway.Verify(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed", It.IsAny<int>()), Times.Exactly(2));
        var calls = reads.Requests.Count;
        var providerCalls = SimilarUpstreamProviderCalls(gateway);
        using var warm = await client.GetAsync(path);
        warm.EnsureSuccessStatusCode();
        Assert.Equal(expected, await warm.Content.ReadAsStringAsync());
        var timing = Assert.Single(warm.Headers.GetValues("Server-Timing"));
        Assert.True(calls == reads.Requests.Count && providerCalls == SimilarUpstreamProviderCalls(gateway),
            $"Expected recovered response to be cached; backend calls {reads.Requests.Count - calls}, provider calls {SimilarUpstreamProviderCalls(gateway) - providerCalls}. {timing}");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Jellyfin_SimilarFallsBackWithoutCachingUnavailableBulkReads(bool albumsUnavailable, bool truncatedAlbums)
    {
        var reads = new SimilarLibraryReads
        {
            AlbumsUnavailable = albumsUnavailable,
            TruncatedAlbums = truncatedAlbums,
            ArtistWithoutAlbums = true
        };
        var gateway = SimilarPerformanceGateway();
        using var factory = SimilarPerformanceFactory(reads, gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        const string path = "/Items/ext-deezer-album-performance-seed/Similar?Limit=3";
        using var first = await client.GetAsync(path);
        first.EnsureSuccessStatusCode();
        var calls = reads.Requests.Count;
        using var again = await client.GetAsync(path);
        again.EnsureSuccessStatusCode();
        Assert.Equal(await first.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync());
        Assert.True(reads.Requests.Count > calls);
        using var body = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
        var ids = body.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()).ToArray();
        Assert.Equal(new[] { "quartz-best", "velvet-best", "ext-deezer-album-cedar-new" }, ids);
        Assert.Equal(2, reads.Requests.Count(uri => QueryHelpers.ParseQuery(uri.Query).TryGetValue("searchTerm", out var term) && term.ToString() == "Cedar"));
        Assert.Equal(2, reads.Requests.Count(uri => QueryHelpers.ParseQuery(uri.Query).TryGetValue("albumArtistIds", out var id) && id.ToString() == "cedar-id"));
        gateway.Verify(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed", It.IsAny<int>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jellyfin_SimilarKeepsTheFirstExactArtistWithinTheOldSearchLimit(bool truncated)
    {
        var reads = new SimilarLibraryReads { Ambiguous = true, Truncated = truncated };
        JsonElement[] previous;
        using (var backend = new HttpClient(reads, disposeHandler: false) { BaseAddress = new Uri("http://backend") })
            previous = await PreviousSimilarNativePicksAsync(backend);
        reads.Requests.Clear();
        using var factory = SimilarPerformanceFactory(reads, SimilarPerformanceGateway());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        using var response = await client.GetAsync("/Items/native-seed/Similar?Limit=3");
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var native = body.RootElement.GetProperty("Items").EnumerateArray()
            .Where(item => item.GetProperty("AllstarrSource").GetString() == "library").ToArray();
        Assert.Equal(previous.Select(item => item.GetProperty("Id").GetString()), native.Select(item => item.GetProperty("Id").GetString()));
        Assert.DoesNotContain(native, item => item.GetProperty("Id").GetString() == "quartz-namesake");
        var lookup = Assert.Single(reads.Requests, uri => QueryHelpers.ParseQuery(uri.Query).TryGetValue("searchTerm", out var term) && term.ToString() == "Quartz");
        Assert.Equal("5", QueryHelpers.ParseQuery(lookup.Query)["limit"].ToString());
        Assert.Equal(!truncated, native.Any(item => item.GetProperty("Id").GetString() == "quartz-best"));
    }

    private static async Task<JsonElement[]> PreviousSimilarNativePicksAsync(HttpClient backend, bool readNativeSeed = true)
    {
        if (readNativeSeed)
        {
            using (RequestTiming.Current?.Stage("library"))
            using (var seed = await backend.GetAsync("/Users/listener/Items/native-seed")) seed.EnsureSuccessStatusCode();
        }
        using var slots = new SemaphoreSlim(4);
        var picks = await Task.WhenAll(SimilarPerformanceArtists().Select(async artist =>
        {
            await slots.WaitAsync();
            try
            {
                using var artists = await backend.GetAsync("/Artists/AlbumArtists?userId=listener&searchTerm=" + Uri.EscapeDataString(artist.Name) + "&limit=5&enableImages=false");
                using var found = JsonDocument.Parse(await artists.Content.ReadAsStringAsync());
                var match = found.RootElement.GetProperty("Items").EnumerateArray().FirstOrDefault(item =>
                    FuzzyMatcher.NormalizeForMatching(item.GetProperty("Name").GetString()!) == FuzzyMatcher.NormalizeForMatching(artist.Name));
                if (match.ValueKind != JsonValueKind.Object) return null;
                using var albums = await backend.GetAsync("/Users/listener/Items?includeItemTypes=MusicAlbum&recursive=true&albumArtistIds=" +
                    match.GetProperty("Id").GetString() + "&sortBy=PlayCount,CommunityRating,ProductionYear&sortOrder=Descending&limit=1&fields=ChildCount,ProductionYear,AlbumArtist&enableImages=true");
                using var rows = JsonDocument.Parse(await albums.Content.ReadAsStringAsync());
                return rows.RootElement.GetProperty("Items").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } album
                    ? album.GetProperty("Id").GetString() : null;
            }
            finally { slots.Release(); }
        }));
        var ids = picks.OfType<string>().ToArray();
        using var native = await backend.GetAsync("/Users/listener/Items?Ids=" + string.Join(',', ids) + "&Fields=PrimaryImageAspectRatio,ProductionYear,ChildCount");
        using var document = JsonDocument.Parse(await native.Content.ReadAsStringAsync());
        var rowsById = document.RootElement.GetProperty("Items").EnumerateArray().ToDictionary(item => item.GetProperty("Id").GetString()!);
        return ids.Select(id => rowsById[id].Clone()).ToArray();
    }

    private static List<Artist> SimilarPerformanceArtists() =>
    [
        new() { Name = "Quartz", ExternalProvider = "deezer", ExternalId = "quartz" },
        new() { Name = "Velvet", ExternalProvider = "deezer", ExternalId = "velvet" },
        new() { Name = "Cedar", ExternalProvider = "deezer", ExternalId = "cedar" }
    ];

    private static Mock<IProtocolProviderGateway> SimilarPerformanceGateway()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed"))
            .ReturnsAsync(new Album { Title = "Seed album", Artist = "Seed", ArtistId = "ext-deezer-artist-performance-seed" });
        gateway.Setup(service => service.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Seed Seed album", 0, 5, 0, "deezer"))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Albums = [new() { Title = "Seed album", Artist = "Seed", ArtistId = "ext-deezer-artist-performance-seed", ExternalProvider = "deezer" }] });
        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "performance-seed", It.IsAny<int>()))
            .ReturnsAsync(SimilarPerformanceArtists());
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "quartz", It.IsAny<int>()))
            .ReturnsAsync([new() { Id = "ext-deezer-album-quartz-remote", Title = "Quartz remote", Artist = "Quartz" }]);
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "cedar", It.IsAny<int>()))
            .ReturnsAsync([
                new() { Id = "ext-deezer-album-cedar-single", Title = "New single", Artist = "Cedar", ReleaseType = "single", ReleaseDate = "2026-11-01" },
                new() { Id = "ext-deezer-album-cedar-old", Title = "Older full album", Artist = "Cedar", ReleaseDate = "2019-01-01" },
                new() { Id = "ext-deezer-album-cedar-new", Title = "Newest full album", Artist = "Cedar", ReleaseDate = "2020-01-01" }
            ]);
        return gateway;
    }

    private static int SimilarUpstreamProviderCalls(Mock<IProtocolProviderGateway> gateway) =>
        gateway.Invocations.Count(call => call.Method.Name is nameof(IProtocolProviderGateway.GetAlbumAsync) or
            nameof(IProtocolProviderGateway.GetSimilarArtistsAsync) or nameof(IProtocolProviderGateway.GetArtistAlbumsAsync) or
            nameof(IProtocolProviderGateway.SearchAsync));

    private static ProtocolFactory SimilarPerformanceFactory(SimilarLibraryReads reads, Mock<IProtocolProviderGateway> gateway,
        Action<IServiceCollection>? configure = null) => ClientDetailsFactory(_ => Json(404, "{}"), services =>
    {
        services.RemoveAll<IProtocolProviderGateway>();
        services.AddSingleton(gateway.Object);
        services.RemoveAll<IHttpClientFactory>();
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new RequestTimingHandler(true) { InnerHandler = reads }));
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(service => service.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new BackendLibraryAccess(true, reads.VisibleLibraries));
        access.Setup(service => service.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendLibraryAccessContext.Unavailable);
        services.RemoveAll<IBackendLibraryAccessResolver>();
        services.AddSingleton(access.Object);
        configure?.Invoke(services);
    });

    private sealed class SimilarClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SimilarLibraryReads : HttpMessageHandler
    {
        public readonly ConcurrentBag<Uri> Requests = [];
        public int Delay;
        public bool Ambiguous;
        public bool Truncated;
        public bool AlbumsUnavailable;
        public bool ArtistWithoutAlbums;
        public bool EmptyAlbums;
        public bool MissingCredits;
        public bool TruncatedAlbums;
        public bool ArtistLookupUnavailable;
        public bool AlbumLookupUnavailable;
        public string[] VisibleLibraries = ["music"];
        public TaskCompletionSource? BulkStarted;
        public Task? BulkMayFinish;
        public bool BulkFinished;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            if (BackendRoute(uri) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            var query = QueryHelpers.ParseQuery(uri.Query);
            // Allstarr searches artists through Items; the old lookup loop measured above used Artists/AlbumArtists.
            var artistSearch = BackendRoute(uri) == "/Artists/AlbumArtists" ||
                BackendRoute(uri) == "/Users/listener/Items" && query.GetValueOrDefault("includeItemTypes").ToString() == "MusicArtist";
            var bulk = BackendRoute(uri) == "/Users/listener/Items" && query.ContainsKey("includeItemTypes") && !query.ContainsKey("albumArtistIds") && !artistSearch;
            if (bulk) BulkStarted?.TrySetResult();
            if (bulk && BulkMayFinish != null) await BulkMayFinish.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            if (Delay > 0) await Task.Delay(Delay, cancellationToken);
            if (bulk) BulkFinished = true;
            if (bulk && AlbumsUnavailable)
                return Json(503, "{}");
            if (ArtistLookupUnavailable && artistSearch && query.GetValueOrDefault("searchTerm").ToString() == "Quartz" ||
                AlbumLookupUnavailable && BackendRoute(uri) == "/Users/listener/Items" && query.GetValueOrDefault("albumArtistIds").ToString() == "quartz-id")
                return Json(503, "{}");
            const string rows = """{"Items":[{"Id":"velvet-best","Type":"MusicAlbum","Name":"Velvet favorite","AlbumArtist":"Velvet","AlbumArtists":[{"Id":"velvet-id","Name":"Velvet"}],"ProductionYear":1999},{"Id":"quartz-best","Type":"MusicAlbum","Name":"Quartz favorite","AlbumArtist":"Quartz","AlbumArtists":[{"Id":"quartz-id","Name":"Quartz"}],"ProductionYear":2010,"ChildCount":9,"Overview":"native-overview","Genres":["Rock"],"PrimaryImageAspectRatio":1.25,"ImageTags":{"Primary":"native-art"},"BackdropImageTags":["backdrop-art"],"UserData":{"PlayCount":19}},{"Id":"quartz-new","Type":"MusicAlbum","Name":"Quartz newest","AlbumArtist":"Quartz","AlbumArtists":[{"Id":"quartz-id","Name":"Quartz"}],"ProductionYear":2025},{"Id":"native-seed","Type":"MusicAlbum","Name":"Seed album","AlbumArtist":"Seed","AlbumArtists":[{"Id":"seed-id","Name":"Seed"}]}]}""";
            using var document = JsonDocument.Parse(rows);
            var albums = document.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.Clone()).ToList();
            if (EmptyAlbums) albums.Clear();
            if (MissingCredits && bulk)
            {
                for (var index = 0; index < albums.Count; index++)
                {
                    var row = JsonNode.Parse(albums[index].GetRawText())!.AsObject();
                    row.Remove("AlbumArtists");
                    albums[index] = JsonSerializer.SerializeToElement(row);
                }
            }
            if (Ambiguous)
                albums.Insert(0, JsonSerializer.SerializeToElement(new { Id = "quartz-namesake", Type = "MusicAlbum", Name = "Wrong namesake", AlbumArtist = "Quartz", AlbumArtists = new[] { new { Id = "quartz-other", Name = "Quartz" } } }));
            if (bulk) return Json(200, JsonSerializer.Serialize(new { Items = albums, TotalRecordCount = albums.Count + (TruncatedAlbums ? 1 : 0) }));
            if (artistSearch)
            {
                var artists = new List<object> { new { Id = "quartz-id", Name = "Quartz" }, new { Id = "velvet-id", Name = "Velvet" }, new { Id = "seed-id", Name = "Seed" } };
                if (ArtistWithoutAlbums) artists.Add(new { Id = "cedar-id", Name = "Cedar" });
                if (Ambiguous) artists.Insert(0, new { Id = "quartz-other", Name = "Quartz" });
                var term = query.GetValueOrDefault("searchTerm").ToString();
                if (term == "Quartz" && Ambiguous)
                    return Json(200, JsonSerializer.Serialize(new
                    {
                        Items = Enumerable.Range(0, Truncated ? 5 : 4)
                        .Select(number => (object)new { Id = "tribute-" + number, Name = "Quartz Tribute " + number })
                        .Concat(Truncated ? [] : new object[] { new { Id = "quartz-id", Name = "Quartz" } })
                    }));
                return Json(200, JsonSerializer.Serialize(new
                {
                    Items = term.Length == 0 ? artists : artists.Where(item =>
                    JsonSerializer.SerializeToElement(item).GetProperty("Name").GetString() == term).ToList()
                }));
            }
            if (BackendRoute(uri) == "/Users/listener/Items" && query.ContainsKey("albumArtistIds"))
                return Json(200, JsonSerializer.Serialize(new
                {
                    Items = albums.Where(item => item.GetProperty("AlbumArtists").EnumerateArray()
                    .Any(credit => credit.GetProperty("Id").GetString() == query["albumArtistIds"].ToString())).Take(1)
                }));
            if ((BackendRoute(uri) is "/Users/listener/Items" or "/Items") && query.ContainsKey("Ids"))
                return Json(200, JsonSerializer.Serialize(new { Items = albums.Where(item => query["Ids"].ToString().Split(',').Contains(item.GetProperty("Id").GetString())) }));
            if (BackendRoute(uri) == "/Users/listener/Items/native-seed")
                return Json(200, """{"Id":"native-seed","Type":"MusicAlbum","Name":"Seed album","AlbumArtist":"Seed"}""");
            return Json(200, """{"Items":[],"TotalRecordCount":0}""");
        }
    }
}
