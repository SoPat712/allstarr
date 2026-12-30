using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Configuration;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Models.Admin;

namespace allstarr.Services.Admin;

// The settings the dashboard shows: their labels, help texts and limits.
internal static class AdminUiConfigSections
{
    public static List<AdminUiConfigSection> Build() =>
    [
        Section("operator", "Library and retention", OperatorSettingPolicy.Definitions
            .Where(item => !item.Key.StartsWith("MusicBrainz:", StringComparison.Ordinal) && !item.Key.StartsWith("Lyrics:", StringComparison.Ordinal) && item.Key is not ("Debug:LogAllRequests" or "Gateway:PublicListenerUrl"))
            .Select(item => Field(
                LegacyEnvParser.DurableAliasKeys.First(key => LegacyEnvParser.TryGetDurableAlias(key, out var target) && target == item.Key),
                OperatorSettingLabel(item.Key),
                item.ValueType == RuntimeSettingValueType.Boolean ? "toggle" : item.ValueType == RuntimeSettingValueType.Integer ? "number" : "text",
                "operatorSettings." + item.Key, requiresRestart: item.RequiresRestart, min: item.Minimum, max: item.Maximum,
                placeholder: item.Key == "ChallengeSolver:Url" ? "http://flaresolverr:8191" : null,
                helpText: item.Key == "ChallengeSolver:Url"
                    ? "Optional. Your FlareSolverr or Byparr address, for example http://flaresolverr:8191. Used only for sources that sit behind Cloudflare checks."
                    : item.Key == "ChallengeSolver:TimeoutSeconds" ? "Seconds to wait for the solver. Default: 60."
                    : item.Key == "Cors:AllowedOrigins" ? "For web apps at another address, such as https://music.example.com; separate addresses with commas. With Jellyfin, empty lets any web app connect, as Jellyfin does, and a list allows only those. With Subsonic, each one must be listed."
                    : "Saved in the data folder. Allstarr restarts after saving this setting."))
            .Append(Field("ODESLI_API_KEY", "Optional song.link API key", "password", "operatorSettings.Odesli:ApiKey",
                sensitive: true, requiresRestart: true,
                helpText: "Stored encrypted. Optional; blank clears a saved key. Allstarr restarts after saving."))
            .Append(Field("MUSICLINK_API_KEY", "Optional MusicLink API key", "password", "operatorSettings.MusicLink:ApiKey",
                sensitive: true, requiresRestart: true,
                helpText: "Stored encrypted. A free key from musiclink.one finds songs by ISRC on Apple Music, Spotify, YouTube Music and more. Blank clears it; Allstarr restarts after saving."))
            .Append(Field("SONGPORT_API_KEY", "Optional SongPort API key", "password", "operatorSettings.SongPort:ApiKey",
                sensitive: true, requiresRestart: true,
                helpText: "Stored encrypted. A key from songport.link. Its monthly allowance is small, so it is asked only when the other link services found nothing. Blank clears it; Allstarr restarts after saving."))
            .ToList()),
        Section("general", "Defaults for everyone",
        [
            Field("CLIENT_API_ENABLED", "Apps built for Allstarr", "toggle", "clientApi.enabled",
                helpText: "Lets apps signed in with a music account use Allstarr's extra features (song details, synced lyrics, mixes). Off unless you turn it on."),
            Field(
                "AUDIO_QUALITY",
                "Audio quality",
                "audio-quality",
                "audio.quality",
                AudioQualityPolicy.Steps.ToList(),
                helpText: "Sets the maximum quality Allstarr uses for playback and downloads. A listener's bandwidth limit can lower playback quality."),
            Field("LISTENERS_CAN_CONNECT_OWN_ACCOUNTS", "Listeners can connect their own accounts", "boolean",
                "providerAccounts.listenersCanConnectOwnAccounts",
                helpText: "Allows listeners to add Personal provider accounts. Existing accounts remain usable and removable when turned off."),
            DeploymentField("BACKEND_TYPE", "Music server", "select", "backendType", ["Jellyfin", "Subsonic"]),
            Field("STORAGE_MODE", "Storage mode", "select", "library.storageMode", ["Permanent", "Cache"]),
            Field("DOWNLOAD_MODE", "Downloads", "select", "library.downloadMode", ["Track", "Album"],
                helpText: "What a download saves: just the song, or the whole album it is on."),
            Field("EXPLICIT_FILTER", "Explicit songs", "select", "explicitFilter", ["All", "ExplicitOnly", "CleanOnly"]),
            Field(
                "MATCHING_LOCAL_PREFERENCE_PERCENT",
                "Prefer your own music when unsure",
                "number",
                "matching.localPreferencePercent",
                helpText: "When no version is a clear match, prefer your own copy over a service's if it scores within this many points.",
                min: 0,
                max: 20),
            Field("PLAYBACK_START_PREFERENCE", "Playback start", "select", "playback.startPreference",
                ["FastStart", "Balanced", "BestQuality"],
                helpText: "Default for listeners. Fast start prefers the quickest lossless source; Balanced waits for better quality when it usually starts within three seconds; Best quality always prefers the highest quality."),
            Field(
                "PLAYBACK_LASTFM_SIMILAR_ENABLED",
                "Last.fm similar-song fallback",
                "toggle",
                "playback.lastFmSimilarEnabled",
                helpText: "Uses a connected Last.fm account for similar-song, Instant Mix and tag chart suggestions when the provider has none. Since December 2026 Last.fm answers these reads only for keys whose owner has Last.fm Pro. Default: on."),
            Field(
                "PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED",
                "ListenBrainz similar-song fallback",
                "toggle",
                "playback.listenBrainzSimilarEnabled",
                helpText: "Uses ListenBrainz's public similar recordings and tag radio when the provider and Last.fm have none. A listener's connected ListenBrainz token goes with the reads. Default: on."),
            Field(
                "PLAYBACK_DEEZER_SIMILAR_ENABLED",
                "Deezer similar-song fallback",
                "toggle",
                "playback.deezerSimilarEnabled",
                helpText: "Uses Deezer's public catalog, which needs no account, for artist radio and genre charts when the other sources have none. Default: on."),
            Field(
                "SCROBBLING_LOCAL_TRACKS_ENABLED",
                "Scrobble songs from your own library",
                "toggle",
                "scrobbling.localTracksEnabled",
                helpText: "Off by default. Leave off when your server already scrobbles them (for example Jellyfin's Last.fm or ListenBrainz plugin), so each play counts once. Songs streamed through Allstarr are always scrobbled.")
        ]),
        Section("lyrics", "Lyrics",
        [
            Field("LYRICS_TRANSLATION_ENABLED", "Translate lyrics for apps", "toggle", "operatorSettings.Lyrics:Translation:Enabled",
                helpText: "Translates lyrics on request and shares the result with everyone. Default: on."),
            Field("LYRICS_TRANSLATION_LIBRETRANSLATE_URL", "Optional LibreTranslate URL", "url", "operatorSettings.Lyrics:Translation:LibreTranslateUrl",
                helpText: "Optional HTTP or HTTPS address. Used when Google and MyMemory cannot translate the lyrics."),
            Field("LYRICS_WRITE_CHOSEN_TO_FILE", "Save a chosen lyrics version to the song's file", "toggle", "operatorSettings.Lyrics:WriteChosenToFile",
                helpText: "When an administrator picks another lyrics version for a library song, Allstarr writes it into the file's lyrics tags and hands it to the media server, so everyone gets it. The earlier lyrics are kept in Allstarr's data folder. Default: off.")
        ]),
        Section("paths", "Library paths",
        [
            DeploymentField("LIBRARY_DOWNLOAD_PATH", "Download path", "text", "library.downloadPath"),
            DeploymentField("LIBRARY_KEPT_PATH", "Kept downloads path", "text", "library.keptPath"),
            Field("PLAYLISTS_DIRECTORY", "Playlists directory", "text", "playlistsDirectory")
        ]),
        Section("audio-limits", "Audio limits",
        [
            Field("CACHE_AUDIO_MAXIMUM_GIB", "Maximum audio cache (GiB)", "number", "cache.audioMaximumGiB", min: 1, max: 1024,
                helpText: "Applies to disposable managed audio and temporary read-ahead. Active readers and protected files are preserved. Default: 2 GiB."),
            Field("PROVIDER_STREAMS_PER_LISTENER", "Provider streams per listener", "number", "playback.providerStreamsPerListener", min: 1, max: 64,
                helpText: "Includes opening and active external streams and original downloads. Native backend streams are unaffected. Default: 6."),
            Field("MEDIA_MAXIMUM_CONCURRENT_CONVERSIONS", "Concurrent media conversions", "number", "media.maximumConcurrentConversions", min: 1, max: 16,
                helpText: "Maximum simultaneous core media conversions. New requests use the saved limit without restarting. Default: 2.")
        ]),
        Section("cache", "Cache",
        [
            Field("CACHE_DURATION_HOURS", "Track cache hours", "number", "library.cacheDurationHours", min: 1),
            Field("CACHE_SEARCH_RESULTS_MINUTES", "Search results minutes", "number", "cache.searchResultsMinutes", min: 1),
            Field("CACHE_SEARCH_BUDGET_MILLISECONDS", "Search wait for music services (ms)", "number", "cache.searchBudgetMilliseconds", min: 100, max: 30000,
                helpText: "How long searches that aren't an app's search box (artist pages, mixes, matching) wait for music services. Services that answer later still fill the cache for the next search. Default: 3500."),
            Field("CACHE_SEARCH_APP_WAIT_MILLISECONDS", "App search wait after the library (ms)", "number", "cache.searchAppWaitMilliseconds", min: 0, max: 30000,
                helpText: "How long a search from a Jellyfin or Subsonic app waits for music services once your library has answered. It answers with the services that replied; the others fill the cache, so the same search shows them next time. Default: 300."),
            Field("CACHE_SEARCH_FIRST_ANSWER_MILLISECONDS", "Answer early after (ms)", "number", "cache.searchFirstAnswerMilliseconds", min: 100, max: 30000,
                helpText: "After this long, a search answers once your preferred service and two others have replied. Set it to the search wait or higher to always wait the full time. Default: 1200."),
            Field("CACHE_LYRICS_DAYS", "Lyrics days", "number", "cache.lyricsDays", min: 1),
            Field("CACHE_METADATA_DAYS", "Metadata days", "number", "cache.metadataDays", min: 1),
            Field("CACHE_PROXY_IMAGES_DAYS", "Proxy images days", "number", "cache.proxyImagesDays", min: 1),
            Field("CACHE_TRANSCODE_MINUTES", "Transcode cache minutes", "number", "cache.transcodeCacheMinutes", min: 1),
            Field("CACHE_MEDIA_MAXIMUM_MEGABYTES", "Media cache total MiB", "number", "cache.mediaMaximumMegabytes"),
            Field("CACHE_MEDIA_MAXIMUM_ENTRY_MEGABYTES", "Media cache entry MiB", "number", "cache.mediaMaximumEntryMegabytes"),
            Field("CACHE_MEDIA_CLEANUP_FILE_LIMIT", "Cleanup scan file limit", "number", "cache.mediaCleanupFileLimit")
        ]),
        Section("client-address", "Music-client address",
        [
            Field("PUBLIC_LISTENER_URL", "Music-client address", "text", "operatorSettings.Gateway:PublicListenerUrl",
                helpText: "The address listeners enter in their music apps: this server's address with port 5274, such as http://192.0.2.10:5274, or your HTTPS address with any path prefix. Everyone sees it under Connect a music app. Changes apply immediately.")
        ]),
        Section("network", "Network and security",
        [
            DeploymentField("ADMIN_BIND_ANY_IP", "Bind admin on all interfaces", "toggle", "admin.bindAnyIp"),
            DeploymentField("ADMIN_TRUSTED_SUBNETS", "Trusted admin subnets", "text", "admin.trustedSubnets"),
            Field("DEBUG_LOG_ALL_REQUESTS", "Request usage logging", "toggle", "debug.logAllRequests", requiresRestart: true)
        ]),
        Section("spotify-import", "Imported playlist matching",
        [
            Field("SPOTIFY_IMPORT_ENABLED", "Enabled", "toggle", "spotifyImport.enabled"),
            Field("SPOTIFY_IMPORT_MATCHING_INTERVAL_HOURS", "Matching interval hours", "number", "spotifyImport.matchingIntervalHours", min: 0)
        ])
    ];

