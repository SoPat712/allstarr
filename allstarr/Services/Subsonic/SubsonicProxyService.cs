using Microsoft.AspNetCore.Mvc;
using allstarr.Models.Settings;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using allstarr.Core.Protocols;

namespace allstarr.Services.Subsonic;

public class SubsonicProxyService
{
    // A media server that accepts a request but never answers would hold the app for HttpClient's own 100 seconds. This
    // still leaves a small server time to wake its disks or page through a large library.
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly SubsonicSettings _subsonicSettings;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ProtocolStreamingResponseAdapter _streamingResponseAdapter;
    private readonly SubsonicServerEnvelope? _serverEnvelope;
    private readonly TimeProvider _clock;
    internal SubsonicVerificationCache Verifications { get; }

    public HttpClient HttpClient => _httpClient;

    public SubsonicProxyService(
        IHttpClientFactory httpClientFactory,
        Microsoft.Extensions.Options.IOptions<SubsonicSettings> subsonicSettings,
        IHttpContextAccessor httpContextAccessor,
        ProtocolStreamingResponseAdapter? streamingResponseAdapter = null,
        SubsonicVerificationCache? verificationCache = null,
        SubsonicServerEnvelope? serverEnvelope = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _serverEnvelope = serverEnvelope;
        _httpClient = httpClientFactory.CreateClient("SubsonicBackend");
        _subsonicSettings = subsonicSettings.Value;
        _httpContextAccessor = httpContextAccessor;
        _streamingResponseAdapter = streamingResponseAdapter ?? new ProtocolStreamingResponseAdapter();
        Verifications = verificationCache ?? new SubsonicVerificationCache(TimeProvider.System);
    }

    public async Task<(byte[] Body, string? ContentType)> RelayAsync(
        string endpoint,
        Dictionary<string, string> parameters)
    {
        return await RelayAsync(endpoint, SubsonicRequestParameters.FromDictionary(parameters));
    }

    public async Task<(byte[] Body, string? ContentType)> RelayAsync(
        string endpoint,
        SubsonicRequestParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var response = await RelayRawAsync(endpoint, parameters, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Subsonic returned {(int)response.StatusCode}",
                inner: null,
                response.StatusCode);
        }

