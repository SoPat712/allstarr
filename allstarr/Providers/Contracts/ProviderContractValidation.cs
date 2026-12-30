using System.Text.RegularExpressions;

namespace allstarr.Providers.Contracts;

internal static partial class ProviderContractValidation
{
    private const int MaximumIdentifierLength = 100;

    internal static bool IsLocalLyricsSource(string id) => id is "backend" or "kept";

    // A source that gives only a release date ("2011-06-03") still gives the year.
    internal static int? ReleaseYear(int? year, string? releaseDate) =>
        year ?? (releaseDate is { Length: >= 4 } && int.TryParse(releaseDate.AsSpan(0, 4), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1000 and <= 2999 ? parsed : null);

    public static string ProviderId(string value, string parameterName)
    {
        var candidate = RequiredText(value, parameterName, MaximumIdentifierLength);
        if (!ProviderIdPattern().IsMatch(candidate))
        {
            throw new ArgumentException(
                "Provider IDs must use stable lowercase kebab-case.",
                parameterName);
        }

        return candidate;
    }

    // The same rule as ProviderId without throwing, for ids read from requests and stored rows.
    internal static bool IsProviderId(string? value) =>
        value is { Length: > 0 and <= MaximumIdentifierLength } && !value.Any(char.IsControl) &&
        ProviderIdPattern().IsMatch(value);

    public static string Catalog(string value, string parameterName)
    {
        var candidate = RequiredText(value, parameterName, MaximumIdentifierLength);
        if (!CatalogPattern().IsMatch(candidate))
        {
            throw new ArgumentException(
                "Provider catalogs must use lowercase letters, digits, dots, underscores, or hyphens.",
                parameterName);
        }

        return candidate;
    }

    public static string HookName(string value, string parameterName)
    {
        var candidate = RequiredText(value, parameterName, MaximumIdentifierLength);
        if (!HookNamePattern().IsMatch(candidate))
        {
            throw new ArgumentException("Capability hook names must use lower camel case.", parameterName);
        }

        return candidate;
    }

    public static string SettingKey(string value, string parameterName)
    {
        var candidate = RequiredText(value, parameterName, MaximumIdentifierLength);
        if (!SettingKeyPattern().IsMatch(candidate))
        {
            throw new ArgumentException(
                "Setting keys must start with a lowercase letter and contain only letters or digits.",
                parameterName);
        }

        return candidate;
    }

    public static string RequiredText(string value, string parameterName, int maximumLength)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            value.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"{parameterName} must be non-empty, trimmed, control-character-free, and at most {maximumLength} characters.",
                parameterName);
        }

        return value;
    }

    public static string? OptionalText(string? value, string parameterName, int maximumLength)
    {
        if (value == null)
        {
            return null;
        }

        return RequiredText(value, parameterName, maximumLength);
    }

    public static string SafeMessage(string value, string parameterName)
    {
        var candidate = RequiredText(value, parameterName, 300);
        var normalized = candidate.ToLowerInvariant();
        string[] forbiddenFragments =
        [
            "://",
            "authorization:",
            "bearer ",
            "cookie:",
            "password=",
            "secret=",
            "token="
        ];
        if (candidate.StartsWith('{') ||
            candidate.StartsWith('[') ||
            forbiddenFragments.Any(normalized.Contains))
        {
            throw new ArgumentException(
                "Provider error messages must be redacted, host-authored text.",
                parameterName);
        }

        return candidate;
    }

    public static string? OptionalContent(string? value, string parameterName, int maximumLength)
    {
        if (value == null)
        {
            return null;
        }

        if (value.Length == 0 ||
            value.Length > maximumLength ||
            value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
        {
            throw new ArgumentException(
                $"{parameterName} must be non-empty, contain only display-safe controls, and be at most {maximumLength} characters.",
                parameterName);
        }

        return value;
    }

    public static IReadOnlyList<T> Copy<T>(IEnumerable<T>? values) =>
        Array.AsReadOnly((values ?? []).ToArray());

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderIdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CatalogPattern();

    [GeneratedRegex("^[a-z][A-Za-z0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex HookNamePattern();

    [GeneratedRegex("^[a-z][A-Za-z0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SettingKeyPattern();
}
