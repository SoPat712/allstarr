using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

internal sealed record PlaylistRetentionPublication(Guid SnapshotId,
    IReadOnlyDictionary<Guid, Guid?>? Decisions = null, IReadOnlyCollection<Guid>? RematchedExternalIds = null);

public sealed record DurablePlaylistEntryProjection(
    int Position,
    Guid ExternalSnapshotId,
    string ExternalId,
    string Title,
    IReadOnlyList<string> Artists,
    string? Album,
    string? Isrc,
    long? DurationMilliseconds,
    string? DurationProvenance,
    DateTimeOffset? DurationRetrievedAt,
    TrackMatchState? MatchState,
    string? BackendItemId,
    string RouteKind,
    string? RouteProviderId,
    IReadOnlyList<DurableProviderRoute> ProviderRoutes)
{
    public Guid? SourceEntryId { get; init; }
    internal Guid? CanonicalRecordingId { get; init; }
    public DateTimeOffset? SourceAddedAt { get; init; }
}

public sealed record DurablePlaylistSourceEntryProjection(
    int Position,
    Guid ExternalSnapshotId,
    PlaylistSourceIdentity Identity,
    PlaylistSourceMetadata Metadata)
{
    public Guid? SourceEntryId { get; init; }
    public DateTimeOffset? SourceAddedAt { get; init; }
}

public sealed record DurablePlaylistReconciliation(
    int ProviderAdvertisedRows,
    int RawRows,
    int MappedRows,
    int PersistedSourceRows,
    int PublishedRows,
    int Accepted,
    int Tentative,
    int Rejected,
    int Unresolved,
    int PlayableRoutes,
    int MaterializedTargetRows,
    int ProtocolVisibleRows,
    IReadOnlyList<int> AddedPositions,
    IReadOnlyList<int> RemovedPositions,
    IReadOnlyList<int> MovedPositions,
    IReadOnlyList<int> DuplicatedPositions,
    IReadOnlyList<int> ChangedPositions);

