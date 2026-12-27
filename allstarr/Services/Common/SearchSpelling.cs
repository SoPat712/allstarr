using allstarr.Models.Domain;

namespace allstarr.Services.Common;

/// <summary>
/// What the services took a misspelt search for. Each of them corrects "olivia rodrgio" in its own way, and the songs they
/// answer with say how: a typed word is corrected to one that is a letter or two away when more services have that one at the
/// top of their answer. A word that was typed right is there itself, so it is never corrected.
/// </summary>
internal static class SearchSpelling
{
    /// <summary>How many songs, albums and artists of each service's answer are read, in the service's own order.</summary>
    private const int Read = 5;
    private const int ShortestWord = 3;
    // Of a service that nobody can confirm, this many of its rows have to agree.
    private const int RowsOfOneService = 3;

    /// <summary>The names at the top of one service's answer. The lists must still be in the service's own order.</summary>
    internal static IReadOnlyList<string> TopNames(IReadOnlyList<Song> songs, IReadOnlyList<Album> albums, IReadOnlyList<Artist> artists) =>
        [.. songs.Take(Read).Select(song => song.Title + " " + SearchRelevanceRanker.Credits(song)),
            .. albums.Take(Read).Select(album => album.Title + " " + album.Artist), .. artists.Take(Read).Select(artist => artist.Name)];

    /// <param name="answers">The top names of each service that answered; sources of one catalogue count once.</param>
    /// <returns>The corrected search, or null when nothing needed correcting.</returns>
    internal static string? Agreed(string query, IEnumerable<(string Catalogue, IReadOnlyList<string> TopNames)> answers)
    {
        var services = answers.GroupBy(answer => answer.Catalogue, StringComparer.Ordinal)
            .Select(service => service.SelectMany(answer => answer.TopNames).Select(name =>
                FuzzyMatcher.NormalizeForMatching(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)).ToArray())
            .Where(rows => rows.Length > 0).ToArray();
        if (services.Length == 0) return null;
        // How many rows of each service have the word.
        var rowsWith = services.Select(rows => rows.SelectMany(words => words).GroupBy(word => word, StringComparer.Ordinal)
            .ToDictionary(word => word.Key, word => word.Count(), StringComparer.Ordinal)).ToArray();
        var typed = FuzzyMatcher.NormalizeForMatching(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var corrected = typed.Select(word => Correct(word, rowsWith) ?? word).ToArray();
        return corrected.SequenceEqual(typed, StringComparer.Ordinal) ? null : string.Join(' ', corrected);
    }

    private static string? Correct(string word, IReadOnlyList<Dictionary<string, int>> services)
    {
        if (word.Length < ShortestWord || word.All(char.IsDigit)) return null;
        var asTyped = services.Count(words => words.ContainsKey(word));
        var allowed = word.Length < 8 ? 1 : 2;
        // Somebody still typing means a longer word, not a shorter one with another ending.
        var best = services.SelectMany(words => words.Keys).Where(other => other != word && Math.Abs(other.Length - word.Length) <= allowed &&
                Edits(word, other, allowed) <= allowed)
            .GroupBy(other => other, StringComparer.Ordinal).Select(other => (Word: other.Key, Votes: other.Count()))
            .OrderByDescending(other => other.Votes).ThenBy(other => Edits(word, other.Word, allowed)).ThenBy(other => other.Word, StringComparer.Ordinal)
            .FirstOrDefault();
        if (best.Votes <= asTyped) return null;
        var agreed = services.Count == 1 ? services[0][best.Word] >= RowsOfOneService : best.Votes >= 2;
        // Three letters are a letter away from a great many words.
        return agreed && (word.Length > ShortestWord || asTyped == 0 && best.Votes * 2 > services.Count) ? best.Word : null;
    }

    /// <summary>Letters added, left out, replaced or swapped with their neighbour; anything above the limit is one more than it.</summary>
    internal static int Edits(string left, string right, int limit)
    {
        if (Math.Abs(left.Length - right.Length) > limit) return limit + 1;
        var (before, last, row) = (new int[right.Length + 1], new int[right.Length + 1], new int[right.Length + 1]);
        for (var column = 0; column <= right.Length; column++) last[column] = column;
        for (var line = 1; line <= left.Length; line++)
        {
            row[0] = line;
            var least = line;
            for (var column = 1; column <= right.Length; column++)
            {
                var edits = Math.Min(Math.Min(last[column], row[column - 1]) + 1, last[column - 1] + (left[line - 1] == right[column - 1] ? 0 : 1));
                if (line > 1 && column > 1 && left[line - 1] == right[column - 2] && left[line - 2] == right[column - 1])
                    edits = Math.Min(edits, before[column - 2] + 1);
                row[column] = edits;
                least = Math.Min(least, edits);
            }
            if (least > limit) return limit + 1;
            (before, last, row) = (last, row, before);
        }
        return Math.Min(last[right.Length], limit + 1);
    }
}
