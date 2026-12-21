using allstarr.Core.Storage;

namespace allstarr.Core.Playlists;

// Every stored match keeps all the candidates it weighed, several kilobytes a row. Playlist publication and rematch
// checks read only a match's decision, so they leave that list in the database.
internal static class PlaylistMatchReads
{
    public static IQueryable<TrackMatchRecord> WithoutCandidates(IQueryable<TrackMatchRecord> query) =>
        query.Select(item => new TrackMatchRecord
        {
            Id = item.Id,
            OwnerUserId = item.OwnerUserId,
            ExternalSnapshotId = item.ExternalSnapshotId,
            LibraryTrackId = item.LibraryTrackId,
            CanonicalRecordingId = item.CanonicalRecordingId,
            State = item.State,
            Confidence = item.Confidence,
            Threshold = item.Threshold,
            DecisionVersion = item.DecisionVersion,
            SourceSnapshotVersion = item.SourceSnapshotVersion,
            LibraryIndexRevision = item.LibraryIndexRevision,
            MatcherVersion = item.MatcherVersion,
            PolicyVersion = item.PolicyVersion,
            CandidateResultsJson = "[]",
            ReasonsJson = item.ReasonsJson,
            WarningsJson = item.WarningsJson,
            CorrelationId = item.CorrelationId,
            DecidedAt = item.DecidedAt,
            Revision = item.Revision
        });

    // A playlist's projection reads a matched service song's length from its candidates; a match to a library song
    // plays the library copy and leaves its list in the database. Opening a long playlist of library songs read
    // megabytes of candidates on every request.
    public static IQueryable<TrackMatchRecord> WithoutLibraryCandidates(IQueryable<TrackMatchRecord> query) =>
        query.Select(item => new TrackMatchRecord
        {
            Id = item.Id,
            OwnerUserId = item.OwnerUserId,
            ExternalSnapshotId = item.ExternalSnapshotId,
            LibraryTrackId = item.LibraryTrackId,
            CanonicalRecordingId = item.CanonicalRecordingId,
            State = item.State,
            Confidence = item.Confidence,
            Threshold = item.Threshold,
            DecisionVersion = item.DecisionVersion,
            SourceSnapshotVersion = item.SourceSnapshotVersion,
            LibraryIndexRevision = item.LibraryIndexRevision,
            MatcherVersion = item.MatcherVersion,
            PolicyVersion = item.PolicyVersion,
            CandidateResultsJson = item.LibraryTrackId == null ? item.CandidateResultsJson : "[]",
            ReasonsJson = item.ReasonsJson,
            WarningsJson = item.WarningsJson,
            CorrelationId = item.CorrelationId,
            DecidedAt = item.DecidedAt,
            Revision = item.Revision
        });
}
