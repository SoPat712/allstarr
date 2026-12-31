using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

// Reading a playlist at its service and keeping what was read as a snapshot.
public sealed partial class PlaylistOrchestrationService
{
    private async Task<PlaylistSourceSnapshotRecord> CollectWithRetentionLogAsync(
        ProtocolExecutionContext execution,
        PlaylistLinkRecord link,
        Guid? jobId,
        CancellationToken cancellationToken)
    {
        await using var readLock = await _locks.AcquireAsync($"playlist-source-read:{link.Id:N}", cancellationToken);
        try
        {
            return await CollectAndPersistAsync(
                execution, link, jobId, cancellationToken);
        }
        catch (PlaylistSourceUnavailableException exception)
        {
            await ResetEmptySourceReadAsync(execution, link, cancellationToken);
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var retained = await db.PlaylistSourceSnapshots.AsNoTracking()
                .Where(item => item.OwnerUserId == link.OwnerUserId &&
                               item.PlaylistLinkId == link.Id &&
                               item.PublishedAt.HasValue)
                .OrderByDescending(item => item.SnapshotVersion)
                .FirstOrDefaultAsync(cancellationToken);
            var persistedCount = retained == null
                ? 0
                : await db.PlaylistSourceEntries.AsNoTracking().CountAsync(
                    item => item.PlaylistSourceSnapshotId == retained.Id,
                    cancellationToken);
            // Keeping the last good copy is the designed answer to a source that could not be read; the failure itself
            // is rethrown and reported by the sync job, so this decision is information.
            _logger?.LogInformation(
                "Provider playlist snapshot decision. Account: {Account}. PlaylistLink: {PlaylistLink}. ProviderRevision: {ProviderRevision}. ContentFingerprint: {ContentFingerprint}. SnapshotVersion: {SnapshotVersion}. MappedCount: {MappedCount}. PersistedCount: {PersistedCount}. Decision: {Decision}. ReasonCode: {ReasonCode}",
                CanonicalCatalogKeys.Hash(link.ProviderAccountId?.ToString("N") ?? $"public:{link.OwnerUserId:N}:{link.SourceProviderId}")[..12],
                CanonicalCatalogKeys.Hash(link.Id.ToString("N"))[..12],
                retained == null ? "none" : CanonicalCatalogKeys.Hash(retained.ProviderRevision)[..12],
                retained?.PayloadSha256[..Math.Min(12, retained.PayloadSha256.Length)] ?? "none",
                retained?.SnapshotVersion,
                0,
                persistedCount,
                "retained-last-good",
                exception.Code);
            throw;
        }
    }

