using allstarr.Models.Domain;

namespace allstarr.Core.Music;

public sealed record MixReadiness(bool Ready, string Message);
internal sealed record MixCandidate(Song Song, IReadOnlyDictionary<string, double> Tags, int Plays, int RecentPlays,
    DateTimeOffset? LastPlayed, bool EarlySkipped, string Source, double Score, DateTimeOffset? ReleasedAt = null,
    bool Heard = false, bool Loved = false, int NinetyPlays = 0, bool ProviderFilled = false,
    string? RelatedTo = null, string? EvidenceTag = null, string? EvidenceSource = null, string? ReleaseKey = null, bool Less = false, string[]? ChartTags = null,
    bool PlaybackQualified = true);

internal static class PersonalMixRules
{
    // Qualified completed plays include enabled imports.
    internal const int RepeatPlays = MixRecipes.RecentDays, TopSongs = 300;
    internal const int SkipDays = MixRecipes.RecentDays, RefreshMinutes = 15, ReleaseDays = MixRecipes.ReleaseDays;
    internal const string TimeOfDay = "time-of-day", OnThisDay = "on-this-day", YourYear = "your-year", TogetherPrefix = "together-";
    internal static readonly string[] Kinds = ["on-repeat", "rewind", "release-radar", "discover-weekly", "daily-1", "daily-2", "daily-3", "daily-4",
        TimeOfDay, OnThisDay, YourYear, .. PersonalMixMoods.Kinds];
    /// <summary>Mixes built from when the listener played: the hour, this week in an earlier year, or the year so far.</summary>
    internal static readonly string[] TimeKinds = [TimeOfDay, OnThisDay, YourYear];
    internal static bool IsTogether(string kind) => kind.StartsWith(TogetherPrefix, StringComparison.Ordinal);
    internal static string Together(Guid partner) => TogetherPrefix + partner.ToString("N");
    internal static string Name(string kind, string? style = null)
    {
        // A shared mix is named for the other listener, so it can't be taken for one of the listener's own Blends.
        if (IsTogether(kind)) return string.IsNullOrWhiteSpace(style) ? "Together" : "Together with " + style.Trim();
        if (kind == TimeOfDay) return style switch
        { "morning" => "Your Mornings", "afternoon" => "Your Afternoons", "evening" => "Your Evenings", "late night" => "Your Late Nights", _ => "Right Now" };
        if (kind == OnThisDay) return string.IsNullOrWhiteSpace(style) ? "This Week Back Then" : "This Week in " + style;
        if (kind == YourYear) return string.IsNullOrWhiteSpace(style) ? "Your Year" : "Your " + style;
        if (kind.StartsWith("daily-", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(style)) return "Blend " + kind[^1];
            var label = style.Trim().Equals("r&b", StringComparison.OrdinalIgnoreCase) ? "R&B"
                : style.Trim().Equals("edm", StringComparison.OrdinalIgnoreCase) ? "EDM"
                : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(style.Trim());
            if (label.StartsWith("Uk ", StringComparison.Ordinal)) label = "UK" + label[2..];
            return label + " Blend";
        }
        return PersonalMixMoods.Kinds.Contains(kind) ? char.ToUpperInvariant(kind[0]) + kind[1..] + " Mix" : kind switch
        { "on-repeat" => "Heavy Rotation", "rewind" => "Long Lost", "release-radar" => "Just Dropped", _ => "Uncharted" };
    }
    internal static string Cron(string kind) => PersonalMixMoods.Kinds.Contains(kind) ? "0 5 * * 1" : kind switch
    { "release-radar" => "0 5 * * 5", "discover-weekly" or "rewind" => "0 5 * * 1", TimeOfDay => "0 5,12,17,22 * * *", _ => "0 5 * * *" };

    /// <summary>The part of the day an hour belongs to; each part's mix is rebuilt as it begins.</summary>
    internal static string Daypart(int hour) => hour is >= 5 and < 12 ? "morning" : hour is >= 12 and < 17 ? "afternoon" : hour is >= 17 and < 22 ? "evening" : "late night";

