using allstarr.Core.Intelligence;
using allstarr.Models.Domain;

namespace allstarr.Core.Music;

public sealed partial class PersonalMixService
{
    private sealed record TimePick(IReadOnlyList<MixCandidate> Pool, string? Style, string? Waiting);

    private static TimeZoneInfo Zone(string? id)
    {
        try { return string.IsNullOrWhiteSpace(id) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    /// <summary>
    /// Pools for the mixes built from when the listener played. Each candidate's play count is replaced by its plays in
    /// that window, so the usual order and the reasons read from it.
    /// </summary>
    private TimePick TimePool(string kind, IReadOnlyList<MixCandidate> candidates, IReadOnlyList<ListeningEventRecord> completed,
        string? timeZoneId, GenerationInputs inputs)
    {
        var zone = Zone(timeZoneId);
        var now = TimeZoneInfo.ConvertTime(clock.UtcNow, zone);
        DateTime Local(ListeningEventRecord play) => TimeZoneInfo.ConvertTime(play.ListenedAt!.Value, zone).DateTime;
        var plays = completed.Where(play => play.ListenedAt != null && play.ListenedAt <= clock.UtcNow).ToArray();
        if (kind == PersonalMixRules.TimeOfDay)
        {
            var part = PersonalMixRules.Daypart(now.Hour);
            var recent = plays.Where(play => play.ListenedAt >= clock.UtcNow.AddDays(-MixRecipes.RotationDays)).ToArray();
            var scope = recent.Count(play => PersonalMixRules.Daypart(Local(play).Hour) == part) >= MixRecipes.DaypartPlays ? recent : plays;
            var inPart = Counts(candidates, scope.Where(play => PersonalMixRules.Daypart(Local(play).Hour) == part), inputs);
            var all = Counts(candidates, scope, inputs);
            // A song played at every hour says less about this hour than one played mostly now.
            return new(candidates.Where(row => inPart.GetValueOrDefault(row.Song.Id) > 0).Select(row =>
            {
                var count = inPart[row.Song.Id];
                return row with { Plays = count, Score = count * (double)count / Math.Max(1, all.GetValueOrDefault(row.Song.Id)) };
            }).ToArray(), part, "Play more at this time of day to fill this mix.");
        }
        if (kind == PersonalMixRules.OnThisDay)
        {
            var today = DateOnly.FromDateTime(now.DateTime);
            var years = new Dictionary<int, List<ListeningEventRecord>>();
            foreach (var play in plays)
            {
                var day = DateOnly.FromDateTime(Local(play));
                // The week can cross the new year, so the year it belongs to is the one whose same day is nearest.
                foreach (var year in new[] { day.Year - 1, day.Year, day.Year + 1 })
                    if (year < today.Year && Math.Abs(day.DayNumber - SameDay(today, year).DayNumber) <= 3)
                    {
                        if (!years.TryGetValue(year, out var list)) years[year] = list = [];
                        list.Add(play);
                        break;
                    }
            }
            var chosen = years.Select(item => (Year: item.Key, Counts: Counts(candidates, item.Value, inputs)))
                .Where(item => item.Counts.Count >= MixRecipes.TimeReady)
                .OrderByDescending(item => item.Counts.Count).ThenByDescending(item => item.Year).FirstOrDefault();
            if (chosen.Counts == null) return new([], null, "Not enough listening from this week in earlier years yet.");
            return new(candidates.Where(row => chosen.Counts.ContainsKey(row.Song.Id))
                .Select(row => row with { Plays = chosen.Counts[row.Song.Id], Score = chosen.Counts[row.Song.Id] }).ToArray(),
                chosen.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), null);
        }
        var summed = now.Month == 12 ? now.Year : now.Year - 1;
        var counts = Counts(candidates, plays.Where(play => Local(play).Year == summed), inputs);
        var label = summed.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(candidates.Where(row => counts.ContainsKey(row.Song.Id))
            .Select(row => row with { Plays = counts[row.Song.Id], Score = counts[row.Song.Id] }).ToArray(), label,
            $"Not enough listening in {label} yet.");
    }

    /// <summary>
    /// History songs the time mixes may need beyond the usual most-played and long-lost ones: this part of the day,
    /// this week in earlier years, and the year being summed up.
    /// </summary>
    private IEnumerable<IGrouping<string, ListeningEventRecord>> TimeHistory(IReadOnlyList<IGrouping<string, ListeningEventRecord>> history, string? timeZoneId)
    {
        var zone = Zone(timeZoneId);
        var now = TimeZoneInfo.ConvertTime(clock.UtcNow, zone);
        var today = DateOnly.FromDateTime(now.DateTime);
        var part = PersonalMixRules.Daypart(now.Hour);
        var year = now.Month == 12 ? now.Year : now.Year - 1;
        DateTime Local(ListeningEventRecord play) => TimeZoneInfo.ConvertTime(play.ListenedAt!.Value, zone).DateTime;
        IEnumerable<IGrouping<string, ListeningEventRecord>> Top(Func<ListeningEventRecord, bool> wanted) => history
            .Select(group => (Group: group, Count: group.Count(play => play.ListenedAt != null && wanted(play)))).Where(item => item.Count > 0)
            .OrderByDescending(item => item.Count).ThenBy(item => item.Group.Key, StringComparer.Ordinal).Take(100).Select(item => item.Group);
        return Top(play => PersonalMixRules.Daypart(Local(play).Hour) == part)
            .Concat(Top(play => Local(play) is var local && local.Year < today.Year &&
                Math.Abs(DateOnly.FromDateTime(local).DayNumber - SameDay(today, local.Year).DayNumber) <= 3))
            .Concat(Top(play => Local(play).Year == year));
    }

    private static DateOnly SameDay(DateOnly day, int year) =>
        new(year, day.Month, Math.Min(day.Day, DateTime.DaysInMonth(year, day.Month)));

    /// <summary>Completed plays of each candidate among the given plays, matched the way a candidate's own plays are.</summary>
    private static Dictionary<string, int> Counts(IReadOnlyList<MixCandidate> candidates, IEnumerable<ListeningEventRecord> plays, GenerationInputs? inputs = null)
    {
        var byKey = plays.SelectMany(play => PersonalMixRules.IdentityKeys(new Song
        {
            Id = play.TrackReference,
            CanonicalRecordingId = play.CanonicalRecordingId,
            Title = play.Title ?? "",
            Artist = play.Artist ?? "",
            Isrc = play.Isrc
        }).Select(key => (Key: key, Play: play.Id))).GroupBy(item => item.Key).ToDictionary(group => group.Key, group => group.Select(item => item.Play).ToArray());
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in candidates)
        {
            var count = PersonalMixRules.IdentityKeys(row.Song).Concat(inputs?.HistoryReferences.GetValueOrDefault(row.Song.Id) ?? [])
                .SelectMany(key => byKey.GetValueOrDefault(key) ?? []).Distinct().Count();
            if (count > 0) result[row.Song.Id] = count;
        }
        return result;
    }

