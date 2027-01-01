using System.Collections.Concurrent;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class TrackMatchCommandService : IQuietMemoryHolder
{
    public async Task<TrackMatchDetailData> GetDetailAsync(
        TrackMatchActor actor,
        string providerId,
        string externalId,
        string? backendItemId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        providerId = providerId.Trim().ToLowerInvariant();
        externalId = externalId.Trim();
        var visibleAccountIds = actor.IsAdministrator
            ? null
            : await VisibleProviderAccountIdsAsync(db, actor.UserId, cancellationToken);

        var sourceIdentities = await VisibleProviderIdentitiesAsync(
                db,
                actor,
                db.ProviderTrackIdentities.AsNoTracking()
                    .Where(item => item.ProviderId == providerId &&
                                   item.ExternalId == externalId)
                    .OrderBy(item => item.CreatedAt),
                visibleAccountIds,
                cancellationToken);
        var canonicalIds = sourceIdentities
            .Select(item => item.CanonicalRecordingId)
            .Distinct()
            .ToArray();
        var identities = canonicalIds.Length == 0
            ? sourceIdentities
            : await VisibleProviderIdentitiesAsync(
                db,
                actor,
                db.ProviderTrackIdentities.AsNoTracking()
                    .Where(item => canonicalIds.Contains(item.CanonicalRecordingId))
                    .OrderBy(item => item.ProviderId)
                    .ThenBy(item => item.CreatedAt),
                visibleAccountIds,
                cancellationToken);

        var localQuery = await AccessibleTracksAsync(db, actor, cancellationToken);
        var localTracks = await localQuery
            .Where(item =>
                item.CanonicalRecordingId.HasValue &&
                canonicalIds.Contains(item.CanonicalRecordingId.Value) ||
                backendItemId != null && item.BackendItemId == backendItemId)
            .OrderByDescending(item => item.UpdatedAt)
            .ToListAsync(cancellationToken);

        var identityIds = identities.Select(item => item.Id).Distinct().ToArray();
        var snapshotQuery = db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => item.ProviderTrackIdentityId.HasValue &&
                           identityIds.Contains(item.ProviderTrackIdentityId.Value));
        if (!actor.IsAdministrator)
            snapshotQuery = snapshotQuery.Where(item => item.OwnerUserId == actor.UserId);
        var snapshots = await snapshotQuery.OrderByDescending(item => item.RetrievedAt)
            .ToListAsync(cancellationToken);
        var snapshotIds = snapshots.Select(item => item.Id).ToArray();
        var decisions = snapshotIds.Length == 0
            ? []
            : await db.TrackMatches.AsNoTracking()
                .Where(item => snapshotIds.Contains(item.ExternalSnapshotId))
                .OrderByDescending(item => item.DecidedAt)
                .ToListAsync(cancellationToken);
        var overrides = await ManualTrackOverrides.LoadAsync(
            db, actor.UserId, snapshots, cancellationToken, includeRevoked: true);

        var externalIds = identities.Select(item => item.ExternalId)
            .Append(externalId)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct()
            .ToArray();
        var artifactQuery = db.ProviderDownloadArtifacts.AsNoTracking()
            .Where(item => externalIds.Contains(item.ProviderArtifactId));
        if (!actor.IsAdministrator)
            artifactQuery = artifactQuery.Where(item =>
                item.OwnerUserId == null || item.OwnerUserId == actor.UserId);
        var artifacts = await artifactQuery.OrderByDescending(item => item.CreatedAt)
            .Take(50)
            .ToListAsync(cancellationToken);

        return new(identities, localTracks, snapshots, decisions, overrides, artifacts);
    }

    public Task<TrackMatchReviewData> GetClientReviewDataAsync(TrackMatchActor actor, Guid snapshotId,
        CancellationToken cancellationToken, TrackMatchLibraryMemo? libraryMemo = null) =>
        ReadReviewsAsync(actor, new(SnapshotId: snapshotId, IncludeSourceHistory: true), libraryMemo, null, cancellationToken);

    private readonly ConcurrentDictionary<string, (string Revision, DateTimeOffset Expires,
        IReadOnlyDictionary<Guid, TrackMatchReviewData> Reviews)> _clientReviews = new(StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<Guid, TrackMatchReviewData>> GetClientReviewsAsync(TrackMatchActor actor,
        Guid[] snapshotIds, CancellationToken token, TrackMatchLibraryMemo libraryMemo)
    {
        if (snapshotIds.Length == 0) return new Dictionary<Guid, TrackMatchReviewData>();
        var access = await libraryAccess.ResolveUserAsync(actor.UserId, token);
        var key = $"{actor.UserId:N}|{access.Context?.Protocol}|{access.Context?.BackendInstanceId}|{access.Access.Succeeded}|" +
            string.Join(',', access.Access.LibraryIds.Order(StringComparer.Ordinal)) + "|" + string.Join(',', snapshotIds.Order());
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var revision = await db.Database.SqlQueryRaw<string>("""
            SELECT
                (SELECT COUNT(*) || ':' || COALESCE(SUM("SnapshotVersion"), 0) || ':' || COALESCE(MAX("RetrievedAt"), 0) FROM external_metadata_snapshots) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("DecidedAt"), 0) FROM track_matches) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COUNT("RevokedAt") FROM manual_track_overrides) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) FROM provider_track_identities) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("UpdatedAt"), 0) || ':' ||
                    COALESCE(SUM("AcceptedDecisionVersion"), 0) FROM library_tracks) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(SUM("Enabled"), 0) FROM provider_accounts) || ':' ||
                (SELECT COUNT(*) || ':' || COUNT("RevokedAt") || ':' || COALESCE(MAX("UpdatedAt"), 0) FROM secret_references)
                AS "Value"
            """).SingleAsync(token) + ":" + await db.LibraryTracks.CountAsync(item => item.IndexedAt == LibraryTrackRecord.Gone, token);
        // As for the shared library, an index pass that changed nothing keeps these reviews.
        if (_clientReviews.TryGetValue(key, out var saved) && saved.Revision == revision && saved.Expires > clock.UtcNow)
            return saved.Reviews;
        var result = new Dictionary<Guid, TrackMatchReviewData>();
        await ReadReviewsAsync(actor, new(IncludeSourceHistory: true, SourceIds: snapshotIds), libraryMemo, result, token);
        if (_clientReviews.Count >= 32) _clientReviews.Clear();
        _clientReviews[key] = (revision, clock.UtcNow.AddMinutes(5), result);
        return result;
    }

    public Task<TrackMatchReviewData> GetReviewDataAsync(
        TrackMatchActor actor,
        string? backendLibraryId = null,
        string? search = null,
        Guid? externalSnapshotId = null,
        int scanLimit = 5000,
        CancellationToken cancellationToken = default,
        string[]? playlistSongKeys = null,
        bool includeCandidates = true) =>
        ReadReviewsAsync(actor, new(backendLibraryId, search, externalSnapshotId, scanLimit, PlaylistSongKeys: playlistSongKeys,
            IncludeCandidates: includeCandidates), null, null, cancellationToken);

    private sealed record ReviewRequest(string? BackendLibraryId = null, string? Search = null, Guid? SnapshotId = null,
        int ScanLimit = 5000, bool IncludeSourceHistory = false, Guid[]? SourceIds = null, string[]? PlaylistSongKeys = null,
        bool IncludeCandidates = true);

    // With sourceReviews, each asked-for song also gets a review of its own there.
    private async Task<TrackMatchReviewData> ReadReviewsAsync(TrackMatchActor actor, ReviewRequest request,
        TrackMatchLibraryMemo? libraryMemo, Dictionary<Guid, TrackMatchReviewData>? sourceReviews, CancellationToken cancellationToken)
    {
        var timings = new StepTimings();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var visibleAccountIds = actor.IsAdministrator
            ? null
            : await VisibleProviderAccountIdsAsync(db, actor.UserId, cancellationToken);
        var sources = request.SourceIds is not { } sourceIds ? [] : await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => sourceIds.Contains(item.Id) && item.OwnerUserId == actor.UserId && item.ResourceKind == "track")
            .ToArrayAsync(cancellationToken);
        var snapshots = await ReviewSnapshotsAsync(db, actor, request, sources, visibleAccountIds, cancellationToken);
        if (snapshots == null) return new([], [], [], [], []);
        timings.Mark("snapshots");
        var decisions = await ReviewDecisionsAsync(db, snapshots, request.IncludeCandidates, cancellationToken);
        timings.Mark("decisions");
        var overrides = await ManualTrackOverrides.LoadAsync(
            db, actor.UserId, snapshots, cancellationToken);
        timings.Mark("overrides");
        var sourceIdentities = await SourceIdentitiesAsync(db, actor, snapshots, visibleAccountIds, cancellationToken);
        timings.Mark("source identities");
        var recordingIds = RecordingIds(decisions, sourceIdentities);
        var recordings = recordingIds.ToArray();
        var loadedLibrary = await ReviewLibraryAsync(db, actor, snapshots, request.BackendLibraryId, libraryMemo, timings, cancellationToken);
        var library = SongsUnderReview(loadedLibrary.Tracks, loadedLibrary.Indexes, snapshots, decisions, overrides, recordingIds);
        timings.Mark("library");
        var identities = await VisibleProviderIdentitiesAsync(
            db,
            actor,
            db.ProviderTrackIdentities.AsNoTracking()
                .Where(item => EF.Parameter(recordings).Contains(item.CanonicalRecordingId))
                .OrderBy(item => item.ProviderId)
                .ThenBy(item => item.ExternalId),
            visibleAccountIds,
            cancellationToken);
        timings.Mark("identities");
        var media = await ReviewMediaAsync(db, snapshots, cancellationToken);
        timings.Mark("media");
        logger?.Log(timings.TotalMilliseconds >= 500 ? LogLevel.Information : LogLevel.Debug, "Match review records: {Steps}", timings);
        if (sourceReviews != null)
            foreach (var source in sources)
            {
                var history = snapshots.Where(item => item.ProviderId == source.ProviderId && item.ExternalIdHash == source.ExternalIdHash &&
                    item.Protocol == source.Protocol && item.BackendInstanceId == source.BackendInstanceId && item.BackendPrincipalId == source.BackendPrincipalId).ToArray();
                var ids = history.Select(item => item.Id).ToHashSet();
                var ownDecisions = decisions.Where(item => ids.Contains(item.ExternalSnapshotId)).ToArray();
                var ownOverrides = overrides.Where(item => history.Any(snapshot => item.SourceProviderId == snapshot.ProviderId && item.SourceExternalIdHash == snapshot.ExternalIdHash)).ToArray();
                var ownRecordings = RecordingIds(ownDecisions, sourceIdentities.Where(item => history.Any(snapshot =>
                    snapshot.ProviderTrackIdentityId == item.Id || snapshot.ExternalIdHash == item.ExternalIdHash)));
                sourceReviews[source.Id] = new(history, ownDecisions, ownOverrides,
                    SongsUnderReview(library, loadedLibrary.Indexes, history, ownDecisions, ownOverrides, ownRecordings),
                    identities.Where(item => ownRecordings.Contains(item.CanonicalRecordingId)).ToArray());
            }
        return new(snapshots, decisions, overrides, library, identities) { MediaSnapshots = media };
    }

    private static HashSet<Guid> RecordingIds(IEnumerable<TrackMatchRecord> decisions, IEnumerable<ProviderTrackIdentityRecord> identities) =>
        decisions.Where(item => item.CanonicalRecordingId.HasValue).Select(item => item.CanonicalRecordingId!.Value)
            .Concat(identities.Select(item => item.CanonicalRecordingId)).ToHashSet();

    // The library's songs that were decided or picked for these snapshots, are of the same recordings, or could match.
    private static List<LibraryTrackRecord> SongsUnderReview(IReadOnlyList<LibraryTrackRecord> library,
        IReadOnlyDictionary<string, TrackMatchCandidateIndex> indexes, IReadOnlyList<ExternalMetadataSnapshotRecord> snapshots,
        IReadOnlyList<TrackMatchRecord> decisions, IReadOnlyList<ManualTrackOverrideRecord> overrides, HashSet<Guid> recordingIds)
    {
        var libraryIds = decisions.Where(item => item.LibraryTrackId.HasValue).Select(item => item.LibraryTrackId!.Value)
            .Concat(overrides.Where(item => item.LibraryTrackId.HasValue).Select(item => item.LibraryTrackId!.Value)).ToHashSet();
        foreach (var snapshot in snapshots)
            if (indexes.TryGetValue(snapshot.BackendInstanceId, out var index))
                libraryIds.UnionWith(index.CandidateLibraryTrackIds(snapshot));
        return library.Where(item => libraryIds.Contains(item.Id) ||
            item.CanonicalRecordingId is { } recordingId && recordingIds.Contains(recordingId)).ToList();
    }

    // No list when the one song asked for is gone or another listener's.
    private static async Task<List<ExternalMetadataSnapshotRecord>?> ReviewSnapshotsAsync(AllstarrDbContext db, TrackMatchActor actor,
        ReviewRequest request, ExternalMetadataSnapshotRecord[] sources, IReadOnlySet<Guid>? visibleAccountIds, CancellationToken cancellationToken)
    {
        var (sourceIds, playlistSongKeys, externalSnapshotId) = (request.SourceIds, request.PlaylistSongKeys, request.SnapshotId);
        var snapshotsQuery = db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => item.ResourceKind == "track" && item.ProviderId != "allstarr");
        if (!actor.IsAdministrator)
            snapshotsQuery = snapshotsQuery.Where(item => item.OwnerUserId == actor.UserId);
        if (playlistSongKeys != null)
            snapshotsQuery = snapshotsQuery.Where(item => item.OwnerUserId == actor.UserId &&
                EF.Parameter(playlistSongKeys).Contains(item.ProviderId.ToLower() + ":" + item.ExternalIdHash));
        var sourceKeys = sources.Select(item => (item.ProviderId, item.ExternalIdHash, item.Protocol, item.BackendInstanceId, item.BackendPrincipalId)).ToHashSet();
        if (sourceIds != null)
        {
            // The service is checked below: asked for here too, SQLite may search by service and read every song of it.
            var sourceHashes = sources.Select(item => item.ExternalIdHash).Distinct().ToArray();
            snapshotsQuery = snapshotsQuery.Where(item => EF.Parameter(sourceHashes).Contains(item.ExternalIdHash));
        }
        if (externalSnapshotId.HasValue)
        {
            if (request.IncludeSourceHistory)
            {
                var source = await db.ExternalMetadataSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
                    item.Id == externalSnapshotId.Value && item.OwnerUserId == actor.UserId && item.ResourceKind == "track", cancellationToken);
                if (source == null) return null;
                snapshotsQuery = snapshotsQuery.Where(item => item.ProviderId == source.ProviderId &&
                    item.ExternalIdHash == source.ExternalIdHash && item.Protocol == source.Protocol &&
                    item.BackendInstanceId == source.BackendInstanceId && item.BackendPrincipalId == source.BackendPrincipalId);
            }
            else snapshotsQuery = snapshotsQuery.Where(item => item.Id == externalSnapshotId.Value);
        }
        if (!actor.IsAdministrator)
            // A listener sees snapshots without an account and those of accounts it may use. Asked as one condition with
            // "or", SQLite read every snapshot the listener has without an account before checking the songs (about 50 ms
            // for a page of a large library); asked as two lists, each finds the songs through its index.
            snapshotsQuery = snapshotsQuery.Where(item => item.ProviderAccountId == null).Concat(snapshotsQuery.Where(item =>
                item.ProviderAccountId != null && visibleAccountIds!.Contains(item.ProviderAccountId.Value) &&
                db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId && account.ProviderId == item.ProviderId)));
        var orderedSnapshots = snapshotsQuery.OrderByDescending(item => item.RetrievedAt)
            .ThenByDescending(item => item.SnapshotVersion).ThenByDescending(item => item.Id);
        var limit = Math.Clamp(request.ScanLimit, 1, 10000);
        var normalizedSearch = string.IsNullOrWhiteSpace(request.Search) ? null : TrackMatchReviewSearch.Normalize(request.Search);
        List<ExternalMetadataSnapshotRecord> snapshots = [];
        await foreach (var snapshot in orderedSnapshots.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (sourceIds != null && !sourceKeys.Contains((snapshot.ProviderId, snapshot.ExternalIdHash, snapshot.Protocol, snapshot.BackendInstanceId, snapshot.BackendPrincipalId))) continue;
            if (!TrackSnapshotMetadata.HasDisplayLabels(snapshot.PayloadJson)) continue;
            if (normalizedSearch != null && (normalizedSearch.Length == 0 ||
                !TrackMatchReviewSearch.Matches(snapshot.ProviderId, snapshot.PayloadJson, normalizedSearch))) continue;
            snapshots.Add(snapshot);
            if (sourceIds == null && snapshots.Count == limit) break;
        }
        return sourceIds == null ? snapshots :
            snapshots.GroupBy(item => (item.ProviderId, item.ExternalIdHash, item.Protocol, item.BackendInstanceId, item.BackendPrincipalId))
                .SelectMany(group => group.Take(limit)).ToList();
    }

    private static Task<List<TrackMatchRecord>> ReviewDecisionsAsync(AllstarrDbContext db,
        List<ExternalMetadataSnapshotRecord> snapshots, bool includeCandidates, CancellationToken cancellationToken)
    {
        var snapshotIds = snapshots.Select(item => item.Id).ToArray();
        // These lists hold thousands of values. Sent as a single JSON value they cost a few milliseconds in the database;
        // spread into one parameter per value they cost a tenth of a second or more per query.
        var decisionQuery = db.TrackMatches.AsNoTracking()
            .Where(item => EF.Parameter(snapshotIds).Contains(item.ExternalSnapshotId));
        var latestVersions = decisionQuery
            .GroupBy(item => item.ExternalSnapshotId)
            .Select(group => new
            {
                ExternalSnapshotId = group.Key,
                DecisionVersion = group.Max(item => item.DecisionVersion)
            });
        var latestDecisions = decisionQuery.Join(
                latestVersions,
                item => new { item.ExternalSnapshotId, item.DecisionVersion },
                latest => new { latest.ExternalSnapshotId, latest.DecisionVersion },
                (item, _) => item);
        // A decision's candidate list is most of its size (megabytes over a large review); a list of every song reads it
        // only for the songs it shows.
        return (includeCandidates ? latestDecisions : PlaylistMatchReads.WithoutCandidates(latestDecisions))
            .ToListAsync(cancellationToken);
    }

    private Task<IReadOnlyList<ProviderTrackIdentityRecord>> SourceIdentitiesAsync(AllstarrDbContext db, TrackMatchActor actor,
        List<ExternalMetadataSnapshotRecord> snapshots, IReadOnlySet<Guid>? visibleAccountIds, CancellationToken cancellationToken)
    {
        var sourceIdentityIds = snapshots
            .Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value)
            .Distinct()
            .ToArray();
        var sourceExternalIdHashes = snapshots
            .Select(item => item.ExternalIdHash)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return VisibleProviderIdentitiesAsync(
            db,
            actor,
            db.ProviderTrackIdentities.AsNoTracking()
                .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                               (EF.Parameter(sourceIdentityIds).Contains(item.Id) ||
                                EF.Parameter(sourceExternalIdHashes).Contains(item.ExternalIdHash))),
            visibleAccountIds,
            cancellationToken);
    }

    // The library and its candidate indexes are shared while the library is unchanged, so a full review list reuses them too.
    private async Task<TrackMatchLibrarySnapshot> ReviewLibraryAsync(AllstarrDbContext db, TrackMatchActor actor,
        List<ExternalMetadataSnapshotRecord> snapshots, string? backendLibraryId, TrackMatchLibraryMemo? libraryMemo,
        StepTimings timings, CancellationToken cancellationToken)
    {
        var backendInstances = snapshots.Select(item => item.BackendInstanceId).Distinct().ToArray();
        var libraryKey = $"{actor.UserId:N}|{actor.IsAdministrator}|{string.Join(',', backendInstances.Order(StringComparer.Ordinal))}|{backendLibraryId?.Trim()}";
        return libraryMemo == null ? await LoadSharedLibraryAsync() : await libraryMemo.GetAsync(libraryKey, LoadSharedLibraryAsync);

        async Task<TrackMatchLibrarySnapshot> LoadLibraryAsync(BackendLibraryAccessContext access, TrackMatchLibrarySnapshot? previous = null)
        {
            var libraryQuery = LibraryTrackAccess.Query(db, access)
                .Where(item => EF.Parameter(backendInstances).Contains(item.BackendInstanceId));
            if (!string.IsNullOrWhiteSpace(backendLibraryId))
                libraryQuery = libraryQuery.Where(item => item.BackendLibraryId == backendLibraryId.Trim());
            var tracks = await libraryQuery.ToListAsync(cancellationToken);
            timings.Mark("library read");
            return new(tracks, tracks.GroupBy(item => item.BackendInstanceId).ToDictionary(group => group.Key,
                group => new TrackMatchCandidateIndex(group.Select(LocalCopyPreference.ToCandidate),
                    previous?.Indexes.GetValueOrDefault(group.Key))));
        }

        async Task<TrackMatchLibrarySnapshot> LoadSharedLibraryAsync()
        {
            var access = await libraryAccess.ResolveUserAsync(actor.UserId, cancellationToken);
            timings.Mark("library access");
            if (!access.Access.Succeeded || access.Context == null) return await LoadLibraryAsync(access);
            return await SharedLibraryAsync(db, $"{libraryKey}|{access.Context.Protocol}|{access.Context.BackendInstanceId}|" +
                string.Join(',', access.Access.LibraryIds.Order(StringComparer.Ordinal)), previous => LoadLibraryAsync(access, previous),
                cancellationToken);
        }
    }

    // What a service said about each song's audio, by snapshot; only while the account it came from is unchanged.
    private static async Task<Dictionary<Guid, ExternalMetadataSnapshotRecord>> ReviewMediaAsync(AllstarrDbContext db,
        List<ExternalMetadataSnapshotRecord> snapshots, CancellationToken cancellationToken)
    {
        var hashes = snapshots.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var owners = snapshots.Select(item => item.OwnerUserId).Distinct().ToArray();
        var mediaSnapshots = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => item.ResourceKind == "track-media" && EF.Parameter(hashes).Contains(item.ExternalIdHash) &&
                EF.Parameter(owners).Contains(item.OwnerUserId) &&
                (item.ProviderAccountId == null || db.ProviderAccounts.Any(account =>
                    account.Id == item.ProviderAccountId && account.ProviderId == item.ProviderId && account.Enabled &&
                    (account.OwnerUserId == null || account.OwnerUserId == item.OwnerUserId) &&
                    item.ProviderRevision == "media:" + account.Revision)))
            .OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
            .ToArrayAsync(cancellationToken);
        var mediaBySnapshot = new Dictionary<Guid, ExternalMetadataSnapshotRecord>();
        foreach (var snapshot in snapshots)
        {
            var media = mediaSnapshots.FirstOrDefault(item => item.OwnerUserId == snapshot.OwnerUserId &&
                item.ProviderId == snapshot.ProviderId && item.ProviderAccountId == snapshot.ProviderAccountId &&
                item.ExternalIdHash == snapshot.ExternalIdHash);
            if (media != null) mediaBySnapshot[snapshot.Id] = media;
        }
        return mediaBySnapshot;
    }

    // Reading the library takes up to a second, so batches share one copy until the tracks table changes, or a few minutes
    // pass. The last index time is no change: every pass stamps every song, and the library would be read again for nothing.
    private static readonly TimeSpan SharedLibraryLifetime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, SharedLibrary> _sharedLibraries = new(StringComparer.Ordinal);
    private sealed record SharedLibrary(string Fingerprint, DateTimeOffset LoadedAt, TrackMatchLibrarySnapshot Snapshot);

    bool IQuietMemoryHolder.LetGo()
    {
        var before = clock.UtcNow - SharedLibraryLifetime;
        foreach (var stale in _sharedLibraries.Where(item => item.Value.LoadedAt <= before).ToArray()) _sharedLibraries.TryRemove(stale);
        before = clock.UtcNow - RematchLibraryLifetime;
        foreach (var stale in _rematchLibraries.Where(item => item.Value.LoadedAt <= before).ToArray()) _rematchLibraries.TryRemove(stale);
        return false;
    }

    private async Task<TrackMatchLibrarySnapshot> SharedLibraryAsync(AllstarrDbContext db, string key,
        Func<TrackMatchLibrarySnapshot?, Task<TrackMatchLibrarySnapshot>> load, CancellationToken cancellationToken)
    {
        var gone = LibraryTrackRecord.Gone;
        // A song that comes back after being gone changes only its index time, so the gone count stands in for it.
        var fingerprint = await db.Database.SqlQueryRaw<string>("""
            SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("UpdatedAt"), 0) || ':' ||
                COALESCE(SUM("AcceptedDecisionVersion"), 0) AS "Value" FROM library_tracks
            """).SingleAsync(cancellationToken) + ":" +
            await db.LibraryTracks.CountAsync(item => item.IndexedAt == gone, cancellationToken);
        var now = clock.UtcNow;
        if (_sharedLibraries.TryGetValue(key, out var shared) && shared.Fingerprint == fingerprint &&
            now - shared.LoadedAt < SharedLibraryLifetime) return shared.Snapshot;
        // The rows are read again; the previous indexes only lend the normalised text of songs whose text is unchanged.
        var snapshot = await load(shared?.Snapshot);
        if (_sharedLibraries.Count >= 16) _sharedLibraries.Clear();
        _sharedLibraries[key] = new(fingerprint, now, snapshot);
        return snapshot;
    }

    private async Task<IReadOnlyList<ProviderTrackIdentityRecord>> VisibleProviderIdentitiesAsync(
        AllstarrDbContext db,
        TrackMatchActor actor,
        IQueryable<ProviderTrackIdentityRecord> query,
        IReadOnlySet<Guid>? visibleAccountIds,
        CancellationToken cancellationToken)
    {
        if (actor.IsAdministrator)
            return await query.ToListAsync(cancellationToken);
        if (visibleAccountIds == null || visibleAccountIds.Count == 0)
            return await query.Where(item => item.Scope == ProviderIdentityScope.Catalog && item.ProviderAccountId == null)
                .ToListAsync(cancellationToken);

        return await query.Where(item =>
                item.Scope == ProviderIdentityScope.Catalog && item.ProviderAccountId == null ||
                item.Scope == ProviderIdentityScope.Account && item.ProviderAccountId.HasValue &&
                visibleAccountIds.Contains(item.ProviderAccountId.Value) &&
                db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId.Value &&
                    account.ProviderId == item.ProviderId))
            .ToListAsync(cancellationToken);
    }

    private static async Task<IReadOnlySet<Guid>> VisibleProviderAccountIdsAsync(
        AllstarrDbContext db,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var accounts = await db.ProviderAccounts.AsNoTracking()
            .Where(item => item.Enabled &&
                (item.OwnerUserId == userId || item.OwnerUserId == null) &&
                (!item.SecretReferenceId.HasValue || db.SecretReferences.Any(secret =>
                    secret.Id == item.SecretReferenceId && secret.RevokedAt == null)))
            .ToListAsync(cancellationToken);
        accounts.RemoveAll(ProviderAccountSettings.IsRemoved);
        return accounts.Select(item => item.Id).ToHashSet();
    }

    public async Task<IReadOnlyList<LibraryTrackRecord>> SearchLocalTracksAsync(
        TrackMatchActor actor,
        string query,
        string? backendLibraryId = null,
        int limit = 20,
        ExternalTrackMatchSnapshot? source = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        limit = Math.Clamp(limit, 1, 50);
        var access = await libraryAccess.ResolveUserAsync(actor.UserId, cancellationToken);
        var tracks = LibraryTrackAccess.Query(db, access);
        if (!string.IsNullOrWhiteSpace(backendLibraryId))
            tracks = tracks.Where(item => item.BackendLibraryId == backendLibraryId.Trim());
        var indexed = await tracks.ToListAsync(cancellationToken);
        var recordingIds = indexed.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value).Distinct().ToArray();
        var explicitness = await db.CanonicalRecordings.AsNoTracking().Where(item => recordingIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.IsExplicit, cancellationToken);
        var engine = await DecisionEngineAsync(cancellationToken, actor.UserId);
        var title = MatchLibrarySearch.QueryTitle(query, source);
        var searchSource = source == null
            ? new ExternalTrackMatchSnapshot("search", "local", "search", title, "Unknown", null, null, null, null, null, null)
            : source with { Title = title };
        var variants = MatchLibrarySearch.QueryVariants(query, source);
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var found = indexed.Where(item => HasEveryTerm(item) ||
                variants.Any(term => MatchLibrarySearch.SimilarTitle(term, item.Title)) ||
                source?.Isrc != null && FuzzyMatcher.IdentifiersEqual(source.Isrc, item.Isrc) &&
                MatchLibrarySearch.SimilarTitle(source.Title, title))
            .ToList();
        if (librarySearch != null && libraryIndex != null && access.Context != null && access.Access.Succeeded)
        {
            var libraries = access.Access.LibraryIds.Where(id => string.IsNullOrWhiteSpace(backendLibraryId) || id == backendLibraryId.Trim()).ToArray();
            var gathered = await librarySearch.GatherAsync(access.Context, libraries, query, source, cancellationToken);
            var inputs = gathered.Where(item => libraries.Contains(item.BackendLibraryId, StringComparer.Ordinal))
                .Select(item => (Input: item, Candidate: new LocalTrackMatchCandidate(Guid.CreateVersion7(), actor.UserId,
                    access.Context.BackendInstanceId, item.BackendLibraryId, item.BackendItemId, null,
                    item.Title, item.Artist, item.Album, item.AlbumArtist, item.DurationMilliseconds, item.Isrc, item.MusicBrainzRecordingId, null)))
                .ToArray();
            var byId = inputs.ToDictionary(item => item.Candidate.LibraryTrackId, item => item.Input);
            var ranked = engine.ScoreCandidates(searchSource, inputs.Select(item => item.Candidate));
            foreach (var score in ranked.Take(limit))
            {
                var input = byId[score.LibraryTrackId];
                var existing = indexed.FirstOrDefault(item => item.BackendItemId == input.BackendItemId);
                if (existing != null)
                {
                    found.Add(existing);
                    continue;
                }
                var added = await libraryIndex.UpsertAsync(access.Context, input, cancellationToken);
                var record = await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == added.Id, cancellationToken);
                found.Add(record);
            }
        }
        var selected = found.DistinctBy(item => item.BackendItemId, StringComparer.Ordinal).ToDictionary(item => item.Id);
        var ordered = engine.ScoreCandidates(searchSource, selected.Values.Select(item => LocalCopyPreference.ToCandidate(item) with
        {
            IsExplicit = item.CanonicalRecordingId is { } recordingId
                    ? explicitness.GetValueOrDefault(recordingId) : null
        })).Select(item => selected[item.LibraryTrackId]);
        // Words typed without a song to compare with may name the artist or album too, which the title's score counts against
        // the very song they mean.
        if (source == null)
            ordered = ordered.OrderByDescending(item => string.Equals(item.Title, query.Trim(), StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(HasEveryTerm);
        return ordered.Take(limit).ToArray();

        bool HasEveryTerm(LibraryTrackRecord item) =>
            terms.All(term => $"{item.Title} {item.Artist} {item.Album}".Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<TrackMatchActivityData> GetActivityDataAsync(
        TrackMatchActor actor,
        DateTimeOffset? before = null,
        Guid? beforeId = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Filtering by listener through its index made SQLite read and sort the listener's whole match history;
        // the "+" keeps it on the newest-first index so it stops at the limit.
        var visibleMatches = actor.IsAdministrator ? db.TrackMatches
            : db.TrackMatches.FromSqlInterpolated($"""SELECT * FROM track_matches WHERE +"OwnerUserId" = {actor.UserId}""");
        var matches = await visibleMatches.AsNoTracking()
            .Where(item => (!before.HasValue ||
                            item.DecidedAt < before.Value ||
                            item.DecidedAt == before.Value &&
                            beforeId.HasValue &&
                            item.Id.CompareTo(beforeId.Value) < 0))
            .OrderByDescending(item => item.DecidedAt)
            .ThenByDescending(item => item.Id)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);
        var snapshotIds = matches.Select(item => item.ExternalSnapshotId).Distinct().ToArray();
        var snapshots = snapshotIds.Length == 0
            ? []
            : await db.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => (actor.IsAdministrator || item.OwnerUserId == actor.UserId) && snapshotIds.Contains(item.Id))
                .ToListAsync(cancellationToken);
        var identityIds = snapshots
            .Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value)
            .Distinct()
            .ToArray();
        var externalHashes = snapshots.Select(item => item.ExternalIdHash)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var visibleIdentities = db.ProviderTrackIdentities.AsNoTracking().Where(item =>
            (actor.IsAdministrator || item.ProviderAccountId == null ||
                db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                    (account.OwnerUserId == actor.UserId || account.OwnerUserId == null))));
        var sourceIdentities = identityIds.Length == 0 && externalHashes.Length == 0
            ? []
            : await visibleIdentities
                .Where(item => (identityIds.Contains(item.Id) ||
                                externalHashes.Contains(item.ExternalIdHash)))
                .ToListAsync(cancellationToken);
        var canonicalIds = matches.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value)
            .Concat(sourceIdentities.Select(item => item.CanonicalRecordingId))
            .Distinct()
            .ToArray();
        var identities = canonicalIds.Length == 0
            ? sourceIdentities
            : await visibleIdentities
                .Where(item => canonicalIds.Contains(item.CanonicalRecordingId))
                .ToListAsync(cancellationToken);
        var libraryIds = matches
            .Where(item => item.LibraryTrackId.HasValue)
            .Select(item => item.LibraryTrackId!.Value)
            .Distinct()
            .ToArray();
        var libraryTracks = libraryIds.Length == 0 && canonicalIds.Length == 0
            ? []
            : await (await AccessibleTracksAsync(db, actor, cancellationToken))
                .Where(item => libraryIds.Contains(item.Id) ||
                               item.CanonicalRecordingId.HasValue &&
                               canonicalIds.Contains(item.CanonicalRecordingId.Value))
                .ToListAsync(cancellationToken);
        return new(matches, snapshots, identities, libraryTracks);
    }

    public async Task<TrackMatchResolutionData> GetResolutionDataAsync(
        TrackMatchActor actor,
        Guid ownerUserId,
        IReadOnlyCollection<Guid> externalSnapshotIds,
        CancellationToken cancellationToken = default)
    {
        var snapshotIds = externalSnapshotIds.Distinct().ToArray();
        if (snapshotIds.Length == 0)
            return new([], [], [], []);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => item.OwnerUserId == ownerUserId &&
                           snapshotIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        var ownedSnapshotIds = snapshots.Select(item => item.Id).ToArray();
        var identityIds = snapshots
            .Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value)
            .Distinct()
            .ToArray();
        var externalHashes = snapshots.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var sourceCandidates = await db.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                           (identityIds.Contains(item.Id) || externalHashes.Contains(item.ExternalIdHash)) &&
                           (item.Verification == ProviderIdentityVerification.Verified ||
                            item.Verification == ProviderIdentityVerification.Pinned))
            .ToListAsync(cancellationToken);
        var accountScopes = snapshots.Where(item => item.ProviderAccountId.HasValue)
            .Select(item => (item.ProviderId.ToLowerInvariant(), item.ProviderAccountId, item.ExternalIdHash))
            .ToHashSet();
        var catalogScopes = snapshots.Select(item => (item.ProviderId.ToLowerInvariant(), item.ExternalIdHash))
            .ToHashSet();
        var sourceIdentities = sourceCandidates.Where(identity =>
                identity.Scope == ProviderIdentityScope.Account && identity.ProviderAccountId.HasValue &&
                accountScopes.Contains((identity.ProviderId.ToLowerInvariant(), identity.ProviderAccountId, identity.ExternalIdHash)) ||
                identity.Scope == ProviderIdentityScope.Catalog && !identity.ProviderAccountId.HasValue &&
                catalogScopes.Contains((identity.ProviderId.ToLowerInvariant(), identity.ExternalIdHash)))
            .ToArray();
        var decisions = await LatestDecisions(db.TrackMatches.AsNoTracking()
                .Where(item => item.OwnerUserId == ownerUserId &&
                               ownedSnapshotIds.Contains(item.ExternalSnapshotId)))
            .ToArrayAsync(cancellationToken);
        var canonicalIds = sourceIdentities
            .Select(item => item.CanonicalRecordingId)
            .Concat(decisions.Where(item => item.CanonicalRecordingId.HasValue)
                .Select(item => item.CanonicalRecordingId!.Value))
            .Distinct()
            .ToArray();
        var identities = canonicalIds.Length == 0
            ? sourceIdentities.ToList()
            : await db.ProviderTrackIdentities.AsNoTracking()
                .Where(item => canonicalIds.Contains(item.CanonicalRecordingId) &&
                               item.ResourceKind == ProviderResourceKind.Track &&
                               (item.Verification == ProviderIdentityVerification.Verified ||
                                item.Verification == ProviderIdentityVerification.Pinned))
                .ToListAsync(cancellationToken);
        var overrides = await ManualTrackOverrides.LoadAsync(
            db, actor.UserId, snapshots, cancellationToken);
        return new(snapshots, identities, overrides, decisions);
    }
}
