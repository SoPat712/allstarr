using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed class PlaylistTargetClaimTests
{
    private static readonly Guid Recording = Guid.CreateVersion7();

    [Fact]
    public void TheExactCopyIsClaimedAndNothingIsReplaced()
    {
        var one = Track("one", "One");
        var claims = Find([Included(one)], ["manual", "one", "one"], [one]);

        Assert.Empty(claims.Replaced);
        Assert.Empty(claims.Streamed);
    }

    [Fact]
    public void AnotherFileOfTheSameRecordingIsReplacedOnce()
    {
        var one = Track("one", "One");
        var copy = Track("one-copy", "One", recording: Recording);
        var other = Track("one-copy-2", "One", recording: Recording);
        var claims = Find([Included(one, Recording)], ["one-copy", "one-copy-2"], [one, copy, other]);

        Assert.Equal(["one-copy"], claims.Replaced);
    }

    [Fact]
    public void FilesTheIdentityOwnerKeepsApartAreNotTheSameSong()
    {
        var one = Track("one", "One", recording: Recording);
        var copy = Track("one-other", "One", recording: Guid.CreateVersion7());
        var live = Track("one-live", "One (Live)");

        Assert.Empty(Find([Included(one, Recording)], ["one-other", "one-live"], [one, copy, live]).Replaced);
    }

    [Fact]
    public void ACopyTheSyncWroteUnderAnOlderItemIsReplaced()
    {
        var one = Track("one-new", "One");
        var claims = Find([Included(one)], ["one-old", "manual"], [one],
            [new PlaylistOwnedEntry("one-old", one.Id)]);

        Assert.Equal(["one-old"], claims.Replaced);
    }

    [Fact]
    public void TheLibraryCopyOfASongThatNowStreamsIsClaimedAsStreamed()
    {
        var kept = Track("kept", "Song", recording: Recording);
        var streamed = Entry(PlaylistPreviewEntryStatus.Streamed, null, null,
            new PlaylistResolvedRoute(TrackRouteKind.External, ProviderId: "fixture", ExternalId: "song", CanonicalRecordingId: Recording));
        var claims = Find([streamed], ["kept", "unrelated"], [kept, Track("unrelated", "Else")]);

        Assert.Empty(claims.Replaced);
        Assert.Equal(["kept"], claims.Streamed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListenersCopyOfASongThatStreamsIsThatSongsEntryAndIsNotTakenOut(bool syncOwned)
    {
        var kept = Track("kept", "Song", recording: Recording);
        var streamed = Entry(PlaylistPreviewEntryStatus.Streamed, null, null,
            new PlaylistResolvedRoute(TrackRouteKind.External, ProviderId: "fixture", ExternalId: "song", CanonicalRecordingId: Recording));
        PlaylistOwnedEntry[] owned = syncOwned ? [new("kept", kept.Id)] : [];
        var plan = new PlaylistMaterializationPlan(PlaylistPlanMode.Reconcile, Guid.NewGuid(), Guid.NewGuid(), "1", false,
            new("jellyfin", "backend", "playlist"), new("v1", 1, true, true), new(null, null, null), "key", [], [streamed]);
        var tracks = new Dictionary<string, LibraryTrackRecord> { ["kept"] = kept };

        var (taken, superseded) = PlaylistListenerCopies.Take(plan, [], ["kept"], tracks, owned);

        Assert.Empty(superseded);
        Assert.Equal(syncOwned ? [] : ["kept"], taken.OrderedBackendItemIds);
        Assert.Equal(!syncOwned, taken.Entries[0].AddedByListener);
        Assert.Equal(syncOwned ? ["kept"] : [], Find(taken.Entries, ["kept"], [kept], owned).Streamed);
    }

    private static PlaylistTargetClaims Find(IReadOnlyList<PlaylistPreviewEntry> entries, IReadOnlyList<string> target,
        IEnumerable<LibraryTrackRecord> tracks, IReadOnlyCollection<PlaylistOwnedEntry>? owned = null) =>
        PlaylistTargetClaim.Find(entries, target, tracks.ToDictionary(item => item.BackendItemId), owned ?? []);

    private static PlaylistPreviewEntry Included(LibraryTrackRecord track, Guid? recording = null) =>
        Entry(PlaylistPreviewEntryStatus.Included, track.Id, track.BackendItemId,
            new PlaylistResolvedRoute(TrackRouteKind.Local, track.Id, track.BackendItemId, "backend", CanonicalRecordingId: recording));

    private static PlaylistPreviewEntry Entry(PlaylistPreviewEntryStatus status, Guid? track, string? item, PlaylistResolvedRoute route) =>
        new(Guid.CreateVersion7(), 0, "source", status, track, item, status == PlaylistPreviewEntryStatus.Included ? 0 : null,
            [], [], ResolvedRoute: route);

    private static LibraryTrackRecord Track(string item, string title, Guid? recording = null) => new()
    {
        Id = Guid.CreateVersion7(),
        CanonicalRecordingId = recording,
        BackendLibraryId = "music",
        Protocol = "jellyfin",
        BackendInstanceId = "backend",
        BackendItemId = item,
        FilePath = $"/music/Artist/{item}.flac",
        Title = title,
        Artist = "Artist",
        Album = "Album",
        DurationMilliseconds = 180_000
    };
}
