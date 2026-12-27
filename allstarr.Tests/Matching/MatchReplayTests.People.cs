using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;

namespace allstarr.Tests;

/// <summary>
/// Scores the matcher against what people decided: each library song someone pinned to a service song, and each one
/// they rejected for it. The matcher decides every one of those songs again without being told the answer, so two
/// versions run over the same database copy can be compared by how often each is right.
/// </summary>
public sealed partial class MatchReplayTests
{
    internal sealed record PersonChoice(ExternalTrackMatchSnapshot Source, string BackendInstanceId, Guid LibraryTrackId, bool Pinned);

    internal sealed record PeopleData(IReadOnlyList<PersonChoice> Choices,
        IReadOnlyDictionary<string, LocalTrackMatchCandidate[]> Library, int Unusable);

    /// <summary>
    /// Pins: the matcher accepts the pinned song (or another copy of the same recording), accepts another song, only
    /// proposes the pinned one, or misses it. Rejections: it accepts the rejected song, proposes it, or leaves it.
    /// </summary>
    internal sealed record PeopleScore(string Algorithm, int PinsAccepted, int PinsAcceptedAnotherSong, int PinsProposed, int PinsMissed,
        int RejectionsAccepted, int RejectionsProposed, int RejectionsAvoided)
    {
        /// <summary>Of the songs it accepted where a person gave the answer, how many were right.</summary>
        public double? Precision => Ratio(PinsAccepted, PinsAccepted + PinsAcceptedAnotherSong + RejectionsAccepted);

        /// <summary>Of the songs people pinned, how many it finds by itself.</summary>
        public double? Recall => Ratio(PinsAccepted, PinsAccepted + PinsAcceptedAnotherSong + PinsProposed + PinsMissed);

        private static double? Ratio(int part, int whole) => whole == 0 ? null : Math.Round((double)part / whole, 4);
    }

