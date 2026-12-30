using allstarr.Providers.Qobuz;
using allstarr.Providers.MusicBrainz;
using allstarr.Providers.Deezer;
using allstarr.Providers.Apple;
using allstarr.Core.Caching;
using allstarr.Core.ClientApi;
using allstarr.Core.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using allstarr.Models.Settings;
using allstarr.Models.Admin;
using allstarr.Filters;
using allstarr.Services.Admin;
using allstarr.Providers.Spotify;
using allstarr.Core.Configuration;
using allstarr.Core.Settings;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Music;
using allstarr.Core.Playback;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin")]
[ServiceFilter(typeof(AdminPortFilter))]
public class ConfigController : ControllerBase
{
    private readonly ILogger<ConfigController> _logger;
    private readonly IConfiguration _configuration;
    private readonly SpotifyApiSettings _spotifyApiSettings;
    private readonly JellyfinSettings _jellyfinSettings;
    private readonly SubsonicSettings _subsonicSettings;
    private readonly DeezerSettings _deezerSettings;
    private readonly QobuzSettings _qobuzSettings;
    private readonly AppleDownloadSettings _appleMusicSettings;
    private readonly MusicBrainzSettings _musicBrainzSettings;
    private readonly SpotifyImportSettings _spotifyImportSettings;
    private readonly ScrobblingSettings _scrobblingSettings;
    private readonly PlaybackSettings _playbackSettings;
    private readonly SpotifySessionCookieService _spotifySessionCookieService;
    private readonly IApplicationCache _cache;

    public ConfigController(
        ILogger<ConfigController> logger,
        IConfiguration configuration,
        IOptions<SpotifyApiSettings> spotifyApiSettings,
        IOptions<JellyfinSettings> jellyfinSettings,
        IOptions<SubsonicSettings> subsonicSettings,
        IOptions<DeezerSettings> deezerSettings,
        IOptions<QobuzSettings> qobuzSettings,
        IOptions<AppleDownloadSettings> appleMusicSettings,
        IOptions<MusicBrainzSettings> musicBrainzSettings,
        IOptions<SpotifyImportSettings> spotifyImportSettings,
        IOptions<ScrobblingSettings> scrobblingSettings,
        SpotifySessionCookieService spotifySessionCookieService,
        IApplicationCache cache,
        IOptions<PlaybackSettings>? playbackSettings = null)
    {
        _logger = logger;
        _configuration = configuration;
        _spotifyApiSettings = spotifyApiSettings.Value;
        _jellyfinSettings = jellyfinSettings.Value;
        _subsonicSettings = subsonicSettings.Value;
        _deezerSettings = deezerSettings.Value;
        _qobuzSettings = qobuzSettings.Value;
        _appleMusicSettings = appleMusicSettings.Value;
        _musicBrainzSettings = musicBrainzSettings.Value;
        _spotifyImportSettings = spotifyImportSettings.Value;
        _scrobblingSettings = scrobblingSettings.Value;
        _playbackSettings = playbackSettings?.Value ?? new();
        _spotifySessionCookieService = spotifySessionCookieService;
        _cache = cache;
    }

