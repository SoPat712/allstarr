// Adapted from V1ck3s/octo-fiesta (octo-fiesta/Services/Tidal/Helpers/TidalPkce.cs),
// revision 7d7bd1a01a62538f752f1bb28cc64bf62f96b586, licensed under GPL-3.0.
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace allstarr.Core.Providers.Tidal;

/// <summary>One-time PKCE material. The verifier binds the code exchange to the browser sign-in that produced it.</summary>
public sealed record TidalPkceChallenge(string CodeVerifier, string CodeChallenge, string ClientUniqueKey);

/// <summary>
/// Authorization-code sign-in with PKCE as the public Tidal web player client. That client has no secret and
/// is the one entitled to lossless and hi-res streams; Tidal's login page sits behind a bot check, so the
/// listener signs in in their own browser and pastes back the address Tidal redirects to.
/// </summary>
public static class TidalPkce
{
    public const string AuthorizeUrl = "https://login.tidal.com/authorize";

    /// <summary>Redirect registered for the web client; the listener copies it back, nothing listens there.</summary>
    public const string RedirectUri = "https://tidal.com/login/auth";

    public const string Scope = "r_usr w_usr";

    public static TidalPkceChallenge CreateChallenge()
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new(verifier, challenge, Guid.NewGuid().ToString());
    }

    public static string BuildAuthorizationUrl(string clientId, TidalPkceChallenge challenge)
    {
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["client_unique_key"] = challenge.ClientUniqueKey,
            ["code_challenge"] = challenge.CodeChallenge,
            ["code_challenge_method"] = "S256",
            ["redirect_uri"] = RedirectUri,
            ["scope"] = Scope,
            ["appMode"] = "WEB"
        };
        return $"{AuthorizeUrl}?{string.Join('&', query.Select(pair => $"{pair.Key}={Encode(pair.Value)}"))}";
    }

    /// <summary>True when the pasted value is a sign-in address rather than a refresh token.</summary>
    public static bool LooksLikeRedirect(string value) =>
        value.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("code=", StringComparison.Ordinal) || value.Contains("error=", StringComparison.Ordinal);

    /// <summary>Reads the authorization code from the redirected address, or null when it has none.</summary>
    /// <exception cref="InvalidOperationException">The redirect carries an error instead of a code.</exception>
    public static string? ExtractAuthorizationCode(string? redirected)
    {
        if (string.IsNullOrWhiteSpace(redirected)) return null;
        var value = redirected.Trim();
        var queryStart = value.IndexOf('?');
        var query = queryStart >= 0 ? value[(queryStart + 1)..] : value;
        var fragment = query.IndexOf('#');
        if (fragment >= 0) query = query[..fragment];
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0) continue;
            parameters[Uri.UnescapeDataString(pair[..separator])] =
                Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
        }
        if (parameters.ContainsKey("error"))
            throw new InvalidOperationException("Tidal refused the sign-in.");
        return parameters.TryGetValue("code", out var code) && !string.IsNullOrWhiteSpace(code) ? code.Trim() : null;
    }

    // Spaces travel as '+', the way Tidal's own web client sends the scope.
    private static string Encode(string value) => Uri.EscapeDataString(value).Replace("%20", "+");
}
