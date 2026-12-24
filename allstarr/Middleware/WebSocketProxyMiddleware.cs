using System.Net.WebSockets;
using Microsoft.Extensions.Options;
using allstarr.Models.Settings;
using allstarr.Services.Jellyfin;
using allstarr.Core.Identity;
using allstarr.Filters;

namespace allstarr.Middleware;

/// <summary>
/// Middleware that proxies WebSocket connections to Jellyfin server.
/// This enables real-time features like session tracking, remote control, and live updates.
/// </summary>
public class WebSocketProxyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly JellyfinSettings _settings;
    private readonly ILogger<WebSocketProxyMiddleware> _logger;
    private readonly JellyfinSessionManager? _sessionManager;
    private readonly JellyfinProxyService? _proxyService;
    private readonly IdentityOptions? _identityOptions;

    public WebSocketProxyMiddleware(
        RequestDelegate next,
        IOptions<JellyfinSettings> settings,
        ILogger<WebSocketProxyMiddleware> logger,
        IEnumerable<JellyfinSessionManager> sessionManagers,
        JellyfinProxyService? proxyService = null,
        IdentityOptions? identityOptions = null)
    {
        _next = next;
        _settings = settings.Value;
        _logger = logger;
        _sessionManager = sessionManagers.FirstOrDefault();
        _proxyService = proxyService;
        _identityOptions = identityOptions;

        _logger.LogInformation("🔧 WEBSOCKET: WebSocketProxyMiddleware initialized - Jellyfin URL: {Url}", _settings.Url);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (_sessionManager == null)
        {
            await _next(context);
            return;
        }

        // Log ALL requests for debugging
        var path = context.Request.Path.Value ?? "";
        var isWebSocket = context.WebSockets.IsWebSocketRequest;

        // Log any request that might be WebSocket-related
        if (path.Contains("socket", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("ws", StringComparison.OrdinalIgnoreCase) ||
            isWebSocket ||
            context.Request.Headers.ContainsKey("Upgrade"))
        {
            _logger.LogDebug("🔍 WEBSOCKET: Potential WebSocket request: Path={Path}, IsWs={IsWs}, Method={Method}, Upgrade={Upgrade}, Connection={Connection}",
                path,
                isWebSocket,
                context.Request.Method,
                context.Request.Headers["Upgrade"].ToString(),
                context.Request.Headers["Connection"].ToString());
        }

        // Check if this is a WebSocket request to /socket
        if (context.Request.Path.StartsWithSegments("/socket", StringComparison.OrdinalIgnoreCase) &&
            context.WebSockets.IsWebSocketRequest)
        {
            _logger.LogDebug("🔌 WEBSOCKET: WebSocket connection request received from {RemoteIp}",
                context.Connection.RemoteIpAddress);

            await HandleWebSocketProxyAsync(context);
            return;
        }

        // Not a WebSocket request, pass to next middleware
        await _next(context);
    }

    private async Task HandleWebSocketProxyAsync(HttpContext context)
    {
        var sessionManager = _sessionManager ??
                             throw new InvalidOperationException("Jellyfin WebSocket support is unavailable.");
        ClientWebSocket? serverWebSocket = null;
        WebSocket? clientWebSocket = null;
        string? deviceId = null;
        JellyfinSessionKey? sessionKey = null;

        try
        {
            deviceId = context.Request.Query["deviceId"].ToString();
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                deviceId = AuthHeaderHelper.ExtractDeviceId(context.Request.Headers);
            }

            if (!string.IsNullOrEmpty(deviceId))
            {
                _logger.LogDebug("🔍 WEBSOCKET: Client WebSocket for device {DeviceId}", deviceId);
            }

            var jellyfinWsUrl = BuildUpstreamSocketUrl(_settings.Url, context.Request.QueryString.Value);

            // Build masked query string for safe logging
            var maskedQuery = BuildMaskedQuery(context.Request.QueryString.Value);
            _logger.LogDebug("🔗 WEBSOCKET: Connecting to Jellyfin WebSocket: {BaseUrl}{MaskedQuery}", jellyfinWsUrl.Split('?')[0], maskedQuery);

            // Connect to Jellyfin WebSocket
            serverWebSocket = new ClientWebSocket();

            var authorization = AuthHeaderHelper.BuildForwardedAuthorization(
                context.Request.Headers,
                deviceId);
            if (authorization is not null)
            {
                serverWebSocket.Options.SetRequestHeader("Authorization", authorization);
                _logger.LogDebug("WEBSOCKET: Forwarded normalized Authorization header");
            }

            serverWebSocket.Options.SetRequestHeader("User-Agent", AppIdentity.UserAgent);

            await serverWebSocket.ConnectAsync(new Uri(jellyfinWsUrl), context.RequestAborted);
            _logger.LogInformation("✓ WEBSOCKET: Connected to Jellyfin WebSocket");

            // Only accept the client socket after upstream auth/handshake succeeds.
            // This ensures auth failures surface as HTTP status (401/403) instead of misleading 101 upgrades.
            clientWebSocket = await context.WebSockets.AcceptWebSocketAsync();
            _logger.LogDebug("✓ WEBSOCKET: Client WebSocket accepted");

            if (!string.IsNullOrEmpty(deviceId))
                sessionKey = await ResolveSessionKeyAsync(context, deviceId);
            if (sessionKey is { } connectedKey)
                await sessionManager.RegisterProxiedWebSocketAsync(connectedKey);

            // Start bidirectional proxying. When either side closes, cancel and await the
            // other direction so no relay task survives the connection cleanup.
            using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var clientToServer = ProxyMessagesAsync(clientWebSocket, serverWebSocket, "Client→Server", relayCancellation.Token);
            var serverToClient = ProxyMessagesAsync(serverWebSocket, clientWebSocket, "Server→Client", relayCancellation.Token);

            await Task.WhenAny(clientToServer, serverToClient);
            await relayCancellation.CancelAsync();
            await Task.WhenAll(clientToServer, serverToClient);

            _logger.LogDebug("🔌 WEBSOCKET: WebSocket proxy connection closed");
        }
        catch (WebSocketException wsEx)
        {
            var isAuthFailure =
                wsEx.Message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                wsEx.Message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                wsEx.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
                wsEx.Message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase);

            if (isAuthFailure)
            {
                _logger.LogWarning("WEBSOCKET: Connection rejected by Jellyfin auth (token expired or session ended)");
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        type = "https://tools.ietf.org/html/rfc9110#section-15.5.4",
                        title = "Forbidden",
                        status = StatusCodes.Status403Forbidden
                    });
                }
            }
            else
            {
                _logger.LogWarning(wsEx, "⚠️ WEBSOCKET: WebSocket error: {Message}", wsEx.Message);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ WEBSOCKET: Error in WebSocket proxy");
        }
        finally
        {
            if (sessionKey is { } disconnectedKey)
            {
                sessionManager.UnregisterProxiedWebSocket(disconnectedKey);
            }

            // Clean up connections
            if (clientWebSocket?.State == WebSocketState.Open)
            {
                try
                {
                    await clientWebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Proxy closing", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error closing client WebSocket");
                }
            }

            if (serverWebSocket?.State == WebSocketState.Open)
            {
                try
                {
                    await serverWebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Proxy closing", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error closing server WebSocket");
                }
            }

            clientWebSocket?.Dispose();
            serverWebSocket?.Dispose();

            // CRITICAL: Notify session manager only when a client socket was accepted.
            if (clientWebSocket != null && sessionKey is { } endedKey)
            {
                _logger.LogInformation("🧹 WEBSOCKET: Client disconnected, removing session for device {DeviceId}", deviceId);
                await sessionManager.RemoveSessionAsync(endedKey);
            }

            _logger.LogDebug("🧹 WEBSOCKET: WebSocket connections cleaned up");
        }
    }

    internal async Task<JellyfinSessionKey?> ResolveSessionKeyAsync(HttpContext context, string deviceId)
    {
        if (_proxyService == null || _identityOptions == null ||
            !JellyfinAuthFilter.HasClientCredentials(context.Request)) return null;
        try
        {
            var (body, status) = await _proxyService.GetJsonAsync(
                JellyfinAuthFilter.BuildCurrentUserEndpoint(context.Request), null, context.Request.Headers);
            using (body)
            {
                return status is >= 200 and < 300 &&
                       JellyfinAuthFilter.TryGetPrincipal(body, out var principalId, out _, out _)
                    ? new(_identityOptions.BackendInstanceId, principalId, deviceId)
                    : null;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            _logger.LogDebug("Could not bind playback state to the verified socket owner ({ExceptionType})", exception.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The backend socket address with the client's query, its credential renamed to the ApiKey parameter as the
    /// HTTP relay does: Jellyfin 12 no longer reads api_key or access_token unless legacy authorization is on.
    /// </summary>
    internal static string BuildUpstreamSocketUrl(string? backendUrl, string? queryString)
    {
        var jellyfinUrl = backendUrl?.TrimEnd('/') ?? "";
        var wsScheme = jellyfinUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" : "ws://";
        var jellyfinHost = jellyfinUrl.Replace("https://", "").Replace("http://", "");
        var socketUrl = $"{wsScheme}{jellyfinHost}/socket";
        return string.IsNullOrEmpty(queryString) || queryString == "?"
            ? socketUrl
            : JellyfinProxyService.NormalizeQueryCredentials(socketUrl + (queryString.StartsWith('?') ? queryString : "?" + queryString));
    }

    // Helper for building a masked query string for logging. Redacts sensitive keys.
    public static string BuildMaskedQuery(string? queryString)
    {
        if (string.IsNullOrEmpty(queryString)) return string.Empty;

        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(queryString);
        var parts = new List<string>();
        foreach (var kv in query)
        {
            var key = kv.Key;
            var value = kv.Value.ToString();
            if (string.Equals(key, "api_key", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "ApiKey", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "access_token", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "token", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "auth", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"{key}=<redacted>");
            }
            else
            {
                parts.Add($"{key}={value}");
            }
        }

        return parts.Count > 0 ? "?" + string.Join("&", parts) : string.Empty;
    }

    // A media server's messages are small; a library change that names thousands of songs stays well below this.
    internal const int MaximumMessageBytes = 16 * 1024 * 1024;

    internal async Task ProxyMessagesAsync(
        WebSocket source,
        WebSocket destination,
        string direction,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[1024 * 4]; // 4KB buffer
        var messageBuffer = new List<byte>();

        try
        {
            while (source.State == WebSocketState.Open && destination.State == WebSocketState.Open)
            {
                var result = await source.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogDebug("🔌 WEBSOCKET {Direction}: Close message received", direction);
                    await destination.CloseAsync(
                        result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                        result.CloseStatusDescription,
                        cancellationToken);
                    break;
                }

                if (messageBuffer.Count + result.Count > MaximumMessageBytes)
                {
                    _logger.LogWarning("WEBSOCKET {Direction}: Closed a connection whose message passed {Limit} bytes",
                        direction, MaximumMessageBytes);
                    await source.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too big", cancellationToken);
                    break;
                }

                // Accumulate message fragments
                messageBuffer.AddRange(buffer.Take(result.Count));

                // If this is the end of the message, forward it
                if (result.EndOfMessage)
                {
                    var messageBytes = messageBuffer.ToArray();

                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("WEBSOCKET {Direction}: {MessageType} message ({Size} bytes)",
                            direction, result.MessageType, messageBytes.Length);
                    }

                    // Forward the complete message
                    await destination.SendAsync(
                        new ArraySegment<byte>(messageBytes),
                        result.MessageType,
                        true,
                        cancellationToken);

                    messageBuffer.Clear();
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("⚠️ WEBSOCKET {Direction}: Operation cancelled", direction);
        }
        catch (WebSocketException wsEx) when (wsEx.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            _logger.LogDebug("⚠️ WEBSOCKET {Direction}: Connection closed prematurely", direction);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WEBSOCKET {Direction}: Error proxying messages (connection closed)", direction);
        }
    }
}
