using allstarr.Core.Matching;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Theory]
    [InlineData("free", TrackMatchState.Suggested)]
    [InlineData("rejected", TrackMatchState.Unresolved)]
    [InlineData("taken", TrackMatchState.Unresolved)]
    [InlineData("in library", TrackMatchState.Unresolved)]
    public async Task ASongAtTheSamePlaceOnItsAlbumIsSuggestedUnlessEitherIsSpokenFor(string song, TrackMatchState expected)
    {
        var (recording, copy) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = _factory.CreateDbContext())
        {
            db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = _user, CreatedAt = _now, UpdatedAt = _now });
            var identity = ProviderIdentity("source-9");
            identity.CanonicalRecordingId = recording;
            db.ProviderTrackIdentities.Add(identity);
            var track = Local(copy, "local-9", "source-9", "Night Drive");
            track.ProviderIdsJson = "{}";
            db.LibraryTracks.Add(track);
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("first", Entry(0, "entry-9", "source-9", "Yakou"));
        await _service.RefreshAsync(Context(), _link);
        await using (var db = _factory.CreateDbContext())
        {
            var decision = await db.TrackMatches.SingleAsync();
            Assert.Equal(TrackMatchState.Unresolved, decision.State);
            if (song == "rejected") db.ManualTrackOverrides.Add(Override(decision.ExternalSnapshotId, ManualOverrideDecision.Reject, copy));
            if (song == "taken") (await db.LibraryTracks.SingleAsync(item => item.Id == copy)).CanonicalRecordingId = _canonical;
            if (song == "in library") (await db.LibraryTracks.SingleAsync(item => item.Id == _trackTwo)).CanonicalRecordingId = recording;
            await db.SaveChangesAsync();
        }

        await new AlbumPlaceSuggestions(_factory, new TestBackendLibraryAccess(_factory, "music"), _trackMatches)
            .SuggestAsync(Context(), [new("local-9", "fixture", "source-9")], default);

        async Task<TrackMatchRecord> LatestAsync()
        {
            await using var db = _factory.CreateDbContext();
            return await db.TrackMatches.OrderByDescending(item => item.DecisionVersion).FirstAsync();
        }
        var latest = await LatestAsync();
        Assert.Equal(expected, latest.State);
        if (expected != TrackMatchState.Suggested) return;
        Assert.Equal(copy, TrackMatchOverridePolicy.TopCandidateLibraryTrackId(latest.CandidateResultsJson));
        // Until a person says so, the playlist doesn't play the library's song.
        Assert.Null(latest.LibraryTrackId);

        // The library changed, so the next sync matches the song again. The suggestion stands while its song is there.
        await using (var db = _factory.CreateDbContext())
        {
            db.LibraryTracks.Add(Local(Guid.CreateVersion7(), "local-10", "source-10", "Something else"));
            await db.SaveChangesAsync();
        }
        await _service.RefreshAsync(Context(), _link);
        var kept = await LatestAsync();
        Assert.Equal((latest.DecisionVersion + 1, TrackMatchState.Suggested), (kept.DecisionVersion, kept.State));
        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.Where(item => item.Id == copy).ExecuteDeleteAsync();
        await _service.RefreshAsync(Context(), _link);
        Assert.Equal(TrackMatchState.Unresolved, (await LatestAsync()).State);
    }
}
