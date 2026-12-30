using allstarr.Core.Downloads;
using allstarr.Models.Domain;

namespace allstarr.Services.Local;

/// <summary>The files provider songs were saved to, and the ids Allstarr gives those songs.</summary>
public interface ILocalLibraryService
{
    Task<string?> GetLocalPathForExternalSongAsync(
        DownloadedSongMappingScope scope,
        string externalProvider,
        string externalId);

    Task RegisterDownloadedSongAsync(
        DownloadedSongMappingScope scope,
        Song song,
        string localPath);

    (bool isExternal, string? provider, string? externalId) ParseSongId(string songId);

    /// <summary>Reads ext-{provider}-{type}-{id}, and the older ext-{provider}-{id}, which names a song.</summary>
    (bool isExternal, string? provider, string? type, string? externalId) ParseExternalId(string id);
}

public class LocalLibraryService : ILocalLibraryService
{
    private readonly ILogger<LocalLibraryService> _logger;
    private readonly IDownloadedSongMappingStore _downloadedSongs;

    public LocalLibraryService(
        IConfiguration configuration,
        IDownloadedSongMappingStore downloadedSongs,
        ILogger<LocalLibraryService> logger)
    {
        _downloadedSongs = downloadedSongs;
        _logger = logger;
        Directory.CreateDirectory(configuration["Library:DownloadPath"] ?? Path.Combine(Directory.GetCurrentDirectory(), "downloads"));
    }

    public async Task<string?> GetLocalPathForExternalSongAsync(
        DownloadedSongMappingScope scope,
        string externalProvider,
        string externalId)
    {
        var mapping = await _downloadedSongs.FindAsync(
            scope,
            NormalizeProvider(externalProvider),
            externalId.Trim());
        return await ExistingPathAsync(mapping);
    }

    public async Task RegisterDownloadedSongAsync(
        DownloadedSongMappingScope scope,
        Song song,
        string localPath)
    {
        if (song.ExternalProvider == null || song.ExternalId == null) return;

        await _downloadedSongs.UpsertAsync(new DownloadedSongMappingEntity
        {
            Id = Guid.CreateVersion7(),
            ScopeKey = scope.Key,
            ProviderAccountId = scope.ProviderAccountId,
            AudioQuality = scope.AudioQuality,
            ProviderId = NormalizeProvider(song.ExternalProvider),
            ExternalId = song.ExternalId.Trim(),
            LocalPath = Path.GetFullPath(localPath),
            Title = song.Title,
            Artist = song.Artist,
            Album = song.Album,
            DownloadedAt = DateTimeOffset.UtcNow,
            Revision = 1
        });
    }

    private async Task<string?> ExistingPathAsync(DownloadedSongMappingEntity? mapping)
    {
        if (mapping == null) return null;
        if (File.Exists(mapping.LocalPath)) return mapping.LocalPath;

        await _downloadedSongs.RemoveAsync(mapping.Id, mapping.Revision);
        _logger.LogDebug(
            "Removed stale downloaded-song mapping for {ProviderId}:{ExternalId} because its file is missing",
            mapping.ProviderId,
            mapping.ExternalId);
        return null;
    }

    public (bool isExternal, string? provider, string? externalId) ParseSongId(string songId)
    {
        var (isExternal, provider, _, externalId) = ParseExternalId(songId);
        return (isExternal, provider, externalId);
    }

    public (bool isExternal, string? provider, string? type, string? externalId) ParseExternalId(string id) =>
        ParseExternalResource(id);

    public static (bool isExternal, string? provider, string? type, string? externalId) ParseExternalResource(string id)
    {
        if (!id.StartsWith("ext-", StringComparison.Ordinal))
        {
            return (false, null, null, null);
        }

        var remainder = id[4..];

        // Provider ids may contain hyphens, so the first type marker ends the provider. Only the song's own id may
        // contain another one ("ext-deezer-album-x-song-1" is an album).
        var found = new[] { "song", "album", "artist", "playlist" }
            .Select(type => (Type: type, Marker: $"-{type}-", Index: remainder.IndexOf($"-{type}-", StringComparison.OrdinalIgnoreCase)))
            .Where(item => item.Index > 0 && item.Index + item.Marker.Length < remainder.Length)
            .OrderBy(item => item.Index)
            .FirstOrDefault();
        if (found.Type != null)
        {
            return (true,
                remainder[..found.Index],
                found.Type,
                remainder[(found.Index + found.Marker.Length)..]);
        }

        var firstSeparator = remainder.IndexOf('-');
        if (firstSeparator > 0 && firstSeparator + 1 < remainder.Length)
        {
            var provider = remainder[..firstSeparator];
            var externalId = remainder[(firstSeparator + 1)..];
            return (true, provider, "song", externalId);
        }

        return (false, null, null, null);
    }

    private static string NormalizeProvider(string providerId) =>
        providerId.Trim().ToLowerInvariant();
}
