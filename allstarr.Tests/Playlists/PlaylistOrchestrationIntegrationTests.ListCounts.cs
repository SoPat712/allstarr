using System.Data.Common;
using allstarr.Core.Capabilities;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Fact]
    public async Task PlaylistListSummaries_CountLikeTheFullProjectionWithoutBuildingSongs()
    {
        // Library songs with a duplicate, a pinned service song, a missing song, a rejected song, a review suggestion,
        // a rejected top candidate and a song the newer sync removed; then a second listener's playlist.
        CollectedPlaylistSourceEntry[] kept =
        [
            Entry(0, "one", "source-1", "One"), Entry(1, "one-again", "source-1", "One"), Entry(2, "two", "source-2", "Two"),
            Entry(3, "external", "source-external", "External"), Entry(4, "missing", "missing", "Missing"),
            Entry(5, "rejected", "source-rejected", "Rejected"), Entry(6, "review", "source-review", "Review"),
            Entry(7, "rejected-pick", "source-rejected-pick", "Rejected pick")
        ];
        _source.Snapshot = Snapshot("counts-first", [.. kept, Entry(8, "dropped", "source-dropped", "Dropped")]);
        await _service.RunAsync(Context(), new(_link, 1));
        _source.Snapshot = Snapshot("counts-second", kept);
        await _service.RunAsync(Context(), new(_link, 2));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            async Task<ExternalMetadataSnapshotRecord> External(string source) =>
                await db.ExternalMetadataSnapshots.SingleAsync(item => item.ExternalIdHash == Hash(source));
            async Task<TrackMatchRecord> LatestMatch(Guid external) => await db.TrackMatches
                .Where(item => item.ExternalSnapshotId == external).OrderByDescending(item => item.DecisionVersion).FirstAsync();
            var pin = Override((await External("source-external")).Id, ManualOverrideDecision.Pin, null);
            pin.TargetProviderId = "deezer";
            pin.TargetExternalId = "external-song";
            db.ManualTrackOverrides.Add(pin);
            db.ManualTrackOverrides.Add(Override((await External("source-rejected")).Id, ManualOverrideDecision.Reject, null));
            var review = await LatestMatch((await External("source-review")).Id);
            review.State = TrackMatchState.Suggested;
            review.LibraryTrackId = null;
            review.CanonicalRecordingId = _canonical;
            // A rejection of a library copy that is only the match's top candidate: counting must read that candidate.
            var picked = await External("source-rejected-pick");
            var pick = await LatestMatch(picked.Id);
            pick.State = TrackMatchState.Suggested;
            pick.LibraryTrackId = null;
            pick.CanonicalRecordingId = _canonical;
            pick.CandidateResultsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new { LibraryTrackId = _trackTwo, IsLocal = true } });
            db.ManualTrackOverrides.Add(Override(picked.Id, ManualOverrideDecision.Reject, _trackTwo));
            await db.SaveChangesAsync();
        }
        var other = Guid.CreateVersion7();
        var otherAccount = Guid.CreateVersion7();
        var otherLink = Link();
        otherLink.Id = Guid.CreateVersion7();
        otherLink.OwnerUserId = other;
        otherLink.ProviderAccountId = otherAccount;
        otherLink.SourcePlaylistId = "other-playlist";
        otherLink.SourcePlaylistIdHash = Hash("other-playlist");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.Add(new()
            {
                Id = other,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "other",
                DisplayName = "Other listener",
                Enabled = true,
                CreatedAt = _now,
                UpdatedAt = _now,
                LastSeenAt = _now
            });
            db.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = otherAccount,
                OwnerUserId = other,
                ProviderId = "fixture",
                DisplayName = "Other fixture",
                Enabled = true,
                CreatedAt = _now,
                UpdatedAt = _now
            });
            db.PlaylistLinks.Add(otherLink);
            await db.SaveChangesAsync();
        }
        _source.Snapshot = new("fixture", otherAccount, Hash("other-playlist"), "other-first", "etag-other-first", "Other Mix",
            null, null, [Entry(0, "other-one", "source-1", "One"), Entry(1, "other-missing", "other-missing", "Gone")]);
        await _service.RunAsync(ScopedContext(other, "backend", "other"), new(otherLink.Id, 1));
        Guid[] links = [_link, otherLink.Id, Guid.CreateVersion7()];

        var commands = new SqlLog();
        var factory = new DbFactory(new DbContextOptionsBuilder<AllstarrDbContext>()
            .UseSqlite(_database.ConnectionString)
            .AddInterceptors(new SqlitePragmaInterceptor(), commands).Options);
        var access = new TestBackendLibraryAccess(factory, "music");
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer", "fixture"]);
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(
                System.Collections.Immutable.ImmutableDictionary<ProviderCapabilityKind, System.Collections.Immutable.ImmutableArray<string>>.Empty,
                System.Collections.Immutable.ImmutableHashSet<string>.Empty, "Lossless", 0));
        var reader = new DurablePlaylistProjectionReader(factory, access, gateway.Object, policies.Object);

        async Task<(IReadOnlyDictionary<Guid, DurablePlaylistProjection> Full, IReadOnlyDictionary<Guid, DurablePlaylistSummary> Summaries)>
            Compare(Guid? owner, Guid viewer, int expected)
        {
            var full = await reader.ReadByLinkIdsAsync(owner, links, viewerUserId: viewer);
            var summaries = await reader.ReadSummariesByLinkIdsAsync(owner, links, viewerUserId: viewer);
            Assert.Equal(expected, full.Count);
            Assert.Equal(full.Keys.Order(), summaries.Keys.Order());
            foreach (var (id, projection) in full)
            {
                var summary = summaries[id];
                Assert.Equal(ProjectedListFields(projection), SummaryListFields(summary));
                // The list shows route coverage in this order.
                Assert.Equal(projection.RouteCounts.ToArray(), summary.Counts.RouteCounts.ToArray());
            }
            return (full, summaries);
        }

        // An administrator sees every listener's playlist; each listener sees their own.
        var (household, householdSummaries) = await Compare(null, _user, 2);
        await Compare(_user, _user, 1);
        await Compare(other, other, 1);
        var mine = household[_link];
        Assert.Equal(kept.Length, mine.TotalCount);
        Assert.Equal(2, mine.Entries.Count(item => item.ExternalId == mine.Entries[0].ExternalId && item.RouteKind == "local"));
        Assert.Contains(mine.Entries, item => item.RouteKind == "external");
        Assert.Contains(mine.Entries, item => item.RouteKind == "unmatched");
        Assert.True(mine.MatchedCount > 0);
        Assert.Equal(1, mine.ReviewCount);
        Assert.Equal(2, mine.RejectedCount);
        Assert.True(householdSummaries[otherLink.Id].Counts.Missing > 0);
        // Without library access the same songs route elsewhere, and both reads still agree.
        access.Permissions[_user] = new(true, []);
        var (restricted, _) = await Compare(null, _user, 2);
        Assert.DoesNotContain(restricted.Values.SelectMany(item => item.Entries), item => item.RouteKind == "local");

        commands.Clear();
        await reader.ReadByLinkIdsAsync(null, links, viewerUserId: _user);
        var fullSql = commands.Snapshot();
        commands.Clear();
        await reader.ReadSummariesByLinkIdsAsync(null, links, viewerUserId: _user);
        var counted = commands.Snapshot();
        output.WriteLine($"Playlist list reads: full projection {fullSql.Length} queries, summaries {counted.Length} queries.");
        Assert.True(counted.Length < fullSql.Length);
        // Counting reads no song lengths and only the one rejected song's candidates.
        Assert.Contains(fullSql, sql => sql.Contains("\"canonical_recordings\"", StringComparison.Ordinal));
        Assert.DoesNotContain(counted, sql => sql.Contains("\"canonical_recordings\"", StringComparison.Ordinal));
        Assert.Single(counted, sql => sql.Contains("\".\"CandidateResultsJson\"", StringComparison.Ordinal));
        Assert.Empty(await reader.ReadSummariesByLinkIdsAsync(null, [], viewerUserId: _user));
    }

    // Everything the playlist list shows from one published playlist, in the same order for both reads.
    private static object?[] ProjectedListFields(DurablePlaylistProjection value) =>
    [
        value.TotalCount, value.LocalCount, value.ExternalCount, value.MatchedCount, value.ReviewCount, value.RejectedCount,
        value.PlayableCount, value.MissingCount, value.SnapshotId, value.SnapshotVersion, value.Name, value.Description,
        value.ArtworkReferenceKey, value.CompletedAt, value.SyncState, value.SyncFailureCode, value.RunId, value.Generation,
        value.MaterializedCount, value.PlannedTargetTrackCount, value.PlannedTargetDurationMilliseconds,
        value.VerifiedTargetTrackCount, value.VerifiedTargetDurationMilliseconds, value.VerificationCode, value.VerifiedAt
    ];

    private static object?[] SummaryListFields(DurablePlaylistSummary value) =>
    [
        value.Counts.Total, value.Counts.Local, value.Counts.External, value.Counts.Matched, value.Counts.Review,
        value.Counts.Rejected, value.Counts.Playable, value.Counts.Missing, value.SnapshotId, value.SnapshotVersion, value.Name,
        value.Description, value.ArtworkReferenceKey, value.CompletedAt, value.SyncState, value.SyncFailureCode, value.RunId,
        value.Generation, value.MaterializedCount, value.PlannedTargetTrackCount, value.PlannedTargetDurationMilliseconds,
        value.VerifiedTargetTrackCount, value.VerifiedTargetDurationMilliseconds, value.VerificationCode, value.VerifiedAt
    ];

    private sealed class SqlLog : DbCommandInterceptor
    {
        private readonly List<string> commands = [];
        public void Clear()
        {
            lock (commands) commands.Clear();
        }

        public string[] Snapshot()
        {
            lock (commands) return [.. commands];
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            lock (commands) commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
