using System.Text;

namespace allstarr.Core.Providers.ArtistGrid;

/// <summary>One stored list's playable songs, as <see cref="ArtistGridTitleIndex"/> searches them.</summary>
/// <param name="Titles">See <see cref="ArtistGridTitleIndex.Pack"/>.</param>
internal sealed record ArtistGridListTitles(string Tracker, int Songs, string Titles);

/// <summary>The stored index: every artist ArtistGrid named when it was built, and the titles of every stored list.</summary>
internal sealed record ArtistGridIndexFile(
    int Version,
    DateTimeOffset BuiltAt,
    int UnreadLists,
    bool SizeLimitReached,
    IReadOnlyList<ArtistGridArtist> Artists,
    IReadOnlyList<ArtistGridListTitles> Lists);

/// <summary>
/// Finds the lists that hold a song by its title alone. Each list is one string that is scanned per search, which stays
/// fast over every list and keeps hundreds of thousands of titles from being objects of their own.
/// </summary>
internal sealed class ArtistGridTitleIndex
{
    private readonly (ArtistGridArtist Artist, bool Best, string SortName, string Titles)[] _lists;

    public ArtistGridTitleIndex(ArtistGridIndexFile file)
    {
        BuiltAt = file.BuiltAt;
        UnreadLists = file.UnreadLists;
        SizeLimitReached = file.SizeLimitReached;
        Artists = new ArtistGridArtistIndex(file.Artists);
        Songs = file.Lists.Sum(list => list.Songs);
        var artists = file.Artists.GroupBy(artist => artist.Tracker, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        _lists = file.Lists.Where(list => artists.ContainsKey(list.Tracker)).Select(list =>
        {
            var artist = artists[list.Tracker];
            return (artist, string.Equals(artist.Best, "true", StringComparison.OrdinalIgnoreCase),
                ArtistGridCatalog.NormalizeForSearch(artist.Name), list.Titles);
        }).ToArray();
    }

    public DateTimeOffset BuiltAt { get; }
    public int UnreadLists { get; }
    public bool SizeLimitReached { get; }
    public ArtistGridArtistIndex Artists { get; }
    public int Lists => _lists.Length;
    public int Songs { get; }

    /// <summary>
    /// A line per playable song: its title and other titles as words with a space on both sides, separated by tabs.
    /// Words hold only letters and digits, so none of the separators can be part of one.
    /// </summary>
    public static ArtistGridListTitles Pack(string tracker, IReadOnlyList<ArtistGridRawTrack> tracks)
    {
        var titles = new StringBuilder("\n");
        foreach (var track in tracks)
        {
            titles.AppendJoin('\t', new[] { track.Title }.Concat(track.AlternateTitles)
                .Select(ArtistGridMetadataCapabilityAdapter.Tokens).Where(words => words.Count > 0).Select(Phrase));
            titles.Append('\n');
        }
        return new(tracker, tracks.Count, titles.ToString());
    }

    /// <summary>
    /// The artists whose lists have a song with every word of the query: first those with a title that is the whole
    /// query, then those with one that starts with it, as "Glass Harbor [V2]" does, then those with one that has its words
    /// side by side, then those with more matching songs, then the ones ArtistGrid marks as best, then by name.
    /// </summary>
    public IReadOnlyList<ArtistGridArtist> Find(IReadOnlyList<string> queryWords, int maximum)
    {
        // The longest word is the rarest one, so the fewest lines need a closer look.
        var words = queryWords.Distinct(StringComparer.Ordinal).OrderByDescending(word => word.Length)
            .Select(word => Phrase([word])).ToArray();
        if (words.Length == 0) return [];
        var whole = Phrase(queryWords);
        var found = new List<(ArtistGridArtist Artist, bool Best, string SortName, int Fit, int Songs)>();
        foreach (var (artist, best, sortName, titles) in _lists)
        {
            var (fit, songs) = Count(titles, words, whole);
            if (songs > 0) found.Add((artist, best, sortName, fit, songs));
        }
        return found.OrderByDescending(list => list.Fit).ThenByDescending(list => list.Songs)
            .ThenByDescending(list => list.Best).ThenBy(list => list.SortName, StringComparer.Ordinal)
            .ThenBy(list => list.Artist.Tracker, StringComparer.Ordinal)
            .Take(maximum).Select(list => list.Artist).ToArray();
    }

    /// <summary>
    /// The artists with a part of their name at the start or end of the query and a song with every other word of it,
    /// which are its title: "glass harbor mira" is Mira Vane's "Glass Harbor".
    /// </summary>
    public IReadOnlyList<(ArtistGridArtist Artist, IReadOnlyList<string> Title)> FindByPartOfName(
        IReadOnlyList<string> queryWords, int maximum)
    {
        if (queryWords.Count < 2) return [];
        var found = new List<(ArtistGridArtist Artist, string[] Title, bool Best, string SortName, int Fit, int Songs)>();
        foreach (var (artist, best, sortName, titles) in _lists)
        {
            if (!sortName.Contains(queryWords[0], StringComparison.Ordinal) &&
                !sortName.Contains(queryWords[^1], StringComparison.Ordinal)) continue;
            var name = ArtistGridMetadataCapabilityAdapter.Tokens(artist.Name).ToHashSet(StringComparer.Ordinal);
            var first = queryWords.TakeWhile(name.Contains).ToArray();
            var last = queryWords.Reverse().TakeWhile(name.Contains).ToArray();
            var (part, title) = last.Length >= first.Length
                ? (last, queryWords.SkipLast(last.Length).ToArray())
                : (first, queryWords.Skip(first.Length).ToArray());
            // "the" or a single letter names nobody.
            if (title.Length == 0 || !part.Any(word => word.Length > 2 && word != "the")) continue;
            var (fit, songs) = Count(titles, title.Distinct(StringComparer.Ordinal).OrderByDescending(word => word.Length)
                .Select(word => Phrase([word])).ToArray(), Phrase(title));
            if (songs > 0) found.Add((artist, title, best, sortName, fit, songs));
        }
        return found.OrderByDescending(list => list.Fit).ThenBy(list => list.Title.Length)
            .ThenByDescending(list => list.Songs).ThenByDescending(list => list.Best)
            .ThenBy(list => list.SortName, StringComparer.Ordinal).ThenBy(list => list.Artist.Tracker, StringComparer.Ordinal)
            .Take(maximum).Select(list => (list.Artist, (IReadOnlyList<string>)list.Title)).ToArray();
    }

    // Fit is 3 with a title that is the whole query, 2 with one that starts with it, 1 with one that has it inside.
    private static (int Fit, int Songs) Count(ReadOnlySpan<char> titles, string[] words, string whole)
    {
        var fit = 0;
        var songs = 0;
        var position = 0;
        while (titles[position..].IndexOf(words[0], StringComparison.Ordinal) is var next and >= 0)
        {
            var hit = position + next;
            var start = titles[..hit].LastIndexOf('\n') + 1;
            position = hit + titles[hit..].IndexOf('\n');
            var song = titles[start..position];
            if (!HasAll(song, words)) continue;
            songs++;
            if (fit < 3) fit = Math.Max(fit, FitOf(song, whole));
        }
        return (fit, songs);
    }

    private static bool HasAll(ReadOnlySpan<char> song, string[] words)
    {
        foreach (var word in words)
            if (!song.Contains(word, StringComparison.Ordinal)) return false;
        return true;
    }

    private static int FitOf(ReadOnlySpan<char> song, string whole)
    {
        var fit = 0;
        foreach (var title in song.Split('\t'))
        {
            var at = song[title].IndexOf(whole, StringComparison.Ordinal);
            if (at < 0) continue;
            if (song[title].Length == whole.Length) return 3;
            fit = Math.Max(fit, at == 0 ? 2 : 1);
        }
        return fit;
    }

    private static string Phrase(IReadOnlyList<string> words) => " " + string.Join(' ', words) + " ";
}
