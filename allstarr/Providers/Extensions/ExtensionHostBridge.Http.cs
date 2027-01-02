using allstarr.Core.Operations;
using System.Globalization;
using System.Net;
using System.Text;

namespace allstarr.Providers.Extensions;

public partial class ExtensionHostBridge
{
    private const int HttpFailureThreshold = 2;
    private static readonly TimeSpan HttpFailureWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HttpInitialCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HttpMaximumCooldown = TimeSpan.FromHours(1);
    // A route that fails again this soon after a pause ended has not recovered, so its next pause is longer.
    private static readonly TimeSpan HttpPauseMemory = TimeSpan.FromMinutes(5);
    // A 429 that names no wait of its own pauses this long, and twice as long each time the next question is refused too.
    private static readonly TimeSpan HttpRateLimitFallback = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HttpLongestRateLimitFallback = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, ExtensionHttpFailureState> _httpFailureStates =
        new(StringComparer.Ordinal);
    private readonly object _httpFailureLock = new();

    public object HttpGet(string url, object? headers) => HttpCall("GET", url, null, headers);

    public object HttpPost(string url, string? body, object? headers) => HttpCall("POST", url, body, headers);

    public object HttpPut(string url, string? body, object? headers) => HttpCall("PUT", url, body, headers);

    public object HttpPatch(string url, string? body, object? headers) => HttpCall("PATCH", url, body, headers);

    public object HttpDelete(string url, object? headers) => HttpCall("DELETE", url, null, headers);

    public object HttpRequest(string method, string url, string? body, object? headers) =>
        HttpCall(method, url, body, headers);

    public bool ClearCookies()
    {
        State.ClearCookies();
        return true;
    }

    internal void ClearEveryCookie()
    {
        lock (_accountStates)
            foreach (var state in _accountStates.Values.Append(_packageState)) state.ClearCookies();
    }

    private void AddCookies(HttpRequestMessage request)
    {
        var cookies = State.Cookies.GetCookieHeader(request.RequestUri!);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
    }

