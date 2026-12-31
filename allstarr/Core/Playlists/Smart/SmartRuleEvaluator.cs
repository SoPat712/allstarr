using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Playlists.Smart;

/// <summary>What Allstarr knows about one song for one listener, read from its own index and history.</summary>
public sealed record SmartSong(Song Song, string Source, string? AlbumArtist, IReadOnlyList<string> Genres, int? Year,
    DateTimeOffset? AddedAt, int PlayCount, DateTimeOffset? LastPlayed, bool Loved, DateTimeOffset? LovedAt, bool? Explicit,
    IReadOnlyList<string> Versions)
{
    public IReadOnlyList<string> Keys { get; init; } = [];
}

/// <summary>The time rules are judged at and the songs of each playlist they name, keyed the way <see cref="SmartSong.Keys"/> are.</summary>
public sealed record SmartEvaluation(DateTimeOffset Now, IReadOnlyDictionary<string, IReadOnlySet<string>> Playlists, string Seed = "");

public static class SmartRuleEvaluator
{
    public static bool Matches(SmartCriteria criteria, SmartSong song, SmartEvaluation evaluation) => criteria switch
    {
        SmartGroup { All: true } group => group.Items.All(item => Matches(item, song, evaluation)),
        SmartGroup group => group.Items.Any(item => Matches(item, song, evaluation)),
        SmartCondition condition => Matches(condition, song, evaluation),
        _ => false
    };

    private static bool Matches(SmartCondition condition, SmartSong song, SmartEvaluation evaluation)
    {
        if (condition.Field == "playlist")
        {
            var members = evaluation.Playlists.GetValueOrDefault(condition.Text!);
            var inside = members != null && song.Keys.Any(members.Contains);
            return condition.Operator == "inPlaylist" ? inside : !inside;
        }
        return SmartRules.Field(condition.Field)!.Type switch
        {
            SmartFieldType.Text when condition.Field == "artist" && condition.Operator is "is" or "isNot" =>
                IsBy(condition.Text!, song.Song) == (condition.Operator == "is"),
            SmartFieldType.Text => Text(condition, TextOf(condition.Field, song)),
            SmartFieldType.Tags => Tags(condition, condition.Field == "genre" ? song.Genres : song.Versions),
            SmartFieldType.Number => Number(condition, NumberOf(condition.Field, song)),
            SmartFieldType.Date => Date(condition, DateOf(condition.Field, song), evaluation.Now),
            SmartFieldType.Boolean => (condition.Field == "loved" ? song.Loved : song.Explicit) is { } flag
                ? (flag == condition.Flag) == (condition.Operator == "is") : condition.Operator == "isNot",
            _ => false
        };
    }

    // A song counts for every artist it credits, guests included, and for a band whose name reads like two of them.
    private static bool IsBy(string artist, Song song) => song.Artists.Append(song.Artist).Concat(FuzzyMatcher.SplitCredits(song.Artist))
        .Any(name => artist.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string? TextOf(string field, SmartSong song) => field switch
    {
        "title" => song.Song.Title,
        "artist" => string.Join(", ", song.Song.Artists.Prepend(song.Song.Artist).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)),
        "albumArtist" => song.AlbumArtist,
        "album" => song.Song.Album,
        "source" => song.Source,
        _ => null
    };

    private static double? NumberOf(string field, SmartSong song) => field switch
    {
        "year" => song.Year,
        "duration" => song.Song.Duration,
        "playCount" => song.PlayCount,
        _ => null
    };

    private static DateTimeOffset? DateOf(string field, SmartSong song) => field switch
    {
        "dateAdded" => song.AddedAt,
        "lastPlayed" => song.LastPlayed,
        "dateLoved" => song.LovedAt,
        _ => null
    };