    public static List<AdminUiBackend> Backends() =>
    [
        new()
        {
            Id = "Subsonic",
            Name = "Subsonic",
            Icon = "subsonic",
            ConfigSchema =
            [
                Field("SUBSONIC_URL", "Server URL", "url", "subsonic.url"),
                Field("ENABLE_EXTERNAL_PLAYLISTS", "External playlists", "toggle", "enableExternalPlaylists")
            ]
        },
        new()
        {
            Id = "Jellyfin",
            Name = "Jellyfin",
            Icon = "jellyfin",
            ConfigSchema =
            [
                Field("JELLYFIN_URL", "Server URL", "url", "jellyfin.url"),
                Field("JELLYFIN_API_KEY", "API key", "password", "jellyfin.apiKey", sensitive: true),
                Field("JELLYFIN_USER_ID", "User ID", "text", "jellyfin.userId"),
                Field("JELLYFIN_LIBRARY_ID", "Music library ID", "text", "jellyfin.libraryId")
            ]
        }
    ];

    private static string OperatorSettingLabel(string key) => key switch
    {
        "ChallengeSolver:Url" => "Challenge solver URL",
        "ChallengeSolver:TimeoutSeconds" => "Solver timeout",
        "Backend:MusicLibraryIds" => "Libraries to use (empty uses every library the server allows)",
        "Extensions:AllowRemoteInstall" => "Allow remote extension installation",
        "Odesli:Enabled" => "Enable cross-service song links",
        "Odesli:RateLimitMs" => "Wait between song.link requests (ms)",
        "Cors:AllowedOrigins" => "Websites that may use the API",
        "Cors:AllowedMethods" => "Browser HTTP methods (blank uses defaults)",
        "Cors:AllowedHeaders" => "Browser request headers (blank uses defaults)",
        "Cors:AllowCredentials" => "Allow browser credentials for explicit origins",
        NewVersionCheck.EnabledKey => "Check for new versions",
        "Storage:BackupRetentionCount" => "Automatic backup copies to retain",
        "Operations:EventLog:RetentionDays" => "Activity retention days",
        "Operations:EventLog:MaximumRows" => "Maximum activity rows",
        "Operations:EventLog:CleanupIntervalMinutes" => "Activity cleanup interval (minutes)",
        "Operations:EventLog:CleanupBatchSize" => "Activity cleanup batch size",
        "Operations:EventLog:JobHistoryRetentionDays" => "Job history retention days",
        _ => key
    };

