using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Matching;

public sealed partial class LibraryArtistIndex
{
    // Titles many acts share prove nothing about which act it is.
    private static readonly HashSet<string> CommonTitles = new[]
    {
        "Greatest Hits", "The Greatest Hits", "Best Of", "The Best Of", "The Very Best Of", "The Best", "Live", "Unplugged", "Acoustic",
        "Demos", "Demo", "EP", "Singles", "The Singles", "Remixes", "The Remixes", "Remixed", "Essentials", "The Essentials",
        "Anthology", "The Anthology", "Collection", "The Collection", "The Hits", "Hits", "Instrumentals", "B-Sides", "Rarities",
        "Untitled", "Self Titled", "Volume 1", "Volume 2", "Vol. 1", "Vol. 2", "Gold", "Platinum", "Classics", "Mixtape",
        "Christmas", "Covers", "Sessions", "Love", "Home", "Intro"
    }.Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The library albums a same-named service artist also has, credited to the artist on both sides, each with a title
    /// of its own: not the artist's name, and not one many acts use. At most <paramref name="limit"/>, named as the
    /// library names them. They hint that the two could be one act; they never prove it, since different acts release
    /// albums with the same title.
    /// </summary>
    internal static IReadOnlyList<string> SharedAlbums(string artistName, IEnumerable<string> libraryAlbums, IEnumerable<Album> serviceAlbums,
        int limit = 5)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (artistKey.Length == 0 || limit < 1) return [];
        bool Telling(string title) => FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(title)) is { Length: >= 3 } key &&
            key != artistKey && !CommonTitles.Contains(key);
        var owned = libraryAlbums.Where(title => !string.IsNullOrWhiteSpace(title) && Telling(title)).Distinct(StringComparer.Ordinal).ToArray();
        if (owned.Length == 0) return [];
        var shared = new List<string>();
        // A deluxe edition and its plain album are one title here.
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var album in serviceAlbums)
        {
            if (string.IsNullOrWhiteSpace(album.Title) || !Telling(album.Title) ||
                !string.IsNullOrWhiteSpace(album.Artist) && !MusicCatalogMerge.LeadArtistMatches(album.Artist, artistKey)) continue;
            if (owned.FirstOrDefault(mine => MusicCatalogMerge.IsSameAlbum(album.Title, mine)) is not { } title ||
                !named.Add(FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(title)))) continue;
            shared.Add(title);
            if (shared.Count == limit) break;
        }
        return shared;
    }
}