    [HttpGet("config")]
    public async Task<IActionResult> GetConfig()
    {
        var values = new RuntimeValues(await ReadRuntimeSettingsAsync());
        // The backend is chosen once at startup, so an old .env file must not disagree with it here.
        var backendType = _configuration.GetValue<string>("Backend:Type")
            ?? throw new InvalidOperationException("The deployment backend is unavailable.");
        var spotifyApi = await SpotifyApiSectionAsync(values);
        var (library, playlistsDirectory, explicitFilter, enableExternalPlaylists) = LibrarySections(backendType, values);

        return Ok(new
        {
            backendType,
            clientApi = new { enabled = values.Bool(ClientApiAvailability.SettingKey, false) },
            providerAccounts = new
            {
                listenersCanConnectOwnAccounts = values.Bool(ProviderAccountOptions.ListenerConnectionsKey,
                    _configuration.GetValue(ProviderAccountOptions.ListenerConnectionsKey, true))
            },
            explicitFilter,
            enableExternalPlaylists,
            matching = new
            {
                localPreferencePercent = values.Int("Matching:LocalPreferencePercent", 7)
            },
            playback = new
            {
                startPreference = values.String("Playback:StartPreference", "Balanced"),
                providerStreamsPerListener = values.Int("Playback:ProviderStreamsPerListener", 6),
                lastFmSimilarEnabled = values.Bool(
                    "Playback:LastFmSimilarEnabled", _playbackSettings.LastFmSimilarEnabled),
                listenBrainzSimilarEnabled = values.Bool(
                    "Playback:ListenBrainzSimilarEnabled", _playbackSettings.ListenBrainzSimilarEnabled),
                deezerSimilarEnabled = values.Bool(
                    "Playback:DeezerSimilarEnabled", _playbackSettings.DeezerSimilarEnabled)
            },
            audio = new { quality = AudioQuality(values) },
            playlistsDirectory,
            providers = ProvidersSection(values),
            debug = new
            {
                logAllRequests = values.Bool("Debug:LogAllRequests", _configuration.GetValue<bool>("Debug:LogAllRequests", false)),
                redactSensitiveRequestValues = true
            },
            admin = new
            {
                bindAnyIp = AdminNetworkBindingPolicy.ShouldBindAdminAnyIp(_configuration),
                trustedSubnets = _configuration.GetValue<string>("Admin:TrustedSubnets") ?? string.Empty,
                redactSensitiveValues = _configuration.GetValue<bool>("Admin:RedactSensitiveValues", false)
            },
            lyricsPlus = new { baseUrl = values.String("LyricsPlus:BaseUrl", _configuration["LyricsPlus:BaseUrl"] ?? string.Empty) },
            spotifyApi,
            spotifyImport = SpotifyImportSection(values),
            jellyfin = new
            {
                url = _jellyfinSettings.Url ?? string.Empty,
                apiKey = AdminHelperService.MaskValue(_jellyfinSettings.ApiKey ?? string.Empty),
                userId = _jellyfinSettings.UserId ?? string.Empty,
                libraryId = _jellyfinSettings.LibraryId ?? string.Empty
            },
            subsonic = new
            {
                url = _subsonicSettings.Url ?? string.Empty
            },
            library,
            deezer = new
            {
                arl = AdminHelperService.MaskValue(_deezerSettings.Arl ?? string.Empty, showLast: 8),
                arlFallback = AdminHelperService.MaskValue(_deezerSettings.ArlFallback ?? string.Empty, showLast: 8),
                quality = values.String("Deezer:Quality", _deezerSettings.Quality ?? "FLAC"),
                minRequestIntervalMs = values.Int("Deezer:MinRequestIntervalMs", _deezerSettings.MinRequestIntervalMs)
            },
            qobuz = new
            {
                userAuthToken = AdminHelperService.MaskValue(_qobuzSettings.UserAuthToken ?? string.Empty, showLast: 8),
                userId = _qobuzSettings.UserId ?? string.Empty,
                quality = values.String("Qobuz:Quality", _qobuzSettings.Quality ?? "FLAC"),
                minRequestIntervalMs = values.Int("Qobuz:MinRequestIntervalMs", _qobuzSettings.MinRequestIntervalMs)
            },
            appleDownload = new
            {
                baseUrl = !string.IsNullOrWhiteSpace(_configuration["AppleDownload:BaseUrl"])
                    ? _appleMusicSettings.BaseUrl ?? string.Empty
                    : values.String("AppleDownload:BaseUrl", _appleMusicSettings.BaseUrl ?? string.Empty),
                endpointManagedByDeployment = !string.IsNullOrWhiteSpace(_configuration["AppleDownload:BaseUrl"]),
                quality = values.String("AppleDownload:Quality", _appleMusicSettings.Quality ?? "alac-16-44")
            },
            musicBrainz = new
            {
                sourceId = values.String("MusicBrainz:SourceId", _musicBrainzSettings.SourceId),
                baseUrl = values.String("MusicBrainz:BaseUrl", _musicBrainzSettings.BaseUrl),
                secondBaseUrl = values.String("MusicBrainz:SecondBaseUrl", _musicBrainzSettings.SecondBaseUrl ?? ""),
                rateLimitMs = values.Int("MusicBrainz:RateLimitMs", _musicBrainzSettings.RateLimitMs),
                authorizedUserAgentOverride = values.String("MusicBrainz:AuthorizedUserAgentOverride", _musicBrainzSettings.AuthorizedUserAgentOverride ?? "")
            },
            operatorSettings = OperatorSettings(values),
            media = new { maximumConcurrentConversions = values.Int("Media:MaximumConcurrentConversions", 2) },
            cache = CacheSection(values),
            extensions = new
            {
                repositories = _configuration.GetValue<string>("EXTENSION_REPOSITORIES") ?? string.Empty
            },
            scrobbling = ScrobblingSection(values)
        });
    }

