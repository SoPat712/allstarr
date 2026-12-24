using System.Net;
using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task APlayedSongKnownOnlyFromSearchHasItsOwnPageReadOnce_SoItsTrackNumberAndIsrcFollow()
    {
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "principal",
            new AllstarrPrincipal(Guid.CreateVersion7(), "jellyfin", "backend", "principal", "User", false),
            "detail-play", DateTimeOffset.UtcNow.AddMinutes(1), default, new ProtocolClientDescriptor("client", "device"))
        { RequestedItemId = "ext-deezer-song-played" };
        var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1), true, true, new("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(AudioResponse(HttpStatusCode.OK)));
        var streaming = Capability("deezer", ProviderOutcome<ProviderStreamLease>.Success(lease));
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("deezer");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        metadata.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderTrackLookupRequest>(request => request.Id.Value == "played")))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(new(
                new("deezer", ProviderResourceKind.Track, "played"), "Played Song", [new("Artist")],
                isrc: "USUM70600001", trackNumber: 4, totalTracks: 12, year: 2006)));
        var registry = new ProviderRegistry([new ProviderRegistration(
            new ProviderDescriptor("deezer", "deezer", "Test provider", ProviderOrigin.BuiltIn, "1", "1.0",
            [
                new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.None, "1.0", ["searchTracks", "getTrack"]),
                new ProviderCapabilityDescriptor(ProviderCapabilityKind.Streaming, ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.None, "1.0", ["getStreamLease"])
            ], new ProviderPermissionDescriptor()),
            [metadata.Object, streaming.Object])]);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, streaming.Object));
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderExternalResourceId>(),
                It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.CreateVersion7());
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), identities: identities.Object,
            applicationCache: new TestMemoryApplicationCache(), audioVerifier: FixtureAudioVerifier.Instance);

        for (var play = 0; play < 2; play++)
        {
            var stream = await gateway.OpenStreamAsync(context, "deezer", "played", ProviderAudioQuality.Any, null, false);
            Assert.NotNull(stream);
            stream.Response.Dispose();
            await gateway.WhenPlayedTracksRememberedAsync();
        }

        // Read once, beside the first play; the second play finds the page already known.
        metadata.Verify(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()), Times.Once);
        identities.Verify(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderExternalResourceId>(id => id.Value == "played"), It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(),
            "USUM70600001", It.IsAny<CancellationToken>()), Times.AtLeast(2));
        identities.Verify(item => item.RememberPlaybackMetadataAsync(It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderExternalResourceId>(id => id.Value == "played"),
            It.Is<Song>(song => song.Track == 4 && song.Year == 2006 && song.TotalTracks == 12), It.IsAny<CancellationToken>()),
            Times.AtLeast(2));
        identities.Verify(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderExternalResourceId>(),
            It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), null, It.IsAny<CancellationToken>()), Times.Never);
    }

    // A mix waited for every one of its songs to be remembered, which reads a page per song at its service, so a full
    // list was held back until the mix's time was up.
    [Fact]
    public async Task ListedTracks_AreRememberedAFewAtATimeAfterTheRequestEnded()
    {
        const int atOnce = 4, songs = 10;
        using var request = new CancellationTokenSource();
        var linked = MusicObservationsTests.Context();
        var context = new ProtocolExecutionContext(linked.Protocol, linked.BackendInstanceId, linked.VerifiedBackendPrincipalId,
            linked.Principal, linked.CorrelationId, DateTimeOffset.UtcNow.AddMinutes(1), request.Token);
        var pages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reading = 0, most = 0;
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("deezer");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        metadata.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .Returns(async (ProviderExecutionContext execution, ProviderTrackLookupRequest track) =>
            {
                Assert.False(execution.CancellationToken.IsCancellationRequested);
                var now = Interlocked.Increment(ref reading);
                InterlockedMax(ref most, now);
                if (now == atOnce) busy.TrySetResult();
                await pages.Task;
                Interlocked.Decrement(ref reading);
                return ProviderOutcome<ProviderTrackMetadata>.Success(new(track.Id, "Listed Song", [new("Artist")]));
            });
        var registry = MetadataRegistry(metadata.Object);
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest route) => MetadataPlan(route, registry, metadata.Object));
        var remembered = new System.Collections.Concurrent.ConcurrentBag<string>();
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderExternalResourceId>(),
                It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((ProviderExecutionContext _, ProviderExternalResourceId track, string _, ProviderIdentityScope _, string? _, CancellationToken _) =>
                remembered.Add(track.Value))
            .ReturnsAsync(Guid.CreateVersion7());
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), identities: identities.Object,
            applicationCache: new TestMemoryApplicationCache(), audioVerifier: FixtureAudioVerifier.Instance);

        // A second mix lists the same songs while the first one's are still being remembered.
        for (var mix = 0; mix < 2; mix++)
            for (var song = 0; song < songs; song++) gateway.RememberListedTrack(context, $"ext-deezer-song-listed{song}");
        await request.CancelAsync();
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(10));
        pages.SetResult();
        await gateway.WhenPlayedTracksRememberedAsync().WaitAsync(TimeSpan.FromSeconds(10));
        // Nor is one remembered again soon after. The cache keeps only keys it knows.
        Assert.True(ApplicationCachePolicyRegistry.TryClassify(CacheKeyBuilder.BuildListedTrackKey(null, "ext-deezer-song-listed0"), out _));
        gateway.RememberListedTrack(context, "ext-deezer-song-listed0");
        await gateway.WhenPlayedTracksRememberedAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(atOnce, most);
        Assert.Equal(Enumerable.Range(0, songs).Select(song => $"listed{song}"), remembered.Order(StringComparer.Ordinal));

        static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }
    }
}