    /// <summary>
    /// A mix for two listeners who both agreed: songs both play, then each one's favourites by the artists they share,
    /// one from each in turn. Each song carries whose pick it is.
    /// </summary>
    private (TimePick Pick, IReadOnlyDictionary<string, string> Labels) TogetherPool(string kind, IReadOnlyList<MixCandidate> candidates,
        IReadOnlyList<ListeningEventRecord> completed, GenerationInputs inputs)
    {
        if (!inputs.Partners.TryGetValue(kind, out var partner))
            return (new TimePick([], inputs.PartnerNames.GetValueOrDefault(kind), inputs.PartnerNames.TryGetValue(kind, out var waiting)
                ? $"Waiting for {waiting} to share too." : "Waiting for the other listener to share too."), new Dictionary<string, string>());
        var since = clock.UtcNow.AddDays(-MixRecipes.TogetherDays);
        var mine = completed.Where(play => play.ListenedAt >= since).ToArray();
        var theirs = partner.Events.Where(play => play.ListenedAt >= since).ToArray();
        var myCounts = Counts(candidates, mine, inputs);
        var theirCounts = Counts(candidates, theirs);
        var shared = mine.Select(play => play.Artist).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        shared.IntersectWith(theirs.Select(play => play.Artist).OfType<string>());
        bool Shared(MixCandidate row) => row.Song.Artists.Append(row.Song.Artist).Any(shared.Contains);
        var both = candidates.Where(row => myCounts.ContainsKey(row.Song.Id) && theirCounts.ContainsKey(row.Song.Id))
            .OrderByDescending(row => Math.Min(myCounts[row.Song.Id], theirCounts[row.Song.Id]))
            .ThenByDescending(row => myCounts[row.Song.Id] + theirCounts[row.Song.Id]).ThenBy(row => row.Song.Id, StringComparer.Ordinal).ToArray();
        var my = new Queue<MixCandidate>(candidates.Where(row => myCounts.ContainsKey(row.Song.Id) && !theirCounts.ContainsKey(row.Song.Id) && Shared(row))
            .OrderByDescending(row => myCounts[row.Song.Id]).ThenBy(row => row.Song.Id, StringComparer.Ordinal));
        var their = new Queue<MixCandidate>(candidates.Where(row => theirCounts.ContainsKey(row.Song.Id) && !myCounts.ContainsKey(row.Song.Id) && Shared(row))
            .OrderByDescending(row => theirCounts[row.Song.Id]).ThenBy(row => row.Song.Id, StringComparer.Ordinal));
        var name = partner.User.DisplayName;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<MixCandidate>();
        foreach (var row in both.Take(MixRecipes.For(kind).Target * 2 / 5)) { order.Add(row); labels[row.Song.Id] = "You both play this"; }
        while (my.Count > 0 || their.Count > 0)
        {
            if (my.TryDequeue(out var pick)) { order.Add(pick); labels[pick.Song.Id] = "Your pick"; }
            if (their.TryDequeue(out pick)) { order.Add(pick); labels[pick.Song.Id] = name + "'s pick"; }
        }
        return (new TimePick(order.Select((row, index) => row with { Score = order.Count - index }).ToArray(), name, null), labels);
    }
}
