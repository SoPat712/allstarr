using System.Text.Json.Serialization;

namespace allstarr.Core.AudioMuse;

/// <summary>
/// What an AudioMuse-AI account stores: the server address, an optional token and an optional music server name.
/// The provider status checks read it in every build; the account-bound capability adapter uses it only in the
/// development profile.
/// </summary>
internal sealed record AudioMuseCredential
{
    internal const string HttpClientName = "AudioMuseAccountBound";

    [JsonPropertyName("baseUrl")]
    public string? BaseUrl { get; init; }

    [JsonPropertyName("apiToken")]
    public string? ApiToken { get; init; }

    [JsonPropertyName("server")]
    public string? Server { get; init; }

    [JsonIgnore]
    public Uri? BaseUri => TryBaseUri(BaseUrl, out var uri) ? uri : null;

    public static bool TryBaseUri(string? value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Query) ||
            !string.IsNullOrEmpty(parsed.Fragment))
            return false;
        uri = new Uri(parsed.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    public static bool IsAllowed(Uri uri, Uri? origin) => origin != null &&
        string.Equals(uri.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == origin.Port &&
        uri.AbsolutePath.StartsWith(origin.AbsolutePath, StringComparison.Ordinal);
}
