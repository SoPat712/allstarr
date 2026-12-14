using System.Text.Json;
using allstarr.Core.Downloads;
using Microsoft.Extensions.Options;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using allstarr.Services;

namespace allstarr.Services.Local;

/// <summary>
/// Interface for local music library management
/// </summary>
public interface ILocalLibraryService
{
    /// <summary>
    /// Checks if an external song already exists locally
    /// </summary>
    Task<string?> GetLocalPathForExternalSongAsync(string externalProvider, string externalId);

    Task<string?> GetLocalPathForExternalSongAsync(
        DownloadedSongMappingScope scope,
        string externalProvider,
        string externalId);

    /// <summary>
    /// Registers a downloaded song in the local library
    /// </summary>
    Task RegisterDownloadedSongAsync(Song song, string localPath);

    Task RegisterDownloadedSongAsync(
        DownloadedSongMappingScope scope,
        Song song,
        string localPath);

    /// <summary>
    /// Parses a song ID to determine if it is external or local
    /// </summary>
    (bool isExternal, string? provider, string? externalId) ParseSongId(string songId);

    /// <summary>
    /// Parses an external ID to extract the provider, type and ID
    /// Format: ext-{provider}-{type}-{id} (e.g., ext-deezer-artist-259, ext-deezer-album-96126, ext-deezer-song-12345)
    /// Also supports legacy format: ext-{provider}-{id} (assumes song type)
    /// </summary>
    (bool isExternal, string? provider, string? type, string? externalId) ParseExternalId(string id);

    /// <summary>
    /// Triggers a Subsonic library scan
    /// </summary>
    Task<bool> TriggerLibraryScanAsync();

    /// <summary>
    /// Gets the current scan status
    /// </summary>
    Task<ScanStatus?> GetScanStatusAsync();
}

/// <summary>
/// Local library service implementation
/// </summary>
public class LocalLibraryService : ILocalLibraryService
{
    private readonly string _downloadDirectory;
    private readonly HttpClient _httpClient;
    private readonly SubsonicSettings _subsonicSettings;
    private readonly ILogger<LocalLibraryService> _logger;
    private readonly IDownloadedSongMappingStore _downloadedSongs;

    // Debounce to avoid triggering too many scans
    private DateTime _lastScanTrigger = DateTime.MinValue;
    private readonly TimeSpan _scanDebounceInterval = TimeSpan.FromSeconds(30);

    public LocalLibraryService(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        IOptions<SubsonicSettings> subsonicSettings,
        IDownloadedSongMappingStore downloadedSongs,
        ILogger<LocalLibraryService> logger)
    {
        _downloadDirectory = configuration["Library:DownloadPath"] ?? Path.Combine(Directory.GetCurrentDirectory(), "downloads");
        _httpClient = httpClientFactory.CreateClient();
        _subsonicSettings = subsonicSettings.Value;
        _downloadedSongs = downloadedSongs;
        _logger = logger;

        if (!Directory.Exists(_downloadDirectory))
        {
            Directory.CreateDirectory(_downloadDirectory);
        }
    }

    public async Task<string?> GetLocalPathForExternalSongAsync(string externalProvider, string externalId)
    {
        var mapping = await _downloadedSongs.FindAsync(
            NormalizeProvider(externalProvider),
            externalId.Trim());
        return await ExistingPathAsync(mapping);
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

    public async Task RegisterDownloadedSongAsync(Song song, string localPath)
    {
        if (song.ExternalProvider == null || song.ExternalId == null) return;

        await _downloadedSongs.UpsertAsync(new DownloadedSongMappingEntity
        {
            Id = Guid.CreateVersion7(),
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
        if (!id.StartsWith("ext-"))
        {
            return (false, null, null, null);
        }

        var remainder = id[4..];

        // Provider IDs may contain hyphens, so locate the typed resource marker instead
        // of assuming the provider occupies one dash-delimited segment. The first marker wins: provider IDs never
        // contain one, while an external ID may ("ext-deezer-album-x-song-1" is an album).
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

        // Legacy format: ext-{provider}-{id} (assumes "song" type for backward compatibility)
        // This handles both 3-part IDs and 4+ part IDs where parts[2] is NOT a known type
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

    public async Task<bool> TriggerLibraryScanAsync()
    {
        // Debounce: avoid triggering too many successive scans
        var now = DateTime.UtcNow;
        if (now - _lastScanTrigger < _scanDebounceInterval)
        {
            _logger.LogDebug("Scan debounced - last scan was {Elapsed}s ago",
                (now - _lastScanTrigger).TotalSeconds);
            return true;
        }

        _lastScanTrigger = now;

        try
        {
            // Call Subsonic API to trigger a scan
            // Note: This endpoint works without authentication on most Subsonic/Navidrome servers
            // when called from localhost. For remote servers requiring auth, this would need
            // to be refactored to accept credentials from the controller layer.
            var url = $"{_subsonicSettings.Url}/rest/startScan?f=json";

            _logger.LogInformation("Triggering Subsonic library scan...");

            using var response = await _httpClient.GetAsync(url);

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                _logger.LogInformation("Subsonic scan triggered successfully: {Response}", content);
                return true;
            }
            else
            {
                _logger.LogError("Failed to trigger Subsonic scan: {StatusCode} - Server may require authentication", response.StatusCode);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error triggering Subsonic library scan");
            return false;
        }
    }

    public async Task<ScanStatus?> GetScanStatusAsync()
    {
        try
        {
            // Note: This endpoint works without authentication on most Subsonic/Navidrome servers
            // when called from localhost.
            var url = $"{_subsonicSettings.Url}/rest/getScanStatus?f=json";

            using var response = await _httpClient.GetAsync(url);

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(content);

                if (doc.RootElement.TryGetProperty("subsonic-response", out var subsonicResponse) &&
                    subsonicResponse.TryGetProperty("scanStatus", out var scanStatus))
                {
                    return new ScanStatus
                    {
                        Scanning = scanStatus.TryGetProperty("scanning", out var scanning) && scanning.GetBoolean(),
                        Count = scanStatus.TryGetProperty("count", out var count) ? count.GetInt32() : null
                    };
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting Subsonic scan status");
        }

        return null;
    }
}
