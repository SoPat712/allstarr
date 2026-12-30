using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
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
    // Nearly all songs of a sync were in the last one. They are read and linked to the library together; only new songs,
    // and songs whose recording can still learn an ISRC, are remembered one by one.
    [Fact]
    public async Task PlaylistImport_RemembersOnlyWhatIsNewAndStillLinksKnownSongsToTheLibrary()
    {
        var account = await SeedUserAccount("spotify", _userA);
        var playlist = new ProviderExternalResourceId("spotify", ProviderResourceKind.Playlist, "liked-songs");
        ProviderPlaylistTrack Entry(int position, string id, string title, string? isrc) => new(position, Track("spotify", id),
            metadata: new(Track("spotify", id), title, [new("Artist")], duration: TimeSpan.FromMinutes(3), isrc: isrc));
        var tracks = new[] { Entry(0, "one", "First song", "USRC17607839"), Entry(1, "two", "Second song", null) };
        var capability = new Mock<IProviderPlaylistCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(() => ProviderOutcome<ProviderPlaylistTrackPage>.Success(new(
                new(playlist, "Liked Songs", new("Owner"), "revision", trackCount: tracks.Length), new("spotify", tracks))));
        var registry = new Mock<IProviderRegistry>();
        registry.Setup(item => item.GetRequiredCapability<IProviderPlaylistCapability>("spotify", ProviderCapabilityKind.Playlist))
            .Returns(capability.Object);
        var asked = new List<string>();
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderExternalResourceId>(),
                It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderExecutionContext context, ProviderExternalResourceId track, string publicId, ProviderIdentityScope scope, string? isrc, CancellationToken token) =>
            {
                asked.Add(track.Value);
                return _service.RememberSourceAsync(context, track, publicId, scope, isrc, token);
            });
        identities.Setup(item => item.GetRememberedSourcesAsync(It.IsAny<ProviderExecutionContext>(),
                It.IsAny<IReadOnlyCollection<(ProviderExternalResourceId, string?)>>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderExecutionContext context, IReadOnlyCollection<(ProviderExternalResourceId, string?)> songs, CancellationToken token) =>
                _service.GetRememberedSourcesAsync(context, songs, token));
        identities.Setup(item => item.LinkLibraryRecordingsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderActorContext actor, string correlation, IReadOnlyCollection<Guid> recordings, CancellationToken token) =>
                _service.LinkLibraryRecordingsAsync(actor, correlation, recordings, token));
        var gateway = new ProviderPlaylistSourceGateway(registry.Object, new(), _factory, _clock, identities.Object);
        async Task<Guid?[]> SyncAsync()
        {
            asked.Clear();
            var snapshot = await gateway.CollectAsync(new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", _userA.ToString("N"),
                new AllstarrPrincipal(_userA, "jellyfin", "fixture", _userA.ToString("N"), "User", false),
                "playlist-import", _clock.UtcNow.AddMinutes(5), default), new PlaylistLinkRecord
                {
                    OwnerUserId = _userA,
                    ProviderAccountId = account.Id,
                    SourceProviderId = "spotify",
                    SourcePlaylistId = "liked-songs",
                    TargetProtocol = "jellyfin",
                    TargetBackendInstanceId = "fixture"
                }, default);
            return snapshot.Entries.Select(entry => entry.CanonicalRecordingId).ToArray();
        }

        var first = await SyncAsync();
        Assert.Equal(["one", "two"], asked);
        Assert.All(first, recording => Assert.NotNull(recording));

        var added = await SeedLinkLibraryTrackAsync("Artist", null, 180000, isrc: "USRC17607839", title: "First song", createRecording: false);
        Assert.Equal(first, await SyncAsync());
        Assert.Empty(asked);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(first[0], (await db.LibraryTracks.SingleAsync(item => item.Id == added.Id)).CanonicalRecordingId);

        // The second song now comes with an ISRC its recording doesn't have, and there is a third song.
        tracks = [tracks[0], Entry(1, "two", "Second song", "GBAYE0601498"), Entry(2, "three", "Third song", null)];
        var third = await SyncAsync();
        Assert.Equal(["two", "three"], asked);
        Assert.Equal(first, third.Take(2));
        Assert.NotNull(third[2]);
        await SyncAsync();
        Assert.Empty(asked);
    }
}
