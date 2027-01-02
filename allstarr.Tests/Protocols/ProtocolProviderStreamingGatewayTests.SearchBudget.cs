using System.Collections.Concurrent;
using allstarr.Core.Caching;
using System.Threading.Channels;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Search;
using allstarr.Models.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task InteractiveSearchDoesNotJoinThrottledHistoryWork()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
            [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])]));
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() =>
            {
                if (allstarr.Core.ListeningHistory.HistoryRequestBudget.Current == null) return Task.FromResult(answer);
                entered.TrySetResult();
                return release.Task;
            });
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();
        Task<ProviderOutcome<IReadOnlyList<allstarr.Models.Domain.Song>>> history;
        using (new allstarr.Core.ListeningHistory.HistoryRequestBudget())
            history = gateway.SearchAutomaticProviderSongsAsync(context, "deezer", "Track Artist", 15);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var interactive = await gateway.SearchAutomaticProviderSongsAsync(context, "deezer", "Track Artist", 15)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(interactive.IsSuccess);
            Assert.Single(interactive.RequireValue());
        }
        finally { release.TrySetResult(answer); await history; }
    }

    [Fact]
    public async Task YieldedHistorySearchDoesNotPutInteractiveProviderIntoCooldown()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.Canceled)));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();
        for (var index = 0; index < 3; index++)
        {
            using var budget = new allstarr.Core.ListeningHistory.HistoryRequestBudget();
            Assert.False((await gateway.SearchAutomaticProviderSongsAsync(context, "deezer", "Track Artist", 15)).IsSuccess);
        }
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        Assert.True((await gateway.SearchAutomaticProviderSongsAsync(context, "deezer", "Track Artist", 15)).IsSuccess);
    }

    [Theory]
    [InlineData("songs", null)]
    [InlineData("albums", null)]
    [InlineData("artists", null)]
    [InlineData("songs", ProtocolKind.Jellyfin)]
    [InlineData("albums", ProtocolKind.Jellyfin)]
    [InlineData("artists", ProtocolKind.Jellyfin)]
    [InlineData("songs", ProtocolKind.Subsonic)]
    [InlineData("albums", ProtocolKind.Subsonic)]
    [InlineData("artists", ProtocolKind.Subsonic)]
    public async Task MetadataSearch_ReturnsWithinBudgetAndCachesLateResults(string kind, ProtocolKind? protocol)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cache = new TestMemoryApplicationCache();
        var writes = Channel.CreateUnbounded<string>();
        var observedCache = new Mock<IApplicationCache>();
        observedCache.SetupGet(item => item.IsEnabled).Returns(true);
        observedCache.Setup(item => item.GetStringAsync(It.IsAny<string>()))
            .Returns((string key) => cache.GetStringAsync(key));
        observedCache.Setup(item => item.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>()))
            .Returns(async (string key, string result, TimeSpan? ttl) =>
            {
                var saved = await cache.SetStringAsync(key, result, ttl);
                writes.Writer.TryWrite(key);
                return saved;
            });
        var fast = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var slow = DelayedSearchProvider("qobuz", clock, TimeSpan.FromSeconds(8));
        var gateway = BudgetGateway(clock, observedCache.Object, fast.Object, slow.Object);
        using var requestCancellation = new CancellationTokenSource();
        var original = Context();
        var context = protocol.HasValue
            ? new ProtocolExecutionContext(protocol.Value, original.BackendInstanceId, original.VerifiedBackendPrincipalId,
                original.Principal! with { BackendType = protocol.Value.ToString().ToLowerInvariant() },
                original.CorrelationId, original.Deadline, requestCancellation.Token)
            : WithSearchCancellation(original, requestCancellation.Token);
        var songs = kind == "songs" ? 10 : 0;
        var albums = kind == "albums" ? 10 : 0;
        var artists = kind == "artists" ? 10 : 0;

        var search = gateway.SearchAsync(context, "Track", songs, albums, artists);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(1200));
        await writes.Reader.ReadAsync(guard.Token);
        Assert.False(search.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1200));
        var result = await search;
        Assert.Equal(["deezer"], SearchProviders(result));

        requestCancellation.Cancel();
        clock.Advance(TimeSpan.FromMilliseconds(6800));
        await writes.Reader.ReadAsync(guard.Token);
        var repeated = await BudgetGateway(clock, cache, fast.Object, slow.Object)
            .SearchAsync(WithSearchCancellation(context, CancellationToken.None), "Track", songs, albums, artists).WaitAsync(guard.Token);
        Assert.Equal(["deezer", "qobuz"], SearchProviders(repeated));
        foreach (var provider in new[] { fast, slow })
        {
            Assert.Single(provider.Invocations, item => item.Method.Name == "Search" +
                (kind == "songs" ? "Tracks" : kind == "albums" ? "Albums" : "Artists") + "Async");
        }
    }

    [Fact]
    public async Task MetadataSearch_ARefreshAsksTheSourceAgainAndReplacesWhatWasKept()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();
        await gateway.SearchAsync(context, "Track Artist", 0, 8, 0);
        await gateway.SearchAsync(context, "Track Artist", 0, 8, 0);
        VerifySearchCount(provider, "albums", 1);

        await gateway.SearchAsync(context with { RefreshSearch = true }, "Track Artist", 0, 8, 0);
        VerifySearchCount(provider, "albums", 2);
        await gateway.SearchAsync(context, "Track Artist", 0, 8, 0);
        VerifySearchCount(provider, "albums", 2);
    }

    [Fact]
    public async Task MetadataSearch_AnswersAsSoonAsAnySourceHasResultsAfterTheFirstWindow()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var empty = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        empty.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [])));
        var slowest = DelayedSearchProvider("qobuz", clock, TimeSpan.FromSeconds(8));
        var useful = DelayedSearchProvider("monochrome", clock, TimeSpan.FromSeconds(2));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), empty.Object, slowest.Object, useful.Object);

        var search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1200));
        clock.Advance(TimeSpan.FromMilliseconds(1200));
        await Task.Delay(50, guard.Token);
        Assert.False(search.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(800));
        var result = await search.WaitAsync(guard.Token);
        Assert.Equal(["monochrome"], SearchProviders(result));
    }

    [Fact]
    public async Task MetadataSearch_ForEveryServiceDoesNotAnswerWithTheFirstThree()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var slower = DelayedSearchProvider("spotiflac-tidal-web", clock, TimeSpan.FromSeconds(2));
        var never = DelayedSearchProvider("spotiflac-soundcloud", clock, TimeSpan.FromSeconds(8));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), DelayedSearchProvider("deezer", clock, TimeSpan.Zero).Object,
            DelayedSearchProvider("qobuz", clock, TimeSpan.Zero).Object, DelayedSearchProvider("monochrome", clock, TimeSpan.Zero).Object,
            slower.Object, never.Object);

        var search = gateway.SearchAsync(Context() with { SearchEveryService = true }, "Track Artist", 0, 10, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(50, guard.Token);
        Assert.False(search.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        var result = await search.WaitAsync(guard.Token);
        Assert.Contains("spotiflac-tidal-web", SearchProviders(result));
        Assert.DoesNotContain("spotiflac-soundcloud", SearchProviders(result));
        Assert.True(result.Incomplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataSearch_AnswersEarlyOnlyOnceThePreferredSourceAndTwoOthersHaveResults(bool preferredIsSlow)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var preferred = DelayedSearchProvider("deezer", clock, preferredIsSlow ? TimeSpan.FromSeconds(8) : TimeSpan.Zero);
        var second = DelayedSearchProvider("qobuz", clock, TimeSpan.Zero);
        var third = DelayedSearchProvider("monochrome", clock, TimeSpan.Zero);
        var slowest = DelayedSearchProvider("spotiflac-tidal-web", clock, TimeSpan.FromSeconds(8));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), preferred.Object, second.Object, third.Object, slowest.Object);

        var search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        if (!preferredIsSlow)
        {
            Assert.Equal(3, SearchProviders(await search.WaitAsync(guard.Token)).Length);
            return;
        }
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(1200));
        await Task.Delay(50, guard.Token);
        Assert.False(search.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1200));
        // The preferred source names new songs, so it gets one short wait more, and no longer.
        await clock.WaitForTimersAsync(ProtocolProviderGateway.PreferredCopyWait);
        Assert.False(search.IsCompleted);
        clock.Advance(ProtocolProviderGateway.PreferredCopyWait);
        Assert.Equal(2, SearchProviders(await search.WaitAsync(guard.Token)).Length);
    }

    [Fact]
    public async Task MetadataSearch_ThreeAnswersWithoutWhatWasTypedAreNotEnough()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var found = DelayedSearchProvider("spotiflac-tidal-web", clock, TimeSpan.FromMilliseconds(500));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), DelayedSearchProvider("deezer", clock, TimeSpan.Zero, "Other").Object,
            DelayedSearchProvider("qobuz", clock, TimeSpan.Zero, "Other").Object,
            DelayedSearchProvider("monochrome", clock, TimeSpan.Zero, "Other").Object, found.Object,
            DelayedSearchProvider("spotiflac-soundcloud", clock, TimeSpan.FromSeconds(8)).Object);

        var search = gateway.SearchAsync(Context(), "Track", 10, 0, 0);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1200));
        await Task.Delay(50, guard.Token);
        Assert.False(search.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Contains("spotiflac-tidal-web", SearchProviders(await search.WaitAsync(guard.Token)));
    }

    [Fact]
    public async Task MetadataSearch_ATypoTheServicesUnderstoodIsEnough()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), DelayedSearchProvider("deezer", clock, TimeSpan.Zero, "Fortnight").Object,
            DelayedSearchProvider("qobuz", clock, TimeSpan.Zero, "Fortnight").Object,
            DelayedSearchProvider("monochrome", clock, TimeSpan.Zero, "Fortnight").Object,
            DelayedSearchProvider("spotiflac-soundcloud", clock, TimeSpan.FromSeconds(8)).Object);

        var result = await gateway.SearchAsync(Context(), "fortnigt", 10, 0, 0).WaitAsync(guard.Token);
        Assert.Equal(["deezer", "qobuz", "monochrome"], SearchProviders(result));
    }

    [Fact]
    public async Task MetadataSearch_TheSameSearchAgainReadsEveryRememberedAnswer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var kept = new TestMemoryApplicationCache();
        var slowRead = new TaskCompletionSource();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdReads = false;
        var stored = 0;
        var cache = new Mock<IApplicationCache>();
        cache.SetupGet(item => item.IsEnabled).Returns(true);
        cache.Setup(item => item.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>()))
            .Returns((string key, string value, TimeSpan? expiry) =>
            {
                Interlocked.Increment(ref stored);
                return kept.SetStringAsync(key, value, expiry);
            });
        cache.Setup(item => item.GetStringAsync(It.IsAny<string>())).Returns(async (string key) =>
        {
            if (holdReads && key.StartsWith("search:v3:spotiflac-soundcloud:", StringComparison.Ordinal))
            {
                reading.TrySetResult();
                await slowRead.Task;
            }
            return await kept.GetStringAsync(key);
        });
        var gateway = BudgetGateway(clock, cache.Object, new[] { "deezer", "qobuz", "monochrome", "spotiflac-soundcloud" }
            .Select(id => DelayedSearchProvider(id, clock, TimeSpan.Zero).Object).ToArray());
        var listener = Context();
        var first = await gateway.SearchAsync(listener with { SearchEveryService = true }, "Track", 10, 0, 0).WaitAsync(guard.Token);
        var storedFirst = stored;

        holdReads = true;
        var again = gateway.SearchAsync(listener, "Track", 10, 0, 0);
        await reading.Task.WaitAsync(guard.Token);
        await Task.Delay(50, guard.Token);
        Assert.False(again.IsCompleted);
        slowRead.SetResult();
        var providers = SearchProviders(await again.WaitAsync(guard.Token));
        Assert.Equal(SearchProviders(first), providers);
        Assert.Contains("spotiflac-soundcloud", providers);
        Assert.Equal(storedFirst, stored);
    }

    [Fact]
    public async Task MetadataSearch_DoesNotWaitOutTheWindowWhenEverySourceHasAnswered()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), DelayedSearchProvider("deezer", clock, TimeSpan.Zero).Object);
        Assert.Single((await gateway.SearchAsync(Context(), "Track", 10, 0, 0).WaitAsync(guard.Token)).Songs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayableSearch_DropsLateProvidersAndKeepsTheirCacheWorkRunning(bool automatic)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cache = new TestMemoryApplicationCache();
        var writes = Channel.CreateUnbounded<string>();
        var observedCache = new Mock<IApplicationCache>();
        observedCache.SetupGet(item => item.IsEnabled).Returns(true);
        observedCache.Setup(item => item.GetStringAsync(It.IsAny<string>()))
            .Returns((string key) => cache.GetStringAsync(key));
        observedCache.Setup(item => item.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>()))
            .Returns(async (string key, string result, TimeSpan? ttl) =>
            {
                var saved = await cache.SetStringAsync(key, result, ttl);
                writes.Writer.TryWrite(key);
                return saved;
            });
        var fast = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var slow = DelayedSearchProvider("qobuz", clock, TimeSpan.FromSeconds(12));
        foreach (var provider in new[] { fast, slow })
            provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .Returns(async (ProviderExecutionContext execution, ProviderMetadataSearchRequest _) =>
                {
                    var id = provider.Object.ProviderId;
                    await Task.Delay(id == "deezer" ? TimeSpan.Zero : TimeSpan.FromSeconds(12), clock,
                        execution.CancellationToken);
                    return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(id,
                        [new(new(id, ProviderResourceKind.Track, "track"), "Track", [new("Artist")],
                            duration: TimeSpan.FromSeconds(240))]));
                });
        var log = new Mock<ILogger<ProtocolProviderGateway>>();
        var gateway = BudgetGateway(clock, observedCache.Object, null, log.Object, fast.Object, slow.Object);
        using var requestCancellation = new CancellationTokenSource();
        var context = WithSearchCancellation(Context(), requestCancellation.Token);
        var search = automatic
            ? gateway.SearchAutomaticSongsAsync(context, "Track Artist", 15)
            : gateway.SearchPlayableSongsAsync(context, "Track Artist", 15);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(9));
        await writes.Reader.ReadAsync(guard.Token);
        // The cache write comes just before the source finishes, and the budget must expire after that.
        await Task.Delay(200, guard.Token);
        Assert.False(search.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(9));
        var result = await search.WaitAsync(guard.Token);

        Assert.Equal("deezer", Assert.Single(result).ExternalProvider);
        log.Verify(item => item.Log(LogLevel.Information, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString() == "Playable search budget expired for providers qobuz"),
            null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

        requestCancellation.Cancel();
        clock.Advance(TimeSpan.FromSeconds(3));
        await writes.Reader.ReadAsync(guard.Token);
        var repeated = await BudgetGateway(clock, cache, fast.Object, slow.Object)
            .SearchPlayableSongsAsync(WithSearchCancellation(context, CancellationToken.None), "Track Artist", 15);
        Assert.Equal(new[] { "deezer", "qobuz" }, repeated.Select(song => song.ExternalProvider));
        VerifySearchCount(fast, "songs", 1);
        VerifySearchCount(slow, "songs", 1);
    }

    [Theory]
    [InlineData("transport", true)]
    [InlineData("transport", false)]
    [InlineData("rate-limit", true)]
    [InlineData("rate-limit", false)]
    public async Task MatchingSearchReportsFailuresWhileAutomaticSeedSearchKeepsPartialResults(string failure, bool hasHealthyResult)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var healthy = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        if (!hasHealthyResult)
            healthy.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [])));
        var failed = DelayedSearchProvider("qobuz", clock, TimeSpan.Zero);
        var search = failed.Setup(item => item.SearchTracksAsync(
            It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()));
        if (failure == "transport") search.ThrowsAsync(new HttpRequestException("unavailable"));
        else search.ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(
            new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(5))));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), healthy.Object, failed.Object);

        var matching = await gateway.SearchMatchingSongsAsync(Context(), "Track Artist", 15);
        Assert.Equal(["qobuz"], matching.IncompleteProviderIds);
        var automatic = await gateway.SearchAutomaticSongsAsync(Context(), "Track Artist", 15);
        if (hasHealthyResult)
        {
            Assert.Equal("deezer", Assert.Single(matching.Songs).ExternalProvider);
            Assert.Equal("deezer", Assert.Single(automatic).ExternalProvider);
        }
        else
        {
            Assert.Empty(matching.Songs);
            Assert.Empty(automatic);
        }
    }

    // A weekly playlist of new songs had every source searched for each, and storing all the songs that were only compared
    // pushed a day of listeners' searches out of the cache.
    [Fact]
    public async Task MatchingSearchDoesntStoreTheSongsItOnlyCompares()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var stored = new ConcurrentQueue<string>();
        var cache = new Mock<IApplicationCache>();
        cache.SetupGet(item => item.IsEnabled).Returns(true);
        cache.Setup(item => item.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>()))
            .Callback((string key, string _, TimeSpan? _) => stored.Enqueue(key)).ReturnsAsync(true);
        var gateway = BudgetGateway(clock, cache.Object, DelayedSearchProvider("deezer", clock, TimeSpan.Zero).Object);

        Assert.Single((await gateway.SearchMatchingSongsAsync(Context(), "Track Artist", 15)).Songs);
        Assert.NotEmpty(stored);
        Assert.DoesNotContain(stored, key => key.StartsWith("protocol:metadata:", StringComparison.Ordinal));

        await gateway.SearchPlayableSongsAsync(Context(), "Track Artist", 15);
        Assert.Contains(stored, key => key.StartsWith("protocol:metadata:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AutomaticSearchTimeoutCanRetryUsingTheLateCachedResult()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cache = new TestMemoryApplicationCache();
        var writes = Channel.CreateUnbounded<string>();
        var observedCache = new Mock<IApplicationCache>();
        observedCache.SetupGet(item => item.IsEnabled).Returns(true);
        observedCache.Setup(item => item.GetStringAsync(It.IsAny<string>()))
            .Returns((string key) => cache.GetStringAsync(key));
        observedCache.Setup(item => item.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>()))
            .Returns(async (string key, string value, TimeSpan? ttl) =>
            {
                var saved = await cache.SetStringAsync(key, value, ttl);
                writes.Writer.TryWrite(key);
                return saved;
            });
        var slow = DelayedSearchProvider("deezer", clock, TimeSpan.FromSeconds(12));
        var gateway = BudgetGateway(clock, observedCache.Object, slow.Object);

        var context = Context();
        var search = gateway.SearchMatchingSongsAsync(context, "Track Artist", 15);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(9));
        clock.Advance(TimeSpan.FromSeconds(9));
        var timedOut = await search.WaitAsync(guard.Token);
        Assert.Empty(timedOut.Songs);
        Assert.Equal(["deezer"], timedOut.IncompleteProviderIds);

        clock.Advance(TimeSpan.FromSeconds(3));
        await writes.Reader.ReadAsync(guard.Token);
        var repeated = await gateway.SearchMatchingSongsAsync(context, "Track Artist", 15).WaitAsync(guard.Token);
        Assert.Single(repeated.Songs);
        Assert.Empty(repeated.IncompleteProviderIds);
        VerifySearchCount(slow, "songs", 1);
    }

    [Fact]
    public async Task AutomaticSearchSuccessfulEmptyPageRemainsAnEmptyResult()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [])));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);

        Assert.Empty(await gateway.SearchAutomaticSongsAsync(Context(), "Track Artist", 15));
    }

    [Fact]
    public async Task PlayableSearch_ExcludesProvidersCompletingAfterBudgetDuringFanOut()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var fast = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var slow = DelayedSearchProvider("qobuz", clock, TimeSpan.Zero);
        slow.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                return Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("qobuz",
                    [new(new("qobuz", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
            });
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), fast.Object, slow.Object);

        var result = await gateway.SearchPlayableSongsAsync(Context(), "Track Artist", 15);

        Assert.DoesNotContain("qobuz", result.Select(song => song.ExternalProvider));
    }

    [Fact]
    public async Task MetadataSearch_CachePreservesTrackIdentityAndPreciseDuration()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var cache = new TestMemoryApplicationCache();
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var trackId = new ProviderExternalResourceId("deezer", ProviderResourceKind.Track, "track", "regional");
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                [new(trackId, "Track", [new("Artist")], duration: TimeSpan.FromMilliseconds(3210))])));
        var registry = MetadataRegistry(provider.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, provider.Object));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry,
                registry.GetRequiredCapability<IProviderStreamingCapability>("deezer", ProviderCapabilityKind.Streaming)));
        var identities = new Mock<ITrackIdentityService>(MockBehavior.Strict);
        identities.Setup(item => item.ResolveManyAsync(It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrackIdentityResolution?[] { null });
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), applicationCache: cache,
            identities: identities.Object, timeProvider: clock, audioVerifier: FixtureAudioVerifier.Instance);
        var context = Context();

        var first = Assert.Single((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
        first.Id = "changed";
        first.Title = "Changed";
        var repeated = Assert.Single((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);

        Assert.Equal("ext-deezer-song-track", repeated.Id);
        Assert.Equal("Track", repeated.Title);
        Assert.Equal(TimeSpan.FromMilliseconds(3210), repeated.PreciseDuration);
        identities.Verify(item => item.ResolveManyAsync(It.Is<IReadOnlyList<TrackIdentityLookup>>(lookups =>
            lookups.Count == 1 && lookups[0].ExternalId == trackId), It.IsAny<CancellationToken>()), Times.Exactly(2));
        VerifySearchCount(provider, "songs", 1);
    }

    [Fact]
    public async Task MetadataSearch_ExcludesSourcesCompletingAfterTheBudgetDuringFanOut()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var fast = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var slow = DelayedSearchProvider("qobuz", clock, TimeSpan.Zero);
        slow.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(4));
                return Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("qobuz",
                    [new(new("qobuz", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
            });
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), fast.Object, slow.Object);

        var result = await gateway.SearchAsync(Context(), "Track", 10, 0, 0);

        Assert.DoesNotContain("qobuz", SearchProviders(result));
    }

    [Fact]
    public async Task MetadataSearch_UnsupportedCategoriesDoNotCoolDownHealthyProvider()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(new(ProviderErrorKind.NotSupported)));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();
        for (var index = 0; index < 4; index++)
            Assert.Single((await gateway.SearchAsync(context, "Track " + index, 10, 10, 0)).Songs);
        VerifySearchCount(provider, "songs", 4);
    }

    [Fact]
    public async Task MetadataSearch_ConfiguredBudgetAndRepeatedRequestsSharePendingWork()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.FromSeconds(8));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(),
            new CacheSettings { SearchBudgetMilliseconds = 500 }, provider.Object);
        var context = Context();
        for (var index = 0; index < 2; index++)
        {
            var search = gateway.SearchAsync(context, "Track", 10, 0, 0);
            // Only the first search starts the source's own work; the second shares it.
            await clock.WaitForTimersAsync(index == 0 ? [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(8)] : [TimeSpan.FromMilliseconds(500)]);
            clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Empty((await search).Songs);
        }
        VerifySearchCount(provider, "songs", 1);
        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.Single((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 1);
    }

    [Fact]
    public async Task MetadataSearch_RepeatedFailuresCoolDownOnlySearchAndRecover()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();

        for (var index = 0; index < 4; index++)
            Assert.Empty((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 3);

        clock.Advance(TimeSpan.FromMinutes(5));
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        Assert.Single((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 4);
    }

    [Fact]
    public async Task MetadataSearch_AWaitTheSourceNamedIsNotCutShortByTheFailureCooldown()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var failure = new ProviderError(ProviderErrorKind.TransientFailure);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(failure));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();
        for (var index = 0; index < 2; index++) await gateway.SearchAsync(context, "Track", 10, 0, 0);
        failure = new(ProviderErrorKind.TransientFailure, TimeSpan.FromMinutes(20));
        await gateway.SearchAsync(context, "Track", 10, 0, 0);
        VerifySearchCount(provider, "songs", 3);

        clock.Advance(TimeSpan.FromMinutes(19));
        await gateway.SearchAsync(context, "Track", 10, 0, 0);
        VerifySearchCount(provider, "songs", 3);
        clock.Advance(TimeSpan.FromMinutes(1));
        await gateway.SearchAsync(context, "Track", 10, 0, 0);
        VerifySearchCount(provider, "songs", 4);
    }

    [Fact]
    public async Task MetadataSearch_FailuresFarApartDoNotAddUpToACooldown()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        for (var index = 0; index < 5; index++)
        {
            await gateway.SearchAsync(Context(), "Track", 10, 0, 0);
            clock.Advance(TimeSpan.FromMinutes(6));
        }
        VerifySearchCount(provider, "songs", 5);
    }

    [Theory]
    [InlineData(ProviderUseMode.Automatic, LogLevel.Warning)]
    // A source asked only when someone picks it (ArtistGrid) was never relied on: its cooldown is no warning.
    [InlineData(ProviderUseMode.ManualOnly, LogLevel.Information)]
    public async Task MetadataSearch_ACooldownWarnsOnlyForASourceUsedAutomatically(ProviderUseMode useMode, LogLevel level)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("artistgrid", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        var log = new Mock<ILogger<ProtocolProviderGateway>>();
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), null, log.Object, useMode, provider.Object);
        var context = Context();

        for (var index = 0; index < 4; index++)
            Assert.Empty((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);

        foreach (var logged in new[] { LogLevel.Warning, LogLevel.Information })
            log.Verify(item => item.Log(logged, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.StartsWith("Search for artistgrid cooling down", StringComparison.Ordinal)),
                null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), logged == level ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task MetadataSearch_RateLimitsPauseForTheirRetryAfterInsteadOfTheFailureCooldown()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var limited = true;
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => limited
                ? ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(20)))
                : ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                    [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        var log = new Mock<ILogger<ProtocolProviderGateway>>();
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), null, log.Object, provider.Object);
        var context = Context();

        for (var index = 0; index < 3; index++)
        {
            Assert.Empty((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
            // Searches inside the wait don't reach the source.
            Assert.Empty((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
            clock.Advance(TimeSpan.FromSeconds(20));
        }
        VerifySearchCount(provider, "songs", 3);

        // Three rate limits in a row are three waits, not a provider failure that pauses the source for minutes.
        limited = false;
        Assert.Single((await gateway.SearchAsync(context, "Track", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 4);
        log.Verify(item => item.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("cooling down", StringComparison.Ordinal)),
            null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    [Fact]
    public async Task MetadataSearch_ASourceAskingToWaitIsSaidOnceAtInformation_NeverAsAWarning()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(20))));
        var log = new Mock<ILogger<ProtocolProviderGateway>>();
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), null, log.Object, provider.Object);
        var context = Context();

        for (var index = 0; index < 3; index++)
        {
            Assert.Empty((await gateway.SearchAsync(context, $"Track {index}", 10, 0, 0)).Songs);
            clock.Advance(TimeSpan.FromSeconds(21));
        }

        VerifySearchCount(provider, "songs", 3);
        void Logged(LogLevel level, Times times) => log.Verify(item => item.Log(level, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("rate limited", StringComparison.Ordinal)),
            null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);
        Logged(LogLevel.Information, Times.Once());
        Logged(LogLevel.Debug, Times.Exactly(2));
        Logged(LogLevel.Warning, Times.Never());
    }

    [Fact]
    public async Task MatchingRateLimitHoldsBackgroundWorkOffWithoutPausingListenerSearch()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var limited = true;
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => limited
                ? ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(20)))
                : ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                    [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();

        var matching = await gateway.SearchMatchingSongsAsync(context, "www.example.com Track", 15);
        Assert.Equal(["deezer"], matching.IncompleteProviderIds);
        VerifySearchCount(provider, "songs", 1);

        // The listener's own search still reaches the source the moment the batch is pushed back.
        limited = false;
        Assert.Single((await gateway.SearchAsync(context, "Listener search", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 2);

        // Once the source's own wait has passed, matching keeps away for the failure cooldown, leaving the allowance to listeners.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(["deezer"], (await gateway.SearchMatchingSongsAsync(context, "www.example.com Track", 15)).IncompleteProviderIds);
        Assert.Single((await gateway.SearchAsync(context, "Another listener search", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 3);

        clock.Advance(TimeSpan.FromMinutes(4));
        var resumed = await gateway.SearchMatchingSongsAsync(context, "www.example.com Track", 15);
        Assert.Empty(resumed.IncompleteProviderIds);
        Assert.Single(resumed.Songs);
        VerifySearchCount(provider, "songs", 4);
    }

    [Fact]
    public async Task RepeatedMatchingFailuresCoolDownMatchingOnly()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var failing = true;
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() => failing
                ? Task.FromException<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>>(new HttpRequestException("unavailable"))
                : Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                    [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])]))));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var context = Context();

        for (var index = 0; index < 4; index++)
            Assert.Empty((await gateway.SearchMatchingSongsAsync(context, "DownloadSite.example Track " + index, 15)).Songs);
        VerifySearchCount(provider, "songs", 3);

        failing = false;
        Assert.Single((await gateway.SearchAsync(context, "Listener search", 10, 0, 0)).Songs);
        VerifySearchCount(provider, "songs", 4);
    }

    [Fact]
    public async Task MetadataSearch_BackgroundTimeoutsCoolDownEvenWhenProviderIgnoresCancellation()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var log = new SearchCooldownLog();
        var cache = new TestMemoryApplicationCache();
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var pending = new TaskCompletionSource<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>>();
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(pending.Task);
        var gateway = BudgetGateway(clock, cache, null, log, provider.Object);
        var context = Context();
        for (var index = 0; index < 3; index++)
        {
            var search = gateway.SearchAsync(context, "Track " + index, 10, 0, 0);
            await clock.WaitForTimersAsync(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(3500));
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.Empty((await search).Songs);
        }
        await log.Cooldown.Task.WaitAsync(guard.Token);
        Assert.Empty((await gateway.SearchAsync(context, "another", 10, 0, 0).WaitAsync(guard.Token)).Songs);
        VerifySearchCount(provider, "songs", 3);
        pending.SetResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [])));
        Assert.Empty(cache.GetKeysByPattern("search:v3:*"));
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("budget")]
    [InlineData("rate-limit")]
    public async Task AutomaticProviderSearch_PreservesFailuresAndUsesSearchCooldown(string failure)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var search = provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()));
        if (failure == "transport") search.ThrowsAsync(new HttpRequestException("Transport unavailable."));
        else search.ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(
            failure == "rate-limit" ? ProviderErrorKind.RateLimited : ProviderErrorKind.TransientFailure,
            TimeSpan.FromMinutes(5))));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        for (var index = 0; index < 4; index++)
            Assert.False((await gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "Track", 15)).IsSuccess);
        VerifySearchCount(provider, "songs", failure == "transport" ? 3 : 1);
        clock.Advance(TimeSpan.FromMinutes(6));
        search.ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [])));
        var completed = await gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "Track", 15);
        Assert.True(completed.IsSuccess);
        Assert.Empty(completed.RequireValue());
    }

    [Fact]
    public async Task AutomaticProviderSearch_TimeoutIsFailureAndHonorsCancellation()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.FromSeconds(40));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);
        var search = gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "Track", 15);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False((await search).IsSuccess);
        using var cancellation = new CancellationTokenSource();
        var cancelled = gateway.SearchAutomaticProviderSongsAsync(WithSearchCancellation(Context(), cancellation.Token), "deezer", "Another", 15);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
    }

    private static ProtocolExecutionContext WithSearchCancellation(ProtocolExecutionContext context, CancellationToken token) =>
        new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal,
            context.CorrelationId, context.Deadline, token, context.Client);

    private static string[] SearchProviders(SearchResult result) => result.Songs.Select(item => item.ExternalProvider!)
        .Concat(result.Albums.Select(item => item.ExternalProvider!))
        .Concat(result.Artists.Select(item => item.ExternalProvider!)).ToArray();

    private static Mock<IProviderMetadataCapability> DelayedSearchProvider(string id, TimeProvider clock, TimeSpan delay, string title = "Track")
    {
        var provider = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        provider.SetupGet(item => item.ProviderId).Returns(id);
        provider.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        async Task<ProviderOutcome<ProviderPage<T>>> Page<T>(ProviderExecutionContext context, T value)
        {
            await Task.Delay(delay, clock, context.CancellationToken);
            return ProviderOutcome<ProviderPage<T>>.Success(new(id, [value]));
        }
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns((ProviderExecutionContext context, ProviderMetadataSearchRequest _) => Page(context,
                new ProviderTrackMetadata(new(id, ProviderResourceKind.Track, "track"), title, [new("Artist")])));
        provider.Setup(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns((ProviderExecutionContext context, ProviderMetadataSearchRequest _) => Page(context,
                new ProviderAlbumMetadata(new(id, ProviderResourceKind.Album, "album"), "Track", [new("Artist")])));
        provider.Setup(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns((ProviderExecutionContext context, ProviderMetadataSearchRequest _) => Page(context,
                new ProviderArtistMetadata(new(id, ProviderResourceKind.Artist, "artist"), "Track")));
        return provider;
    }

    private static ProtocolProviderGateway BudgetGateway(ManualTimeProvider clock, IApplicationCache cache,
        params IProviderMetadataCapability[] capabilities) => BudgetGateway(clock, cache, null, capabilities);

    private static ProtocolProviderGateway BudgetGateway(ManualTimeProvider clock, IApplicationCache cache,
        CacheSettings? settings, params IProviderMetadataCapability[] capabilities) =>
        BudgetGateway(clock, cache, settings, null, capabilities);

    private static ProtocolProviderGateway BudgetGateway(ManualTimeProvider clock, IApplicationCache cache,
        CacheSettings? settings, ILogger<ProtocolProviderGateway>? log, params IProviderMetadataCapability[] capabilities) =>
        BudgetGateway(clock, cache, settings, log, ProviderUseMode.Automatic, capabilities);

    private static ProtocolProviderGateway BudgetGateway(ManualTimeProvider clock, IApplicationCache cache,
        CacheSettings? settings, ILogger<ProtocolProviderGateway>? log, ProviderUseMode useMode,
        params IProviderMetadataCapability[] capabilities)
    {
        var registry = MetadataRegistry(useMode, capabilities);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, capabilities));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry,
                capabilities.Select(item => registry.GetRequiredCapability<IProviderStreamingCapability>(item.ProviderId,
                    ProviderCapabilityKind.Streaming)).ToArray()));
        return new(router.Object, registry, new HttpClientFactory(), applicationCache: cache, timeProvider: clock, logger: log,
            searchSettings: settings == null ? null : Options.Create(settings));
    }

    private sealed class SearchCooldownLog : ILogger<ProtocolProviderGateway>
    {
        public TaskCompletionSource Cooldown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception).Contains("background timeout", StringComparison.Ordinal))
                Cooldown.TrySetResult();
        }
    }

    private static void VerifySearchCount(Mock<IProviderMetadataCapability> provider, string kind, int count)
    {
        if (kind == "songs") provider.Verify(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(count));
        if (kind == "albums") provider.Verify(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(count));
        if (kind == "artists") provider.Verify(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(count));
    }
}
