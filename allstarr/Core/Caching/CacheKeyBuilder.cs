using allstarr.Core.Artwork;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace allstarr.Core.Caching;

/// <summary>
/// Utility class for building consistent cache keys across the application.
/// Centralizes cache key generation to ensure consistency and prevent typos.
/// </summary>
public static class CacheKeyBuilder
{
    public static string BuildProviderSearchKey(
        string providerId, Guid? accountId, long? accountRevision, string scope, string query,
        int limit, bool songs, bool albums, bool artists) =>
        $"search:v{(albums ? 4 : 3)}:{Normalize(providerId)}:{accountId?.ToString("N") ?? "public"}:{accountRevision ?? 0}:{Digest(scope)}:{DigestIdentity(query, limit, songs, albums, artists)}";

    public static string BuildProtocolMetadataKey(string provider, string scope, string kind, string externalId) =>
        $"protocol:metadata:v{(kind.Equals("album", StringComparison.OrdinalIgnoreCase) || kind.StartsWith("album:", StringComparison.OrdinalIgnoreCase) || kind.Equals("artist:albums", StringComparison.OrdinalIgnoreCase) ? 2 : 1)}:{Normalize(provider)}:{Digest(scope)}:{Normalize(kind)}:{Digest(externalId)}";

    public static string BuildPlaybackMetadataKey(string provider, string itemId) =>
        $"playback:metadata:v1:{Normalize(provider)}:{Digest(itemId.Trim())}";

    public static string BuildPlaybackMetadataNegativeKey(string provider, string itemId) =>
        $"negative:playback:metadata:v1:{Normalize(provider)}:{Digest(itemId.Trim())}";

    public static string BuildBetterCopyAskedKey(Guid? userId, string provider, string itemId) =>
        $"negative:playback:better:v1:{DigestIdentity(userId, provider, itemId)}";

    public static string BuildListedTrackKey(Guid? userId, string itemId) => $"playback:listed:v1:{DigestIdentity(userId, itemId)}";

    public static string BuildMatchChoicesKey(Guid userId, string provider, string songHash, string description, string explicitFilter, string services) =>
        $"match:choices:v1:{DigestIdentity(userId, provider, songHash, description, explicitFilter, services)}";

