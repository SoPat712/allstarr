using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Playback;
using Microsoft.Extensions.Options;
using allstarr.Models.Settings;

namespace allstarr.Core.Caching;

/// <summary>
/// Cleans up temporary audio every hour: the files finished downloads left behind, and in cache mode the cached songs
/// past their age.
/// </summary>
public class CacheCleanupService : BackgroundService
{
    private readonly allstarr.Core.Operations.BackgroundTaskActivity? _taskActivity;
    private readonly ManagedTrackCacheService _audio;
    private readonly ProviderDownloadArtifactResolver _downloads;
    private readonly LibraryPromotionService _additions;
    private readonly SubsonicSettings _subsonicSettings;
    private readonly ILogger<CacheCleanupService> _logger;
    private bool _cleanupFailed;
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromHours(1);

    public CacheCleanupService(
        ManagedTrackCacheService audio,
        ProviderDownloadArtifactResolver downloads,
        LibraryPromotionService additions,
        IOptions<SubsonicSettings> subsonicSettings,
        ILogger<CacheCleanupService> logger, allstarr.Core.Operations.BackgroundTaskActivity? taskActivity = null)
    {
        _audio = audio;
        _downloads = downloads;
        _additions = additions;
        _taskActivity = taskActivity;
        _subsonicSettings = subsonicSettings.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "CacheCleanupService started with cleanup interval of {Interval}",
            _cleanupInterval);

        _taskActivity?.Register("audio-cache-cleanup", "Temporary audio cleanup", _cleanupInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _cleanupFailed = false;
                _taskActivity?.Started("audio-cache-cleanup");
                await CleanupFinishedDownloadsAsync(stoppingToken);
                if (_subsonicSettings.StorageMode == StorageMode.Cache)
                {
                    await CleanupOldCachedFilesAsync(stoppingToken);
                }
                if (_taskActivity != null) await _taskActivity.CompletedAsync("audio-cache-cleanup", !_cleanupFailed, stoppingToken);
                await Task.Delay(_cleanupInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Service is stopping, exit gracefully
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during cache cleanup");
                if (_taskActivity != null) await _taskActivity.CompletedAsync("audio-cache-cleanup", false, stoppingToken);
                // Continue running even if cleanup fails
                await Task.Delay(_cleanupInterval, stoppingToken);
            }
        }

        _logger.LogInformation("CacheCleanupService stopped");
    }

    // A failure here is reported with the run and leaves the cached songs' turn alone.
    internal async Task CleanupFinishedDownloadsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var copies = await _additions.DeleteEndedCopiesAsync(now - ProviderDownloadArtifactResolver.FinishedWorkspaceAge, cancellationToken);
            var result = await _downloads.DeleteFinishedWorkspacesAsync(now, cancellationToken);
            result = new(result.Removed + copies.Removed, result.Bytes + copies.Bytes, result.Failed + copies.Failed, result.Error ?? copies.Error);
            if (result.Removed > 0)
                _logger.LogInformation("Removed {Count} finished downloads nothing needs any more ({Megabytes:0.#} MB)",
                    result.Removed, result.Bytes / 1_000_000d);
            if (result.Failed == 0) return;
            _cleanupFailed = true;
            _logger.LogWarning(result.Error, "{Count} finished downloads could not be removed; trying again in an hour", result.Failed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _cleanupFailed = true;
            _logger.LogError(error, "Error while removing finished downloads");
        }
    }

    internal Task CleanupOldCachedFilesAsync(CancellationToken cancellationToken) =>
        _audio.CleanupExpiredAudioAsync(TimeSpan.FromHours(_subsonicSettings.CacheDurationHours), cancellationToken);
}