    private async Task<IReadOnlyDictionary<string, EffectiveRuntimeSetting>> ReadRuntimeSettingsAsync() =>
        GetAdminSession()?.AllstarrUserId is not null &&
        HttpContext.RequestServices.GetService<IDurableRuntimeSettings>() is { } settings
            ? await settings.GetManyAsync(RuntimeSettingCatalog.Definitions.Keys)
            : new Dictionary<string, EffectiveRuntimeSetting>(StringComparer.OrdinalIgnoreCase);

    private (object Library, string PlaylistsDirectory, string ExplicitFilter, bool EnableExternalPlaylists) LibrarySections(
        string backendType, RuntimeValues values)
    {
        var useJellyfinSettings = backendType.Equals("Jellyfin", StringComparison.OrdinalIgnoreCase);
        var fallbackExplicitFilter = Enum.TryParse<ExplicitFilter>(
            _configuration[$"{backendType}:ExplicitFilter"], true, out var configuredFilter)
            ? configuredFilter.ToString() : ExplicitFilter.All.ToString();
        var fallbackEnableExternalPlaylists = useJellyfinSettings
            ? _jellyfinSettings.EnableExternalPlaylists
            : _subsonicSettings.EnableExternalPlaylists;
        var fallbackPlaylistsDirectory = useJellyfinSettings
            ? _jellyfinSettings.PlaylistsDirectory
            : _subsonicSettings.PlaylistsDirectory;
        var fallbackStorageMode = useJellyfinSettings
            ? _jellyfinSettings.StorageMode.ToString()
            : _subsonicSettings.StorageMode.ToString();
        var fallbackCacheDurationHours = useJellyfinSettings
            ? _jellyfinSettings.CacheDurationHours
            : _subsonicSettings.CacheDurationHours;
        var fallbackDownloadMode = useJellyfinSettings
            ? _jellyfinSettings.DownloadMode.ToString()
            : _subsonicSettings.DownloadMode.ToString();
        var storageModeValue = values.String("Library:StorageMode", fallbackStorageMode);
        var isCacheStorageMode = storageModeValue.Equals(nameof(StorageMode.Cache), StringComparison.OrdinalIgnoreCase);
        var libraryDownloadRoot = _configuration["Library:DownloadPath"] ?? "./downloads";
        var libraryKeptPath = _configuration["Library:KeptPath"] ?? Path.Combine(libraryDownloadRoot, "kept");
        var library = new
        {
            downloadPath = isCacheStorageMode
                ? Path.Combine(libraryDownloadRoot, "cache")
                : Path.Combine(libraryDownloadRoot, "permanent"),
            keptPath = libraryKeptPath,
            storageMode = storageModeValue,
            cacheDurationHours = values.Int("Library:CacheDurationHours", fallbackCacheDurationHours),
            downloadMode = values.String("Library:DownloadMode", fallbackDownloadMode)
        };
        return (library,
            values.String("Library:PlaylistsDirectory", fallbackPlaylistsDirectory),
            values.String("Library:ExplicitFilter", fallbackExplicitFilter),
            values.Bool("Library:EnableExternalPlaylists", fallbackEnableExternalPlaylists));
    }

    private string AudioQuality(RuntimeValues values)
    {
        var shared = values.Find(AudioQualityPolicy.SettingKey);
        return shared != null &&
               (shared.Origin == RuntimeSettingOrigin.Durable || _configuration[AudioQualityPolicy.SettingKey] != null)
            ? shared.NormalizedValue
            : AudioQualityPolicy.FromProviderCeilings(
                _appleMusicSettings.Quality, _deezerSettings.Quality, _qobuzSettings.Quality);
    }

