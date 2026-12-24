using allstarr.Core.Capabilities;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task MetadataSearch_NeverWaitsForAManualOnlySource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var automatic = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var manual = DelayedSearchProvider("artistgrid", clock, TimeSpan.FromSeconds(8));
        var gateway = UseModeGateway(clock, ["artistgrid"], automatic.Object, manual.Object);

        // Once the automatic source has answered, the manual-only one gets a moment, not the first window or its own 8 s.
        var search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(100));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var result = await search.WaitAsync(guard.Token);

        Assert.Equal(["deezer"], SearchProviders(result));
    }

    [Fact]
    public async Task MetadataSearch_KeepsAManualOnlySourceThatAnsweredInTime()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var gateway = UseModeGateway(clock, ["artistgrid"], DelayedSearchProvider("deezer", clock, TimeSpan.FromSeconds(1)).Object,
            DelayedSearchProvider("artistgrid", clock, TimeSpan.Zero).Object);

        var search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await search.WaitAsync(guard.Token);

        Assert.Equal(["artistgrid", "deezer"], SearchProviders(result).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(ProviderUseMode.ManualOnly, "deezer", "artistgrid")]
    [InlineData(ProviderUseMode.Automatic, "artistgrid", "deezer")]
    public async Task MetadataSearch_ListsASourceThatPlaysByItselfBeforeAnEquallyGoodManualOnlyOne(ProviderUseMode mode, string first, string second)
    {
        var (gateway, _) = SearchRankingGateway("artistgrid,deezer", "artistgrid,deezer",
            DelayedSearchProvider("artistgrid", TimeProvider.System, TimeSpan.Zero).Object,
            DelayedSearchProvider("deezer", TimeProvider.System, TimeSpan.Zero).Object);

        var result = await gateway.SearchAsync(DisplayPolicyContext(ProtocolKind.Jellyfin, "artistgrid", mode), "Track", 10, 0, 0);

        Assert.Equal([first, second], SearchProviders(result));
    }

    [Fact]
    public async Task AppSearch_AnswersWhenItsWaitEndsAndLateSourcesFillTheNextSearch()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cache = new TestMemoryApplicationCache();
        var fast = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var slow = DelayedSearchProvider("qobuz", clock, TimeSpan.FromSeconds(2));
        var gateway = BudgetGateway(clock, cache, fast.Object, slow.Object);
        // The library fills the page, so the app's wait (none here) starts once it has answered.
        var library = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = Context();

        Task<SearchResult> search;
        using (ProtocolProviderGateway.AnswerAppBy(AppSearchAnswer.Start(library.Task, TimeSpan.Zero, clock, guard.Token)))
            search = gateway.SearchAsync(context, "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50, guard.Token);
        Assert.False(search.IsCompleted);
        library.TrySetResult(true);
        Assert.Equal(["deezer"], SearchProviders(await search.WaitAsync(guard.Token)));

        // The slow source kept going and filled the cache, so the same search has it at once.
        clock.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => cache.GetKeysByPattern("search:v3:qobuz:*").Any(), guard.Token);
        // Its library is still searching, so the answer comes from the cache rather than the wait ending.
        var stillSearching = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ProtocolProviderGateway.AnswerAppBy(AppSearchAnswer.Start(stillSearching.Task, TimeSpan.Zero, clock, guard.Token)))
            search = gateway.SearchAsync(context, "Track", 10, 0, 0);
        Assert.Equal(["deezer", "qobuz"], SearchProviders(await search.WaitAsync(guard.Token)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AppSearch_FirstSearchWithNothingInTheLibraryWaitsForAColdServiceWithResults()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cold = DelayedSearchProvider("deezer", clock, TimeSpan.FromMilliseconds(800));
        var manual = DelayedSearchProvider("artistgrid", clock, TimeSpan.FromSeconds(8));
        var gateway = UseModeGateway(clock, ["artistgrid"], cold.Object, manual.Object);
        var app = AppSearchAnswer.Start(Task.FromResult(false), TimeSpan.FromMilliseconds(300), clock, guard.Token);

        Task<SearchResult> search;
        using (ProtocolProviderGateway.AnswerAppBy(app))
            search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(800));
        // The library had nothing and no service has answered, so the app's 300 ms wait doesn't answer the search.
        for (var step = 0; step < 7; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(20, guard.Token);
        }
        await Task.Delay(50, guard.Token);
        Assert.False(search.IsCompleted);

        // The cold service answers at 800 ms; the search goes out with it a short while later, well inside the cold limit,
        // and the manual-only source with its 8 s never holds it.
        for (var step = 0; step < 12 && !search.IsCompleted; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(20, guard.Token);
        }
        var result = await search.WaitAsync(guard.Token);
        Assert.Equal(["deezer"], SearchProviders(result));
    }

    // The first service to answer had something else: the search answered with that alone, and the song that was typed,
    // which the next service had a moment later, only showed when the listener searched again.
    [Theory]
    [InlineData("Another Song", 500, true)]
    [InlineData("Track", 300, false)]
    public async Task AppSearch_WaitsALittleLongerWhenWhatHasArrivedIsNotWhatWasTyped(string firstHas, int answersAfterMs, bool withTheSecond)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var gateway = UseModeGateway(clock, [], DelayedSearchProvider("deezer", clock, TimeSpan.Zero, firstHas).Object,
            DelayedSearchProvider("qobuz", clock, TimeSpan.FromMilliseconds(500)).Object,
            DelayedSearchProvider("tidal", clock, TimeSpan.FromSeconds(8)).Object);

        Task<SearchResult> search;
        using (ProtocolProviderGateway.AnswerAppBy(AppSearchAnswer.Start(Task.FromResult(false), TimeSpan.FromMilliseconds(300), clock, guard.Token)))
            search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(300));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8));
        var waited = 0;
        while (!search.IsCompleted && waited < 3000)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            waited += 100;
            await Task.Delay(30, guard.Token);
        }

        var result = await search.WaitAsync(guard.Token);
        Assert.Equal(withTheSecond, SearchProviders(result).Contains("qobuz"));
        Assert.InRange(waited, answersAfterMs, answersAfterMs + 200);
    }

    // A mix looks up its suggestions by name. Each lookup waited up to 1.2 seconds for slow services when another already
    // had the song, so a mix ran out of time after a few of them.
    [Fact]
    public async Task MixLookup_GoesOnSoonAfterAServiceHasTheSong()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var services = UseModeGateway(clock, [], DelayedSearchProvider("deezer", clock, TimeSpan.Zero, "Suggested").Object,
            DelayedSearchProvider("tidal", clock, TimeSpan.FromSeconds(8)).Object);
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ReturnsAsync(new Song { Id = "ext-deezer-song-seed", ExternalProvider = "deezer", ExternalId = "seed", Title = "Seed", Artist = "Artist" });
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>())).ReturnsAsync([]);
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Suggested", 3, 0, 0, null))
            .Returns((ProtocolExecutionContext context, string query, int songs, int albums, int artists, string? _) =>
                services.SearchAsync(context, query, songs, albums, artists));
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Missing", 3, 0, 0, null)).ReturnsAsync(new SearchResult());
        using var mixes = new MusicMixService(gateway.Object, MusicRadioTests.Suggestions(), timeProvider: clock);

        var mix = mixes.RadioAsync(MusicObservationsTests.Context(), "deezer", "song", "seed", "ext-deezer-song-seed", 50,
            Mock.Of<INativeMusicSearch<string>>(MockBehavior.Strict));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8));
        var waited = 0;
        while (!mix.IsCompleted && waited < 3000)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            waited += 100;
            await Task.Delay(30, guard.Token);
        }

        Assert.Equal(["Seed", "Suggested"], (await mix.WaitAsync(guard.Token)).Select(row => row.Song!.Title));
        Assert.InRange(waited, 300, 600);
    }

    [Fact]
    public async Task MetadataSearch_SameAnswersGiveTheSameRowsWhicheverSourceAnsweredFirst()
    {
        var orders = new List<string[]>();
        foreach (var firstToAnswer in new[] { "deezer", "qobuz" })
        {
            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var releases = new Dictionary<string, TaskCompletionSource>
            {
                ["deezer"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
                ["qobuz"] = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            var providers = releases.Keys.Select(id => SameRecordingProvider(id, releases[id].Task)).ToArray();
            var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), providers.Select(item => item.Object).ToArray());
            var search = gateway.SearchAsync(Context(), "Get Lucky", 10, 0, 0);
            releases[firstToAnswer].TrySetResult();
            await Task.Delay(50, guard.Token);
            releases[firstToAnswer == "deezer" ? "qobuz" : "deezer"].TrySetResult();
            var result = await search.WaitAsync(guard.Token);
            orders.Add(result.Songs.Select(song => $"{song.ExternalProvider}:{song.ExternalId}").ToArray());
        }

        Assert.Equal(orders[0], orders[1]);
        // One row for the recording both services have, led by the source listed first, then each service's own song.
        Assert.Equal(3, orders[0].Length);
    }

    private static Mock<IProviderMetadataCapability> SameRecordingProvider(string id, Task answered)
    {
        var provider = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        provider.SetupGet(item => item.ProviderId).Returns(id);
        provider.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(async () =>
            {
                await answered;
                return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(id,
                [
                    new ProviderTrackMetadata(new(id, ProviderResourceKind.Track, "shared"), "Get Lucky", [new("Daft Punk")],
                        albumTitle: "Random Access Memories", duration: TimeSpan.FromSeconds(369), isrc: "USQX91300108"),
                    new ProviderTrackMetadata(new(id, ProviderResourceKind.Track, "own"), "Get Lucky (Radio Edit)", [new("Daft Punk")],
                        albumTitle: id + " single", duration: TimeSpan.FromSeconds(248))
                ]));
            });
        return provider;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition()) await Task.Delay(10, cancellationToken);
    }

    private static ProtocolProviderGateway UseModeGateway(ManualTimeProvider clock, IReadOnlyList<string> manualOnly,
        params IProviderMetadataCapability[] capabilities)
    {
        var registry = new ProviderRegistry(MetadataRegistry(capabilities).Providers.Select(provider => new ProviderRegistration(
            manualOnly.Contains(provider.Id) ? provider with { DefaultUseMode = ProviderUseMode.ManualOnly } : provider,
            [capabilities.Single(item => item.ProviderId == provider.Id),
                Mock.Of<IProviderStreamingCapability>(item => item.ProviderId == provider.Id && item.Capability == ProviderCapabilityKind.Streaming)])));
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, capabilities));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry,
                capabilities.Select(item => registry.GetRequiredCapability<IProviderStreamingCapability>(item.ProviderId,
                    ProviderCapabilityKind.Streaming)).ToArray()));
        return new(router.Object, registry, new HttpClientFactory(), applicationCache: new TestMemoryApplicationCache(),
            timeProvider: clock);
    }
}
