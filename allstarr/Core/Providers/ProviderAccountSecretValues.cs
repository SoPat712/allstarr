using System.Text.Json;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;

namespace allstarr.Core.Providers;

/// <summary>
/// The text and number fields of a provider account's stored sign-in. Names are compared without case or punctuation,
/// so "sp_dc", "spDc" and "spdc" are one field.
/// </summary>
public static class ProviderAccountSecretValues
{
    public static async Task<IReadOnlyDictionary<string, string>> OpenAsync(EncryptedSecretStore secrets,
        ProviderAccountRecord account, CancellationToken token)
    {
        if (account.SecretReferenceId is not { } secretId) return new Dictionary<string, string>();
        using var lease = await secrets.OpenAsync(secretId, new SecretAccessContext(account.OwnerUserId,
            $"provider-account:{account.ProviderId}:{account.Id:N}", AllowShared: account.OwnerUserId == null), token);
        return Parse(lease.Value);
    }

    public static IReadOnlyDictionary<string, string> Parse(ReadOnlyMemory<byte> credential)
    {
        using var document = JsonDocument.Parse(credential);
        return Read(document.RootElement);
    }

    public static IReadOnlyDictionary<string, string> Read(JsonElement credential)
    {
        if (credential.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Provider account credentials must be a JSON object.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in credential.EnumerateObject())
        {
            var name = Name(property.Name);
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => null
            };
            if (name.Length > 0 && !string.IsNullOrWhiteSpace(value)) values[name] = value;
        }
        return values;
    }

    /// <summary>The first field that has a value, in the order the names are given.</summary>
    internal static string? Find(IReadOnlyDictionary<string, string>? values, params string[] names)
    {
        if (values == null) return null;
        foreach (var name in names)
        {
            var value = values.FirstOrDefault(item => Name(item.Key) == Name(name) && !string.IsNullOrWhiteSpace(item.Value)).Value;
            if (value != null) return value;
        }
        return null;
    }

    // "your-…" is the placeholder text of the example configuration.
    internal static bool IsConfigured(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Trim().StartsWith("your-", StringComparison.OrdinalIgnoreCase);

    internal static string Name(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
