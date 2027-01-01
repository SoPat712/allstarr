using allstarr.Providers.Contracts;
using allstarr.Core.Protocols;
using allstarr.Models.Settings;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task BackgroundSearchesArePacedAfterASourcePushesBackWhileListenersNeverWait()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = PushedBackOnceProvider("deezer", clock);
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(),
            new CacheSettings { SearchFailureCooldownSeconds = 1 }, provider.Object);

        Assert.Equal(["deezer"], (await gateway.SearchMatchingSongsAsync(Context(), "First Artist", 15)).IncompleteProviderIds);
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Empty((await gateway.SearchMatchingSongsAsync(Context(), "Second Artist", 15)).IncompleteProviderIds);
        VerifySearchCount(provider, "songs", 2);
        // It isn't the source's turn yet. The search goes on without it, and doesn't make the song wait for that turn.
        Assert.Equal(["deezer"], (await gateway.SearchMatchingSongsAsync(Context(), "Third Artist", 15)
            .WaitAsync(TimeSpan.FromSeconds(10))).IncompleteProviderIds);
        VerifySearchCount(provider, "songs", 2);
        // A listener's search goes straight through.
        Assert.Single(await gateway.SearchAutomaticSongsAsync(Context(), "Third Artist", 15));
        VerifySearchCount(provider, "songs", 3);

        clock.Advance(ProtocolProviderGateway.BackgroundSearchSpacing);
        Assert.Empty((await gateway.SearchMatchingSongsAsync(Context(), "Fourth Artist", 15)).IncompleteProviderIds);
        VerifySearchCount(provider, "songs", 4);

        // Once the source has gone an hour without pushing back, background work is no longer paced.
        clock.Advance(ProtocolProviderGateway.BackgroundPacingMemory);
        Assert.Empty((await gateway.SearchMatchingSongsAsync(Context(), "Fifth Artist", 15)).IncompleteProviderIds);
        Assert.Empty((await gateway.SearchMatchingSongsAsync(Context(), "Sixth Artist", 15)).IncompleteProviderIds);
        VerifySearchCount(provider, "songs", 6);
    }

    [Fact]
    public async Task SearchesNobodyWaitsForArePacedAndOthersAreNot()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = PushedBackOnceProvider("deezer", clock);
        // A short window makes a background search at one source skip rather than wait for its turn, so nothing waits on a timer.
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(),
            new CacheSettings { SearchFailureCooldownSeconds = 1, SearchBackgroundSeconds = 20 }, provider.Object);
        Assert.False((await gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "First Artist", 15)).IsSuccess);
        clock.Advance(TimeSpan.FromSeconds(31));

        using (ProviderRequestPriority.BackgroundWork())
        {
            Assert.True((await gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "Second Artist", 15)).IsSuccess);
            Assert.False((await gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "Third Artist", 15)).IsSuccess);
        }
        VerifySearchCount(provider, "songs", 2);

        Assert.True((await gateway.SearchAutomaticProviderSongsAsync(Context(), "deezer", "Third Artist", 15)).IsSuccess);
        VerifySearchCount(provider, "songs", 3);
    }

    [Fact]
    public async Task WorkNobodyWaitsForNeverTakesASourceFromTheSearchBox()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var provider = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var failing = true;
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => failing
                ? ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.TransientFailure))
                : ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                    [new ProviderTrackMetadata(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        var gateway = BudgetGateway(clock, new TestMemoryApplicationCache(), provider.Object);

        // Start-up work, say: it searches the way an app does, but no app is there.
        using (ProviderRequestPriority.BackgroundWork())
            for (var page = 0; page < 4; page++) await gateway.SearchAsync(Context(), "Page " + page, 10, 0, 0);
        failing = false;

        Assert.Single((await gateway.SearchAsync(Context(), "Track", 10, 0, 0)).Songs);
    }

    // Answers the first song search with a rate limit and every later one with a song.
    private static Mock<IProviderMetadataCapability> PushedBackOnceProvider(string id, ManualTimeProvider clock)
    {
        var provider = DelayedSearchProvider(id, clock, TimeSpan.Zero);
        var calls = 0;
        provider.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => Interlocked.Increment(ref calls) == 1
                ? ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(1)))
                : ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(id,
                    [new ProviderTrackMetadata(new(id, ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        return provider;
    }
}
