using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Moq;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    [Fact]
    public async Task PlaylistImport_KeepsEverySongWhenRememberingThemRunsOutOfTime()
    {
        var account = await SeedUserAccount("spotify", _userA);
        var playlist = new ProviderExternalResourceId("spotify", ProviderResourceKind.Playlist, "liked-songs");
        var capability = new Mock<IProviderPlaylistCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(),
            It.IsAny<ProviderPlaylistTracksRequest>())).ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Success(new(
                new(playlist, "Liked Songs", new("Owner"), "revision", trackCount: 3),
                new("spotify", [new(0, Track("spotify", "one")), new(1, Track("spotify", "two")), new(2, Track("spotify", "three"))]))));
        var registry = new Mock<IProviderRegistry>();
        registry.Setup(item => item.GetRequiredCapability<IProviderPlaylistCapability>("spotify", ProviderCapabilityKind.Playlist))
            .Returns(capability.Object);
        var remembered = Guid.NewGuid();
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderExternalResourceId>(id => id.Value == "one"), It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(remembered);
        identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderExternalResourceId>(id => id.Value != "one"), It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The provider execution deadline has expired."));
        var gateway = new ProviderPlaylistSourceGateway(registry.Object, new(), _factory, _clock, identities.Object);
        var protocol = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", _userA.ToString("N"),
            new AllstarrPrincipal(_userA, "jellyfin", "fixture", _userA.ToString("N"), "User", false),
            "playlist-import", _clock.UtcNow.AddMinutes(5), default);

        var snapshot = await gateway.CollectAsync(protocol, new PlaylistLinkRecord
        {
            OwnerUserId = _userA,
            ProviderAccountId = account.Id,
            SourceProviderId = "spotify",
            SourcePlaylistId = "liked-songs",
            TargetProtocol = "jellyfin",
            TargetBackendInstanceId = "fixture"
        }, default);

        Assert.Equal(["one", "two", "three"], snapshot.Entries.Select(entry => entry.TrackId!.Value));
        Assert.Equal(remembered, snapshot.Entries[0].CanonicalRecordingId);
        Assert.All(snapshot.Entries.Skip(1), entry => Assert.Null(entry.CanonicalRecordingId));
    }
}
