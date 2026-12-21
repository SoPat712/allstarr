using System.Text.Json;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed partial class PlaylistOrchestrationService
{
    private const string SavedSongsCoverKind = "playlist-saved-songs-cover";

    private sealed record SavedSongsCoverRecord(string Sha256, string ImageTag);

    // The link's playlist needs the saved-songs cover unless this link already put the current one there and the media
    // server still shows it. A new or recreated playlist always needs it; one whose picture was replaced or removed gets
    // it back.
    private async Task<bool> NeedsSavedSongsCoverAsync(PlaylistLinkRecord link, BackendPlaylistSnapshot? current,
        bool recreating, CancellationToken cancellationToken)
    {
        if (recreating || current?.ArtworkReference == null) return true;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var marker = await FindSavedSongsCoverAsync(db, link, current.BackendPlaylistId, cancellationToken);
        if (marker == null || marker.ProviderRevision != SavedSongsCover.Version) return true;
        SavedSongsCoverRecord? recorded;
        try { recorded = JsonSerializer.Deserialize<SavedSongsCoverRecord>(marker.PayloadJson); }
        catch (JsonException) { return true; }
        return recorded?.Sha256 != SavedSongsCover.Sha256 ||
               !string.Equals(recorded.ImageTag, current.ArtworkReference, StringComparison.Ordinal);
    }

    // Kept only once the media server reports a picture for the playlist; without one the next sync tries again.
    private async Task RecordSavedSongsCoverAsync(ProtocolExecutionContext execution, PlaylistLinkRecord link,
        BackendPlaylistSnapshot written, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(written.ArtworkReference)) return;
        var payload = JsonSerializer.Serialize(new SavedSongsCoverRecord(SavedSongsCover.Sha256, written.ArtworkReference));
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var marker = await FindSavedSongsCoverAsync(db, link, written.BackendPlaylistId, cancellationToken, tracked: true);
        if (marker == null)
        {
            marker = new()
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
                SnapshotVersion = 1
            };
            db.ExternalMetadataSnapshots.Add(marker);
        }
        marker.BackendPrincipalId = execution.VerifiedBackendPrincipalId;
        marker.ProviderRevision = SavedSongsCover.Version;
        marker.PayloadJson = payload;
        marker.PayloadSha256 = Hash(payload);
        marker.CorrelationId = execution.CorrelationId;
        marker.RetrievedAt = _clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static Task<ExternalMetadataSnapshotRecord?> FindSavedSongsCoverAsync(AllstarrDbContext db,
        PlaylistLinkRecord link, string backendPlaylistId,
        CancellationToken cancellationToken, bool tracked = false)
    {
        var key = SavedSongsCoverKey(link, backendPlaylistId);
        var markers = tracked ? db.ExternalMetadataSnapshots : db.ExternalMetadataSnapshots.AsNoTracking();
        return markers.SingleOrDefaultAsync(item => item.OwnerUserId == link.OwnerUserId &&
            item.ProviderAccountId == link.ProviderAccountId && item.ResourceKind == SavedSongsCoverKind &&
            item.ProviderId == link.SourceProviderId && item.ExternalIdHash == key && item.SnapshotVersion == 1, cancellationToken);
    }

    // One record for each playlist a link has given the cover to, so a playlist made again starts without one.
    private static string SavedSongsCoverKey(PlaylistLinkRecord link, string backendPlaylistId) =>
        Hash($"{link.Id:N}:{link.TargetProtocol}:{link.TargetBackendInstanceId}:{backendPlaylistId}");
}
