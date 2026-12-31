using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Playlists.Targets;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed record VirtualPlaylistTrack(
    int SourcePosition,
    string BackendItemId,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    long? DurationMilliseconds,
    string? CoverArtReference,
    TrackMatchState MatchState,
    string? SourceProviderId = null,
    string? SourceExternalId = null,
    TrackRouteKind RouteKind = TrackRouteKind.Local,
    string? RouteProviderId = null,
    string? RouteExternalId = null,
    PlaylistSourceIdentity? SourceIdentity = null,
    PlaylistSourceMetadata? SourceMetadata = null,
    string? NativePlaylistEntryId = null,
    string? NativeEntryJson = null,
    Guid? SourceEntryId = null)
{
    public string? OriginalItemId { get; init; }
    public int? PlaybackExplicitContentLyrics { get; init; }
    // Why a mix picked this song ("Played 12 times lately").
    public string? Reason { get; init; }
    // When the service says this entry joined the synced playlist; unknown for songs added on the media server.
    public DateTimeOffset? SourceAddedAt { get; init; }
}

public sealed record VirtualPlaylistReadModel(
    string ProtocolId,
    Guid LinkId,
    Guid SnapshotId,
    string Name,
    string? Description,
    string? ArtworkReferenceKey,
    string SourceProviderId,
    string SourcePlaylistId,
    string SourceRevision,
    PlaylistLinkMode Mode,
    IReadOnlyList<VirtualPlaylistTrack> Tracks,
    PlaylistProjectionMode ProjectionMode = PlaylistProjectionMode.Resolved,
    string? TargetPlaylistId = null)
{
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UnixEpoch;
    public DateTimeOffset? UpdatedAt { get; init; }
    public int? SummaryTrackCount { get; init; }
    public long? SummaryDurationMilliseconds { get; init; }
    public int TrackCount => SummaryTrackCount ?? Tracks.Count;
    public long DurationMilliseconds => SummaryDurationMilliseconds ?? Tracks.Sum(track => track.DurationMilliseconds ?? 0);
    public string? BackendOwner { get; init; }
    public bool? BackendPublic { get; init; }
    public MixCoverInput? MixCover { get; init; }
    // A cover that is the service's own artwork is read with its owner's service account, so the owner is kept only
    // when the owner is the one reading the playlist. Anyone else gets no owner and the service is never asked.
    public Guid? CoverOwner { get; init; }
    // Yours, Feed or Followed for synced playlists, Mix for Allstarr's own mixes, Smart for smart playlists.
    public string? PlaylistKind { get; init; }
    public MixDetails? Mix { get; init; }

    public const string MixKind = "Mix";
    public const string SmartKind = "Smart";

    // Mixes and smart playlists are Allstarr's own: apps play them but can't change or delete them.
    public bool IsAllstarrReadOnly() => PlaylistKind is MixKind or SmartKind;

    // The owner whose service account may read this cover for the listener making the request.
    public Guid? CoverOwnerFor(ProtocolExecutionContext context) =>
        CoverOwner is { } owner && context.Actor?.EffectiveUserId == owner ? owner : null;
}

// What apps show for a mix published as a playlist: its kind (daily-1, discover-weekly, external…), its section on
// For you, the service a synced mix comes from, and when its songs last changed.
public sealed record MixDetails(string Kind, string Section, string? Source, DateTimeOffset? UpdatedAt);

public interface IPlaylistVirtualizationService
{
    Task<IReadOnlyList<VirtualPlaylistReadModel>> ListAsync(
        ProtocolExecutionContext context,
        CancellationToken cancellationToken = default);

    Task<VirtualPlaylistReadModel?> ReadAsync(
        ProtocolExecutionContext context,
        string protocolId,
        CancellationToken cancellationToken = default);

    Task<VirtualPlaylistReadModel?> ReadAsync(
        ProtocolExecutionContext context,
        string protocolId,
        PlaylistProjectionMode projectionMode,
        CancellationToken cancellationToken = default);

    Task<VirtualPlaylistReadModel?> ReadBySourceAsync(
        ProtocolExecutionContext context,
        string sourceProviderId,
        string sourcePlaylistId,
        CancellationToken cancellationToken = default);

