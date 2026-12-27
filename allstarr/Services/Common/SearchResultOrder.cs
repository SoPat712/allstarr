namespace allstarr.Services.Common;

/// <summary>
/// How many services list a song, album or artist for a search, and how high. Ten artists have a song called "Hello"; the
/// one that every service lists near the top is the one people mean. Services' own scores can't be compared, their order can.
/// </summary>
internal sealed class SearchVotes
{
    // The usual constant of reciprocal rank fusion: being listed by one more service counts for more than a few places.
    private const double Dampening = 60;
    // Within this many places a service means "this is it".
    private const int Top = 3;
    private readonly Dictionary<string, Dictionary<string, int>> listed = new(StringComparer.Ordinal);
    private readonly HashSet<string> answered = new(StringComparer.Ordinal);

    /// <param name="catalogue">The service whose catalogue was searched; two sources reading one service have one vote.</param>
    /// <param name="keys">Everything the service lists, in its own order.</param>
    internal void Add(string catalogue, IReadOnlyList<string> keys)
    {
        if (keys.Count > 0) answered.Add(catalogue);
        for (var place = 0; place < keys.Count; place++)
        {
            if (!listed.TryGetValue(keys[place], out var places)) listed[keys[place]] = places = new(StringComparer.Ordinal);
            if (!places.TryGetValue(catalogue, out var known) || place < known) places[catalogue] = place;
        }
    }

    /// <summary>Whether at least half of the services that answered, and more than one, have it at the very top.</summary>
    internal bool Agreed(string? key) => Within(key, Top) is > 1 and var votes && votes * 2 >= answered.Count;

    /// <summary>
    /// How many services start their answer with it. Several can be near the top everywhere: each service has two albums
    /// called "Discovery" there, and nearly all of them start with the one by Daft Punk.
    /// </summary>
    internal int Starts(string? key) => Within(key, 1);

    private int Within(string? key, int places) => key != null && listed.TryGetValue(key, out var found) ? found.Values.Count(place => place < places) : 0;

    /// <summary>On how many of the services that answered it is.</summary>
    internal int Services(string? key) => key != null && listed.TryGetValue(key, out var places) ? places.Count : 0;

    /// <summary>The weight of the services' votes. One service alone agrees with nobody, so its order counts only as a place.</summary>
    internal double For(string? key) => key != null && listed.TryGetValue(key, out var places) && places.Count > 1
        ? places.Values.Sum(place => 1 / (Dampening + place)) : 0;
}

/// <summary>Where one search row stands among the others of its kind.</summary>
/// <param name="Score">How well it fits what was typed.</param>
/// <param name="Votes">What <see cref="SearchVotes.For"/> says about it.</param>
/// <param name="Copies">How many services' copies are joined in the row.</param>
/// <param name="Place">The listener's order of services, then the service's own order.</param>
/// <param name="Song">What tells songs apart whichever copy it is, or null for a row that repeats nothing.</param>
/// <param name="Agreed">
/// Most services have it at the top (<see cref="SearchVotes.Agreed"/>). That makes up for one step of fit: "All Too Well (10
/// Minute Version) (Taylor's Version)" is the one, though a cover is called exactly what was typed.
/// </param>
/// <param name="Plays">How often the listener played this one of their library.</param>
internal readonly record struct SearchStanding(double Score, bool Library, double Votes = 0, int Copies = 1,
    (int Service, int Index) Place = default, string? Song = null, double? Seconds = null, bool Agreed = false, int Plays = 0)
{
    // A song played once or twice says little, and neither does the difference between forty plays and fifty.
    internal int Played => Library && Plays >= 3 ? System.Numerics.BitOperations.Log2((uint)Plays) : 0;
}

/// <summary>
/// The order of search rows that fit what was typed about equally well: the listener's library, with what they play often
/// first, then what the services agree on, then the listener's order of services. It depends only on the rows, so the same
/// answers always make the same list.
/// </summary>
internal static class SearchResultOrder
{
    private const double Step = 5;
    // One recording may be cut a little differently on another album.
    private const double SameLength = 5;

    /// <summary>Smaller differences than this say nothing about which of two rows fits better.</summary>
    internal static double Band(double score) => Math.Floor(score / Step) * Step;

