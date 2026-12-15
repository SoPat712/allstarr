using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace allstarr.Core.Providers.Tidal;

/// <summary>
/// The encrypted secret of a Tidal account: a refresh token bound to the client that issued it. Access tokens
/// are minted from it on demand and kept only in memory.
/// </summary>
public sealed partial record TidalCredential(
    [property: JsonPropertyName("refreshToken")] string RefreshToken,
    [property: JsonPropertyName("clientId")] string? ClientId = null,
    [property: JsonPropertyName("userId")] string? UserId = null,
    [property: JsonPropertyName("countryCode")] string? CountryCode = null)
{
    /// <summary>
    /// The public client id of Tidal's web player. It identifies the application, not the listener, ships in
    /// Tidal's own web page, carries no secret, and is the client entitled to lossless and hi-res streams.
    /// An account can name another client when Tidal retires this one.
    /// </summary>
    public const string WebPlayerClientId = "49YxDN9a2aFV6RTG";

    [JsonIgnore]
    public string EffectiveClientId => string.IsNullOrWhiteSpace(ClientId) ? WebPlayerClientId : ClientId;

    public static TidalCredential? TryRead(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var token = Text(document.RootElement, "refreshToken");
            if (string.IsNullOrWhiteSpace(token)) return null;
            var client = Text(document.RootElement, "clientId");
            return new(token.Trim(), ValidClientId(client) ? client!.Trim() : null,
                Text(document.RootElement, "userId"), NormalizeCountry(Text(document.RootElement, "countryCode")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public byte[] ToSecretBytes()
    {
        var values = new Dictionary<string, string> { ["refreshToken"] = RefreshToken };
        if (!string.IsNullOrWhiteSpace(ClientId) && ClientId != WebPlayerClientId) values["clientId"] = ClientId;
        if (!string.IsNullOrWhiteSpace(UserId)) values["userId"] = UserId;
        if (NormalizeCountry(CountryCode) is { } country) values["countryCode"] = country;
        return JsonSerializer.SerializeToUtf8Bytes(values);
    }

    public static bool ValidClientId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && ClientIdPattern().IsMatch(value.Trim());

    public static string? NormalizeCountry(string? value) =>
        value is { Length: 2 } && value.All(char.IsAsciiLetter) ? value.ToUpperInvariant() : null;

    // Case-insensitive like other built-in account secrets, since older forms may differ in casing.
    internal static string? Text(JsonElement root, string key)
    {
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.GetRawText(),
                    _ => null
                };
        return null;
    }

    public override string ToString() => "TidalCredential { RefreshToken = <redacted> }";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientIdPattern();
}