    /// <summary>Changes whenever the media server's own copy of a playlist or its owner's side of it does; null when there is no
    /// such copy, or it can't be told.</summary>
    Task<string?> TargetRevisionAsync(ProtocolExecutionContext context, string protocolId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// Reads immutable provider playlist summaries and projects tracks for individual protocol reads.
/// This is deliberately read-only: virtual and hybrid reads never create or mutate a backend playlist.
/// </summary>
public sealed class PlaylistVirtualizationService(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    DurablePlaylistProjectionReader projections,
    IBackendLibraryAccessResolver libraryAccess,
    IBackendPlaylistTargetResolver? targets = null,
    PersonalMixService? personalMixes = null,
    Smart.SmartPlaylistService? smartPlaylists = null) : IPlaylistVirtualizationService
{
    public const string IdPrefix = "allstarr-vpl-";
    public const string UnresolvedItemPrefix = "allstarr-unresolved-";

    public static string CreateProtocolId(Guid linkId) => $"{IdPrefix}{linkId:N}";

    public static bool IsUnresolvedItemId(string? value) =>
        value?.StartsWith(UnresolvedItemPrefix, StringComparison.OrdinalIgnoreCase) == true;

    public static bool TryParseProtocolId(string? value, out Guid linkId)
    {
        linkId = default;
        return value?.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase) == true &&
               Guid.TryParseExact(value[IdPrefix.Length..], "N", out linkId);
    }

    public async Task<IReadOnlyList<VirtualPlaylistReadModel>> ListAsync(
        ProtocolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Actor == null) return [];

        if (context.Protocol == ProtocolKind.Jellyfin)
            return await ListSummariesAsync(context, cancellationToken);
        if (personalMixes != null) await personalMixes.RepairExternalAppsAsync(context, cancellationToken);
        var actor = context.Actor;
        Guid[] linkIds;
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            linkIds = await db.PlaylistLinks.AsNoTracking()
                .Where(item =>
                    (item.OwnerUserId == actor.EffectiveUserId || item.TargetPlaylistId != null) &&
                    item.TargetBackendInstanceId == context.BackendInstanceId &&
                    (context.Protocol == ProtocolKind.Jellyfin
                        ? item.TargetProtocol == "jellyfin"
                        : item.TargetProtocol == "subsonic" ||
                          item.TargetProtocol == "opensubsonic" ||
                          item.TargetProtocol == "navidrome") &&
                    item.Enabled &&
                    (item.Mode == PlaylistLinkMode.Virtual || item.Mode == PlaylistLinkMode.Hybrid ||
                     context.Protocol == ProtocolKind.Jellyfin))
                .OrderBy(item => item.CreatedAt)
                .Select(item => item.Id)
                .ToArrayAsync(cancellationToken);
        }

