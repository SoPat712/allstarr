using allstarr.Providers.Spotify;
using allstarr.Providers.Qobuz;
using allstarr.Providers.Deezer;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Providers;
using allstarr.Providers.Apple;
using allstarr.Core.Settings;
using allstarr.Models.Admin;
using static allstarr.Services.Admin.AdminUiConfigSections;

namespace allstarr.Services.Admin;

// The services on the Sources pages, and the order each kind of work asks them in.
internal sealed class AdminUiProviders(
    IConfiguration configuration,
    SpotifyApiSettings spotify,
    DeezerSettings deezer,
    QobuzSettings qobuz,
    ProviderStatusManager statusManager,
    IProviderRegistry? registry)
{
    public List<AdminUiProvider> Build(IReadOnlyDictionary<string, string> originNames, EffectiveProviderPolicySnapshot? policy)
    {
        var providers = BuiltInProviders(policy?.DisabledProviders);
        foreach (var provider in providers)
        {
            provider.ConnectionKind ??= provider.ConfigSchema.Count > 0
                ? "operator_managed"
                : "built_in";
            provider.ImplementationOrigin ??= "built_in";
            provider.OriginName ??= "Built-in";
            provider.RouteId ??= $"builtin:{provider.Id}";
            provider.CapabilityRoutes.Add(new AdminUiProviderCapabilityRoute
            {
                RouteId = provider.RouteId,
                Name = provider.Name,
                Origin = provider.ImplementationOrigin,
                Capabilities = provider.Categories.ToList()
            });
        }

        foreach (var item in registry?.Providers ?? [])
            AddRegistered(providers, item, originNames);

        var statuses = statusManager.GetAllAccountFreeStatuses()
            .Concat(statusManager.GetAppleDownloadEndpointStatuses()).ToList();
        foreach (var provider in providers)
            ApplyCurrentState(provider, policy, statuses);
        return providers;
    }

    private List<AdminUiProvider> BuiltInProviders(IReadOnlySet<string>? disabledProviders) =>
    [
        new()
        {
            Id = "spotify",
            Name = "Spotify",
            Icon = "spotify",
            Status = ProviderStatus("spotify", !string.IsNullOrWhiteSpace(spotify.SessionCookie)
                ? "configured" : "needs_config", disabledProviders),
            Categories = ["playlist", "lyrics"],
            ConfigSchema =
            [
                Field("SPOTIFY_API_CACHE_DURATION_MINUTES", "Cache minutes", "number", "spotifyApi.cacheDurationMinutes", min: 1),
                Field("SPOTIFY_API_PREFER_ISRC_MATCHING", "Prefer ISRC matching", "toggle", "spotifyApi.preferIsrcMatching"),
                Field("SPOTIFY_PATHFINDER_ENDPOINT", "Pathfinder endpoint", "text", "spotifyApi.pathfinderEndpoint", advanced: true, defaultValue: SpotifyApiSettings.DefaultPathfinderEndpoint),
                Field("SPOTIFY_LIBRARY_QUERY_HASH", "Library query hash", "text", "spotifyApi.libraryQueryHash", advanced: true, defaultValue: SpotifyApiSettings.DefaultLibraryQueryHash),
                Field("SPOTIFY_PLAYLIST_QUERY_HASH", "Playlist query hash", "text", "spotifyApi.playlistQueryHash", advanced: true, defaultValue: SpotifyApiSettings.DefaultPlaylistQueryHash),
                Field("SPOTIFY_LIKED_SONGS_QUERY_HASH", "Liked Songs query hash", "text", "spotifyApi.likedSongsQueryHash", advanced: true, defaultValue: SpotifyApiSettings.DefaultLikedSongsQueryHash),
                Field("SPOTIFY_TOTP_SECRETS_URL", "Public TOTP secrets URL", "text", "spotifyApi.totpSecretsUrl", advanced: true, defaultValue: SpotifyApiSettings.DefaultTotpSecretsUrl),
                Field("SPOTIFY_TOKEN_ENDPOINT", "Token endpoint", "text", "spotifyApi.tokenEndpoint", advanced: true, defaultValue: SpotifyApiSettings.DefaultTokenEndpoint)
            ]
        },
        new()
        {
            Id = ProviderIds.AppleMusicKit,
            Name = "Apple Music",
            Icon = "applemusic",
            Status = "available",
            Categories = ["metadata", "playlist", "streaming", "download", "lyrics"],
            Notes = ["Public catalog", "Personal library and playlists", "Optional GAMDL downloads"],
            ConfigSchema = [Field("APPLE_DOWNLOAD_URL", "Optional download gateway URL", "url", "appleDownload.baseUrl")],
            AccountSettings =
            [
                new AdminUiConfigField
                {
                    Key = "musicUserToken", Label = "Media User Token", Type = "password", Sensitive = true,
                    Required = true, Ownership = "provider-account",
                    HelpText = "Your Apple Music media-user-token. Used only for your library, playlists and optional downloads."
                },
                new AdminUiConfigField
                {
                    Key = "storefront", Label = "Storefront", Type = "text", Required = true,
                    DefaultValueJson = "\"us\"", Ownership = "provider-account",
                    HelpText = "Two-letter country code for your Apple Music account, such as us."
                }
            ]
        },
        new()
        {
            Id = "deezer",
            Name = "Deezer",
            Icon = "deezer",
            Status = ProviderStatus("deezer", string.IsNullOrWhiteSpace(deezer.Arl) ? "needs_config" : "configured", disabledProviders),
            Categories = ["metadata", "download", "streaming", "playlist"],
            ConfigSchema =
            [
                Field("DEEZER_MIN_REQUEST_INTERVAL_MS", "Minimum request interval", "number", "deezer.minRequestIntervalMs", min: 0)
            ]
        },
        new()
        {
            Id = "qobuz",
            Name = "Qobuz",
            Icon = "qobuz",
            LogoUrl = "/images/providers/qobuz.webp",
            Status = ProviderStatus("qobuz", string.IsNullOrWhiteSpace(qobuz.UserAuthToken) ? "needs_config" : "configured", disabledProviders),
            Categories = ["metadata", "download", "streaming", "playlist"],
            Notes = ["A Qobuz account is required for metadata search and playback."],
            ConfigSchema =
            [
                Field("QOBUZ_MIN_REQUEST_INTERVAL_MS", "Minimum request interval", "number", "qobuz.minRequestIntervalMs", min: 0)
            ]
        },
        new()
        {
            Id = "musicbrainz",
            Name = "MusicBrainz enrichment",
            Icon = "musicbrainz",
            Status = "available",
            Categories = ["enrichment"],
            Notes = ["Genres only", "Optional enrichment"],
            ConfigSchema =
            [
                Field("MUSICBRAINZ_SOURCE_ID", "Metadata source identifier", "text", "musicBrainz.sourceId", requiresRestart: true),
                Field("MUSICBRAINZ_BASE_URL", "Metadata service URL", "url", "musicBrainz.baseUrl", requiresRestart: true),
                Field("MUSICBRAINZ_SECOND_BASE_URL", "Second metadata service URL", "url", "musicBrainz.secondBaseUrl", requiresRestart: true,
                    helpText: "A copy of MusicBrainz, VideoLAN's by default. Allstarr asks whichever of the two is free sooner, each at most once a second. Leave blank to ask only the first one."),
                Field("MUSICBRAINZ_RATE_LIMIT_MS", "Request interval (ms)", "number", "musicBrainz.rateLimitMs", requiresRestart: true, min: 1000, max: 60000),
                Field("MUSICBRAINZ_AUTHORIZED_USER_AGENT_OVERRIDE", "Authorized user agent override", "text", "musicBrainz.authorizedUserAgentOverride", requiresRestart: true,
                    helpText: "Leave blank for the standard application identity. Use an override only with the metadata service operator's permission.")
            ]
        },
        Lyrics("amll", "AMLL TTML DB", "Community word-synced TTML; ISRC and platform identifiers"),
        Lyrics("zarzlrc", "Zarz-LRC", "Apple Music word-synced lyrics; no account required"),
        Lyrics("paxsenix", "Paxsenix", "Apple Music word-synced lyrics; no account required"),
        Lyrics("neteaselyrics", "NetEase Lyrics", "Public word-synced YRC; strict recording matching"),
        Lyrics("qqlyrics", "QQ Music Lyrics", "Public word-synced QRC; strict recording matching"),
        Lyrics("kugoulyrics", "Kugou Lyrics", "Public word-synced KRC; strict recording matching"),
        Lyrics("lrcmux", "LRCMux", "Public lyrics with word timing; strict recording matching"),
        Lyrics("lrcred", "lrc.red", "Public word-synced TTML; no account required"),
        Lyrics("unison", "Unison", "Lyrics from Unison (https://unison.boidu.dev)"),
        new()
        {
            Id = "lyricsplus",
            Name = "LyricsPlus",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public instances with fallback; optional self-hosted service"],
            ConfigSchema = [Field("LYRICSPLUS_URL", "Optional self-hosted URL", "url", "lyricsPlus.baseUrl",
                helpText: "Leave blank to use public instances with fallback. A configured service is used exclusively.")]
        },
        new()
        {
            Id = "lrclib",
            Name = "LRCLib",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"]
        },
        new()
        {
            Id = "genius",
            Name = "Genius",
            Icon = "genius",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public plain lyrics; no account required"]
        },
        new()
        {
            Id = "spicylyrics",
            Name = "SpicyLyrics",
            Icon = "spicylyrics",
            LogoUrl = "/images/providers/spicylyrics.ico",
            Status = "needs_config",
            Categories = ["lyrics"],
            Notes = ["Free server API key; known Spotify track required"]
        },
        .. CurrentProviderSupportCatalog.All
            .Where(item => item.Id is "lastfm" or "listenbrainz" or "multi-scrobbler" or "koito")
            .Select(item => new AdminUiProvider
            {
                Id = item.Id,
                Name = item.Name,
                Icon = item.Id,
                Status = "available",
                Categories = ["scrobbling"]
            })
    ];

    private static AdminUiProvider Lyrics(string id, string name, string note) => new()
    {
        Id = id,
        Name = name,
        Icon = "lyrics",
        Status = "available",
        Categories = ["lyrics"],
        Notes = [note]
    };

    // An extension, or what the running provider knows about one of the services above.
    private static void AddRegistered(List<AdminUiProvider> providers, ProviderDescriptor item, IReadOnlyDictionary<string, string> originNames)
    {
        var categories = item.Capabilities
            .Where(capability =>
                capability.SupportState != ProviderCapabilitySupportState.Unavailable)
            .Select(capability => capability.Capability.ToString().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var accountSettings = item.Settings.Select(setting => new AdminUiConfigField
        {
            Key = setting.Key,
            Label = setting.Label,
            Type = setting.ValueKind switch
            {
                ProviderSettingValueKind.Secret => "password",
                ProviderSettingValueKind.Boolean => "toggle",
                ProviderSettingValueKind.Integer => "number",
                ProviderSettingValueKind.Choice => "select",
                _ => "text"
            },
            Sensitive = setting.ValueKind == ProviderSettingValueKind.Secret,
            Multiline = setting.Multiline,
            Required = setting.Required,
            Options = setting.Choices.ToList(),
            HelpText = setting.HelpText,
            DefaultValueJson = setting.DefaultJson,
            Ownership = "provider-account"
        }).ToList();
        var route = new AdminUiProviderCapabilityRoute
        {
            RouteId = $"{item.Origin.ToString().ToLowerInvariant()}:{item.Id}",
            Name = item.Origin == ProviderOrigin.Extension
                ? $"{item.DisplayName} · Extension SDK {item.SdkVersion}"
                : item.DisplayName,
            Origin = item.Origin.ToString().ToLowerInvariant(),
            Capabilities = categories
        };
        var existing = providers.SingleOrDefault(provider =>
            provider.Id.Equals(item.Id, StringComparison.Ordinal));
        if (existing != null)
        {
            existing.Description ??= item.Description;
            existing.Categories = existing.Categories
                .Concat(categories)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            existing.AccountSettings = existing.AccountSettings
                .Concat(accountSettings)
                .GroupBy(setting => setting.Key, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            if (existing.CapabilityRoutes.All(existingRoute =>
                    existingRoute.RouteId != route.RouteId))
            {
                existing.CapabilityRoutes.Add(route);
            }
            return;
        }

        providers.Add(new AdminUiProvider
        {
            Id = item.Id,
            Name = item.DisplayName,
            Description = item.Description,
            Icon = item.Id is "monochrome" or "tidal" ? item.Id : "extension",
            LogoUrl = item.Origin == ProviderOrigin.Extension && item.Branding != null
                ? $"/api/admin/extensions/providers/{Uri.EscapeDataString(item.Id)}/icon"
                : null,
            Status = "unknown",
            Categories = categories,
            Notes = item.Origin == ProviderOrigin.Extension
                ? [$"Extension SDK {item.SdkVersion}"]
                : [],
            ConnectionKind = item.Origin == ProviderOrigin.Extension
                ? "extension"
                : "built_in",
            UsesSignedSession = item.UsesSignedSession,
            OriginName = item.Origin == ProviderOrigin.Extension
                ? originNames.GetValueOrDefault(item.Id) ?? "Extension"
                : "Built-in",
            ImplementationOrigin = item.Origin.ToString().ToLowerInvariant(),
            RouteId = route.RouteId,
            AccountSettings = accountSettings,
            CapabilityRoutes = [route]
        });
    }

    private void ApplyCurrentState(AdminUiProvider provider, EffectiveProviderPolicySnapshot? policy, List<ProviderRuntimeStatus> runtimeStatuses)
    {
        var registered = registry?.TryGet(provider.Id, out var descriptor) == true ? descriptor : null;
        var useMode = policy?.GetProviderMode(provider.Id) ?? (registered == null
            ? ProviderUseMode.Automatic : ProviderUsePolicy.DefaultMode(registered));
        provider.UseMode = ProviderUsePolicy.Name(useMode);
        provider.SupportedAudiences = ProviderAccountAudiences.Supported(registry, provider.Id)
            .Select(scope => scope.ToString()).ToList();
        provider.SharingDescription = ProviderAccountAudiences.Description(registry, provider.Id);
        var statuses = runtimeStatuses
            .Where(status => status.Provider.Equals(provider.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (statuses.Count > 0)
        {
            provider.RuntimeCapabilities = statuses.Select(ToAdminRuntimeCapability).ToList();
            provider.Status = AggregateStatus(statuses);
        }
        else if (registered?.Origin == ProviderOrigin.BuiltIn &&
                 registered.Capabilities.Any(capability => capability.HasUsableImplementation) &&
                 registered.Capabilities.Where(capability => capability.HasUsableImplementation)
                     .All(capability => capability.AccountRequirement == ProviderAccountRequirement.Required))
        {
            provider.Status = "needs_config";
        }
        if (policy?.DisabledProviders.Contains(provider.Id) == true || useMode == ProviderUseMode.Off)
            provider.Status = "disabled";
    }

    private AdminUiProviderRuntimeCapability ToAdminRuntimeCapability(ProviderRuntimeStatus status) =>
        new()
        {
            Id = status.Capability,
            Supported = status.IsSupported,
            Configuration = !status.IsSupported ? "unsupported" : status.Configuration switch
            {
                ProviderConfigurationState.NotRequired => "not_required",
                ProviderConfigurationState.Configured => "configured",
                _ => "needs_configuration"
            },
            Health = status.Health.ToString().ToLowerInvariant(),
            Ready = status.IsReady,
            CanAttempt = status.CanAttempt,
            CanTest = statusManager.CanTestCapability(status.Provider, status.Capability),
            TestedAt = status.TestedAt,
            LatencyMilliseconds = status.LatencyMilliseconds,
            VerificationMeasurementId = status.VerificationMeasurementId,
            VerificationMethod = status.VerificationMethod,
            ReasonCode = status.ReasonCode
        };

    internal static string AggregateStatus(IReadOnlyList<ProviderRuntimeStatus> statuses)
    {
        if (statuses.All(status => !status.IsSupported))
        {
            return "unsupported";
        }

        if (statuses.All(status => !status.IsEnabled))
        {
            return "disabled";
        }

        if (statuses.Any(status => status.Health == ProviderHealthState.Testing))
        {
            return "testing";
        }

        var enabledSupported = statuses.Where(status => status.IsEnabled && status.IsSupported).ToList();
        if (enabledSupported.All(status =>
                status.Configuration == ProviderConfigurationState.NeedsConfiguration))
        {
            return "needs_config";
        }

        if (enabledSupported.Any(status =>
                status.Configuration == ProviderConfigurationState.NeedsConfiguration))
        {
            return "partial_config";
        }

        if (enabledSupported.Any(status => status.Health == ProviderHealthState.Degraded))
        {
            return "degraded";
        }

        if (enabledSupported.Any(status => status.IsReady))
        {
            return "healthy";
        }

        return "available";
    }

    public List<AdminUiPriorityGroup> PriorityGroups(string activeBackend, EffectiveProviderPolicySnapshot? policy, IReadOnlySet<string> known)
    {
        var library = LocalLibrary(activeBackend);
        return
        [
            Priority(
                ProviderCapabilityKind.Metadata,
                "metadata",
                "Metadata search order",
                "Orders sources among similarly relevant search results. Title, artist, and requested versions determine relevance. Playback uses Streaming and Download order below.",
                "MULTI_PROVIDER_ENABLED_SEARCH"),
            Priority(
                ProviderCapabilityKind.Download,
                "download",
                "Download priority",
                "Download routes after the local library. Drag to change which source fills a missing track.",
                pinnedProvider: library),
            Priority(
                ProviderCapabilityKind.Streaming,
                "streaming",
                "Streaming priority",
                "Stream routes after the local library. Drag to change which source plays a missing track.",
                pinnedProvider: library),
            Priority(
                ProviderCapabilityKind.Playlist,
                "playlist",
                "Playlist discovery priority",
                "Order used when fetching playlists and playlist tracks from each source.",
                "MULTI_PROVIDER_ENABLED_PLAYLIST"),
            Priority(
                ProviderCapabilityKind.Lyrics,
                "lyrics",
                "Lyrics priority",
                "Saved choices take precedence. Otherwise, word timing wins over line timing, then plain text. This order breaks ties.")
        ];

        AdminUiPriorityGroup Priority(ProviderCapabilityKind capability, string id, string label, string description,
            string? enabledEnvKey = null, AdminUiPinnedProvider? pinnedProvider = null)
        {
            var definition = ProviderOrderPolicyCatalog.Find(capability)!;
            return new()
            {
                Id = id,
                Label = label,
                Description = description,
                EnvKey = definition.BootstrapKey,
                EnabledEnvKey = enabledEnvKey,
                Providers = ProviderOrder(capability, definition, policy, known),
                PinnedProvider = pinnedProvider
            };
        }
    }

    private static AdminUiPinnedProvider LocalLibrary(string activeBackend)
    {
        var subsonic = activeBackend.Equals("Subsonic", StringComparison.OrdinalIgnoreCase);
        return new()
        {
            Id = subsonic ? "subsonic-local" : "jellyfin-local",
            Name = subsonic ? "Subsonic" : "Jellyfin",
            Icon = subsonic ? "subsonic" : "jellyfin",
            Reason = "Local library is always checked first. This entry is fixed."
        };
    }

    private List<string> ProviderOrder(ProviderCapabilityKind capability, ProviderOrderPolicyDefinition definition,
        EffectiveProviderPolicySnapshot? policy, IReadOnlySet<string> known)
    {
        var providers = (policy?.GetProviderOrder(capability) ??
                (configuration[definition.BootstrapKey] ?? definition.DefaultValue)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(AppleMusicClient.NormalizeProviderId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            // A saved order can still name a source that was removed; there is nothing left to order there.
            .Where(providerId => known.Contains(providerId) || capability == ProviderCapabilityKind.Lyrics && providerId is "backend" or "kept")
            .ToList();
        if (registry != null)
        {
            var available = registry.FindByCapability(capability, includeNonOperational: true);
            providers.AddRange(available.Select(provider => provider.Id)
                .Where(providerId => !providers.Contains(providerId, StringComparer.OrdinalIgnoreCase))
                .OrderBy(providerId => providerId, StringComparer.Ordinal));
            if (capability == ProviderCapabilityKind.Metadata)
            {
                var lookupOnly = available.Where(provider => !provider.Capabilities
                        .Single(item => item.Capability == capability).Hooks.Any(hook => hook is "searchTracks" or "searchAlbums" or "searchArtists"))
                    .Select(provider => provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                providers.RemoveAll(lookupOnly.Contains);
            }
        }
        if (capability == ProviderCapabilityKind.Lyrics)
            foreach (var source in new[] { "backend", "kept" })
                if (!providers.Contains(source, StringComparer.Ordinal)) providers.Add(source);
        return providers;
    }

    private string ProviderStatus(
        string id,
        string configuredStatus,
        IReadOnlySet<string>? disabledProviders)
    {
        var disabled = disabledProviders?.Contains(id) ??
            (configuration["MULTI_PROVIDER_DISABLED_PROVIDERS"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(id, StringComparer.OrdinalIgnoreCase);
        return disabled ? "disabled" : configuredStatus;
    }
}
