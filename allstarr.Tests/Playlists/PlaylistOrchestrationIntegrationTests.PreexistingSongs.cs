using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

// A linked media-server playlist follows the source's order: songs already in it that are source songs are the sync's,
// and only the songs the source doesn't have stay the listener's, after the source's songs.
public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APreexistingSourceSongMovesIntoSourceOrderAndFollowsTheSourceOut(bool mirrorStale)
    {
        await LinkExistingPlaylistAsync(mirrorStale);
        _target.Seed("existing", ["manual", "local-1"]);
        _source.Snapshot = Snapshot("only-two", Entry(0, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 3001));
        Assert.Equal(["local-2", "manual", "local-1"], await ExistingMembersAsync());

        // The source adds the song the listener already had: the next run puts it in the source's place.
        _source.Snapshot = Snapshot("one-then-two", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        var claimed = await _service.RunAsync(Context(), new(_link, 3002));
        Assert.Equal("verified", await VerificationAsync(claimed.RunId));
        Assert.Equal(["local-1", "local-2", "manual"], await ExistingMembersAsync());
        Assert.Equal(["local-1", "local-2"], await ActiveEntriesAsync());

        _source.Snapshot = Snapshot("two-again", Entry(0, "two-again", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 3003));
        Assert.Equal(mirrorStale ? ["local-2", "manual"] : new[] { "local-2", "local-1", "manual" },
            await ExistingMembersAsync());
        Assert.Equal(mirrorStale ? ["local-2"] : new[] { "local-1", "local-2" }, await ActiveEntriesAsync());
    }

    [Fact]
    public async Task OnlyOneCopyOfARepeatedSongIsClaimedAndTheOtherStaysTheListeners()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        _target.Seed("existing", ["local-1", "manual", "local-1"]);
        _source.Snapshot = Snapshot("one", Entry(0, "one", "source-1", "One"));
        var first = await _service.RunAsync(Context(), new(_link, 3011));
        Assert.Equal("verified", await VerificationAsync(first.RunId));
        Assert.Equal(["local-1", "manual", "local-1"], await ExistingMembersAsync());
        Assert.Equal(["local-1"], await ActiveEntriesAsync());

        _source.Snapshot = Snapshot("none");
        await ConfirmEmptySourceAsync();
        var removed = await _service.RunAsync(Context(), new(_link, 3012));
        Assert.Equal("verified", await VerificationAsync(removed.RunId));
        Assert.Equal(["manual", "local-1"], await ExistingMembersAsync());
        Assert.Empty(await ActiveEntriesAsync());
        await using var db = await _factory.CreateDbContextAsync();
        Assert.NotNull((await db.PlaylistTargetMemberships.SingleAsync()).RemovalConfirmedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherFileOfASourceSongTheListenerAddedIsTheSourceSongsEntry(bool planCopyAlreadyThere)
    {
        await LinkExistingPlaylistAsync(mirrorStale: false);
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var copy = Local(Guid.CreateVersion7(), "local-1-copy", "unused", "One");
            copy.FilePath = "/music/Artist/One (1).flac";
            copy.ProviderIdsJson = "{}";
            setup.LibraryTracks.Add(copy);
            await setup.SaveChangesAsync();
        }
        _target.Seed("existing", planCopyAlreadyThere
            ? ["manual", "local-1-copy", "local-1"]
            : ["manual", "local-1-copy"]);
        _source.Snapshot = Snapshot("one-two", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));

        var result = await _service.RunAsync(Context(), new(_link, 3021));

        // When both files are there by hand the source song's entry is the matched one, and both stay the listener's.
        Assert.Equal(planCopyAlreadyThere ? ["local-1", "local-2", "manual", "local-1-copy"] : new[] { "local-1-copy", "local-2", "manual" },
            await ExistingMembersAsync());
        Assert.Empty(_target.LastWrite!.SyncOwnedBackendItemIds);
        Assert.Equal(["local-2"], await ActiveEntriesAsync());
        Assert.Equal("verified", await VerificationAsync(result.RunId));
    }

    [Fact]
    public async Task ACopyTheListenerAddsStandsInForTheSyncedOneUntilTheyRemoveIt()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await AddLibrarySongAsync("local-1-copy", "One");
        var source = Snapshot("one-two", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        _source.Snapshot = source;
        _target.Seed("existing", ["manual"]);
        await _service.RunAsync(Context(), new(_link, 3051));
        Assert.Equal(["local-1", "local-2", "manual"], await ExistingMembersAsync());

        _target.Seed("existing", ["local-1", "local-2", "manual", "local-1-copy"]);
        foreach (var generation in new[] { 3052, 3053 })
        {
            var run = await _service.RunAsync(Context(), new(_link, generation));
            Assert.Equal("verified", await VerificationAsync(run.RunId));
            Assert.Equal(["local-1-copy", "local-2", "manual"], await ExistingMembersAsync());
            Assert.Equal(["local-2"], await ActiveEntriesAsync());
        }
        var shown = await ShownAsync();
        Assert.Equal(["local-1-copy", "local-2", "manual"], shown.Select(item => item.BackendItemId));
        Assert.NotNull(shown[0].SourceMetadata);

        // Taken out by the listener, the song is the sync's own copy again.
        _target.Seed("existing", ["local-2", "manual"]);
        await _service.RunAsync(Context(), new(_link, 3054));
        Assert.Equal(["local-1", "local-2", "manual"], await ExistingMembersAsync());
        Assert.Equal(["local-1", "local-2"], await ActiveEntriesAsync());
    }

    [Fact]
    public async Task ACopyTheListenerAddedStaysWhenTheSourceDropsTheSong()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await AddLibrarySongAsync("local-1-copy", "One");
        _target.Seed("existing", ["local-1-copy"]);
        _source.Snapshot = Snapshot("one-two", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 3061));
        Assert.Equal(["local-1-copy", "local-2"], await ExistingMembersAsync());

        _source.Snapshot = Snapshot("two", Entry(0, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 3062));
        Assert.Equal(["local-2", "local-1-copy"], await ExistingMembersAsync());
    }

    [Fact]
    public async Task TwoCopiesTheListenerAddedBothStayOnEverySync()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await AddLibrarySongAsync("local-1-copy", "One");
        _target.Seed("existing", ["local-1", "local-1-copy"]);
        _source.Snapshot = Snapshot("one", Entry(0, "one", "source-1", "One"));
        foreach (var generation in new[] { 3071, 3072 })
        {
            await _service.RunAsync(Context(), new(_link, generation));
            Assert.Equal(["local-1", "local-1-copy"], await ExistingMembersAsync());
        }
    }

    [Theory]
    [InlineData("Paper Boats (Artist's Version)", "Artist", "Artist", "suggested")]
    [InlineData("Paper Boats", "Artist, First Guest", "Artist, Someone Unrelated", "unresolved")]
    public async Task ASongTheMatcherOnlyProposedIsPlacedOnceTheListenerAddedIt(
        string title, string artists, string libraryArtist, string outcome)
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await AddLibrarySongAsync("boats", "Paper Boats", artist: libraryArtist);
        _source.Snapshot = Snapshot("boats-two",
            Entry(0, "boats", "source-boats", title) with { Artists = artists.Split(", ") }, Entry(1, "two", "source-2", "Two"));
        _target.Seed("existing", ["manual"]);
        var without = await _service.RunAsync(Context(), new(_link, 3081));
        Assert.Equal(["local-2", "manual"], await ExistingMembersAsync());
        Assert.Equal((PlaylistEntryOutcome.Skipped, outcome), await FirstResultAsync(without.RunId));

        _target.Seed("existing", ["local-2", "manual", "boats"]);
        var placed = await _service.RunAsync(Context(), new(_link, 3082));
        Assert.Equal(["boats", "local-2", "manual"], await ExistingMembersAsync());
        Assert.Equal((PlaylistEntryOutcome.Added, "included"), await FirstResultAsync(placed.RunId));
        Assert.Equal("verified", await VerificationAsync(placed.RunId));
        Assert.Equal(["local-2"], await ActiveEntriesAsync());
        var shown = await ShownAsync();
        Assert.Equal(["boats", "local-2", "manual"], shown.Select(item => item.BackendItemId));
        Assert.Equal((TrackRouteKind.Local, title), (shown[0].RouteKind, shown[0].SourceMetadata!.Title));

        _target.Seed("existing", ["local-2", "manual"]);
        var after = await _service.RunAsync(Context(), new(_link, 3083));
        Assert.Equal(["local-2", "manual"], await ExistingMembersAsync());
        Assert.Equal((PlaylistEntryOutcome.Skipped, outcome), await FirstResultAsync(after.RunId));
    }

    [Fact]
    public async Task ALongerVersionTheListenerAddedStaysASongOfItsOwn()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await AddLibrarySongAsync("local-1-long", "One", durationMilliseconds: 189_500);
        _target.Seed("existing", ["local-1-long"]);
        _source.Snapshot = Snapshot("one", Entry(0, "one", "source-1", "One"));

        await _service.RunAsync(Context(), new(_link, 3091));

        Assert.Equal(["local-1", "local-1-long"], await ExistingMembersAsync());
        Assert.Equal(["local-1", "local-1-long"], (await ShownAsync()).Select(item => item.BackendItemId));
    }

    [Fact]
    public async Task AnUnrelatedSongWithTheSameTitleStaysTheListeners()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var live = Local(Guid.CreateVersion7(), "local-1-live", "unused", "One (Live)");
            live.ProviderIdsJson = "{}";
            setup.LibraryTracks.Add(live);
            await setup.SaveChangesAsync();
        }
        _target.Seed("existing", ["local-1-live"]);
        _source.Snapshot = Snapshot("one", Entry(0, "one", "source-1", "One"));

        await _service.RunAsync(Context(), new(_link, 3031));

        Assert.Equal(["local-1", "local-1-live"], await ExistingMembersAsync());
        Assert.Equal(["local-1"], await ActiveEntriesAsync());
    }

    [Fact]
    public async Task ASongTheListenerAddedIsShownByItsLibraryNameAfterTheSourcesSongs()
    {
        await LinkExistingPlaylistAsync(mirrorStale: true);
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var manual = Local(Guid.CreateVersion7(), "manual", "unused", "Added by hand");
            manual.Artist = "Someone Else";
            manual.Album = "Their Album";
            manual.ProviderIdsJson = "{}";
            setup.LibraryTracks.Add(manual);
            await setup.SaveChangesAsync();
        }
        // "unlisted" is in the playlist too, but the library index doesn't know it: it keeps the id it came with.
        _target.Seed("existing", ["manual", "local-1", "unlisted"]);
        _source.Snapshot = Snapshot("one", Entry(0, "one", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 3041));

        var shown = (await GoneReaders().Virtualization.ReadAsync(Context(),
            PlaylistVirtualizationService.CreateProtocolId(_link)))!.Tracks;

        Assert.Equal(["local-1", "manual", "unlisted"], shown.Select(item => item.BackendItemId));
        Assert.Equal(("Added by hand", "Someone Else", "Their Album"), (shown[1].Title, shown[1].Artist, shown[1].Album));
        Assert.Equal(TrackRouteKind.Local, shown[1].RouteKind);
        Assert.Null(shown[1].SourceMetadata);
        Assert.Equal(("unlisted", "Unknown Artist"), (shown[2].Title, shown[2].Artist));
    }

    private async Task AddLibrarySongAsync(string item, string title, string artist = "Artist", long durationMilliseconds = 180_000)
    {
        await using var setup = await _factory.CreateDbContextAsync();
        var song = Local(Guid.CreateVersion7(), item, "unused", title);
        song.Artist = artist;
        song.DurationMilliseconds = durationMilliseconds;
        song.ProviderIdsJson = "{}";
        setup.LibraryTracks.Add(song);
        await setup.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<VirtualPlaylistTrack>> ShownAsync() =>
        (await GoneReaders().Virtualization.ReadAsync(Context(), PlaylistVirtualizationService.CreateProtocolId(_link)))!.Tracks;

    private async Task<(PlaylistEntryOutcome, string?)> FirstResultAsync(Guid? runId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var result = await db.PlaylistSyncEntryResults.SingleAsync(item => item.PlaylistSyncRunId == runId && item.SourcePosition == 0);
        return (result.Outcome, result.OutcomeCode);
    }

    private async Task LinkExistingPlaylistAsync(bool mirrorStale)
    {
        await using var setup = await _factory.CreateDbContextAsync();
        var link = await setup.PlaylistLinks.SingleAsync();
        link.TargetPlaylistId = "existing";
        link.DestinationMode = PlaylistDestinationMode.Existing;
        link.PreserveManualEntries = true;
        link.MirrorStaleEntries = mirrorStale;
        await setup.SaveChangesAsync();
    }

    private async Task<string?> VerificationAsync(Guid? runId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return (await db.PlaylistSyncRuns.SingleAsync(item => item.Id == runId)).VerificationCode;
    }

    private async Task<string[]> ExistingMembersAsync() =>
        (await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "existing", default))
        .Value!.Members.Select(item => item.BackendItemId).ToArray();

    private async Task<string[]> ActiveEntriesAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return (await db.PlaylistTargetMemberships.Where(item => item.Active).Select(item => item.TargetEntryId)
            .ToListAsync()).Order(StringComparer.Ordinal).ToArray();
    }
}