        return (response.Body, response.ContentType);
    }

    public async Task<SubsonicProxyResponse> RelayRawAsync(
        string endpoint,
        SubsonicRequestParameters parameters,
        CancellationToken cancellationToken = default,
        IHeaderDictionary? requestHeaders = null)
    {
        using var request = CreateRelayRequest(endpoint, parameters);
        // Every caller reads the body, and a HEAD answer has none: the sign-in check of an app's HEAD request would find
        // nothing to check.
        if (request.Method == HttpMethod.Head) request.Method = HttpMethod.Get;
        ForwardConditionalRequestHeaders(requestHeaders, request);
        // A change keeps the longer limit: the media server may still finish what the app would be told had failed.
        using var limit = new CancellationTokenSource(IsRead(endpoint) ? ReadTimeout : Timeout.InfiniteTimeSpan, _clock);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        using var response = await _httpClient.SendAsync(request, reading.Token);
        EvictFailedVerification(parameters, response.StatusCode, []);
        var body = await response.Content.ReadAsByteArrayAsync(reading.Token);
        EvictFailedVerification(parameters, response.StatusCode, body);
        if (response.IsSuccessStatusCode) _serverEnvelope?.Remember(body, response.Content.Headers.ContentType?.MediaType);

        var headers = response.Headers
            .Concat(response.Content.Headers)
            .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.SelectMany(header => header.Value).ToArray(),
                StringComparer.OrdinalIgnoreCase);

        return new SubsonicProxyResponse(
            body,
            response.Content.Headers.ContentType?.ToString(),
            response.StatusCode,
            headers);
    }

    public async Task<(byte[]? Body, string? ContentType, bool Success)> RelaySafeAsync(
        string endpoint,
        Dictionary<string, string> parameters)
    {
        return await RelaySafeAsync(endpoint, SubsonicRequestParameters.FromDictionary(parameters));
    }

    public async Task<(byte[]? Body, string? ContentType, bool Success)> RelaySafeAsync(
        string endpoint,
        SubsonicRequestParameters parameters,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await RelayAsync(endpoint, parameters, cancellationToken);
            return (result.Body, result.ContentType, true);
        }
        catch
        {
            return (null, null, false);
        }
    }

    public async Task<IActionResult> RelayStreamAsync(
        Dictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        return await RelayStreamAsync(
            SubsonicRequestParameters.FromDictionary(parameters),
            cancellationToken);
    }

    public async Task<IActionResult> RelayStreamAsync(
        SubsonicRequestParameters parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RelayMediaAsync("rest/stream", parameters, cancellationToken);
        }
        catch (Exception ex)
        {
            return ProtocolStreamingResponseAdapter.CreateTransportFailure(
                cancellationToken,
                ex,
                "Error streaming from Subsonic");
        }
    }

    /// <summary>
    /// Passes the media server's file on while it arrives, however large it is, or the Subsonic error it sent instead of
    /// one. A connection failure is thrown, so the caller can answer it in the format the app asked for.
    /// </summary>
    public async Task<IActionResult> RelayMediaAsync(
        string endpoint,
        SubsonicRequestParameters parameters,
        CancellationToken cancellationToken,
        IHeaderDictionary? requestHeaders = null)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext == null)
        {
            return new ObjectResult(new { error = "HTTP context not available" })
            {
                StatusCode = 500
            };
        }

        using var request = CreateRelayRequest(endpoint, parameters);
        ForwardConditionalRequestHeaders(requestHeaders, request);
        _streamingResponseAdapter.ForwardRangeRequestHeaders(httpContext.Request.Headers, request);

        var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        EvictFailedVerification(parameters, response.StatusCode, []);

        var contentType = response.Content.Headers.ContentType;
        if (contentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true ||
            contentType?.MediaType?.Contains("xml", StringComparison.OrdinalIgnoreCase) == true)
        {
            // Buffer protocol errors only; media responses retain their streaming behavior.
            byte[] body;
            try { body = await response.Content.ReadAsByteArrayAsync(cancellationToken); }
            catch { response.Dispose(); throw; }
            EvictFailedVerification(parameters, response.StatusCode, body);
            // Some servers send their Subsonic error with a failing status; the app needs the error, not only the status.
            if (!response.IsSuccessStatusCode && body.Length > 0)
            {
                response.Dispose();
                return new ContentResult
                {
                    Content = Encoding.UTF8.GetString(body),
                    ContentType = contentType.ToString(),
                    StatusCode = (int)response.StatusCode
                };
            }
        }
        return await _streamingResponseAdapter.CreateAsync(
            httpContext,
            response,
            cancellationToken,
            enableRangeProcessing: false);
    }

    private static bool IsRead(string endpoint) => SubsonicMusicEndpointPolicy.MethodName(endpoint) is { } method &&
        (method.StartsWith("get", StringComparison.OrdinalIgnoreCase) ||
         method.StartsWith("search", StringComparison.OrdinalIgnoreCase) ||
         method.StartsWith("find", StringComparison.OrdinalIgnoreCase) ||
         method.Equals("ping", StringComparison.OrdinalIgnoreCase) ||
         method.Equals("tokenInfo", StringComparison.OrdinalIgnoreCase));

    private void EvictFailedVerification(SubsonicRequestParameters parameters, HttpStatusCode status, byte[] body)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            SubsonicVerificationCache.IsAuthenticationFailure(body))
            Verifications.Evict(parameters);
    }

    private HttpRequestMessage CreateRelayRequest(
        string endpoint,
        SubsonicRequestParameters parameters)
    {
        var query = SubsonicRequestParameters.EncodePairs(parameters.QueryParameters);
        var backendUrl = _subsonicSettings.Url ??
                         throw new InvalidOperationException("Subsonic backend URL is not configured");
        var url = $"{backendUrl.TrimEnd('/')}/{endpoint.TrimStart('/')}";
        if (!string.IsNullOrEmpty(query))
        {
            url = $"{url}?{query}";
        }

        var method = new HttpMethod(parameters.Method);
        var request = new HttpRequestMessage(method, url);
        // Navidrome puts the address it was asked at into the picture links of its answers, and an app may not reach that one.
        // What a reverse proxy says of that address only ends up in the links of this answer, so it needs no trust.
        if (_httpContextAccessor.HttpContext?.Request is { Host.HasValue: true } app)
        {
            string Asked(string header, string otherwise) =>
                app.Headers[header].ToString().Split(',')[0].Trim() is { Length: > 0 } said ? said : otherwise;
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", Asked("X-Forwarded-Host", app.Host.Value));
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", Asked("X-Forwarded-Proto", app.Scheme));
        }
        if (method != HttpMethod.Get &&
            method != HttpMethod.Head &&
            parameters.RawBody != null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(parameters.RawBody));
            request.Content.Headers.ContentType = string.IsNullOrWhiteSpace(parameters.ContentType)
                ? new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" }
                : MediaTypeHeaderValue.Parse(parameters.ContentType);
        }

        return request;
    }

    private static void ForwardConditionalRequestHeaders(
        IHeaderDictionary? incoming,
        HttpRequestMessage request)
    {
        if (incoming == null)
        {
            return;
        }

        foreach (var name in new[]
                 {
                     "Accept",
                     "Accept-Language",
                     "If-Match",
                     "If-None-Match",
                     "If-Modified-Since",
                     "If-Unmodified-Since"
                 })
        {
            if (incoming.TryGetValue(name, out var values))
            {
                request.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
        }
    }
}

public sealed record SubsonicProxyResponse(
    byte[] Body,
    string? ContentType,
    HttpStatusCode StatusCode,
    IReadOnlyDictionary<string, string[]> Headers)
{
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and <= 299;
}
