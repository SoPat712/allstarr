using System.Text.RegularExpressions;
using allstarr.Services.Common;

namespace allstarr.Core.NewReleases;

/// <summary>Which kinds of release a listener sees in New releases; the rest are listed as left out.</summary>
public sealed record ReleaseContentSwitches(bool IncludeLive, bool IncludeRemixes, bool IncludeCompilations);

/// <summary>A library song a short release is checked against.</summary>
internal sealed record LibrarySongHint(string Title, string Artist, string? Isrc, long? DurationMs);

public static class ReleaseSettingKeys
{
    public const string IncludeLive = "Releases:IncludeLive";
    public const string IncludeRemixes = "Releases:IncludeRemixes";
    public const string IncludeCompilations = "Releases:IncludeCompilations";
    /// <summary>The household default for follows without their own rule: notify (list only) or addToLibrary.</summary>
    public const string NewReleaseAction = "Releases:NewReleaseAction";
    public const string AddTypes = "Releases:AddTypes";
}

/// <summary>Keeps New releases to what is new to the listener: editions under one release, a single whose songs they
/// already have left out, and live, remix and compilation releases only when switched on.</summary>
internal static partial class ReleaseQuieting
{
    private const long SameSongToleranceMs = 3000;

    [GeneratedRegex(@"\b(?:deluxe|expanded|anniversary|remaster(?:ed)?|reissued?|bonus|clean|explicit|edited|censored|special edition|collector'?s|platinum|complete edition)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditionWords();

    [GeneratedRegex(@"\s*[\(\[]([^\)\]]*)[\)\]]", RegexOptions.CultureInvariant)]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"\s+[-–—]\s+([^-–—]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DashSuffix();

    [GeneratedRegex(@"[\(\[][^\)\]]*\blive\b[^\)\]]*[\)\]]|\blive (?:at|in|from|on)\b|\s[-–—]\s[^-–—]*\blive\b[^-–—]*$|\bunplugged\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LiveWords();

    [GeneratedRegex(@"\b(?:remix(?:es|ed)?|rmx|re-?mix(?:es)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemixWords();

    /// <summary>The title with edition words taken out, repeated until nothing changes, for grouping editions.</summary>
    internal static string BaseTitle(string title)
    {
        var value = title.Trim();
        while (true)
        {
            var next = Bracketed().Replace(value, match => EditionWords().IsMatch(match.Groups[1].Value) ? "" : match.Value);
            next = DashSuffix().Replace(next, match => EditionWords().IsMatch(match.Groups[1].Value) ? "" : match.Value).Trim();
            if (next == value) break;
            value = next;
        }
        return FuzzyMatcher.NormalizeForMatching(value);
    }

    internal static bool IsLive(string title, string type) => type == "live" || LiveWords().IsMatch(title);
    internal static bool IsRemix(string title, string type) => type == "remix" || RemixWords().IsMatch(title);
    private static bool IsEdition(ReleaseInboxEntry entry) => !string.IsNullOrWhiteSpace(entry.Edition) || EditionWords().IsMatch(entry.Title);

    /// <summary>Marks live and remix releases as left out, and brings compilations back, by each release's switches.</summary>
    internal static ReleaseInboxEntry Switch(ReleaseInboxEntry entry, ReleaseContentSwitches switches)
    {
        var reason = entry.ExclusionReason;
        if (reason == "compilation" && switches.IncludeCompilations) reason = null;
        else if (reason == null && !switches.IncludeLive && IsLive(entry.Title, entry.Type)) reason = "live";
        else if (reason == null && !switches.IncludeRemixes && IsRemix(entry.Title, entry.Type)) reason = "remix";
        return reason == entry.ExclusionReason ? entry : entry with { ExclusionReason = reason };
    }

    /// <summary>The songs of a short release, from whichever source listed them.</summary>
    internal static ReleaseSong[] Songs(ReleaseInboxEntry entry) =>
        entry.Sources.Select(item => item.Songs).FirstOrDefault(item => item is { Length: > 0 }) ?? [];

    /// <summary>A single is covered when every song on it is on an album in the same list (by ISRC) or already in the
    /// library: the same ISRC, else the same title and artist within three seconds.</summary>
    internal static bool Covered(ReleaseInboxEntry single, IEnumerable<ReleaseInboxEntry> albums, IReadOnlyCollection<LibrarySongHint> library)
    {
        var songs = Songs(single);
        if (songs.Length == 0) return false;
        var albumIsrcs = albums.Where(item => item.Id != single.Id && item.Type != "single")
            .SelectMany(item => item.Sources).SelectMany(item => item.Isrcs).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var artist = FuzzyMatcher.NormalizeForMatching(single.Artist);
        return songs.All(song =>
            song.Isrc != null && albumIsrcs.Contains(song.Isrc) ||
            library.Any(owned => song.Isrc != null && string.Equals(owned.Isrc, song.Isrc, StringComparison.OrdinalIgnoreCase) ||
                song.DurationMs is { } length && owned.DurationMs is { } ownedLength && Math.Abs(length - ownedLength) <= SameSongToleranceMs &&
                FuzzyMatcher.NormalizeForMatching(owned.Title) == FuzzyMatcher.NormalizeForMatching(song.Title) &&
                artist.Length > 0 && FuzzyMatcher.NormalizeForMatching(owned.Artist).Contains(artist, StringComparison.Ordinal)));
    }

    /// <summary>Puts editions of one release (same artist, kind and title without edition words) under the standard,
    /// explicit one, so a deluxe or clean copy does not take a row of its own.</summary>
    internal static IReadOnlyList<ReleaseInboxEntry> CollapseEditions(IEnumerable<ReleaseInboxEntry> entries) => entries
        .GroupBy(item => (Artist: FuzzyMatcher.NormalizeForMatching(item.Artist), Title: BaseTitle(item.Title),
            Type: item.Type == "unknown" ? "album" : item.Type))
        .Select(group =>
        {
            var ordered = group.OrderBy(item => IsEdition(item) ? 1 : 0)
                .ThenBy(item => item.IsExplicit switch { true => 0, null => 1, false => 2 })
                .ThenByDescending(item => item.Sources.Count)
                .ThenBy(item => item.ReleaseDate, StringComparer.Ordinal)
                .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            return ordered.Length == 1 ? ordered[0] : ordered[0] with { Editions = ordered.Skip(1).ToArray() };
        })
        .OrderByDescending(item => item.ReleaseDate, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
}
