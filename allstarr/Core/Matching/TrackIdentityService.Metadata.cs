using System.Text.Json;
using allstarr.Services.Local;
using allstarr.Providers.Contracts;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class TrackIdentityService
{
    public async Task<string?> GetStoredMetadataAsync(ProviderActorContext actor, ProviderExternalResourceId resource,
        CancellationToken cancellationToken = default)
    {
        EnsureStorageReady();
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await ValidateActorAsync(db, actor, cancellationToken);
        var kind = DisplayResourceKind(resource);
        var keys = CanonicalCatalogKeys.StoredKeys(resource.Value);
        var userId = actor.EffectiveUserId;
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            item.ProviderId == resource.ProviderId && item.ResourceKind == kind && keys.Contains(item.ExternalIdHash) &&
            (item.OwnerUserId == userId || userId == null && item.ProviderAccountId == null) &&
            (item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == userId))))
            .ToArrayAsync(cancellationToken);
        return snapshots.OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
            .ThenBy(item => item.Id).FirstOrDefault()?.PayloadJson;
    }

    public async Task<Uri?> GetStoredArtworkUriAsync(ProviderExternalResourceId resource,
        CancellationToken cancellationToken = default)
    {
        EnsureStorageReady();
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var kind = resource.ResourceKind == ProviderResourceKind.Track ? "track" : DisplayResourceKind(resource);
        // A synced playlist keeps its songs under a key of its own, which also covers the service and the catalog.
        HashSet<(string Provider, string Key)> sources;
        if (resource.ProviderId == "allstarr")
        {
            if (!Guid.TryParse(resource.Value, out var recordingId)) return null;
            // A merged recording's links moved to the recording that won the merge.
            for (var hops = 0; hops < 8 &&
                 await db.CanonicalRecordings.AsNoTracking().Where(item => item.Id == recordingId)
                     .Select(item => item.MergedIntoId).FirstOrDefaultAsync(cancellationToken) is { } winner; hops++)
                recordingId = winner;
            var links = await db.ProviderTrackIdentities.AsNoTracking().Where(link =>
                    link.CanonicalRecordingId == recordingId && link.Verification == ProviderIdentityVerification.Verified)
                .Select(link => new { link.ProviderId, link.CatalogNamespace, link.ExternalId, link.ExternalIdHash }).ToArrayAsync(cancellationToken);
            if (links.Length == 0) return null;
            sources = links.SelectMany(link => new[]
            {
                (link.ProviderId, link.ExternalIdHash),
                (link.ProviderId, ProviderPlaylistSnapshotCollector.HashResource(new(link.ProviderId, ProviderResourceKind.Track, link.ExternalId, link.CatalogNamespace)))
            }).ToHashSet();
        }
        else sources = CanonicalCatalogKeys.StoredKeys(resource.Value).Append(ProviderPlaylistSnapshotCollector.HashResource(resource))
            .Select(key => (resource.ProviderId, key)).ToHashSet();
        var keys = sources.Select(source => source.Key).Distinct().ToArray();
        // Written out per kind and by key alone, so SQLite looks each key up. With the kinds in one condition it read
        // every stored song, and with the service it read all of that service's.
        var query = kind == "track"
            ? db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ResourceKind == "track" || item.ResourceKind == "playback-metadata")
            : db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ResourceKind == kind);
        var snapshots = (await query.Where(item => EF.Parameter(keys).Contains(item.ExternalIdHash)).ToArrayAsync(cancellationToken))
            .Where(item => sources.Contains((item.ProviderId, item.ExternalIdHash)));
        foreach (var snapshot in snapshots.OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion))
        {
            try
            {
                using var document = JsonDocument.Parse(snapshot.PayloadJson);
                static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
                    ? value.EnumerateObject().FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
                static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                var root = document.RootElement;
                var cover = Text(Property(root, kind == "artist" ? "ImageUrl" : "CoverArtUrl")) ??
                    Text(Property(root, "ArtworkUrl")) ?? Text(Property(Property(root, "Artwork"), "PublicUri"));
                if (Uri.TryCreate(cover, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return uri;
                if (kind != "track") continue;
                var album = LocalLibraryService.ParseExternalResource(ReadDisplaySong(snapshot.PayloadJson, snapshot.ProviderId, resource.Value)?.AlbumId ?? "");
                if (!album.isExternal || album.type != "album") continue;
                var provider = ProviderIds.IsLegacyAppleFileSpelling(album.provider) ? ProviderIds.AppleMusicKit : album.provider!;
                if (await GetStoredArtworkUriAsync(new(provider, ProviderResourceKind.Album, album.externalId!), cancellationToken) is { } stored) return stored;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static string DisplayResourceKind(ProviderExternalResourceId resource) => resource.ResourceKind switch
    {
        ProviderResourceKind.Album => "album",
        ProviderResourceKind.Artist => "artist",
        _ => throw new ArgumentException("Stored resource metadata requires an album or artist.", nameof(resource))
    };
}
