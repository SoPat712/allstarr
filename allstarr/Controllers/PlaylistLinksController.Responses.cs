using allstarr.Core.Artwork;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;

namespace allstarr.Controllers;

// What the playlist pages are sent.
public sealed partial class PlaylistLinksController
{
    private static object ToPlaylistSourceAccountDto(ProviderAccountRecord account, string? ownerDisplayName) => new
    {
        id = account.Id,
        providerId = account.ProviderId,
        displayName = account.DisplayName is "Legacy .env import" or "Legacy .env import (current user)"
            ? account.ProviderId.ToLowerInvariant() switch
            {
                "spotify" => "Spotify",
                ProviderIds.AppleMusicKit => "Apple Music",
                "deezer" => "Deezer",
                "qobuz" => "Qobuz",
                _ => account.ProviderId
            }
            : account.DisplayName,
        ownerDisplayName,
        scope = account.Scope.ToString().ToLowerInvariant(),
        accessLabel = account.Scope switch
        {
            ProviderAccountScope.Personal => "Personal account",
            _ => "Shared account"
        },
        revision = account.Revision,
        capability = "playlist",
        enabled = account.Enabled,
        available = true,
        reasonCode = (string?)null
    };

    private static object ToPlaylistSummaryDto(PlaylistDiscoveryItemCacheEntry value, Guid? accountId) => new
    {
        id = value.Id,
        providerId = value.ProviderId,
        catalog = value.Catalog,
        name = PlaylistVirtualizationService.DisplayName(value.ProviderId, value.Name),
        description = value.Description,
        owner = value.Owner,
        trackCount = value.TrackCount,
        sourceRevision = value.SourceRevision,
        sourceETag = value.SourceETag,
        artworkUrl = !value.HasArtwork
            ? null
            : SourceArtworkUrl(accountId, value.ProviderId, value.Id) + $"?revision={Uri.EscapeDataString(value.ArtworkRevision ?? value.SourceRevision)}",
        artworkReference = value.ArtworkResourceId == null ? null : new
        {
            providerId = value.ArtworkProviderId,
            id = value.ArtworkResourceId,
            revision = value.ArtworkRevision
        }
    };

    private static string SourceArtworkUrl(Guid? accountId, string providerId, string playlistId) => accountId.HasValue
        ? $"/api/admin/playlist-sources/{accountId}/playlists/{Uri.EscapeDataString(playlistId)}/artwork"
        : $"/api/admin/playlist-sources/public/{Uri.EscapeDataString(providerId)}/playlists/{Uri.EscapeDataString(playlistId)}/artwork";

    private static object ToDto(PlaylistLinkRecord value, Guid? initialJobId = null, int? retentionQueued = null, int skippedItemCount = 0, bool restoredToApps = false) => new
    {
        id = value.Id,
        enabled = value.Enabled,
        providerAccountId = value.ProviderAccountId,
        sourceProviderId = value.SourceProviderId,
        sourcePlaylistId = value.SourcePlaylistId,
        followNewest = value.SourceProviderId == "listenbrainz" && value.SourcePlaylistId.StartsWith("createdfor:", StringComparison.Ordinal),
        targetProtocol = value.TargetProtocol,
        targetBackendInstanceId = value.TargetBackendInstanceId,
        mode = value.Mode.ToString().ToLowerInvariant(),
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        materializationMode = value.MaterializationMode.ToString().ToLowerInvariant(),
        importMode = LowerCamel(value.ImportMode.ToString()),
        trackRetention = LowerCamel(value.TrackRetention.ToString()),
        scheduleId = value.ScheduleId,
        targetPlaylistId = value.TargetPlaylistId,
        targetCredentialReferenceId = value.TargetCredentialReferenceId,
        mirrorStaleEntries = value.MirrorStaleEntries,
        preserveManualEntries = value.PreserveManualEntries,
        syncName = value.SyncName,
        syncDescription = value.SyncDescription,
        syncArtwork = value.SyncArtwork,
        ruleVersion = value.RuleVersion,
        policyVersion = value.PolicyVersion,
        revision = value.Revision,
        virtualPlaylistId = PlaylistVirtualizationService.CreateProtocolId(value.Id),
        initialJobId,
        retentionQueued,
        skippedItemCount,
        restoredToApps
    };

