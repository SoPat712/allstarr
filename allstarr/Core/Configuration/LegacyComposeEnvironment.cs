using System.Collections;
using System.Security.Cryptography;
using System.Text;

namespace allstarr.Core.Configuration;

/// <summary>
/// Rebuilds a version 2 settings document from the process environment, for installs whose old compose file
/// passed every setting to the container instead of mounting a .env file.
/// </summary>
public static class LegacyComposeEnvironment
{
    // Every "Section__Key=${LEGACY_NAME:-default}" line of the version 2 compose file, in file order.
    // A test compares this table with the saved version 2 compose file so the two cannot drift apart.
    internal static readonly IReadOnlyList<(string Variable, string LegacyKey)> ComposeVariables =
    [
        ("Backend__Type", "BACKEND_TYPE"),
        ("Admin__BindAnyIp", "ADMIN_BIND_ANY_IP"),
        ("Admin__TrustedSubnets", "ADMIN_TRUSTED_SUBNETS"),
        ("Redis__Enabled", "REDIS_ENABLED"),
        ("Cache__SearchResultsMinutes", "CACHE_SEARCH_RESULTS_MINUTES"),
        ("Cache__PlaylistImagesHours", "CACHE_PLAYLIST_IMAGES_HOURS"),
        ("Cache__SpotifyPlaylistItemsHours", "CACHE_SPOTIFY_PLAYLIST_ITEMS_HOURS"),
        ("Cache__SpotifyMatchedTracksDays", "CACHE_SPOTIFY_MATCHED_TRACKS_DAYS"),
        ("Cache__LyricsDays", "CACHE_LYRICS_DAYS"),
        ("Cache__GenreDays", "CACHE_GENRE_DAYS"),
        ("Cache__MetadataDays", "CACHE_METADATA_DAYS"),
        ("Cache__OdesliLookupDays", "CACHE_ODESLI_LOOKUP_DAYS"),
        ("Cache__ProxyImagesDays", "CACHE_PROXY_IMAGES_DAYS"),
        ("Cache__TranscodeCacheMinutes", "CACHE_TRANSCODE_MINUTES"),
        ("Subsonic__Url", "SUBSONIC_URL"),
        ("Subsonic__ExplicitFilter", "EXPLICIT_FILTER"),
        ("Subsonic__DownloadMode", "DOWNLOAD_MODE"),
        ("Subsonic__MusicService", "MUSIC_SERVICE"),
        ("Subsonic__StorageMode", "STORAGE_MODE"),
        ("Subsonic__CacheDurationHours", "CACHE_DURATION_HOURS"),
        ("Subsonic__EnableExternalPlaylists", "ENABLE_EXTERNAL_PLAYLISTS"),
        ("Subsonic__PlaylistsDirectory", "PLAYLISTS_DIRECTORY"),
        ("Jellyfin__Url", "JELLYFIN_URL"),
        ("Jellyfin__ApiKey", "JELLYFIN_API_KEY"),
        ("Jellyfin__UserId", "JELLYFIN_USER_ID"),
        ("Jellyfin__LibraryId", "JELLYFIN_LIBRARY_ID"),
        ("Jellyfin__ClientUsername", "JELLYFIN_CLIENT_USERNAME"),
        ("Jellyfin__ExplicitFilter", "EXPLICIT_FILTER"),
        ("Jellyfin__DownloadMode", "DOWNLOAD_MODE"),
        ("Jellyfin__MusicService", "MUSIC_SERVICE"),
        ("Jellyfin__StorageMode", "STORAGE_MODE"),
        ("Jellyfin__CacheDurationHours", "CACHE_DURATION_HOURS"),
        ("Jellyfin__EnableExternalPlaylists", "ENABLE_EXTERNAL_PLAYLISTS"),
        ("Jellyfin__PlaylistsDirectory", "PLAYLISTS_DIRECTORY"),
        ("SpotifyImport__Enabled", "SPOTIFY_IMPORT_ENABLED"),
        ("SpotifyImport__SyncStartHour", "SPOTIFY_IMPORT_SYNC_START_HOUR"),
        ("SpotifyImport__SyncStartMinute", "SPOTIFY_IMPORT_SYNC_START_MINUTE"),
        ("SpotifyImport__SyncWindowHours", "SPOTIFY_IMPORT_SYNC_WINDOW_HOURS"),
        ("SpotifyImport__MatchingIntervalHours", "SPOTIFY_IMPORT_MATCHING_INTERVAL_HOURS"),
        ("SpotifyImport__Playlists", "SPOTIFY_IMPORT_PLAYLISTS"),
        ("SpotifyImport__PlaylistIds", "SPOTIFY_IMPORT_PLAYLIST_IDS"),
        ("SpotifyImport__PlaylistNames", "SPOTIFY_IMPORT_PLAYLIST_NAMES"),
        ("SpotifyImport__PlaylistLocalTracksPositions", "SPOTIFY_IMPORT_PLAYLIST_LOCAL_TRACKS_POSITIONS"),
        ("SpotifyApi__Enabled", "SPOTIFY_API_ENABLED"),
        ("SpotifyApi__SessionCookie", "SPOTIFY_API_SESSION_COOKIE"),
        ("SpotifyApi__SessionCookieSetDate", "SPOTIFY_API_SESSION_COOKIE_SET_DATE"),
        ("SpotifyApi__CacheDurationMinutes", "SPOTIFY_API_CACHE_DURATION_MINUTES"),
        ("SpotifyApi__RateLimitDelayMs", "SPOTIFY_API_RATE_LIMIT_DELAY_MS"),
        ("SpotifyApi__PreferIsrcMatching", "SPOTIFY_API_PREFER_ISRC_MATCHING"),
        ("SpotifyApi__LyricsApiUrl", "SPOTIFY_LYRICS_API_URL"),
        ("Scrobbling__Enabled", "SCROBBLING_ENABLED"),
        ("Scrobbling__LocalTracksEnabled", "SCROBBLING_LOCAL_TRACKS_ENABLED"),
        ("Scrobbling__SyntheticLocalPlayedSignalEnabled", "SCROBBLING_SYNTHETIC_LOCAL_PLAYED_SIGNAL_ENABLED"),
        ("Scrobbling__LastFm__Enabled", "SCROBBLING_LASTFM_ENABLED"),
        ("Scrobbling__LastFm__ApiKey", "SCROBBLING_LASTFM_API_KEY"),
        ("Scrobbling__LastFm__SharedSecret", "SCROBBLING_LASTFM_SHARED_SECRET"),
        ("Scrobbling__LastFm__SessionKey", "SCROBBLING_LASTFM_SESSION_KEY"),
        ("Scrobbling__LastFm__Username", "SCROBBLING_LASTFM_USERNAME"),
        ("Scrobbling__LastFm__Password", "SCROBBLING_LASTFM_PASSWORD"),
        ("Scrobbling__ListenBrainz__Enabled", "SCROBBLING_LISTENBRAINZ_ENABLED"),
        ("Scrobbling__ListenBrainz__UserToken", "SCROBBLING_LISTENBRAINZ_USER_TOKEN"),
        ("Debug__LogAllRequests", "DEBUG_LOG_ALL_REQUESTS"),
        ("Debug__RedactSensitiveRequestValues", "DEBUG_REDACT_SENSITIVE_REQUEST_VALUES"),
        ("SquidWTF__Quality", "SQUIDWTF_QUALITY"),
        ("SquidWTF__MinRequestIntervalMs", "SQUIDWTF_MIN_REQUEST_INTERVAL_MS"),
        ("Deezer__Arl", "DEEZER_ARL"),
        ("Deezer__ArlFallback", "DEEZER_ARL_FALLBACK"),
        ("Deezer__Quality", "DEEZER_QUALITY"),
        ("Deezer__MinRequestIntervalMs", "DEEZER_MIN_REQUEST_INTERVAL_MS"),
        ("Qobuz__UserAuthToken", "QOBUZ_USER_AUTH_TOKEN"),
        ("Qobuz__UserId", "QOBUZ_USER_ID"),
        ("Qobuz__Quality", "QOBUZ_QUALITY"),
        ("Qobuz__MinRequestIntervalMs", "QOBUZ_MIN_REQUEST_INTERVAL_MS"),
        ("MusicBrainz__Enabled", "MUSICBRAINZ_ENABLED"),
        ("MusicBrainz__Username", "MUSICBRAINZ_USERNAME"),
        ("MusicBrainz__Password", "MUSICBRAINZ_PASSWORD")
    ];