    private async Task<PlaylistSourceSnapshotRecord> CollectAndPersistAsync(
        ProtocolExecutionContext execution, PlaylistLinkRecord link, Guid? jobId, CancellationToken cancellationToken)
    {
        var collected = await _source.CollectAsync(execution, link, cancellationToken);
        if (collected.ProviderId != link.SourceProviderId || collected.ProviderAccountId != link.ProviderAccountId)
            throw new UnauthorizedAccessException("The collected playlist is outside the selected source scope.");
        await GuardEmptySourceAsync(execution, link, collected.Entries.Count, cancellationToken);
        await using var accountLock = await _locks.AcquireAsync(
            link.ProviderAccountId.HasValue ? $"playlist-account:{link.ProviderAccountId:N}" : $"playlist-public:{link.OwnerUserId:N}:{link.SourceProviderId}", cancellationToken);
        if (!await CheckSpotifyArtworkSyncAsync(execution, link, collected, cancellationToken))
            throw new PlaylistLinkRemovedException();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = _clock.UtcNow;
        var payloads = EntryPayloads(link, collected);
        var fingerprint = CanonicalCatalogKeys.Hash(PlaylistPayload(collected, payloads));
        if (await UnchangedSnapshotAsync(db, execution, link, fingerprint, cancellationToken) is { } existing)
        {
            LogSnapshot(link, collected, fingerprint, existing.SnapshotVersion, "reused");
            if (collected.SourceKind != null &&
                (existing.SourceKind != collected.SourceKind || existing.SourceOwnerId != collected.SourceOwnerId))
            {
                await db.PlaylistSourceSnapshots.Where(item => item.Id == existing.Id).ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.SourceOwnerId, collected.SourceOwnerId)
                    .SetProperty(item => item.SourceKind, collected.SourceKind), cancellationToken);
                db.InvalidateFeedReads(link.OwnerUserId);
                await transaction.CommitAsync(cancellationToken);
                existing.SourceOwnerId = collected.SourceOwnerId;
                existing.SourceKind = collected.SourceKind;
            }
            WarmArtwork(execution, collected);
            return existing;
        }
        var version = (await db.PlaylistSourceSnapshots.Where(item =>
                item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id)
            .MaxAsync(item => (int?)item.SnapshotVersion, cancellationToken) ?? 0) + 1;
        var (songs, addedRecordings) = await AddSongsAsync(db, execution, link, jobId, collected, payloads, now, cancellationToken);
        var snapshot = new PlaylistSourceSnapshotRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = link.OwnerUserId,
            PlaylistLinkId = link.Id,
            ProviderAccountId = link.ProviderAccountId,
            SourceJobId = jobId,
            SnapshotVersion = version,
            ProviderRevision = collected.SourceRevision,
            ETag = collected.SourceETag,
            Name = collected.Name,
            Description = collected.Description,
            ArtworkReferenceKey = collected.ArtworkReferenceKey,
            PayloadSha256 = fingerprint,
            SourceOwnerId = collected.SourceOwnerId,
            SourceKind = collected.SourceKind ?? (await PlaylistSourceKinds.LatestAsync(db, [link.Id], cancellationToken)).GetValueOrDefault(link.Id),
            CorrelationId = execution.CorrelationId,
            RetrievedAt = now
        };
        db.PlaylistSourceSnapshots.Add(snapshot);
        db.PlaylistSourceEntries.AddRange(collected.Entries.OrderBy(item => item.SourcePosition).Select(entry =>
            new PlaylistSourceEntryRecord
            {
                Id = Guid.CreateVersion7(),
                PlaylistSourceSnapshotId = snapshot.Id,
                ExternalMetadataSnapshotId = songs[entry.SourceEntryIdHash].Id,
                SourcePosition = entry.SourcePosition,
                SourceEntryIdHash = entry.SourceEntryIdHash,
                SourceAddedAt = entry.SourceAddedAt
            }));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (_trackIdentities != null)
        {
            foreach (var recordingId in addedRecordings)
                await _trackIdentities.LinkLibraryRecordingsAsync(execution.RequireActor(), execution.CorrelationId,
                    recordingId, cancellationToken: cancellationToken);
        }
        LogSnapshot(link, collected, fingerprint, snapshot.SnapshotVersion, "created");
        WarmArtwork(execution, collected);
        return snapshot;
    }

    /// <summary>
    /// The stored song behind each entry of the playlist, by entry. One whose facts changed at the service is stored again;
    /// the recordings of those are returned too.
    /// </summary>
    private static async Task<(Dictionary<string, ExternalMetadataSnapshotRecord> Songs, Guid[] AddedRecordings)> AddSongsAsync(
        AllstarrDbContext db, ProtocolExecutionContext execution, PlaylistLinkRecord link, Guid? jobId, CollectedPlaylistSourceSnapshot collected,
        Dictionary<string, (string Payload, string PayloadHash)> payloads, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var externalBySourceEntry = new Dictionary<string, ExternalMetadataSnapshotRecord>(StringComparer.Ordinal);
        var trackHashes = collected.Entries
            .Select(item => item.ProviderTrackIdHash)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var storedExternals = await StoredSongsAsync(db, link, trackHashes, cancellationToken);
        var exactExternals = storedExternals
            .Where(item => item.OwnerUserId == link.OwnerUserId &&
                           item.BackendInstanceId == link.TargetBackendInstanceId &&
                           item.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                           item.Protocol == link.TargetProtocol &&
                           item.PayloadSha256 != null)
            .GroupBy(item => (item.ExternalIdHash, item.PayloadSha256))
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.SnapshotVersion).First());
        var latestVersions = storedExternals
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(item => item.SnapshotVersion), StringComparer.Ordinal);
        var providerIdentityByHash = await SongIdentitiesAsync(db, link, trackHashes, cancellationToken);
        var newExternals = new Dictionary<(string Track, string Payload), ExternalMetadataSnapshotRecord>();
        foreach (var entry in collected.Entries.OrderBy(item => item.SourcePosition))
        {
            var (payload, payloadHash) = payloads[entry.SourceEntryIdHash];
            var contentKey = (entry.ProviderTrackIdHash, payloadHash);
            exactExternals.TryGetValue(contentKey, out var external);
            external ??= newExternals.GetValueOrDefault(contentKey);
            if (external == null)
            {
                var externalVersion = latestVersions.GetValueOrDefault(entry.ProviderTrackIdHash) + 1;
                external = new ExternalMetadataSnapshotRecord
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = link.OwnerUserId,
                    ProviderAccountId = link.ProviderAccountId,
                    ProviderTrackIdentityId = providerIdentityByHash
                        .GetValueOrDefault(entry.ProviderTrackIdHash)?.Id,
                    SourceJobId = jobId,
                    BackendInstanceId = link.TargetBackendInstanceId,
                    BackendPrincipalId = execution.VerifiedBackendPrincipalId,
                    Protocol = link.TargetProtocol,
                    ProviderId = link.SourceProviderId,
                    ResourceKind = "track",
                    ExternalIdHash = entry.ProviderTrackIdHash,
                    SnapshotVersion = externalVersion,
                    ProviderRevision = collected.SourceRevision,
                    PayloadJson = payload,
                    PayloadSha256 = payloadHash,
                    CorrelationId = execution.CorrelationId,
                    RetrievedAt = now
                };
                db.ExternalMetadataSnapshots.Add(external);
                newExternals[contentKey] = external;
                latestVersions[entry.ProviderTrackIdHash] = externalVersion;
            }
            externalBySourceEntry[entry.SourceEntryIdHash] = external;
        }
        return (externalBySourceEntry, newExternals.Values.Select(external =>
                providerIdentityByHash.GetValueOrDefault(external.ExternalIdHash)?.CanonicalRecordingId)
            .OfType<Guid>().Distinct().ToArray());
    }

    // Apps load song covers without signing in, so each synced song is read once while the listener is known.
    private void WarmArtwork(ProtocolExecutionContext execution, CollectedPlaylistSourceSnapshot collected) =>
        _ = _artwork?.Warm(execution, collected.Entries.SelectMany(entry => new[]
        {
            entry.CanonicalRecordingId is { } recording ? new allstarr.Models.Domain.Song { ExternalProvider = "allstarr", ExternalId = recording.ToString("D") } : null,
            entry.TrackId is { } track ? new allstarr.Models.Domain.Song { ExternalProvider = track.ProviderId, ExternalId = track.Value } : null
        }).OfType<allstarr.Models.Domain.Song>());

    private static async Task<PlaylistSourceSnapshotRecord> LoadSnapshotAsync(
        AllstarrDbContext db, PlaylistLinkRecord link, Guid id, CancellationToken cancellationToken) =>
        await db.PlaylistSourceSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == id && item.PlaylistLinkId == link.Id &&
            item.OwnerUserId == link.OwnerUserId && item.ProviderAccountId == link.ProviderAccountId,
            cancellationToken) ?? throw new UnauthorizedAccessException("The source snapshot is outside the playlist link.");

    private static Dictionary<string, (string Payload, string PayloadHash)> EntryPayloads(
        PlaylistLinkRecord link, CollectedPlaylistSourceSnapshot collected) =>
        collected.Entries.ToDictionary(
            entry => entry.SourceEntryIdHash,
            entry =>
            {
                var payload = JsonSerializer.Serialize(new
                {
                    entry.ProviderTrackIdHash,
                    entry.Title,
                    entry.Artists,
                    entry.Album,
                    entry.DurationMilliseconds,
                    durationProvenance = entry.DurationMilliseconds.HasValue ? link.SourceProviderId : null,
                    entry.Isrc,
                    entry.IsExplicit,
                    entry.ArtworkUrl,
                    entry.CanonicalRecordingId,
                    entry.AlbumId,
                    entry.ArtistIds,
                    entry.AlbumArtists,
                    entry.Year,
                    entry.Genre,
                    entry.Genres,
                    entry.MusicBrainzRecordingId
                });
                return (Payload: payload, PayloadHash: CanonicalCatalogKeys.Hash(payload));
            },
            StringComparer.Ordinal);

    private static string PlaylistPayload(CollectedPlaylistSourceSnapshot collected,
        IReadOnlyDictionary<string, (string Payload, string PayloadHash)> payloads) =>
        JsonSerializer.Serialize(new
        {
            collected.Name,
            collected.Description,
            collected.ArtworkReferenceKey,
            // When an entry was added is part of this playlist's content, so a playlist first read with those times
            // publishes once to store them. Entries without one keep their earlier shape, and with it their fingerprint.
            entries = collected.Entries.Select(item => item.SourceAddedAt is { } addedAt
                ? (object)new
                {
                    item.SourcePosition,
                    item.SourceEntryIdHash,
                    item.ProviderTrackIdHash,
                    metadataSha256 = payloads[item.SourceEntryIdHash].PayloadHash,
                    sourceAddedAt = addedAt.UtcTicks
                }
                : new
                {
                    item.SourcePosition,
                    item.SourceEntryIdHash,
                    item.ProviderTrackIdHash,
                    metadataSha256 = payloads[item.SourceEntryIdHash].PayloadHash
                })
        });

    // The newest snapshot, when it says the same as the source does now and its songs are still this listener's.
    private static async Task<PlaylistSourceSnapshotRecord?> UnchangedSnapshotAsync(AllstarrDbContext db,
        ProtocolExecutionContext execution, PlaylistLinkRecord link, string fingerprint, CancellationToken cancellationToken)
    {
        var existing = await db.PlaylistSourceSnapshots.AsNoTracking().Where(item =>
                item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id &&
                item.PayloadSha256 == fingerprint &&
                !db.PlaylistSourceSnapshots.Any(newer => newer.PlaylistLinkId == link.Id && newer.SnapshotVersion > item.SnapshotVersion))
            .OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(cancellationToken);
        return existing != null && await db.PlaylistSourceEntries.AsNoTracking()
                .Where(item => item.PlaylistSourceSnapshotId == existing.Id)
                .AllAsync(item => db.ExternalMetadataSnapshots.Any(external =>
                    external.Id == item.ExternalMetadataSnapshotId &&
                    external.OwnerUserId == link.OwnerUserId &&
                    external.ProviderAccountId == link.ProviderAccountId &&
                    external.BackendInstanceId == link.TargetBackendInstanceId &&
                    external.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                    external.Protocol == link.TargetProtocol), cancellationToken)
            ? existing : null;
    }

    private static async Task<List<ExternalMetadataSnapshotRecord>> StoredSongsAsync(
        AllstarrDbContext db, PlaylistLinkRecord link, string[] trackHashes, CancellationToken cancellationToken)
    {
        var stored = new List<ExternalMetadataSnapshotRecord>();
        foreach (var hashes in trackHashes.Chunk(500))
        {
            stored.AddRange(await db.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => item.OwnerUserId == link.OwnerUserId &&
                               item.ProviderAccountId == link.ProviderAccountId && item.ProviderId == link.SourceProviderId &&
                               item.ResourceKind == "track" &&
                               hashes.Contains(item.ExternalIdHash))
                .ToListAsync(cancellationToken));
        }
        return stored;
    }

    private static async Task<Dictionary<string, ProviderTrackIdentityRecord>> SongIdentitiesAsync(
        AllstarrDbContext db, PlaylistLinkRecord link, string[] trackHashes, CancellationToken cancellationToken)
    {
        var providerIdentities = await db.ProviderTrackIdentities.AsNoTracking()
            .Where(item =>
                item.ProviderId == link.SourceProviderId &&
                item.ResourceKind == ProviderResourceKind.Track &&
                trackHashes.Contains(item.ExternalIdHash) &&
                (item.ProviderAccountId == link.ProviderAccountId ||
                 item.Scope == ProviderIdentityScope.Catalog && !item.ProviderAccountId.HasValue) &&
                (item.Verification == ProviderIdentityVerification.Verified ||
                 item.Verification == ProviderIdentityVerification.Pinned))
            .ToListAsync(cancellationToken);
        return providerIdentities
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(item => item.Verification == ProviderIdentityVerification.Pinned)
                    .ThenByDescending(item => item.VerifiedAt)
                    .First(),
                StringComparer.Ordinal);
    }

    private void LogSnapshot(PlaylistLinkRecord link, CollectedPlaylistSourceSnapshot collected, string fingerprint, int version, string decision) =>
        _logger?.LogInformation(
            "Provider playlist snapshot decision. Account: {Account}. PlaylistLink: {PlaylistLink}. ProviderRevision: {ProviderRevision}. ContentFingerprint: {ContentFingerprint}. SnapshotVersion: {SnapshotVersion}. MappedCount: {MappedCount}. PersistedCount: {PersistedCount}. Decision: {Decision}",
            CanonicalCatalogKeys.Hash(link.ProviderAccountId?.ToString("N") ?? $"public:{link.OwnerUserId:N}:{link.SourceProviderId}")[..12],
            CanonicalCatalogKeys.Hash(link.Id.ToString("N"))[..12],
            CanonicalCatalogKeys.Hash(collected.SourceRevision)[..12],
            fingerprint[..12],
            version,
            collected.Entries.Count,
            collected.Entries.Count,
            decision);
}
