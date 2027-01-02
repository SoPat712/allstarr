using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Operations;
using System.Text.Json;
using Moq;

namespace allstarr.Tests;

public sealed class ProtocolPlaylistGatewayTests
{
    [Fact]
    public async Task PlaylistSearchSharesMergedAndStreamedFetchesAndCachesIdenticalContent()
    {
        var user = Guid.NewGuid();
        var context = Context(ProtocolKind.Jellyfin, user);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistSearchRequest>()))
            .Returns(() => { entered.TrySetResult(); return release.Task; });
        var descriptor = Descriptor(true);
        var account = new ProviderAccountContext(Guid.NewGuid(), "spotify", ProviderAccountScope.Personal, 1, ownerUserId: user);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, descriptor, capability.Object, account));
        using var cache = new MemoryApplicationCache(new SystemPlatformClock());
        var gateway = new ProtocolProviderGateway(router.Object, Registry(descriptor, capability.Object),
            new Mock<IHttpClientFactory>(MockBehavior.Strict).Object, applicationCache: cache);
        var merged = gateway.SearchPlaylistsAsync(context, "road", 10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string? streamed = null;
        var stream = gateway.StreamSearchAsync(context, "road", 10, false, false, false, true,
            (_, _, playlists, _) => { streamed = JsonSerializer.Serialize(playlists); return Task.CompletedTask; });
        release.SetResult(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(new("spotify", [PlaylistSummary()])));
        var original = await merged.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(await stream.WaitAsync(TimeSpan.FromSeconds(5)));
        var expected = JsonSerializer.Serialize(original);
        Assert.Equal(expected, streamed);
        original[0].Name = "Changed";
        Assert.Equal(expected, JsonSerializer.Serialize(await gateway.SearchPlaylistsAsync(context, "road", 10)));
        capability.Verify(item => item.SearchPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistSearchRequest>()), Times.Once);
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task CleanOnlyProviderPlaylistUsesCleanCounterpartIdentityAndKeepsOccurrences(ProtocolKind protocol)
    {
        var user = Guid.CreateVersion7();
        var context = Context(protocol, user) with
        {
            Policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                System.Collections.Immutable.ImmutableDictionary<ProviderCapabilityKind, System.Collections.Immutable.ImmutableArray<string>>.Empty,
                System.Collections.Immutable.ImmutableHashSet<string>.Empty, "Lossless", 0.07)
            { UserId = user, Preferences = new("CleanOnly") }
        };
        var explicitId = new ProviderExternalResourceId("spotify", ProviderResourceKind.Track, "explicit");
        var cleanId = new ProviderExternalResourceId("spotify", ProviderResourceKind.Track, "clean");
        var unknownId = new ProviderExternalResourceId("spotify", ProviderResourceKind.Track, "unknown");
        var source = new ProviderTrackMetadata(explicitId, "Track", [new("Artist")], albumTitle: "Album", duration: TimeSpan.FromSeconds(180), explicitContentLyrics: 1);
        var clean = new ProviderTrackMetadata(cleanId, "Track (Clean)", [new("Artist")], albumTitle: "Album", duration: TimeSpan.FromSeconds(180), explicitContentLyrics: 3);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Success(new(PlaylistSummary(),
                new ProviderPage<ProviderPlaylistTrack>("spotify", [new(0, explicitId, metadata: source), new(1, cleanId, metadata: clean),
                    new(2, unknownId, metadata: new(unknownId, "Unknown", [new("Artist")]))]))));
        var descriptor = Descriptor(true);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, descriptor, capability.Object,
                new ProviderAccountContext(Guid.CreateVersion7(), "spotify", ProviderAccountScope.Personal, 1, ownerUserId: user)));
        var tracks = await Gateway(router.Object, Registry(descriptor, capability.Object)).GetPlaylistTracksAsync(context, "spotify", "playlist-1");
        Assert.Equal(new[] { "ext-spotify-song-clean", "ext-spotify-song-clean" }, tracks.Select(item => item.Id));
        Assert.Equal("ext-spotify-song-explicit", tracks[0].OriginalItemId);
        Assert.Null(tracks[1].OriginalItemId);
        Assert.Equal(1, source.ExplicitContentLyrics);
        Assert.NotEqual(tracks[0].Id, tracks[0].OriginalItemId);
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task PlaylistSearch_UsesResolvedActorAccountAndDoesNotQueryLegacyProviders(
        ProtocolKind protocolKind)
    {
        var user = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var context = Context(protocolKind, user);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.SearchPlaylistsAsync(
                It.Is<ProviderExecutionContext>(execution =>
                    execution.Actor.EffectiveUserId == user &&
                    execution.Account != null && execution.Account.AccountId == accountId),
                It.Is<ProviderPlaylistSearchRequest>(request => request.Query == "road")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(new(
                "spotify",
                [PlaylistSummary()])));
        var descriptor = Descriptor(hasImplementation: true);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(
                request,
                descriptor,
                capability.Object,
                new ProviderAccountContext(
                    accountId, "spotify", ProviderAccountScope.Personal, 1,
                    ownerUserId: user)));
        var gateway = Gateway(router.Object, Registry(descriptor, capability.Object));

        var result = await gateway.SearchPlaylistsAsync(context, "road", 10);

        var playlist = Assert.Single(result);
        Assert.Equal("Playlist", playlist.Name);
        Assert.Equal(420, playlist.Duration);
        Assert.Equal(new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc), playlist.CreatedDate);
        capability.VerifyAll();
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task PlaylistSearch_ReturnsEmptyWhileLegacyExternalPlaylistsAreDisabled(
        ProtocolKind protocolKind)
    {
        var user = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var context = Context(protocolKind, user);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.SearchPlaylistsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderPlaylistSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Failure(
                new(ProviderErrorKind.AccountNeedsReauthentication)));
        var descriptor = Descriptor(hasImplementation: true);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(
                request,
                descriptor,
                capability.Object,
                new ProviderAccountContext(
                    accountId, "spotify", ProviderAccountScope.Personal, 1,
                    ownerUserId: user)));
        var gateway = Gateway(router.Object, Registry(descriptor, capability.Object));

        var playlists = await gateway.SearchPlaylistsAsync(context, "road", 10);

        Assert.Empty(playlists);
        capability.VerifyAll();
    }

    [Theory]
    [InlineData("apple-download", false)]
    [InlineData("applemusic", false)]
    [InlineData("apple-download", true)]
    public async Task PlaylistRead_ResolvesPublicProviderAliasesBeforeAddressingTheAdapter(
        string publicProviderId, bool summaryOnly)
    {
        var user = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var context = Context(ProtocolKind.Jellyfin, user);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("apple-musickit");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.GetPlaylistTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderPlaylistTracksRequest>(request =>
                    request.PlaylistId.ProviderId == "apple-musickit" &&
                    request.PlaylistId.Value == "pl.catalog")))
            .ReturnsAsync(PlaylistPage());
        var descriptor = Descriptor(hasImplementation: true, providerId: "apple-musickit");
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(
                request,
                descriptor,
                capability.Object,
                new ProviderAccountContext(
                    accountId, "apple-musickit", ProviderAccountScope.Personal, 1,
                    ownerUserId: user)));
        var gateway = Gateway(router.Object, Registry(descriptor, capability.Object));

        if (summaryOnly)
            Assert.NotNull(await gateway.GetPlaylistAsync(context, publicProviderId, "pl.catalog"));
        else
            Assert.Single(await gateway.GetPlaylistTracksAsync(context, publicProviderId, "pl.catalog"));
        capability.VerifyAll();
    }

    [Fact]
    public async Task PlaylistRead_StopsWhenTheServiceNeverEnds()
    {
        var user = Guid.CreateVersion7();
        var capability = new Mock<IProviderPlaylistCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        var page = PlaylistPage().RequireValue();
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Success(
                new(page.Playlist, new(page.Tracks.ProviderId, page.Tracks.Items, "again"))));
        var descriptor = Descriptor(hasImplementation: true);
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, descriptor, capability.Object,
                new ProviderAccountContext(Guid.CreateVersion7(), "spotify", ProviderAccountScope.Personal, 1, ownerUserId: user)));

        await Assert.ThrowsAsync<HttpRequestException>(() => Gateway(router.Object, Registry(descriptor, capability.Object))
            .GetPlaylistTracksAsync(Context(ProtocolKind.Jellyfin, user), "spotify", "playlist-1"));

        capability.Verify(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task PlaylistRead_UsesExactResolvedActorAccountAndNeverLegacy(ProtocolKind protocolKind)
    {
        var user = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var context = Context(protocolKind, user);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.GetPlaylistTracksAsync(
                It.Is<ProviderExecutionContext>(execution =>
                    execution.Actor.EffectiveUserId == user &&
                    execution.Account != null && execution.Account.AccountId == accountId),
                It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(PlaylistPage());

        var descriptor = Descriptor(hasImplementation: true);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(
                request,
                descriptor,
                capability.Object,
                new ProviderAccountContext(
                    accountId, "spotify", ProviderAccountScope.Personal, 1,
                    ownerUserId: user)));
        var gateway = Gateway(router.Object, Registry(descriptor, capability.Object));

        var result = await gateway.GetPlaylistTracksAsync(context, "spotify", "playlist-1");

        var track = Assert.Single(result);
        Assert.Equal("Track", track.Title);
        Assert.Equal("ext-spotify-song-track-1", track.Id);
        Assert.Equal("ext-spotify-album-album-1", track.AlbumId);
        Assert.Equal("ext-spotify-artist-artist-1", track.ArtistId);
        Assert.Equal(["ext-spotify-artist-artist-1"], track.ArtistIds);
        Assert.Equal("https://images.example.test/album-1.webp", track.CoverArtUrl);
        Assert.Equal(7, track.Track);
        Assert.Equal(2024, track.Year);
        Assert.Equal("Electronic", track.Genre);
        capability.VerifyAll();
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task PlaylistArtwork_UsesTheSelectedTypedCapability(ProtocolKind protocolKind)
    {
        var user = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var context = Context(protocolKind, user);
        var artworkBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.GetPlaylistTracksAsync(
                It.Is<ProviderExecutionContext>(execution =>
                    execution.Actor.EffectiveUserId == user &&
                    execution.Account != null && execution.Account.AccountId == accountId),
                It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(PlaylistPage(includeArtwork: true));
        capability.Setup(item => item.ResolveArtworkAsync(
                It.Is<ProviderExecutionContext>(execution =>
                    execution.Account != null && execution.Account.AccountId == accountId),
                It.Is<ProviderPlaylistArtworkRequest>(request =>
                    request.Artwork.ResourceId!.Value == "playlist-1" && request.MaximumBytes == 64)))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistArtwork>.Success(
                new(artworkBytes, "image/jpeg")));
        var descriptor = Descriptor(hasImplementation: true);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(
                request,
                descriptor,
                capability.Object,
                new ProviderAccountContext(
                    accountId, "spotify", ProviderAccountScope.Personal, 1,
                    ownerUserId: user)));
        var gateway = Gateway(router.Object, Registry(descriptor, capability.Object));

        var result = await gateway.ResolvePlaylistArtworkAsync(
            context, "spotify", "playlist-1", maximumBytes: 64);

        Assert.NotNull(result);
        Assert.Equal(artworkBytes, result.Bytes);
        Assert.Equal("image/jpeg", result.ContentType);
        capability.VerifyAll();
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task PlaylistRead_RejectsUnavailableUserRouteWithoutCrossUserLegacyFallback(
        ProtocolKind protocolKind)
    {
        var context = Context(protocolKind, Guid.CreateVersion7());
        var descriptor = Descriptor(hasImplementation: true);
        var registeredCapability = new Mock<IProviderPlaylistCapability>();
        registeredCapability.SetupGet(item => item.ProviderId).Returns("spotify");
        registeredCapability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => new ProviderRoutePlan<IProviderPlaylistCapability>(
                request,
                [],
                new ProviderRouteDecisionRecord(
                    request.CorrelationId,
                    ProviderCapabilityKind.Playlist,
                    null,
                    null,
                    [new("spotify", null, ProviderRouteDecisionStatus.Rejected, "account-not-authorized", 0)])));
        var gateway = Gateway(router.Object, Registry(descriptor, registeredCapability.Object));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            gateway.GetPlaylistAsync(context, "spotify", "playlist-1"));

    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task UnresolvedPrincipal_CannotProbeOrReadProviderPlaylists(
        ProtocolKind protocolKind)
    {
        var context = new ProtocolExecutionContext(
            protocolKind,
            "backend",
            "principal",
            null,
            "playlist-unresolved",
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationToken.None);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        var capability = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        var gateway = Gateway(router.Object,
            Registry(Descriptor(hasImplementation: true), capability.Object));

        Assert.Empty(await gateway.SearchPlaylistsAsync(context, "private", 10));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            gateway.GetPlaylistAsync(context, "spotify", "playlist-1"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            gateway.GetPlaylistTracksAsync(context, "spotify", "playlist-1"));

        router.VerifyNoOtherCalls();
    }

    private static ProtocolProviderGateway Gateway(
        IProviderRouter router,
        IProviderRegistry registry) => new(
        router,
        registry,
        new Mock<IHttpClientFactory>(MockBehavior.Strict).Object);

    private static ProtocolExecutionContext Context(
        ProtocolKind protocol,
        Guid user)
    {
        var backend = protocol.ToString().ToLowerInvariant();
        return new(
            protocol,
            "backend",
            "principal",
            new AllstarrPrincipal(user, backend, "backend", "principal", "User", false),
            "playlist-test",
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationToken.None);
    }

    private static ProviderOutcome<ProviderPlaylistTrackPage> PlaylistPage(bool includeArtwork = false)
    {
        var trackId = new ProviderExternalResourceId(
            "spotify", ProviderResourceKind.Track, "track-1");
        var summary = PlaylistSummary(includeArtwork);
        var metadata = new ProviderTrackMetadata(
            trackId,
            "Track",
            [new ProviderArtistCredit(
                "Artist",
                new ProviderExternalResourceId("spotify", ProviderResourceKind.Artist, "artist-1"))],
            new ProviderExternalResourceId("spotify", ProviderResourceKind.Album, "album-1"),
            "Album",
            artwork: new ProviderArtworkReference(
                publicUri: new Uri("https://images.example.test/album-1.webp")),
            trackNumber: 7,
            year: 2024,
            genre: "Electronic");
        return ProviderOutcome<ProviderPlaylistTrackPage>.Success(new(
            summary,
            new ProviderPage<ProviderPlaylistTrack>(
                "spotify", [new ProviderPlaylistTrack(0, trackId, metadata: metadata)])));
    }

    private static ProviderPlaylistSummary PlaylistSummary(bool includeArtwork = false)
    {
        var id = new ProviderExternalResourceId(
            "spotify", ProviderResourceKind.Playlist, "playlist-1");
        return new(
            id,
            "Playlist",
            new ProviderPlaylistOwner("owner"),
            "revision",
            artwork: includeArtwork ? new ProviderArtworkReference(id, revision: "revision") : null,
            durationSeconds: 420,
            createdDate: new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc));
    }

    private static ProviderRoutePlan<IProviderPlaylistCapability> Plan(
        ProviderRouteRequest request,
        ProviderDescriptor provider,
        IProviderPlaylistCapability capability,
        ProviderAccountContext account)
    {
        var descriptor = provider.Capabilities.Single();
        var execution = new ProviderExecutionContext(
            request.Actor,
            provider.Id,
            account,
            request.Policy,
            request.OperationId,
            request.CorrelationId,
            request.Deadline,
            request.CancellationToken);
        var candidate = new ProviderRouteCandidate<IProviderPlaylistCapability>(
            0, provider, descriptor, capability, execution, null);
        return new(
            request,
            [candidate],
            new ProviderRouteDecisionRecord(
                request.CorrelationId,
                ProviderCapabilityKind.Playlist,
                provider.Id,
                account.AccountId,
                [new(provider.Id, account.AccountId, ProviderRouteDecisionStatus.Accepted, "selected", 0)]));
    }

    private static IProviderRegistry Registry(
        ProviderDescriptor descriptor,
        IProviderPlaylistCapability? capability = null) => new ProviderRegistry([
        new ProviderRegistration(descriptor, capability == null ? [] : [capability])
    ]);

    private static ProviderDescriptor Descriptor(bool hasImplementation, string providerId = "spotify") => new(
        providerId,
        "Spotify",
        "Spotify test provider",
        ProviderOrigin.BuiltIn,
        "1",
        "1.0",
        [new ProviderCapabilityDescriptor(
            ProviderCapabilityKind.Playlist,
            ProviderCapabilitySupportState.Supported,
            ProviderAccountRequirement.Required,
            "1.0",
            hasImplementation ? ["getUserPlaylists", "searchPlaylists", "getPlaylistTracks"] : [],
            [ProviderAccountScope.Personal])],
        new ProviderPermissionDescriptor());
}
