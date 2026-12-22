using System.Net;
using System.Net.Http.Headers;
using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Theory]
    [InlineData("apple-download-sign-in-required", "Apple download needs sign-in.", LogLevel.Warning)]
    // No Apple account at all: Apple downloads were never set up, so the refusal is no warning.
    [InlineData("account-required", "Apple download needs sign-in.", LogLevel.Debug)]
    [InlineData("apple-download-gateway-update-required", "Apple download gateway needs an update.", LogLevel.Warning)]
    public async Task MissingAppleSessionReportsServiceUnavailableWithSignInReason(string reason, string message, LogLevel level)
    {
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => new ProviderRoutePlan<IProviderStreamingCapability>(
                request, [], new(request.CorrelationId, request.Capability, null, null,
                    [new("apple-musickit", null, ProviderRouteDecisionStatus.Rejected,
                        reason, 0)])));
        var logged = new GatewayLog();
        var gateway = new ProtocolProviderGateway(router.Object, MetadataRegistry(), new HttpClientFactory(), logger: logged,
            audioVerifier: FixtureAudioVerifier.Instance);

        var error = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => gateway.OpenStreamAsync(
            Context(), "apple-download", "1881685399", ProviderAudioQuality.Any, null));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(message, error.Message);
        Assert.Equal(level, Assert.Single(logged.Entries, entry => entry.Message.StartsWith("Apple download", StringComparison.Ordinal)).Level);
    }

    [Theory]
    [InlineData("account-required", true)]
    [InlineData("account-disabled", true)]
    [InlineData("account-stale", true)]
    [InlineData("provider-disabled", true)]
    [InlineData("manual-selection-required", true)]
    [InlineData("transient-failure", true)]
    [InlineData("account-not-authorized", false)]
    [InlineData("account-scope-denied", false)]
    [InlineData("provider-not-allowed", false)]
    [InlineData("explicit-content-denied", false)]
    public async Task OpenStream_ASongNoSourceCanPlayIsUnavailable_WhileARefusedListenerIsStillDenied(string reason, bool unavailable)
    {
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => new ProviderRoutePlan<IProviderStreamingCapability>(
                request, [], new(request.CorrelationId, request.Capability, null, null,
                    [new("deezer", null, ProviderRouteDecisionStatus.Rejected, reason, 0)])));
        var gateway = new ProtocolProviderGateway(router.Object, MetadataRegistry(), new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => gateway.OpenStreamAsync(
            Context(), "deezer", "3135556", ProviderAudioQuality.Any, null));

        var subsonic = allstarr.Filters.SubsonicExceptionFilter.Map(error);
        var jellyfin = allstarr.Controllers.JellyfinController.MapExternalStreamException(error);
        if (unavailable)
        {
            // An account that is off or missing, or a source that is off or unwell, is no authorization failure.
            Assert.IsType<ProtocolProviderUnavailableException>(error);
            Assert.Equal((0, "No source can play this song right now.", 503), subsonic);
            Assert.Equal((503, "No source can play this song right now."), jellyfin);
        }
        else
        {
            Assert.IsType<UnauthorizedAccessException>(error);
            Assert.Equal((50, 403), (subsonic.Code, subsonic.StatusCode));
            Assert.Equal(403, jellyfin.statusCode);
        }
    }

    [Theory]
    [InlineData("circuit-open", true)]
    [InlineData("health-degraded", true)]
    [InlineData("rate-limit-budget-exhausted", true)]
    [InlineData("sidecar-not-ready", true)]
    [InlineData("account-required", false)]
    [InlineData("provider-disabled", false)]
    [InlineData("manual-selection-required", false)]
    public async Task OpenStream_SaysWhenToAskAgainOnlyWhenTheCauseClearsByItself(string reason, bool clears)
    {
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => new ProviderRoutePlan<IProviderStreamingCapability>(
                request, [], new(request.CorrelationId, request.Capability, null, null,
                    [new("deezer", null, ProviderRouteDecisionStatus.Rejected, reason, 0)])));
        var gateway = new ProtocolProviderGateway(router.Object, MetadataRegistry(), new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var error = await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() => gateway.OpenStreamAsync(
            Context(), "deezer", "3135556", ProviderAudioQuality.Any, null));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(clears ? ProtocolProviderGateway.TransientRetryAfter : null, error.RetryAfter);
        Assert.Equal(!clears, error.Lasting);
    }

    private sealed class GatewayLog : ILogger<ProtocolProviderGateway>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    [Theory]
    [InlineData("account-personal-to-another-listener")]
    [InlineData("account-scope-denied")]
    public async Task PrivateAppleAccountExplainsHouseholdAccess(string reason)
    {
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => new ProviderRoutePlan<IProviderStreamingCapability>(
                request, [], new(request.CorrelationId, request.Capability, null, null,
                    [new("apple-musickit", null, ProviderRouteDecisionStatus.Rejected, reason, 0)])));
        var gateway = new ProtocolProviderGateway(router.Object, MetadataRegistry(), new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);
        var error = await Assert.ThrowsAsync<ProtocolProviderAccountAccessException>(() => gateway.OpenStreamAsync(
            Context(), "apple-download", "1881685399", ProviderAudioQuality.Any, null));
        Assert.Equal("This song plays from another listener's Apple Music account. Ask an administrator to share it.", error.Message);
        var jellyfin = allstarr.Controllers.JellyfinController.MapExternalStreamException(error);
        var subsonic = allstarr.Filters.SubsonicExceptionFilter.Map(error);
        Assert.Equal(403, jellyfin.statusCode);
        Assert.Equal(error.Message, jellyfin.errorMessage);
        Assert.Equal(403, subsonic.StatusCode);
        Assert.Equal(error.Message, subsonic.Message);
    }

    [Fact]
    public async Task OpenStream_ActorlessContextCannotOpenProviderStream()
    {
        var gateway = new ProtocolProviderGateway(
            Mock.Of<IProviderRouter>(MockBehavior.Strict),
            new ProviderRegistry([]),
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);
        var context = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin,
            "backend",
            "api-key",
            null,
            "stream-test",
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationToken.None);

        Assert.Null(await gateway.OpenStreamAsync(
            context, "deezer", "track-1", ProviderAudioQuality.Any, null));
    }

    [Fact]
    public async Task PlayableSearch_OnlyQueriesTracksAndIsolatesProviderFailures()
    {
        var failing = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        failing.SetupGet(item => item.ProviderId).Returns("apple-musickit");
        failing.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        failing.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request => request.Query == "Track Artist")))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        var healthy = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        healthy.SetupGet(item => item.ProviderId).Returns("deezer");
        healthy.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        healthy.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request => request.Query == "Track Artist")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(
                "deezer",
                [
                    new ProviderTrackMetadata(
                        new("deezer", ProviderResourceKind.Track, "track-1"),
                        "Track",
                        [new("Artist")],
                        bitrate: 320_000),
                    new ProviderTrackMetadata(
                        new("musicbrainz", ProviderResourceKind.Track, "metadata-only"),
                        "Metadata only",
                        [new("Artist")])
                ])));
        var registry = MetadataRegistry(failing.Object, healthy.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                Plan(request, registry, registry.GetRequiredCapability<IProviderStreamingCapability>("apple-musickit", ProviderCapabilityKind.Streaming),
                    registry.GetRequiredCapability<IProviderStreamingCapability>("deezer", ProviderCapabilityKind.Streaming)));
        router.Setup(item => item.PlanAsync<IProviderDownloadCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                EmptyPlan<IProviderDownloadCapability>(request));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(
                It.Is<ProviderRouteRequest>(request =>
                    request.Capability == ProviderCapabilityKind.Metadata &&
                    request.ProviderPriority.SequenceEqual(new[] { "apple-musickit", "deezer" }))))
            .ReturnsAsync((ProviderRouteRequest request) =>
                MetadataPlan(request, registry, failing.Object, healthy.Object));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var songs = await gateway.SearchPlayableSongsAsync(Context(), "Track Artist", 10);

        var song = Assert.Single(songs);
        Assert.Equal("track-1", song.ExternalId);
        Assert.Equal(320_000, song.Bitrate);
        failing.VerifyAll();
        healthy.VerifyAll();
    }

    [Fact]
    public async Task PlayableSearch_DoesNotTreatDownloadOnlyProviderAsStreamable()
    {
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("download-only");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var download = new Mock<IProviderDownloadCapability>(MockBehavior.Strict);
        download.SetupGet(item => item.ProviderId).Returns("download-only");
        download.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Download);
        var registry = new ProviderRegistry([
            new ProviderRegistration(
                new ProviderDescriptor(
                    "download-only",
                    "Download only",
                    "Fixture provider",
                    ProviderOrigin.BuiltIn,
                    "1",
                    "1",
                    [
                        new ProviderCapabilityDescriptor(
                            ProviderCapabilityKind.Metadata,
                            ProviderCapabilitySupportState.Supported,
                            ProviderAccountRequirement.None,
                            "1",
                            ["searchTracks", "getTrack"]),
                        new ProviderCapabilityDescriptor(
                            ProviderCapabilityKind.Download,
                            ProviderCapabilitySupportState.Supported,
                            ProviderAccountRequirement.None,
                            "1",
                            ["checkAvailability", "download"])
                    ],
                    new ProviderPermissionDescriptor()),
                [metadata.Object, download.Object])
        ]);
        var gateway = new ProtocolProviderGateway(
            Mock.Of<IProviderRouter>(MockBehavior.Strict),
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        Assert.Empty(await gateway.SearchPlayableSongsAsync(
            Context(), "Track Artist", 10));
    }

    [Fact]
    public async Task MetadataSearch_RestrictsTheRouteToTheRequestedProvider()
    {
        var deezer = new Mock<IProviderMetadataCapability>();
        deezer.SetupGet(item => item.ProviderId).Returns("deezer");
        deezer.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var qobuz = new Mock<IProviderMetadataCapability>();
        qobuz.SetupGet(item => item.ProviderId).Returns("qobuz");
        qobuz.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var registry = MetadataRegistry(deezer.Object, qobuz.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(
                It.Is<ProviderRouteRequest>(request =>
                    request.ProviderPriority.SequenceEqual(new[] { "deezer" }))))
            .ReturnsAsync((ProviderRouteRequest request) =>
                EmptyPlan<IProviderMetadataCapability>(request));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                EmptyPlan<IProviderStreamingCapability>(request));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var result = await gateway.SearchAsync(
            Context(), "Track Artist", 10, 0, 0, "deezer");

        Assert.Empty(result.Songs);
        router.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataSearch_DoesNotPublishSongsWithoutAPlayableRoute(bool unlinkedPrincipal)
    {
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("metadata-only");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        metadata.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(
                "metadata-only",
                [new ProviderTrackMetadata(
                    new("metadata-only", ProviderResourceKind.Track, "track-1"),
                    "Track",
                    [new("Artist")])])));
        var registry = new ProviderRegistry([
            new ProviderRegistration(
                new ProviderDescriptor(
                    "metadata-only",
                    "Metadata only",
                    "Fixture provider",
                    ProviderOrigin.BuiltIn,
                    "1",
                    "1",
                    [new ProviderCapabilityDescriptor(
                        ProviderCapabilityKind.Metadata,
                        ProviderCapabilitySupportState.Supported,
                        ProviderAccountRequirement.None,
                        "1",
                        ["searchTracks", "getTrack"]),
                        ..(unlinkedPrincipal ? new[] { new ProviderCapabilityDescriptor(ProviderCapabilityKind.Streaming,
                            ProviderCapabilitySupportState.ConfiguredOnly, ProviderAccountRequirement.None, "1") } : [])],
                    new ProviderPermissionDescriptor()),
                [metadata.Object])
        ]);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                MetadataPlan(request, registry, metadata.Object));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var context = unlinkedPrincipal
            ? new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "unlinked", null,
                "metadata-search", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None)
            : Context();
        var result = await gateway.SearchAsync(context, "Track", 10, 0, 0);

        Assert.Empty(result.Songs);
        metadata.VerifyAll();
        metadata.Verify(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Never);
        metadata.Verify(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Never);
        router.VerifyAll();
    }

    [Theory]
    [InlineData(10, 0, 0)]
    [InlineData(0, 10, 0)]
    [InlineData(0, 0, 10)]
    public async Task MetadataSearch_DoesNotWaitForUnrequestedCategories(int songs, int albums, int artists)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ProviderOutcome<ProviderPage<T>>> Page<T>(int limit, T value)
        {
            if (limit == 0) await release.Task;
            return ProviderOutcome<ProviderPage<T>>.Success(new("deezer", [value]));
        }
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("deezer");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var artistId = new ProviderExternalResourceId("deezer", ProviderResourceKind.Artist, "artist");
        var albumId = new ProviderExternalResourceId("deezer", ProviderResourceKind.Album, "album");
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() => Page(songs, new ProviderTrackMetadata(new("deezer", ProviderResourceKind.Track, "track"),
                "Track", [new("Artist", artistId)], albumId, "Album")));
        metadata.Setup(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() => Page(albums, new ProviderAlbumMetadata(albumId, "Album", [new("Artist", artistId)])));
        metadata.Setup(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() => Page(artists, new ProviderArtistMetadata(artistId, "Artist")));
        var registry = MetadataRegistry(metadata.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata.Object));
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry,
                registry.GetRequiredCapability<IProviderStreamingCapability>("deezer", ProviderCapabilityKind.Streaming)));
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);
        var search = gateway.SearchAsync(Context(), "Track Artist", songs, albums, artists);
        try
        {
            var result = await search.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(songs > 0 ? 1 : 0, result.Songs.Count);
            Assert.Equal(albums > 0 ? 1 : 0, result.Albums.Count);
            Assert.Equal(artists > 0 ? 1 : 0, result.Artists.Count);
            if (songs > 0)
            {
                Assert.Equal("ext-deezer-artist-artist", result.Songs[0].ArtistId);
                Assert.Equal("ext-deezer-album-album", result.Songs[0].AlbumId);
            }
            metadata.Verify(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(songs > 0 ? 1 : 0));
            metadata.Verify(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(albums > 0 ? 1 : 0));
            metadata.Verify(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(artists > 0 ? 1 : 0));
        }
        finally
        {
            release.TrySetResult();
            await search;
        }
    }

    [Fact]
    public async Task MetadataSearch_ProviderAndCategoryFailuresPreserveSuccessfulSongs()
    {
        var failed = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        failed.SetupGet(item => item.ProviderId).Returns("apple-musickit");
        failed.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        failed.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        failed.Setup(item => item.SearchAlbumsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new TimeoutException());
        failed.Setup(item => item.SearchArtistsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new TimeoutException());

        var healthy = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        healthy.SetupGet(item => item.ProviderId).Returns("deezer");
        healthy.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        healthy.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(
                "deezer", [new ProviderTrackMetadata(
                    new("deezer", ProviderResourceKind.Track, "track-1"),
                    "Track", [new("Artist")])])));
        healthy.Setup(item => item.SearchAlbumsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ThrowsAsync(new TimeoutException());
        healthy.Setup(item => item.SearchArtistsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(
                new("deezer", [])));

        var registry = MetadataRegistry(failed.Object, healthy.Object);
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.ProviderId).Returns("deezer");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                Plan(request, registry, streaming.Object));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                MetadataPlan(request, registry, failed.Object, healthy.Object));
        var gateway = new ProtocolProviderGateway(
            router.Object, registry, new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var song = Assert.Single((await gateway.SearchAsync(Context(), "Track", 10, 10, 10)).Songs);

        Assert.Equal("track-1", song.ExternalId);
        failed.VerifyAll();
        healthy.VerifyAll();
    }

    [Theory]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-match", 2, "apple-download", null)]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-match", 2, "deezer", "deezer,apple-download,qobuz")]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-suggestion", 3, null, null)]
    [InlineData(ProviderIdentityVerification.Pinned, "manual", 3, null, null)]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-match", 2, "deezer", null, "CleanOnly")]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-match", 3, "apple-download", null, null, true)]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-match", 3, null, null, null, false, true)]
    public async Task Search_CollapsesVerifiedRoutesOnlyForMetadata(
        ProviderIdentityVerification verification, string method,
        int expectedCount, string? preferredProvider, string? streamingOrder, string? explicitFilter = null,
        bool playableSearch = false, bool manual = false)
    {
        var providerIds = new[] { "apple-musickit", "deezer", "qobuz" };
        var metadata = providerIds.Select(providerId =>
        {
            var capability = new Mock<IProviderMetadataCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(providerId);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            capability.Setup(item => item.SearchTracksAsync(
                    It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(
                    providerId, [new ProviderTrackMetadata(
                        new(providerId, ProviderResourceKind.Track, $"{providerId}-track"),
                        "Shared title", [new("Artist")], isExplicit: providerId == "apple-musickit" ? true : explicitFilter == "CleanOnly" ? false : null)])));
            capability.Setup(item => item.SearchAlbumsAsync(
                    It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(
                    new(providerId, [])));
            capability.Setup(item => item.SearchArtistsAsync(
                    It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(
                    new(providerId, [])));
            return capability.Object;
        }).ToArray();
        var registry = MetadataRegistry(metadata);
        var streaming = providerIds.Select(providerId =>
        {
            var capability = new Mock<IProviderStreamingCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(providerId);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
            return capability.Object;
        }).ToArray();
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, streaming));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata));
        var recordingId = Guid.CreateVersion7();
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveManyAsync(
                It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<TrackIdentityLookup> lookups, CancellationToken _) =>
                (IReadOnlyList<TrackIdentityResolution?>)lookups.Select(lookup =>
                    lookup.ExternalId.ProviderId == "qobuz"
                        ? null
                        : new TrackIdentityResolution(
                            recordingId, Guid.CreateVersion7(), lookup.ExternalId,
                            ProviderIdentityScope.Catalog, null,
                            verification, method, 1)
                        { PublicId = "ext-deezer-first-seen" })
                    .ToArray());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Providers:StreamingOrder"] = streamingOrder }).Build();
        var gateway = new ProtocolProviderGateway(
            router.Object, registry, new HttpClientFactory(), configuration,
            identities: identities.Object, audioVerifier: FixtureAudioVerifier.Instance);

        var context = Context();
        if (explicitFilter != null)
            context = context with
            {
                Policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                    System.Collections.Immutable.ImmutableDictionary<ProviderCapabilityKind, System.Collections.Immutable.ImmutableArray<string>>.Empty
                        .Add(ProviderCapabilityKind.Streaming, System.Collections.Immutable.ImmutableArray.Create(providerIds)),
                    System.Collections.Immutable.ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                { UserId = context.RequireActor().EffectiveUserId, Preferences = new(explicitFilter) }
            };
        if (manual)
            context = context with
            {
                Policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                    System.Collections.Immutable.ImmutableDictionary<ProviderCapabilityKind, System.Collections.Immutable.ImmutableArray<string>>.Empty,
                    System.Collections.Immutable.ImmutableHashSet<string>.Empty, "High", 0.07)
                {
                    UserId = context.RequireActor().EffectiveUserId,
                    ProviderModes = System.Collections.Immutable.ImmutableDictionary<string, ProviderUseMode>.Empty
                        .Add("deezer", ProviderUseMode.ManualOnly)
                }
            };
        var songs = playableSearch
            ? await gateway.SearchPlayableSongsAsync(context, "Shared title", 10)
            : (await gateway.SearchAsync(context, "Shared title", 10, 0, 0)).Songs;

        Assert.Equal(expectedCount, songs.Count);
        if (manual)
        {
            Assert.StartsWith("ext-deezer-", Assert.Single(songs, song => song.ExternalProvider == "deezer").Id);
            identities.Verify(item => item.ResolveManyAsync(
                It.Is<IReadOnlyList<TrackIdentityLookup>>(lookups => lookups.Any(lookup => lookup.ExternalId.ProviderId == "deezer")),
                It.IsAny<CancellationToken>()), Times.Never);
        }
        Assert.Contains(songs, song => song.ExternalProvider == "qobuz");
        if (preferredProvider != null)
        {
            var known = Assert.Single(songs, song => song.ExternalProvider == preferredProvider);
            if (!playableSearch) Assert.Equal("ext-deezer-first-seen", known.Id);
        }
        identities.Verify(item => item.CreateRecordingAsync(It.IsAny<ProviderActorContext>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        if (playableSearch)
            identities.Verify(item => item.ResolveManyAsync(
                It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()), Times.Never);
        else
            identities.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataSearch_GroupsTheSameIsrcAcrossAutomaticProvidersWithoutLookups(bool manual)
    {
        var providerIds = new[] { "deezer", "qobuz", "apple-musickit" };
        var tracks = new Dictionary<string, ProviderTrackMetadata[]>
        {
            ["deezer"] =
            [
                new(new("deezer", ProviderResourceKind.Track, "d-1"), "Song", [new("Artist")], duration: TimeSpan.FromSeconds(200), isrc: "US-RC1-76-07839"),
                new(new("deezer", ProviderResourceKind.Track, "d-2"), "Song (single)", [new("Artist")], duration: TimeSpan.FromSeconds(200), isrc: "USRC17607839")
            ],
            ["qobuz"] = [new(new("qobuz", ProviderResourceKind.Track, "q-1"), "Song", [new("Artist")], duration: TimeSpan.FromSeconds(201), isrc: "usrc17607839")],
            ["apple-musickit"] = [new(new("apple-musickit", ProviderResourceKind.Track, "a-1"), "Song (live)", [new("Artist")], isrc: "GBAYE0000001")]
        };
        var metadata = providerIds.Select(providerId =>
        {
            var capability = new Mock<IProviderMetadataCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(providerId);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            capability.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(providerId, tracks[providerId])));
            capability.Setup(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new(providerId, [])));
            capability.Setup(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(new(providerId, [])));
            return capability.Object;
        }).ToArray();
        var registry = MetadataRegistry(metadata);
        var streaming = providerIds.Select(providerId =>
        {
            var capability = new Mock<IProviderStreamingCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(providerId);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
            return capability.Object;
        }).ToArray();
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, streaming));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Providers:MetadataOrder"] = "deezer,qobuz,apple-musickit",
                ["Providers:StreamingOrder"] = "qobuz,deezer,apple-musickit"
            }).Build();
        // No identity service: grouping must come only from the ISRCs already in the search payloads.
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), configuration, audioVerifier: FixtureAudioVerifier.Instance);

        var context = Context();
        if (manual)
            context = context with
            {
                Policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                    System.Collections.Immutable.ImmutableDictionary<ProviderCapabilityKind, System.Collections.Immutable.ImmutableArray<string>>.Empty,
                    System.Collections.Immutable.ImmutableHashSet<string>.Empty, "High", 0.07)
                {
                    UserId = context.RequireActor().EffectiveUserId,
                    ProviderModes = System.Collections.Immutable.ImmutableDictionary<string, ProviderUseMode>.Empty
                        .Add("deezer", ProviderUseMode.ManualOnly)
                }
            };
        var songs = (await gateway.SearchAsync(context, "Song", 10, 0, 0)).Songs;

        // A shared ISRC proves one recording only with the same title; "Song (single)" may be another edit. The row is
        // named by the source first in the search order, though Qobuz is first for playing.
        Assert.Equal(manual ? ["a-1", "d-1", "d-2", "q-1"] : ["a-1", "d-1", "d-2"],
            songs.Select(song => song.ExternalId!).Order().ToArray());
        if (manual)
            Assert.All(songs.Where(song => song.ExternalProvider == "deezer"), song =>
                Assert.StartsWith("ext-deezer-", song.Id));
    }

    [Fact]
    public async Task PlayableSearchPreservesEveryProviderRowForManualSelection()
    {
        var providerIds = new[] { "deezer", "qobuz", "apple-musickit" };
        var tracks = new Dictionary<string, ProviderTrackMetadata[]>
        {
            ["deezer"] =
            [
                new(new("deezer", ProviderResourceKind.Track, "d-1"), "Song", [new("Artist")], duration: TimeSpan.FromSeconds(200), isrc: "US-RC1-76-07839"),
                new(new("deezer", ProviderResourceKind.Track, "d-2"), "Song (single)", [new("Artist")], duration: TimeSpan.FromSeconds(200), isrc: "USRC17607839")
            ],
            ["qobuz"] = [new(new("qobuz", ProviderResourceKind.Track, "q-1"), "Song", [new("Artist")], duration: TimeSpan.FromSeconds(201), isrc: "usrc17607839")],
            ["apple-musickit"] = [new(new("apple-musickit", ProviderResourceKind.Track, "a-1"), "Song (live)", [new("Artist")], isrc: "GBAYE0000001")]
        };
        var metadata = providerIds.Select(providerId =>
        {
            var capability = new Mock<IProviderMetadataCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(providerId);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            capability.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(providerId, tracks[providerId])));
            capability.Setup(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new(providerId, [])));
            capability.Setup(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(new(providerId, [])));
            return capability.Object;
        }).ToArray();
        var registry = MetadataRegistry(metadata);
        var streaming = providerIds.Select(providerId =>
        {
            var capability = new Mock<IProviderStreamingCapability>();
            capability.SetupGet(item => item.ProviderId).Returns(providerId);
            capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
            return capability.Object;
        }).ToArray();
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, streaming));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata.Where(item => request.ProviderPriority.Contains(item.ProviderId)).ToArray()));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Providers:StreamingOrder"] = "qobuz,deezer,apple-musickit" }).Build();
        // No identity service: grouping must come only from the ISRCs already in the search payloads.
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), configuration, audioVerifier: FixtureAudioVerifier.Instance);

        var songs = await gateway.SearchPlayableSongsAsync(Context(), "Song", 10);

        Assert.Equal(["a-1", "d-1", "d-2", "q-1"], songs.Select(song => song.ExternalId!).Order().ToArray());
    }

    [Fact]
    public async Task MetadataSearch_KeepsSameProviderIsrcDuplicatesSeparate()
    {
        var capability = new Mock<IProviderMetadataCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("deezer");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        capability.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
            [
                new(new("deezer", ProviderResourceKind.Track, "album-cut"), "Song", [new("Artist")], isrc: "USRC17607839"),
                new(new("deezer", ProviderResourceKind.Track, "single-cut"), "Song", [new("Artist")], isrc: "USRC17607839")
            ])));
        capability.Setup(item => item.SearchAlbumsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new("deezer", [])));
        capability.Setup(item => item.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(new("deezer", [])));
        var metadata = new[] { capability.Object };
        var registry = MetadataRegistry(metadata);
        var streamingCapability = new Mock<IProviderStreamingCapability>();
        streamingCapability.SetupGet(item => item.ProviderId).Returns("deezer");
        streamingCapability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, [streamingCapability.Object]));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata));
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), new ConfigurationBuilder().Build(), audioVerifier: FixtureAudioVerifier.Instance);

        var songs = (await gateway.SearchAsync(Context(), "Song", 10, 0, 0)).Songs;

        Assert.Equal(2, songs.Count);
    }

    [Fact]
    public async Task MetadataRelationships_UseOnlyUniqueExactIdsFromTheSameProvider()
    {
        const string providerId = "spotiflac-ytmusic-spotiflac";
        var artistId = new ProviderExternalResourceId(providerId, ProviderResourceKind.Artist, "artist-1");
        var albumId = new ProviderExternalResourceId(providerId, ProviderResourceKind.Album, "album-1");
        var track = new ProviderTrackMetadata(
            new(providerId, ProviderResourceKind.Track, "track-1"),
            "Track",
            [new("Artist"), new("Featured")],
            albumTitle: "Album");
        var album = new ProviderAlbumMetadata(
            albumId,
            "Album",
            [new("Artist", artistId)]);
        var artists = new[]
        {
            new ProviderArtistMetadata(artistId, "Artist"),
            new ProviderArtistMetadata(
                new(providerId, ProviderResourceKind.Artist, "featured-1"), "Featured"),
            new ProviderArtistMetadata(
                new(providerId, ProviderResourceKind.Artist, "featured-2"), "Featured")
        };
        var capability = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns(providerId);
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        capability.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request => request.Query == "Track")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(
                new(providerId, [track])));
        capability.Setup(item => item.SearchAlbumsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request =>
                    request.Query == "Track" || request.Query == "Album")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(
                new(providerId, [album])));
        capability.Setup(item => item.SearchArtistsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request => request.Query == "Track")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(
                new(providerId, artists)));
        capability.Setup(item => item.SearchArtistsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request => request.Query == "Artist")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(
                new(providerId, [artists[0]])));
        capability.Setup(item => item.SearchArtistsAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderMetadataSearchRequest>(request => request.Query == "Featured")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(
                new(providerId, artists[1..])));
        capability.Setup(item => item.GetTrackAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderTrackLookupRequest>(request => request.Id.Value == "track-1")))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(track));
        var registry = MetadataRegistry(capability.Object);
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.ProviderId).Returns(providerId);
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                Plan(request, registry, streaming.Object));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                MetadataPlan(request, registry, capability.Object));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var searchSong = Assert.Single((await gateway.SearchAsync(Context(), "Track", 10, 10, 10)).Songs);
        var detailSong = await gateway.GetSongAsync(Context(), providerId, "track-1");
        Assert.NotNull(detailSong);

        foreach (var song in new[] { searchSong, detailSong! })
        {
            Assert.Equal($"ext-{providerId}-artist-artist-1", song.ArtistId);
            Assert.Equal([$"ext-{providerId}-artist-artist-1", string.Empty], song.ArtistIds);
            Assert.Equal($"ext-{providerId}-album-album-1", song.AlbumId);
        }
        capability.VerifyAll();
        router.VerifyAll();
    }

    [Fact]
    public async Task PlayableSearchAndListedSongs_ExcludeProviderWithoutAUsablePlaybackAccount()
    {
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.SetupGet(item => item.ProviderId).Returns("qobuz");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var requiredScopes = new[]
        {
            ProviderAccountScope.Shared,
            ProviderAccountScope.Personal
        };
        var registry = new ProviderRegistry(
        [
            new ProviderRegistration(
                new ProviderDescriptor(
                    "qobuz",
                    "Qobuz",
                    "Test provider",
                    ProviderOrigin.BuiltIn,
                    "1",
                    "1",
                    [
                        new ProviderCapabilityDescriptor(
                            ProviderCapabilityKind.Metadata,
                            ProviderCapabilitySupportState.Supported,
                            ProviderAccountRequirement.None,
                            "1",
                            ["searchTracks", "getTrack"]),
                        new ProviderCapabilityDescriptor(
                            ProviderCapabilityKind.Streaming,
                            ProviderCapabilitySupportState.Supported,
                            ProviderAccountRequirement.Required,
                            "1", ["getStreamLease"],
                            allowedAccountScopes: requiredScopes),
                        new ProviderCapabilityDescriptor(
                            ProviderCapabilityKind.Download,
                            ProviderCapabilitySupportState.ConfiguredOnly,
                            ProviderAccountRequirement.Required,
                            "1",
                            allowedAccountScopes: requiredScopes)
                    ],
                    new ProviderPermissionDescriptor()),
                [metadata.Object, Mock.Of<IProviderStreamingCapability>(item => item.ProviderId == "qobuz" && item.Capability == ProviderCapabilityKind.Streaming)])
        ]);
        var accounts = new Mock<IProviderRouteAccountResolver>();
        accounts.Setup(item => item.ResolveAsync(
                It.IsAny<ProviderRouteAccountRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountResolution?)null);
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get("qobuz", It.IsAny<Guid?>(), ProviderCapabilityKind.Streaming))
            .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Unknown, false));
        var router = new ProviderRouter(registry, accounts.Object, health.Object,
            Mock.Of<IProviderRouteSidecarSource>(), Mock.Of<ITrackIdentityService>());
        var gateway = new ProtocolProviderGateway(
            router,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var songs = await gateway.SearchPlayableSongsAsync(
            Context(), "Track Artist", 10);

        Assert.Empty(songs);
        var listening = Context();
        var listenerA = listening.RequireActor();
        var listenerB = new ProviderActorContext(ProviderActorKind.User,
            Guid.CreateVersion7(), listenerA.BackendPrincipal);
        Assert.Empty(await gateway.GetPlayableProviderOrderAsync(listenerA));
        // Songs added to a library album are listed like search results: a library song always, a service song only
        // while a source can stream it to this listener.
        var librarySong = new Song { Id = "library-1", Title = "Owned", IsLocal = true };
        var serviceSong = new Song { Id = "ext-qobuz-song-7", Title = "Missing", ExternalProvider = "qobuz", ExternalId = "7" };
        Assert.Equal(["library-1"], (await gateway.ListPlayableSongsAsync(listening, [librarySong, serviceSong]))
            .Select(song => song.Id));
        var privateAccount = new ProviderAccountContext(Guid.CreateVersion7(), "qobuz", ProviderAccountScope.Personal,
            1, true, listenerA.EffectiveUserId, "personal-account");
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountRequest request, CancellationToken _) =>
                request.Actor.EffectiveUserId == listenerA.EffectiveUserId
                    ? new ProviderRouteAccountResolution(privateAccount, 1) : null);
        Assert.Equal(["qobuz"], await gateway.GetPlayableProviderOrderAsync(listenerA));
        Assert.Empty(await gateway.GetPlayableProviderOrderAsync(listenerB));
        Assert.Equal(["library-1", "ext-qobuz-song-7"], (await gateway.ListPlayableSongsAsync(listening, [librarySong, serviceSong]))
            .Select(song => song.Id));
    }

    [Fact]
    public async Task OpenStream_UsesOnlyAnExactVerifiedFallbackTrack()
    {
        var first = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Failure(
            new ProviderError(ProviderErrorKind.TransientFailure)));
        var second = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Success(new(
            "qobuz-lease",
            new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            true,
            true,
            new ProviderMediaFormat("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry,
            (_, _) => Task.FromResult(AudioResponse()))));
        var registry = Registry(first.Object, second.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.Is<ProviderRouteRequest>(request =>
                    request.Policy.AllowFallback &&
                    request.SourceTrackId!.ProviderId == "deezer" &&
                    request.SourceTrackId.Value == "source-track" &&
                    request.ProviderPriority.SequenceEqual(new[] { "deezer", "qobuz" }))))
            .ReturnsAsync((ProviderRouteRequest request) =>
                Plan(request, registry, first.Object, second.Object));
        router.Setup(item => item.EvaluateFallback(
                It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(),
                0,
                It.Is<ProviderError>(error => error.Kind == ProviderErrorKind.TransientFailure)))
            .Returns((ProviderRoutePlan<IProviderStreamingCapability> plan, int _, ProviderError _) =>
                new ProviderFallbackDecision<IProviderStreamingCapability>(
                    ProviderFallbackDisposition.Advance,
                    "fallback-transient-failure",
                    plan.Candidates[1]));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var stream = await gateway.OpenStreamAsync(
            Context(), "deezer", "source-track", ProviderAudioQuality.Lossless, null);

        Assert.NotNull(stream);
        Assert.Equal("qobuz", stream.ServingProviderId);
        first.Verify(item => item.GetStreamLeaseAsync(
            It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderStreamLeaseRequest>(request =>
                request.TrackId.ProviderId == "deezer" &&
                request.TrackId.Value == "source-track" &&
                request.RequestedQuality == ProviderAudioQuality.Lossless)), Times.Once);
        second.Verify(item => item.GetStreamLeaseAsync(
            It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderStreamLeaseRequest>(request =>
                request.TrackId.ProviderId == "qobuz" &&
                request.TrackId.Value == "qobuz-track" &&
                request.RequestedQuality == ProviderAudioQuality.Lossless)), Times.Once);
        stream.Response.Dispose();
        first.VerifyAll();
        second.VerifyAll();
        router.VerifyAll();
    }

    [Fact]
    public async Task OpenStream_CachesABoundedExactTranslationMiss()
    {
        var capability = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Failure(
            new ProviderError(ProviderErrorKind.TransientFailure)));
        var registry = Registry(capability.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => TranslationMissPlan(request));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(),
            applicationCache: new TestMemoryApplicationCache(), audioVerifier: FixtureAudioVerifier.Instance);
        var context = Context();

        Assert.Null(await gateway.OpenStreamAsync(
            context, "spotiflac-ytmusic-spotiflac", "private-track-id",
            ProviderAudioQuality.Lossless, null));
        Assert.Null(await gateway.OpenStreamAsync(
            context, "spotiflac-ytmusic-spotiflac", "private-track-id",
            ProviderAudioQuality.Lossless, null));

        router.Verify(item => item.PlanAsync<IProviderStreamingCapability>(
            It.IsAny<ProviderRouteRequest>()), Times.Once);
    }

    [Fact]
    public async Task OpenStream_ConcurrentTranslationMissesFailSafelyAndReuseTheCache()
    {
        var capability = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Failure(
            new ProviderError(ProviderErrorKind.TransientFailure)));
        var registry = Registry(capability.Object);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .Returns(async (ProviderRouteRequest request) =>
            {
                if (Interlocked.Increment(ref calls) == 2) bothStarted.SetResult();
                await release.Task;
                return TranslationMissPlan(request);
            });
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(),
            applicationCache: new TestMemoryApplicationCache(), audioVerifier: FixtureAudioVerifier.Instance);
        var context = Context();

        var first = gateway.OpenStreamAsync(
            context, "spotiflac-ytmusic-spotiflac", "private-track-id",
            ProviderAudioQuality.DataSaver, null);
        var second = gateway.OpenStreamAsync(
            context, "spotiflac-ytmusic-spotiflac", "private-track-id",
            ProviderAudioQuality.DataSaver, null);
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        release.SetResult();

        Assert.All(await Task.WhenAll(first, second), Assert.Null);
        Assert.Null(await gateway.OpenStreamAsync(
            context, "spotiflac-ytmusic-spotiflac", "private-track-id",
            ProviderAudioQuality.DataSaver, null));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OpenStream_ForwardsRangesOnlyWhenTheLeaseCanHonorThem()
    {
        string? observedRange = null;
        var capability = Streaming("qobuz", (request, _) =>
        {
            observedRange = request.Headers.Range?.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(new byte[10]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(10, 19, 100);
            return Task.FromResult(response);
        });
        var gateway = RangeGateway(capability.Object);
        using var response = (await gateway.OpenStreamAsync(
            Context(), "qobuz", "source-track", ProviderAudioQuality.Lossless, "bytes=10-19"))!.Response;

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes=10-19", observedRange);
        Assert.Equal(new byte[10], await response.Content.ReadAsByteArrayAsync());
        capability.Verify(item => item.GetStreamLeaseAsync(
            It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderStreamLeaseRequest>(request => request.RangeStart == 10)), Times.Once);
    }

    [Fact]
    public async Task OpenStream_UsesHeadWithoutReadingProviderMedia()
    {
        HttpMethod? observedMethod = null;
        var lease = new ProviderStreamLease(
            "lease",
            new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            supportsByteRanges: false,
            supportsSeeking: false,
            new ProviderMediaFormat("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry,
            (request, _) =>
            {
                observedMethod = request.Method;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        var capability = Capability("apple-musickit", ProviderOutcome<ProviderStreamLease>.Success(lease));
        var registry = Registry(capability.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, capability.Object));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var stream = await gateway.OpenStreamAsync(
            Context(), "apple-download", "source-track", ProviderAudioQuality.DataSaver, null, headOnly: true);

        Assert.NotNull(stream);
        Assert.Equal(HttpMethod.Head, observedMethod);
        stream.Response.Dispose();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false, true, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, true, true)]
    [InlineData(HttpStatusCode.OK, true, false, false)]
    public async Task OpenStream_ObservesTheActualOpenResultButNotHeadRequests(
        HttpStatusCode upstream, bool headOnly, bool expectObservation, bool expectFailure)
    {
        var lease = new ProviderStreamLease(
            "lease",
            new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            supportsByteRanges: false,
            supportsSeeking: false,
            new ProviderMediaFormat("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry,
            (_, _) => Task.FromResult(AudioResponse(upstream)));
        var capability = Capability("qobuz", ProviderOutcome<ProviderStreamLease>.Success(lease));
        var registry = Registry(capability.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, capability.Object));
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(),
                It.IsAny<int>(), It.IsAny<ProviderError>()))
            .Returns((ProviderRoutePlan<IProviderStreamingCapability> _, int _, ProviderError error) =>
                new ProviderFallbackDecision<IProviderStreamingCapability>(
                    ProviderFallbackDisposition.StopFailure, error.Code, null));
        var observations = new List<(ProviderCapabilityKind Capability, ProviderError? Error)>();
        var observer = new Mock<IProviderOutcomeObserver>();
        observer.Setup(item => item.Observe(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderCapabilityKind>(),
                It.IsAny<ProviderError?>(), It.IsAny<TimeSpan>()))
            .Callback((ProviderExecutionContext _, ProviderCapabilityKind kind, ProviderError? error, TimeSpan _) =>
                observations.Add((kind, error)));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(),
            outcomes: observer.Object, audioVerifier: FixtureAudioVerifier.Instance);

        Task<ProtocolProviderStream?> Open() => gateway.OpenStreamAsync(
            Context(), "qobuz", "source-track", ProviderAudioQuality.Lossless, null, headOnly: headOnly);
        if (expectFailure)
            await Assert.ThrowsAsync<HttpRequestException>(Open);
        else
            (await Open())?.Response.Dispose();

        if (!expectObservation)
        {
            Assert.Empty(observations);
            return;
        }
        var observed = Assert.Single(observations);
        Assert.Equal(ProviderCapabilityKind.Streaming, observed.Capability);
        Assert.Equal(expectFailure, observed.Error != null);
    }

    [Theory]
    [InlineData(ProviderStreamRetryBehavior.RetrySameLeaseOnce, 1)]
    [InlineData(ProviderStreamRetryBehavior.RefreshLease, 2)]
    public async Task OpenStream_RetriesOnceAccordingToTheLease(
        ProviderStreamRetryBehavior retryBehavior,
        int expectedLeaseCount)
    {
        var leaseCount = 0;
        var openCount = 0;
        var capability = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns("qobuz");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        capability.Setup(item => item.GetStreamLeaseAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(() =>
            {
                var ordinal = ++leaseCount;
                return ProviderOutcome<ProviderStreamLease>.Success(new(
                    $"lease-{ordinal}",
                    new Uri("https://media.example.test/track"),
                    DateTimeOffset.UtcNow.AddMinutes(1),
                    true,
                    true,
                    new ProviderMediaFormat("audio/flac", "flac", "flac"),
                    retryBehavior,
                    (_, _) =>
                    {
                        openCount++;
                        var status = retryBehavior == ProviderStreamRetryBehavior.RefreshLease
                            ? ordinal == 1 ? HttpStatusCode.Forbidden : HttpStatusCode.OK
                            : openCount == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                        return Task.FromResult(AudioResponse(status));
                    }));
            });
        var registry = Registry(capability.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(
                It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, capability.Object));
        var gateway = new ProtocolProviderGateway(
            router.Object,
            registry,
            new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        var stream = await gateway.OpenStreamAsync(
            Context(), "qobuz", "source-track", ProviderAudioQuality.Lossless, null);

        Assert.NotNull(stream);
        Assert.Equal(HttpStatusCode.OK, stream.Response.StatusCode);
        Assert.Equal(expectedLeaseCount, leaseCount);
        Assert.Equal(2, openCount);
        Assert.Equal($"lease-{expectedLeaseCount}", stream.Lease.LeaseId);
        stream.Response.Dispose();
    }

    private static Mock<IProviderStreamingCapability> Capability(
        string providerId,
        ProviderOutcome<ProviderStreamLease> outcome)
    {
        var capability = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        capability.SetupGet(item => item.ProviderId).Returns(providerId);
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        capability.Setup(item => item.GetStreamLeaseAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(outcome);
        return capability;
    }

    private static ProviderRegistry Registry(params IProviderStreamingCapability[] capabilities) => new(
        capabilities.Select(capability =>
        {
            var descriptor = new ProviderCapabilityDescriptor(
                ProviderCapabilityKind.Streaming,
                ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None,
                "1.0",
                ["getStreamLease"]);
            return new ProviderRegistration(
                new ProviderDescriptor(
                    capability.ProviderId,
                    capability.ProviderId,
                    "Test provider",
                    ProviderOrigin.BuiltIn,
                    "1",
                    "1.0",
                    [descriptor],
                    new ProviderPermissionDescriptor()),
                [capability]);
        }));

    private static ProviderRegistry MetadataRegistry(params IProviderMetadataCapability[] capabilities) =>
        MetadataRegistry(ProviderUseMode.Automatic, capabilities);

    private static ProviderRegistry MetadataRegistry(ProviderUseMode useMode, params IProviderMetadataCapability[] capabilities) => new(
        capabilities.Select(capability => new ProviderRegistration(
            new ProviderDescriptor(
                capability.ProviderId,
                capability.ProviderId,
                "Test provider",
                ProviderOrigin.BuiltIn,
                "1",
                "1.0",
                [
                    new ProviderCapabilityDescriptor(
                        ProviderCapabilityKind.Metadata,
                        ProviderCapabilitySupportState.Supported,
                        ProviderAccountRequirement.None,
                        "1.0",
                        ["searchTracks", "getTrack"]),
                    new ProviderCapabilityDescriptor(
                        ProviderCapabilityKind.Streaming,
                        ProviderCapabilitySupportState.Supported,
                        ProviderAccountRequirement.None,
                        "1.0", ["getStreamLease"])
                ],
                new ProviderPermissionDescriptor())
            { DefaultUseMode = useMode },
            [capability, Mock.Of<IProviderStreamingCapability>(item => item.ProviderId == capability.ProviderId && item.Capability == ProviderCapabilityKind.Streaming)])));

    private static ProviderRoutePlan<IProviderStreamingCapability> Plan(
        ProviderRouteRequest request,
        IProviderRegistry registry,
        params IProviderStreamingCapability[] capabilities)
    {
        var candidates = capabilities.Select((capability, index) =>
        {
            var provider = registry.GetRequired(capability.ProviderId);
            return new ProviderRouteCandidate<IProviderStreamingCapability>(
                index,
                provider,
                provider.Capabilities.Single(item =>
                    item.Capability == ProviderCapabilityKind.Streaming),
                capability,
                new ProviderExecutionContext(
                    request.Actor,
                    capability.ProviderId,
                    null,
                    request.Policy,
                    request.OperationId,
                    request.CorrelationId,
                    request.Deadline,
                    request.CancellationToken),
                new ProviderExternalResourceId(
                    capability.ProviderId,
                    ProviderResourceKind.Track,
                    request.SourceTrackId is { } source &&
                    source.ProviderId == capability.ProviderId
                        ? source.Value
                        : $"{capability.ProviderId}-track"));
        }).ToArray();
        return new ProviderRoutePlan<IProviderStreamingCapability>(
            request,
            candidates,
            new ProviderRouteDecisionRecord(
                request.CorrelationId,
                ProviderCapabilityKind.Streaming,
                candidates[0].Provider.Id,
                null,
                candidates.Select(item => new ProviderRouteCandidateDecision(
                    item.Provider.Id, null, ProviderRouteDecisionStatus.Accepted,
                    item.Priority == 0 ? "selected" : "eligible-fallback", item.Priority)).ToArray()));
    }

    private static ProviderRoutePlan<IProviderMetadataCapability> MetadataPlan(
        ProviderRouteRequest request,
        IProviderRegistry registry,
        params IProviderMetadataCapability[] capabilities)
    {
        var candidates = capabilities.Select((capability, index) =>
        {
            var provider = registry.GetRequired(capability.ProviderId);
            return new ProviderRouteCandidate<IProviderMetadataCapability>(
                index,
                provider,
                provider.Capabilities.Single(item =>
                    item.Capability == ProviderCapabilityKind.Metadata),
                capability,
                new ProviderExecutionContext(
                    request.Actor,
                    capability.ProviderId,
                    null,
                    request.Policy,
                    request.OperationId,
                    request.CorrelationId,
                    request.Deadline,
                    request.CancellationToken),
                null);
        }).ToArray();
        return new ProviderRoutePlan<IProviderMetadataCapability>(
            request,
            candidates,
            new ProviderRouteDecisionRecord(
                request.CorrelationId,
                ProviderCapabilityKind.Metadata,
                candidates[0].Provider.Id,
                null,
                candidates.Select(item => new ProviderRouteCandidateDecision(
                    item.Provider.Id,
                    null,
                    ProviderRouteDecisionStatus.Accepted,
                    item.Priority == 0 ? "selected" : "eligible-fallback",
                    item.Priority)).ToArray()));
    }

    private static ProviderRoutePlan<TCapability> EmptyPlan<TCapability>(
        ProviderRouteRequest request)
        where TCapability : class, IProviderCapability =>
        new(
            request,
            [],
            new ProviderRouteDecisionRecord(
                request.CorrelationId,
                request.Capability,
                null,
                null,
                []));

    private static ProviderRoutePlan<IProviderStreamingCapability> TranslationMissPlan(
        ProviderRouteRequest request) => new(
        request,
        [],
        new ProviderRouteDecisionRecord(
            request.CorrelationId,
            request.Capability,
            null,
            null,
            [
                new ProviderRouteCandidateDecision(
                    request.SourceTrackId!.ProviderId,
                    null,
                    ProviderRouteDecisionStatus.Rejected,
                    "capability-unavailable",
                    0),
                new ProviderRouteCandidateDecision(
                    "qobuz",
                    null,
                    ProviderRouteDecisionStatus.Rejected,
                    "verified-identity-required",
                    1)
            ]));

    private static ProtocolExecutionContext Context()
    {
        var user = Guid.CreateVersion7();
        return new ProtocolExecutionContext(
            ProtocolKind.Jellyfin,
            "backend",
            "principal",
            new AllstarrPrincipal(
                user, "jellyfin", "backend", "principal", "User", false),
            "stream-test",
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationToken.None,
            new ProtocolClientDescriptor("client", "device"));
    }

    private sealed class HttpClientFactory : IHttpClientFactory
    {
        public string? Range { get; private set; }

        public HttpClient CreateClient(string name) => new(new Handler(request =>
            Range = request.Headers.Range?.ToString()));
    }

    private sealed class Handler(Action<HttpRequestMessage> inspect) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            inspect(request);
            return Task.FromResult(AudioResponse());
        }
    }
}
