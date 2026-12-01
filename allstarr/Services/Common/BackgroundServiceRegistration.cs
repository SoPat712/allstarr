using allstarr.Models.Settings;
using allstarr.Services.Spotify;
using allstarr.Services.Validation;

namespace allstarr.Services.Common;

/// <summary>
/// Registers the hosted services and the Spotify services they depend on.
/// Kept apart from Program so both backends' service graphs can be checked in tests.
/// </summary>
public static class BackgroundServiceRegistration
{
    public static IServiceCollection AddAllstarrBackgroundServices(
        this IServiceCollection services,
        BackendType backendType)
    {
        // Register orchestrator as hosted service
        services.AddHostedService<StartupValidationOrchestrator>();

        // Register cache cleanup service (only runs when StorageMode is Cache)
        services.AddHostedService<CacheCleanupService>();

        // Register cache warming service (loads file caches into Redis on startup)
        services.AddHostedService<CacheWarmingService>();

        // Register Redis persistence service (snapshots Redis to files periodically)
        services.AddHostedService<RedisPersistenceService>();

        // Register Spotify mapping service (global Spotify ID → Local/External mappings)
        services.AddSingleton<SpotifyMappingService>();

        // Register Spotify mapping validation service (validates and upgrades mappings).
        // It needs the Jellyfin proxy, which only exists for the Jellyfin backend.
        if (backendType == BackendType.Jellyfin)
        {
            services.AddSingleton<SpotifyMappingValidationService>();
        }

        // Register Spotify mapping migration service (migrates legacy per-playlist mappings to global format)
        services.AddHostedService<SpotifyMappingMigrationService>();

        // Register Spotify playlist fetcher (uses direct Spotify API when SpotifyApi is enabled)
        services.AddSingleton<SpotifyPlaylistFetcher>();
        services.AddHostedService(sp => sp.GetRequiredService<SpotifyPlaylistFetcher>());

        // Register Spotify missing tracks fetcher (legacy - only runs when SpotifyImport is enabled and SpotifyApi is disabled)
        services.AddHostedService<SpotifyMissingTracksFetcher>();

        // Register Spotify track matching service (pre-matches tracks with rate limiting)
        services.AddSingleton<SpotifyTrackMatchingService>();
        services.AddHostedService(sp => sp.GetRequiredService<SpotifyTrackMatchingService>());
        services.AddHostedService<VersionUpgradeRebuildService>();

        return services;
    }
}
