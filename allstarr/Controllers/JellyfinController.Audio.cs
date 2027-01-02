using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.Mvc;
using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Services.Jellyfin;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    #region Audio Streaming

    [HttpGet("Items/{itemId}/Download")]
    [HttpGet("Items/{itemId}/File")]
    [HttpHead("Items/{itemId}/Download")]
    [HttpHead("Items/{itemId}/File")]
    public async Task<IActionResult> DownloadAudio(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return BadRequest(new { error = "Missing item ID" });
        }

        var endpoint = Request.Path.Value?.EndsWith("/File", StringComparison.OrdinalIgnoreCase) == true ? "File" : "Download";
        var download = !PlaysFromDownloadAddress(Request.Query, endpoint);
        if (!download) NoteAudioRequest(itemId, endpoint);

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(itemId);
        var query = Request.QueryString.Value ?? "";
        var requested = itemId;
        if (isExternal && await ResolvePlayableNativeTrackAsync(itemId) is { } nativeId)
        {
            itemId = nativeId;
            isExternal = false;
            query = NativeQuery(nativeId);
        }

        if (!isExternal)
        {
            var fullPath = $"Items/{itemId}/{endpoint}{query}";

            return await ProxyJellyfinStream(fullPath, itemId, provider == null ? null :
                () => StreamExternalContent(provider, externalId!, requested, originalDownload: download, retainOriginalMedia: download));
        }

        return await StreamExternalContent(provider!, externalId!, itemId, originalDownload: download, retainOriginalMedia: download);
    }

    // Feishin and Finamp play from the addresses Jellyfin has for downloads, unless they are set to convert. Such a play
    // needs what every other play gets: another source when one fails, and a copy kept for the next time. Feishin names a
    // play session, an empty one. Finamp puts the sign-in into a File address for its player and sends it as a header
    // for a download.
    internal static bool PlaysFromDownloadAddress(IQueryCollection query, string endpoint) => query.ContainsKey("playSessionId") ||
        endpoint == "File" && (query.ContainsKey("ApiKey") || query.ContainsKey("api_key"));

    [HttpGet("Audio/{itemId}/stream.")]
    [HttpHead("Audio/{itemId}/stream.")]
    [HttpGet("Audio/{itemId}/stream")]
    [HttpGet("Audio/{itemId}/stream.{container}")]
    [HttpHead("Audio/{itemId}/stream")]
    [HttpHead("Audio/{itemId}/stream.{container}")]
    public async Task<IActionResult> StreamAudio(string itemId, string? container = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return BadRequest(new { error = "Missing item ID" });
        }

        NoteAudioRequest(itemId, string.IsNullOrEmpty(container) ? "stream" : "stream." + container);

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(itemId);
        var query = Request.QueryString.Value ?? "";
        var requested = itemId;
        if (isExternal && await ResolvePlayableNativeTrackAsync(itemId) is { } nativeId)
        {
            itemId = nativeId;
            isExternal = false;
            query = NativeQuery(nativeId);
        }

        var delivery = ProviderAudioDeliveryRequests.Jellyfin(Request.Query, container: container);
        if (!isExternal)
        {
            var fullPath = string.IsNullOrEmpty(container)
                ? $"Audio/{itemId}/stream"
                : $"Audio/{itemId}/stream.{container}";

            return await ProxyJellyfinStream(fullPath + query, itemId, provider == null ? null :
                () => StreamExternalContent(provider, externalId!, requested, delivery: delivery));
        }

        return await StreamExternalContent(provider!, externalId!, itemId, delivery: delivery);
    }

    // Logs what the app asked for and how much of it went out; nothing else records that for a song played through these routes.
    private void NoteAudioRequest(string itemId, string shape)
    {
        var query = Request.Query;
        var device = (HttpContext.Items[ProtocolExecutionContextFactory.HttpContextItemKey] as ProtocolExecutionContext)?.Client.DeviceId ??
            query["DeviceId"].FirstOrDefault();
        var asked = string.Equals(query["static"], "true", StringComparison.OrdinalIgnoreCase) ? "as it is"
            : $"{query["AudioCodec"].FirstOrDefault() ?? "any codec"} at {query["AudioBitRate"].FirstOrDefault() ?? query["MaxStreamingBitrate"].FirstOrDefault() ?? "any"} bit/s";
        var from = long.TryParse(query["StartTimeTicks"], out var ticks) ? ticks / TimeSpan.TicksPerSecond : 0;
        var range = Request.Headers.Range.ToString();
        var http = HttpContext;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var body = new CountedResponseBody(http.Response.Body);
        http.Response.Body = body;
        http.Response.OnCompleted(() =>
        {
            _logger.LogInformation(
                "Audio request ended: {Method} {Shape} of {ItemId} for device {DeviceId}, {Asked}, from {StartSeconds} s, range {Range}; answered {StatusCode}, sent {SentBytes} of {LengthBytes} bytes, client left {ClientLeft}, {ElapsedMs} ms",
                http.Request.Method, shape, itemId, device ?? "unknown", asked, from, range.Length == 0 ? "none" : range.Length > 80 ? range[..80] : range,
                http.Response.StatusCode, body.Sent, http.Response.ContentLength, http.RequestAborted.IsCancellationRequested,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Task.CompletedTask;
        });
    }

    // A service song played from its library copy goes back to the service when the media server no longer has the
    // copy or can't open it.
    private async Task<IActionResult> ProxyJellyfinStream(string path, string itemId, Func<Task<IActionResult>>? instead = null)
    {
        if (!await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().AllowsAsync(HttpContext, itemId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = CleanOnlyProtocolContent.UnavailableMessage });
        var jellyfinUrl = JellyfinProxyService.NormalizeQueryCredentials(
            $"{_settings.Url?.TrimEnd('/')}/{path}");

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get,
                jellyfinUrl);

            AuthHeaderHelper.ForwardAuthHeaders(Request.Headers, request);

            _streamingResponseAdapter.ForwardRangeRequestHeaders(Request.Headers, request);

            var response = await _proxyService.SendBackendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                HttpContext.RequestAborted);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                // Jellyfin's own answer is relayed to the app as it is; Allstarr did not fail, so this is no error here.
                _logger.Log(statusCode >= 500 ? LogLevel.Warning : LogLevel.Information,
                    "Jellyfin answered {StatusCode} for the stream of {ItemId}; the app gets the same answer", statusCode, itemId);
                var refused = await _streamingResponseAdapter.CreateAsync(HttpContext, response, HttpContext.RequestAborted,
                    enableRangeProcessing: false);
                return await CanNotPlayFromLibraryAsync(itemId, statusCode) && instead != null ? await instead() : refused;
            }
            return await _streamingResponseAdapter.CreateAsync(
                HttpContext,
                response,
                HttpContext.RequestAborted,
                enableRangeProcessing: false);
        }
        catch (Exception ex)
        {
            // An app that skips to another song drops this request. That's no failure.
            if (!HttpContext.RequestAborted.IsCancellationRequested)
                _logger.LogError(ex, "Failed to proxy stream from Jellyfin for {ItemId}", itemId);
            return ProtocolStreamingResponseAdapter.CreateTransportFailure(
                HttpContext.RequestAborted,
                ex,
                "Streaming failed");
        }
    }

    // A song Jellyfin no longer has is asked about at once, so its copy isn't chosen again. One Jellyfin can't open is checked
    // in the background, for the administrators' list.
    private async Task<bool> CanNotPlayFromLibraryAsync(string itemId, int statusCode)
    {
        if (HttpContext.GetProtocolExecutionContext() is not { } context) return false;
        var services = HttpContext.RequestServices;
        if (statusCode == StatusCodes.Status404NotFound)
            return services.GetService<LibraryGoneTracks>() is { } gone && await gone.CheckAsync(context, itemId, HttpContext.RequestAborted);
        if (statusCode == StatusCodes.Status500InternalServerError && context.Actor?.EffectiveUserId is { } listener &&
            services.GetService<LibraryFileDamage>() is { } files)
            await files.QueueRefusedAsync(listener, itemId, HttpContext.RequestAborted);
        return statusCode >= StatusCodes.Status500InternalServerError;
    }

    private async Task<IActionResult> StreamExternalContent(
        string provider,
        string externalId,
        string requestedItemId,
        ProviderAudioDeliveryRequest? delivery = null,
        bool originalDownload = false,
        bool retainOriginalMedia = false)
    {
        try
        {
            var protocol = HttpContext.RequireProtocolExecutionContext() with
            {
                RequestedItemId = requestedItemId,
                IsOriginalDownload = originalDownload,
                RetainOriginalMedia = retainOriginalMedia
            };
            return await _streamOpener.OpenAsync(HttpContext, protocol, provider, externalId,
                delivery?.Quality ?? ProviderAudioQuality.Any, delivery);
        }
        catch (Exception ex)
        {
            return HandleExternalStreamFailure(provider, externalId, ex);
        }
    }

    private IActionResult HandleExternalStreamFailure(string provider, string externalId, Exception ex)
    {
        if (HttpContext.RequestAborted.IsCancellationRequested && ex is OperationCanceledException)
        {
            _logger.LogInformation("Client aborted external stream request for {Provider}:{ExternalId}", provider, externalId);
            return StatusCode(499);
        }

        if (ex is LocalCapacityException busy)
        {
            LocalCapacityException.MarkResponse(Response);
            return StatusCode(503, new { error = busy.SafeMessage, code = LocalCapacityException.Code });
        }
        var (statusCode, errorMessage) = MapExternalStreamException(ex);

        if (ex is ProtocolProviderUnavailableException unavailable)
        {
            _logger.LogWarning("External playback unavailable: {Reason}", unavailable.Message);
            unavailable.MarkResponse(Response);
            // A proxy's or a restarting server's 503 says nothing, so an app can tell this one from them and skip the song.
            if (unavailable is { RetryAfter: null, Lasting: true }) Response.Headers["X-Allstarr-Playback"] = "unplayable";
        }
        else if (ex is HttpRequestException httpRequestException && httpRequestException.StatusCode.HasValue)
        {
            _logger.LogError("Failed to stream external song {Provider}:{ExternalId}: responding {StatusCode}; upstream returned {UpstreamStatus}: {ReasonPhrase}",
                provider,
                externalId,
                statusCode,
                (int)httpRequestException.StatusCode.Value,
                httpRequestException.StatusCode.Value);
            _logger.LogDebug(ex, "Detailed streaming failure for external song {Provider}:{ExternalId}", provider, externalId);
        }
        else if (ex is ProviderAudioProfileException or ProviderAudioOffsetException or FileNotFoundException)
        {
            _logger.LogWarning("The app can't be sent {Provider}:{ExternalId}: {Reason}", provider, externalId, ex.Message);
        }
        else
        {
            _logger.LogError(ex, "Failed to stream external song {Provider}:{ExternalId}: responding {StatusCode}",
                provider, externalId, statusCode);
        }

        // A play no source could serve answers with what it tried, readable again by its playback request id.
        return StatusCode(statusCode, allstarr.Core.ClientApiV2.V2PlaybackAttempts.ErrorBody(HttpContext, statusCode, errorMessage));
    }

    internal static (int statusCode, string errorMessage) MapExternalStreamException(Exception ex)
    {
        if (ex is LocalCapacityException busy) return (503, busy.SafeMessage);

        // Gone from its service, or the service was removed. A 5xx would have apps try it again.
        if (ex is FileNotFoundException) return (StatusCodes.Status404NotFound, "External track not found");

        if (ex is ProviderAudioOffsetException offset) return ((int)offset.StatusCode, offset.Message);

        if (ex is ProviderAudioProfileException profile)
            return (StatusCodes.Status406NotAcceptable, profile.Message);

        if (ex is ProtocolProviderUnavailableException unavailable)
            return (StatusCodes.Status503ServiceUnavailable, unavailable.Message);

        if (ex is ProtocolProviderAccountAccessException access)
            return (StatusCodes.Status403Forbidden, access.Message);

        if (ex is UnauthorizedAccessException)
        {
            return (StatusCodes.Status403Forbidden, "External provider account is unavailable");
        }

        if (ex is TimeoutException or OperationCanceledException)
        {
            return (StatusCodes.Status504GatewayTimeout, "External provider timed out");
        }

        if (ex is HttpRequestException httpRequestException)
        {
            return httpRequestException.StatusCode switch
            {
                HttpStatusCode.NotFound => (StatusCodes.Status404NotFound, "External track not found"),
                HttpStatusCode.BadRequest => (StatusCodes.Status400BadRequest, "Invalid byte range request."),
                HttpStatusCode.Conflict => (StatusCodes.Status409Conflict,
                    "The playback source changed. Try again."),
                HttpStatusCode.RequestedRangeNotSatisfiable => (StatusCodes.Status416RangeNotSatisfiable,
                    "The requested byte range is outside the available audio file."),
                HttpStatusCode.TooManyRequests => (StatusCodes.Status503ServiceUnavailable, "External provider is rate limiting requests"),
                HttpStatusCode.BadGateway or
                HttpStatusCode.ServiceUnavailable or
                HttpStatusCode.GatewayTimeout or
                HttpStatusCode.InternalServerError => (StatusCodes.Status503ServiceUnavailable, "External provider is unavailable"),
                _ => (StatusCodes.Status502BadGateway, "External provider request failed")
            };
        }

        if (ex is InvalidOperationException invalidOperationException &&
            invalidOperationException.Message.Contains("endpoints", StringComparison.OrdinalIgnoreCase))
        {
            return (StatusCodes.Status503ServiceUnavailable, "External provider has no healthy endpoints");
        }

        if (ex.Message.Contains("endpoints failed", StringComparison.OrdinalIgnoreCase))
        {
            return (StatusCodes.Status503ServiceUnavailable, "External provider has no healthy endpoints");
        }

        return (StatusCodes.Status502BadGateway, "External stream failed");
    }

    // Jellyfin Web and most clients negotiate adaptive playback through this route.
    [HttpGet("Audio/{itemId}/universal")]
    [HttpHead("Audio/{itemId}/universal")]
    public async Task<IActionResult> UniversalAudio(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return BadRequest(new { error = "Missing item ID" });
        }

        NoteAudioRequest(itemId, "universal");

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(itemId);
        var query = Request.QueryString.Value ?? "";
        var requested = itemId;
        if (isExternal && await ResolvePlayableNativeTrackAsync(itemId) is { } nativeId)
        {
            itemId = nativeId;
            isExternal = false;
            query = NativeQuery(nativeId);
        }

        var delivery = ProviderAudioDeliveryRequests.Jellyfin(Request.Query, universal: true);
        if (!isExternal)
        {
            var fullPath = $"Audio/{itemId}/universal{query}";

            return await ProxyJellyfinStream(fullPath, itemId, provider == null ? null :
                () => StreamExternalContent(provider, externalId!, requested, delivery: delivery));
        }

        return await StreamExternalContent(provider!, externalId!, itemId, delivery: delivery);
    }

    #endregion
}
