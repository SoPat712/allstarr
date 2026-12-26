using System.Collections.Immutable;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Theory]
    [InlineData(ProviderUseMode.Automatic, true)]
    [InlineData(ProviderUseMode.ManualOnly, true)]
    [InlineData(ProviderUseMode.Off, false)]
    public async Task SearchStreamAsksOnlyTheNamedServiceUnlessItIsOff(ProviderUseMode mode, bool answers)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var named = DelayedSearchProvider("artistgrid", clock, TimeSpan.Zero);
        // Would hold the stream for its whole budget if it were asked.
        var other = DelayedSearchProvider("deezer", clock, TimeSpan.FromHours(1));
        var gateway = SourcesGateway(clock, mode, null, true, named.Object, other.Object);
        var batches = new List<(string Provider, SearchResult Result)>();

        var late = await gateway.StreamSearchAsync(Context() with { SearchSources = new HashSet<string> { "artistgrid" } }, "track", 10,
            true, true, true, false, (provider, result, _, _) => { batches.Add((provider, result)); return Task.CompletedTask; })
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(late);
        if (answers) Assert.Single(Assert.Single(batches, batch => batch.Provider == "artistgrid").Result.Songs);
        else Assert.Empty(batches);
        VerifySearchCount(named, "songs", answers ? 1 : 0);
        foreach (var kind in new[] { "songs", "albums", "artists" }) VerifySearchCount(other, kind, 0);
    }

    [Fact]
    public async Task SearchStreamAsksNobodyWhenNoNamedServiceIsKnown()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var other = DelayedSearchProvider("deezer", clock, TimeSpan.Zero);
        var gateway = SourcesGateway(clock, ProviderUseMode.Automatic, null, true, other.Object);

        var late = await gateway.StreamSearchAsync(Context() with { SearchSources = new HashSet<string> { "not-installed" } }, "track", 10,
            true, true, true, true, (_, _, _, _) => throw new InvalidOperationException("Nothing was asked.")).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(late);
        VerifySearchCount(other, "songs", 0);
    }

    [Theory]
    [InlineData(ProviderUseMode.ManualOnly, "artistgrid", true, 1)]
    [InlineData(ProviderUseMode.ManualOnly, null, true, 0)]
    [InlineData(ProviderUseMode.Automatic, "not-installed", true, 0)]
    [InlineData(ProviderUseMode.Off, "artistgrid", true, 0)]
    // The only account is another listener's own.
    [InlineData(ProviderUseMode.Automatic, "artistgrid", false, 0)]
    public async Task SearchStreamAsksAManualOnlyServiceForPlaylistsOnlyWhenItIsNamed(ProviderUseMode mode, string? name, bool account, int asked)
    {
        var playlists = SourcesPlaylists("artistgrid");
        var gateway = SourcesGateway(new ManualTimeProvider(DateTimeOffset.UtcNow), mode, playlists.Object, account);
        var found = new List<ExternalPlaylist>();

        await gateway.StreamSearchAsync(name == null ? Context() : Context() with { SearchSources = new HashSet<string> { name } }, "say now", 10,
            false, false, false, true, (_, _, items, _) => { found.AddRange(items); return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(asked, found.Count);
        playlists.Verify(item => item.SearchPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistSearchRequest>()), Times.Exactly(asked));
    }

    private static Mock<IProviderPlaylistCapability> SourcesPlaylists(string id)
    {
        var playlists = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        playlists.SetupGet(item => item.ProviderId).Returns(id);
        playlists.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        playlists.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(new(id,
                [new(new(id, ProviderResourceKind.Playlist, "1"), "Say Now", new("owner", "Curator"), "revision")])));
        return playlists;
    }

    // The real router, so a service's use mode is checked as it is for a listener.
    private static ProtocolProviderGateway SourcesGateway(ManualTimeProvider clock, ProviderUseMode artistGrid,
        IProviderPlaylistCapability? playlists, bool account, params IProviderMetadataCapability[] metadata)
    {
        var registry = playlists == null ? MetadataRegistry(metadata) : new ProviderRegistry([new(
            new(playlists.ProviderId, playlists.ProviderId, "Playlist fixture", ProviderOrigin.BuiltIn, "1", "1",
                [new(ProviderCapabilityKind.Playlist, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.Required,
                    "1", ["getUserPlaylists", "getPlaylistTracks", "searchPlaylists"], [ProviderAccountScope.Shared])], new()), [playlists])]);
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        var resolving = accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()));
        if (account) resolving.ReturnsAsync((ProviderRouteAccountRequest request, CancellationToken _) =>
            new ProviderRouteAccountResolution(new(Guid.NewGuid(), request.ProviderId, ProviderAccountScope.Shared, 1), 1));
        else resolving.ThrowsAsync(new ProviderAccountAudienceDeniedException());
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((Guid user, CancellationToken _) =>
            new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = user, ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("artistgrid", artistGrid) });
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
            .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy, false));
        var router = new ProviderRouter(registry, accounts.Object, health.Object,
            Mock.Of<IProviderRouteSidecarSource>(MockBehavior.Strict), Mock.Of<ITrackIdentityService>(MockBehavior.Strict), effectivePolicies: policies.Object);
        return new(router, registry, new HttpClientFactory(), applicationCache: new TestMemoryApplicationCache(), timeProvider: clock,
            effectivePolicies: policies.Object);
    }
}
