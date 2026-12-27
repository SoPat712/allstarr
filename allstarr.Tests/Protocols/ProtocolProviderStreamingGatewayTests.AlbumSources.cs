using System.Collections.Immutable;
using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Matching;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task AlbumSourcesKeepTheSearchOrderAndListASourceThatIsCoolingDown()
    {
        // Reading from Deezer is paused, playing from Tidal is, Qobuz has no account and Apple Music has no sign-in.
        string[] order = ["tidal", "deezer", "spotify", "qobuz", "apple-musickit"];
        var capabilities = order.Select(provider => SearchRankingCapability(provider)).ToArray();
        var registry = MetadataRegistry(capabilities);
        ProviderRoutePlan<T> Refusing<T>(ProviderRoutePlan<T> plan, params (string Provider, string Reason)[] refused) where T : class, IProviderCapability =>
            new(plan.Request, plan.Candidates.Where(item => refused.All(entry => entry.Provider != item.Provider.Id)).ToArray(),
                plan.Decision with
                {
                    Candidates = refused.Select(entry => new ProviderRouteCandidateDecision(entry.Provider, null,
                        ProviderRouteDecisionStatus.Rejected, entry.Reason, 1)).ToArray()
                });
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Refusing(MetadataPlan(request, registry,
                    capabilities.Where(capability => request.ProviderPriority.Contains(capability.ProviderId)).ToArray()),
                ("deezer", "circuit-open"), ("qobuz", "account-required")));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Refusing(Plan(request, registry,
                    order.Where(request.ProviderPriority.Contains).Select(provider => registry.GetRequiredCapability<IProviderStreamingCapability>(provider, ProviderCapabilityKind.Streaming)).ToArray()),
                ("tidal", "health-unavailable"), ("qobuz", "account-required"), ("apple-musickit", ProviderError.AppleDownloadSignInRequired().Code)));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Providers:MetadataOrder"] = string.Join(',', order),
            ["Providers:StreamingOrder"] = string.Join(',', order.Reverse())
        }).Build();
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), configuration, audioVerifier: FixtureAudioVerifier.Instance);

        Assert.Equal(
            [new("tidal", true, false), new("deezer", true, false), new("spotify", true, true), new("apple-musickit", false, false)],
            await gateway.GetAlbumSourcesAsync(Context()));

        // A source used only by hand is never read from on the listener's behalf.
        var manual = DisplayPolicyContext(ProtocolKind.Jellyfin, "deezer", ProviderUseMode.ManualOnly);
        Assert.DoesNotContain(await gateway.GetAlbumSourcesAsync(manual), source => source.ProviderId == "deezer");
    }

    [Fact]
    public async Task AStoredAlbumKeepsItsSongsWhenASearchListsItAgainAndACutListIsAskedForAgainSoon()
    {
        var listed = 1;
        var capability = new Mock<IProviderMetadataCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("deezer");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        capability.Setup(item => item.GetAlbumAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderAlbumLookupRequest>()))
            .ReturnsAsync(() => ProviderOutcome<ProviderAlbumMetadata>.Success(new(new("deezer", ProviderResourceKind.Album, "7"), "Album", [new("Artist")],
                trackCount: 2, tracks: Enumerable.Range(1, listed).Select(number => new ProviderTrackMetadata(
                    new("deezer", ProviderResourceKind.Track, $"{number}"), $"Song {number}", [new("Artist")])))));
        var registry = MetadataRegistry(capability.Object);
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, capability.Object));
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), applicationCache: new TestMemoryApplicationCache(),
            timeProvider: clock, audioVerifier: FixtureAudioVerifier.Instance);
        var context = Context();

        // The service cut the album to one of its two songs: used for now, and read again a few minutes later.
        Assert.Single((await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs);
        listed = 2;
        Assert.Single((await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs);
        clock.Advance(TimeSpan.FromMinutes(11));
        await gateway.GetAlbumAsync(context, "deezer", "7");
        for (var attempt = 0; attempt < 100 && (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs.Count < 2; attempt++) await Task.Delay(50);
        Assert.Equal(2, (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs.Count);

        // An artist page's or a search's line of the album doesn't hide the album itself.
        capability.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new("deezer",
                [new(new("deezer", ProviderResourceKind.Album, "7"), "Album", [new("Artist")], trackCount: 2)])));
        await gateway.GetArtistAlbumsAsync(context, "deezer", "9");
        Assert.Equal(2, (await gateway.GetStoredAlbumAsync(context, "deezer", "7"))!.Songs.Count);
    }

    private static (ProtocolProviderGateway Gateway, ManualTimeProvider Clock) StoredAlbumGateway(Func<int> listed, ITrackIdentityService? identities = null,
        Func<string>? titles = null)
    {
        var capability = new Mock<IProviderMetadataCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("deezer");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        capability.Setup(item => item.GetAlbumAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderAlbumLookupRequest>()))
            .ReturnsAsync(() => ProviderOutcome<ProviderAlbumMetadata>.Success(new(new("deezer", ProviderResourceKind.Album, "7"), "Album", [new("Artist")],
                trackCount: 2, tracks: Enumerable.Range(1, listed()).Select(number => new ProviderTrackMetadata(
                    new("deezer", ProviderResourceKind.Track, $"{number}"), $"{titles?.Invoke() ?? "Song"} {number}", [new("Artist")])))));
        var registry = MetadataRegistry(capability.Object);
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, capability.Object));
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        return (new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), applicationCache: new TestMemoryApplicationCache(),
            timeProvider: clock, identities: identities, audioVerifier: FixtureAudioVerifier.Instance), clock);
    }

    [Fact]
    public async Task AStoredAlbumNamesItsSongsAsTheAlbumReadDoes()
    {
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveManyAsync(It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<TrackIdentityLookup> lookups, CancellationToken _) => (IReadOnlyList<TrackIdentityResolution?>)lookups.Select(lookup =>
                new TrackIdentityResolution(Guid.CreateVersion7(), Guid.CreateVersion7(), lookup.ExternalId, ProviderIdentityScope.Catalog, null,
                    ProviderIdentityVerification.Verified, "isrc", 1)
                { PublicId = "ext-allstarr-song-recording" + lookup.ExternalId.Value }).ToArray());
        var (gateway, _) = StoredAlbumGateway(() => 2, identities.Object);
        var context = Context();
        var read = (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs.Select(song => song.Id).ToArray();
        var stored = (await gateway.GetStoredAlbumAsync(context, "deezer", "7"))!.Songs.Select(song => song.Id).ToArray();
        Assert.Equal(read, stored);
    }

    [Fact]
    public async Task AStoredAlbumReadsWhileItsSourceIsDownOnlyWithTheAccountItWasReadWith()
    {
        var capability = new Mock<IProviderMetadataCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("deezer");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        capability.Setup(item => item.GetAlbumAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderAlbumLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderAlbumMetadata>.Success(new(new("deezer", ProviderResourceKind.Album, "7"), "Album", [new("Artist")],
                trackCount: 2, tracks: Enumerable.Range(1, 2).Select(number => new ProviderTrackMetadata(
                    new("deezer", ProviderResourceKind.Track, $"{number}"), $"Song {number}", [new("Artist")])))));
        var registry = new ProviderRegistry([new ProviderRegistration(
            new ProviderDescriptor("deezer", "Deezer", "Test provider", ProviderOrigin.BuiltIn, "1", "1.0",
                [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.Required, "1.0", ["searchTracks", "getTrack"], allowedAccountScopes: [ProviderAccountScope.Personal])],
                new ProviderPermissionDescriptor()), [capability.Object])]);
        var context = Context();
        var listener = context.RequireActor().EffectiveUserId;
        ProviderAccountContext Account(long revision) => new(Guid.Parse("0199a468-3ac7-799c-8f10-914282c0e604"), "deezer",
            ProviderAccountScope.Personal, revision, true, listener);
        var (revision, down) = (1L, false);
        var accounts = new Mock<IProviderRouteAccountResolver>();
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountRequest request, CancellationToken _) =>
                request.Actor.EffectiveUserId == listener ? new ProviderRouteAccountResolution(Account(revision), revision) : null);
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get("deezer", It.IsAny<Guid?>(), ProviderCapabilityKind.Metadata))
            .Returns(() => new ProviderRouteHealthSnapshot(down ? ProviderRouteHealthState.Unavailable : ProviderRouteHealthState.Healthy, down));
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveManyAsync(It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<TrackIdentityLookup> lookups, CancellationToken _) => (IReadOnlyList<TrackIdentityResolution?>)lookups.Select(lookup =>
                new TrackIdentityResolution(Guid.CreateVersion7(), Guid.CreateVersion7(), lookup.ExternalId, ProviderIdentityScope.Catalog, null,
                    ProviderIdentityVerification.Verified, "isrc", 1)
                { PublicId = "ext-allstarr-song-recording" + lookup.ExternalId.Value }).ToArray());
        var router = new ProviderRouter(registry, accounts.Object, health.Object, Mock.Of<IProviderRouteSidecarSource>(), identities.Object);
        var gateway = new ProtocolProviderGateway(router, registry, new HttpClientFactory(), applicationCache: new TestMemoryApplicationCache(),
            identities: identities.Object, audioVerifier: FixtureAudioVerifier.Instance, accounts: accounts.Object);
        var read = (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs.Select(song => song.Id).ToArray();
        Assert.Equal(["ext-allstarr-song-recording1", "ext-allstarr-song-recording2"], read);

        // The source is asked nothing while it is down, and its stored album still reads, with the same song ids.
        down = true;
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.GetAlbumAsync(context, "deezer", "7"));
        Assert.Equal(read, (await gateway.GetStoredAlbumAsync(context, "deezer", "7"))!.Songs.Select(song => song.Id));
        capability.Verify(item => item.GetAlbumAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderAlbumLookupRequest>()), Times.Once);

        // Another listener, or the same one after the account changed, gets nothing read with the old account.
        Assert.Null(await gateway.GetStoredAlbumAsync(Context(), "deezer", "7"));
        revision = 2;
        Assert.Null(await gateway.GetStoredAlbumAsync(context, "deezer", "7"));
    }

    [Fact]
    public async Task AnArtistPageKeepsWhatItsPausedSourceGaveForTheSameAccountOnly()
    {
        ProviderExternalResourceId Id(ProviderResourceKind kind, string value) => new("deezer", kind, value);
        var capability = new Mock<IProviderMetadataCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("deezer");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        capability.Setup(item => item.GetArtistAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderArtistMetadata>.Success(new(Id(ProviderResourceKind.Artist, "9"), "Artist")));
        capability.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new("deezer",
                [new(Id(ProviderResourceKind.Album, "7"), "Album", [new("Artist")], trackCount: 2)])));
        capability.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                [new(Id(ProviderResourceKind.Track, "1"), "Clean song", [new("Artist")], isExplicit: false),
                 new(Id(ProviderResourceKind.Track, "2"), "Explicit song", [new("Artist")], isExplicit: true)])));
        var registry = new ProviderRegistry([new ProviderRegistration(
            new ProviderDescriptor("deezer", "Deezer", "Test provider", ProviderOrigin.BuiltIn, "1", "1.0",
                [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.Required, "1.0", ["searchTracks", "getTrack"], allowedAccountScopes: [ProviderAccountScope.Personal])],
                new ProviderPermissionDescriptor()), [capability.Object])]);
        var context = Context();
        var listener = context.RequireActor().EffectiveUserId;
        var (revision, connected, paused) = (1L, true, false);
        var accounts = new Mock<IProviderRouteAccountResolver>();
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountRequest request, CancellationToken _) => connected && request.Actor.EffectiveUserId == listener
                ? new ProviderRouteAccountResolution(new(Guid.Parse("0199a468-3ac7-799c-8f10-914282c0e604"), "deezer",
                    ProviderAccountScope.Personal, revision, true, listener), revision) : null);
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get("deezer", It.IsAny<Guid?>(), ProviderCapabilityKind.Metadata))
            .Returns(() => new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy, paused));
        var router = new ProviderRouter(registry, accounts.Object, health.Object, Mock.Of<IProviderRouteSidecarSource>(), Mock.Of<ITrackIdentityService>());
        var gateway = new ProtocolProviderGateway(router, registry, new HttpClientFactory(), applicationCache: new TestMemoryApplicationCache(),
            audioVerifier: FixtureAudioVerifier.Instance, accounts: accounts.Object);
        ProtocolExecutionContext With(string filter, params string[] off) => context with
        {
            Policy = new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet.Create(off), AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = listener, Preferences = new(filter) }
        };
        await gateway.GetArtistAsync(context, "deezer", "9");
        await gateway.GetArtistAlbumsAsync(context, "deezer", "9");
        Assert.Equal(2, (await gateway.GetArtistTracksAsync(context, "deezer", "9")).Count);

        paused = true;
        Assert.Equal("Artist", (await gateway.GetArtistAsync(context, "deezer", "9"))?.Name);
        Assert.Equal("Album", Assert.Single(await gateway.GetArtistAlbumsAsync(context, "deezer", "9")).Title);
        Assert.Equal(["Clean song", "Explicit song"], (await gateway.GetArtistTracksAsync(context, "deezer", "9")).Select(song => song.Title));
        Assert.Equal("Clean song", Assert.Single(await gateway.GetArtistTracksAsync(With("CleanOnly"), "deezer", "9")).Title);
        capability.Verify(item => item.GetArtistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()), Times.Once);

        // Nothing is kept for a page that was never read, a source that was switched off, another listener, or an account
        // that changed or was removed.
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.GetArtistAsync(context, "deezer", "10"));
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.GetArtistTracksAsync(With("All", "deezer"), "deezer", "9"));
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.GetArtistTracksAsync(Context(), "deezer", "9"));
        revision = 2;
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.GetArtistTracksAsync(context, "deezer", "9"));
        (revision, connected) = (1, false);
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.GetArtistTracksAsync(context, "deezer", "9"));
    }

    [Fact]
    public async Task ACutShortRefreshNeverReplacesAWholeList()
    {
        var listed = 2;
        var titles = "Song";
        var (gateway, clock) = StoredAlbumGateway(() => listed, titles: () => titles);
        var context = Context();
        Assert.Equal(2, (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs.Count);
        listed = 1;
        clock.Advance(TimeSpan.FromHours(25));
        await gateway.GetAlbumAsync(context, "deezer", "7");
        await Task.Delay(1000);
        Assert.Equal(2, (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs.Count);
        Assert.Equal(2, (await gateway.GetStoredAlbumAsync(context, "deezer", "7"))!.Songs.Count);

        // The service is asked again a few minutes later, and its next whole list is used.
        listed = 2;
        titles = "New song";
        clock.Advance(TimeSpan.FromMinutes(11));
        var title = "";
        for (var attempt = 0; attempt < 100 && title != "New song 1"; attempt++)
        {
            title = (await gateway.GetAlbumAsync(context, "deezer", "7"))!.Songs[0].Title;
            await Task.Delay(50);
        }
        Assert.Equal("New song 1", title);
    }

    [Fact]
    public async Task SongsHiddenFromACleanOnlyListenerAreNotACutShortList()
    {
        var (gateway, _) = StoredAlbumGateway(() => 2);
        var context = Context();
        context = context with
        {
            Policy = new EffectiveProviderPolicySnapshot(
                ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = context.RequireActor().EffectiveUserId, Preferences = new("CleanOnly") }
        };
        var album = (await gateway.GetAlbumAsync(context, "deezer", "7"))!;
        Assert.Empty(album.Songs);
        Assert.False(Core.Music.ServiceAlbumReads.IsPartial(album), $"says {album.SongCount}, lists {album.Songs.Count}: read as cut short");
    }
}
