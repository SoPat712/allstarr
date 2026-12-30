using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Cronos;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Settings;

namespace allstarr.Core.Configuration;

public enum LegacyEnvDisposition
{
    DurableSetting,
    ProviderAccount,
    DeploymentChecklist,
    PerUserManual,
    PlaylistHandoff,
    IgnoredDeprecated,
    Unknown,
    ExtensionRegistry
}

public sealed record LegacyEnvEntry(
    string Key,
    string Value,
    int LineNumber,
    LegacyEnvDisposition Disposition,
    string Action,
    string Reason,
    bool Sensitive,
    string? DurableKey = null,
    string? ProviderId = null,
    IReadOnlyList<int>? OverriddenLineNumbers = null,
    bool ExamplePlaceholder = false);

public sealed record LegacyPlaylistHandoff(
    string Name,
    string SourcePlaylistId,
    string JellyfinTargetPlaylistId,
    string LocalTracksPosition,
    string SyncSchedule,
    bool HasLegacyOwner,
    string Action = "requires_target_selection",
    string? Reason = null,
    string? TargetProtocol = null,
    string? TargetBackendInstanceId = null);

public sealed record LegacyEnvDocument(
    string SourceSha256,
    IReadOnlyList<LegacyEnvEntry> Entries,
    IReadOnlyList<LegacyPlaylistHandoff> Playlists)
{
    // What a tolerant read passed over, in plain words without any value from the file.
    public IReadOnlyList<string> Skipped { get; init; } = [];
}

public sealed class LegacyEnvParseException(string message) : Exception(message);

public static class LegacyEnvParser
{
    public const string ParserVersion = "legacy-env-v2";
    public const int MaxBytes = 1024 * 1024;
    private const int MaxEntries = 1000;
    private const int MaxValueCharacters = 64 * 1024;
    public const string PlaceholderReason = "Not set: this is the example text from the version 2 setup files, not a real value.";