    public static string BuildPlaybackRouteNegativeKey(
        Guid? userId,
        string provider,
        string itemId,
        string quality) =>
        $"negative:playback:route:v1:{DigestIdentity(
            userId, provider, itemId, quality)}";

    public static string BuildPlaybackRouteAvailableKey(
        Guid? userId,
        string provider,
        string itemId,
        string quality) =>
        $"playback:route:available:v1:{DigestIdentity(
            userId, provider, itemId, quality)}";

    public static string BuildJellyfinItemTypeKey(string itemId) =>
        $"jellyfin:item-type:v2:{Digest(itemId.Trim())}";

    public static string BuildPlaybackSignalDedupeKey(
        string backendInstanceId,
        string backendPrincipalId,
        string signalType,
        string deviceId,
        string itemId) =>
        $"playback:signal:dedupe:v2:{DigestIdentity(backendInstanceId, backendPrincipalId, signalType, deviceId, itemId)}";

    public static string BuildProviderPlaylistArtworkDescriptorKey(
        string provider,
        string playlistId,
        string? revision) =>
        $"playlist:artwork-descriptor:v1:{Normalize(provider)}:{Digest(playlistId.Trim())}:{Digest(revision?.Trim() ?? string.Empty)}";

    public static string BuildProviderPlaylistDiscoveryKey(
        Guid? userId,
        Guid accountId,
        long accountRevision,
        string providerId,
        string? query,
        string? cursor,
        int limit)
    {
        return string.Join(':',
            "playlist",
            "discovery",
            "v3",
            userId?.ToString("N") ?? "shared",
            accountId.ToString("N"),
            accountRevision.ToString(CultureInfo.InvariantCulture),
            Normalize(providerId),
            DigestIdentity(query, cursor, limit));
    }

    public static string BuildPublicUserPlaylistDiscoveryKey(string providerId, string sourceUserId) =>
        $"playlist:discovery:v3:public-user:{Normalize(providerId)}:{DigestIdentity(sourceUserId)}";

    public static string BuildProviderPlaylistDiscoveryAccountPattern(Guid accountId) =>
        $"playlist:discovery:v3:*:{accountId:N}:*";

    public static string BuildMediaAssetDescriptorKey(MediaAssetIdentity identity)
    {
        var resource = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(identity.ResourceId.Trim())));
        var revision = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(identity.Revision?.Trim() ?? string.Empty)));
        var dimensions = FormattableString.Invariant($"{identity.Width ?? 0}x{identity.Height ?? 0}");
        return string.Join(':',
            "media",
            "descriptor",
            "v5",
            identity.UserId?.ToString("N") ?? "shared",
            identity.ProviderAccountId?.ToString("N") ?? "none",
            Normalize(identity.ProviderId),
            Normalize(identity.ResourceKind),
            resource,
            dimensions,
            revision);
    }

    public static string BuildMediaAssetDescriptorAccountPattern(Guid accountId) =>
        $"media:descriptor:v5:*:{accountId:N}:*";

    public static string BuildMediaAssetPayloadKey(string sha256) =>
        $"artwork:payload:v1:{Normalize(sha256)}";

    private static string Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToLowerInvariant();
    }

    #region Metadata Keys

    public static string BuildAlbumKey(string provider, string externalId)
    {
        return $"metadata:album:v1:{Normalize(provider)}:{Digest(externalId.Trim())}";
    }

    public static string BuildArtistKey(string provider, string externalId)
    {
        return $"metadata:artist:v1:{Normalize(provider)}:{Digest(externalId.Trim())}";
    }

    #endregion

    #region Lyrics Keys

    public static string BuildLyricsKey(string artist, string title, string? album, int? durationSeconds)
    {
        return $"lyrics:v2:{DigestIdentity(artist, title, album, durationSeconds)}";
    }

    public static string BuildLyricsByIdKey(int id)
    {
        return $"lyrics:id:v2:{id.ToString(CultureInfo.InvariantCulture)}";
    }

    #endregion

    #region Image Keys

    public static string BuildImageVariantKey(params object?[] identity) =>
        $"artwork:image:v1:{Digest(System.Text.Json.JsonSerializer.Serialize(identity))}";

    public static bool IsMediaAssetDescriptorKey(string key) =>
        key.StartsWith("media:descriptor:v5:", StringComparison.Ordinal);

    public static bool IsMediaAssetPayloadKey(string key) =>
        key.StartsWith("artwork:payload:v1:", StringComparison.Ordinal);

    #endregion

    #region MusicBrainz Keys

    public static string BuildMusicBrainzIsrcKey(string isrc, string sourceId = "musicbrainz")
    {
        return $"musicbrainz:isrc:v3:{Normalize(sourceId)}:{Normalize(isrc)}";
    }

    public static string BuildMusicBrainzSearchKey(
        string title,
        string artist,
        int limit,
        string sourceId = "musicbrainz")
    {
        return $"musicbrainz:search:v3:{Normalize(sourceId)}:{DigestIdentity(title, artist, limit)}";
    }

    public static string BuildMusicBrainzMbidKey(string mbid, string sourceId = "musicbrainz")
    {
        return BuildMusicBrainzResourceKey(sourceId, "recording", mbid);
    }

    public static string BuildMusicBrainzResourceKey(string sourceId, string resourceKind, string mbid) =>
        $"musicbrainz:{Normalize(resourceKind)}:v3:{Normalize(sourceId)}:{Normalize(mbid)}";

    public static string BuildMusicBrainzNegativeKey(string positiveKey) =>
        $"negative:{positiveKey}";

    #endregion

    #region Odesli Keys

    public static string BuildOdesliTidalToSpotifyKey(string tidalTrackId)
    {
        return $"odesli:tidal-to-spotify:v2:{Digest(tidalTrackId.Trim())}";
    }

    public static string BuildOdesliUrlToSpotifyKey(string musicUrl)
    {
        return $"odesli:url-to-spotify:v2:{HashOdesliUrl(musicUrl)}";
    }

    public static string BuildOdesliTranslationKey(string sourceUrl, string targetPlatform)
    {
        return $"odesli:translate:v2:{HashOdesliUrl(sourceUrl)}:{Normalize(targetPlatform)}";
    }

    private static string HashOdesliUrl(string value) =>
        Digest(value);

    private static string DigestIdentity(params object?[] values) =>
        Digest(string.Join('\u001f', values.Select(value => Normalize(
            value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : value?.ToString()))));

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    #endregion
}