    private static string MixArtworkUrl(Guid id, int generation) => $"/api/admin/mixes/{id}/cover?v={generation}";

    private object ToListDto(PlaylistLinkRecord value, DurablePlaylistSummary? summary, bool inApps, bool ownCopy, string? kind = null, PlaylistFirstSyncStatus? firstSync = null) => new
    {
        id = value.Id,
        enabled = value.Enabled,
        playlistKind = PlaylistSourceKinds.Label(kind).ToLowerInvariant(),
        countsTowardLibrary = PlaylistSourceKinds.CountsTowardLibrary(value.CountsTowardLibrary, kind),
        inApps,
        canRemoveFromApps = ownCopy && inApps && PlaylistAppRemoval.CanRemove(value),
        name = PlaylistVirtualizationService.DisplayName(value.SourceProviderId, summary?.Name ?? firstSync?.Name ?? "Playlist"),
        description = summary?.Description,
        artworkUrl = PersonalMixService.IsExternalLink(value) ? MixArtworkUrl(value.Id, summary?.SnapshotVersion ?? 0) :
            summary?.ArtworkReferenceKey == null ? null :
            SourceArtworkUrl(value.ProviderAccountId, value.SourceProviderId, value.SourcePlaylistId),
        providerAccountId = value.ProviderAccountId,
        sourceProviderId = value.SourceProviderId,
        sourcePlaylistId = value.SourcePlaylistId,
        followNewest = value.SourceProviderId == "listenbrainz" && value.SourcePlaylistId.StartsWith("createdfor:", StringComparison.Ordinal),
        sourceUpdateAvailable = value.ProviderAccountId.HasValue && value.ImportMode == PlaylistImportMode.Linked && value.TargetPlaylistId != null && providerUpdates.CanReplaceSource(value.SourceProviderId),
        targetProtocol = value.TargetProtocol,
        targetBackendInstanceId = value.TargetBackendInstanceId,
        mode = value.Mode.ToString().ToLowerInvariant(),
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        materializationMode = value.MaterializationMode.ToString().ToLowerInvariant(),
        importMode = LowerCamel(value.ImportMode.ToString()),
        trackRetention = LowerCamel(value.TrackRetention.ToString()),
        scheduleId = value.ScheduleId,
        targetPlaylistId = value.TargetPlaylistId,
        targetCredentialReferenceId = value.TargetCredentialReferenceId,
        mirrorStaleEntries = value.MirrorStaleEntries,
        preserveManualEntries = value.PreserveManualEntries,
        syncName = value.SyncName,
        syncDescription = value.SyncDescription,
        syncArtwork = value.SyncArtwork,
        ruleVersion = value.RuleVersion,
        policyVersion = value.PolicyVersion,
        revision = value.Revision,
        lastRunAt = summary?.CompletedAt,
        lastRunState = summary?.SyncState?.ToString().ToLowerInvariant(),
        lastRunCode = summary?.SyncFailureCode,
        materializationVerification = summary?.VerificationCode == null ? null : new
        {
            code = summary.VerificationCode,
            plannedTrackCount = summary.PlannedTargetTrackCount,
            plannedDurationMs = summary.PlannedTargetDurationMilliseconds,
            reportedTrackCount = summary.VerifiedTargetTrackCount,
            reportedDurationMs = summary.VerifiedTargetDurationMilliseconds,
            verifiedAt = summary.VerifiedAt
        },
        trackCount = summary?.Counts.Total ?? 0,
        matchedCount = summary?.Counts.Matched ?? 0,
        unmatchedCount = summary?.Counts.Missing ?? 0,
        playableCount = summary?.Counts.Playable ?? 0,
        materializedCount = summary?.MaterializedCount ?? 0,
        routeCoverage = summary?.Counts.RouteCounts.Select(item => new
        {
            providerId = item.Key,
            count = item.Value
        }).ToArray() ?? [],
        metrics = new
        {
            total = summary?.Counts.Total ?? 0,
            matched = summary?.Counts.Matched ?? 0,
            unresolved = summary?.Counts.Missing ?? 0,
            review = summary?.Counts.Review ?? 0,
            rejected = summary?.Counts.Rejected ?? 0,
            playable = summary?.Counts.Playable ?? 0,
            materialized = summary?.MaterializedCount ?? 0,
            snapshotId = summary?.SnapshotId,
            snapshotVersion = summary?.SnapshotVersion,
            runId = summary?.RunId,
            generation = summary?.Generation
        },
        virtualPlaylistId = PlaylistVirtualizationService.CreateProtocolId(value.Id),
        // Set only while no snapshot is published; the counts above are then unknown, not zero.
        firstSync = ToFirstSyncDto(summary == null ? firstSync : null)
    };

