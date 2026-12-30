using allstarr.Providers.Spotify;
using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Playback;
using allstarr.Core.Storage.Invariants;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using allstarr.Models.Settings;
using allstarr.Filters;
using allstarr.Services.Jellyfin;
using allstarr.Services.Subsonic;
using allstarr.Services.Admin;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin")]
[ServiceFilter(typeof(AdminPortFilter))]
public class DiagnosticsController : ControllerBase
{
    private readonly ILogger<DiagnosticsController> _logger;
    private readonly SpotifyImportSettings _spotifyImportSettings;
    private readonly JellyfinSettings _jellyfinSettings;
    private readonly BackendSelectionAuthority _backendSelection;

    public DiagnosticsController(
        ILogger<DiagnosticsController> logger,
        IConfiguration configuration,
        IOptions<SpotifyImportSettings> spotifyImportSettings,
        IOptions<JellyfinSettings> jellyfinSettings,
        BackendSelectionAuthority? backendSelection = null)
    {
        _logger = logger;
        _spotifyImportSettings = spotifyImportSettings.Value;
        _jellyfinSettings = jellyfinSettings.Value;
        _backendSelection = backendSelection ?? new BackendSelectionAuthority(
            Enum.TryParse<BackendType>(
                configuration["Backend:Type"],
                ignoreCase: true,
                out var configuredBackend)
                ? configuredBackend
                : BackendType.Jellyfin,
            configuration["Backend:Type"] ?? BackendType.Jellyfin.ToString(),
            "test-or-legacy-construction",
            false,
            false,
            null);
    }