    private static object ProvidersSection(RuntimeValues values) => new
    {
        metadataOrder = values.String("Providers:MetadataOrder", "apple-download,deezer,qobuz"),
        downloadOrder = values.String("Providers:DownloadOrder", "apple-download,deezer,qobuz"),
        streamingOrder = values.String("Providers:StreamingOrder", "apple-download,deezer,qobuz"),
        playlistOrder = values.String("Providers:PlaylistOrder", "spotify,deezer,qobuz"),
        lyricsOrder = values.String("Providers:LyricsOrder", ProviderOrderPolicyCatalog.Find(ProviderCapabilityKind.Lyrics)!.DefaultValue),
        enabledSearch = values.String("Providers:EnabledSearch", "deezer,qobuz"),
        enabledPlaylist = values.String("Providers:EnabledPlaylist", "spotify"),
        disabledProviders = values.String("Providers:Disabled", string.Empty),
    };

    private async Task<object> SpotifyApiSectionAsync(RuntimeValues values)
    {
        var sessionUserId = GetAuthenticatedUserId();
        var cookieStatus = await _spotifySessionCookieService.GetCookieStatusAsync(sessionUserId);
        var effectiveSessionCookie = await _spotifySessionCookieService.ResolveSessionCookieAsync(sessionUserId);
        var userCookieSetDate = !string.IsNullOrWhiteSpace(sessionUserId)
            ? await _spotifySessionCookieService.GetCookieSetDateAsync(sessionUserId)
            : null;
        var effectiveCookieSetDate = userCookieSetDate?.ToString("o");
        if (string.IsNullOrWhiteSpace(effectiveCookieSetDate) && cookieStatus.UsingGlobalFallback)
        {
            effectiveCookieSetDate = _spotifyApiSettings.SessionCookieSetDate ?? string.Empty;
        }

        return new
        {
            sessionCookie = AdminHelperService.MaskValue(effectiveSessionCookie, showLast: 8),
            sessionCookieSetDate = effectiveCookieSetDate ?? string.Empty,
            usingGlobalFallback = cookieStatus.UsingGlobalFallback,
            cacheDurationMinutes = values.Int("SpotifyApi:CacheDurationMinutes", _spotifyApiSettings.CacheDurationMinutes),
            rateLimitDelayMs = values.Int("SpotifyApi:RateLimitDelayMs", _spotifyApiSettings.RateLimitDelayMs),
            pathfinderEndpoint = values.String("SpotifyApi:PathfinderEndpoint", _spotifyApiSettings.PathfinderEndpoint),
            libraryQueryHash = values.String("SpotifyApi:LibraryQueryHash", _spotifyApiSettings.LibraryQueryHash),
            playlistQueryHash = values.String("SpotifyApi:PlaylistQueryHash", _spotifyApiSettings.PlaylistQueryHash),
            likedSongsQueryHash = values.String("SpotifyApi:LikedSongsQueryHash", _spotifyApiSettings.LikedSongsQueryHash),
            totpSecretsUrl = values.String("SpotifyApi:TotpSecretsUrl", _spotifyApiSettings.TotpSecretsUrl),
            tokenEndpoint = values.String("SpotifyApi:TokenEndpoint", _spotifyApiSettings.TokenEndpoint),
            preferIsrcMatching = values.Bool("SpotifyApi:PreferIsrcMatching", _spotifyApiSettings.PreferIsrcMatching)
        };
    }

    private object SpotifyImportSection(RuntimeValues values)
    {
        var playlists = values.Find("SpotifyImport:Playlists")?.Value is string playlistJson && !string.IsNullOrWhiteSpace(playlistJson)
            ? SpotifyPlaylistConfigParser.Parse(playlistJson)
            : _spotifyImportSettings.Playlists;
        return new
        {
            enabled = values.Bool("SpotifyImport:Enabled", _spotifyImportSettings.Enabled),
            matchingIntervalHours = values.Int("SpotifyImport:MatchingIntervalHours", _spotifyImportSettings.MatchingIntervalHours),
            playlists = playlists.Select(p => new
            {
                name = p.Name,
                id = p.Id,
                localTracksPosition = p.LocalTracksPosition.ToString()
            })
        };
    }