    // What the services agree on stands level with the rows that fit one step better, and the listener's own that fit as
    // well as it does go with it: agreement never puts a service's song before theirs.
    private static Func<double, bool, bool, double> Bands(IReadOnlyCollection<(double Score, bool Agreed)> rows)
    {
        var bands = rows.Select(row => Band(row.Score)).ToHashSet();
        var raised = rows.Where(row => row.Agreed).Select(row => Band(row.Score)).Where(band => bands.Contains(band + Step)).ToHashSet();
        return (score, agreed, library) => Band(score) is var band && (agreed || library) && raised.Contains(band) ? band + Step : band;
    }

    internal static List<T> Arrange<T>(IEnumerable<T> rows, Func<T, SearchStanding> standing)
    {
        var standings = rows.Select(row => (Row: row, At: standing(row))).ToArray();
        var bandOf = Bands(standings.Select(item => (item.At.Score, item.At.Agreed)).ToArray());
        var ranked = standings.Select(item => (item.Row, item.At, Band: bandOf(item.At.Score, item.At.Agreed, item.At.Library)))
            .OrderByDescending(item => item.Band).ThenByDescending(item => item.At.Library).ThenByDescending(item => item.At.Played)
            .ThenByDescending(item => item.At.Votes).ThenByDescending(item => item.At.Copies)
            .ThenByDescending(item => item.At.Score).ThenBy(item => item.At.Place).ToArray();
        // Another album's copy of a song that is already listed comes after the other songs that fit as well.
        var seen = new Dictionary<(double, string), List<double?>>();
        bool Repeats(SearchStanding at, double band)
        {
            if (at.Song == null) return false;
            if (!seen.TryGetValue((band, at.Song), out var lengths)) seen[(band, at.Song)] = lengths = [];
            var known = lengths.Any(length => length is not { } seconds || at.Seconds is not { } own || Math.Abs(seconds - own) <= SameLength);
            lengths.Add(at.Seconds);
            return known && !at.Library;
        }
        // What the services agree on is the song, so only its first row gains by it.
        return ranked.Select(item => (item.Row, item.At, item.Band, Repeat: Repeats(item.At, item.Band)))
            .OrderByDescending(item => item.Repeat ? Band(item.At.Score) : item.Band).ThenByDescending(item => item.At.Library).ThenBy(item => item.Repeat)
            .Select(item => item.Row).ToList();
    }

    /// <summary>
    /// One list of several kinds, each already in order. Of rows that fit equally well, songs whose recording is known come
    /// first, then the kinds in the order given.
    /// </summary>
    internal static List<T> Together<T>(IEnumerable<IEnumerable<T>> kinds, Func<T, (double Score, bool Agreed, bool Library, bool IsSong)> standing)
    {
        var rows = kinds.SelectMany((kind, index) =>
        {
            var listed = kind.Select(row => (Row: row, At: standing(row))).ToArray();
            var bandOf = Bands(listed.Select(item => (item.At.Score, item.At.Agreed)).ToArray());
            return listed.Select(item => (item.Row, Kind: index, item.At, Band: bandOf(item.At.Score, item.At.Agreed, item.At.Library)));
        }).ToArray();
        // A song that is only here because the services agree on it scores less than its band, so it doesn't pass the artist it is by.
        var known = rows.Where(item => item.At.IsSong && item.At.Score > item.Band)
            .Select(item => (item.Band, item.At.Library)).ToHashSet();
        return rows.OrderByDescending(item => item.Band).ThenByDescending(item => item.At.Library)
            .ThenBy(item => item.At.IsSong && known.Contains((item.Band, item.At.Library)) ? -1 : item.Kind)
            .Select(item => item.Row).ToList();
    }

    /// <summary>
    /// One list of several kinds for an app that asks for them with one limit. The kinds take turns in filling each page, so
    /// none is crowded out of it, and a page keeps the order of the list.
    /// </summary>
    internal static List<T> Shared<T, TKind>(IReadOnlyList<T> rows, Func<T, TKind> kindOf, int page)
    {
        if (page <= 0 || rows.Count <= page) return [.. rows];
        var kinds = rows.Select((row, index) => (Row: row, Index: index)).GroupBy(item => kindOf(item.Row))
            .Select(kind => new Queue<(T Row, int Index)>(kind)).ToArray();
        var shared = new List<T>(rows.Count);
        while (shared.Count < rows.Count)
        {
            var picked = new List<(T Row, int Index)>(page);
            while (picked.Count < page && kinds.Any(kind => kind.Count > 0))
                foreach (var kind in kinds)
                    if (picked.Count < page && kind.TryDequeue(out var next)) picked.Add(next);
            shared.AddRange(picked.OrderBy(item => item.Index).Select(item => item.Row));
        }
        return shared;
    }
}