    private static object? ToFirstSyncDto(PlaylistFirstSyncStatus? value) => value == null ? null : new
    {
        state = value.State,
        scheduledAt = value.ScheduledAt,
        startedAt = value.StartedAt,
        failureCode = value.FailureCode,
        failedAt = value.FailedAt
    };

    private static object ToFirstSyncDetailsDto(PlaylistLinkRecord link, PlaylistFirstSyncStatus firstSync, JobScheduleRecord? schedule) => new
    {
        id = link.Id,
        snapshotId = (Guid?)null,
        snapshotVersion = (int?)null,
        latestSourceSnapshotVersion = (int?)null,
        hasNewerSourceGeneration = false,
        name = PlaylistVirtualizationService.DisplayName(link.SourceProviderId, firstSync.Name ?? "Playlist"),
        sourceProviderId = link.SourceProviderId,
        projectionMode = link.ProjectionMode.ToString().ToLowerInvariant(),
        targetProtocol = link.TargetProtocol,
        targetPlaylistId = link.TargetPlaylistId,
        artworkUrl = PersonalMixService.IsExternalLink(link) ? MixArtworkUrl(link.Id, 0) : null,
        retrievedAt = (DateTimeOffset?)null,
        lastRematchedAt = (DateTimeOffset?)null,
        completedAt = (DateTimeOffset?)null,
        syncState = (string?)null,
        lastRunCode = (string?)null,
        trackCount = (int?)null,
        localCount = (int?)null,
        externalCount = (int?)null,
        unresolvedCount = (int?)null,
        matchedCount = (int?)null,
        reviewCount = (int?)null,
        rejectedCount = (int?)null,
        playableCount = (int?)null,
        routeCoverage = Array.Empty<object>(),
        durationMs = (long?)null,
        unknownDurationCount = (int?)null,
        reconciliation = (object?)null,
        schedule = schedule == null ? null : ToScheduleDto(schedule),
        materializationVerification = (object?)null,
        clientProjection = (object?)null,
        tracks = Array.Empty<object>(),
        firstSync = ToFirstSyncDto(firstSync)
    };

