using System.Net;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using Moq;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    // A song a service only showed: it never opened there, so no recording names it, and only what the listing said about
    // it can. The service can be paused, its pages can fail, it can have no pages at all, or its audio can be paused too.
    // Each time the song is found at another source and plays from there. A song nothing names keeps its service's own
    // failure, which says to ask again.
    [Theory]
    [InlineData("pages-paused")]
    [InlineData("page-fails")]
    [InlineData("no-pages")]
    [InlineData("all-paused")]
    [InlineData("unnamed")]
    public async Task SongOnlyShown_IsNamedByItsListingWhenItsServiceCannotAnswer(string state)
    {
        var account = await SeedUserAccount("spotify", _userA);
        if (state != "unnamed")
        {
            await using var db = await _factory.CreateDbContextAsync();
            const string payload = """{"Title":"The Black Dog","Artist":"Taylor Swift","Artists":["Taylor Swift"],"Album":"The Tortured Poets Department","DurationMilliseconds":238000}""";
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _userA,
                ProviderAccountId = account.Id,
                ProviderId = "spotify",
                ResourceKind = "track",
                ExternalIdHash = CanonicalCatalogKeys.Hash("shown"),
                SnapshotVersion = 1,
                Protocol = "jellyfin",
                BackendInstanceId = "fixture",
                BackendPrincipalId = _userA.ToString("N"),
                ProviderRevision = "1",
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = "listing",
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var pages = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        pages.SetupGet(item => item.ProviderId).Returns("spotify");
        pages.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        pages.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Failure(ProviderError.ServiceUnavailable()));
        var audio = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        audio.SetupGet(item => item.ProviderId).Returns("spotify");
        audio.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        var playlists = new Mock<IProviderPlaylistCapability>(MockBehavior.Strict);
        playlists.SetupGet(item => item.ProviderId).Returns("spotify");
        playlists.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.ProviderId).Returns("qobuz");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "found")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/track"),
                DateTimeOffset.UtcNow.AddMinutes(1), true, true, new("audio/flac", "flac", "flac"),
                ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x66, 0x4c, 0x61, 0x43])
                }))));
        var catalog = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        catalog.SetupGet(item => item.ProviderId).Returns("qobuz");
        catalog.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        catalog.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("qobuz", [
                new(new("qobuz", ProviderResourceKind.Track, "found"), "The Black Dog", [new("Taylor Swift")],
                    duration: TimeSpan.FromSeconds(238))])));
        catalog.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Failure(ProviderError.ServiceUnavailable()));
        static ProviderCapabilityDescriptor Descriptor(ProviderCapabilityKind kind, ProviderAccountRequirement requirement) =>
            new(kind, ProviderCapabilitySupportState.Supported, requirement, "1", kind switch
            {
                ProviderCapabilityKind.Metadata => ["searchTracks", "getTrack"],
                ProviderCapabilityKind.Streaming => ["getStreamLease"],
                _ => ["getUserPlaylists", "getPlaylistTracks"]
            }, requirement == ProviderAccountRequirement.None ? [] : [ProviderAccountScope.Personal]);
        var service = state switch
        {
            "no-pages" => (IProviderCapability[])[playlists.Object],
            "all-paused" => [pages.Object, audio.Object],
            _ => [pages.Object]
        };
        var registry = new ProviderRegistry([
            new ProviderRegistration(new("spotify", "Spotify", "Fixture", ProviderOrigin.BuiltIn, "1", "1",
                service.Select(item => Descriptor(item.Capability, ProviderAccountRequirement.Required)).ToArray(), new()), service),
            new ProviderRegistration(new("qobuz", "Qobuz", "Fixture", ProviderOrigin.BuiltIn, "1", "1", [
                Descriptor(ProviderCapabilityKind.Streaming, ProviderAccountRequirement.None),
                Descriptor(ProviderCapabilityKind.Metadata, ProviderAccountRequirement.None)
            ], new()), [streaming.Object, catalog.Object])]);
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
            .Returns((string provider, Guid? _, ProviderCapabilityKind _) => new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy,
                provider == "spotify" && state is "pages-paused" or "all-paused" or "unnamed"));
        var accounts = new Mock<IProviderRouteAccountResolver>();
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderRouteAccountResolution(
                new(account.Id, account.ProviderId, account.Scope, account.Revision, account.Enabled, account.OwnerUserId), account.Revision));
        var router = new ProviderRouter(registry, accounts.Object, health.Object, Mock.Of<IProviderRouteSidecarSource>(MockBehavior.Strict), _service);
        var gateway = new ProtocolProviderGateway(router, registry, Mock.Of<IHttpClientFactory>(MockBehavior.Strict), identities: _service,
            audioVerifier: FixtureAudioVerifier.Instance);
        var protocol = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", _userA.ToString("N"),
            new AllstarrPrincipal(_userA, "jellyfin", "fixture", _userA.ToString("N"), "User", false), "shown-play",
            DateTimeOffset.UtcNow.AddMinutes(1), default, new ProtocolClientDescriptor("client", "device"));

        if (state == "unnamed")
        {
            await Assert.ThrowsAsync<ProtocolProviderUnavailableException>(() =>
                gateway.OpenStreamAsync(protocol, "spotify", "shown", ProviderAudioQuality.Any, null));
            return;
        }
        var stream = await gateway.OpenStreamAsync(protocol, "spotify", "shown", ProviderAudioQuality.Any, null);

        Assert.NotNull(stream);
        Assert.Equal("qobuz", stream.ServingProviderId);
        Assert.Equal("found", stream.ServingExternalId);
        stream.Response.Dispose();
        var recording = await _service.ResolveRecordingAsync(Actor(_userA), "ext-spotify-song-shown");
        Assert.NotNull(recording);
        // An app that asks for the song first is answered from what is known about it.
        var known = await gateway.GetSongAsync(protocol, "spotify", "shown");
        Assert.Equal("The Black Dog", known?.Title);
        Assert.Equal("The Tortured Poets Department", known?.Album);
        // The song stays the listener's own: it was named through their account.
        Assert.Null(await _service.ResolveAsync(Context(Actor(_userB), "spotify"), Track("spotify", "shown")));
    }
}
