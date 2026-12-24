using System.Diagnostics.CodeAnalysis;

namespace allstarr.Core.Identity;

public static class AuthHeaderHelper
{
    // Jellyfin accepts its token on either header name; the MediaBrowser one is the current spelling.
    private static readonly string[] TokenHeaderNames = ["X-Emby-Token", "X-MediaBrowser-Token"];

    public static bool HasAuthentication([NotNullWhen(true)] IHeaderDictionary? headers) =>
        headers != null &&
        (headers.ContainsKey("X-Emby-Authorization") ||
         TokenHeaderNames.Any(headers.ContainsKey) ||
         headers.ContainsKey("Authorization"));

    public static bool ForwardAuthHeaders(IHeaderDictionary? sourceHeaders, HttpRequestMessage targetRequest)
    {
        var authorization = BuildForwardedAuthorization(sourceHeaders ?? new HeaderDictionary());
        return authorization is not null &&
               targetRequest.Headers.TryAddWithoutValidation("Authorization", authorization);
    }

    public static string? BuildForwardedAuthorization(
        IHeaderDictionary sourceHeaders,
        string? fallbackDeviceId = null,
        string? client = null,
        string? device = null,
        string? version = null)
    {
        if (FirstValue(sourceHeaders, "Authorization") is { } authorization)
        {
            return WithHeaderToken(NormalizeScheme(authorization), sourceHeaders);
        }

        if (FirstValue(sourceHeaders, "X-Emby-Authorization") is { } legacyAuthorization)
        {
            return WithHeaderToken(NormalizeScheme(legacyAuthorization), sourceHeaders);
        }

        return HeaderToken(sourceHeaders) is { } token
            ? CreateAuthHeader(
                token,
                string.IsNullOrWhiteSpace(client) ? "Allstarr" : client,
                string.IsNullOrWhiteSpace(device) ? "Proxy" : device,
                string.IsNullOrWhiteSpace(fallbackDeviceId) ? "allstarr-proxy" : fallbackDeviceId,
                string.IsNullOrWhiteSpace(version) ? AppVersion.Version : version)
            : null;
    }

    // Some apps describe themselves in Authorization and send the token in its own header. Older Jellyfin reads the two
    // together; Jellyfin 12 reads only Authorization, so the token joins it there.
    private static string WithHeaderToken(string authorization, IHeaderDictionary headers) =>
        authorization.StartsWith("MediaBrowser ", StringComparison.OrdinalIgnoreCase) &&
        ExtractTokenFromAuthorizationValue(authorization) is null &&
        HeaderToken(headers) is { } token && token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
            ? $"{authorization.TrimEnd().TrimEnd(',')}, Token=\"{token}\""
            : authorization;

