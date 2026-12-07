using System.Text.RegularExpressions;
using allstarr.Models.Domain;

namespace allstarr.Core.Music;

/// <summary>
/// Christmas and other seasonal songs carry ordinary styles, so without a rule they turn up in mixes in July. A song is
/// seasonal by the listener's own mark first, then a holiday style, then a whole phrase in its title or album.
/// </summary>
internal static partial class HolidaySongs
{
    internal static readonly string[] Styles = ["christmas", "holiday", "xmas", "christmas music", "holiday music", "hanukkah", "kwanzaa", "navidad"];

    // Whole phrases only. The bare word "holiday" is left out because it names ordinary songs and people.
    private static readonly string[] Phrases =
    [
        "christmas", "xmas", "x-mas", "navidad", "noel", "noël", "hanukkah", "chanukah", "kwanzaa", "yuletide", "yule",
        "jingle bell", "jingle bells", "jingle bell rock", "silent night", "holy night", "o holy night", "deck the halls",
        "white christmas", "santa claus", "santa baby", "rudolph", "frosty the snowman", "sleigh ride", "sleigh bells",
        "let it snow", "winter wonderland", "mistletoe", "feliz navidad", "little drummer boy", "joy to the world",
        "o come all ye faithful", "away in a manger", "hark the herald", "the first noel", "we wish you a merry",
        "merry christmas", "happy holidays", "holiday album", "holiday songs", "holiday classics", "nutcracker",
        "auld lang syne", "god rest ye merry", "o christmas tree", "carol of the bells", "twelve days of", "weihnacht",
        "stille nacht", "petit papa noël"
    ];

    // People whose names hold a seasonal word; removed before the title is read.
    private static readonly string[] Names = ["billie holiday", "noel gallagher", "mike christmas", "noel coward", "noël coward"];

    internal static bool Seasonal(Song song, IEnumerable<string> tags, IReadOnlyDictionary<string, bool>? marks = null)
    {
        if (marks != null && PersonalMixRules.IdentityKeys(song).Select(key => marks.TryGetValue(key, out var mark) ? (bool?)mark : null)
            .FirstOrDefault(mark => mark != null) is { } marked) return marked;
        var artists = song.Artists.Append(song.Artist).Where(name => !string.IsNullOrWhiteSpace(name)).Select(Clean).ToArray();
        if (tags.Concat(song.Genres).Append(song.Genre).OfType<string>().Select(Clean)
            .Any(tag => Styles.Contains(tag) && !artists.Contains(tag) && tag != Clean(song.Title))) return true;
        return Phrased(song.Title, artists) || !string.IsNullOrWhiteSpace(song.Album) && Phrased(song.Album, artists);
    }

    private static bool Phrased(string text, IReadOnlyList<string> artists)
    {
        var value = " " + Credits().Replace(Clean(text), " ") + " ";
        foreach (var name in artists.Concat(Names).Where(name => name.Length > 0)) value = value.Replace(" " + name + " ", " ", StringComparison.Ordinal);
        return Phrases.Any(phrase => value.Contains(" " + phrase + " ", StringComparison.Ordinal));
    }

    private static string Clean(string value) => Spaces().Replace(Punctuation().Replace(value.Trim().ToLowerInvariant(), " "), " ").Trim();

    /// <summary>15 November to 6 January in the listener's own calendar, across the new year.</summary>
    internal static bool InSeason(DateTimeOffset now, string? timeZoneId)
    {
        var zone = TimeZoneInfo.Utc;
        try { if (!string.IsNullOrWhiteSpace(timeZoneId)) zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        var local = TimeZoneInfo.ConvertTime(now, zone);
        return local.Month == 12 || local.Month == 11 && local.Day >= 15 || local.Month == 1 && local.Day <= 6;
    }

    [GeneratedRegex(@"\b(feat|ft|featuring)\b.*$")]
    private static partial Regex Credits();
    [GeneratedRegex(@"[^\p{L}\p{N}\-]+")]
    private static partial Regex Punctuation();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
