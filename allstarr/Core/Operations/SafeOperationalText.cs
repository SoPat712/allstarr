using System.Text.RegularExpressions;

namespace allstarr.Core.Operations;

public static partial class SafeOperationalText
{
    /// <summary>
    /// Text with secrets taken out. In a log message template (<paramref name="template"/>) a placeholder such as
    /// "expired token: {DeviceId}" stays: it names a field whose value is redacted on its own.
    /// </summary>
    public static string? Sanitize(string? value, int maxLength = 1000, bool template = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sanitized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        sanitized = StreamTokenPattern().Replace(sanitized, "$1<redacted>");
        sanitized = UrlPattern().Replace(sanitized, match => SanitizeUrl(match.Value));
        sanitized = (template ? TemplateCredentialPattern() : CredentialPattern()).Replace(sanitized, "$1=<redacted>");
        return sanitized.Length <= maxLength ? sanitized : sanitized[..maxLength];
    }

    private static string SanitizeUrl(string value)
    {
        var hasRedactedQuery = value.EndsWith("?<redacted>", StringComparison.Ordinal);
        var parseValue = hasRedactedQuery
            ? value[..^"<redacted>".Length]
            : value;
        if (!Uri.TryCreate(parseValue, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return "<redacted-url>";
        }

        var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var query = uri.Query.TrimStart('?');
        if (query.Length == 0 && !hasRedactedQuery)
        {
            return $"{uri.Scheme}://{authority}{uri.AbsolutePath}";
        }

        return $"{uri.Scheme}://{authority}{uri.AbsolutePath}?<redacted>";
    }

    [GeneratedRegex("https?://(?:[^\\s,;\\\"'<>?#]|<redacted>)+(?:[?#](?:[^\\s\\\"'<>]|<redacted>)*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    // A song link and the release calendar's address work for whoever holds them. Any version prefix: links handed out
    // before the client API moved to /allstarr/v1 carry /allstarr/v2.
    [GeneratedRegex(@"(/allstarr/v\d+/(?:stream|calendar)/)[^\s/?#\""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamTokenPattern();

    [GeneratedRegex(
        @"\b(\w*(?:token|password|secret)|cookie|authorization|api[_-]?key|arl|code|state|nonce|code_verifier)\s*[=:]\s*(?:(?:Bearer|Basic)\s+)?[^\s,;]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialPattern();

    [GeneratedRegex(
        @"\b(\w*(?:token|password|secret)|cookie|authorization|api[_-]?key|arl|code|state|nonce|code_verifier)\s*[=:]\s*(?:(?:Bearer|Basic)\s+)?(?!\{[A-Za-z0-9_@]+(?::[^{}\s]*)?\}(?=[\s,;.)]|$))[^\s,;]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TemplateCredentialPattern();
}