    /// <summary>
    /// Jellyfin 12 turns legacy authorization off by default, which refuses the old "Emby" scheme; the parameters
    /// are the same, so only the scheme name changes. The media server reads no Bearer token either, which apps of the
    /// client API send to every route, so that token is sent in the media server's own form.
    /// </summary>
    public static string NormalizeScheme(string authorization)
    {
        var trimmed = authorization.TrimStart();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = trimmed["Bearer ".Length..].Trim();
            return token.Length is > 0 and <= 512 && token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
                ? $"MediaBrowser Token=\"{token}\"" : authorization;
        }
        return trimmed.StartsWith("Emby ", StringComparison.OrdinalIgnoreCase)
            ? "MediaBrowser " + trimmed["Emby ".Length..].TrimStart()
            : authorization;
    }

    /// <summary>The token a client sent on its own in a token header, if any.</summary>
    public static string? HeaderToken(IHeaderDictionary headers) =>
        TokenHeaderNames.Select(name => FirstValue(headers, name)).FirstOrDefault(value => value is not null);

    public static string? ExtractDeviceId(IHeaderDictionary headers) =>
        MediaBrowserAuthorization(headers) is { } value ? ExtractDeviceIdFromAuthString(value) : null;

    /// <summary>
    /// Players that fetch audio by URL (Feishin's player, mpv) send only a query credential, and apps of the client API
    /// only a Bearer token, so a device ID falls back to the query's deviceId and then to a hash of the access token,
    /// keeping the opening and later range requests of one playback, and the app's later reads of it, on the same
    /// identity without exposing the token.
    /// </summary>
    public static string? ExtractDeviceId(HttpRequest request)
    {
        if (ExtractDeviceId(request.Headers) is { Length: > 0 } header) return header;
        foreach (var name in new[] { "deviceId", "DeviceId" })
            if (request.Query.TryGetValue(name, out var values) && values.FirstOrDefault() is { Length: > 0 and <= 200 } device)
                return device;
        foreach (var name in new[] { "api_key", "access_token", "ApiKey" })
            if (request.Query.TryGetValue(name, out var values) && values.FirstOrDefault() is { Length: > 0 } token)
                return TokenDevice(token);
        return ExtractToken(request.Headers) is { Length: > 0 } headerToken ? TokenDevice(headerToken) : null;
    }

    private static string TokenDevice(string token) => "token-" + Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..24];

    public static string? ExtractUserId(IHeaderDictionary headers)
    {
        foreach (var name in new[] { "X-Emby-Authorization", "Authorization" })
        {
            if (!headers.TryGetValue(name, out var values)) continue;
            foreach (var value in values)
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    value ?? string.Empty,
                    @"(?:^|[,\s])UserId\s*=\s*""([^""]+)""",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success) return match.Groups[1].Value;
            }
        }

        return null;
    }

    private static string? ExtractDeviceIdFromAuthString(string authValue)
    {
        var deviceIdMatch = System.Text.RegularExpressions.Regex.Match(
            authValue,
            @"DeviceId=""([^""]+)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (deviceIdMatch.Success)
        {
            return deviceIdMatch.Groups[1].Value;
        }

        return null;
    }

    public static string? ExtractClientName(IHeaderDictionary headers) =>
        MediaBrowserAuthorization(headers) is { } value ? ExtractClientNameFromAuthString(value) : null;

    public static string? ExtractToken(IHeaderDictionary headers)
    {
        if (HeaderToken(headers) is { } directToken)
        {
            return directToken;
        }

        foreach (var name in new[] { "X-Emby-Authorization", "Authorization" })
        {
            if (!headers.TryGetValue(name, out var values))
            {
                continue;
            }

            foreach (var value in values)
            {
                if (ExtractTokenFromAuthorizationValue(value) is { Length: > 0 } token)
                {
                    return token;
                }
            }
        }

        return null;
    }

    private static string? ExtractTokenFromAuthorizationValue(string? value)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            value ?? string.Empty,
            @"(?:^|[,\s])Token\s*=\s*""([^""]+)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        return value?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
            ? value["Bearer ".Length..].Trim()
            : null;
    }

    private static string? ExtractClientNameFromAuthString(string authValue)
    {
        var clientMatch = System.Text.RegularExpressions.Regex.Match(
            authValue,
            @"Client=""([^""]+)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (clientMatch.Success)
        {
            return clientMatch.Groups[1].Value;
        }

        return null;
    }

    public static string CreateAuthHeader(string token, string? client = null, string? device = null, string? deviceId = null, string? version = null)
    {
        var parts = new List<string>();

        if (!string.IsNullOrEmpty(client))
            parts.Add($"Client=\"{client}\"");

        if (!string.IsNullOrEmpty(device))
            parts.Add($"Device=\"{device}\"");

        if (!string.IsNullOrEmpty(deviceId))
            parts.Add($"DeviceId=\"{deviceId}\"");

        if (!string.IsNullOrEmpty(version))
            parts.Add($"Version=\"{version}\"");

        parts.Add($"Token=\"{token}\"");

        return $"MediaBrowser {string.Join(", ", parts)}";
    }

    private static string? MediaBrowserAuthorization(IHeaderDictionary headers)
    {
        if (FirstValue(headers, "Authorization") is { } authorization &&
            (authorization.Contains("MediaBrowser", StringComparison.OrdinalIgnoreCase) ||
             authorization.TrimStart().StartsWith("Emby ", StringComparison.OrdinalIgnoreCase)))
        {
            return authorization;
        }

        return FirstValue(headers, "X-Emby-Authorization");
    }

    private static string? FirstValue(IHeaderDictionary headers, string name) =>
        headers.TryGetValue(name, out var values)
            ? values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            : null;
}