        var result = new List<VirtualPlaylistReadModel>(linkIds.Length);
        // ponytail: one scoped read per visible link; batch only if measured browse latency requires it.
        foreach (var linkId in linkIds)
        {
            var playlist = await ReadAsync(context, CreateProtocolId(linkId), cancellationToken);
            if (playlist != null) result.Add(playlist);
        }
        if (personalMixes != null) result.AddRange(await personalMixes.PublishedAsync(context, cancellationToken));
        if (smartPlaylists != null) result.AddRange(await smartPlaylists.PublishedAsync(context, cancellationToken));
        return result;
    }

    internal async Task<IReadOnlyList<VirtualPlaylistReadModel>> ListSummariesAsync(
        ProtocolExecutionContext context, CancellationToken token, IReadOnlySet<string>? visibleTargetIds = null)
    {
        if (context.Actor?.EffectiveUserId is not { } owner) return [];
        if (personalMixes != null) await personalMixes.RepairExternalAppsAsync(context, token);
        await using var db = await contextFactory.CreateDbContextAsync(token);
        if (!await db.Users.AsNoTracking().AnyAsync(user => user.Id == owner && user.Enabled &&
            user.BackendType == "jellyfin" && user.BackendInstanceId == context.BackendInstanceId &&
            user.BackendPrincipalId == context.VerifiedBackendPrincipalId, token)) return [];
        var links = await db.PlaylistLinks.AsNoTracking().Where(link => (link.OwnerUserId == owner || link.TargetPlaylistId != null) &&
            link.TargetBackendInstanceId == context.BackendInstanceId && link.TargetProtocol == "jellyfin" && link.Enabled &&
            (link.Mode == PlaylistLinkMode.Virtual || link.Mode == PlaylistLinkMode.Hybrid ||
             link.Mode == PlaylistLinkMode.Materialized && link.TargetPlaylistId != null))
            .OrderBy(link => link.CreatedAt).ToArrayAsync(token);
        var authorizedLinks = new List<PlaylistLinkRecord>();
        var authorizedTargetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hidden = personalMixes == null ? null : await personalMixes.HiddenExternalAsync(context, links, token);
        foreach (var link in links)
        {
            if (hidden?.Contains(link.Id) == true) continue;
            if (link.TargetPlaylistId != null)
            {
                if (visibleTargetIds != null)
                {
                    if (!visibleTargetIds.Contains(link.TargetPlaylistId)) continue;
                }
                else
                {
                    if (targets == null) continue;
                    try
                    {
                        var read = await targets.Resolve(link.TargetProtocol).ReadAsync(new(link.TargetBackendInstanceId,
                            context.VerifiedBackendPrincipalId, link.OwnerUserId == owner ? link.TargetCredentialReferenceId?.ToString() : null),
                            link.TargetPlaylistId, token);
                        if (!read.IsSuccess || read.Value == null) continue;
                    }
                    catch (UnauthorizedAccessException) { continue; }
                }
                authorizedTargetIds.Add(link.TargetPlaylistId);
            }
            authorizedLinks.Add(link);
        }
        // A list shows each playlist's size and length, not where its songs play from. Looking for a library copy of every
        // song in every playlist made the first list after a restart take seconds, so only an opened playlist looks.
        var publishedProjections = await projections.ReadByLinkIdsAsync(null,
            authorizedLinks.Select(link => link.Id).ToArray(), token, owner, preferLocalCopies: false);
        var snapshotIds = publishedProjections.Values.Select(item => item.SnapshotId).ToArray();
        var snapshots = await db.PlaylistSourceSnapshots.AsNoTracking().Where(item => snapshotIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, token);
        var kinds = await PlaylistSourceKinds.LatestAsync(db, authorizedLinks.Select(link => link.Id).ToArray(), token);
        var result = new List<VirtualPlaylistReadModel>();
        foreach (var link in authorizedLinks)
        {
            if (!publishedProjections.TryGetValue(link.Id, out var projection)) continue;
            if (PersonalMixService.IsExternalLink(link) || link.ProjectionMode == PlaylistProjectionMode.Target)
            {
                var playlist = await ReadCoreAsync(context, CreateProtocolId(link.Id), null, token, projection, authorizedTargetIds);
                if (playlist != null) result.Add(playlist with
                {
                    PlaylistKind = PlaylistSourceKinds.Label(kinds.GetValueOrDefault(link.Id)),
                    SummaryTrackCount = playlist.TrackCount,
                    SummaryDurationMilliseconds = playlist.DurationMilliseconds,
                    Tracks = []
                });
                continue;
            }
            var durations = projection.Entries.ToDictionary(item => item.Position, ResolvedDurationMilliseconds);
            var source = link.ProjectionMode == PlaylistProjectionMode.Source;
            var snapshot = snapshots[projection.SnapshotId];
            result.Add(new(CreateProtocolId(link.Id), link.Id, snapshot.Id,
                DisplayName(link.SourceProviderId, projection.Name), projection.Description, projection.ArtworkReferenceKey,
                link.SourceProviderId, link.SourcePlaylistId, snapshot.ProviderRevision, link.Mode, [], link.ProjectionMode, link.TargetPlaylistId)
            {
                CreatedAt = link.CreatedAt,
                UpdatedAt = snapshot.PublishedAt,
                PlaylistKind = PlaylistSourceKinds.Label(kinds.GetValueOrDefault(link.Id)),
                SummaryTrackCount = source ? projection.SourceEntries.Count : projection.Entries.Count,
                SummaryDurationMilliseconds = source
                    ? projection.SourceEntries.Sum(item => item.Metadata.DurationMilliseconds ?? durations.GetValueOrDefault(item.Position) ?? 0)
                    : durations.Values.Sum(item => item ?? 0)
            });
        }
        if (personalMixes != null) result.AddRange(await personalMixes.PublishedAsync(context, token, summariesOnly: true));
        if (smartPlaylists != null) result.AddRange(await smartPlaylists.PublishedAsync(context, token, summariesOnly: true));
        return result;
    }

    internal async Task<int> CountAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        if (context.Actor?.EffectiveUserId is not { } owner) return 0;
        if (personalMixes != null) await personalMixes.RepairExternalAppsAsync(context, token);
        await using var db = await contextFactory.CreateDbContextAsync(token);
        if (!await db.Users.AsNoTracking().AnyAsync(user => user.Id == owner && user.Enabled &&
            user.BackendType == "jellyfin" && user.BackendInstanceId == context.BackendInstanceId &&
            user.BackendPrincipalId == context.VerifiedBackendPrincipalId, token)) return 0;
        // A count has no native rows to overlay; only standalone published playlists are added.
        var links = await db.PlaylistLinks.AsNoTracking().Where(link => link.OwnerUserId == owner &&
            link.TargetBackendInstanceId == context.BackendInstanceId && link.TargetProtocol == "jellyfin" &&
            link.Enabled && link.TargetPlaylistId == null &&
            (link.Mode == PlaylistLinkMode.Virtual || link.Mode == PlaylistLinkMode.Hybrid) &&
            db.PlaylistSourceSnapshots.Any(snapshot => snapshot.PlaylistLinkId == link.Id &&
                snapshot.OwnerUserId == owner && snapshot.PublishedAt.HasValue))
            .ToArrayAsync(token);
        var count = 0;
        var hidden = personalMixes == null ? null : await personalMixes.HiddenExternalAsync(context, links, token);
        foreach (var link in links)
        {
            if (link.ProjectionMode == PlaylistProjectionMode.Target) continue;
            if (hidden == null ? PersonalMixService.IsExternalLink(link) : hidden.Contains(link.Id)) continue;
            count++;
        }
        return count + (personalMixes == null ? 0 : await personalMixes.PublishedCountAsync(context, token)) +
            (smartPlaylists == null ? 0 : (await smartPlaylists.PublishedAsync(context, token, summariesOnly: true)).Count);
    }

    public static string DisplayName(string provider, string name)
    {
        if (provider.Equals("listenbrainz", StringComparison.OrdinalIgnoreCase))
            foreach (var title in new[] { "Weekly Jams", "Weekly Exploration" })
                if (name.Equals(title, StringComparison.OrdinalIgnoreCase) || name.StartsWith(title + " for ", StringComparison.OrdinalIgnoreCase)) return title;
        return name;
    }

    public Task<VirtualPlaylistReadModel?> ReadAsync(
        ProtocolExecutionContext context,
        string protocolId,
        CancellationToken cancellationToken = default) =>
        ReadCoreAsync(context, protocolId, null, cancellationToken);

    public Task<VirtualPlaylistReadModel?> ReadAsync(
        ProtocolExecutionContext context,
        string protocolId,
        PlaylistProjectionMode projectionMode,
        CancellationToken cancellationToken = default) =>
        ReadCoreAsync(context, protocolId, projectionMode, cancellationToken);

    public async Task<string?> TargetRevisionAsync(ProtocolExecutionContext context, string protocolId, CancellationToken cancellationToken)
    {
        if (context.Actor == null || targets == null) return null;
        var virtualId = TryParseProtocolId(protocolId, out var linkId);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (await CandidateLinksAsync(db, context, context.Actor.EffectiveUserId, virtualId ? linkId : null, protocolId, cancellationToken)
            is not [{ TargetPlaylistId: { Length: > 0 } target } link]) return null;
        var revision = await targets.Resolve(link.TargetProtocol).ReadRevisionAsync(TargetContext(context, link), target, cancellationToken);
        return revision == null ? null : $"{revision}:{db.FeedReadPlaylistRevisionOf(link.OwnerUserId)}";
    }

    private static BackendPlaylistTargetContext TargetContext(ProtocolExecutionContext context, PlaylistLinkRecord link) =>
        new(link.TargetBackendInstanceId, context.VerifiedBackendPrincipalId,
            link.OwnerUserId == context.Actor?.EffectiveUserId ? link.TargetCredentialReferenceId?.ToString() : null);

    private async Task<VirtualPlaylistReadModel?> ReadCoreAsync(
        ProtocolExecutionContext context,
        string protocolId,
        PlaylistProjectionMode? projectionMode,
        CancellationToken cancellationToken,
        DurablePlaylistProjection? publishedProjection = null,
        IReadOnlySet<string>? visibleTargetIds = null)
    {
        try
        {
            return await ReadPlaylistAsync(context, protocolId, projectionMode, cancellationToken, publishedProjection, visibleTargetIds);
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    private async Task<VirtualPlaylistReadModel?> ReadPlaylistAsync(
        ProtocolExecutionContext context,
        string protocolId,
        PlaylistProjectionMode? projectionMode,
        CancellationToken cancellationToken,
        DurablePlaylistProjection? publishedProjection,
        IReadOnlySet<string>? visibleTargetIds)
    {
        ArgumentNullException.ThrowIfNull(context);
        var virtualId = TryParseProtocolId(protocolId, out var linkId);
        if (context.Actor == null || string.IsNullOrWhiteSpace(protocolId) ||
            !virtualId && context.Protocol != ProtocolKind.Jellyfin)
            return null;

        var actor = context.Actor;
        if (personalMixes != null) await personalMixes.RepairExternalAppsAsync(context, cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (await CandidateLinksAsync(db, context, actor.EffectiveUserId, virtualId ? linkId : null, protocolId, cancellationToken) is not { } selected)
            return null;
        if (selected.Length == 0 && virtualId && (personalMixes != null || smartPlaylists != null))
            return (personalMixes == null ? null : (await personalMixes.PublishedAsync(context, cancellationToken, linkId)).SingleOrDefault(item => item.LinkId == linkId))
                ?? (smartPlaylists == null ? null : (await smartPlaylists.PublishedAsync(context, cancellationToken, linkId)).SingleOrDefault(item => item.LinkId == linkId));
        if (selected.Length != 1) return null;
        var link = selected[0];
        var externalMix = PersonalMixService.IsExternalLink(link);
        if (personalMixes == null ? externalMix :
            !await personalMixes.IsExternalVisibleAsync(context, link, cancellationToken)) return null;
        var targetContext = TargetContext(context, link);
        BackendPlaylistSnapshot? authorizedTarget = null;
        Task<BackendLibraryAccess>? accessRead = null;
        if (!string.IsNullOrWhiteSpace(link.TargetPlaylistId) &&
            (visibleTargetIds?.Contains(link.TargetPlaylistId) != true ||
             (projectionMode ?? link.ProjectionMode) == PlaylistProjectionMode.Target))
        {
            if (targets == null) return null;
            // Library permissions can need their own media server call; it runs while the playlist itself is read.
            accessRead = libraryAccess.ResolveAsync(context, cancellationToken);
            var read = await targets.Resolve(link.TargetProtocol).ReadAsync(targetContext, link.TargetPlaylistId, cancellationToken);
            if (!read.IsSuccess || read.Value == null) return null;
            authorizedTarget = read.Value;
        }
        else if (string.IsNullOrWhiteSpace(link.TargetPlaylistId) && link.OwnerUserId != actor.EffectiveUserId) return null;

        var projection = publishedProjection ?? await projections.ReadByLinkIdAsync(
            link.OwnerUserId, link.Id, cancellationToken, actor.EffectiveUserId, includeHistory: false);
        if (projection == null) return null;
        var selectedMode = projectionMode ?? link.ProjectionMode;
        // A playlist the listener already had is still theirs: it keeps the name they gave it, and the songs they put
        // in it themselves stay in view after the source's songs.
        var own = selectedMode == PlaylistProjectionMode.Resolved && link.DestinationMode == PlaylistDestinationMode.Existing &&
            link.PreserveManualEntries && !string.IsNullOrWhiteSpace(link.TargetPlaylistId) &&
            !externalMix;
        if (own && authorizedTarget == null && targets != null)
        {
            var mine = await targets.Resolve(link.TargetProtocol).ReadAsync(targetContext, link.TargetPlaylistId!, cancellationToken);
            if (mine.IsSuccess) authorizedTarget = mine.Value;
        }
        var snapshot = await db.PlaylistSourceSnapshots.AsNoTracking()
            .SingleAsync(item => item.Id == projection.SnapshotId, cancellationToken);
        var targetSnapshot = selectedMode == PlaylistProjectionMode.Target ? authorizedTarget : null;
        if (selectedMode == PlaylistProjectionMode.Target && targetSnapshot == null) return null;
        var access = await (accessRead ?? libraryAccess.ResolveAsync(context, cancellationToken));
        var entries = own && authorizedTarget != null
            ? await WithListenerCopiesAsync(db, context, access, link, projection.Entries, authorizedTarget, cancellationToken)
            : projection.Entries;
        var backendIds = entries
            .Where(item => item.RouteKind == "local" && item.BackendItemId != null)
            .Select(item => item.BackendItemId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var localCopies = await LibraryTrackAccess.Query(db, context, access)
            .Where(item => item.BackendInstanceId == link.TargetBackendInstanceId && backendIds.Contains(item.BackendItemId))
            .OrderBy(item => item.BackendLibraryId).ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var libraryTracks = localCopies.DistinctBy(item => item.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(item => item.BackendItemId, StringComparer.Ordinal);
        IReadOnlyDictionary<string, BackendPlaylistMember>? nativeItems = null;
        if (selectedMode == PlaylistProjectionMode.Resolved &&
            context.Protocol == ProtocolKind.Subsonic &&
            link.TargetProtocol is "subsonic" or "opensubsonic" or "navidrome" &&
            backendIds.Length > 0)
        {
            if (backendIds.Any(id => !libraryTracks.ContainsKey(id)) || targets == null) return null;
            nativeItems = await ReadNativeItemsAsync(targets.Resolve(link.TargetProtocol), targetContext, backendIds, cancellationToken);
            if (nativeItems == null) return null;
        }
        var sourceByPosition = projection.SourceEntries.ToDictionary(item => item.Position);
        var resolvedTracks = entries
            .Select(item => ToResolvedVirtualTrack(item, libraryTracks, link.SourceProviderId, nativeItems,
                sourceByPosition.GetValueOrDefault(item.Position)?.Metadata,
                sourceByPosition.GetValueOrDefault(item.Position)?.Identity.ExternalId))
            .ToArray();
        var resolvedByPosition = resolvedTracks.ToDictionary(item => item.SourcePosition);
        var sourceTracks = projection.SourceEntries
            .Select(item => ToSourceVirtualTrack(
                item,
                resolvedByPosition.GetValueOrDefault(item.Position)))
            .ToArray();
        var targetTracks = targetSnapshot == null
            ? null
            : ToTargetVirtualTracks(targetSnapshot);
        var tracks = PlaylistProjectionSelector.Select(selectedMode, sourceTracks, resolvedTracks, targetTracks);
        if (tracks == null) return null;
        if (own && authorizedTarget != null)
            tracks = await WithListenerSongsAsync(db, context, access, link.TargetBackendInstanceId, authorizedTarget, tracks, cancellationToken);
        var name = targetSnapshot != null ? targetSnapshot.Name : own && authorizedTarget != null ? authorizedTarget.Name : projection.Name;
        var description = targetSnapshot == null ? projection.Description : targetSnapshot.Description;
        var artwork = targetSnapshot == null
            ? projection.ArtworkReferenceKey
            : targetSnapshot.ArtworkReference;
        if (context.Protocol == ProtocolKind.Jellyfin && authorizedTarget?.ArtworkReference is { } nativeArtwork)
            artwork = nativeArtwork;
        var kind = PlaylistSourceKinds.Label((await PlaylistSourceKinds.LatestAsync(db, [link.Id], cancellationToken)).GetValueOrDefault(link.Id));
        var result = Model(link, snapshot, DisplayName(link.SourceProviderId, name), description, artwork, tracks, selectedMode) with
        {
            PlaylistKind = kind,
            BackendOwner = link.Mode == PlaylistLinkMode.Virtual ? null : authorizedTarget?.Owner,
            BackendPublic = link.Mode == PlaylistLinkMode.Virtual ? null : authorizedTarget?.IsPublic
        };
        return externalMix && personalMixes != null
            ? await WithExternalMixAsync(personalMixes, context, link, result, publishedProjection == null ? projection : null, cancellationToken)
            : result;
    }

    // The enabled playlists this id names for the listener, their own before anyone else's; null when they may not read any.
    private static async Task<PlaylistLinkRecord[]?> CandidateLinksAsync(AllstarrDbContext db, ProtocolExecutionContext context,
        Guid? userId, Guid? linkId, string targetPlaylistId, CancellationToken cancellationToken)
    {
        var backendType = context.Protocol.ToString().ToLowerInvariant();
        if (!await db.Users.AsNoTracking().AnyAsync(user => user.Id == userId && user.Enabled &&
                user.BackendType == backendType && user.BackendInstanceId == context.BackendInstanceId &&
                user.BackendPrincipalId == context.VerifiedBackendPrincipalId, cancellationToken))
            return null;
        var links = await db.PlaylistLinks.AsNoTracking().Where(item =>
            (linkId != null ? item.Id == linkId : item.TargetPlaylistId == targetPlaylistId) &&
            (item.OwnerUserId == userId || item.TargetPlaylistId != null) &&
            item.TargetBackendInstanceId == context.BackendInstanceId &&
            (context.Protocol == ProtocolKind.Jellyfin
                ? item.TargetProtocol == "jellyfin"
                : item.TargetProtocol == "subsonic" || item.TargetProtocol == "opensubsonic" || item.TargetProtocol == "navidrome") &&
            item.Enabled && (item.Mode == PlaylistLinkMode.Virtual || item.Mode == PlaylistLinkMode.Hybrid ||
                context.Protocol == ProtocolKind.Jellyfin)).ToArrayAsync(cancellationToken);
        var owned = links.Where(item => item.OwnerUserId == userId).ToArray();
        return owned.Length > 0 ? owned : links;
    }

    private static VirtualPlaylistReadModel Model(PlaylistLinkRecord link, PlaylistSourceSnapshotRecord snapshot, string name,
        string? description, string? artwork, IReadOnlyList<VirtualPlaylistTrack> tracks, PlaylistProjectionMode mode)
    {
        var externalMix = PersonalMixService.IsExternalLink(link);
        return new(CreateProtocolId(link.Id), link.Id, snapshot.Id, name, description, artwork, link.SourceProviderId,
            link.SourcePlaylistId, snapshot.ProviderRevision, link.Mode, tracks, mode, link.TargetPlaylistId)
        {
            CreatedAt = link.CreatedAt,
            UpdatedAt = snapshot.PublishedAt,
            MixCover = externalMix
                ? new(link.Id.ToString(), snapshot.SnapshotVersion, "external", Source: link.SourceProviderId,
                    SourcePlaylistId: link.SourcePlaylistId, Name: name, Count: tracks.Count) : null,
            Mix = externalMix
                ? new("external", "yourServices", link.SourceProviderId, snapshot.PublishedAt) : null
        };
    }

    // Null when the media server doesn't answer for each of the ids exactly once.
    private static async Task<IReadOnlyDictionary<string, BackendPlaylistMember>?> ReadNativeItemsAsync(
        IBackendPlaylistTarget target, BackendPlaylistTargetContext context, string[] backendIds, CancellationToken cancellationToken)
    {
        var nativeResult = await target.ReadItemsAsync(context, backendIds, cancellationToken);
        if (!nativeResult.IsSuccess || nativeResult.Value == null) return null;
        var hydrated = new Dictionary<string, BackendPlaylistMember>(StringComparer.Ordinal);
        foreach (var member in nativeResult.Value)
            if (!hydrated.TryAdd(member.BackendItemId, member)) return null;
        return backendIds.All(hydrated.ContainsKey) ? hydrated : null;
    }

    // Each source song shown stands for its one entry in the playlist; any other copy is the listener's and comes after.
    private static async Task<IReadOnlyList<VirtualPlaylistTrack>> WithListenerSongsAsync(AllstarrDbContext db, ProtocolExecutionContext context,
        BackendLibraryAccess access, string backendInstanceId, BackendPlaylistSnapshot target, IReadOnlyList<VirtualPlaylistTrack> tracks,
        CancellationToken cancellationToken)
    {
        var shown = tracks.Where(item => item.RouteKind == TrackRouteKind.Local)
            .GroupBy(item => Key(item.BackendItemId), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, _ => 1, StringComparer.Ordinal);
        var added = ToTargetVirtualTracks(target).Where(item =>
        {
            var key = Key(item.BackendItemId);
            if (shown.GetValueOrDefault(key) == 0) return true;
            shown[key]--;
            return false;
        }).ToArray();
        if (added.Length == 0) return tracks;
        // A song the media server no longer has may linger in its playlist; it is not a song to show.
        var gone = LibraryTrackRecord.Gone;
        var missing = (await db.LibraryTracks.AsNoTracking()
            .Where(item => item.BackendInstanceId == backendInstanceId && item.IndexedAt == gone)
            .Select(item => item.BackendItemId).Distinct().ToListAsync(cancellationToken)).Select(Key).ToHashSet(StringComparer.Ordinal);
        added = added.Where(item => !missing.Contains(Key(item.BackendItemId))).ToArray();
        // The playlist names these songs only by id, so the dashboard shows what the library index calls them.
        var addedIds = added.SelectMany(item => Guid.TryParse(item.BackendItemId, out var id)
            ? new[] { item.BackendItemId, id.ToString("N"), id.ToString("D") } : [item.BackendItemId])
            .Distinct(StringComparer.Ordinal).ToArray();
        var addedCopies = (await LibraryTrackAccess.Query(db, context, access)
            .Where(item => item.BackendInstanceId == backendInstanceId && addedIds.Contains(item.BackendItemId))
            .OrderBy(item => item.BackendLibraryId).ThenBy(item => item.Id)
            .ToListAsync(cancellationToken))
            .GroupBy(item => Key(item.BackendItemId), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var next = tracks.Count;
        return tracks.Concat(added.Select((item, index) =>
            addedCopies.TryGetValue(Key(item.BackendItemId), out var copy)
                ? item with
                {
                    SourcePosition = next + index,
                    Title = copy.Title,
                    Artist = string.IsNullOrWhiteSpace(copy.Artist) ? item.Artist : copy.Artist,
                    Album = copy.Album,
                    AlbumArtist = copy.AlbumArtist,
                    DurationMilliseconds = item.DurationMilliseconds ?? copy.DurationMilliseconds,
                    CoverArtReference = copy.CoverArtReference
                }
                : item with { SourcePosition = next + index })).ToArray();
    }

    // A service's mix without the songs the listener filters out. Only an opened mix reads its cover.
    private static async Task<VirtualPlaylistReadModel> WithExternalMixAsync(PersonalMixService mixes, ProtocolExecutionContext context,
        PlaylistLinkRecord link, VirtualPlaylistReadModel result, DurablePlaylistProjection? opened, CancellationToken cancellationToken)
    {
        result = await mixes.FilterExternalTracksAsync(context, result, cancellationToken);
        var seen = new HashSet<(TrackRouteKind Kind, string? Provider, string Id)>();
        var uniqueTracks = result.Tracks.Where(track => track.RouteKind switch
        {
            TrackRouteKind.Local => seen.Add((track.RouteKind, null, track.BackendItemId)),
            TrackRouteKind.External when track.RouteProviderId != null && track.RouteExternalId != null =>
                seen.Add((track.RouteKind, track.RouteProviderId, track.RouteExternalId)),
            _ => true
        }).ToArray();
        var cover = result.MixCover is { } current ? current with { Count = uniqueTracks.Length } : null;
        if (opened != null)
        {
            cover = MixCoverInput.From(await mixes.GetCoverAsync(
                link.OwnerUserId, link.Id, cancellationToken, opened));
            if (cover.Kind == "external")
                cover = cover with { Source = link.SourceProviderId, SourcePlaylistId = link.SourcePlaylistId };
        }
        return result with
        {
            Tracks = uniqueTracks,
            MixCover = cover,
            CoverOwner = cover?.ServiceArtwork != null && link.OwnerUserId == context.Actor!.EffectiveUserId ? link.OwnerUserId : null
        };
    }

    private static string Key(string id) => id.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    // The last sync gave some rows the copy the listener put in the playlist themselves. While that copy is still there
    // and the row's own library song is not, the row shows it, so the song isn't listed twice.
    private static async Task<IReadOnlyList<DurablePlaylistEntryProjection>> WithListenerCopiesAsync(
        AllstarrDbContext db, ProtocolExecutionContext context, BackendLibraryAccess access, PlaylistLinkRecord link,
        IReadOnlyList<DurablePlaylistEntryProjection> entries, BackendPlaylistSnapshot target, CancellationToken cancellationToken)
    {
        var members = target.Members.Select(item => Key(item.BackendItemId)).ToHashSet(StringComparer.Ordinal);
        var shown = entries.Where(item => item.RouteKind == "local" && item.BackendItemId != null)
            .Select(item => Key(item.BackendItemId!)).ToHashSet(StringComparer.Ordinal);
        if (members.IsSubsetOf(shown)) return entries;
        var runId = await db.PlaylistSyncRuns.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id &&
                (item.State == PlaylistSyncState.Succeeded || item.State == PlaylistSyncState.PartiallySucceeded))
            .OrderByDescending(item => item.Generation).Select(item => (Guid?)item.Id).FirstOrDefaultAsync(cancellationToken);
        if (runId == null) return entries;
        var copies = (await (
                from result in db.PlaylistSyncEntryResults.AsNoTracking()
                join source in db.PlaylistSourceEntries.AsNoTracking() on result.PlaylistSourceEntryId equals source.Id
                join track in LibraryTrackAccess.Query(db, context, access) on result.LibraryTrackId equals track.Id
                where result.PlaylistSyncRunId == runId && result.Outcome == PlaylistEntryOutcome.Added &&
                      result.DetailsJson.Contains(PlaylistMaterializationOutcomeCodes.ListenerCopy)
                select new { source.ExternalMetadataSnapshotId, track.BackendItemId })
            .ToListAsync(cancellationToken))
            .Where(item => members.Contains(Key(item.BackendItemId)) && !shown.Contains(Key(item.BackendItemId)))
            .GroupBy(item => item.ExternalMetadataSnapshotId)
            .ToDictionary(group => group.Key, group => group.First().BackendItemId);
        return copies.Count == 0 ? entries : entries.Select(item =>
            copies.TryGetValue(item.ExternalSnapshotId, out var copy) &&
            !(item.RouteKind == "local" && item.BackendItemId != null && members.Contains(Key(item.BackendItemId)))
                ? item with { BackendItemId = copy, RouteKind = "local", RouteProviderId = link.TargetProtocol }
                : item).ToArray();
    }

    public async Task<VirtualPlaylistReadModel?> ReadBySourceAsync(
        ProtocolExecutionContext context,
        string sourceProviderId,
        string sourcePlaylistId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Actor == null ||
            string.IsNullOrWhiteSpace(sourceProviderId) ||
            string.IsNullOrWhiteSpace(sourcePlaylistId))
            return null;

        var actor = context.Actor;
        var providerId = sourceProviderId.Trim().ToLowerInvariant();
        var playlistId = sourcePlaylistId.Trim();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await db.PlaylistLinks.AsNoTracking()
            .Where(item =>
                (item.OwnerUserId == actor.EffectiveUserId || item.TargetPlaylistId != null) &&
                item.TargetBackendInstanceId == context.BackendInstanceId &&
                item.SourceProviderId == providerId &&
                item.SourcePlaylistId == playlistId &&
                (context.Protocol == ProtocolKind.Jellyfin
                    ? item.TargetProtocol == "jellyfin"
                    : item.TargetProtocol == "subsonic" ||
                      item.TargetProtocol == "opensubsonic" ||
                      item.TargetProtocol == "navidrome") &&
                item.Enabled &&
                (item.Mode == PlaylistLinkMode.Virtual || item.Mode == PlaylistLinkMode.Hybrid ||
                 context.Protocol == ProtocolKind.Jellyfin))
            .OrderBy(item => item.CreatedAt)
            .Select(item => new { item.Id, item.OwnerUserId })
            .ToArrayAsync(cancellationToken);
        var owned = candidates.Where(item => item.OwnerUserId == actor.EffectiveUserId).ToArray();
        if (owned.Length > 1) return null;
        var selected = owned.Length > 0 ? owned : candidates;
        VirtualPlaylistReadModel? result = null;
        foreach (var candidate in selected)
        {
            var visible = await ReadAsync(context, CreateProtocolId(candidate.Id), cancellationToken);
            if (visible == null) continue;
            if (result != null) return null;
            result = visible;
        }
        return result;
    }

    internal static VirtualPlaylistTrack ToResolvedVirtualTrack(
        DurablePlaylistEntryProjection entry,
        IReadOnlyDictionary<string, LibraryTrackRecord> libraryTracks,
        string sourceProviderId,
        IReadOnlyDictionary<string, BackendPlaylistMember>? nativeItems = null,
        PlaylistSourceMetadata? sourceMetadata = null, string? sourceExternalId = null)
    {
        if (entry.BackendItemId != null &&
            libraryTracks.TryGetValue(entry.BackendItemId, out var local))
            return new(entry.Position, local.BackendItemId, local.Title, local.Artist,
                local.Album, local.AlbumArtist, local.DurationMilliseconds ?? entry.DurationMilliseconds,
                local.CoverArtReference, entry.MatchState ?? TrackMatchState.Unresolved,
                sourceProviderId, sourceExternalId, TrackRouteKind.Local,
                SourceMetadata: sourceMetadata,
                NativeEntryJson: nativeItems?.GetValueOrDefault(local.BackendItemId)?.NativeEntryJson,
                SourceEntryId: entry.SourceEntryId)
            { SourceAddedAt = entry.SourceAddedAt };
        var artist = entry.Artists.FirstOrDefault();
        if (entry.RouteKind == "external" && entry.RouteProviderId != null)
        {
            return new(entry.Position, $"ext-{entry.RouteProviderId}-song-{entry.ExternalId}",
                entry.Title, string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                entry.Album, null,
                ResolvedDurationMilliseconds(entry), null,
                entry.MatchState ?? TrackMatchState.Unresolved,
                sourceProviderId, sourceExternalId, TrackRouteKind.External,
                entry.RouteProviderId, entry.ExternalId, SourceMetadata: sourceMetadata, SourceEntryId: entry.SourceEntryId)
            { SourceAddedAt = entry.SourceAddedAt };
        }

        return new(entry.Position, $"{UnresolvedItemPrefix}{entry.ExternalId}",
            entry.Title, string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
            entry.Album, null,
            entry.DurationMilliseconds, null, entry.MatchState ?? TrackMatchState.Unresolved,
            sourceProviderId, null, TrackRouteKind.Unresolved, SourceMetadata: sourceMetadata, SourceEntryId: entry.SourceEntryId)
        { SourceAddedAt = entry.SourceAddedAt };
    }

    private static long? ResolvedDurationMilliseconds(DurablePlaylistEntryProjection entry) =>
        entry.RouteKind == "external" && entry.RouteProviderId != null
            ? entry.DurationMilliseconds / 1000 * 1000
            : entry.DurationMilliseconds;

    internal static IReadOnlyList<VirtualPlaylistTrack> ToTargetVirtualTracks(
        BackendPlaylistSnapshot snapshot) => snapshot.Members
        .Select((member, position) => new VirtualPlaylistTrack(
            position,
            member.BackendItemId,
            member.BackendItemId,
            "Unknown Artist",
            null,
            null,
            member.DurationMilliseconds,
            null,
            TrackMatchState.Unresolved,
            RouteKind: TrackRouteKind.Local,
            NativePlaylistEntryId: member.EntryId,
            NativeEntryJson: member.NativeEntryJson))
        .ToArray();

    internal static VirtualPlaylistTrack ToSourceVirtualTrack(
        DurablePlaylistSourceEntryProjection source,
        VirtualPlaylistTrack? resolved)
    {
        var identity = source.Identity;
        var metadata = source.Metadata;
        var artist = metadata.Artists?.FirstOrDefault();
        var sourceArtist = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist;
        var routeKind = resolved?.RouteKind == TrackRouteKind.Local ||
                        resolved?.RouteKind == TrackRouteKind.External &&
                        !string.IsNullOrWhiteSpace(resolved.RouteProviderId) &&
                        !string.IsNullOrWhiteSpace(resolved.RouteExternalId)
            ? resolved.RouteKind
            : TrackRouteKind.Unresolved;
        return new(
            source.Position,
            routeKind == TrackRouteKind.Unresolved
                ? $"{UnresolvedItemPrefix}{identity.ExternalIdHash}"
                : resolved!.BackendItemId,
            metadata.Title ?? "Unknown",
            sourceArtist,
            metadata.Album,
            null,
            metadata.DurationMilliseconds ?? resolved?.DurationMilliseconds,
            identity.ExternalId == null
                ? null
                : $"ext-{identity.ProviderId}-song-{identity.ExternalId}",
            resolved?.MatchState ?? TrackMatchState.Unresolved,
            identity.ProviderId,
            identity.ExternalId,
            routeKind,
            routeKind == TrackRouteKind.External ? resolved!.RouteProviderId : null,
            routeKind == TrackRouteKind.External ? resolved!.RouteExternalId : null,
            identity,
            metadata,
            SourceEntryId: source.SourceEntryId)
        { SourceAddedAt = source.SourceAddedAt };
    }
}
