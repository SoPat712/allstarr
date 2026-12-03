using System.Net;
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
}