    [HttpGet("diagnostics/playback-starts")]
    public async Task<IActionResult> PlaybackStarts([FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true })
            return StatusCode(StatusCodes.Status403Forbidden);
        var store = HttpContext.RequestServices.GetRequiredService<PlaybackStartTimingStore>();
        return Ok(new
        {
            items = await store.ReadAsync(limit, cancellationToken),
            maximumSamples = PlaybackStartTimingStore.MaximumSamples,
            retentionDays = PlaybackStartTimingStore.Retention.TotalDays
        });
    }

    /// <summary>Runs the database consistency checks: states the storage model should never hold, with counts and a few row ids.</summary>
    [HttpGet("diagnostics/storage-invariants")]
    public async Task<IActionResult> StorageInvariantReport(CancellationToken cancellationToken = default)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true })
            return StatusCode(StatusCodes.Status403Forbidden);
        var results = await HttpContext.RequestServices.GetRequiredService<StorageInvariantChecker>().RunAsync(cancellationToken);
        return Ok(new { passed = results.All(item => item.Passed), items = results });
    }

    [HttpGet("media-probe")]
    public async Task<IActionResult> ProbeMediaPipeline(CancellationToken cancellationToken = default)
    {
        if (!_backendSelection.EffectiveValue.Equals("Jellyfin", StringComparison.OrdinalIgnoreCase))
            return await ProbeSubsonicAsync(cancellationToken);

        var proxy = HttpContext.RequestServices.GetService<JellyfinProxyService>();
        if (proxy == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                success = false,
                backend = "Jellyfin",
                code = "proxy_unavailable",
                message = "The Jellyfin proxy service is unavailable."
            });
        }

        try
        {
            return await ProbeJellyfinAsync(proxy, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Jellyfin media pipeline probe failed");
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                success = false,
                backend = "Jellyfin",
                code = "media_probe_failed",
                message = "The Jellyfin media pipeline probe failed."
            });
        }
    }

    private async Task<IActionResult> ProbeSubsonicAsync(CancellationToken cancellationToken)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true } administrator)
            return StatusCode(StatusCodes.Status403Forbidden);
        var probed = await HttpContext.RequestServices.GetRequiredService<SubsonicMediaProbe>()
            .CheckAsync(administrator.BackendInstanceId, administrator.UserId, cancellationToken);
        return Ok(new { success = probed.Success, backend = _backendSelection.EffectiveValue, code = probed.Code, message = probed.Message });
    }

    private async Task<IActionResult> ProbeJellyfinAsync(JellyfinProxyService proxy, CancellationToken cancellationToken)
    {
        var itemsQuery = new Dictionary<string, string>
        {
            ["Recursive"] = "true",
            ["IncludeItemTypes"] = "Audio",
            ["Limit"] = "25",
            ["Fields"] = "PrimaryImageAspectRatio,ProviderIds"
        };
        if (!string.IsNullOrWhiteSpace(_jellyfinSettings.UserId)) itemsQuery["userId"] = _jellyfinSettings.UserId;
        var (itemsDocument, statusCode) = await proxy.GetJsonAsyncInternal("Items", itemsQuery);
        using var document = itemsDocument;
        if (statusCode < 200 || statusCode >= 300 || itemsDocument == null)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                success = false,
                backend = "Jellyfin",
                code = "metadata_probe_failed",
                metadataStatus = statusCode,
                message = "Jellyfin did not return library metadata."
            });
        }

        if (!itemsDocument.RootElement.TryGetProperty("Items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                success = false,
                backend = "Jellyfin",
                code = "metadata_shape_invalid",
                metadataStatus = statusCode,
                message = "Jellyfin returned an unexpected library response."
            });
        }

        var candidate = items.EnumerateArray().FirstOrDefault(item =>
            item.TryGetProperty("Id", out var id) &&
            id.ValueKind == JsonValueKind.String &&
            item.TryGetProperty("ImageTags", out var tags) &&
            tags.ValueKind == JsonValueKind.Object &&
            tags.TryGetProperty("Primary", out var primary) &&
            primary.ValueKind == JsonValueKind.String);

        if (candidate.ValueKind == JsonValueKind.Undefined)
        {
            return Ok(new
            {
                success = false,
                backend = "Jellyfin",
                code = "no_artwork_candidate",
                metadataStatus = statusCode,
                checkedItems = items.GetArrayLength(),
                message = "No audio item with primary artwork was found in the probe sample."
            });
        }

        var itemId = candidate.GetProperty("Id").GetString()!;
        var imageTag = candidate.GetProperty("ImageTags").GetProperty("Primary").GetString();
        var (imageBytes, contentType) = await proxy.GetBytesAsync(
            $"Items/{Uri.EscapeDataString(itemId)}/Images/Primary",
            CoverQuery(imageTag));
        var validImage = imageBytes is { Length: > 0 } &&
                         contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
        var player = await ProbePlayerAsync(proxy, itemId, imageTag, cancellationToken);

        var successfulPipeline = validImage && (player is null or { ArtworkAvailable: true, StreamAvailable: true });

        return Ok(new
        {
            success = successfulPipeline,
            backend = "Jellyfin",
            code = successfulPipeline ? "media_pipeline_healthy" : "artwork_probe_failed",
            metadataStatus = statusCode,
            checkedItems = items.GetArrayLength(),
            artwork = new
            {
                available = validImage,
                contentType = validImage ? contentType : null,
                bytes = imageBytes?.Length ?? 0
            },
            playerArtwork = new
            {
                tested = player != null,
                available = player?.ArtworkAvailable == true,
                contentType = player?.ArtworkAvailable == true ? player.ArtworkContentType : null,
                bytes = player?.ArtworkBytes ?? 0
            },
            playerStreaming = new
            {
                tested = player != null,
                available = player?.StreamAvailable == true,
                status = player?.StreamStatus ?? 0,
                contentType = player?.StreamAvailable == true ? player.StreamContentType : null,
                bytes = player?.StreamBytes ?? 0
            },
            message = successfulPipeline
                ? player != null
                    ? "Song details, artwork and playback all work through Allstarr."
                    : "Song details and album artwork work through Allstarr."
                : player is { StreamAvailable: false }
                    ? "Song details and artwork work, but a signed-in music app could not play audio through Allstarr."
                : player is { ArtworkAvailable: false }
                    ? "Song details work, but a signed-in music app could not load artwork through Allstarr."
                    : "Song details work, but Allstarr could not load artwork from Jellyfin."
        });
    }

    /// <summary>Loads the same song's cover and sound the way a signed-in music app does; null without a Jellyfin sign-in.</summary>
    private async Task<PlayerProbe?> ProbePlayerAsync(
        JellyfinProxyService proxy, string itemId, string? imageTag, CancellationToken cancellationToken)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session ||
            string.IsNullOrWhiteSpace(session.JellyfinAccessToken))
            return null;
        var headers = new HeaderDictionary { ["X-Emby-Token"] = session.JellyfinAccessToken };
        var artwork = await proxy.GetBytesSafeAsync(
            $"Items/{Uri.EscapeDataString(itemId)}/Images/Primary", CoverQuery(imageTag), headers, cancellationToken);
        var artworkBytes = artwork.Body?.Length ?? 0;
        var artworkAvailable = artwork.Success && artworkBytes > 0 &&
                               artwork.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
        var stream = await proxy.ProbeAudioStreamAsync(itemId, headers, cancellationToken: cancellationToken);
        return new(artworkAvailable, artwork.ContentType, artworkBytes,
            stream.Success, stream.StatusCode, stream.ContentType, stream.BytesRead);
    }

    private static Dictionary<string, string> CoverQuery(string? imageTag) => new()
    {
        ["maxWidth"] = "300",
        ["maxHeight"] = "300",
        ["tag"] = imageTag ?? string.Empty
    };

    private sealed record PlayerProbe(bool ArtworkAvailable, string? ArtworkContentType, int ArtworkBytes,
        bool StreamAvailable, int StreamStatus, string? StreamContentType, int StreamBytes);

    // Only reports whether playlists are configured; it never reads one.
    [HttpGet("playlist-readiness")]
    public IActionResult ProbePlaylistReadiness()
    {
        var configured = _spotifyImportSettings.Playlists.Count(playlist => !string.IsNullOrWhiteSpace(playlist.Name));
        var none = configured == 0;
        return Ok(new
        {
            success = none,
            code = none ? "no_playlists_configured" : "playlist_source_unavailable",
            message = none
                ? "No provider playlists are configured yet."
                : "Reconnect Spotify, then refresh and match the configured playlists.",
            configuredPlaylists = configured,
            sourcePlaylists = 0,
            renderedPlaylists = 0,
            sourceTracks = 0,
            playableItems = 0,
            unavailableItems = 0,
            affectedPlaylists = Array.Empty<string>(),
            source = new
            {
                provider = "spotify",
                ready = false,
                health = "unknown",
                reasonCode = none ? null : "provider_account_required"
            }
        });
    }
}
