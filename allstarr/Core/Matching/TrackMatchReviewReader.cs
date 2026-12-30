using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <param name="Loaded">The stopwatch time the records were read; <paramref name="Prepared"/> is when they were indexed.</param>
internal sealed record TrackMatchReviewRows(TrackMatchReviewRow[] Rows, long Loaded, long Prepared, bool PlaylistSearch, int PlaylistCount);

/// <summary>Builds the Matches page's rows, one per reviewed song, and keeps them while nothing they were read from changes.</summary>
internal sealed class TrackMatchReviewReader(
    ITrackMatchRepository matches,
    IProtocolProviderGateway providerGateway,
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IEffectiveProviderPolicyResolver? effectivePolicies,
    TrackMatchReviewMemo? memo,
    IBackendLibraryAccessResolver? libraryAccess)
{
    /// <param name="revision">The caller's own read of <see cref="RevisionAsync"/>, when it already needed one.</param>
    public async Task<TrackMatchReviewRows> ReadAsync(AdminAuthSession session, ProtocolExecutionContext execution,
        string? backendLibraryId, string? search, Guid? externalSnapshotId, CancellationToken cancellationToken,
        Func<Task<string>>? revision = null)
    {
        var userId = session.AllstarrUserId!.Value;
        var playableProviders = await providerGateway.GetPlayableProviderOrderAsync(execution.RequireActor(), cancellationToken);
        var providerPolicy = effectivePolicies == null ? execution.Policy :
            await effectivePolicies.ResolveForUserAsync(userId, cancellationToken);
        if (memo == null || externalSnapshotId.HasValue)
            return await BuildAsync(session, backendLibraryId, search, externalSnapshotId, playableProviders, providerPolicy, cancellationToken);
        var access = libraryAccess == null ? null : await libraryAccess.ResolveUserAsync(userId, cancellationToken);
        var current = revision != null ? await revision() : await RevisionAsync(cancellationToken);
        // Everything the rows depend on that the revision can't see: who asks, the filters that change which songs are
        // read, the services that can play, the listener's own preferences and which backend libraries they may open.
        var scope = string.Join('|', userId, session.IsAdministrator, session.BackendType,
            session.BackendInstanceId, session.UserId, backendLibraryId?.Trim() ?? "", search ?? "",
            string.Join(',', playableProviders), providerPolicy?.PreferenceRevision,
            access == null ? "-" : $"{access.Access.Succeeded}:{string.Join(',', access.Access.LibraryIds.Order(StringComparer.Ordinal))}");
        var key = "track-matches:rows:v1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        var built = false;
        var rows = await memo.GetAsync(key, current, () =>
        {
            built = true;
            return BuildAsync(session, backendLibraryId, search, null, playableProviders, providerPolicy, CancellationToken.None);
        }, cancellationToken);
        if (built) return rows;
        var now = Stopwatch.GetTimestamp();
        return rows with { Loaded = now, Prepared = now };
    }

    private async Task<TrackMatchReviewRows> BuildAsync(AdminAuthSession session, string? backendLibraryId, string? search,
        Guid? externalSnapshotId, IReadOnlyList<string> playableProviders, EffectiveProviderPolicySnapshot? providerPolicy,
        CancellationToken cancellationToken)
    {
        var userId = session.AllstarrUserId!.Value;
        var (playlists, playlistCount) = await new SongPlaylistMembershipReader(contextFactory).ReadNamesAsync(userId, cancellationToken);
        var term = search?.Trim() ?? "";
        // A playlist-name query is applied to the grouped song, so an older snapshot is never pulled in as the row.
        var playlistSearch = TrackMatchReviewFilter.IsPlaylistName(term, playlists);
        var review = await matches.GetReviewDataAsync(
            new TrackMatchActor(userId, session.IsAdministrator),
            backendLibraryId,
            playlistSearch ? null : search,
            externalSnapshotId,
            cancellationToken: cancellationToken,
            playlistSongKeys: playlists.Keys.ToArray(),
            includeCandidates: false);
        var loaded = Stopwatch.GetTimestamp();
        var decisions = review.LatestDecisions.ToDictionary(item => item.ExternalSnapshotId);
        var overrides = ManualTrackOverrides.Index(review.Snapshots, review.ActiveOverrides, userId);
        // Whether a rejection of a library song still applies can depend on the decision's top candidate, so those few
        // decisions are read in full before their rows are built.
        static (Guid, string) Song(ExternalMetadataSnapshotRecord item) =>
            (item.OwnerUserId, SongPlaylistMembershipReader.SongKey(item.ProviderId, item.ExternalIdHash));
        var rejectingSongs = review.Snapshots.Where(item => overrides[item.Id].All.Any(authority =>
                authority.Decision == ManualOverrideDecision.Reject && authority.LibraryTrackId.HasValue))
            .Select(Song).ToHashSet();
        var rejecting = rejectingSongs.Count == 0 ? [] : review.Snapshots.Where(item => rejectingSongs.Contains(Song(item)))
            .Select(item => decisions.GetValueOrDefault(item.Id)).OfType<TrackMatchRecord>().ToArray();
        if (rejecting.Length > 0)
        {
            var full = await DecisionsWithCandidatesAsync(rejecting.Select(item => item.Id), cancellationToken);
            foreach (var decision in rejecting)
                if (full.TryGetValue(decision.Id, out var read)) decision.CandidateResultsJson = read.CandidateResultsJson;
        }
        var sourceIdentities = review.ProviderIdentities.ToDictionary(item => item.Id);
        var sourceIdentitiesByHash = review.ProviderIdentities
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(item => item.Verification == ProviderIdentityVerification.Pinned)
                .ThenByDescending(item => item.VerifiedAt)
                .ToArray(), StringComparer.Ordinal);
        var identities = review.ProviderIdentities
            .GroupBy(item => item.CanonicalRecordingId).ToDictionary(group => group.Key, group => group.ToArray());

        var prepared = Stopwatch.GetTimestamp();
        var index = new TrackMatchReviewIndex(review.LibraryTracks.ToDictionary(item => item.Id), identities, playableProviders,
            userId, session.IsAdministrator, providerPolicy);
        // Rows are independent and only read the indexes above, so a large review spreads over a few cores.
        var allRows = review.Snapshots
            .GroupBy(snapshot => new
            {
                snapshot.OwnerUserId,
                SourceIdentity = SongPlaylistMembershipReader.SongKey(snapshot.ProviderId, snapshot.ExternalIdHash)
            })
            .AsParallel().AsOrdered()
            .WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
            .WithCancellation(cancellationToken)
            .Select(group =>
            {
                var snapshot = group
                    .OrderByDescending(item => item.RetrievedAt)
                    .ThenByDescending(item => item.SnapshotVersion)
                    .First();
                var decision = group
                    .Select(item => decisions.GetValueOrDefault(item.Id))
                    .Where(item => item != null)
                    .OrderByDescending(item => item!.DecidedAt)
                    .FirstOrDefault();
                var sourceIdentity = snapshot.ProviderTrackIdentityId.HasValue
                    ? sourceIdentities.GetValueOrDefault(snapshot.ProviderTrackIdentityId.Value)
                    : null;
                sourceIdentity ??= sourceIdentitiesByHash.GetValueOrDefault(snapshot.ExternalIdHash)?
                    .FirstOrDefault(item => TrackRouteProjector.MatchesSource(snapshot, item));
                return new TrackMatchReviewRow(index, snapshot, decision, overrides[snapshot.Id], sourceIdentity,
                    review.MediaSnapshots.GetValueOrDefault(snapshot.Id),
                    playlists.GetValueOrDefault(SongPlaylistMembershipReader.SongKey(snapshot.ProviderId, snapshot.ExternalIdHash)));
            })
            .ToArray();
        if (playlistSearch)
            allRows = allRows.Where(row => TrackMatchReviewFilter.MatchesSearch(row, term)).ToArray();
        return new(allRows, loaded, prepared, playlistSearch, playlistCount);
    }

    // The rows keep their decisions without candidate lists; what a request shows reads its rows' decisions in full.
    private async Task<IReadOnlyDictionary<Guid, TrackMatchRecord>> DecisionsWithCandidatesAsync(IEnumerable<Guid> ids,
        CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToArray();
        if (wanted.Length == 0) return new Dictionary<Guid, TrackMatchRecord>();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.TrackMatches.AsNoTracking().Where(item => EF.Parameter(wanted).Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
    }

    public async Task<TrackMatchRecord?[]> FullDecisionsAsync(IReadOnlyList<TrackMatchReviewRow> rows, CancellationToken cancellationToken)
    {
        var full = await DecisionsWithCandidatesAsync(rows.Select(row => row.DecisionId).OfType<Guid>(), cancellationToken);
        return rows.Select(row => row.DecisionId is { } id ? full.GetValueOrDefault(id) : null).ToArray();
    }

    // Revision aggregates change with writes from every matching path, background work included, so the review rows and
    // the short-lived summary built from them are dropped. They read scalar columns without loading payloads or scoring
    // candidates (about 70 ms on a household with 40,000 song snapshots and 70,000 decisions).
    public async Task<string> RevisionAsync(CancellationToken token)
    {
        await using var db = await contextFactory.CreateDbContextAsync(token);
        return await db.Database.SqlQueryRaw<string>("""
            SELECT
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("DecidedAt"), 0) FROM track_matches) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("SnapshotVersion"), 0) || ':' || COALESCE(MAX("RetrievedAt"), 0) FROM external_metadata_snapshots WHERE "ResourceKind" IN ('track', 'track-media') AND "ProviderId" != 'allstarr') || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COUNT("RevokedAt") FROM manual_track_overrides) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("UpdatedAt"), 0) || ':' ||
                    COALESCE(SUM("AcceptedDecisionVersion"), 0) FROM library_tracks) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) FROM provider_track_identities) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(SUM("Enabled"), 0) FROM provider_accounts) || ':' ||
                (SELECT COUNT(*) || ':' || COUNT("RevokedAt") || ':' || COALESCE(MAX("UpdatedAt"), 0) FROM secret_references) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(SUM("Enabled"), 0) FROM playlist_links) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("SnapshotVersion"), 0) || ':' || COUNT("PublishedAt") FROM playlist_source_snapshots) || ':' ||
                (SELECT COUNT(*) FROM playlist_source_entries) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) FROM runtime_settings) AS "Value"
            """).SingleAsync(token);
    }
}
