using System.Text;
using System.Text.Json;

namespace allstarr.Providers.Extensions;

public sealed class ExtensionSessionVerificationClient(IHttpClientFactory clients, IConfiguration configuration)
{
    public const string HttpClientName = "ExtensionSessionVerification";
    private readonly Uri? _endpoint = Endpoint(configuration["Extensions:SessionVerification:BaseUrl"]);
    public bool Enabled => _endpoint != null;

    internal static bool Supports(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("api.zarz.moe", StringComparison.OrdinalIgnoreCase) &&
        uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);

    internal async Task<string> VerifyAsync(ExtensionSessionChallenge challenge, CancellationToken cancellationToken)
    {
        if (_endpoint == null || !Supports(challenge.VerificationUrl))
            throw new InvalidOperationException("Automatic verification is not configured for this service.");
        var body = await PostAsync(challenge.VerificationUrl, cancellationToken);
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("callback_url", out var callback) || callback.ValueKind != JsonValueKind.String ||
            callback.GetString() is not { Length: > 0 and <= 8192 } value)
            throw new InvalidDataException("Verification did not return a callback.");
        return value;
    }

    /// <summary>
    /// Has the helper pass Monochrome's own Turnstile page and return the playback session Monochrome issued for it.
    /// Monochrome needs no account, so the request carries nothing but the fixed challenge address.
    /// </summary>
    internal async Task<(string Session, DateTimeOffset ExpiresAt)> VerifyMonochromeAsync(CancellationToken cancellationToken)
    {
        if (_endpoint == null) throw new InvalidOperationException("Automatic verification is not configured for this service.");
        var body = await PostAsync(MonochromeChallengeUrl, cancellationToken);
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.String ||
            session.GetString() is not { Length: >= 16 and <= 4096 } value || !value.All(IsSessionCharacter) ||
            !document.RootElement.TryGetProperty("expires", out var expires) || expires.ValueKind != JsonValueKind.Number ||
            !expires.TryGetInt64(out var seconds) ||
            seconds is < 0 or > 253402300799)
            throw new InvalidDataException("Verification did not return a session.");
        return (value, DateTimeOffset.FromUnixTimeSeconds(seconds));
    }

    internal const string MonochromeChallengeUrl = "https://monochrome.st/challenge";

    private static bool IsSessionCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '~' or '+' or '/' or '=' or '-';

    private async Task<byte[]> PostAsync(string verificationUrl, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { verification_url = verificationUrl }), Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("Automatic verification is temporarily unavailable.", null, response.StatusCode);
            if (response.Content.Headers.ContentLength > 16 * 1024)
                throw new HttpRequestException("Verification response exceeds its limit.");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (body.Length + read > 16 * 1024) throw new HttpRequestException("Verification response exceeds its limit.");
                body.Write(buffer, 0, read);
            }
            return body.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Automatic verification timed out.");
        }
    }

    private static Uri? Endpoint(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
        ? new Uri(uri.AbsoluteUri.TrimEnd('/') + "/api/verify") : null;
}
