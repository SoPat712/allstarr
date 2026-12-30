namespace allstarr.Providers.Contracts;

/// <summary>
/// The provider ids code compares by name, and the one place their older spellings are mapped. Apple has two that must stay
/// apart: <see cref="AppleMusicKit"/> is the catalog and account, <see cref="AppleDownload"/> names songs in managed copies,
/// tag keys and playback streams, and is also an older spelling of the catalog id.
/// </summary>
public static class ProviderIds
{
    /// <summary>The Apple Music catalog and account identity, and the registered provider id.</summary>
    public const string AppleMusicKit = "apple-musickit";

    /// <summary>The Apple download identity; also an older stored spelling of <see cref="AppleMusicKit"/>.</summary>
    public const string AppleDownload = "apple-download";

    /// <summary>An older stored spelling of <see cref="AppleMusicKit"/>, and the Apple artwork brand.</summary>
    public const string AppleMusicLegacy = "applemusic";

    /// <summary>An older stored spelling of <see cref="AppleMusicKit"/>.</summary>
    public const string AppleMusicHyphenated = "apple-music";

    /// <summary>An older stored spelling of <see cref="AppleMusicKit"/>; not a valid provider id, so never registered.</summary>
    public const string AppleMusicUnderscored = "apple_music";

    /// <summary>The short Apple source name used by lyrics id prefixes, shared tag sources and charts.</summary>
    public const string AppleShort = "apple";

    /// <summary>The compact comparison key every Apple catalog spelling folds to in <see cref="CompactKey"/>.</summary>
    public const string AppleDownloadCompactKey = "appledownload";

    public const string Spotify = "spotify";
    public const string Deezer = "deezer";
    public const string Qobuz = "qobuz";

    /// <summary>The valid ids the registry resolves to <see cref="AppleMusicKit"/>; <see cref="AppleMusicUnderscored"/> isn't a valid one.</summary>
    public static readonly IReadOnlyList<string> AppleMusicKitAliases = [AppleDownload, AppleMusicLegacy, AppleMusicHyphenated];

    /// <summary>Every older spelling stored rows may carry for an <see cref="AppleMusicKit"/> identity.</summary>
    public static readonly IReadOnlyList<string> AppleMusicKitStoredSpellings =
        [AppleDownload, AppleMusicLegacy, AppleMusicHyphenated, AppleMusicUnderscored];

    /// <summary>The registry, routing and status key: trimmed, lower case, older Apple spellings mapped, empty for a blank id.</summary>
    public static string Canonical(string? providerId)
    {
        var normalized = string.IsNullOrWhiteSpace(providerId) ? string.Empty : providerId.Trim().ToLowerInvariant();
        return normalized is AppleDownload or AppleMusicLegacy or AppleMusicHyphenated or AppleMusicUnderscored
            ? AppleMusicKit
            : normalized;
    }

    /// <summary>The two spellings older managed file names and item ids were written with. Exact: callers fold case themselves.</summary>
    public static bool IsLegacyAppleFileSpelling(string? providerId) => providerId is AppleMusicLegacy or AppleDownload;

    /// <summary>True for the Apple catalog id or the Apple download id (exact, case-sensitive).</summary>
    public static bool IsAppleMusicKitOrDownload(string? providerId) => providerId is AppleMusicKit or AppleDownload;

    /// <summary>The spellings a song looked up by its Apple id may name as its source (exact).</summary>
    public static bool IsAppleSongSource(string? providerId) =>
        providerId is AppleMusicLegacy or AppleMusicKit or AppleDownload;

    /// <summary>
    /// Compares providers with the names download and playback services use: no case, hyphens or underscores, and every Apple
    /// catalog spelling as <see cref="AppleDownloadCompactKey"/>.
    /// </summary>
    public static string CompactKey(string? providerId)
    {
        var normalized = (providerId ?? string.Empty)
            .Trim()
            .ToLowerInvariant()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        return normalized is "applemusic" or "applemusickit" ? AppleDownloadCompactKey : normalized;
    }
}
