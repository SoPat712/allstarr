using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed partial class PlaylistOrchestrationService
{
    private const string SavedSongsCoverKind = "playlist-saved-songs-cover";

    private sealed record SavedSongsCoverRecord(string Sha256, string ImageTag);

    // Whether this sync puts the saved-songs cover on the link's playlist. A playlist just made, or made again under a new
    // id, has no record of the cover and gets it; so does one whose picture was removed. A picture that changed since this
    // link put the cover there was chosen by someone, so it stays, also when the cover itself has a new version.
    private async Task<bool> NeedsSavedSongsCoverAsync(PlaylistLinkRecord link, BackendPlaylistSnapshot? current,
        bool recreating, CancellationToken cancellationToken)
    {
        if (recreating || current?.ArtworkReference == null) return true;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var marker = await FindSavedSongsCoverAsync(db, link, current.BackendPlaylistId, cancellationToken);
        if (marker == null) return true;
        SavedSongsCoverRecord? recorded;
        try { recorded = JsonSerializer.Deserialize<SavedSongsCoverRecord>(marker.PayloadJson); }
        catch (JsonException) { return true; }
        if (recorded == null) return true;
        if (!string.Equals(recorded.ImageTag, current.ArtworkReference, StringComparison.Ordinal)) return false;
        return marker.ProviderRevision != SavedSongsCover.Version || recorded.Sha256 != SavedSongsCover.Sha256;
    }

    // Kept only once the media server reports a picture for the playlist; without one the next sync tries again. The
    // playlist is already written by now, so a record that can't be kept doesn't fail its sync.
    private async Task RecordSavedSongsCoverAsync(ProtocolExecutionContext execution, PlaylistLinkRecord link,
        BackendPlaylistSnapshot written, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(written.ArtworkReference)) return;
        var payload = JsonSerializer.Serialize(new SavedSongsCoverRecord(SavedSongsCover.Sha256, written.ArtworkReference));
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            // Stored snapshots never change; each upload adds a version and the latest one counts.
            var latest = await FindSavedSongsCoverAsync(db, link, written.BackendPlaylistId, cancellationToken);
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = link.OwnerUserId,
                ProviderAccountId = link.ProviderAccountId,
                BackendInstanceId = link.TargetBackendInstanceId,
                BackendPrincipalId = execution.VerifiedBackendPrincipalId,
                Protocol = link.TargetProtocol,
                ProviderId = link.SourceProviderId,
                ResourceKind = SavedSongsCoverKind,
                ExternalIdHash = SavedSongsCoverKey(link, written.BackendPlaylistId),
                SnapshotVersion = (latest?.SnapshotVersion ?? 0) + 1,
                ProviderRevision = SavedSongsCover.Version,
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = execution.CorrelationId,
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning("The Liked Songs cover of playlist link {PlaylistLinkId} was uploaded but not recorded ({ErrorType})",
                link.Id, error.GetType().Name);
        }
    }

    private static Task<ExternalMetadataSnapshotRecord?> FindSavedSongsCoverAsync(AllstarrDbContext db,
        PlaylistLinkRecord link, string backendPlaylistId, CancellationToken cancellationToken)
    {
        var key = SavedSongsCoverKey(link, backendPlaylistId);
        return db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == link.OwnerUserId &&
                item.ProviderAccountId == link.ProviderAccountId && item.ResourceKind == SavedSongsCoverKind &&
                item.ProviderId == link.SourceProviderId && item.ExternalIdHash == key)
            .OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(cancellationToken);
    }

    // One record for each playlist a link has given the cover to, so a playlist made again starts without one.
    private static string SavedSongsCoverKey(PlaylistLinkRecord link, string backendPlaylistId) =>
        CanonicalCatalogKeys.Hash($"{link.Id:N}:{link.TargetProtocol}:{link.TargetBackendInstanceId}:{backendPlaylistId}");
}