    // Exact example values that version 2's .env.example and setup guide shipped. A copied example is not a
    // credential, so it is treated like an empty value and never creates an account or a setting.
    private static readonly IReadOnlyDictionary<string, string> ExamplePlaceholders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DEEZER_ARL"] = "your-deezer-arl-token",
            ["JELLYFIN_API_KEY"] = "your-api-key-here",
            ["JELLYFIN_USER_ID"] = "your-user-id-here",
            ["SCROBBLING_LASTFM_API_KEY"] = "your-api-key",
            ["SCROBBLING_LASTFM_SHARED_SECRET"] = "your-shared-secret",
            ["SCROBBLING_LASTFM_USERNAME"] = "your-username",
            ["SCROBBLING_LASTFM_PASSWORD"] = "your-password",
            ["SCROBBLING_LISTENBRAINZ_USER_TOKEN"] = "your-token-here"
        };

    internal static bool IsExamplePlaceholder(string key, string value) =>
        ExamplePlaceholders.TryGetValue(key, out var placeholder) && value.Equals(placeholder, StringComparison.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> DurableAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PUBLIC_LISTENER_URL"] = "Gateway:PublicListenerUrl",
            ["BACKEND_MUSIC_LIBRARY_IDS"] = "Backend:MusicLibraryIds",
            ["JELLYFIN_LIBRARY_ID"] = "Backend:MusicLibraryIds",
            ["MUSICBRAINZ_SOURCE_ID"] = "MusicBrainz:SourceId",
            ["MUSICBRAINZ_BASE_URL"] = "MusicBrainz:BaseUrl",
            ["MUSICBRAINZ_SECOND_BASE_URL"] = "MusicBrainz:SecondBaseUrl",
            ["MUSICBRAINZ_RATE_LIMIT_MS"] = "MusicBrainz:RateLimitMs",
            ["MUSICBRAINZ_AUTHORIZED_USER_AGENT_OVERRIDE"] = "MusicBrainz:AuthorizedUserAgentOverride",
            ["CHALLENGE_SOLVER_URL"] = "ChallengeSolver:Url",
            ["CHALLENGE_SOLVER_TIMEOUT_SECONDS"] = "ChallengeSolver:TimeoutSeconds",
            ["ODESLI_ENABLED"] = "Odesli:Enabled",
            ["ODESLI_RATE_LIMIT_MS"] = "Odesli:RateLimitMs",
            ["EXTENSIONS_ALLOW_REMOTE_INSTALL"] = "Extensions:AllowRemoteInstall",
            ["DEBUG_LOG_ALL_REQUESTS"] = "Debug:LogAllRequests",
            ["NEW_VERSION_CHECK_ENABLED"] = NewVersionCheck.EnabledKey,
            ["STORAGE_BACKUP_RETENTION_COUNT"] = "Storage:BackupRetentionCount",
            ["EVENT_LOG_RETENTION_DAYS"] = "Operations:EventLog:RetentionDays",
            ["EVENT_LOG_MAXIMUM_ROWS"] = "Operations:EventLog:MaximumRows",
            ["EVENT_LOG_CLEANUP_INTERVAL_MINUTES"] = "Operations:EventLog:CleanupIntervalMinutes",
            ["EVENT_LOG_CLEANUP_BATCH_SIZE"] = "Operations:EventLog:CleanupBatchSize",
            ["EVENT_LOG_JOB_HISTORY_RETENTION_DAYS"] = "Operations:EventLog:JobHistoryRetentionDays",
            ["CORS_ALLOWED_ORIGINS"] = "Cors:AllowedOrigins",
            ["CORS__ALLOWED_ORIGINS"] = "Cors:AllowedOrigins",
            ["CORS_ALLOWED_METHODS"] = "Cors:AllowedMethods",
            ["CORS__ALLOWED_METHODS"] = "Cors:AllowedMethods",
            ["CORS_ALLOWED_HEADERS"] = "Cors:AllowedHeaders",
            ["CORS__ALLOWED_HEADERS"] = "Cors:AllowedHeaders",
            ["CORS_ALLOW_CREDENTIALS"] = "Cors:AllowCredentials",
            ["CORS__ALLOW_CREDENTIALS"] = "Cors:AllowCredentials",
            ["LISTENERS_CAN_CONNECT_OWN_ACCOUNTS"] = "ProviderAccounts:ListenersCanConnectOwnAccounts",
            ["CLIENT_API_ENABLED"] = "ClientApi:Enabled",
            ["LYRICS_TRANSLATION_ENABLED"] = "Lyrics:Translation:Enabled",
            ["LYRICS_TRANSLATION_LIBRETRANSLATE_URL"] = "Lyrics:Translation:LibreTranslateUrl",
            ["LYRICS_WRITE_CHOSEN_TO_FILE"] = "Lyrics:WriteChosenToFile",
            ["EXPLICIT_FILTER"] = "Library:ExplicitFilter",
            ["DOWNLOAD_MODE"] = "Library:DownloadMode",
            ["STORAGE_MODE"] = "Library:StorageMode",
            ["CACHE_DURATION_HOURS"] = "Library:CacheDurationHours",
            ["ENABLE_EXTERNAL_PLAYLISTS"] = "Library:EnableExternalPlaylists",
            ["MATCHING_LOCAL_PREFERENCE_PERCENT"] = "Matching:LocalPreferencePercent",
            ["PLAYLISTS_DIRECTORY"] = "Library:PlaylistsDirectory",
            ["SPOTIFY_IMPORT_ENABLED"] = "SpotifyImport:Enabled",
            ["SPOTIFY_IMPORT_MATCHING_INTERVAL_HOURS"] = "SpotifyImport:MatchingIntervalHours",
            ["SPOTIFY_PATHFINDER_ENDPOINT"] = "SpotifyApi:PathfinderEndpoint",
            ["SPOTIFY_LIBRARY_QUERY_HASH"] = "SpotifyApi:LibraryQueryHash",
            ["SPOTIFY_PLAYLIST_QUERY_HASH"] = "SpotifyApi:PlaylistQueryHash",
            ["SPOTIFY_LIKED_SONGS_QUERY_HASH"] = "SpotifyApi:LikedSongsQueryHash",
            ["SPOTIFY_TOTP_SECRETS_URL"] = "SpotifyApi:TotpSecretsUrl",
            ["SPOTIFY_TOKEN_ENDPOINT"] = "SpotifyApi:TokenEndpoint",
            ["SPOTIFY_API_CACHE_DURATION_MINUTES"] = "SpotifyApi:CacheDurationMinutes",
            ["SPOTIFY_API_RATE_LIMIT_DELAY_MS"] = "SpotifyApi:RateLimitDelayMs",
            ["SPOTIFY_API_PREFER_ISRC_MATCHING"] = "SpotifyApi:PreferIsrcMatching",
            ["SCROBBLING_ENABLED"] = "Scrobbling:Enabled",
            ["SCROBBLING_LOCAL_TRACKS_ENABLED"] = "Scrobbling:LocalTracksEnabled",
            ["SCROBBLING_SYNTHETIC_LOCAL_PLAYED_SIGNAL_ENABLED"] = "Scrobbling:SyntheticLocalPlayedSignalEnabled",
            ["SCROBBLING_LASTFM_ENABLED"] = "Scrobbling:LastFm:Enabled",
            ["SCROBBLING_LISTENBRAINZ_ENABLED"] = "Scrobbling:ListenBrainz:Enabled",
            ["PLAYBACK_START_PREFERENCE"] = "Playback:StartPreference",
            ["PLAYBACK_LASTFM_SIMILAR_ENABLED"] = "Playback:LastFmSimilarEnabled",
            ["PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED"] = "Playback:ListenBrainzSimilarEnabled",
            ["PLAYBACK_DEEZER_SIMILAR_ENABLED"] = "Playback:DeezerSimilarEnabled",
            ["AUDIO_QUALITY"] = "Audio:Quality",
            ["DEEZER_QUALITY"] = "Deezer:Quality",
            ["DEEZER_MIN_REQUEST_INTERVAL_MS"] = "Deezer:MinRequestIntervalMs",
            ["QOBUZ_QUALITY"] = "Qobuz:Quality",
            ["QOBUZ_MIN_REQUEST_INTERVAL_MS"] = "Qobuz:MinRequestIntervalMs",
            ["LYRICSPLUS_URL"] = "LyricsPlus:BaseUrl",
            ["APPLE_DOWNLOAD_URL"] = "AppleDownload:BaseUrl",
            ["APPLE_DOWNLOAD_QUALITY"] = "AppleDownload:Quality",
            ["APPLE_MUSIC_QUALITY"] = "AppleDownload:Quality",
            ["MULTI_PROVIDER_METADATA_ORDER"] = "Providers:MetadataOrder",
            ["MULTI_PROVIDER_DOWNLOAD_ORDER"] = "Providers:DownloadOrder",
            ["MULTI_PROVIDER_STREAMING_ORDER"] = "Providers:StreamingOrder",
            ["MULTI_PROVIDER_PLAYLIST_ORDER"] = "Providers:PlaylistOrder",
            ["MULTI_PROVIDER_LYRICS_ORDER"] = "Providers:LyricsOrder",
            ["MULTI_PROVIDER_ENABLED_SEARCH"] = "Providers:EnabledSearch",
            ["MULTI_PROVIDER_ENABLED_PLAYLIST"] = "Providers:EnabledPlaylist",
            ["MULTI_PROVIDER_DISABLED_PROVIDERS"] = "Providers:Disabled",
            ["CACHE_SEARCH_RESULTS_MINUTES"] = "Cache:SearchResultsMinutes",
            ["CACHE_SEARCH_BUDGET_MILLISECONDS"] = "Cache:SearchBudgetMilliseconds",
            ["CACHE_SEARCH_APP_WAIT_MILLISECONDS"] = "Cache:SearchAppWaitMilliseconds",
            ["CACHE_SEARCH_FIRST_ANSWER_MILLISECONDS"] = "Cache:SearchFirstAnswerMilliseconds",
            ["CACHE_SEARCH_BACKGROUND_SECONDS"] = "Cache:SearchBackgroundSeconds",
            ["CACHE_SEARCH_FAILURE_COOLDOWN_SECONDS"] = "Cache:SearchFailureCooldownSeconds",
            ["CACHE_PLAYLIST_IMAGES_HOURS"] = "Cache:PlaylistImagesHours",
            ["CACHE_LYRICS_DAYS"] = "Cache:LyricsDays",
            ["CACHE_GENRE_DAYS"] = "Cache:GenreDays",
            ["CACHE_METADATA_DAYS"] = "Cache:MetadataDays",
            ["CACHE_ODESLI_LOOKUP_DAYS"] = "Cache:OdesliLookupDays",
            ["CACHE_PROXY_IMAGES_DAYS"] = "Cache:ProxyImagesDays",
            ["CACHE_AUDIO_MAXIMUM_GIB"] = "Cache:AudioMaximumGiB",
            ["PROVIDER_STREAMS_PER_LISTENER"] = "Playback:ProviderStreamsPerListener",
            ["MEDIA_MAXIMUM_CONCURRENT_CONVERSIONS"] = "Media:MaximumConcurrentConversions",
            ["CACHE_MEDIA_MAXIMUM_MEGABYTES"] = "Cache:MediaMaximumMegabytes",
            ["CACHE_MEDIA_MAXIMUM_ENTRY_MEGABYTES"] = "Cache:MediaMaximumEntryMegabytes",
            ["CACHE_MEDIA_CLEANUP_FILE_LIMIT"] = "Cache:MediaCleanupFileLimit",
            ["CACHE_TRANSCODE_MINUTES"] = "Cache:TranscodeCacheMinutes"
        };

    private static readonly IReadOnlyDictionary<string, string> ProviderSecrets =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SPOTIFY_API_SESSION_COOKIE"] = "spotify",
            ["SPOTIFY_API_SESSION_COOKIE_SET_DATE"] = "spotify",
            ["DEEZER_ARL"] = "deezer",
            ["DEEZER_ARL_FALLBACK"] = "deezer",
            ["QOBUZ_USER_AUTH_TOKEN"] = "qobuz",
            ["QOBUZ_USER_ID"] = "qobuz"
        };

    private static readonly HashSet<string> PersonalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SPOTIFY_API_SESSION_COOKIES",
        "SPOTIFY_API_SESSION_COOKIE_SET_DATES",
        "SCROBBLING_LASTFM_API_KEY",
        "SCROBBLING_LASTFM_SHARED_SECRET",
        "SCROBBLING_LASTFM_SESSION_KEY",
        "SCROBBLING_LASTFM_USERNAME",
        "SCROBBLING_LASTFM_PASSWORD",
        "SCROBBLING_LISTENBRAINZ_USER_TOKEN"
    };

    private static readonly HashSet<string> SensitiveDeploymentKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "JELLYFIN_API_KEY",
        "ALLSTARR_STORAGE_CONNECTION_STRING",
        "MUSICBRAINZ_PASSWORD"
    };

    private static readonly HashSet<string> DeploymentKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "POSTGRES_DB", "POSTGRES_USER", "POSTGRES_PASSWORD_FILE", "ALLSTARR_KEYRING_FILE",
        "STORAGE_AUTO_MIGRATE", "ALLSTARR_IMAGE", "PROXY_BIND_ADDRESS", "PROXY_PORT",
        "ADMIN_BIND_ADDRESS", "ADMIN_PORT", "ADMIN__ENABLE_ENV_EXPORT",
        "CORS__ALLOWED_ORIGINS", "CORS__ALLOWED_METHODS", "CORS__ALLOWED_HEADERS", "CORS__ALLOW_CREDENTIALS",
        "BACKEND_TYPE", "Backend__Type", "BACKEND_MUSIC_LIBRARY_IDS", "ADMIN_BIND_ANY_IP", "ADMIN_TRUSTED_SUBNETS", "ADMIN_ENABLE_ENV_EXPORT",
        "ADMIN_BASE_PATH", "ADMIN_OIDC_ENABLED", "ADMIN_OIDC_AUTHORITY", "ADMIN_OIDC_CLIENT_ID",
        "ADMIN_OIDC_CLIENT_SECRET", "ADMIN_OIDC_PUBLIC_URL", "ADMIN_OIDC_DISPLAY_NAME", "ADMIN_PASSWORD_SIGN_IN",
        "CORS_ALLOWED_ORIGINS", "CORS_ALLOWED_METHODS", "CORS_ALLOWED_HEADERS", "CORS_ALLOW_CREDENTIALS",
        "SUBSONIC_URL", "JELLYFIN_URL", "JELLYFIN_API_KEY", "JELLYFIN_USER_ID", "JELLYFIN_CLIENT_USERNAME",
        "JELLYFIN_LIBRARY_ID", "ALLSTARR_STORAGE_PROVIDER", "ALLSTARR_STORAGE_CONNECTION_STRING",
        "ALLSTARR_STORAGE_PASSWORD_FILE", "ALLSTARR_STORAGE_AUTO_MIGRATE",
        "ALLSTARR_STORAGE_ENFORCE_MUTATION_GUARD",
        "ALLSTARR_BACKUP_DIRECTORY", "ALLSTARR_SECRET_KEY_RING_PATH", "ALLSTARR_MULTI_USER_MODE",
        "ALLSTARR_BACKEND_INSTANCE_ID", "ALLSTARR_PROVIDER_ACCOUNT_MANAGEMENT_MODE",
        "ALLSTARR_ALLOW_GLOBAL_ACCOUNTS", "ALLSTARR_ALLOW_GLOBAL_PERSONAL_ACCOUNTS",
        "ALLSTARR_SHARED_DOWNLOADER_ACCOUNT_ID", "LIBRARY_DOWNLOAD_PATH", "LIBRARY_KEPT_PATH",
        "DOWNLOAD_PATH", "KEPT_PATH", "CACHE_PATH",
        "DEBUG_LOG_ALL_REQUESTS", "DEBUG_REDACT_SENSITIVE_REQUEST_VALUES", "MUSICBRAINZ_USERNAME",
        "MUSICBRAINZ_PASSWORD"
    };

    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SPOTIFY_LYRICS_API_URL",
        "MUSIC_SERVICE", "VALKEY_MAX_MEMORY", "REDIS_ENABLED",
        "CACHE_SPOTIFY_MATCHED_TRACKS_DAYS", "CACHE_SPOTIFY_PLAYLIST_ITEMS_HOURS",
        "SQUIDWTF_QUALITY", "SQUIDWTF_MIN_REQUEST_INTERVAL_MS", "MAX_CONCURRENT_DOWNLOADS", "COMPOSE_BAKE",
        "REDIS_CONNECTION_STRING", "REDIS_DATA_PATH", "REDIS_HOST", "REDIS_PORT",
        "REDIS_USERNAME", "REDIS_PASSWORD", "REDIS_DATABASE", "REDIS_DB", "REDIS_SSL",
        "SPOTIFY_IMPORT_SYNC_START_HOUR", "SPOTIFY_IMPORT_SYNC_START_MINUTE",
        "SPOTIFY_IMPORT_SYNC_WINDOW_HOURS", "SPOTIFY_IMPORT_PLAYLIST_IDS",
        "SPOTIFY_IMPORT_PLAYLIST_NAMES", "SPOTIFY_IMPORT_PLAYLIST_LOCAL_TRACKS_POSITIONS",
        "REDIS2VALKEY_ENABLED", "REDIS2VALKEY_MIGRATION", "REDIS_TO_VALKEY_MIGRATION"
    };

    public static bool TryGetDurableAlias(string legacyKey, out string durableKey) =>
        DurableAliases.TryGetValue(legacyKey, out durableKey!);

    internal static IEnumerable<string> DurableAliasKeys => DurableAliases.Keys;

    // True for any name the import knows how to classify, so unrelated process variables are never copied.
    internal static bool Recognizes(string key) =>
        IsValidKey(key) && Classify(key, string.Empty, 0).Disposition != LegacyEnvDisposition.Unknown;

    public static IReadOnlyCollection<string> DurableAliasTargets { get; } =
        DurableAliases.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Reads a version 2 settings file. The dashboard stops at the first line it cannot read, so the person can fix it.
    /// A tolerant read, for the import nobody is watching, passes over such a line as version 2 did and keeps the rest.
    /// </summary>
    public static LegacyEnvDocument Parse(ReadOnlyMemory<byte> source, bool tolerant = false)
    {
        var skipped = new List<string>();
        if (source.IsEmpty || source.Length > MaxBytes)
        {
            throw new LegacyEnvParseException($"The .env file must contain 1 to {MaxBytes} bytes.");
        }

        var bytes = source.ToArray();
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var text = new UTF8Encoding(false, !tolerant).GetString(bytes);
            var entries = new List<LegacyEnvEntry>();
            var entryIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var playlists = new List<LegacyPlaylistHandoff>();
            var assignmentCount = 0;
            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var raw = lines[index];
                var trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                if (trimmed.StartsWith("export ", StringComparison.Ordinal))
                {
                    trimmed = trimmed[7..].TrimStart();
                }

                var separator = trimmed.IndexOf('=');
                if (separator <= 0)
                {
                    if (Skip($"Line {index + 1} is not a KEY=VALUE assignment.")) continue;
                }

                var key = trimmed[..separator].Trim();
                if (!IsValidKey(key))
                {
                    if (Skip($"Line {index + 1} contains an invalid key.")) continue;
                }

                var value = ParseValue(trimmed[(separator + 1)..], index + 1, tolerant);
                if (value.Length > MaxValueCharacters)
                {
                    if (Skip($"The value on line {index + 1} is too large.")) continue;
                }
                var placeholder = IsExamplePlaceholder(key, value);
                if (placeholder) value = "";

                assignmentCount++;
                if (assignmentCount > MaxEntries)
                {
                    Skip($"The .env file contains more than {MaxEntries} settings.");
                    break;
                }

                var entry = Classify(key, value, index + 1);
                if (placeholder)
                    entry = entry with { Reason = PlaceholderReason + " " + entry.Reason, ExamplePlaceholder = true };
                if (entryIndexes.TryGetValue(key, out var priorIndex))
                {
                    var prior = entries[priorIndex];
                    if (entry.Value.Length == 0 && prior.Value.Length > 0)
                    {
                        entries[priorIndex] = prior with
                        {
                            OverriddenLineNumbers = [.. prior.OverriddenLineNumbers ?? [], index + 1]
                        };
                        continue;
                    }
                    entry = entry with
                    {
                        OverriddenLineNumbers = prior.OverriddenLineNumbers is { Count: > 0 } priorLines
                            ? [.. priorLines, prior.LineNumber]
                            : [prior.LineNumber]
                    };
                    entries[priorIndex] = entry;
                }
                else
                {
                    entryIndexes.Add(key, entries.Count);
                    entries.Add(entry);
                }
            }

            if (entries.Count == 0)
            {
                throw new LegacyEnvParseException("The .env file does not contain any settings.");
            }

            ApplyProviderBundleCompleteness(entries);
            ApplyBackendValidation(entries);
            var playlistEntry = entries.SingleOrDefault(entry =>
                entry.Key.Equals("SPOTIFY_IMPORT_PLAYLISTS", StringComparison.OrdinalIgnoreCase));
            if (playlistEntry is { Value.Length: > 0 })
            {
                try { playlists.AddRange(ParsePlaylists(playlistEntry.Value, tolerant ? skipped : null)); }
                catch (LegacyEnvParseException error) when (tolerant) { skipped.Add(error.Message); }
            }
            if (playlists.Count == 0)
            {
                try { playlists.AddRange(ConvertOlderPlaylistLists(entries)); }
                catch (LegacyEnvParseException error) when (tolerant) { skipped.Add(error.Message); }
            }
            return new LegacyEnvDocument(hash, entries, playlists) { Skipped = skipped };
        }
        catch (DecoderFallbackException)
        {
            throw new LegacyEnvParseException("The .env file must be valid UTF-8.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        bool Skip(string problem)
        {
            if (!tolerant) throw new LegacyEnvParseException(problem);
            skipped.Add(problem);
            return true;
        }
    }

    internal static string[] RegistryUrls(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        string[] urls;
        try
        {
            urls = value.TrimStart().StartsWith('[') ? JsonSerializer.Deserialize<string[]>(value) ?? [] :
                value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (JsonException) { throw new ArgumentException("Invalid registry list."); }
        if (urls.Length > 32) throw new ArgumentException("Too many registries.");
        return urls.Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsoluteUri.Length <= 1000
                ? uri.AbsoluteUri : throw new ArgumentException("Invalid registry address."))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    private static LegacyEnvEntry Classify(string key, string value, int line)
    {
        if (key.Equals("SPOTIFY_API_ENABLED", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("SpotifyApi__Enabled", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("MUSICBRAINZ_ENABLED", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("MusicBrainz__Enabled", StringComparison.OrdinalIgnoreCase))
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "source_policy",
                "Availability follows source policy and connected accounts. This duplicate switch is no longer used.", false);
        if (key.Equals("DEBUG_REDACT_SENSITIVE_REQUEST_VALUES", StringComparison.OrdinalIgnoreCase))
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "always_redacted",
                "Sensitive request values are always redacted. The old switch cannot disable protection.", false);
        if (key.StartsWith("ADMIN_OIDC_", StringComparison.OrdinalIgnoreCase))
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "review_single_sign_on",
                "Single sign-on is not brought over. Set it up again in Settings → People and sign-in.", true);
        if (key.Equals("MUSICBRAINZ_USERNAME", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("MUSICBRAINZ_PASSWORD", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("JELLYFIN_CLIENT_USERNAME", StringComparison.OrdinalIgnoreCase))
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "retired_credential",
                "This legacy login field is unused. Public metadata needs no login; media-server scanning access is verified and encrypted separately.", true);
        if (key.Equals("EXTENSION_REPOSITORIES", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                RegistryUrls(value);
                return new(key, value, line, LegacyEnvDisposition.ExtensionRegistry, "import_registry",
                    "Brought over switched off. Turn the registry on in Sources → Services before you install an extension from it.", true);
            }
            catch (ArgumentException)
            {
                return new(key, value, line, LegacyEnvDisposition.ExtensionRegistry, "conflict_invalid_value",
                    "Use HTTPS registry addresses without credentials, query strings or fragments.", true);
            }
        }
        if (key.Equals("APPLE_MUSIC_AIO_URL", StringComparison.OrdinalIgnoreCase))
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "setup_apple",
                "The old Apple service is no longer used. To download from Apple Music, turn on Apple downloads in the setup guide.", true);
        if (key.Equals("MUSIC_SERVICE", StringComparison.OrdinalIgnoreCase) && value.Equals("SquidWTF", StringComparison.OrdinalIgnoreCase))
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "choose_source",
                "SquidWTF is no longer available, and nothing is chosen in its place. To search and play music you do not own, connect a Deezer or Qobuz account, or add the SpotiFLAC extension catalog and install a service from it; the setup guide's \"Choose your sources\" step has its address.", false);
        if (key.Equals("MUSIC_SERVICE", StringComparison.OrdinalIgnoreCase) && value.ToLowerInvariant() is "deezer" or "qobuz")
            return new(key, value.ToLowerInvariant(), line, LegacyEnvDisposition.DurableSetting, "import_if_absent",
                "Your old music source is tried first for streaming. Check the order for the rest in Settings → Music sources.", false, "Providers:StreamingOrder");
        if (key.StartsWith("MULTI_PROVIDER_", StringComparison.OrdinalIgnoreCase))
            value = string.Join(',', value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(item => !item.Equals("squidwtf", StringComparison.OrdinalIgnoreCase) &&
                    !RetiredProviderSettings.IsRetired(item))
                .Select(item => item.Equals("applemusic", StringComparison.OrdinalIgnoreCase) ? ProviderIds.AppleMusicKit : item));
        if (key.Equals("SPOTIFY_IMPORT_PLAYLISTS", StringComparison.OrdinalIgnoreCase))
        {
            return new(key, value, line, LegacyEnvDisposition.PlaylistHandoff,
                "requires_target_selection",
                "Convert each legacy playlist into a durable playlist link after its account and backend owner are resolved.",
                true);
        }

        if (IgnoredKeys.Contains(key) || key.StartsWith("SPOTIFY_IMPORT_PLAYLIST_", StringComparison.OrdinalIgnoreCase))
        {
            var reason = key.Equals("MUSIC_SERVICE", StringComparison.OrdinalIgnoreCase)
                ? "The single-provider MUSIC_SERVICE switch is deprecated; choose capability-specific provider routing after migration."
                : "This legacy value has no automatic target and is retained only for manual review.";
            return new(key, value, line, LegacyEnvDisposition.IgnoredDeprecated, "deprecated_manual_review",
                reason, LooksSensitive(key));
        }

        if (ProviderSecrets.TryGetValue(key, out var provider))
        {
            if (value.Length == 0)
            {
                return new(key, value, line, LegacyEnvDisposition.ProviderAccount, "ignore_empty",
                    "Empty legacy provider fields do not create an account.", true, ProviderId: provider);
            }

            return new(key, value, line, LegacyEnvDisposition.ProviderAccount, "create_disabled_if_missing",
                "Import into a disabled administrator-owned global provider account for explicit review.", true,
                ProviderId: provider);
        }

        if (PersonalKeys.Contains(key))
        {
            return new(key, value, line, LegacyEnvDisposition.PerUserManual, "per_user_manual",
                "Personal credentials require an explicitly selected Allstarr user and are never imported globally.", true);
        }

        if (DeploymentKeys.Contains(key) && !DurableAliases.ContainsKey(key))
        {
            if (key.Equals("BACKEND_TYPE", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Backend__Type", StringComparison.OrdinalIgnoreCase))
            {
                return new(key, value, line, LegacyEnvDisposition.DeploymentChecklist,
                    "quarantine_deployment_backend",
                    "The imported backend is preserved for review but never applied. " +
                    "The explicit deployment backend remains authoritative.",
                    false);
            }

            return new(key, value, line, LegacyEnvDisposition.DeploymentChecklist, "retain_in_deployment",
                "This bootstrap or deployment value remains outside durable runtime settings.",
                SensitiveDeploymentKeys.Contains(key));
        }

        if (DurableAliases.TryGetValue(key, out var durableKey))
        {
            return new(key, value, line, LegacyEnvDisposition.DurableSetting, "import_if_absent",
                "Import into household durable runtime settings.", false, durableKey);
        }

        return new(key, value, line, LegacyEnvDisposition.Unknown, "manual_review",
            "No safe durable migration mapping exists for this key.", LooksSensitive(key));
    }

    // With a skipped list, an entry that cannot be read is noted there and the others are kept.
    private static IReadOnlyList<LegacyPlaylistHandoff> ParsePlaylists(string value, List<string>? skipped = null)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new LegacyEnvParseException("SPOTIFY_IMPORT_PLAYLISTS must be a JSON array.");
            }

            var result = new List<LegacyPlaylistHandoff>();
            var number = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                number++;
                if (item.ValueKind != JsonValueKind.Array)
                {
                    if (Skip("it is not a JSON array")) continue;
                    throw new LegacyEnvParseException("Each legacy Spotify playlist must be a JSON array.");
                }

                var fields = item.EnumerateArray().ToArray();
                if (fields.Length < 2 || fields.Length > 6 || fields.Any(field => field.ValueKind != JsonValueKind.String))
                {
                    if (Skip("it does not hold 2 to 6 texts")) continue;
                    throw new LegacyEnvParseException("Each legacy Spotify playlist must contain 2 to 6 string fields.");
                }

                var name = fields[0].GetString()?.Trim();
                var sourceId = fields[1].GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(sourceId))
                {
                    if (Skip("its name or Spotify id is missing")) continue;
                    throw new LegacyEnvParseException("Legacy Spotify playlist name and source ID are required.");
                }

                var third = fields.Length > 2 ? fields[2].GetString()?.Trim() ?? string.Empty : string.Empty;
                var compact = IsLocalTracksPosition(third);
                var targetId = compact ? string.Empty : third;
                var positionIndex = compact ? 2 : 3;
                var scheduleIndex = compact ? 3 : 4;
                var ownerIndex = compact ? 4 : 5;
                var position = fields.Length > positionIndex &&
                               IsLocalTracksPosition(fields[positionIndex].GetString())
                    ? fields[positionIndex].GetString()!.Trim().ToLowerInvariant()
                    : "first";
                var schedule = fields.Length > scheduleIndex &&
                               !string.IsNullOrWhiteSpace(fields[scheduleIndex].GetString())
                    ? fields[scheduleIndex].GetString()!.Trim()
                    : "0 8 * * *";
                try
                {
                    _ = CronExpression.Parse(schedule, CronFormat.Standard);
                }
                catch (CronFormatException)
                {
                    if (skipped == null)
                        throw new LegacyEnvParseException(
                            $"Legacy Spotify playlist '{name}' has an invalid sync schedule.");
                    skipped.Add($"Playlist {number} has a sync schedule that cannot be read, so it uses the default, every day at 08:00.");
                    schedule = "0 8 * * *";
                }

                result.Add(new LegacyPlaylistHandoff(
                    name.Length <= 200 ? name : name[..200],
                    sourceId!,
                    targetId,
                    position,
                    schedule,
                    fields.Length > ownerIndex && !string.IsNullOrWhiteSpace(fields[ownerIndex].GetString())));
                if (result.Count > 500)
                {
                    if (skipped == null)
                        throw new LegacyEnvParseException("The legacy playlist list contains more than 500 entries.");
                    skipped.Add("The playlist list contains more than 500 entries, so only the first 500 are read.");
                    result.RemoveAt(500);
                    break;
                }
            }

            return result;

            bool Skip(string problem)
            {
                skipped?.Add($"Playlist {number} was passed over: {problem}.");
                return skipped != null;
            }
        }
        catch (JsonException)
        {
            throw new LegacyEnvParseException("SPOTIFY_IMPORT_PLAYLISTS contains invalid JSON.");
        }
    }

    // Version 2 still read the older comma-separated lists when SPOTIFY_IMPORT_PLAYLISTS was empty: each id is a
    // Spotify playlist, named by the same position in the names list (or by its id) and placed first unless "last".
    private static IReadOnlyList<LegacyPlaylistHandoff> ConvertOlderPlaylistLists(List<LegacyEnvEntry> entries)
    {
        int Find(string key) => entries.FindIndex(entry => entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        string[] Values(int index) => index < 0
            ? []
            : entries[index].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var idsIndex = Find("SPOTIFY_IMPORT_PLAYLIST_IDS");
        var namesIndex = Find("SPOTIFY_IMPORT_PLAYLIST_NAMES");
        var positionsIndex = Find("SPOTIFY_IMPORT_PLAYLIST_LOCAL_TRACKS_POSITIONS");
        var ids = Values(idsIndex);
        if (ids.Length == 0)
        {
            return [];
        }
        if (ids.Length > 500)
        {
            throw new LegacyEnvParseException("The legacy playlist list contains more than 500 entries.");
        }

        var names = Values(namesIndex);
        var positions = Values(positionsIndex);
        var result = ids.Select((id, position) =>
        {
            var name = position < names.Length ? names[position] : id;
            return new LegacyPlaylistHandoff(
                name.Length <= 200 ? name : name[..200],
                id,
                string.Empty,
                position < positions.Length && positions[position].Equals("last", StringComparison.OrdinalIgnoreCase) ? "last" : "first",
                "0 8 * * *",
                false);
        }).ToArray();

        entries[idsIndex] = entries[idsIndex] with
        {
            Disposition = LegacyEnvDisposition.PlaylistHandoff,
            Action = "requires_target_selection",
            Reason = "Convert each playlist in the older list into a durable playlist link, as version 2 did when SPOTIFY_IMPORT_PLAYLISTS was empty."
        };
        foreach (var index in new[] { namesIndex, positionsIndex }.Where(found => found >= 0))
        {
            entries[index] = entries[index] with
            {
                Action = "read_with_playlist_ids",
                Reason = "Read together with SPOTIFY_IMPORT_PLAYLIST_IDS to name and order the converted playlists."
            };
        }
        return result;
    }

    private static void ApplyProviderBundleCompleteness(List<LegacyEnvEntry> entries)
    {
        var byKey = entries.ToDictionary(entry => entry.Key, StringComparer.OrdinalIgnoreCase);
        var deezerReady = HasValue(byKey, "DEEZER_ARL");
        var qobuzToken = HasValue(byKey, "QOBUZ_USER_AUTH_TOKEN");
        var qobuzUser = HasValue(byKey, "QOBUZ_USER_ID");
        var spotifyReady = HasValue(byKey, "SPOTIFY_API_SESSION_COOKIE");
        var spotifyDateValid = !HasValue(byKey, "SPOTIFY_API_SESSION_COOKIE_SET_DATE") ||
                               DateTimeOffset.TryParse(
                                   byKey["SPOTIFY_API_SESSION_COOKIE_SET_DATE"].Value,
                                   CultureInfo.InvariantCulture,
                                   DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                                   out _);

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.ProviderId == "deezer" && entry.Value.Length > 0 && !deezerReady)
            {
                entries[index] = entry with
                {
                    Action = "conflict_incomplete",
                    Reason = "A Deezer import requires the primary DEEZER_ARL value; fallback alone is not imported."
                };
            }
            else if (entry.ProviderId == "qobuz" && entry.Value.Length > 0 && (!qobuzToken || !qobuzUser))
            {
                entries[index] = entry with
                {
                    Action = "conflict_incomplete",
                    Reason = "A Qobuz import requires both QOBUZ_USER_AUTH_TOKEN and QOBUZ_USER_ID."
                };
            }
            else if (entry.ProviderId == "spotify" && entry.Value.Length > 0 && !spotifyReady)
            {
                entries[index] = entry with
                {
                    Action = "conflict_incomplete",
                    Reason = "Spotify cookie metadata is imported only with SPOTIFY_API_SESSION_COOKIE."
                };
            }
            else if (entry.Key.Equals("SPOTIFY_API_SESSION_COOKIE_SET_DATE", StringComparison.OrdinalIgnoreCase) &&
                     entry.Value.Length > 0 && !spotifyDateValid)
            {
                entries[index] = entry with
                {
                    Action = "conflict_invalid_value",
                    Reason = "SPOTIFY_API_SESSION_COOKIE_SET_DATE must be a valid date and time."
                };
            }
        }
    }

    private static void ApplyBackendValidation(List<LegacyEnvEntry> entries)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var reason = entry.Key.ToUpperInvariant() switch
            {
                "BACKEND_TYPE" or "BACKEND__TYPE"
                    when !entry.Value.Equals("Jellyfin", StringComparison.OrdinalIgnoreCase) &&
                         !entry.Value.Equals("Subsonic", StringComparison.OrdinalIgnoreCase) =>
                    "The deployment backend must be Jellyfin or Subsonic.",
                "JELLYFIN_URL" or "SUBSONIC_URL" when !IsHttpUrl(entry.Value) =>
                    $"{entry.Key} must be an absolute HTTP or HTTPS URL.",
                _ => null
            };
            if (reason != null)
            {
                entries[index] = entry with { Action = "conflict_invalid_value", Reason = reason };
            }
        }
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        string.IsNullOrEmpty(uri.UserInfo);

    private static bool HasValue(IReadOnlyDictionary<string, LegacyEnvEntry> entries, string key) =>
        entries.TryGetValue(key, out var entry) && entry.Value.Length > 0;

    private static bool IsLocalTracksPosition(string? value) =>
        value?.Trim().Equals("first", StringComparison.OrdinalIgnoreCase) == true ||
        value?.Trim().Equals("last", StringComparison.OrdinalIgnoreCase) == true;

    private static string ParseValue(string raw, int line, bool tolerant)
    {
        var value = raw.Trim();
        if (value.Length < 2 || (value[0] != '\'' && value[0] != '"'))
        {
            return value;
        }

        var quote = value[0];
        if (value[^1] != quote && tolerant)
        {
            // Compose allows a comment after a quoted value; anything else is kept as it stands, as version 2 did.
            var end = value.IndexOf(quote, 1);
            if (end < 0 || value[(end + 1)..].TrimStart() is not ['#', ..]) return value;
            value = value[..(end + 1)];
        }
        if (value[^1] != quote)
        {
            throw new LegacyEnvParseException($"Line {line} contains an unterminated quoted value.");
        }

        value = value[1..^1];
        return quote == '"'
            ? value.Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\r", "\r", StringComparison.Ordinal)
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal)
            : value;
    }

    private static bool IsValidKey(string key) =>
        key.Length is > 0 and <= 200 &&
        (char.IsLetter(key[0]) || key[0] == '_') &&
        key.All(character => char.IsLetterOrDigit(character) || character == '_');

    private static bool LooksSensitive(string key) =>
        key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("COOKIE", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("API_KEY", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("CONNECTION_STRING", StringComparison.OrdinalIgnoreCase);
}