    private static object ToProjectionDto(DurablePlaylistProjection value, JobScheduleRecord? schedule = null, VirtualPlaylistReadModel? clientProjection = null, IReadOnlyDictionary<int, PersistedPlaylistPreviewEntry>? previewByPosition = null, string? mixArtworkUrl = null) => new
    {
        id = value.LinkId,
        snapshotId = value.SnapshotId,
        snapshotVersion = value.SnapshotVersion,
        latestSourceSnapshotVersion = value.LatestSourceSnapshotVersion,
        hasNewerSourceGeneration = value.HasNewerSourceGeneration,
        name = PlaylistVirtualizationService.DisplayName(value.SourceProviderId, value.Name),
        sourceProviderId = value.SourceProviderId,
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        targetProtocol = value.TargetProtocol,
        targetPlaylistId = value.TargetPlaylistId,
        artworkUrl = mixArtworkUrl ?? (value.ArtworkReferenceKey == null ? null :
            SourceArtworkUrl(value.ProviderAccountId, value.SourceProviderId, value.SourcePlaylistId)),
        retrievedAt = value.RetrievedAt,
        lastRematchedAt = value.LastMatchedAt,
        completedAt = value.CompletedAt,
        syncState = value.SyncState?.ToString().ToLowerInvariant(),
        lastRunCode = value.SyncFailureCode,
        trackCount = value.TotalCount,
        localCount = value.LocalCount,
        externalCount = value.ExternalCount,
        unresolvedCount = value.MissingCount,
        matchedCount = value.MatchedCount,
        reviewCount = value.ReviewCount,
        rejectedCount = value.RejectedCount,
        playableCount = value.PlayableCount,
        routeCoverage = value.RouteCounts.Select(item => new
        {
            providerId = item.Key,
            count = item.Value
        }),
        durationMs = value.DurationMilliseconds,
        unknownDurationCount = value.UnknownDurationCount,
        reconciliation = value.Reconciliation == null ? null : new
        {
            providerAdvertisedRows = value.Reconciliation.ProviderAdvertisedRows,
            rawRows = value.Reconciliation.RawRows,
            mappedRows = value.Reconciliation.MappedRows,
            persistedSourceRows = value.Reconciliation.PersistedSourceRows,
            publishedRows = value.Reconciliation.PublishedRows,
            accepted = value.Reconciliation.Accepted,
            tentative = value.Reconciliation.Tentative,
            rejected = value.Reconciliation.Rejected,
            unresolved = value.Reconciliation.Unresolved,
            playableRoutes = value.Reconciliation.PlayableRoutes,
            materializedTargetRows = value.Reconciliation.MaterializedTargetRows,
            protocolVisibleRows = value.Reconciliation.ProtocolVisibleRows,
            addedPositions = value.Reconciliation.AddedPositions,
            removedPositions = value.Reconciliation.RemovedPositions,
            movedPositions = value.Reconciliation.MovedPositions,
            duplicatedPositions = value.Reconciliation.DuplicatedPositions,
            changedPositions = value.Reconciliation.ChangedPositions
        },
        schedule = schedule == null ? null : ToScheduleDto(schedule),
        materializationVerification = value.VerificationCode == null ? null : new
        {
            code = value.VerificationCode,
            plannedTrackCount = value.PlannedTargetTrackCount,
            plannedDurationMs = value.PlannedTargetDurationMilliseconds,
            reportedTrackCount = value.VerifiedTargetTrackCount,
            reportedDurationMs = value.VerifiedTargetDurationMilliseconds,
            verifiedAt = value.VerifiedAt
        },
        clientProjection = ToClientProjectionDto(clientProjection),
        tracks = value.Entries.Select(item => new
        {
            sourcePosition = item.Position,
            position = item.Position + 1,
            externalSnapshotId = item.ExternalSnapshotId,
            title = item.Title,
            artists = item.Artists,
            album = item.Album,
            isrc = item.Isrc,
            durationMs = item.DurationMilliseconds,
            durationProvenance = item.DurationProvenance,
            durationRetrievedAt = item.DurationRetrievedAt,
            artworkUrl = item.BackendItemId != null
                ? $"/api/admin/downloads/artwork/{Uri.EscapeDataString(item.BackendItemId)}"
                : item.RouteKind == "external" && item.RouteProviderId != null
                    ? $"/api/admin/downloads/artwork/{Uri.EscapeDataString($"ext-{item.RouteProviderId}-song-{item.ExternalId}")}"
                    : null,
            backendItemId = item.BackendItemId,
            routeKind = item.RouteKind,
            routeProviderId = item.RouteProviderId,
            matchState = item.MatchState?.ToString().ToLowerInvariant(),
            targetEligible = previewByPosition?.GetValueOrDefault(item.Position)?.TargetEligible ?? false,
            outcomeCode = previewByPosition?.GetValueOrDefault(item.Position)?.OutcomeCode,
            targetStatus = previewByPosition?.GetValueOrDefault(item.Position)?.Status.ToString().ToLowerInvariant(),
            providerRoutes = item.ProviderRoutes.Select(route => new
            {
                providerId = route.ProviderId,
                externalId = route.ExternalId,
                pinned = route.IsManual
            })
        }),
        firstSync = (object?)null
    };

    internal static object? ToClientProjectionDto(VirtualPlaylistReadModel? value) => value == null ? null : new
    {
        protocolId = value.ProtocolId,
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        trackCount = value.Tracks.Count,
        tracks = value.Tracks.Select((track, index) => new
        {
            position = index + 1,
            sourcePosition = track.SourcePosition,
            itemId = track.BackendItemId,
            playlistEntryId = track.NativePlaylistEntryId,
            title = track.SourceMetadata?.Title ?? track.Title,
            artists = track.SourceMetadata?.Artists ?? [track.Artist],
            album = track.SourceMetadata?.Album ?? track.Album,
            durationMs = track.SourceMetadata?.DurationMilliseconds ?? track.DurationMilliseconds,
            routeKind = track.RouteKind.ToString().ToLowerInvariant(),
            routeProviderId = track.RouteProviderId
        })
    };