public sealed record DurablePlaylistProjection(
    Guid LinkId,
    Guid SnapshotId,
    int SnapshotVersion,
    string Name,
    string SourceProviderId,
    string SourcePlaylistId,
    Guid? ProviderAccountId,
    string TargetProtocol,
    string? TargetPlaylistId,
    string? ArtworkReferenceKey,
    DateTimeOffset RetrievedAt,
    DateTimeOffset? CompletedAt,
    PlaylistSyncState? SyncState,
    IReadOnlyList<DurablePlaylistEntryProjection> Entries,
    int? PlannedTargetTrackCount = null,
    long? PlannedTargetDurationMilliseconds = null,
    int? VerifiedTargetTrackCount = null,
    long? VerifiedTargetDurationMilliseconds = null,
    string? VerificationCode = null,
    DateTimeOffset? VerifiedAt = null)
{
    public string? SyncFailureCode { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? LastMatchedAt { get; init; }
    public Guid? RunId { get; init; }
    public long? Generation { get; init; }
    public int MaterializedCount { get; init; }
    public PlaylistProjectionMode ProjectionMode { get; init; } = PlaylistProjectionMode.Resolved;
    public int LatestSourceSnapshotVersion { get; init; }
    public IReadOnlyList<DurablePlaylistSourceEntryProjection> SourceEntries { get; init; } = [];
    public bool HasNewerSourceGeneration => LatestSourceSnapshotVersion > SnapshotVersion;
    public DurablePlaylistReconciliation? Reconciliation { get; init; }
    public PlaylistProjectionCounts Counts => PlaylistProjectionCounts.From(Entries, TargetProtocol);
    public int TotalCount => Entries.Count;
    public int LocalCount => Counts.Local;
    public int ExternalCount => Counts.External;
    public int MissingCount => Counts.Missing;
    public int MatchedCount => Counts.Matched;
    public int ReviewCount => Counts.Review;
    public int RejectedCount => Counts.Rejected;
    public int PlayableCount => Counts.Playable;
    public IReadOnlyDictionary<string, int> RouteCounts => Counts.RouteCounts;
    public int UnknownDurationCount => Entries.Count(item => !item.DurationMilliseconds.HasValue);
    public long? DurationMilliseconds => Entries.Any(item => item.DurationMilliseconds.HasValue)
        ? Entries.Sum(item => item.DurationMilliseconds ?? 0)
        : null;
}

// What a playlist's counts are made of: each song's route and review state. An opened playlist counts its projected
// songs and the playlist list counts the same routes without building the songs, so both use these rules.
public sealed record PlaylistProjectionCounts(
    int Total,
    int Local,
    int External,
    int Matched,
    int Review,
    int Rejected,
    IReadOnlyDictionary<string, int> RouteCounts)
{
    public int Missing => Total - Local - External;
    public int Playable => Local + External;

    public static PlaylistProjectionCounts From(IEnumerable<DurablePlaylistEntryProjection> entries, string targetProtocol)
    {
        var counts = new Builder(targetProtocol);
        foreach (var entry in entries) counts.Add(entry.RouteKind, entry.RouteProviderId, entry.MatchState);
        return counts.Build();
    }

    public sealed class Builder(string targetProtocol)
    {
        private readonly Dictionary<string, int> routes = new(StringComparer.OrdinalIgnoreCase);
        private int total, local, external, matched, review, rejected;

        public void Add(string routeKind, string? routeProviderId, TrackMatchState? matchState)
        {
            total++;
            if (routeKind == "local") local++;
            else if (routeKind == "external") external++;
            if (matchState is TrackMatchState.Accepted or TrackMatchState.Pinned) matched++;
            else if (matchState is TrackMatchState.Suggested or TrackMatchState.Ambiguous) review++;
            else if (matchState == TrackMatchState.Rejected) rejected++;
            var route = routeProviderId ??
                (routeKind == "local" ? targetProtocol : routeKind == "unmatched" ? "unresolved" : routeKind);
            routes[route] = routes.GetValueOrDefault(route) + 1;
        }

        public PlaylistProjectionCounts Build() =>
            new(total, local, external, matched, review, rejected, new Dictionary<string, int>(routes, StringComparer.OrdinalIgnoreCase));
    }
}

// A published playlist as the playlist list shows it: its sync state and counts, without its songs.
public sealed record DurablePlaylistSummary(
    Guid LinkId,
    Guid SnapshotId,
    int SnapshotVersion,
    string Name,
    string? Description,
    string? ArtworkReferenceKey,
    DateTimeOffset? CompletedAt,
    PlaylistSyncState? SyncState,
    string? SyncFailureCode,
    Guid? RunId,
    long? Generation,
    int MaterializedCount,
    PlaylistProjectionCounts Counts)
{
    public int? PlannedTargetTrackCount { get; init; }
    public long? PlannedTargetDurationMilliseconds { get; init; }
    public int? VerifiedTargetTrackCount { get; init; }
    public long? VerifiedTargetDurationMilliseconds { get; init; }
    public string? VerificationCode { get; init; }
    public DateTimeOffset? VerifiedAt { get; init; }
}

public static class PlaylistProjectionSelector
{
    public static IReadOnlyList<T>? Select<T>(
        PlaylistProjectionMode mode,
        IReadOnlyList<T> source,
        IReadOnlyList<T> resolved,
        IReadOnlyList<T>? target = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(resolved);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (source.Count != resolved.Count)
            throw new ArgumentException("Source and resolved projections must contain one row per source entry.");
        return mode switch
        {
            PlaylistProjectionMode.Source => source,
            PlaylistProjectionMode.Resolved => resolved,
            PlaylistProjectionMode.Target => target,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }
}

public sealed class DurablePlaylistProjectionReader(
    IDbContextFactory<AllstarrDbContext> factory,
    IBackendLibraryAccessResolver libraryAccess,
    IProtocolProviderGateway? providerGateway = null,
    IEffectiveProviderPolicyResolver? effectivePolicies = null)
{
    // Arranging the listener's library for routing reads and indexes every library song, which every playlist list and
    // opened playlist did again. The arrangement holds until the library changes, and concurrent reads share one build.
    private sealed record RouteLibraryEntry(long Revision, Lazy<Task<TrackRouteLibrary>> Work);
    private const int MaximumRouteLibraries = 32;
    private static readonly Dictionary<string, RouteLibraryEntry> RouteLibraries = new(StringComparer.Ordinal);

    internal async Task<TrackRouteLibrary> RouteLibraryAsync(AllstarrDbContext database, BackendLibraryAccessContext access,
        string backendInstanceId, string targetProtocol, CancellationToken cancellationToken)
    {
        if (access.Context == null) return new([]);
        if (access.Context.Principal == null) throw new UnauthorizedAccessException("A linked viewer is required.");
        var jellyfin = targetProtocol == "jellyfin";
        var revision = database.LibraryReadRevision;
        var key = JsonSerializer.Serialize(new
        {
            Database = database.Database.GetConnectionString(),
            access.Context.Protocol,
            access.Context.BackendInstanceId,
            Libraries = access.Access.Succeeded ? access.Access.LibraryIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : [],
            Target = backendInstanceId,
            Jellyfin = jellyfin
        });
        RouteLibraryEntry entry;
        lock (RouteLibraries)
        {
            if (!RouteLibraries.TryGetValue(key, out entry!) || entry.Revision != revision ||
                entry.Work.IsValueCreated && (entry.Work.Value.IsFaulted || entry.Work.Value.IsCanceled))
            {
                if (!RouteLibraries.ContainsKey(key) && RouteLibraries.Count >= MaximumRouteLibraries)
                    RouteLibraries.Remove(RouteLibraries.Keys.First());
                // Only the wait is cancellable, so a reader that leaves doesn't fail the build for the others.
                entry = new(revision, new(() => Task.Run(async () =>
                {
                    await using var read = await factory.CreateDbContextAsync();
                    return new TrackRouteLibrary(await LibraryTrackAccess.Query(read, access).Where(item =>
                        item.BackendInstanceId == backendInstanceId &&
                        (jellyfin ? item.Protocol == "jellyfin" : item.Protocol == "subsonic" || item.Protocol == "opensubsonic" || item.Protocol == "navidrome"))
                        .ToArrayAsync());
                })));
                RouteLibraries[key] = entry;
            }
        }
        return await entry.Work.Value.WaitAsync(cancellationToken);
    }

    public async Task<DurablePlaylistProjection?> ReadByLinkIdAsync(
        Guid? ownerUserId,
        Guid playlistLinkId,
        CancellationToken cancellationToken = default,
        Guid? viewerUserId = null,
        bool includeHistory = true)
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var snapshots = database.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.PlaylistLinkId == playlistLinkId &&
                           item.PublishedAt.HasValue);
        if (ownerUserId.HasValue)
            snapshots = snapshots.Where(item => item.OwnerUserId == ownerUserId.Value);
        var snapshot = await snapshots
            .OrderByDescending(item => item.SnapshotVersion)
            .ThenByDescending(item => item.RetrievedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot == null) return null;

        return await ProjectAsync(database, snapshot, viewerUserId ?? ownerUserId ?? snapshot.OwnerUserId, includeHistory, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, DurablePlaylistProjection>> ReadByLinkIdsAsync(
        Guid? ownerUserId,
        IReadOnlyCollection<Guid> playlistLinkIds,
        CancellationToken cancellationToken = default,
        Guid? viewerUserId = null, bool preferLocalCopies = true)
    {
        var result = new Dictionary<Guid, DurablePlaylistProjection>();
        await ReadPublishedAsync(ownerUserId, playlistLinkIds, viewerUserId, preferLocalCopies, result, null, cancellationToken);
        return result;
    }

    /// <summary>
    /// Reads each published playlist's sync state and counts for the playlist list. Every song is routed exactly as
    /// <see cref="ReadByLinkIdsAsync"/> routes it, but no song is built: no titles, lengths or source rows.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, DurablePlaylistSummary>> ReadSummariesByLinkIdsAsync(
        Guid? ownerUserId,
        IReadOnlyCollection<Guid> playlistLinkIds,
        CancellationToken cancellationToken = default,
        Guid? viewerUserId = null)
    {
        var result = new Dictionary<Guid, DurablePlaylistSummary>();
        await ReadPublishedAsync(ownerUserId, playlistLinkIds, viewerUserId, true, null, result, cancellationToken);
        return result;
    }

    // Fills either full projections or summaries, never both: a summary skips everything only the songs need.
    private async Task ReadPublishedAsync(
        Guid? ownerUserId,
        IReadOnlyCollection<Guid> playlistLinkIds,
        Guid? viewerUserId,
        bool preferLocalCopies,
        Dictionary<Guid, DurablePlaylistProjection>? result,
        Dictionary<Guid, DurablePlaylistSummary>? summaries,
        CancellationToken cancellationToken)
    {
        if (playlistLinkIds.Count == 0) return;
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var requestedIds = playlistLinkIds.Distinct().ToArray();
        var query = database.PlaylistSourceSnapshots.AsNoTracking().Where(item =>
            EF.Parameter(requestedIds).Contains(item.PlaylistLinkId) && item.PublishedAt.HasValue);
        if (ownerUserId.HasValue) query = query.Where(item => item.OwnerUserId == ownerUserId.Value);
        var snapshots = await query.GroupBy(item => item.PlaylistLinkId)
            .Select(group => group.OrderByDescending(item => item.SnapshotVersion)
                .ThenByDescending(item => item.RetrievedAt).First()).ToArrayAsync(cancellationToken);
        if (snapshots.Length == 0) return;
        var countOnly = summaries != null;
        var rows = await ReadPublishedRowsAsync(database, snapshots, countOnly, cancellationToken);
        var runs = await ReadPublishedRunsAsync(database, snapshots, countOnly, cancellationToken);
        foreach (var viewerSnapshots in snapshots.GroupBy(item => viewerUserId ?? ownerUserId ?? item.OwnerUserId))
        {
            var viewer = viewerSnapshots.Key;
            var access = await libraryAccess.ResolveUserAsync(viewer, cancellationToken);
            var policy = effectivePolicies == null ? null : await effectivePolicies.ResolveForUserAsync(viewer, cancellationToken);
            var providerOrder = providerGateway == null ? null : access.Context?.Actor is { } actor
                ? await providerGateway.GetPlayableProviderOrderAsync(actor, cancellationToken) : [];
            var overrideRecords = await ManualTrackOverrides.LoadAsync(database, viewer, rows.External, cancellationToken);
            var overrides = ManualTrackOverrides.Index(rows.External, overrideRecords, viewer);
            if (countOnly) await WithRejectionCandidatesAsync(database, rows.Entries, rows.Matches, overrides, cancellationToken);
            var viewerRoutes = new Dictionary<(string Backend, string Protocol), TrackRouteLibrary>();
            foreach (var snapshot in viewerSnapshots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var playlist = SelectPublished(rows, snapshot, overrides, providerOrder, policy);
                var link = playlist.Link;
                var libraryScope = (link.TargetBackendInstanceId, link.TargetProtocol);
                if (!viewerRoutes.TryGetValue(libraryScope, out var routes))
                {
                    routes = await RouteLibraryAsync(database, access, link.TargetBackendInstanceId, link.TargetProtocol, cancellationToken);
                    viewerRoutes.Add(libraryScope, routes);
                }
                if (summaries != null) summaries[link.Id] = Summarize(playlist, runs, routes, policy, preferLocalCopies);
                else result![link.Id] = await ProjectPublishedAsync(database, playlist, rows, runs, routes, policy, preferLocalCopies, cancellationToken);
            }
        }
    }

    // The rows of all asked-for playlists, read together.
    private sealed record PublishedRows(
        Dictionary<Guid, PlaylistLinkRecord> Links,
        PlaylistSourceEntryRecord[] Entries,
        ILookup<Guid, PlaylistSourceEntryRecord> EntriesBySnapshot,
        ExternalMetadataSnapshotRecord[] External,
        Dictionary<Guid, ProviderTrackIdentityRecord> ScopedSources,
        Dictionary<Guid, ProviderTrackIdentityRecord> LinkedSources,
        TrackMatchRecord[] Matches,
        ILookup<Guid, ProviderTrackIdentityRecord> IdentitiesByRecording,
        Dictionary<Guid, long?> Durations);

    private sealed record PublishedRuns(
        PlaylistSyncRunRecord[] Latest,
        Dictionary<Guid, int> Materialized,
        Dictionary<(Guid LinkId, Guid OwnerUserId), DateTimeOffset?> CompletedAt,
        Dictionary<(Guid LinkId, Guid OwnerUserId), int> SourceVersions);

    // One playlist's share of those rows, with this listener's picks and service order.
    private sealed record PublishedPlaylist(
        PlaylistLinkRecord Link,
        PlaylistSourceSnapshotRecord Snapshot,
        PlaylistSourceEntryRecord[] Entries,
        Dictionary<Guid, ExternalMetadataSnapshotRecord> External,
        Dictionary<Guid, ProviderTrackIdentityRecord> Sources,
        Dictionary<Guid, TrackMatchRecord> Matches,
        RecordingProviderIdentities Identities,
        IReadOnlyList<string> ProviderOrder,
        Dictionary<Guid, ManualTrackOverrideLayers> Overrides)
    {
        public ExternalMetadataSnapshotRecord ExternalOf(int index) => External[Entries[index].ExternalMetadataSnapshotId];

        public TrackMatchRecord? MatchOf(int index) =>
            Entries[index].PublishedTrackMatchId is { } id ? Matches.GetValueOrDefault(id) : null;

        public PlaylistSyncRunRecord? RunIn(PublishedRuns runs) => runs.Latest.SingleOrDefault(item =>
            item.PlaylistSourceSnapshotId == Snapshot.Id && item.PlaylistLinkId == Link.Id && item.OwnerUserId == Snapshot.OwnerUserId);
    }

    private static async Task<PublishedRows> ReadPublishedRowsAsync(AllstarrDbContext database,
        PlaylistSourceSnapshotRecord[] snapshots, bool countOnly, CancellationToken cancellationToken)
    {
        var linkIds = snapshots.Select(item => item.PlaylistLinkId).ToArray();
        var snapshotIds = snapshots.Select(item => item.Id).ToArray();
        var links = await database.PlaylistLinks.AsNoTracking()
            .Where(item => EF.Parameter(linkIds).Contains(item.Id)).ToDictionaryAsync(item => item.Id, cancellationToken);
        var entries = await database.PlaylistSourceEntries.AsNoTracking()
            .Where(item => EF.Parameter(snapshotIds).Contains(item.PlaylistSourceSnapshotId))
            .OrderBy(item => item.SourcePosition).ToArrayAsync(cancellationToken);
        var externalIds = entries.Select(item => item.ExternalMetadataSnapshotId).Distinct().ToArray();
        var external = await database.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => EF.Parameter(externalIds).Contains(item.Id)).ToArrayAsync(cancellationToken);
        var identityIds = external.Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value).Distinct().ToArray();
        var externalHashes = external.Select(item => item.ExternalIdHash).Distinct(StringComparer.Ordinal).ToArray();
        var sourceIdentities = await database.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                (EF.Parameter(identityIds).Contains(item.Id) || EF.Parameter(externalHashes).Contains(item.ExternalIdHash)))
            .ToArrayAsync(cancellationToken);
        var sourceIndex = BuildRetentionSourceIdentityIndex(sourceIdentities);
        var scopedSources = external.Select(item => (item.Id, Identity: SelectRetentionSourceIdentity(item, sourceIndex)))
            .Where(item => item.Identity != null).ToDictionary(item => item.Id, item => item.Identity!);
        var linkedSources = external.Where(item => item.ProviderTrackIdentityId is { } id &&
                sourceIndex.ById.TryGetValue(id, out var identity) && TrackRouteProjector.MatchesSource(item, identity))
            .ToDictionary(item => item.Id, item => sourceIndex.ById[item.ProviderTrackIdentityId!.Value]);
        var matchIds = entries.Where(item => item.PublishedTrackMatchId.HasValue)
            .Select(item => item.PublishedTrackMatchId!.Value).Distinct().ToArray();
        var matchQuery = database.TrackMatches.AsNoTracking().Where(item => EF.Parameter(matchIds).Contains(item.Id));
        // Counting reads no candidates up front: only a rejection can depend on them, and those are read below.
        var matches = await (countOnly ? PlaylistMatchReads.WithoutCandidates(matchQuery)
            : PlaylistMatchReads.WithoutLibraryCandidates(matchQuery)).ToArrayAsync(cancellationToken);
        var canonicalIds = scopedSources.Values.Select(item => item.CanonicalRecordingId)
            .Concat(matches.Where(item => item.CanonicalRecordingId.HasValue).Select(item => item.CanonicalRecordingId!.Value))
            .Distinct().ToArray();
        var identityQuery = database.ProviderTrackIdentities.AsNoTracking()
            .Where(item => EF.Parameter(canonicalIds).Contains(item.CanonicalRecordingId) &&
                item.ResourceKind == ProviderResourceKind.Track &&
                (item.Verification == ProviderIdentityVerification.Verified || item.Verification == ProviderIdentityVerification.Pinned));
        var identities = await (countOnly ? RoutingColumns(identityQuery) : identityQuery).ToArrayAsync(cancellationToken);
        // Lengths are only shown with the songs.
        var durations = countOnly ? new Dictionary<Guid, long?>() : await database.CanonicalRecordings.AsNoTracking()
            .Where(item => EF.Parameter(canonicalIds).Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.DurationMilliseconds, cancellationToken);
        return new(links, entries, entries.ToLookup(item => item.PlaylistSourceSnapshotId), external, scopedSources, linkedSources,
            matches, identities.ToLookup(item => item.CanonicalRecordingId), durations);
    }

    private static async Task<PublishedRuns> ReadPublishedRunsAsync(AllstarrDbContext database,
        PlaylistSourceSnapshotRecord[] snapshots, bool countOnly, CancellationToken cancellationToken)
    {
        var linkIds = snapshots.Select(item => item.PlaylistLinkId).ToArray();
        var snapshotIds = snapshots.Select(item => item.Id).ToArray();
        // Only current-generation terminal runs and aggregate summary metadata are needed by list callers.
        var runs = await database.PlaylistSyncRuns.AsNoTracking()
            .Where(item => EF.Parameter(snapshotIds).Contains(item.PlaylistSourceSnapshotId) &&
                item.State != PlaylistSyncState.Pending && item.State != PlaylistSyncState.Running)
            .GroupBy(item => new { item.PlaylistSourceSnapshotId, item.PlaylistLinkId, item.OwnerUserId })
            .Select(group => group.OrderByDescending(item => item.Generation).First()).ToArrayAsync(cancellationToken);
        var runIds = runs.Select(item => item.Id).ToArray();
        var materialized = await database.PlaylistSyncEntryResults.AsNoTracking()
            .Where(item => EF.Parameter(runIds).Contains(item.PlaylistSyncRunId) &&
                (item.Outcome == PlaylistEntryOutcome.Reused || item.Outcome == PlaylistEntryOutcome.Added ||
                 item.Outcome == PlaylistEntryOutcome.Reordered))
            .GroupBy(item => item.PlaylistSyncRunId)
            .Select(group => new { Id = group.Key, Count = group.Select(item => item.PlaylistSourceEntryId).Distinct().Count() })
            .ToDictionaryAsync(item => item.Id, item => item.Count, cancellationToken);
        var completed = await database.PlaylistSyncRuns.AsNoTracking()
            .Where(item => EF.Parameter(linkIds).Contains(item.PlaylistLinkId) &&
                (item.State == PlaylistSyncState.Succeeded || item.State == PlaylistSyncState.PartiallySucceeded))
            .GroupBy(item => new { item.PlaylistLinkId, item.OwnerUserId })
            .Select(group => new { group.Key.PlaylistLinkId, group.Key.OwnerUserId, CompletedAt = group.Max(item => item.CompletedAt) })
            .ToDictionaryAsync(item => (item.PlaylistLinkId, item.OwnerUserId), item => item.CompletedAt, cancellationToken);
        var versions = countOnly ? [] : await database.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => EF.Parameter(linkIds).Contains(item.PlaylistLinkId))
            .GroupBy(item => new { item.PlaylistLinkId, item.OwnerUserId })
            .Select(group => new { group.Key.PlaylistLinkId, group.Key.OwnerUserId, Version = group.Max(item => item.SnapshotVersion) })
            .ToDictionaryAsync(item => (item.PlaylistLinkId, item.OwnerUserId), item => item.Version, cancellationToken);
        return new(runs, materialized, completed, versions);
    }

    private static PublishedPlaylist SelectPublished(PublishedRows rows, PlaylistSourceSnapshotRecord snapshot,
        IReadOnlyDictionary<Guid, ManualTrackOverrideLayers> overrides, IReadOnlyList<string>? providerOrder, EffectiveProviderPolicySnapshot? policy)
    {
        var link = rows.Links[snapshot.PlaylistLinkId];
        if (link.OwnerUserId != snapshot.OwnerUserId || link.ProviderAccountId != snapshot.ProviderAccountId)
            throw new InvalidOperationException("The published playlist source does not match its link.");
        var entries = rows.EntriesBySnapshot[snapshot.Id].ToArray();
        var externalIds = entries.Select(item => item.ExternalMetadataSnapshotId).ToHashSet();
        var external = rows.External.Where(item => externalIds.Contains(item.Id) &&
            item.OwnerUserId == snapshot.OwnerUserId && item.ProviderAccountId == link.ProviderAccountId &&
            item.BackendInstanceId == link.TargetBackendInstanceId).ToDictionary(item => item.Id);
        var matchIds = entries.Select(item => item.PublishedTrackMatchId).ToHashSet();
        var matches = rows.Matches.Where(item => matchIds.Contains(item.Id) && item.OwnerUserId == snapshot.OwnerUserId)
            .ToDictionary(item => item.Id);
        var sources = rows.ScopedSources.Where(item => external.ContainsKey(item.Key)).ToDictionary();
        var canonicalIds = sources.Values.Select(item => item.CanonicalRecordingId)
            .Concat(matches.Values.Where(item => item.CanonicalRecordingId.HasValue)
                .Select(item => item.CanonicalRecordingId!.Value)).ToHashSet();
        var identities = canonicalIds.SelectMany(id => rows.IdentitiesByRecording[id]).ToArray();
        var picks = overrides.Where(item => external.ContainsKey(item.Key)).ToDictionary();
        var order = providerOrder ?? new[] { link.SourceProviderId }
            .Concat(identities.Select(item => item.ProviderId))
            .Concat(picks.Values.Select(item => item.Effective?.TargetProviderId).OfType<string>())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (providerOrder == null && policy != null)
            order = policy.ApplyProviderAvailability(ProviderCapabilityKind.Streaming, order);
        return new(link, snapshot, entries, external, sources, matches, new RecordingProviderIdentities(identities), order, picks);
    }

    // Each song is routed as for its full projection; a service song's candidates only add its length, so they aren't read.
    private static DurablePlaylistSummary Summarize(PublishedPlaylist playlist, PublishedRuns runs, TrackRouteLibrary routes,
        EffectiveProviderPolicySnapshot? policy, bool preferLocalCopies)
    {
        var (link, snapshot, run) = (playlist.Link, playlist.Snapshot, playlist.RunIn(runs));
        var counts = new PlaylistProjectionCounts.Builder(link.TargetProtocol);
        for (var index = 0; index < playlist.Entries.Length; index++)
        {
            var route = RouteEntry(playlist.ExternalOf(index), playlist.Sources, playlist.Identities, playlist.ProviderOrder,
                playlist.MatchOf(index), playlist.Overrides, routes, policy, preferLocalCopies);
            counts.Add(RouteKindName(route), RouteProviderId(route), route.Classification.ReviewState);
        }
        return new(link.Id, snapshot.Id, snapshot.SnapshotVersion, snapshot.Name, snapshot.Description,
            snapshot.ArtworkReferenceKey, runs.CompletedAt.GetValueOrDefault((link.Id, snapshot.OwnerUserId)), run?.State, run?.ConflictCode,
            run?.Id, run?.Generation, run == null ? 0 : runs.Materialized.GetValueOrDefault(run.Id), counts.Build())
        {
            PlannedTargetTrackCount = run?.PlannedTargetTrackCount,
            PlannedTargetDurationMilliseconds = run?.PlannedTargetDurationMilliseconds,
            VerifiedTargetTrackCount = run?.VerifiedTargetTrackCount,
            VerifiedTargetDurationMilliseconds = run?.VerifiedTargetDurationMilliseconds,
            VerificationCode = run?.VerificationCode,
            VerifiedAt = run?.VerifiedAt
        };
    }

    private static async Task<DurablePlaylistProjection> ProjectPublishedAsync(AllstarrDbContext database, PublishedPlaylist playlist,
        PublishedRows rows, PublishedRuns runs, TrackRouteLibrary routes, EffectiveProviderPolicySnapshot? policy, bool preferLocalCopies,
        CancellationToken cancellationToken)
    {
        var (link, snapshot, run) = (playlist.Link, playlist.Snapshot, playlist.RunIn(runs));
        var songs = Enumerable.Range(0, playlist.Entries.Length).ToArray();
        DurablePlaylistEntryProjection Project(int index) => ProjectEntry(playlist.Entries[index], playlist.ExternalOf(index),
            playlist.Sources, playlist.Identities, playlist.ProviderOrder, playlist.MatchOf(index), playlist.Overrides, routes, policy,
            rows.Durations, preferLocalCopies);
        var projected = await WithServiceRouteCandidatesAsync(database, songs.Select(playlist.MatchOf).ToArray(),
            songs.Select(Project).ToArray(), Project, cancellationToken);
        return new(link.Id, snapshot.Id, snapshot.SnapshotVersion, snapshot.Name,
            link.SourceProviderId, link.SourcePlaylistId, link.ProviderAccountId, link.TargetProtocol,
            link.TargetPlaylistId, snapshot.ArtworkReferenceKey, snapshot.RetrievedAt,
            runs.CompletedAt.GetValueOrDefault((link.Id, snapshot.OwnerUserId)),
            run?.State, projected, run?.PlannedTargetTrackCount, run?.PlannedTargetDurationMilliseconds,
            run?.VerifiedTargetTrackCount, run?.VerifiedTargetDurationMilliseconds, run?.VerificationCode, run?.VerifiedAt)
        {
            SyncFailureCode = run?.ConflictCode,
            Description = snapshot.Description,
            LastMatchedAt = playlist.Matches.Count == 0 ? null : playlist.Matches.Values.Max(item => item.DecidedAt),
            RunId = run?.Id,
            Generation = run?.Generation,
            MaterializedCount = run == null ? 0 : runs.Materialized.GetValueOrDefault(run.Id),
            ProjectionMode = link.ProjectionMode,
            LatestSourceSnapshotVersion = runs.SourceVersions[(link.Id, snapshot.OwnerUserId)],
            SourceEntries = playlist.Entries.Select(entry => ProjectSourceEntry(entry,
                playlist.External[entry.ExternalMetadataSnapshotId], rows.LinkedSources)).ToArray()
        };
    }

    internal async Task<(int PlayableTracks, int UnresolvedTracks)> ReadHomeCountsAsync(
        Guid? ownerUserId, IReadOnlyCollection<Guid> playlistLinkIds, Guid viewerUserId,
        CancellationToken cancellationToken = default)
    {
        var summaries = await ReadSummariesByLinkIdsAsync(ownerUserId, playlistLinkIds, cancellationToken, viewerUserId);
        return (summaries.Values.Sum(item => item.Counts.Playable), summaries.Values.Sum(item => item.Counts.Missing));
    }

    internal Task<BackendLibraryAccessContext> ResolveRetentionAccessAsync(Guid ownerUserId,
        CancellationToken cancellationToken) => libraryAccess.ResolveUserAsync(ownerUserId, cancellationToken);

    internal async Task<DurablePlaylistProjection?> ReadForRetentionAsync(Guid ownerUserId, Guid playlistLinkId,
        CancellationToken cancellationToken)
    {
        var access = await ResolveRetentionAccessAsync(ownerUserId, cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ReadForRetentionAsync(db, ownerUserId, playlistLinkId, access, cancellationToken);
    }

    internal async Task<DurablePlaylistProjection?> ReadForRetentionAsync(
        AllstarrDbContext database, Guid ownerUserId, Guid playlistLinkId,
        BackendLibraryAccessContext access, CancellationToken cancellationToken, PlaylistRetentionPublication? publication = null)
    {
        var snapshot = await RetentionSnapshotAsync(database, ownerUserId, playlistLinkId, publication, cancellationToken);
        if (snapshot == null || publication != null && snapshot.Id != publication.SnapshotId) return null;
        var sourceIds = await database.PlaylistSourceEntries.AsNoTracking()
            .Where(item => item.PlaylistSourceSnapshotId == snapshot.Id)
            .Select(item => item.Id).ToArrayAsync(cancellationToken);
        var entries = await new DurablePlaylistProjectionReader(factory, libraryAccess)
            .ReadRetentionEntriesAsync(database, ownerUserId, playlistLinkId, snapshot.Id,
                sourceIds, access, cancellationToken, publication);
        if (entries.Count != sourceIds.Length)
            throw new UnauthorizedAccessException("The retained playlist projection is no longer fully available.");
        var link = await database.PlaylistLinks.AsNoTracking().SingleAsync(item =>
            item.Id == playlistLinkId && item.OwnerUserId == ownerUserId, cancellationToken);
        return new(link.Id, snapshot.Id, snapshot.SnapshotVersion, snapshot.Name,
            link.SourceProviderId, link.SourcePlaylistId, link.ProviderAccountId, link.TargetProtocol,
            link.TargetPlaylistId, null, snapshot.RetrievedAt, null, null,
            entries.Values.OrderBy(item => item.Position).ToArray());
    }

    /// <summary>
    /// Reads one retained source row without materializing the complete playlist.
    /// The batch overload below is the shared bounded loader for retention workers.
    /// </summary>
    internal async Task<DurablePlaylistEntryProjection?> ReadRetentionEntryAsync(
        AllstarrDbContext database,
        Guid ownerUserId,
        Guid playlistLinkId,
        Guid expectedCurrentSnapshotId,
        Guid sourceEntryId,
        BackendLibraryAccessContext access,
        CancellationToken cancellationToken)
    {
        var entries = await ReadRetentionEntriesAsync(database, ownerUserId, playlistLinkId,
            expectedCurrentSnapshotId, [sourceEntryId], access, cancellationToken);
        return entries.GetValueOrDefault(sourceEntryId);
    }

    /// <summary>
    /// Loads only the requested source entries and their route inputs. It deliberately
    /// omits full-list reconciliation, sync history, and UI source projections.
    /// </summary>
    internal async Task<IReadOnlyDictionary<Guid, DurablePlaylistEntryProjection>> ReadRetentionEntriesAsync(
        AllstarrDbContext database,
        Guid ownerUserId,
        Guid playlistLinkId,
        Guid expectedCurrentSnapshotId,
        IReadOnlyCollection<Guid> sourceEntryIds,
        BackendLibraryAccessContext access,
        CancellationToken cancellationToken, PlaylistRetentionPublication? publication = null)
    {
        if (sourceEntryIds.Count == 0) return new Dictionary<Guid, DurablePlaylistEntryProjection>();

        var snapshot = await RetentionSnapshotAsync(database, ownerUserId, playlistLinkId, publication, cancellationToken);
        if (snapshot == null || snapshot.Id != expectedCurrentSnapshotId)
            return new Dictionary<Guid, DurablePlaylistEntryProjection>();

        if (await RetentionLinkAsync(database, ownerUserId, playlistLinkId, snapshot, access, cancellationToken) is not var (link, user))
            return new Dictionary<Guid, DurablePlaylistEntryProjection>();

        var requestedIds = sourceEntryIds.Distinct().ToArray();
        var requestedEntries = await database.PlaylistSourceEntries.AsNoTracking()
            .Where(item => EF.Parameter(requestedIds).Contains(item.Id) && item.PlaylistSourceSnapshotId == snapshot.Id)
            .OrderBy(item => item.SourcePosition)
            .ToListAsync(cancellationToken);
        if (requestedEntries.Count == 0)
            return new Dictionary<Guid, DurablePlaylistEntryProjection>();

        if (publication != null) await UsePublicationAsync(database, ownerUserId, publication, requestedEntries, cancellationToken);

        var externalIds = requestedEntries.Select(item => item.ExternalMetadataSnapshotId).Distinct().ToArray();
        var external = await database.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => EF.Parameter(externalIds).Contains(item.Id) && item.OwnerUserId == ownerUserId &&
                           item.ProviderAccountId == link.ProviderAccountId &&
                           item.Protocol == link.TargetProtocol &&
                           item.BackendInstanceId == link.TargetBackendInstanceId &&
                           item.BackendPrincipalId == user.BackendPrincipalId &&
                           item.ResourceKind == "track")
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var rows = requestedEntries
            .Where(item => external.ContainsKey(item.ExternalMetadataSnapshotId))
            .Select(item => (Entry: item, External: external[item.ExternalMetadataSnapshotId]))
            .ToArray();
        if (rows.Length == 0)
            return new Dictionary<Guid, DurablePlaylistEntryProjection>();

        var identityIds = rows.Where(item => item.External.ProviderTrackIdentityId.HasValue)
            .Select(item => item.External.ProviderTrackIdentityId!.Value).Distinct().ToArray();
        var externalHashes = rows.Select(item => item.External.ExternalIdHash)
            .Distinct(StringComparer.Ordinal).ToArray();
        var sourceCandidates = await database.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                           (EF.Parameter(identityIds).Contains(item.Id) || EF.Parameter(externalHashes).Contains(item.ExternalIdHash)))
            .ToListAsync(cancellationToken);
        var sourceIdentityIndex = BuildRetentionSourceIdentityIndex(sourceCandidates);
        var scopedSourceIdentities = external.Values
            .Select(item => (item.Id, Identity: SelectRetentionSourceIdentity(item, sourceIdentityIndex)))
            .Where(item => item.Identity != null)
            .ToDictionary(item => item.Id, item => item.Identity!);

        var externalValues = external.Values.ToArray();
        var overrideRecords = await ManualTrackOverrides.LoadAsync(
            database, ownerUserId, externalValues, cancellationToken);
        var overrides = ManualTrackOverrides.Index(externalValues, overrideRecords, ownerUserId);

        var matchIds = rows.Where(item => item.Entry.PublishedTrackMatchId.HasValue)
            .Select(item => item.Entry.PublishedTrackMatchId!.Value).Distinct().ToArray();
        var matches = matchIds.Length == 0
            ? new Dictionary<Guid, TrackMatchRecord>()
            : await database.TrackMatches.AsNoTracking()
                .Where(item => EF.Parameter(matchIds).Contains(item.Id) && item.OwnerUserId == ownerUserId)
                .ToDictionaryAsync(item => item.Id, cancellationToken);
        var canonicalIds = scopedSourceIdentities.Values.Select(item => item.CanonicalRecordingId)
            .Concat(matches.Values.Where(item => item.CanonicalRecordingId.HasValue)
                .Select(item => item.CanonicalRecordingId!.Value))
            .Distinct().ToArray();
        var identities = canonicalIds.Length == 0
            ? []
            : await database.ProviderTrackIdentities.AsNoTracking()
                .Where(item => EF.Parameter(canonicalIds).Contains(item.CanonicalRecordingId) &&
                               item.ResourceKind == ProviderResourceKind.Track &&
                               (item.Verification == ProviderIdentityVerification.Verified ||
                                item.Verification == ProviderIdentityVerification.Pinned))
                .ToListAsync(cancellationToken);
        var providerOrder = await ResolveProviderOrderAsync(
            link.SourceProviderId, identities, overrides.Values, ownerUserId, access, cancellationToken);
        var providerPolicy = effectivePolicies == null ? null :
            await effectivePolicies.ResolveForUserAsync(ownerUserId, cancellationToken);
        // Only the copies these songs can use: this runs once per kept song, so it must not read the whole library.
        var chosenIds = matches.Values.Select(item => item.LibraryTrackId)
            .Concat(overrides.Values.Select(item => item.Effective?.LibraryTrackId))
            .OfType<Guid>().Distinct().ToArray();
        var library = await LibraryTrackAccess.Query(database, access)
            .Where(item => item.BackendInstanceId == link.TargetBackendInstanceId &&
                           (link.TargetProtocol == "jellyfin"
                               ? item.Protocol == "jellyfin"
                               : item.Protocol == "subsonic" || item.Protocol == "opensubsonic" ||
                                 item.Protocol == "navidrome") &&
                           (EF.Parameter(chosenIds).Contains(item.Id) ||
                            item.CanonicalRecordingId != null && EF.Parameter(canonicalIds).Contains(item.CanonicalRecordingId.Value)))
            .ToDictionaryAsync(item => item.Id, cancellationToken);

        var identitiesByCanonical = identities.GroupBy(item => item.CanonicalRecordingId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProviderTrackIdentityRecord>)group.ToArray());
        var libraryByCanonical = library.Values.Where(item => item.CanonicalRecordingId.HasValue)
            .GroupBy(item => item.CanonicalRecordingId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var projected = new Dictionary<Guid, DurablePlaylistEntryProjection>(rows.Length);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = row.Entry.PublishedTrackMatchId is { } matchId
                ? matches.GetValueOrDefault(matchId)
                : null;
            var layers = overrides.GetValueOrDefault(row.External.Id) ?? new(null, null);
            var sourceIdentity = scopedSourceIdentities.GetValueOrDefault(row.External.Id);
            var effectiveCanonicalId = match?.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId;
            var entryIdentities = effectiveCanonicalId is { } canonicalId
                ? identitiesByCanonical.GetValueOrDefault(canonicalId) ?? []
                : Array.Empty<ProviderTrackIdentityRecord>();
            // The copies this one song can use: the matched or pinned one, and every file of its recordings.
            var copies = new Guid?[] { match?.LibraryTrackId, layers.Effective?.LibraryTrackId }
                .Select(id => id is { } known ? library.GetValueOrDefault(known) : null).OfType<LibraryTrackRecord>()
                .Concat(new[] { sourceIdentity?.CanonicalRecordingId, match?.CanonicalRecordingId }
                    .SelectMany(id => id is { } known ? libraryByCanonical.GetValueOrDefault(known) ?? [] : []))
                .DistinctBy(item => item.Id);
            var sourceMap = sourceIdentity == null
                ? new Dictionary<Guid, ProviderTrackIdentityRecord>()
                : new Dictionary<Guid, ProviderTrackIdentityRecord> { [row.External.Id] = sourceIdentity };
            projected[row.Entry.Id] = ProjectEntry(row.Entry, row.External, sourceMap,
                entryIdentities, providerOrder, match,
                new Dictionary<Guid, ManualTrackOverrideLayers> { [row.External.Id] = layers }, new TrackRouteLibrary(copies), providerPolicy);
        }
        return projected;
    }

    // The playlist and its owner, when the playlist still belongs to the account and media server sign-in it was read for.
    private static async Task<(PlaylistLinkRecord Link, UserRecord User)?> RetentionLinkAsync(AllstarrDbContext database, Guid ownerUserId,
        Guid playlistLinkId, PlaylistSourceSnapshotRecord snapshot, BackendLibraryAccessContext access, CancellationToken cancellationToken)
    {
        var link = await database.PlaylistLinks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == playlistLinkId && item.OwnerUserId == ownerUserId &&
                item.ProviderAccountId == snapshot.ProviderAccountId, cancellationToken);
        var user = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == ownerUserId && item.Enabled, cancellationToken);
        var principal = access.Context?.Principal;
        if (link == null || user == null ||
            user.BackendType != link.TargetProtocol ||
            user.BackendInstanceId != link.TargetBackendInstanceId ||
            principal != null &&
            (principal.UserId != ownerUserId ||
             principal.BackendType != link.TargetProtocol ||
             principal.BackendInstanceId != link.TargetBackendInstanceId ||
             principal.BackendPrincipalId != user.BackendPrincipalId))
            return null;
        return (link, user);
    }

    // Reads the entries as they will be once the publication is saved.
    private static async Task UsePublicationAsync(AllstarrDbContext database, Guid ownerUserId, PlaylistRetentionPublication publication,
        List<PlaylistSourceEntryRecord> requestedEntries, CancellationToken cancellationToken)
    {
        if (publication.Decisions is { } decisions)
        {
            if (decisions.Count != requestedEntries.Count || requestedEntries.Any(entry =>
                    !decisions.TryGetValue(entry.Id, out var id) || id == null))
                throw new InvalidOperationException("The publication requires one decision per source entry.");
            foreach (var entry in requestedEntries) entry.PublishedTrackMatchId = decisions[entry.Id];
        }
        else if (publication.RematchedExternalIds is { } rematched)
        {
            var latest = await LoadLatestRematchDecisionsAsync(database, ownerUserId, rematched, cancellationToken);
            if (latest.Count != rematched.Distinct().Count() ||
                requestedEntries.Select(entry => entry.ExternalMetadataSnapshotId).Intersect(rematched).Count() != latest.Count)
                throw new InvalidOperationException("The rematched publication requires one decision per source entry.");
            foreach (var entry in requestedEntries)
                if (latest.TryGetValue(entry.ExternalMetadataSnapshotId, out var decision)) entry.PublishedTrackMatchId = decision.Id;
        }
    }

    private static Task<PlaylistSourceSnapshotRecord?> RetentionSnapshotAsync(AllstarrDbContext database,
        Guid ownerUserId, Guid playlistLinkId, PlaylistRetentionPublication? publication, CancellationToken cancellationToken)
    {
        var query = database.PlaylistSourceSnapshots.AsNoTracking().Where(item =>
            item.PlaylistLinkId == playlistLinkId && item.OwnerUserId == ownerUserId);
        var candidateId = publication?.SnapshotId;
        return query.Where(item => item.PublishedAt != null || item.Id == candidateId)
            .OrderByDescending(item => item.SnapshotVersion).ThenByDescending(item => item.RetrievedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    internal static async Task<Dictionary<Guid, TrackMatchRecord>> LoadLatestRematchDecisionsAsync(
        AllstarrDbContext database, Guid ownerUserId, IReadOnlyCollection<Guid> externalSnapshotIds,
        CancellationToken cancellationToken)
    {
        var externalIds = externalSnapshotIds.Distinct().ToArray();
        var decisions = database.TrackMatches.AsNoTracking().Where(item =>
            item.OwnerUserId == ownerUserId && EF.Parameter(externalIds).Contains(item.ExternalSnapshotId));
        var versions = decisions.GroupBy(item => item.ExternalSnapshotId).Select(group => new
        {
            ExternalSnapshotId = group.Key,
            DecisionVersion = group.Max(item => item.DecisionVersion)
        });
        var latest = from decision in decisions
                     join version in versions
                         on new { decision.ExternalSnapshotId, decision.DecisionVersion }
                         equals new { version.ExternalSnapshotId, version.DecisionVersion }
                     select decision;
        return await PlaylistMatchReads.WithoutCandidates(latest)
            .ToDictionaryAsync(item => item.ExternalSnapshotId, cancellationToken);
    }

    private sealed record RetentionSourceIdentityIndex(
        IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord> ById,
        IReadOnlyDictionary<(string ProviderId, Guid ProviderAccountId, string ExternalIdHash), ProviderTrackIdentityRecord> Accounts,
        IReadOnlyDictionary<(string ProviderId, string ExternalIdHash), ProviderTrackIdentityRecord> Catalog);

    private static RetentionSourceIdentityIndex BuildRetentionSourceIdentityIndex(
        IEnumerable<ProviderTrackIdentityRecord> identities)
    {
        var materialized = identities.ToArray();
        var eligible = materialized.Where(identity =>
            (identity.Scope is ProviderIdentityScope.Catalog or ProviderIdentityScope.Account) &&
            (identity.Verification is ProviderIdentityVerification.Verified or ProviderIdentityVerification.Pinned));
        static ProviderTrackIdentityRecord SelectBest(IEnumerable<ProviderTrackIdentityRecord> candidates) => candidates
            .OrderByDescending(identity => identity.Verification == ProviderIdentityVerification.Pinned)
            .ThenByDescending(identity => identity.VerifiedAt)
            .ThenBy(identity => identity.Id)
            .First();

        var accounts = eligible
            .Where(identity => identity.Scope == ProviderIdentityScope.Account && identity.ProviderAccountId.HasValue)
            .GroupBy(identity => (
                ProviderId: identity.ProviderId.ToLowerInvariant(),
                ProviderAccountId: identity.ProviderAccountId!.Value,
                identity.ExternalIdHash))
            .ToDictionary(group => group.Key, group => SelectBest(group));
        var catalog = eligible
            .Where(identity => identity.Scope == ProviderIdentityScope.Catalog && !identity.ProviderAccountId.HasValue)
            .GroupBy(identity => (ProviderId: identity.ProviderId.ToLowerInvariant(), identity.ExternalIdHash))
            .ToDictionary(group => group.Key, group => SelectBest(group));
        return new(materialized.ToDictionary(identity => identity.Id), accounts, catalog);
    }

    private static ProviderTrackIdentityRecord? SelectRetentionSourceIdentity(
        ExternalMetadataSnapshotRecord external,
        RetentionSourceIdentityIndex index)
    {
        if (external.ProviderTrackIdentityId is { } linkedId &&
            index.ById.TryGetValue(linkedId, out var linked) &&
            TrackRouteProjector.MatchesSource(external, linked))
            return linked;

        if (external.ProviderAccountId is { } accountId &&
            index.Accounts.TryGetValue((external.ProviderId.ToLowerInvariant(), accountId, external.ExternalIdHash),
                out var account) &&
            TrackRouteProjector.MatchesSource(external, account))
            return account;

        return index.Catalog.TryGetValue((external.ProviderId.ToLowerInvariant(), external.ExternalIdHash),
            out var catalog) && TrackRouteProjector.MatchesSource(external, catalog) ? catalog : null;
    }

    private async Task<IReadOnlyList<string>> ResolveProviderOrderAsync(
        string sourceProviderId,
        IEnumerable<ProviderTrackIdentityRecord> identities,
        IEnumerable<ManualTrackOverrideLayers> overrides,
        Guid viewerUserId,
        BackendLibraryAccessContext access,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> fallback = new[] { sourceProviderId }
            .Concat(identities.Select(item => item.ProviderId))
            .Concat(overrides.Select(item => item.Effective?.TargetProviderId).OfType<string>())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (providerGateway == null && effectivePolicies != null)
        {
            var policy = await effectivePolicies.ResolveForUserAsync(viewerUserId, cancellationToken);
            fallback = policy.ApplyProviderAvailability(ProviderCapabilityKind.Streaming, fallback);
        }
        return providerGateway == null
            ? fallback
            : access.Context?.Actor is { } actor
                ? await providerGateway.GetPlayableProviderOrderAsync(actor, cancellationToken)
                : [];
    }

    private async Task<DurablePlaylistProjection> ProjectAsync(
        AllstarrDbContext database,
        PlaylistSourceSnapshotRecord snapshot,
        Guid viewerUserId,
        bool includeHistory,
        CancellationToken cancellationToken)
    {
        var ownerUserId = snapshot.OwnerUserId;
        var link = await database.PlaylistLinks.AsNoTracking()
            .SingleAsync(item => item.Id == snapshot.PlaylistLinkId &&
                                 item.OwnerUserId == ownerUserId &&
                                 item.ProviderAccountId == snapshot.ProviderAccountId,
                cancellationToken);
        var entries = await database.PlaylistSourceEntries.AsNoTracking()
            .Where(item => item.PlaylistSourceSnapshotId == snapshot.Id)
            .OrderBy(item => item.SourcePosition)
            .ToListAsync(cancellationToken);
        var externalIds = entries.Select(item => item.ExternalMetadataSnapshotId).ToArray();
        var external = await database.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => externalIds.Contains(item.Id) &&
                           item.OwnerUserId == ownerUserId &&
                           item.ProviderAccountId == link.ProviderAccountId &&
                           item.BackendInstanceId == link.TargetBackendInstanceId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var identityIds = external.Values
            .Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value)
            .ToArray();
        var externalHashes = external.Values
            .Select(item => item.ExternalIdHash)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var sourceIdentities = await database.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                           (identityIds.Contains(item.Id) ||
                            externalHashes.Contains(item.ExternalIdHash)))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var linkedSourceIdentities = external.Values
            .Where(item => item.ProviderTrackIdentityId is { } identityId &&
                           sourceIdentities.TryGetValue(identityId, out var identity) &&
                           TrackRouteProjector.MatchesSource(item, identity))
            .ToDictionary(item => item.Id, item => sourceIdentities[item.ProviderTrackIdentityId!.Value]);
        var sourceIdentityIndex = BuildRetentionSourceIdentityIndex(sourceIdentities.Values);
        var scopedSourceIdentities = external.Values
            .Select(item => (item.Id, Identity: linkedSourceIdentities.GetValueOrDefault(item.Id) ??
                SelectRetentionSourceIdentity(item, sourceIdentityIndex)))
            .Where(item => item.Identity != null)
            .ToDictionary(item => item.Id, item => item.Identity!);
        var canonicalIds = scopedSourceIdentities.Values
            .Select(item => item.CanonicalRecordingId)
            .Distinct()
            .ToArray();
        var identities = await database.ProviderTrackIdentities.AsNoTracking()
            .Where(item => canonicalIds.Contains(item.CanonicalRecordingId) &&
                           item.ResourceKind == ProviderResourceKind.Track &&
                           (item.Verification == ProviderIdentityVerification.Verified ||
                            item.Verification == ProviderIdentityVerification.Pinned))
            .ToListAsync(cancellationToken);
        var overrideRecords = await ManualTrackOverrides.LoadAsync(
            database, viewerUserId, external.Values.ToArray(), cancellationToken);
        var overrides = ManualTrackOverrides.Index(external.Values, overrideRecords, viewerUserId);
        var access = await libraryAccess.ResolveUserAsync(viewerUserId, cancellationToken);
        var publishedMatchIds = entries
            .Where(item => item.PublishedTrackMatchId.HasValue)
            .Select(item => item.PublishedTrackMatchId!.Value)
            .Distinct()
            .ToArray();
        var publishedMatches = await PlaylistMatchReads.WithoutLibraryCandidates(database.TrackMatches.AsNoTracking()
            .Where(item => publishedMatchIds.Contains(item.Id) &&
                           item.OwnerUserId == ownerUserId))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var matchedCanonicalIdsForIdentities = publishedMatches.Values
            .Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value)
            .Except(canonicalIds)
            .ToArray();
        if (matchedCanonicalIdsForIdentities.Length != 0)
        {
            var matchedIdentities = await database.ProviderTrackIdentities.AsNoTracking()
                .Where(item => matchedCanonicalIdsForIdentities.Contains(item.CanonicalRecordingId) &&
                               item.ResourceKind == ProviderResourceKind.Track &&
                               (item.Verification == ProviderIdentityVerification.Verified ||
                                item.Verification == ProviderIdentityVerification.Pinned))
                .ToListAsync(cancellationToken);
            identities = identities.Concat(matchedIdentities).ToList();
        }
        var providerOrder = await ResolveProviderOrderAsync(
            link.SourceProviderId, identities, overrides.Values, viewerUserId, access, cancellationToken);
        var providerPolicy = effectivePolicies == null ? null :
            await effectivePolicies.ResolveForUserAsync(viewerUserId, cancellationToken);
        var matchedCanonicalIds = publishedMatches.Values.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value).Concat(canonicalIds).Distinct().ToArray();
        var routes = await RouteLibraryAsync(database, access, link.TargetBackendInstanceId, link.TargetProtocol, cancellationToken);
        var recordingDurations = await database.CanonicalRecordings.AsNoTracking()
            .Where(item => matchedCanonicalIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.DurationMilliseconds, cancellationToken);
        var identityIndex = new RecordingProviderIdentities(identities);
        var entryMatches = entries.Select(entry => entry.PublishedTrackMatchId is { } matchId
            ? publishedMatches.GetValueOrDefault(matchId)
            : null).ToArray();
        DurablePlaylistEntryProjection Project(int index) => ProjectEntry(
            entries[index],
            external[entries[index].ExternalMetadataSnapshotId],
            scopedSourceIdentities,
            identityIndex,
            providerOrder,
            entryMatches[index],
            overrides,
            routes, providerPolicy, recordingDurations);
        var projectedEntries = await WithServiceRouteCandidatesAsync(database, entryMatches,
            Enumerable.Range(0, entries.Count).Select(Project).ToArray(), Project, cancellationToken);
        var projection = new DurablePlaylistProjection(link.Id, snapshot.Id, snapshot.SnapshotVersion, snapshot.Name,
            link.SourceProviderId, link.SourcePlaylistId, link.ProviderAccountId, link.TargetProtocol,
            link.TargetPlaylistId, snapshot.ArtworkReferenceKey, snapshot.RetrievedAt, null, null, projectedEntries)
        {
            Description = snapshot.Description,
            SourceEntries = entries.Select(entry => ProjectSourceEntry(entry,
                external[entry.ExternalMetadataSnapshotId], linkedSourceIdentities)).ToArray()
        };
        if (!includeHistory) return projection;
        return await WithHistoryAsync(database, link, snapshot, entries, external, projection with
        {
            ProjectionMode = link.ProjectionMode,
            LastMatchedAt = publishedMatches.Count == 0 ? null : publishedMatches.Values.Max(item => item.DecidedAt)
        }, cancellationToken);
    }

    // Adds what the last sync did and what changed since the version of the source before this one.
    private static async Task<DurablePlaylistProjection> WithHistoryAsync(
        AllstarrDbContext database, PlaylistLinkRecord link, PlaylistSourceSnapshotRecord snapshot,
        IReadOnlyList<PlaylistSourceEntryRecord> entries, IReadOnlyDictionary<Guid, ExternalMetadataSnapshotRecord> external,
        DurablePlaylistProjection projection, CancellationToken cancellationToken)
    {
        var ownerUserId = snapshot.OwnerUserId;
        var run = await database.PlaylistSyncRuns.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id &&
                           item.OwnerUserId == ownerUserId &&
                           item.PlaylistSourceSnapshotId == snapshot.Id &&
                           item.State != PlaylistSyncState.Pending &&
                           item.State != PlaylistSyncState.Running)
            .OrderByDescending(item => item.Generation)
            .FirstOrDefaultAsync(cancellationToken);
        var lastSuccessfulSyncAt = await database.PlaylistSyncRuns.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id &&
                           item.OwnerUserId == ownerUserId &&
                           (item.State == PlaylistSyncState.Succeeded ||
                            item.State == PlaylistSyncState.PartiallySucceeded))
            .OrderByDescending(item => item.CompletedAt)
            .Select(item => item.CompletedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var materializedCount = run == null
            ? 0
            : await database.PlaylistSyncEntryResults.AsNoTracking()
                .Where(item => item.PlaylistSyncRunId == run.Id &&
                               (item.Outcome == PlaylistEntryOutcome.Reused ||
                                item.Outcome == PlaylistEntryOutcome.Added ||
                                item.Outcome == PlaylistEntryOutcome.Reordered))
                .Select(item => item.PlaylistSourceEntryId)
                .Distinct()
                .CountAsync(cancellationToken);
        var latestSourceSnapshotVersion = await database.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id && item.OwnerUserId == ownerUserId)
            .MaxAsync(item => (int?)item.SnapshotVersion, cancellationToken)
            ?? snapshot.SnapshotVersion;
        var previousSnapshot = await database.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id &&
                           item.OwnerUserId == ownerUserId &&
                           item.PublishedAt.HasValue &&
                           item.ProviderAccountId == snapshot.ProviderAccountId &&
                           item.SnapshotVersion < snapshot.SnapshotVersion)
            .OrderByDescending(item => item.SnapshotVersion)
            .FirstOrDefaultAsync(cancellationToken);
        var previousEntries = previousSnapshot == null
            ? []
            : await database.PlaylistSourceEntries.AsNoTracking()
                .Where(item => item.PlaylistSourceSnapshotId == previousSnapshot.Id)
                .OrderBy(item => item.SourcePosition)
                .ToListAsync(cancellationToken);
        var previousExternalIds = previousEntries
            .Select(item => item.ExternalMetadataSnapshotId)
            .Distinct()
            .ToArray();
        var previousExternal = previousExternalIds.Length == 0
            ? new Dictionary<Guid, ExternalMetadataSnapshotRecord>()
            : await database.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => previousExternalIds.Contains(item.Id) &&
                               item.OwnerUserId == ownerUserId &&
                               item.ProviderAccountId == link.ProviderAccountId &&
                               item.BackendInstanceId == link.TargetBackendInstanceId)
                .ToDictionaryAsync(item => item.Id, cancellationToken);
        return projection with
        {
            CompletedAt = lastSuccessfulSyncAt,
            SyncState = run?.State,
            PlannedTargetTrackCount = run?.PlannedTargetTrackCount,
            PlannedTargetDurationMilliseconds = run?.PlannedTargetDurationMilliseconds,
            VerifiedTargetTrackCount = run?.VerifiedTargetTrackCount,
            VerifiedTargetDurationMilliseconds = run?.VerifiedTargetDurationMilliseconds,
            VerificationCode = run?.VerificationCode,
            VerifiedAt = run?.VerifiedAt,
            SyncFailureCode = run?.ConflictCode,
            RunId = run?.Id,
            Generation = run?.Generation,
            MaterializedCount = materializedCount,
            LatestSourceSnapshotVersion = latestSourceSnapshotVersion,
            Reconciliation = BuildReconciliation(entries, external, previousEntries, previousExternal,
                projection.Entries, materializedCount)
        };
    }

    private static DurablePlaylistReconciliation BuildReconciliation(
        IReadOnlyList<PlaylistSourceEntryRecord> entries,
        IReadOnlyDictionary<Guid, ExternalMetadataSnapshotRecord> external,
        IReadOnlyList<PlaylistSourceEntryRecord> previousEntries,
        IReadOnlyDictionary<Guid, ExternalMetadataSnapshotRecord> previousExternal,
        IReadOnlyList<DurablePlaylistEntryProjection> projected,
        int materializedCount)
    {
        var currentRows = entries.Select(item => (
            item.SourcePosition,
            External: external[item.ExternalMetadataSnapshotId],
            Metadata: ReadMetadata(external[item.ExternalMetadataSnapshotId].PayloadJson))).ToArray();
        var priorRows = previousEntries.Select(item => (
            item.SourcePosition,
            External: previousExternal[item.ExternalMetadataSnapshotId],
            Metadata: ReadMetadata(previousExternal[item.ExternalMetadataSnapshotId].PayloadJson))).ToArray();
        var added = new List<int>();
        var removed = new List<int>();
        var moved = new List<int>();
        var changed = new List<int>();
        foreach (var hash in currentRows.Select(item => item.External.ExternalIdHash)
                     .Concat(priorRows.Select(item => item.External.ExternalIdHash))
                     .Distinct(StringComparer.Ordinal))
        {
            var currentTracks = currentRows
                .Where(item => item.External.ExternalIdHash == hash)
                .OrderBy(item => item.SourcePosition)
                .ToArray();
            var priorTracks = priorRows
                .Where(item => item.External.ExternalIdHash == hash)
                .OrderBy(item => item.SourcePosition)
                .ToArray();
            var paired = Math.Min(currentTracks.Length, priorTracks.Length);
            var pairs = currentTracks.Take(paired).Zip(priorTracks.Take(paired)).ToArray();
            moved.AddRange(pairs
                .Where(pair => pair.First.SourcePosition != pair.Second.SourcePosition)
                .Select(pair => pair.First.SourcePosition));
            changed.AddRange(pairs
                .Where(pair => !SameMetadata(pair.First.Metadata, pair.Second.Metadata))
                .Select(pair => pair.First.SourcePosition));
            added.AddRange(currentTracks.Skip(paired).Select(item => item.SourcePosition));
            removed.AddRange(priorTracks.Skip(paired).Select(item => item.SourcePosition));
        }
        var duplicated = currentRows
            .GroupBy(item => item.External.ExternalIdHash, StringComparer.Ordinal)
            .SelectMany(group => group.OrderBy(item => item.SourcePosition).Skip(1))
            .Select(item => item.SourcePosition)
            .Order()
            .ToArray();
        var accepted = projected.Count(item =>
            item.MatchState is TrackMatchState.Accepted or TrackMatchState.Pinned);
        var tentative = projected.Count(item =>
            item.MatchState is TrackMatchState.Suggested or TrackMatchState.Ambiguous);
        var rejected = projected.Count(item => item.MatchState == TrackMatchState.Rejected);
        var unresolved = projected.Count - accepted - tentative - rejected;
        var playable = projected.Count(item => item.RouteKind != "unmatched");
        return new(
            entries.Count,
            entries.Count,
            entries.Count,
            entries.Count,
            entries.Count,
            accepted,
            tentative,
            rejected,
            unresolved,
            playable,
            materializedCount,
            projected.Count,
            added.Order().ToArray(),
            removed.Order().ToArray(),
            moved.Distinct().Order().ToArray(),
            duplicated,
            changed.Order().ToArray());
    }

    private static bool SameMetadata(EntryMetadata current, EntryMetadata prior) =>
        current.Title == prior.Title &&
        current.Artists.SequenceEqual(prior.Artists, StringComparer.Ordinal) &&
        current.Album == prior.Album &&
        current.Isrc == prior.Isrc &&
        current.DurationMilliseconds == prior.DurationMilliseconds;

    private static DurablePlaylistSourceEntryProjection ProjectSourceEntry(
        PlaylistSourceEntryRecord entry,
        ExternalMetadataSnapshotRecord external,
        IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord> linkedSourceIdentities)
    {
        var sourceExternalId = linkedSourceIdentities.GetValueOrDefault(external.Id)?.ExternalId;
        if (string.IsNullOrWhiteSpace(sourceExternalId) ||
            sourceExternalId.Equals(external.ExternalIdHash, StringComparison.Ordinal))
            sourceExternalId = null;
        return new(
            entry.SourcePosition,
            external.Id,
            new PlaylistSourceIdentity(
                external.ProviderId,
                external.ProviderAccountId,
                external.ExternalIdHash,
                external.ProviderRevision,
                external.SnapshotVersion,
                sourceExternalId),
            ReadSourceMetadata(external.PayloadJson))
        { SourceEntryId = entry.Id, SourceAddedAt = entry.SourceAddedAt };
    }

    // The identity columns a song's routes are chosen from (DurableProviderRouteSelector); a count reads no others.
    private static IQueryable<ProviderTrackIdentityRecord> RoutingColumns(IQueryable<ProviderTrackIdentityRecord> query) =>
        query.Select(item => new ProviderTrackIdentityRecord
        {
            Id = item.Id,
            CanonicalRecordingId = item.CanonicalRecordingId,
            ProviderId = item.ProviderId,
            ResourceKind = item.ResourceKind,
            Scope = item.Scope,
            ExternalId = item.ExternalId,
            Verification = item.Verification,
            VerificationMethod = item.VerificationMethod,
            DecisionVersion = item.DecisionVersion,
            VerifiedAt = item.VerifiedAt
        });

    // Routing reads a match's candidates only to tell whether the listener's rejection of a library copy still holds
    // for a match without a library copy (TrackMatchOverridePolicy.IsEffectiveRejection). A count reads them just for
    // songs with such a rejection instead of every unmatched song's candidate list.
    private static async Task WithRejectionCandidatesAsync(
        AllstarrDbContext database,
        IEnumerable<PlaylistSourceEntryRecord> entries,
        IReadOnlyList<TrackMatchRecord> matches,
        IReadOnlyDictionary<Guid, ManualTrackOverrideLayers> overrides,
        CancellationToken cancellationToken)
    {
        if (overrides.Count == 0) return;
        var withoutLibraryCopy = matches.Where(item => item.LibraryTrackId == null).ToDictionary(item => item.Id);
        var ids = entries.Where(entry => entry.PublishedTrackMatchId is { } id && withoutLibraryCopy.ContainsKey(id) &&
                RejectsLibraryCopy(overrides.GetValueOrDefault(entry.ExternalMetadataSnapshotId)?.Effective))
            .Select(entry => entry.PublishedTrackMatchId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return;
        var lists = await database.TrackMatches.AsNoTracking()
            .Where(item => EF.Parameter(ids).Contains(item.Id))
            .Select(item => new { item.Id, item.CandidateResultsJson })
            .ToArrayAsync(cancellationToken);
        foreach (var item in lists) withoutLibraryCopy[item.Id].CandidateResultsJson = item.CandidateResultsJson;
    }

    private static bool RejectsLibraryCopy(ManualTrackOverrideRecord? manual) =>
        manual?.Decision == ManualOverrideDecision.Reject && manual.LibraryTrackId.HasValue;

    // Library matches arrive without their candidate lists (PlaylistMatchReads.WithoutLibraryCandidates). A song whose
    // library match still plays from a service, because this listener cannot use the library copy, takes its length
    // from that list, so only those songs read it and are projected again.
    private static async Task<DurablePlaylistEntryProjection[]> WithServiceRouteCandidatesAsync(
        AllstarrDbContext database,
        IReadOnlyList<TrackMatchRecord?> matches,
        DurablePlaylistEntryProjection[] projected,
        Func<int, DurablePlaylistEntryProjection> project,
        CancellationToken cancellationToken)
    {
        var missing = Enumerable.Range(0, projected.Length)
            .Where(index => projected[index].RouteKind == "external" && matches[index] is { LibraryTrackId: not null })
            .ToArray();
        if (missing.Length == 0) return projected;
        var ids = missing.Select(index => matches[index]!.Id).Distinct().ToArray();
        var lists = await database.TrackMatches.AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.CandidateResultsJson })
            .ToDictionaryAsync(item => item.Id, item => item.CandidateResultsJson, cancellationToken);
        foreach (var index in missing)
        {
            var match = matches[index]!;
            match.CandidateResultsJson = lists.GetValueOrDefault(match.Id) ?? match.CandidateResultsJson;
            projected[index] = project(index);
        }
        return projected;
    }

    private static DurablePlaylistEntryProjection ProjectEntry(
        PlaylistSourceEntryRecord entry,
        ExternalMetadataSnapshotRecord external,
        IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord> sourceIdentities,
        IReadOnlyList<ProviderTrackIdentityRecord> identities,
        IReadOnlyList<string> providerOrder,
        TrackMatchRecord? match,
        IReadOnlyDictionary<Guid, ManualTrackOverrideLayers> overrides,
        TrackRouteLibrary library,
        EffectiveProviderPolicySnapshot? providerPolicy = null,
        IReadOnlyDictionary<Guid, long?>? recordingDurations = null, bool preferLocalCopies = true)
    {
        var route = RouteEntry(external, sourceIdentities, identities, providerOrder, match, overrides, library,
            providerPolicy, preferLocalCopies);
        var classification = route.Classification;
        var local = route.LibraryTrack;
        var backendItemId = local?.BackendItemId;
        var metadata = ReadMetadata(external.PayloadJson);
        var recordingDuration = route.CanonicalRecordingId is { } recordingId
            ? recordingDurations?.GetValueOrDefault(recordingId) : null;
        var primaryRoute = classification.PrimaryProviderRoute;
        var hasExternal = classification.RouteKind == TrackRouteKind.External;
        var matchedDuration = hasExternal ? TrackMatchTargetResolver.Create(route, match)?.DurationMilliseconds : null;
        var externalId = hasExternal
            ? primaryRoute!.ExternalId
            : external.ExternalIdHash;
        var routeKind = RouteKindName(route);
        return new(
            entry.SourcePosition,
            external.Id,
            externalId,
            metadata.Title,
            metadata.Artists,
            metadata.Album,
            metadata.Isrc,
            local?.DurationMilliseconds ?? matchedDuration ?? metadata.DurationMilliseconds ?? recordingDuration,
            local?.DurationMilliseconds.HasValue == true
                ? local.DurationProvenance ?? local.Protocol
                : matchedDuration.HasValue ? primaryRoute!.ProviderId
                : metadata.DurationMilliseconds.HasValue ? external.ProviderId : null,
            local?.DurationMilliseconds.HasValue == true
                ? local.DurationRetrievedAt ?? local.IndexedAt
                : matchedDuration.HasValue ? match?.DecidedAt
                : metadata.DurationMilliseconds.HasValue ? external.RetrievedAt : null,
            classification.ReviewState,
            backendItemId,
            routeKind,
            RouteProviderId(route),
            classification.ProviderRoutes)
        { SourceEntryId = entry.Id, CanonicalRecordingId = route.CanonicalRecordingId, SourceAddedAt = entry.SourceAddedAt };
    }

    // How one published song plays for this listener. Projected songs and the playlist list's counts both route through
    // here, so the list can't count a song differently from the opened playlist.
    private static TrackRouteProjection RouteEntry(
        ExternalMetadataSnapshotRecord external,
        IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord> sourceIdentities,
        IReadOnlyList<ProviderTrackIdentityRecord> identities,
        IReadOnlyList<string> providerOrder,
        TrackMatchRecord? match,
        IReadOnlyDictionary<Guid, ManualTrackOverrideLayers> overrides,
        TrackRouteLibrary library,
        EffectiveProviderPolicySnapshot? providerPolicy,
        bool preferLocalCopies) =>
        TrackRouteProjector.Project(external, match, overrides.GetValueOrDefault(external.Id)?.Effective,
            sourceIdentities.GetValueOrDefault(external.Id), library, identities, providerOrder, providerPolicy, preferLocalCopies);

    private static string RouteKindName(TrackRouteProjection route) => route.Classification.RouteKind switch
    {
        TrackRouteKind.Local => "local",
        TrackRouteKind.External => "external",
        _ => "unmatched"
    };

    private static string? RouteProviderId(TrackRouteProjection route) =>
        route.Classification.RouteKind == TrackRouteKind.Local
            ? route.LibraryTrack!.Protocol
            : route.Classification.PrimaryProviderRoute?.ProviderId;

    private static EntryMetadata ReadMetadata(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var artists = root.TryGetProperty("Artists", out var artistsValue) &&
                      artistsValue.ValueKind == JsonValueKind.Array
            ? artistsValue.EnumerateArray()
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!)
                .ToArray()
            : [];
        var duration = root.TryGetProperty("DurationMilliseconds", out var durationValue) &&
                       durationValue.ValueKind == JsonValueKind.Number &&
                       durationValue.TryGetInt64(out var milliseconds)
            ? milliseconds
            : root.TryGetProperty("durationMilliseconds", out durationValue) &&
              durationValue.ValueKind == JsonValueKind.Number &&
              durationValue.TryGetInt64(out milliseconds)
                ? milliseconds
                : root.TryGetProperty("durationSeconds", out durationValue) &&
                  durationValue.ValueKind == JsonValueKind.Number &&
                  durationValue.TryGetDouble(out var seconds)
                    ? (long?)Math.Round(seconds * 1000d)
                    : null;
        return new(
            root.TryGetProperty("Title", out var title) ? title.GetString() ?? "Unknown" : "Unknown",
            artists,
            root.TryGetProperty("Album", out var album) ? album.GetString() : null,
            root.TryGetProperty("Isrc", out var isrc) ? isrc.GetString() : null,
            duration);
    }

    private static readonly JsonSerializerOptions SourceMetadataJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static PlaylistSourceMetadata ReadSourceMetadata(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<PlaylistSourceMetadata>(payload, SourceMetadataJson) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private sealed record EntryMetadata(
        string Title,
        IReadOnlyList<string> Artists,
        string? Album,
        string? Isrc,
        long? DurationMilliseconds);
}