    // A song without the fact fails a test for it, except the tests that ask for its absence: a song never played was
    // not played in the last 90 days, and a song without a genre is not rock.
    private static bool Text(SmartCondition condition, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return condition.Operator is "isNot" or "notContains";
        var text = condition.Text!;
        return condition.Operator switch
        {
            "is" => value.Equals(text, StringComparison.OrdinalIgnoreCase),
            "isNot" => !value.Equals(text, StringComparison.OrdinalIgnoreCase),
            "contains" => value.Contains(text, StringComparison.OrdinalIgnoreCase),
            "notContains" => !value.Contains(text, StringComparison.OrdinalIgnoreCase),
            "startsWith" => value.StartsWith(text, StringComparison.OrdinalIgnoreCase),
            "endsWith" => value.EndsWith(text, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool Tags(SmartCondition condition, IReadOnlyList<string> values)
    {
        var text = condition.Text!;
        return condition.Operator switch
        {
            "is" => values.Any(value => value.Equals(text, StringComparison.OrdinalIgnoreCase)),
            "isNot" => !values.Any(value => value.Equals(text, StringComparison.OrdinalIgnoreCase)),
            "contains" => values.Any(value => value.Contains(text, StringComparison.OrdinalIgnoreCase)),
            "notContains" => !values.Any(value => value.Contains(text, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static bool Number(SmartCondition condition, double? value)
    {
        if (value is not { } number) return condition.Operator == "isNot";
        return condition.Operator switch
        {
            "is" => number == condition.Number,
            "isNot" => number != condition.Number,
            "gt" => number > condition.Number,
            "lt" => number < condition.Number,
            "inTheRange" => number >= condition.Number && number <= condition.Upper,
            _ => false
        };
    }

    private static bool Date(SmartCondition condition, DateTimeOffset? value, DateTimeOffset now)
    {
        if (value is not { } date) return condition.Operator == "notInTheLast";
        return condition.Operator switch
        {
            "before" => date < condition.Date,
            "after" => date >= condition.Date!.Value.AddDays(1),
            "inTheLast" => date >= now.AddDays(-condition.Days!.Value),
            "notInTheLast" => date < now.AddDays(-condition.Days!.Value),
            "inTheRange" => date >= condition.Date && date < condition.UpperDate!.Value.AddDays(1),
            _ => false
        };
    }

    /// <summary>Orders matching songs; missing values sort last whichever way, and random is steady for one seed.</summary>
    public static IEnumerable<SmartSong> Order(IEnumerable<SmartSong> songs, IReadOnlyList<(string Field, bool Descending)> sort, string seed)
    {
        IOrderedEnumerable<SmartSong>? ordered = null;
        foreach (var (field, descending) in sort)
        {
            Func<SmartSong, object?> key = field switch
            {
                "random" => song => Random(seed, song.Song.Id),
                _ when SmartRules.Field(field)!.Type == SmartFieldType.Text => song => TextOf(field, song)?.ToLowerInvariant(),
                _ when SmartRules.Field(field)!.Type == SmartFieldType.Date => song => DateOf(field, song)?.UtcTicks,
                _ => song => NumberOf(field, song)
            };
            Func<SmartSong, bool> missing = song => key(song) is null;
            ordered = ordered == null ? songs.OrderBy(missing) : ordered.ThenBy(missing);
            ordered = descending ? ordered.ThenByDescending(key, Comparer<object?>.Default) : ordered.ThenBy(key, Comparer<object?>.Default);
        }
        return (ordered ?? songs.OrderBy(song => 0)).ThenBy(song => song.Song.Id, StringComparer.Ordinal);
    }

    private static ulong Random(string seed, string id) =>
        BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(seed + ":" + id)), 0);

    /// <summary>
    /// Tests on library columns that SQLite can apply before songs are read, taken from the top group only when every
    /// rule there must hold. A library song they drop would fail the same rule in memory, so the result is the same.
    /// </summary>
    public static IQueryable<LibraryTrackRecord> PushDown(IQueryable<LibraryTrackRecord> tracks, SmartCriteria criteria, DateTimeOffset now)
    {
        if (criteria is not SmartGroup { All: true } group) return tracks;
        foreach (var condition in group.Items.OfType<SmartCondition>())
            if (Filter(condition, now) is { } filter) tracks = tracks.Where(filter);
        return tracks;
    }

    private static Expression<Func<LibraryTrackRecord, bool>>? Filter(SmartCondition condition, DateTimeOffset now)
    {
        switch (condition.Field, condition.Operator)
        {
            case ("year", "is"): { var value = condition.Number; return track => track.Year == value; }
            case ("year", "gt"): { var value = condition.Number; return track => track.Year > value; }
            case ("year", "lt"): { var value = condition.Number; return track => track.Year < value; }
            case ("year", "inTheRange"): { var (low, high) = (condition.Number, condition.Upper); return track => track.Year >= low && track.Year <= high; }
            case ("duration", "gt"): { var value = (long)(condition.Number!.Value * 1000); return track => track.DurationMilliseconds > value; }
            case ("duration", "lt"): { var value = (long)Math.Ceiling(condition.Number!.Value * 1000); return track => track.DurationMilliseconds < value; }
            case ("dateAdded", "before"): { var value = condition.Date; return track => track.AddedAt < value; }
            case ("dateAdded", "after"): { var value = condition.Date!.Value.AddDays(1); return track => track.AddedAt >= value; }
            case ("dateAdded", "inTheLast"): { var value = now.AddDays(-condition.Days!.Value); return track => track.AddedAt >= value; }
            default: return null;
        }
    }
}
