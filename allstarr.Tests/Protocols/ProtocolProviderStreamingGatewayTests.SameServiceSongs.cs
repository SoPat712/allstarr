using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    // The Deezer extension names Deezer's song 123 "deezer:123"; the built-in Deezer names it "123".
    private const string ServiceSongTitle = "Get Lucky";

    [Theory]
    [InlineData("deezer,spotiflac-deezer", "deezer")]
    [InlineData("spotiflac-deezer,deezer", "spotiflac-deezer")]
    public async Task TheSameServiceSongKeepsTheIdOfTheSourceFirstInTheSearchOrder(string searchOrder, string expected)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var builtIn = new GatedServiceSongSource("deezer", "123");
        var extension = new GatedServiceSongSource("spotiflac-deezer", "deezer:123", answersAtOnce: true);
        // The streaming order is the other way round, so only the search order can decide; the extension is planned first.
        var gateway = ServiceSongGateway(clock, searchOrder, string.Join(',', searchOrder.Split(',').Reverse()),
            extension.Capability, builtIn.Capability);
        var ids = new List<string>();

        for (var round = 0; round < 3; round++)
        {
            builtIn.Reset();
            var search = gateway.SearchAsync(SearchRankingContext(ProtocolKind.Jellyfin), ServiceSongTitle, 10, 0, 0);
            await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(100));
            // The extension's copy is in when the first answer is due; the built-in Deezer hasn't answered yet.
            clock.Advance(TimeSpan.FromMilliseconds(100));
            if (expected == "deezer")
            {
                await clock.WaitForTimersAsync(ProtocolProviderGateway.PreferredCopyWait);
                Assert.False(search.IsCompleted);
            }
            else Assert.Equal("spotiflac-deezer", Assert.Single((await search.WaitAsync(guard.Token)).Songs).ExternalProvider);
            builtIn.Answer();

            var song = Assert.Single((await search.WaitAsync(guard.Token)).Songs);
            Assert.Equal(expected, song.ExternalProvider);
            if (expected == "deezer")
                Assert.Equal(["deezer:123", "spotiflac-deezer:deezer:123"],
                    song.SearchRoutes.Select(route => $"{route.ProviderId}:{route.Value}").ToArray());
            ids.Add(song.Id);
        }

        Assert.Single(ids.Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public async Task BothCopiesInAtOnceAreOneRowNamedByTheSourceFirstInTheSearchOrder()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var (order, expected) in new[] { ("deezer,spotiflac-deezer", "deezer"), ("spotiflac-deezer,deezer", "spotiflac-deezer") })
        {
            var gateway = ServiceSongGateway(new ManualTimeProvider(DateTimeOffset.UtcNow), order, order,
                new GatedServiceSongSource("spotiflac-deezer", "deezer:123", answersAtOnce: true).Capability,
                new GatedServiceSongSource("deezer", "123", answersAtOnce: true).Capability);

            var song = Assert.Single((await gateway.SearchAsync(SearchRankingContext(ProtocolKind.Subsonic), ServiceSongTitle, 10, 0, 0)
                .WaitAsync(guard.Token)).Songs);

            Assert.Equal(expected, song.ExternalProvider);
            Assert.Equal(2, song.SearchRoutes.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASourceFirstInTheSearchOrderThatIsDownOrSlowLeavesTheOtherCopy(bool down)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var builtIn = new GatedServiceSongSource("deezer", "123", fails: down);
        var extension = new GatedServiceSongSource("spotiflac-deezer", "deezer:123", answersAtOnce: true);
        var gateway = ServiceSongGateway(clock, "deezer,spotiflac-deezer", "deezer,spotiflac-deezer",
            extension.Capability, builtIn.Capability);

        var search = gateway.SearchAsync(SearchRankingContext(ProtocolKind.Jellyfin), ServiceSongTitle, 10, 0, 0);
        if (!down)
        {
            await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(100));
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await clock.WaitForTimersAsync(ProtocolProviderGateway.PreferredCopyWait);
            clock.Advance(ProtocolProviderGateway.PreferredCopyWait);
        }

        var song = Assert.Single((await search.WaitAsync(guard.Token)).Songs);
        builtIn.Answer();
        Assert.Equal("spotiflac-deezer", song.ExternalProvider);
        Assert.Equal("deezer:123", song.ExternalId);
    }

    private static ProtocolProviderGateway ServiceSongGateway(ManualTimeProvider clock, string searchOrder, string streamingOrder,
        params IProviderMetadataCapability[] capabilities)
    {
        var registry = MetadataRegistry(capabilities);
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, capabilities));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry,
                capabilities.Select(capability => registry.GetRequiredCapability<IProviderStreamingCapability>(
                    capability.ProviderId, ProviderCapabilityKind.Streaming)).ToArray()));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Providers:MetadataOrder"] = searchOrder,
            ["Providers:StreamingOrder"] = streamingOrder,
            // The first answer is due after a tenth of a second, so the tests decide which copies are in by then.
            ["Cache:SearchFirstAnswerMilliseconds"] = "100"
        }).Build();
        return new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), configuration,
            timeProvider: clock, audioVerifier: FixtureAudioVerifier.Instance);
    }

    /// <summary>A source listing one song, at once or when <see cref="Answer"/> lets it; a failing one refuses at once.</summary>
    private sealed class GatedServiceSongSource
    {
        private TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedServiceSongSource(string provider, string id, bool answersAtOnce = false, bool fails = false)
        {
            if (answersAtOnce) gate.SetResult();
            var capability = new Mock<IProviderMetadataCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(provider);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            capability.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .Returns(async (ProviderExecutionContext context, ProviderMetadataSearchRequest _) =>
                {
                    if (fails) return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.TransientFailure));
                    await gate.Task.WaitAsync(context.CancellationToken);
                    return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(provider,
                    [
                        new ProviderTrackMetadata(new(provider, ProviderResourceKind.Track, id), ServiceSongTitle,
                            [new("Daft Punk")], albumTitle: "Random Access Memories", duration: TimeSpan.FromSeconds(369))
                    ]));
                });
            Capability = capability.Object;
        }

        public IProviderMetadataCapability Capability { get; }

        public void Reset()
        {
            if (gate.Task.IsCompleted) gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Answer() => gate.TrySetResult();
    }
}