    private static AdminUiConfigSection Section(string id, string label, List<AdminUiConfigField> fields) =>
        new() { Id = id, Label = label, Fields = fields };

    public static AdminUiConfigField Field(
        string key,
        string label,
        string type,
        string? valuePath,
        List<string>? options = null,
        string? placeholder = null,
        bool sensitive = false,
        bool requiresRestart = false,
        string ownership = "durable",
        bool readOnly = false,
        string? helpText = null,
        int? min = null,
        int? max = null,
        bool advanced = false,
        string? defaultValue = null) =>
        new()
        {
            Key = key,
            Label = label,
            Type = type,
            ValuePath = valuePath,
            Options = options ?? [],
            Placeholder = placeholder,
            Sensitive = sensitive,
            RequiresRestart = requiresRestart || (LegacyEnvParser.TryGetDurableAlias(key, out var target) && RuntimeSettingCatalog.Require(target).RequiresRestart),
            Ownership = ownership,
            ReadOnly = readOnly,
            HelpText = helpText,
            Advanced = advanced,
            DefaultValueJson = defaultValue == null ? null : JsonSerializer.Serialize(defaultValue),
            Min = min,
            Max = max
        };

    private static AdminUiConfigField DeploymentField(
        string key,
        string label,
        string type,
        string? valuePath,
        List<string>? options = null) =>
        Field(
            key,
            label,
            type,
            valuePath,
            options,
            ownership: "deployment",
            readOnly: true,
            helpText: "Edit in Compose/.env and recreate the container to apply this deployment-owned value.");
}