    private void StoreCookies(Uri uri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies)) return;
        var kept = State.Cookies;
        foreach (var cookie in cookies.Take(300))
        {
            try { kept.SetCookies(uri, cookie); }
            catch (CookieException) { }
        }
    }

    /// <summary>
    /// Opens an extension's stream link for playback. Like every other request an extension makes, each hop must stay
    /// on an approved public HTTPS origin, so a link can't lead the server to another host or into the local network.
    /// </summary>
    internal async Task<HttpResponseMessage> OpenStreamAsync(HttpRequestMessage original, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
        var method = original.Method;
        var current = original.RequestUri!;
        for (var hop = 0; ; hop++)
        {
            if (current.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(current) ||
                !OutboundRequestGuard.TryCreateSafeHttpUri(current.AbsoluteUri, out _, out _))
                throw new HttpRequestException("Extension stream redirect left its approved origin.");
            using var request = new HttpRequestMessage(method, current);
            if (original.Headers.Range != null) request.Headers.Range = original.Headers.Range;
            if (original.Headers.IfRange != null) request.Headers.IfRange = original.Headers.IfRange;
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                return response;
            response.Dispose();
            if (hop >= 5) throw new HttpRequestException("Too many extension stream redirects.");
            if ((int)response.StatusCode == 303 && method != HttpMethod.Head) method = HttpMethod.Get;
            current = new Uri(current, location);
        }
    }

    internal async Task<ExtensionBoundedHttpPayload> FetchBytesAsync(
        Uri uri,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (maximumBytes is < 1 or > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (uri.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(uri))
            throw new UnauthorizedAccessException("Extension artwork origin is not approved.");

        using var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
        client.Timeout = TimeSpan.FromSeconds(15);
        // Each hop is checked before it is requested: an approved origin must not lead the request anywhere else.
        var current = uri;
        HttpResponseMessage? redirected = null;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            redirected = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)redirected.StatusCode is not (301 or 302 or 303 or 307 or 308) || redirected.Headers.Location is not { } location)
                break;
            redirected.Dispose();
            var next = new Uri(current, location);
            if (hop >= 5 || next.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(next) ||
                !OutboundRequestGuard.TryCreateSafeHttpUri(next.AbsoluteUri, out _, out _))
                throw new UnauthorizedAccessException("Extension artwork redirect left its approved origin.");
            current = next;
        }
        using var response = redirected;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Extension artwork request failed.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("Extension artwork exceeds the size limit.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream(Math.Min(maximumBytes, 256 * 1024));
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (destination.Length + read > maximumBytes)
                throw new InvalidDataException("Extension artwork exceeds the size limit.");
            destination.Write(buffer, 0, read);
        }
        return new(
            destination.ToArray(),
            response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant());
    }

    /// <summary>
    /// What a script gets back from a request, under the names scripts read. Few of them read the body as base64, so that
    /// copy of a response of up to 4 MiB is only made for a script that asks for it.
    /// </summary>
    private sealed class HttpAnswer(byte[] bytes)
    {
        private string? _base64;
#pragma warning disable IDE1006 // Scripts read these names.
        public bool ok { get; init; }
        public int status { get; init; }
        public int statusCode => status;
        public string statusText { get; init; } = "";
        public string url { get; init; } = "";
        public string body { get; init; } = "";
        public string bodyBase64 => _base64 ??= Convert.ToBase64String(bytes);
        public Dictionary<string, object> headers { get; init; } = [];
#pragma warning restore IDE1006
    }

    private object HttpCall(string method, string url, string? body, object? headersObj)
    {
        var request = $"{method.Trim().ToUpperInvariant()} {url}";
        try
        {
            if (!OutboundRequestGuard.TryCreateSafeHttpUri(url, out var safeUri, out _) ||
                safeUri!.Scheme != Uri.UriSchemeHttps ||
                !IsNetworkAllowed(safeUri))
                throw new UnauthorizedAccessException("Extension network origin is not approved.");
            var normalizedMethod = method.Trim().ToUpperInvariant();
            var routeKey = $"{normalizedMethod} {safeUri.GetLeftPart(UriPartial.Authority)}{safeUri.AbsolutePath}";
            // A rate limit covers the whole service, so every path on the host waits for it.
            var rateLimitKey = $"429 {safeUri.GetLeftPart(UriPartial.Authority)}";
            if (TryGetHttpCooldown(rateLimitKey, out var rateLimitSeconds, out _))
            {
                ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
                ExtensionInvocationBudget.Current?.RecordRefusal(TimeSpan.FromSeconds(rateLimitSeconds));
                _lastSyntheticRateLimitResponseAt = DateTimeOffset.UtcNow;
                var seconds = rateLimitSeconds.ToString(CultureInfo.InvariantCulture);
                return new
                {
                    ok = false,
                    status = 429,
                    statusCode = 429,
                    statusText = "Too Many Requests",
                    url = safeUri.AbsoluteUri,
                    body = "",
                    bodyBase64 = "",
                    headers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["retry-after"] = seconds },
                    error = "provider_rate_limited",
                    retryAfterSeconds = rateLimitSeconds,
                    upstreamStatusCode = 429
                };
            }
            if (TryGetHttpCooldown(routeKey, out var retryAfterSeconds, out var lastStatusCode))
            {
                ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
                _lastSyntheticCooldownResponseAt = DateTimeOffset.UtcNow;
                return new
                {
                    ok = false,
                    status = 503,
                    statusCode = 503,
                    statusText = "Temporarily unavailable",
                    url = safeUri.AbsoluteUri,
                    body = "",
                    bodyBase64 = "",
                    headers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                    error = "provider_temporarily_unavailable",
                    retryAfterSeconds,
                    upstreamStatusCode = lastStatusCode
                };
            }

            using var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
            client.Timeout = _networkRequestTimeout ?? TimeSpan.FromSeconds(15);

            using var response = SendHttpRequest(client, normalizedMethod, safeUri, body, headersObj);
            if (response.RequestMessage?.RequestUri is { } finalUri &&
                !IsNetworkAllowed(finalUri))
                throw new UnauthorizedAccessException("Extension redirect left its approved origin.");
            RecordHttpOutcome(response, request, routeKey, rateLimitKey, normalizedMethod, safeUri);
            var bytes = ReadBody(response);
            var charset = response.Content.Headers.ContentType?.CharSet;
            Encoding bodyEncoding;
            try { bodyEncoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
            catch { bodyEncoding = Encoding.UTF8; }
            var bodyText = bodyEncoding.GetString(bytes);

            var respHeaders = response.Headers.Concat(response.Content.Headers)
                .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key.ToLowerInvariant(), group =>
                {
                    var values = group.SelectMany(item => item.Value).ToArray();
                    return values.Length == 1 ? (object)values[0] : values;
                }, StringComparer.OrdinalIgnoreCase);

            return new HttpAnswer(bytes)
            {
                ok = response.IsSuccessStatusCode,
                status = (int)response.StatusCode,
                statusText = response.ReasonPhrase ?? string.Empty,
                url = response.RequestMessage?.RequestUri?.AbsoluteUri ?? safeUri.AbsoluteUri,
                body = bodyText,
                headers = respHeaders
            };
        }
        catch (Exception ex)
        {
            ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
            LogHttpFailure(method, url, ex);
            return new
            {
                ok = false,
                status = 0,
                statusCode = 0,
                body = "",
                error = ex is UnauthorizedAccessException ? "permission_denied" : "extension_request_failed"
            };
        }
    }

    private void RecordHttpOutcome(HttpResponseMessage response, string request, string routeKey, string rateLimitKey, string method, Uri uri)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests) ExtensionInvocationBudget.Current?.RecordAnswer();
        if (response.IsSuccessStatusCode)
        {
            RecordHttpSuccess(routeKey);
            RecordHttpAccepted(rateLimitKey);
            ExtensionInvocationBudget.Current?.RecordFetch(request);
        }
        else
        {
            ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = RecordHttpRateLimit(rateLimitKey, method, uri, HttpRetryAfter(response));
                ExtensionInvocationBudget.Current?.RecordRefusal(wait);
            }
            else if (ShouldCoolDown(response.StatusCode))
                RecordHttpFailure(routeKey, method, uri, (int)response.StatusCode,
                    response.StatusCode == HttpStatusCode.ServiceUnavailable ? HttpRetryAfter(response) : null);
        }
    }

    private static byte[] ReadBody(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentLength > 4 * 1024 * 1024)
            throw new InvalidOperationException("Extension response exceeds 4 MiB.");
        using var responseStream = response.Content.ReadAsStream();
        using var output = new MemoryStream((int)(response.Content.Headers.ContentLength ?? 0));
        var buffer = new byte[64 * 1024];
        int bytesRead;
        while ((bytesRead = responseStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + bytesRead > 4 * 1024 * 1024)
                throw new InvalidOperationException("Extension response exceeds 4 MiB.");
            output.Write(buffer, 0, bytesRead);
        }
        return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
    }

    private void LogHttpFailure(string method, string url, Exception exception)
    {
        // A listener who moved on, or another source that was quicker, says nothing about this service.
        if (exception is OperationCanceledException && ExtensionInvocationBudget.Current?.StoppedByCaller == true) return;
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.IdnHost : "unknown";
        var reason = exception switch
        {
            UnauthorizedAccessException => "Network permission refused.",
            FormatException => "Invalid request format.",
            ArgumentException => "Invalid request argument.",
            OperationCanceledException => "Request timed out.",
            HttpRequestException => "HTTP transport failed.",
            _ => "Request preparation or response processing failed."
        };
        var normalizedMethod = method.Trim().ToUpperInvariant();
        if (normalizedMethod.Length > 16 || !normalizedMethod.All(char.IsAsciiLetter)) normalizedMethod = "unknown";
        var now = DateTimeOffset.UtcNow;
        if (now - _failuresSince >= TimeSpan.FromMinutes(1)) (_failuresSince, _failuresLogged) = (now, 0);
        if (++_failuresLogged > MaximumFailuresPerMinute) return;
        if (ExtensionInvocationBudget.Current?.IsHealthProbe != true)
            _logger.LogWarning(
                "Extension fetch failed for {ExtensionId}: {Method} {Host}: {Reason}",
                _extensionId, normalizedMethod, host, reason);
        _permissions.LogSink?.Invoke("warn", $"Extension fetch failed for {_extensionId}: {normalizedMethod} {host}: {reason}");
    }

    // Behaviour matches SpotiFLAC-Module-Version (MIT).
    private HttpResponseMessage SendHttpRequest(HttpClient client, string method, Uri uri, string? body, object? headers,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken? cancellationToken = null,
        System.Net.Http.Headers.RangeHeaderValue? range = null, System.Net.Http.Headers.EntityTagHeaderValue? entityTag = null)
    {
        for (var redirects = 0; ; redirects++)
        {
            if (!OutboundRequestGuard.TryCreateSafeHttpUri(uri.AbsoluteUri, out _, out _) ||
                uri.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(uri))
                throw new UnauthorizedAccessException("Extension redirect origin is not approved.");
            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (body != null)
                request.Content = new StringContent(ResolveSecretMarkers(body), Encoding.UTF8, "application/json");
            AddHeaders(request, headers);
            if (range != null) request.Headers.Range = range;
            if (entityTag != null) request.Headers.IfRange = new System.Net.Http.Headers.RangeConditionHeaderValue(entityTag);
            AddCookies(request);
            if (!request.Headers.Contains("User-Agent"))
                request.Headers.TryAddWithoutValidation("User-Agent", "Spotiflac-Extension/1.0");
            var response = client.SendAsync(request, completion,
                cancellationToken ?? ExtensionInvocationBudget.Current?.Token ?? CancellationToken.None).GetAwaiter().GetResult();
            StoreCookies(uri, response);
            if (response.Headers.Location is not { } location ||
                (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (redirects >= 5) throw new HttpRequestException("Too many redirects.");
                var next = new Uri(uri, location);
                if (!next.GetLeftPart(UriPartial.Authority).Equals(uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                {
                    headers = null;
                    if (body != null) throw new UnauthorizedAccessException("Extension request body cannot be redirected to another origin.");
                }
                if ((int)response.StatusCode is not (307 or 308) && method != "HEAD")
                {
                    method = "GET";
                    body = null;
                }
                uri = next;
            }
        }
    }

    private bool TryGetHttpCooldown(
        string routeKey,
        out int retryAfterSeconds,
        out int lastStatusCode)
    {
        lock (_httpFailureLock)
        {
            if (_httpFailureStates.TryGetValue(routeKey, out var state) &&
                state.BlockedUntil > _clock.GetUtcNow())
            {
                retryAfterSeconds = Math.Max(
                    1,
                    (int)Math.Ceiling((state.BlockedUntil - _clock.GetUtcNow()).TotalSeconds));
                lastStatusCode = state.LastStatusCode;
                return true;
            }
        }

        retryAfterSeconds = 0;
        lastStatusCode = 0;
        return false;
    }

    private void RecordHttpSuccess(string routeKey)
    {
        ExtensionHttpFailureState? recovered = null;
        lock (_httpFailureLock)
        {
            if (_httpFailureStates.Remove(routeKey, out var state) &&
                state.ConsecutiveFailures >= HttpFailureThreshold)
                recovered = state;
        }

        if (recovered != null && ExtensionInvocationBudget.Current?.IsHealthProbe != true)
        {
            _logger.LogInformation(
                "Extension provider route recovered {EventCode} for {ExtensionId} after HTTP {StatusCode}",
                "extension.http.recovered",
                _extensionId,
                recovered.LastStatusCode);
        }
    }

    private void RecordHttpFailure(
        string routeKey,
        string method,
        Uri uri,
        int statusCode,
        TimeSpan? statedWait)
    {
        var now = _clock.GetUtcNow();
        TimeSpan? openedCooldown = null;
        lock (_httpFailureLock)
        {
            _httpFailureStates.TryGetValue(routeKey, out var previous);
            // Requests that were already on their way when the pause began say nothing new about the service.
            if (previous?.BlockedUntil > now) return;
            var sameOutage = previous != null && (now - previous.LastFailureAt <= HttpFailureWindow ||
                now - previous.BlockedUntil <= HttpPauseMemory);
            var failures = sameOutage ? previous!.ConsecutiveFailures + 1 : 1;
            var blockedUntil = DateTimeOffset.MinValue;
            if (failures >= HttpFailureThreshold)
            {
                var multiplier = 1 << Math.Min(failures - HttpFailureThreshold, 4);
                var cooldown = TimeSpan.FromTicks(Math.Min(
                    HttpMaximumCooldown.Ticks,
                    HttpInitialCooldown.Ticks * multiplier));
                openedCooldown = cooldown;
            }
            // A service that says when it will be back is not asked before then, from its first refusal on.
            if (statedWait is { } wait && (openedCooldown is not { } own || wait > own)) openedCooldown = wait;
            if (openedCooldown is { } pause) blockedUntil = now + pause;

            _httpFailureStates[routeKey] = new ExtensionHttpFailureState(
                failures,
                now,
                blockedUntil,
                statusCode);
        }

        if (openedCooldown is { } duration && ExtensionInvocationBudget.Current?.IsHealthProbe != true)
        {
            _logger.LogWarning(
                "Extension provider route paused {EventCode} for {ExtensionId}: {Method} {Host}{Path} returned HTTP {StatusCode}; retrying after {RetryAfterSeconds}s",
                "extension.http.cooldown",
                _extensionId,
                method,
                uri.Host,
                uri.AbsolutePath,
                statusCode,
                (int)duration.TotalSeconds);
        }
    }

    // An answer that was already on its way when a pause began doesn't end it.
    private void RecordHttpAccepted(string rateLimitKey)
    {
        lock (_httpFailureLock)
            if (_httpFailureStates.TryGetValue(rateLimitKey, out var state) && state.BlockedUntil <= _clock.GetUtcNow())
                _httpFailureStates.Remove(rateLimitKey);
    }

    // A 429 is the service asking for a pause. Honouring it straight away keeps an extension's own retries from reaching
    // the service again, and it never grows into the long failure cooldown.
    private TimeSpan RecordHttpRateLimit(string rateLimitKey, string method, Uri uri, TimeSpan? statedWait)
    {
        var now = _clock.GetUtcNow();
        bool opened;
        TimeSpan wait;
        lock (_httpFailureLock)
        {
            _httpFailureStates.TryGetValue(rateLimitKey, out var previous);
            opened = previous == null || previous.BlockedUntil <= now;
            var refusals = previous == null || now - previous.BlockedUntil > HttpPauseMemory ? 1
                : opened ? previous.ConsecutiveFailures + 1 : previous.ConsecutiveFailures;
            wait = statedWait ?? TimeSpan.FromTicks(Math.Min(HttpLongestRateLimitFallback.Ticks,
                HttpRateLimitFallback.Ticks << Math.Min(refusals - 1, 4)));
            var blockedUntil = now + wait;
            if (previous != null && previous.BlockedUntil > blockedUntil) blockedUntil = previous.BlockedUntil;
            _httpFailureStates[rateLimitKey] = new ExtensionHttpFailureState(refusals, now, blockedUntil,
                (int)HttpStatusCode.TooManyRequests);
        }

        if (opened && ExtensionInvocationBudget.Current?.IsHealthProbe != true)
        {
            // A service asking for a pause is expected and honoured, so it is no warning.
            _logger.LogInformation(
                "Extension provider route paused {EventCode} for {ExtensionId}: {Method} {Host}{Path} returned HTTP {StatusCode}; retrying after {RetryAfterSeconds}s",
                "extension.http.rate_limited",
                _extensionId,
                method,
                uri.Host,
                uri.AbsolutePath,
                (int)HttpStatusCode.TooManyRequests,
                (int)Math.Ceiling(wait.TotalSeconds));
        }
        return wait;
    }

    private TimeSpan? HttpRetryAfter(HttpResponseMessage response) =>
        RetryAfterHeader.Read(response, _clock.GetUtcNow(), HttpMaximumCooldown) is { } wait && wait > TimeSpan.Zero ? wait : null;

    // A 400 is about the one request that was sent, so it must not take the route away from the next song.
    private static bool ShouldCoolDown(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden ||
        (int)statusCode >= 500;

    private sealed record ExtensionHttpFailureState(
        int ConsecutiveFailures,
        DateTimeOffset LastFailureAt,
        DateTimeOffset BlockedUntil,
        int LastStatusCode);

    private void AddHeaders(HttpRequestMessage request, object? headersObj)
    {
        var headers = headersObj switch
        {
            Jint.Native.Object.ObjectInstance obj => obj.GetOwnProperties()
                .Select(prop => new KeyValuePair<string, string>(
                    prop.Key.ToString(), obj.Get(prop.Key).ToString())),
            IDictionary<string, object?> values => values.Select(item =>
                new KeyValuePair<string, string>(item.Key, item.Value?.ToString() ?? string.Empty)),
            IDictionary<string, string> values => values,
            _ => []
        };
        foreach (var header in headers)
        {
            var headerKey = header.Key;
            var headerVal = ResolveSecretMarkers(header.Value);
            if (string.IsNullOrEmpty(headerVal) || headerKey.Contains('\r') || headerKey.Contains('\n') ||
                headerVal.Contains('\r') || headerVal.Contains('\n') ||
                headerKey.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                headerKey.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (headerKey.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && request.Content != null)
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(headerVal);
            else
                request.Headers.TryAddWithoutValidation(headerKey, headerVal);
        }
    }

    /// <summary>The <c>chunked</c> option: true for ranges of 1 MB, or their size in bytes.</summary>
    private static long? RangeSize(object? options) => Option(options, "chunked") switch
    {
        true => 1 << 20,
        double size when size > 0 => (long)Math.Clamp(size, 64 << 10, 64 << 20),
        _ => null
    };

    /// <summary>One entry of an options object, which the script engine hands over as a dictionary.</summary>
    private static object? Option(object? options, string name) =>
        options is IDictionary<string, object?> values && values.TryGetValue(name, out var value) ? value : null;

    internal bool IsNetworkAllowed(Uri uri)
    {
        var origin = uri.GetLeftPart(UriPartial.Authority) + "/";
        if (_permissions.NetworkOrigins.Contains(origin)) return true;
        foreach (var permission in _permissions.NetworkOrigins)
        {
            if (!permission.StartsWith("https://*.", StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = permission["https://*".Length..].TrimEnd('/');
            if (uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                uri.Host.Length > suffix.Length) return true;
        }
        return false;
    }

    private string ResolveSecretMarkers(string value)
    {
        foreach (var key in _permissions.SecretKeys)
        {
            var marker = $"{{{{allstarr-secret:{key}}}}}";
            if (!value.Contains(marker, StringComparison.Ordinal)) continue;
            var secret = _permissions.SecretResolver?.Invoke(key) ??
                         throw new UnauthorizedAccessException("Extension account secret is unavailable.");
            value = value.Replace(marker, secret, StringComparison.Ordinal);
        }
        return value;
    }
}