    internal static IReadOnlyList<MixCandidate> Select(string kind, IReadOnlyList<MixCandidate> candidates,
        DateTimeOffset now, IReadOnlyCollection<string> previous, int? length = null, SeedMixDiagnostics? diagnostics = null, int? selectionLimit = null, bool includeUnqualified = false)
    {
        using var phase = diagnostics?.Phase("select");
        diagnostics?.Reset("eligible", "artist-checked", "artist-kept", "selected");
        var recipe = MixRecipes.For(kind);
        IEnumerable<MixCandidate> rows = candidates.Where(item => !item.EarlySkipped).DistinctBy(item => Key(item.Song)).Where(item => kind switch
        {
            "on-repeat" => item.RecentPlays > 0 || item.NinetyPlays > 0,
            "rewind" => LongLost(item, now),
            "discover-weekly" => !item.Heard && !item.Loved && item.Plays == 0 && !IdentityKeys(item.Song).Any(previous.Contains),
            "release-radar" => item.ReleasedAt >= now.AddDays(-recipe.WindowDays) && item.ReleasedAt <= now,
            _ => true
        }).OrderBy(item => kind == "discover-weekly" || PersonalMixMoods.Kinds.Contains(kind) ? !item.Song.IsLocal : kind == "custom" && item.ProviderFilled)
            .ThenBy(item => item.Less)
            .ThenBy(item => kind.StartsWith("daily-", StringComparison.Ordinal) && item.Plays == 0 && !item.Loved)
            .ThenBy(item => kind == "on-repeat" && item.RecentPlays == 0 ? 1 : 0)
            .ThenByDescending(item => kind == "release-radar" ? item.ReleasedAt : null)
            .ThenByDescending(item => kind == "on-repeat" ? item.RecentPlays > 0 ? item.RecentPlays : item.NinetyPlays : kind == "custom" || kind == "release-radar" || IsTogether(kind) ? 0 : item.Plays)
            .ThenByDescending(item => kind == "custom" || IsTogether(kind) || TimeKinds.Contains(kind) ? item.Score : 0)
            .ThenBy(item => item.ReleaseKey, StringComparer.Ordinal)
            .ThenBy(item => kind == "release-radar" ? item.Song.Track ?? int.MaxValue : 0).ThenBy(item => item.Song.Id, StringComparer.Ordinal);
        if (diagnostics != null)
        {
            rows = rows.ToArray();
            foreach (var row in rows.Where(row => includeUnqualified || row.PlaybackQualified)) diagnostics.Count(row.Source, "eligible");
        }
        if (kind == "custom") rows = CustomOrder(rows, length ?? recipe.Target);
        var selected = new List<MixCandidate>();
        var artists = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var fills = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var releases = new HashSet<string>(StringComparer.Ordinal);
        var familiar = 0; var fresh = 0;
        foreach (var row in rows)
        {
            if (!includeUnqualified && !row.PlaybackQualified) continue;
            var known = row.Plays > 0 || row.Loved;
            if (kind.StartsWith("daily-", StringComparison.Ordinal) && (known ? familiar : fresh) >= recipe.Target / 2) continue;
            var names = row.Song.Artists.Append(row.Song.Artist).Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            diagnostics?.Count(row.Source, "artist-checked");
            if (names.Any(name => artists.GetValueOrDefault(name) >= recipe.ArtistLimit ||
                kind == "custom" && row.ProviderFilled && fills.GetValueOrDefault(name) >= 2)) continue;
            diagnostics?.Count(row.Source, "artist-kept");
            if (kind == "release-radar" && row.ReleaseKey != null && !releases.Add(row.ReleaseKey)) continue;
            selected.Add(row);
            diagnostics?.Count(row.Source, "selected");
            foreach (var name in names)
            {
                artists[name] = artists.GetValueOrDefault(name) + 1;
                if (row.ProviderFilled) fills[name] = fills.GetValueOrDefault(name) + 1;
            }
            if (known) familiar++; else fresh++;
            if (selected.Count == (selectionLimit ?? length ?? recipe.Target)) break;
        }
        diagnostics?.Selected(candidates, selected, length ?? recipe.Target);
        return selected;
    }

    /// <summary>
    /// Long Lost: songs played often that have gone quiet, and hearted songs played before but not for as long. A heart
    /// stands in for the play count, never for the gap.
    /// </summary>
    internal static bool LongLost(MixCandidate item, DateTimeOffset now) =>
        (item.Plays >= MixRecipes.LostPlays || item.Loved && item.Plays > 0) && item.LastPlayed <= now.AddMonths(-MixRecipes.LostMonths);

    private static IEnumerable<MixCandidate> CustomOrder(IEnumerable<MixCandidate> rows, int length)
    {
        var ranked = rows.ToArray();
        var sources = ranked.Where(row => row.Source != "audiomuse" && row.RelatedTo != null)
            .GroupBy(row => row.Source).Select(group => new Queue<MixCandidate>(group.OrderByDescending(SeedArtist)))
            .OrderByDescending(source => SeedArtist(source.Peek())).ThenBy(source => source.Peek().Source, StringComparer.Ordinal).ToArray();
        using var primary = Interleave().GetEnumerator();
        using var sound = ranked.Where(row => row.Source == "audiomuse").OrderByDescending(row => row.RelatedTo != null).GetEnumerator();
        var count = 0; var sounds = 0;
        while (primary.MoveNext())
        {
            yield return primary.Current;
            if (++count % 2 == 0 && sounds < length * 2 / 5 && sound.MoveNext()) { sounds++; yield return sound.Current; }
        }
        while (sound.MoveNext()) yield return sound.Current;
        foreach (var row in ranked.Where(row => row.Source != "audiomuse" && row.RelatedTo == null)) yield return row;

        static bool SeedArtist(MixCandidate row) => row.Song.Artists.Append(row.Song.Artist)
            .Any(artist => string.Equals(artist.Trim(), row.RelatedTo, StringComparison.OrdinalIgnoreCase));

        IEnumerable<MixCandidate> Interleave()
        {
            while (sources.Any(source => source.Count > 0))
                foreach (var source in sources)
                    if (source.TryDequeue(out var row)) yield return row;
        }
    }

    internal static string Key(Song song) => song.CanonicalRecordingId?.ToString("D") ?? song.Id;
    internal static IEnumerable<string> IdentityKeys(Song song) => new[] { Key(song), song.Id,
        "isrc:" + song.Isrc?.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant(),
        "track:" + allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(song.Title) + ":" + allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(song.Artist) }
        .Where(key => key != "isrc:");
}