    internal static PeopleData ReadPeople(SqliteConnection db)
    {
        static string? Column(object? value) => value as string;
        var library = Query(db, """
            SELECT Id, OwnerUserId, BackendLibraryId, BackendInstanceId, BackendItemId, FilePath, Title, Artist, Album, AlbumArtist,
                   DurationMilliseconds, Isrc, FileIsrc, MusicBrainzRecordingId, ProviderIdsJson, SourceModifiedAt, IndexedAt
            FROM library_tracks
            """)
            .Where(row => !LibraryTrackRecord.IsGone(new DateTimeOffset(Convert.ToInt64(row[16]), TimeSpan.Zero)))
            // The recording a song is linked to is left out: a pin writes it, so it would give the answer away.
            .Select(row => LocalCopyPreference.ToCandidate(new LibraryTrackRecord
            {
                Id = Guid.Parse((string)row[0]!),
                OwnerUserId = Guid.Parse((string)row[1]!),
                BackendLibraryId = (string)row[2]!,
                BackendInstanceId = (string)row[3]!,
                BackendItemId = (string)row[4]!,
                FilePath = (string)row[5]!,
                Title = (string)row[6]!,
                Artist = (string)row[7]!,
                Album = Column(row[8]),
                AlbumArtist = Column(row[9]),
                DurationMilliseconds = row[10] == null ? null : Convert.ToInt64(row[10]),
                Isrc = Column(row[11]),
                FileIsrc = Column(row[12]),
                MusicBrainzRecordingId = Column(row[13]),
                ProviderIdsJson = (string)row[14]!,
                SourceModifiedAt = new DateTimeOffset(Convert.ToInt64(row[15]), TimeSpan.Zero)
            }))
            .GroupBy(item => item.BackendInstanceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var choices = new List<PersonChoice>();
        var unusable = 0;
        foreach (var row in Query(db, """
            SELECT o.Decision, o.LibraryTrackId, s.BackendInstanceId, s.ProviderId, s.ExternalIdHash, s.PayloadJson, s.Id
            FROM manual_track_overrides o JOIN external_metadata_snapshots s ON s.Id=o.ExternalSnapshotId
            WHERE o.RevokedAt IS NULL AND o.LibraryTrackId IS NOT NULL
            ORDER BY o.Id
            """))
        {
            var target = Guid.Parse((string)row[1]!);
            var instance = (string)row[2]!;
            var source = TrackSnapshotMetadata.MatchingSource(new ExternalMetadataSnapshotRecord
            {
                Id = Guid.Parse((string)row[6]!),
                ProviderId = (string)row[3]!,
                ExternalIdHash = (string)row[4]!,
                PayloadJson = (string)row[5]!
            });
            // The song may have left the library, or its listing may have lost its title, since the person chose.
            if (source == null || library.GetValueOrDefault(instance)?.Any(item => item.LibraryTrackId == target) != true) unusable++;
            else choices.Add(new(source, instance, target, (string)row[0]! == nameof(ManualOverrideDecision.Pin)));
        }
        return new(choices, library, unusable);
    }

    internal static object ScorePeople(PeopleData people, TrackMatchPolicy policy)
    {
        var baseline = new ReplayBaselineEngine(policy);
        var engine = new TrackMatchDecisionEngine(policy);
        var baselineSets = people.Library.ToDictionary(item => item.Key, item => baseline.PrepareCandidates(item.Value));
        var sets = people.Library.ToDictionary(item => item.Key, item => engine.PrepareCandidates(item.Value));
        var (current, _) = Score(ReplayBaselineEngine.AlgorithmVersion, people,
            choice => baseline.Decide(ScopeOf(choice), choice.Source, baselineSets[choice.BackendInstanceId]));
        var (candidate, mistakes) = Score(TrackMatchDecisionEngine.AlgorithmVersion, people,
            choice => engine.Decide(ScopeOf(choice), choice.Source, sets[choice.BackendInstanceId]));
        return new { measured = people.Choices.Count, people.Unusable, current, candidate, mistakes = mistakes.Take(100).ToArray() };

        TrackMatchScope ScopeOf(PersonChoice choice) => new(Owner, choice.BackendInstanceId, null, 2, 1,
            people.Library[choice.BackendInstanceId].Select(item => item.BackendLibraryId!).ToHashSet(StringComparer.Ordinal));
    }

    internal static (PeopleScore Score, IReadOnlyList<object> Mistakes) Score(string algorithm, PeopleData people,
        Func<PersonChoice, TrackMatchDecision> decide)
    {
        var byId = people.Library.Values.SelectMany(items => items).ToDictionary(item => item.LibraryTrackId);
        var counts = new Dictionary<string, int>();
        var mistakes = new List<object>();
        foreach (var choice in people.Choices)
        {
            var decision = decide(choice);
            var accepted = decision.State == TrackMatchReviewState.Accepted;
            var same = decision.SelectedLibraryTrackId is { } id && (id == choice.LibraryTrackId ||
                choice.Pinned && TrackMatchDecisionEngine.SameLibraryRecording(byId[id], byId[choice.LibraryTrackId]));
            // An ambiguous decision selects nothing, but a person is still shown its first candidates.
            var shown = same || !accepted && decision.State != TrackMatchReviewState.Unresolved &&
                decision.Candidates.Any(item => item.LibraryTrackId == choice.LibraryTrackId &&
                    decision.Confidence - item.Confidence <= decision.AmbiguityDelta);
            var outcome = (choice.Pinned, accepted, same, shown) switch
            {
                (true, true, true, _) => nameof(PeopleScore.PinsAccepted),
                (true, true, false, _) => nameof(PeopleScore.PinsAcceptedAnotherSong),
                (true, false, _, true) => nameof(PeopleScore.PinsProposed),
                (true, false, _, false) => nameof(PeopleScore.PinsMissed),
                (false, true, true, _) => nameof(PeopleScore.RejectionsAccepted),
                (false, false, _, true) => nameof(PeopleScore.RejectionsProposed),
                _ => nameof(PeopleScore.RejectionsAvoided)
            };
            counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
            if (outcome is nameof(PeopleScore.PinsAcceptedAnotherSong) or nameof(PeopleScore.PinsMissed) or nameof(PeopleScore.RejectionsAccepted))
            {
                var chosen = byId[choice.LibraryTrackId];
                var picked = decision.SelectedLibraryTrackId is { } selected ? byId[selected] : null;
                mistakes.Add(new
                {
                    outcome,
                    source = new { choice.Source.Title, choice.Source.Artist, choice.Source.Album, choice.Source.DurationMilliseconds, choice.Source.Isrc },
                    person = new { chosen.Title, chosen.Artist, chosen.Album, chosen.DurationMilliseconds, chosen.Isrc },
                    matcher = picked == null ? null : new { picked.Title, picked.Artist, picked.Album, picked.DurationMilliseconds, picked.Isrc },
                    state = decision.State.ToString(),
                    decision.Confidence,
                    decision.Reasons,
                    decision.Warnings
                });
            }
        }
        int Of(string outcome) => counts.GetValueOrDefault(outcome);
        return (new(algorithm, Of(nameof(PeopleScore.PinsAccepted)), Of(nameof(PeopleScore.PinsAcceptedAnotherSong)),
            Of(nameof(PeopleScore.PinsProposed)), Of(nameof(PeopleScore.PinsMissed)), Of(nameof(PeopleScore.RejectionsAccepted)),
            Of(nameof(PeopleScore.RejectionsProposed)), Of(nameof(PeopleScore.RejectionsAvoided))), mistakes);
    }

    [Fact]
    public void PeoplesChoicesAreScoredWithoutTellingTheMatcherTheAnswer()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Execute("""
            CREATE TABLE library_tracks (Id TEXT, OwnerUserId TEXT, BackendLibraryId TEXT, BackendInstanceId TEXT, BackendItemId TEXT,
                FilePath TEXT, Title TEXT, Artist TEXT, Album TEXT, AlbumArtist TEXT, DurationMilliseconds INTEGER, Isrc TEXT, FileIsrc TEXT,
                MusicBrainzRecordingId TEXT, ProviderIdsJson TEXT, SourceModifiedAt INTEGER, IndexedAt INTEGER);
            CREATE TABLE external_metadata_snapshots (Id TEXT, BackendInstanceId TEXT, ProviderId TEXT, ExternalIdHash TEXT, PayloadJson TEXT);
            CREATE TABLE manual_track_overrides (Id INTEGER PRIMARY KEY, Decision TEXT, LibraryTrackId TEXT, ExternalSnapshotId TEXT, RevokedAt INTEGER);
            """);
        var train = Library("Morning Train", "Ada Reed", 200_000);
        var harbour = Library("Harbour", "Ada Reed", 180_000);
        var renamed = Library("Something Else", "June Park", 240_000);
        var gone = Library("Old Song", "June Park", 150_000, indexed: false);
        Choose("Pin", train, "Morning Train", "Ada Reed", 200_000);
        Choose("Pin", renamed, "Harbour", "Ada Reed", 180_000);
        Choose("Pin", renamed, "Nothing Like It", "Otis Lane", 90_000);
        Choose("Reject", harbour, "Harbour", "Ada Reed", 180_000);
        Choose("Reject", harbour, "Harbour", "Ada Reed", 300_000);
        Choose("Pin", gone, "Old Song", "June Park", 150_000);
        Choose("Pin", train, "Harbour", "Ada Reed", 180_000, revoked: true);

        var people = ReadPeople(db);
        Assert.Equal(1, people.Unusable);
        var engine = new TrackMatchDecisionEngine();
        var (score, mistakes) = Score("test", people, choice => engine.Decide(Scope(), choice.Source,
            engine.PrepareCandidates(people.Library["backend"])));
        Assert.Equal(new PeopleScore("test", 1, 1, 0, 1, 1, 0, 1), score);
        Assert.Equal(0.3333, score.Precision);
        Assert.Equal(0.3333, score.Recall);
        Assert.Equal(3, mistakes.Count);
        // Both versions are in the report, so one run already compares them.
        var report = JsonSerializer.SerializeToElement(ScorePeople(people, new TrackMatchPolicy()), JsonOptions);
        Assert.Equal(1, report.GetProperty("current").GetProperty("pinsAccepted").GetInt32());
        Assert.Equal(TrackMatchDecisionEngine.AlgorithmVersion, report.GetProperty("candidate").GetProperty("algorithm").GetString());

        void Execute(string sql, params (string Name, object? Value)[] values)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        Guid Library(string title, string artist, long duration, bool indexed = true)
        {
            var id = Guid.NewGuid();
            Execute("""
                INSERT INTO library_tracks VALUES ($id, $owner, 'music', 'backend', $item, 'song.flac', $title, $artist, 'Night Lines', NULL,
                    $duration, NULL, NULL, NULL, '{}', 0, $indexed)
                """, ("$id", id.ToString()), ("$owner", Owner.ToString()), ("$item", id.ToString("N")), ("$title", title), ("$artist", artist),
                ("$duration", duration), ("$indexed", (indexed ? DateTimeOffset.UnixEpoch.AddYears(50) : LibraryTrackRecord.Gone).UtcTicks));
            return id;
        }

        void Choose(string decision, Guid target, string title, string artist, long duration, bool revoked = false)
        {
            var id = Guid.NewGuid();
            Execute("INSERT INTO external_metadata_snapshots VALUES ($id, 'backend', 'deezer', $hash, $payload)",
                ("$id", id.ToString()), ("$hash", id.ToString("N")), ("$payload", JsonSerializer.Serialize(new
                { Title = title, Artists = new[] { artist }, Album = "Night Lines", DurationMilliseconds = duration })));
            Execute("INSERT INTO manual_track_overrides (Decision, LibraryTrackId, ExternalSnapshotId, RevokedAt) VALUES ($decision, $target, $id, $revoked)",
                ("$decision", decision), ("$target", target.ToString()), ("$id", id.ToString()), ("$revoked", revoked ? 1L : null));
        }
    }
}