    private Dictionary<string, object> OperatorSettings(RuntimeValues values)
    {
        var settings = OperatorSettingPolicy.Definitions.ToDictionary(
            item => item.Key, item => values.Find(item.Key) is { } setting
                ? setting.Value : (object)(_configuration[item.Key] ?? item.DefaultValue ?? ""));
        foreach (var linkKey in LinkServiceKey.All)
        {
            var hasKey = values.Find(linkKey.ReferenceKey) is { Origin: RuntimeSettingOrigin.Durable } reference
                ? !string.IsNullOrEmpty(reference.NormalizedValue)
                : !string.IsNullOrWhiteSpace(_configuration[linkKey.ConfigKey]);
            settings[linkKey.ConfigKey] = hasKey ? "********" : "";
        }
        return settings;
    }

    private object CacheSection(RuntimeValues values)
    {
        int Setting(string key, int fallback) => values.Int(key, _configuration.GetValue(key, fallback));
        return new
        {
            audioMaximumGiB = values.Int("Cache:AudioMaximumGiB", 2),
            searchResultsMinutes = Setting("Cache:SearchResultsMinutes", 1),
            searchBudgetMilliseconds = Setting("Cache:SearchBudgetMilliseconds", 3500),
            searchAppWaitMilliseconds = Setting("Cache:SearchAppWaitMilliseconds", 300),
            searchFirstAnswerMilliseconds = Setting("Cache:SearchFirstAnswerMilliseconds", 1200),
            playlistImagesHours = Setting("Cache:PlaylistImagesHours", 168),
            lyricsDays = Setting("Cache:LyricsDays", 14),
            genreDays = Setting("Cache:GenreDays", 30),
            metadataDays = Setting("Cache:MetadataDays", 7),
            odesliLookupDays = Setting("Cache:OdesliLookupDays", 60),
            proxyImagesDays = Setting("Cache:ProxyImagesDays", 14),
            mediaMaximumMegabytes = Setting("Cache:MediaMaximumMegabytes", 512),
            mediaMaximumEntryMegabytes = Setting("Cache:MediaMaximumEntryMegabytes", 16),
            mediaCleanupFileLimit = Setting("Cache:MediaCleanupFileLimit", 10_000),
            transcodeCacheMinutes = Setting("Cache:TranscodeCacheMinutes", 60)
        };
    }

    private object ScrobblingSection(RuntimeValues values) => new
    {
        enabled = values.Bool("Scrobbling:Enabled", _scrobblingSettings.Enabled),
        localTracksEnabled = values.Bool("Scrobbling:LocalTracksEnabled", _scrobblingSettings.LocalTracksEnabled),
        syntheticLocalPlayedSignalEnabled = values.Bool(
            "Scrobbling:SyntheticLocalPlayedSignalEnabled",
            _scrobblingSettings.SyntheticLocalPlayedSignalEnabled),
        lastFm = new
        {
            enabled = values.Bool("Scrobbling:LastFm:Enabled", _scrobblingSettings.LastFm.Enabled),
            apiKey = AdminHelperService.MaskValue(_scrobblingSettings.LastFm.ApiKey, showLast: 8),
            sharedSecret = AdminHelperService.MaskValue(_scrobblingSettings.LastFm.SharedSecret, showLast: 8),
            sessionKey = AdminHelperService.MaskValue(_scrobblingSettings.LastFm.SessionKey, showLast: 8),
            username = _scrobblingSettings.LastFm.Username ?? "(not set)",
            password = AdminHelperService.MaskValue(_scrobblingSettings.LastFm.Password, showLast: 0)
        },
        listenBrainz = new
        {
            enabled = values.Bool("Scrobbling:ListenBrainz:Enabled", _scrobblingSettings.ListenBrainz.Enabled),
            userToken = AdminHelperService.MaskValue(_scrobblingSettings.ListenBrainz.UserToken, showLast: 8)
        }
    };

