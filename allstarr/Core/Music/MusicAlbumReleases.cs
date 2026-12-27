using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using System.Text.RegularExpressions;

namespace allstarr.Core.Music;

internal static class MusicAlbumReleases
{
    public static List<Album> Collapse(IEnumerable<Album> albums, IReadOnlySet<string>? preferredIds = null)
    {
        var rows = albums.ToArray();
        var groups = Partition(rows);
        // Where each album first stands in the list, looked up instead of searched for: an artist with hundreds of
        // releases on several services is collapsed on every page that lists them.
        var position = new Dictionary<Album, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < rows.Length; index++) position.TryAdd(rows[index], index);
        var selected = groups.OrderBy(group => group.Min(album => position[album]))
            .Select(group =>
            {
                var album = group.OrderByDescending(item => item.IsLocal)
                    .ThenByDescending(item => preferredIds?.Contains(item.Id) == true)
                    .ThenBy(item => position[item]).First();
                if (album.IsExplicit != null || !group.Any(member => member.IsExplicit.HasValue)) return album;
                var copy = Copy(album, album.Title);
                copy.IsExplicit = group.First(member => member.IsExplicit.HasValue).IsExplicit;
                return copy;
            }).ToArray();
        return Present(selected);
    }

    // Without a barcode or track list the same album from two services survives Collapse. On an artist's page and in a
    // search an owned album, or the first service's copy, stands in for another service's copy with the same title,
    // edition and explicitness (and, between services, the same year and length). Services date an old album by its first
    // release or by the day they got it, so a title that both list only once is one album whatever the years say.
    // A copy somebody uploaded gives way to the release itself, whatever its length and year.
    /// <param name="preferredIds">Copies that stand for the others wherever they are listed: those the listener saved.</param>
    internal static List<Album> WithoutServiceRepeats(IEnumerable<Album> found, IReadOnlySet<string>? preferredIds = null)
    {
        var albums = found.ToArray();
        var titles = albums.Where(album => !album.IsLocal).CountBy(Listing).ToDictionary();
        var released = albums.Any(Uploaded) ? albums.Where(album => !Uploaded(album)).ToLookup(RepeatKey, StringComparer.Ordinal) : null;
        var kept = new List<Album>();
        // Each album's family is worked out once and looked up, not compared with every album kept so far.
        var families = new Dictionary<string, List<Album>>(StringComparer.Ordinal);
        foreach (var album in albums)
        {
            var family = RepeatKey(album);
            if (released != null && Uploaded(album) && preferredIds?.Contains(album.Id) != true && released[family].Any(release =>
                    TitleKey(release) == TitleKey(album) || Agree(IsShort(release), IsShort(album)))) continue;
            var known = families.GetValueOrDefault(family);
            if (!album.IsLocal && known?.FirstOrDefault(other => StandsFor(other, album,
                    !other.IsLocal && titles[Listing(other)] == 1 && titles[Listing(album)] == 1)) is { } shown)
            {
                if (shown.IsLocal || preferredIds?.Contains(album.Id) != true || preferredIds.Contains(shown.Id)) continue;
                kept[kept.IndexOf(shown)] = album;
                known[known.IndexOf(shown)] = album;
                continue;
            }
            kept.Add(album);
            if (known == null) families[family] = known = [];
            known.Add(album);
        }
        return kept;

        static (string, string) Listing(Album album) => (Service(album.ExternalProvider), FamilyKey(album));
        static bool Uploaded(Album album) => !album.IsLocal && ServiceCatalog.TakesUploads(album.ExternalProvider ?? "");
    }

    /// <summary>
    /// The first albums up to this many, with the other services' copies of each, so copies of one album don't use up the
    /// places of others before they are joined.
    /// </summary>
    internal static List<Album> Within(IEnumerable<Album> albums, int limit)
    {
        var rows = albums.ToList();
        if (rows.Count <= limit) return rows;
        var listed = WithoutServiceRepeats(rows);
        var beyond = listed.Skip(limit).ToHashSet<Album>(ReferenceEqualityComparer.Instance);
        var kept = listed.Take(limit).ToLookup(RepeatKey, StringComparer.Ordinal);
        return rows.Where(album => !beyond.Contains(album) && kept[RepeatKey(album)].Any(first =>
            ReferenceEquals(first, album) || StandsFor(first, album, listedOnce: true))).ToList();
    }

    /// <summary>Whether one of two albums with the same <see cref="RepeatKey"/> can be shown for the other, a service's.</summary>
    /// <param name="listedOnce">Each of the two services has only this one album of the title.</param>
    internal static bool StandsFor(Album kept, Album other, bool listedOnce = false)
    {
        if (!Agree(kept.IsExplicit, other.IsExplicit)) return false;
        // One service writes "Hummer - Single" and another "Hummer". Titles that differ like that need more to go on, so
        // an album never hides the single it is named after. As many songs will do: a nine-song EP is an album to some.
        if (TitleKey(kept) != TitleKey(other) && !(Agree(kept.Year, other.Year) &&
                (Agree(IsShort(kept), IsShort(other)) || kept.SongCount is > 0 && kept.SongCount == other.SongCount))) return false;
        if ((kept.SongCount == null || other.SongCount == null) && !Agree(IsShort(kept), IsShort(other))) return false;
        return kept.IsLocal || Service(kept.ExternalProvider) != Service(other.ExternalProvider) &&
            (Agree(kept.Year, other.Year) || listedOnce && IsShort(kept) != true && IsShort(other) != true) &&
            Agree(kept.SongCount, other.SongCount);
    }

    // A single or an EP rather than an album; null when nothing says so.
    private static bool? IsShort(Album album)
    {
        var title = BareTitle(album);
        if (FuzzyMatcher.WithoutAlbumFormat(title).Length < title.Trim().Length) return true;
        return album.ReleaseType?.Trim().ToLowerInvariant() switch
        {
            "single" or "ep" => true,
            "album" => false,
            _ => album.SongCount > 6 ? false : null
        };
    }

    private static string Service(string? provider) => AppleMusicClient.NormalizeProviderId(provider ?? "");

    private static bool Agree<T>(T? first, T? second) where T : struct => first is null || second is null || first.Value.Equals(second.Value);

    internal static IReadOnlyList<List<Album>> Partition(IEnumerable<Album> albums)
    {
        var rows = albums.ToArray();
        var groups = new List<List<Album>>();
        // Only albums with the same artist, title and edition can be one release, so an album is compared with the
        // groups of its own family instead of with every group.
        var families = new Dictionary<string, List<List<Album>>>(StringComparer.Ordinal);
        foreach (var album in rows.OrderByDescending(album => album.IsExplicit.HasValue))
        {
            // An album without an artist or a title is no one's release but its own.
            var family = ArtistKey(album).Length > 0 && TitleKey(album).Length > 0 ? FamilyKey(album) : null;
            var known = family != null && families.TryGetValue(family, out var listed) ? listed : null;
            var matches = known == null ? [] : known.Where(group => group.All(member => Compatible(member, album)) &&
                group.Any(member => SameRelease(member, album))).ToArray();
            if (matches.Length > 1)
            {
                var exact = matches.Where(group => group.Any(member => SameCatalog(member, album))).ToArray();
                if (exact.Length == 1) matches = exact;
            }
            if (matches.Length == 1)
            {
                matches[0].Add(album);
                continue;
            }
            var started = new List<Album> { album };
            groups.Add(started);
            if (family == null) continue;
            if (known == null) families[family] = known = [];
            known.Add(started);
        }
        return groups;
    }

    internal static bool SameRelease(Album left, Album right)
    {
        if (!Compatible(left, right)) return false;
        var firstUpc = NormalizeUpc(left.Upc);
        return SameCatalog(left, right) || firstUpc != null && firstUpc == NormalizeUpc(right.Upc) || SameTrackList(left, right);
    }

    internal static bool Compatible(Album left, Album right)
    {
        if (ArtistKey(left) is not { Length: > 0 } artist || artist != ArtistKey(right) ||
            TitleKey(left) is not { Length: > 0 } title || title != TitleKey(right) ||
            EditionKey(left) != EditionKey(right) ||
            left.IsExplicit is { } first && right.IsExplicit is { } second && first != second ||
            left.SongCount is > 0 && right.SongCount is > 0 && left.SongCount != right.SongCount)
            return false;
        var firstUpc = NormalizeUpc(left.Upc);
        var secondUpc = NormalizeUpc(right.Upc);
        if (firstUpc != null && secondUpc != null && firstUpc != secondUpc && !SameTrackList(left, right)) return false;
        if (!CompatibleTracks(left, right)) return false;
        return true;
    }

    internal static bool SameCatalog(Album left, Album right) =>
        !left.IsLocal && !right.IsLocal && !string.IsNullOrWhiteSpace(left.Id) && left.Id == right.Id ||
        Aliases(left).Overlaps(Aliases(right));

    private static HashSet<(string Provider, string Id)> Aliases(Album album)
    {
        var result = new HashSet<(string, string)>();
        void Add(string? provider, string? id)
        {
            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(id)) return;
            provider = provider.Equals("apple", StringComparison.OrdinalIgnoreCase)
                ? AppleMusicClient.ProviderId : AppleMusicClient.NormalizeProviderId(provider);
            if (id.StartsWith(provider + ":", StringComparison.Ordinal)) id = id[(provider.Length + 1)..];
            result.Add((provider, id));
        }
        Add(album.ExternalProvider, album.ExternalId);
        foreach (var (provider, id) in album.ProviderIds)
            if (provider.ToLowerInvariant() is "apple" or ProviderIds.AppleDownload or ProviderIds.AppleMusicKit or
                "deezer" or "spotify" or "tidal" or "qobuz" or "musicbrainzalbum")
                Add(provider.Equals("musicbrainzalbum", StringComparison.OrdinalIgnoreCase) ? "musicbrainz-album" : provider, id);
        return result;
    }

    internal static string? NormalizeUpc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var digits = new string(value.Where(character => !char.IsWhiteSpace(character) && character != '-').ToArray());
        return digits.Length is 8 or 12 or 13 or 14 && digits.All(char.IsAsciiDigit) ? digits.PadLeft(14, '0') : null;
    }

    private static bool Complete(Album album) => album.SongCount is > 0 && album.Songs.Count == album.SongCount;

    private static bool CompatibleTracks(Album left, Album right)
    {
        if (!Complete(left) || !Complete(right)) return true;
        return left.Songs.Zip(right.Songs).All(pair =>
            (string.IsNullOrWhiteSpace(pair.First.Isrc) || string.IsNullOrWhiteSpace(pair.Second.Isrc) ||
             string.Equals(pair.First.Isrc.Trim(), pair.Second.Isrc.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (Explicit(pair.First) == null || Explicit(pair.Second) == null || Explicit(pair.First) == Explicit(pair.Second)));
    }

    private static bool SameTrackList(Album left, Album right) => Complete(left) && Complete(right) &&
        left.Songs.Count == right.Songs.Count && left.Songs.Zip(right.Songs).All(pair =>
            !string.IsNullOrWhiteSpace(pair.First.Isrc) &&
            string.Equals(pair.First.Isrc.Trim(), pair.Second.Isrc?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            FuzzyMatcher.NormalizeForMatching(pair.First.Title) == FuzzyMatcher.NormalizeForMatching(pair.Second.Title));

    private static bool? Explicit(Song song) => song.ExplicitContentLyrics switch { 1 => true, 0 or 3 => false, _ => null };

    private static string ArtistKey(Album album) => FuzzyMatcher.NormalizeForMatching(
        FuzzyMatcher.SplitCredits(album.Artist).FirstOrDefault() ?? album.Artists.FirstOrDefault()?.Name ?? "");

    private static string TitleKey(Album album) => FuzzyMatcher.AlbumTitleKey(BareTitle(album));

    private static string BareTitle(Album album)
    {
        var title = Regex.Replace(album.Title, @"\s*[\(\[](?:explicit|clean)[\)\]]\s*$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var suffix = " (" + album.Edition + ")";
        if (!string.IsNullOrWhiteSpace(album.Edition) && title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            title = title[..^suffix.Length];
        return title;
    }

    private static string EditionKey(Album album) => FuzzyMatcher.NormalizeForMatching(album.Edition ?? "");

    internal static string FamilyKey(Album album) => ArtistKey(album) + "|" + TitleKey(album) + "|" + EditionKey(album);

    /// <summary>The family without the format some services add to a title, as in "Hummer - Single".</summary>
    internal static string RepeatKey(Album album) => ArtistKey(album) + "|" + PlainTitleKey(album) + "|" + EditionKey(album);

    /// <summary>
    /// The title without what a service adds to it: one lists "Her Loss (Explicit)" and "Signs - Single" where another,
    /// or the library, has "Her Loss" and "Signs".
    /// </summary>
    internal static string PlainTitleKey(Album album) => FuzzyMatcher.AlbumTitleKey(FuzzyMatcher.WithoutAlbumFormat(BareTitle(album)));

    /// <summary>
    /// How far an edition is from the library's album, for choosing among several: one titled like it before its deluxe
    /// edition, then the uncensored one, or the clean one for a listener who only wants clean songs.
    /// </summary>
    internal static int EditionDistance(string? title, bool? isExplicit, string libraryTitle, bool cleanOnly) =>
        (FuzzyMatcher.AlbumTitleKey(FuzzyMatcher.PlainAlbumTitle(title)) == FuzzyMatcher.AlbumTitleKey(FuzzyMatcher.PlainAlbumTitle(libraryTitle)) ? 0 : 2) +
        (isExplicit == cleanOnly ? 1 : 0);

    internal static bool HasReleaseEvidence(Album album) => NormalizeUpc(album.Upc) != null || HasTrackEvidence(album);

    internal static bool HasTrackEvidence(Album album) => Complete(album) && album.Songs.All(song => !string.IsNullOrWhiteSpace(song.Isrc));

    private static List<Album> Present(IReadOnlyList<Album> albums)
    {
        var conflicts = albums.GroupBy(album => (ArtistKey(album), TitleKey(album), EditionKey(album)))
            .Where(group => group.Any(album => album.IsExplicit == true) && group.Any(album => album.IsExplicit == false))
            .Select(group => group.Key).ToHashSet();
        return albums.Select(album =>
        {
            var title = album.Title;
            if (!string.IsNullOrWhiteSpace(album.Edition) &&
                !(" " + FuzzyMatcher.NormalizeForMatching(title) + " ").Contains(" " + EditionKey(album) + " ", StringComparison.Ordinal))
                title += " (" + album.Edition + ")";
            if (conflicts.Contains((ArtistKey(album), TitleKey(album), EditionKey(album))) && album.IsExplicit is { } explicitAlbum &&
                !Regex.IsMatch(title, @"[\(\[](?:explicit|clean)[\)\]]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                title += explicitAlbum ? " (Explicit)" : " (Clean)";
            return title == album.Title ? album : Copy(album, title);
        }).ToList();
    }

    private static Album Copy(Album source, string title)
    {
        var copy = source.Copy();
        copy.Title = title;
        return copy;
    }
}