    private static object ToScheduleDto(JobScheduleRecord value) => new
    {
        id = value.Id,
        cronExpression = value.CronExpression,
        timeZoneId = value.TimeZoneId,
        overlapPolicy = value.OverlapPolicy.ToString().ToLowerInvariant(),
        misfirePolicy = LowerCamel(value.MisfirePolicy.ToString()),
        enabled = value.Enabled,
        nextRunAt = value.NextRunAt,
        revision = value.Revision
    };

    private static object ToPreviewDto(PlaylistPreview value) => new
    {
        linkId = value.LinkId,
        snapshotId = value.SnapshotId,
        sourceRevision = value.SourceRevision,
        name = value.Name,
        description = value.Description,
        artworkReferenceKey = value.ArtworkReferenceKey,
        target = new
        {
            protocol = value.TargetProtocol,
            backendInstanceId = value.TargetBackendInstanceId
        },
        entries = value.Entries.Select(item => new
        {
            sourceEntryId = item.SourceEntryId,
            sourceTrackReference = item.SourceTrackReference,
            sourcePosition = item.Position,
            position = item.Position + 1,
            externalSnapshotId = item.ExternalSnapshotId,
            state = item.State.ToString().ToLowerInvariant(),
            libraryTrackId = item.LibraryTrackId,
            @override = item.Override?.ToString().ToLowerInvariant(),
            sourceIdentity = item.SourceIdentity == null ? null : new
            {
                providerId = item.SourceIdentity.ProviderId,
                providerAccountId = item.SourceIdentity.ProviderAccountId,
                externalIdHash = item.SourceIdentity.ExternalIdHash,
                externalId = item.SourceIdentity.ExternalId,
                sourceRevision = item.SourceIdentity.SourceRevision,
                snapshotVersion = item.SourceIdentity.SnapshotVersion
            },
            sourceMetadata = item.SourceMetadata == null ? null : new
            {
                title = item.SourceMetadata.Title,
                artists = item.SourceMetadata.Artists ?? [],
                album = item.SourceMetadata.Album,
                durationMilliseconds = item.SourceMetadata.DurationMilliseconds,
                durationProvenance = item.SourceMetadata.DurationProvenance,
                isrc = item.SourceMetadata.Isrc,
                isExplicit = item.SourceMetadata.IsExplicit,
                artworkUrl = item.SourceMetadata.ArtworkUrl ?? (item.SourceIdentity?.ProviderId is { } provider
                    ? ProviderArtworkFallback.CoverPath(provider) : null),
                canonicalRecordingId = item.SourceMetadata.CanonicalRecordingId,
                musicBrainzRecordingId = item.SourceMetadata.MusicBrainzRecordingId
            },
            resolvedRoute = item.ResolvedRoute == null ? null : new
            {
                kind = item.ResolvedRoute.Kind.ToString().ToLowerInvariant(),
                providerId = item.ResolvedRoute.ProviderId,
                externalId = item.ResolvedRoute.ExternalId,
                libraryTrackId = item.ResolvedRoute.LibraryTrackId,
                backendItemId = item.ResolvedRoute.BackendItemId,
                backendInstanceId = item.ResolvedRoute.BackendInstanceId,
                protocol = item.ResolvedRoute.Protocol,
                backendLibraryId = item.ResolvedRoute.BackendLibraryId,
                canonicalRecordingId = item.ResolvedRoute.CanonicalRecordingId
            },
            targetEligible = item.TargetEligible,
            outcomeCode = item.OutcomeCode,
            status = item.Status.ToString().ToLowerInvariant(),
            targetPosition = item.TargetPosition,
            duplicateOfSourceEntryId = item.DuplicateOfSourceEntryId
        })
    };

    private static object ToRematchPreviewDto(PlaylistRematchPreview value) => new
    {
        value.ConfirmationId,
        value.PlaylistCount,
        value.LibraryCount,
        value.TotalRows,
        value.LocalRows,
        value.ExactProviderRows,
        value.GenericExternalRows,
        value.UnresolvedRows,
        value.ConfirmedManualRows,
        value.StaleRevisionRows,
        value.ConflictingRows,
        value.RowsToRematch,
        value.UniqueTracksToRematch,
        value.CanApply
    };

    private static string LowerCamel(string value) => char.ToLowerInvariant(value[0]) + value[1..];
}