    private sealed class RuntimeValues(IReadOnlyDictionary<string, EffectiveRuntimeSetting> settings)
    {
        public EffectiveRuntimeSetting? Find(string key) => settings.GetValueOrDefault(key);
        public string String(string key, string fallback) => Find(key)?.NormalizedValue ?? fallback;
        public bool Bool(string key, bool fallback) => Find(key)?.Value is bool value ? value : fallback;
        public int Int(string key, int fallback) => Find(key)?.Value is int value ? value : fallback;
    }

    [HttpPost("config")]
    public async Task<IActionResult> UpdateConfig([FromBody] ConfigUpdateRequest request)
    {
        var adminCheck = RequireAdministratorForSensitiveOperation("config update");
        if (adminCheck != null)
        {
            return adminCheck;
        }

        if (request == null || request.Updates == null || request.Updates.Count == 0)
        {
            return BadRequest(new { error = "No updates provided" });
        }

        _logger.LogDebug("Config update requested: {Count} changes", request.Updates.Count);

        var normalized = new List<(string LegacyKey, string DurableKey, string Value)>();
        try
        {
            var session = GetAdminSession();
            if (session?.AllstarrUserId is null)
            {
                return Conflict(new
                {
                    error = "The administrator session is not linked to an Allstarr user.",
                    code = "user_required"
                });
            }

            foreach (var (key, value) in request.Updates)
            {
                if (LinkServiceKey.All.FirstOrDefault(item => item.Field.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } linkKey)
                {
                    normalized.Add((key, linkKey.ReferenceKey, value));
                    continue;
                }
                if (!LegacyEnvParser.TryGetDurableAlias(key, out var durableKey))
                {
                    return BadRequest(new
                    {
                        error = $"{key} is deployment-owned, secret, deprecated, or unsupported and cannot be changed through runtime settings.",
                        code = "deployment_setting_read_only",
                        key,
                        message = "Change bootstrap values in the deployment configuration. Manage provider credentials through provider accounts."
                    });
                }

                normalized.Add((key, durableKey, value));
            }

            var settings = HttpContext.RequestServices.GetRequiredService<IDurableRuntimeSettings>();
            var current = await settings.GetManyAsync(normalized.Select(item => item.DurableKey));
            var keyReferences = LinkServiceKey.All.Select(item => item.ReferenceKey).ToHashSet(StringComparer.Ordinal);
            foreach (var item in normalized.Where(item => !keyReferences.Contains(item.DurableKey)))
                DurableRuntimeSettingsService.ValidateTypedValue(item.DurableKey, item.Value);
            var keyUpdates = normalized.Where(item => keyReferences.Contains(item.DurableKey)).ToArray();
            if (keyUpdates.DistinctBy(item => item.DurableKey).Count() < keyUpdates.Length) throw new ArgumentException("Supply each API key only once.");
            var writes = normalized.Where(item => !keyReferences.Contains(item.DurableKey)).Select(item =>
            {
                var existing = current[item.DurableKey];
                return new RuntimeSettingWrite(
                    item.DurableKey,
                    item.Value,
                    existing.Origin == RuntimeSettingOrigin.Durable ? existing.Revision : null);
            }).ToArray();
            RuntimeSettingBatchResult? result = null;
            // Each key is stored with its own secret; the other settings go with the first key, or alone.
            foreach (var update in keyUpdates)
            {
                var reference = current[update.DurableKey];
                var applied = await HttpContext.RequestServices.GetRequiredService<LinkServiceKeySettingsService>().ApplyAsync(
                    session, LinkServiceKey.All.Single(item => item.ReferenceKey == update.DurableKey), update.Value,
                    reference.Origin == RuntimeSettingOrigin.Durable ? reference.Revision : null,
                    result == null ? writes : [], HttpContext.RequestAborted);
                result = result == null ? applied : new([.. result.Settings, .. applied.Settings], applied.ChangeVersion);
            }
            result ??= await settings.ApplyBatchAsync(writes, "admin-ui", session.AllstarrUserId, HttpContext.RequestAborted);
            var cacheEntriesInvalidated = normalized.Any(item => AffectsCachedResults(item.DurableKey))
                ? await _cache.PurgeAllAsync()
                : 0;

            var requiresRestart = normalized.Any(item => RuntimeSettingCatalog.Require(item.DurableKey).RequiresRestart);
            if (requiresRestart && HttpContext.RequestServices.GetService<IHostApplicationLifetime>() is { } lifetime)
                AdminProcessRestart.Schedule(HttpContext, lifetime);
            return Ok(new
            {
                message = requiresRestart ? "Settings saved. Allstarr will restart." : "Runtime configuration updated.",
                updatedKeys = normalized.Select(item => item.LegacyKey).ToArray(),
                requiresRestart,
                changeVersion = result.ChangeVersion,
                cacheEntriesInvalidated,
                settings = result.Settings.Where(item => !keyReferences.Contains(item.Key))
                    .Select(item => new { item.Key, item.Revision, item.UpdatedAt })
            });
        }
        catch (RuntimeSettingConflictException ex)
        {
            return Conflict(new { error = ex.Message, code = "setting_conflict" });
        }
        catch (ArgumentException ex) when (ex.Data[DurableRuntimeSettingsService.RefusedSettingKey] is string setting)
        {
            // The key the dashboard sent, so the page can show the sentence beside that field.
            var key = normalized.FirstOrDefault(item => item.DurableKey.Equals(setting, StringComparison.OrdinalIgnoreCase)).LegacyKey;
            return BadRequest(new { error = ex.Message, code = "invalid_setting", key });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message, code = "invalid_setting" });
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "An active administrator is required." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update durable runtime configuration");
            return StatusCode(500, new
            {
                error = "Failed to update configuration"
            });
        }
    }

    // Changing one of these never alters what a cached search, lookup, picture or lyric holds. Any other setting clears
    // the cache.
    private static readonly string[] CacheNeutralPrefixes =
        ["Scrobbling:", "WebUi:", "Storage:Backup", "Admin:Oidc:", "Operations:EventLog:", "Cors:", "Debug:", "Updates:"];

    private static readonly HashSet<string> CacheNeutralKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MediaCapacityLimits.AudioKey,
        MediaCapacityLimits.StreamsKey,
        MediaCapacityLimits.ConversionsKey,
        "Cache:MediaMaximumMegabytes",
        "Cache:MediaMaximumEntryMegabytes",
        "Cache:MediaCleanupFileLimit",
        // Translations are checked against this switch on every request; cached ones stay right either way.
        "Lyrics:Translation:Enabled",
        // These two only decide what is written into song files.
        ChosenLyricsFiles.SettingKey,
        "Lyrics:JellyfinWordGap",
        "Deezer:MinRequestIntervalMs",
        "Qobuz:MinRequestIntervalMs",
        DownloadPacingSettings.SettingKey,
        "SpotifyApi:RateLimitDelayMs",
        "MusicBrainz:RateLimitMs",
        "Odesli:RateLimitMs",
        "ChallengeSolver:TimeoutSeconds",
        "SpotifyImport:MatchingIntervalHours",
        "Extensions:AllowRemoteInstall"
    };

    internal static bool AffectsCachedResults(string durableKey) =>
        !CacheNeutralKeys.Contains(durableKey) &&
        !CacheNeutralPrefixes.Any(prefix => durableKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    [HttpPost("cache/clear")]
    public async Task<IActionResult> ClearCache()
    {
        _logger.LogDebug("Cache clear requested from admin UI");

        var clearedCacheEntries = await _cache.PurgeAllAsync();
        _logger.LogInformation("Cache cleared: {Entries} disposable entries", clearedCacheEntries);

        return Ok(new
        {
            message = "Cache cleared successfully",
            cacheEntriesDeleted = clearedCacheEntries
        });
    }

    private AdminAuthSession? GetAdminSession() =>
        HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value)
            ? value as AdminAuthSession
            : null;

    private string? GetAuthenticatedUserId() =>
        GetAdminSession() is { } session && !string.IsNullOrWhiteSpace(session.UserId) ? session.UserId : null;

    private IActionResult? RequireAdministratorForSensitiveOperation(string operationName)
    {
        if (GetAdminSession() is { IsAdministrator: true }) return null;

        _logger.LogWarning("Blocked sensitive admin operation '{Operation}' due to missing administrator session", operationName);
        return StatusCode(StatusCodes.Status403Forbidden, new
        {
            error = "Administrator permissions required",
            message = "This operation is restricted to Jellyfin administrators."
        });
    }
}
