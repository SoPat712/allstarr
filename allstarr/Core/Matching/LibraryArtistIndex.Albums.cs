using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Matching;

/// <summary>A library album with the artists its songs credit.</summary>
public sealed record LibraryGuestAlbum(string Title, string Artists);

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

    // A title of the artist's own: not its name, and not one many acts use.
    private static bool Telling(string title, string artistKey) => FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(title)) is { Length: >= 3 } key &&
        key != artistKey && !CommonTitles.Contains(key);

    /// <summary>
    /// The releases two service artists of one name both lead, singles included, paired by title and each title once: the
    /// editions closest in length. Titles many acts use don't count.
    /// </summary>
    internal static IReadOnlyList<(Album First, Album Second)> SharedTitles(string artistKey, IEnumerable<Album> first, IEnumerable<Album> second)
    {
        var others = Own(second).ToLookup(item => item.Key, item => item.Album, StringComparer.Ordinal);
        return Own(first).Where(item => others.Contains(item.Key))
            .SelectMany(item => others[item.Key].Select(other => (item.Key, First: item.Album, Second: other)))
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(title => title.OrderBy(pair => Math.Abs((pair.First.SongCount ?? 0) - (pair.Second.SongCount ?? 0))).First())
            .Select(pair => (pair.First, pair.Second)).ToArray();

        IEnumerable<(string Key, Album Album)> Own(IEnumerable<Album> albums) => albums.Where(album => !string.IsNullOrWhiteSpace(album.Title) &&
                Telling(album.Title, artistKey) && (string.IsNullOrWhiteSpace(album.Artist) || MusicCatalogMerge.LeadArtistMatches(album.Artist, artistKey)))
            .Select(album => (FuzzyMatcher.AlbumTitleKey(FuzzyMatcher.AlbumNameForMatching(album.Title)), album));
    }

    /// <summary>
    /// The library albums a same-named service artist also has, credited to the artist on both sides, each with a title
    /// of its own: not the artist's name, and not one many acts use. At most <paramref name="limit"/>, named as the
    /// library names them. They hint that the two could be one act; they never prove it, since different acts release
    /// albums with the same title. An album somebody else leads counts too when both sides credit the artist on it: the
    /// service names another of its artists as well, or one side has the guest in the title ("des fleurs x stromae"). A
    /// service may name the guest only in the album's artist list, beside a line with the main artist.
    /// </summary>
    internal static IReadOnlyList<string> SharedAlbums(string artistName, IEnumerable<string> libraryAlbums, IEnumerable<Album> serviceAlbums,
        int limit = 5, IEnumerable<LibraryGuestAlbum>? guestAlbums = null)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (artistKey.Length == 0 || limit < 1) return [];
        bool Telling(string title) => LibraryArtistIndex.Telling(title, artistKey);
        bool Credits(string? artists) => FuzzyMatcher.SplitCredits(artists).Any(name => FuzzyMatcher.NormalizeForMatching(name) == artistKey);
        var guested = (guestAlbums ?? []).Where(album => Credits(album.Artists)).ToHashSet();
        var owned = libraryAlbums.Select(title => new LibraryGuestAlbum(title, artistName)).Concat(guested)
            .Where(album => !string.IsNullOrWhiteSpace(album.Title) && Telling(album.Title)).DistinctBy(album => album.Title, StringComparer.Ordinal).ToArray();
        if (owned.Length == 0) return [];
        var shared = new List<string>();
        // A deluxe edition and its plain album are one title here.
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var album in serviceAlbums)
        {
            if (string.IsNullOrWhiteSpace(album.Title) || !Telling(album.Title) ||
                !string.IsNullOrWhiteSpace(album.Artist) && !MusicCatalogMerge.LeadArtistMatches(album.Artist, artistKey) && !Credits(Credited(album))) continue;
            if (owned.FirstOrDefault(mine => SameTitle(album, mine) && (!guested.Contains(mine) || SharesCredits(album, mine)))?.Title is not { } title ||
                !named.Add(FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(title)))) continue;
            shared.Add(title);
            if (shared.Count == limit) break;
        }
        return shared;

        static string Credited(Album album) => string.Join(", ", album.Artists.Select(artist => artist.Name).Prepend(album.Artist)
            .Where(name => !string.IsNullOrWhiteSpace(name)));

        static HashSet<string> Names(string? credits) => FuzzyMatcher.SplitCredits(credits).Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal);

        // Somebody else's album of a title the service's artist also used is another album.
        bool SharesCredits(Album album, LibraryGuestAlbum mine) => Names(Credited(album)).Intersect(Names(mine.Artists)).Any(name => name != artistKey) ||
            new[] { album.Title, mine.Title }.Any(title => FuzzyMatcher.WithoutTrailingArtists(title, new HashSet<string> { artistKey }) != null);

        static bool SameTitle(Album album, LibraryGuestAlbum mine)
        {
            if (MusicCatalogMerge.IsSameAlbum(album.Title, mine.Title)) return true;
            var credited = Names(string.Join(", ", mine.Artists, Credited(album)));
            string Bare(string title) => FuzzyMatcher.WithoutTrailingArtists(title, credited) ?? FuzzyMatcher.WithoutCreditNotes(title);
            return MusicCatalogMerge.IsSameAlbum(Bare(album.Title), Bare(mine.Title));
        }
    }
}
