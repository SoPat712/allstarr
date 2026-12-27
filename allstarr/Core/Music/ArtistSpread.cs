using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// Keeps a ranked list of songs from playing one artist again and again: no two songs in a row by one artist while
/// somebody else is left, and only a few by each in the first stretch. Everything else keeps its order.
/// </summary>
internal static class ArtistSpread
{
    internal const int Stretch = 20, StretchLimit = 3;

    /// <param name="ranked">The songs, best first.</param>
    /// <param name="artist">The artist credited for a song.</param>
    /// <param name="before">The artists of the songs that play right before these, the last one last.</param>
    internal static IReadOnlyList<T> Order<T>(IReadOnlyList<T> ranked, Func<T, string?> artist, IReadOnlyList<string?>? before = null)
    {
        var left = ranked.Select(item => (Item: item, Artist: Lead(artist(item)))).ToList();
        var played = (before ?? []).Select(Lead).ToList();
        var counts = played.GroupBy(name => name).ToDictionary(group => group.Key, group => group.Count());
        var remaining = left.GroupBy(item => item.Artist).ToDictionary(group => group.Key, group => group.Count());
        var last = played.LastOrDefault();
        var result = new List<T>(left.Count);
        while (left.Count > 0)
        {
            // An artist with more than half of what is left has to come now, or their songs end up in one run at the end.
            var next = left.FindIndex(item => item.Artist != last && remaining[item.Artist] * 2 > left.Count);
            if (next < 0 && played.Count < Stretch) next = left.FindIndex(item => item.Artist != last && counts.GetValueOrDefault(item.Artist) < StretchLimit);
            if (next < 0) next = left.FindIndex(item => item.Artist != last);
            if (next < 0) next = 0;
            var (chosen, name) = left[next];
            left.RemoveAt(next);
            remaining[name]--;
            counts[name] = counts.GetValueOrDefault(name) + 1;
            // A song without an artist is nobody's second.
            last = name.Length == 0 ? null : name;
            played.Add(name);
            result.Add(chosen);
        }
        return result;
    }

    private static string Lead(string? credited) => FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(credited).FirstOrDefault() ?? "");
}