    private static readonly HashSet<string> ComposeVariableNames =
        ComposeVariables.Select(item => item.Variable).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> ReadProcessEnvironment()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            if (variable.Key is string key && variable.Value is string value) values[key] = value;
        return values;
    }

    /// <summary>
    /// Returns KEY=value lines in version 2 names, or null when the environment holds no name the import knows.
    /// A plain version 2 name wins over the compose variable that maps to it; absent variables are not written.
    /// </summary>
    public static byte[]? BuildDocument(IReadOnlyDictionary<string, string> environment)
    {
        var ordered = environment.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in ordered) lookup.TryAdd(key, value);

        var lines = new List<(string Key, string Value)>();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in ordered)
        {
            if (ComposeVariableNames.Contains(key) || !LegacyEnvParser.Recognizes(key)) continue;
            var name = key.ToUpperInvariant();
            if (written.Add(name)) lines.Add((name, value));
        }

        foreach (var group in ComposeVariables.GroupBy(item => item.LegacyKey, StringComparer.Ordinal))
        {
            if (written.Contains(group.Key)) continue;
            // Both media-server sections carry the same shared settings; prefer whichever one is filled in.
            string? chosen = null;
            foreach (var (variable, _) in group)
                if (lookup.TryGetValue(variable, out var value) && (chosen == null || (chosen.Length == 0 && value.Length > 0)))
                    chosen = value;
            if (chosen == null) continue;
            written.Add(group.Key);
            lines.Add((group.Key, chosen));
        }

        return lines.Count == 0 ? null : Write(lines);
    }

    /// <summary>True when the document carries at least one value the import would act on, not only deployment details.</summary>
    public static bool HasImportableValues(ReadOnlyMemory<byte> document)
    {
        try
        {
            return LegacyEnvParser.Parse(document).Entries.Any(item => item.Value.Length > 0 && item.Disposition is
                LegacyEnvDisposition.DurableSetting or LegacyEnvDisposition.ProviderAccount or LegacyEnvDisposition.PerUserManual or
                LegacyEnvDisposition.PlaylistHandoff or LegacyEnvDisposition.ExtensionRegistry);
        }
        // A malformed old value still marks a version 2 install; the preview explains the problem.
        catch (LegacyEnvParseException) { return true; }
    }

    internal static byte[] Write(IEnumerable<(string Key, string Value)> lines)
    {
        var buffer = new byte[LegacyEnvParser.MaxBytes + 1];
        var count = 0;
        try
        {
            foreach (var (key, value) in lines)
            {
                Append(buffer, ref count, key);
                Append(buffer, ref count, "=");
                AppendValue(buffer, ref count, value);
                Append(buffer, ref count, "\n");
            }
            return buffer.AsSpan(0, count).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static void AppendValue(byte[] buffer, ref int count, string value)
    {
        if (value.Length == 0) return;
        if (value.AsSpan().IndexOfAny('\'', '\n', '\r') < 0)
        {
            // Single quotes keep the value exactly as it is, including JSON and surrounding spaces.
            Append(buffer, ref count, "'");
            Append(buffer, ref count, value);
            Append(buffer, ref count, "'");
            return;
        }

        Append(buffer, ref count, "\"");
        var remaining = value.AsSpan();
        while (remaining.Length > 0)
        {
            var index = remaining.IndexOfAny("\\\"\n\r".AsSpan());
            if (index < 0) { Append(buffer, ref count, remaining); break; }
            Append(buffer, ref count, remaining[..index]);
            Append(buffer, ref count, remaining[index] switch { '\n' => "\\n", '\r' => "\\r", '"' => "\\\"", _ => "\\\\" });
            remaining = remaining[(index + 1)..];
        }
        Append(buffer, ref count, "\"");
    }

    private static void Append(byte[] buffer, ref int count, ReadOnlySpan<char> text)
    {
        var needed = Encoding.UTF8.GetByteCount(text);
        if (count + needed > LegacyEnvParser.MaxBytes)
            throw new LegacyEnvMigrationException("mounted_env_unavailable",
                "The settings in the container environment exceed the import limit. Upload your saved .env file instead.");
        count += Encoding.UTF8.GetBytes(text, buffer.AsSpan(count));
    }
}
