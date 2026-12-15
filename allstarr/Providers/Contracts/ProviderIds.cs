namespace allstarr.Core.Capabilities;

/// <summary>
/// The provider ids code compares against by name, and the one place their older spellings are mapped.
/// </summary>
/// <remarks>
/// Apple has two identities that must stay apart. <see cref="AppleMusicKit"/> is the catalog and account identity:
/// the id the provider is registered, routed, configured, rate-limited and shown under. <see cref="AppleDownload"/>
/// is the download identity: managed copies, shared tag keys, playback stream keys and sign-in alerts name a
/// catalog song by it, and older stored rows and links also carry it as a spelling of the catalog id. Readers that
/// map spellings do so with different reach on purpose, so each mapping below is named for what it reads.
/// </remarks>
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

    /// <summary>
    /// The valid ids the provider registry resolves to <see cref="AppleMusicKit"/>; every one of them is mapped by
    /// <see cref="Canonical"/>. <see cref="AppleMusicUnderscored"/> is left out because it is not a valid id.
    /// </summary>
    public static readonly IReadOnlyList<string> AppleMusicKitAliases = [AppleDownload, AppleMusicLegacy, AppleMusicHyphenated];

    /// <summary>Every older spelling stored rows may carry for an <see cref="AppleMusicKit"/> identity.</summary>
    public static readonly IReadOnlyList<string> AppleMusicKitStoredSpellings =
        [AppleDownload, AppleMusicLegacy, AppleMusicHyphenated, AppleMusicUnderscored];

    /// <summary>
    /// Trims and lower-cases a provider id and maps every older Apple spelling to <see cref="AppleMusicKit"/>.
    /// A null or blank id becomes the empty string. Used for registry, routing and runtime-status keys.
    /// </summary>
    public static string Canonical(string? providerId)
    {
        var normalized = string.IsNullOrWhiteSpace(providerId) ? string.Empty : providerId.Trim().ToLowerInvariant();
        return normalized is AppleDownload or AppleMusicLegacy or AppleMusicHyphenated or AppleMusicUnderscored
            ? AppleMusicKit
            : normalized;
    }

    /// <summary>
    /// True for the two spellings older managed file names and external item ids were written with
    /// (<see cref="AppleMusicLegacy"/> and <see cref="AppleDownload"/>), which their readers map to
    /// <see cref="AppleMusicKit"/>. Exact and case-sensitive: callers fold case themselves where they did before.
    /// </summary>
    public static bool IsLegacyAppleFileSpelling(string? providerId) => providerId is AppleMusicLegacy or AppleDownload;

    /// <summary>True for the Apple catalog id or the Apple download id (exact, case-sensitive).</summary>
    public static bool IsAppleMusicKitOrDownload(string? providerId) => providerId is AppleMusicKit or AppleDownload;

    /// <summary>
    /// True for the spellings an Apple song's source provider arrives with when it is looked up by its Apple song id
    /// (<see cref="AppleMusicLegacy"/>, <see cref="AppleMusicKit"/> and <see cref="AppleDownload"/>; exact).
    /// </summary>
    public static bool IsAppleSongSource(string? providerId) =>
        providerId is AppleMusicLegacy or AppleMusicKit or AppleDownload;

    /// <summary>
    /// A compact comparison key: lower-cased, trimmed, without hyphens or underscores, with the Apple catalog
    /// spellings folded to <see cref="AppleDownloadCompactKey"/>, the key the Apple download service compacts to.
    /// Used where providers are matched against download and playback service names.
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
