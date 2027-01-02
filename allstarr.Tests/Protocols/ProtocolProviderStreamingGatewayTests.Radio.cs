using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task RadioSeed_BoundedArtistTracksRequestOnlyTheRemainingPageAndStopAtTheLimit()
    {
        var requests = new List<ProviderArtistItemsRequest>();
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("deezer");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        metadata.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()))
            .Returns((ProviderExecutionContext _, ProviderArtistItemsRequest request) =>
            {
                requests.Add(request);
                return Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                    Enumerable.Range(request.Page.Cursor == null ? 0 : 3, request.Page.Cursor == null ? 3 : 5)
                        .Select(index => new ProviderTrackMetadata(new("deezer", ProviderResourceKind.Track, index.ToString()), "Track " + index, [new("Artist")])).ToArray(),
                    "next")));
            });
        var registry = MetadataRegistry(metadata.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata.Object));
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory());

        var tracks = await gateway.GetArtistTracksAsync(Context(), "deezer", "artist", 5);

        Assert.Equal(5, tracks.Count);
        Assert.Equal([5, 2], requests.Select(request => request.Page.Limit));
    }

    // A song several services have carries Allstarr's own id. The first service with songs like it answers, asked by its own id.
    [Fact]
    public async Task SimilarSongs_OfAllstarrsOwnIdComeFromTheServicesThatHaveTheSong()
    {
        var recording = Guid.CreateVersion7();
        var asked = new List<string>();
        var capabilities = new[] { "apple", "tidal", "deezer" }.Select(provider =>
        {
            var capability = SearchRankingCapability(provider);
            Mock.Get(capability).Setup(item => item.GetSimilarTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderSimilarTracksRequest>()))
                .ReturnsAsync((ProviderExecutionContext _, ProviderSimilarTracksRequest request) =>
                {
                    asked.Add(request.Seed.ProviderId + ":" + request.Seed.Value);
                    return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(provider, provider == "deezer"
                        ? [new(new("deezer", ProviderResourceKind.Track, "like"), "Like it", [new("Artist")])] : []));
                });
            return capability;
        }).ToArray();
        var registry = MetadataRegistry(capabilities);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.Is<ProviderRouteRequest>(request =>
                request.SourceTrackId == new ProviderExternalResourceId("allstarr", ProviderResourceKind.Track, recording.ToString("D")))))
            .ReturnsAsync((ProviderRouteRequest request) =>
            {
                var plan = MetadataPlan(request, registry, capabilities);
                return plan with
                {
                    // Tidal doesn't have the song.
                    Candidates = plan.Candidates.Select(candidate => candidate.Provider.Id == "tidal" ? candidate
                        : candidate with { TrackId = new(candidate.Provider.Id, ProviderResourceKind.Track, candidate.Provider.Id + "-song") }).ToArray()
                };
            });
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), "ext-allstarr-song-shown", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CanonicalRecordingIdentity(recording, Guid.CreateVersion7(), null, null, 0));
        identities.Setup(item => item.ResolveManyAsync(It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<TrackIdentityLookup> lookups, CancellationToken _) => new TrackIdentityResolution?[lookups.Count]);
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), identities: identities.Object);

        var songs = await gateway.GetSimilarSongsAsync(Context(), "allstarr", "shown", 5);

        Assert.Equal("Like it", Assert.Single(songs).Title);
        Assert.Equal(["apple:apple-song", "deezer:deezer-song"], asked);
        Assert.Empty(await gateway.GetSimilarSongsAsync(Context(), "allstarr", "unknown", 5));
    }

    [Fact]
    public async Task RadioSeed_ArtistDiscoveryFetchesColdRelationshipsForACustomStart()
    {
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("deezer");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        metadata.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderArtistItemsRequest>(request => request.Id.Value == "artist")))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer",
                [new(new("deezer", ProviderResourceKind.Track, "track"), "Track", [new("Artist")])])));
        metadata.Setup(item => item.GetSimilarArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderSimilarArtistsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(new("deezer", [])));
        metadata.Setup(item => item.GetSimilarTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderSimilarTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [])));
        var registry = MetadataRegistry(metadata.Object);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, metadata.Object));
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory());
        using var radio = new MusicMixService(gateway);
        var context = Context() with { IsReadOnly = true };

        var result = await radio.SeedCandidatesAsync(context, null, new Artist { Name = "Artist" }, "deezer", "artist", default);

        Assert.Equal("ext-deezer-song-track", Assert.Single(result).Id);
        Assert.True(context.IsReadOnly);
        metadata.Verify(item => item.GetArtistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderArtistItemsRequest>()), Times.Once);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task RadioQualification_RequiresAnAllowedResolvedLeaseWithoutProbingAudio(bool allowed, bool available)
    {
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.ProviderId).Returns("deezer");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "track")))
            .ReturnsAsync(available ? ProviderOutcome<ProviderStreamLease>.Success(new("fixture",
                new Uri("https://audio.invalid/track"), DateTimeOffset.UtcNow.AddMinutes(1), true, true,
                new("audio/flac", "flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry)) :
                ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.NotFound)));
        var registry = MetadataRegistry(Mock.Of<IProviderMetadataCapability>(item =>
            item.ProviderId == "deezer" && item.Capability == ProviderCapabilityKind.Metadata));
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => allowed ? Plan(request, registry, streaming.Object) :
                EmptyPlan<IProviderStreamingCapability>(request));
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(),
                It.IsAny<int>(), It.IsAny<ProviderError>()))
            .Returns(new ProviderFallbackDecision<IProviderStreamingCapability>(ProviderFallbackDisposition.Exhausted, "fallback-exhausted", null));
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance);

        Assert.Equal(allowed && available, await gateway.CanPlaySongAsync(Context(), new Song
        {
            Id = "ext-deezer-song-track",
            ExternalProvider = "deezer",
            ExternalId = "track"
        }));

        streaming.Verify(item => item.ProbeStreamAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Never);
        streaming.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), allowed ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task RadioQualification_ReusesAGrantedLeaseOnlyWhileItsSourceIsStillOffered()
    {
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.ProviderId).Returns("deezer");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(new("fixture",
                new Uri("https://audio.invalid/track"), DateTimeOffset.UtcNow.AddMinutes(30), true, true,
                new("audio/flac", "flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry)));
        var registry = MetadataRegistry(Mock.Of<IProviderMetadataCapability>(item =>
            item.ProviderId == "deezer" && item.Capability == ProviderCapabilityKind.Metadata));
        var offered = true;
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => offered ? Plan(request, registry, streaming.Object) :
                EmptyPlan<IProviderStreamingCapability>(request));
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(),
                It.IsAny<int>(), It.IsAny<ProviderError>()))
            .Returns(new ProviderFallbackDecision<IProviderStreamingCapability>(ProviderFallbackDisposition.Exhausted, "fallback-exhausted", null));
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), audioVerifier: FixtureAudioVerifier.Instance,
            applicationCache: new TestMemoryApplicationCache());
        var song = new Song { Id = "ext-deezer-song-track", ExternalProvider = "deezer", ExternalId = "track" };
        var context = Context();

        Assert.True(await gateway.CanPlaySongAsync(context, song));
        Assert.True(await gateway.CanPlaySongAsync(context, song));
        // Another listener asks for a lease of their own.
        Assert.True(await gateway.CanPlaySongAsync(Context(), song));
        // The listener's second answer came from their first lease.
        streaming.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Exactly(2));

        // A source the plan no longer offers, cooling down or turned off, is never vouched for by the earlier lease.
        offered = false;
        Assert.False(await gateway.CanPlaySongAsync(context, song));
    }
}
