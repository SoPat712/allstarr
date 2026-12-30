using allstarr.Models.Domain;

namespace allstarr.Core.Music;

public sealed record MixReadiness(bool Ready, string Message);
internal sealed record MixCandidate(Song Song, IReadOnlyDictionary<string, double> Tags, int Plays, int RecentPlays,
    DateTimeOffset? LastPlayed, bool EarlySkipped, string Source, double Score, DateTimeOffset? ReleasedAt = null,
    bool Heard = false, bool Loved = false, int NinetyPlays = 0, bool ProviderFilled = false,
    string? RelatedTo = null, string? EvidenceTag = null, string? EvidenceSource = null, string? ReleaseKey = null, bool Less = false, string[]? ChartTags = null,
    bool PlaybackQualified = true, bool More = false, bool ClearMood = false);

/// <summary>
/// What makes one listener's mix differ from day to day while it stays the same within a day: the listener and local
/// date blends are drawn with, the week that decides which played artist leads Uncharted, when Uncharted last offered a
/// song (by identity key), and the songs that keep their places because the mix was already made for this day or week.
/// </summary>
internal sealed record MixDraw(string Day, int Week, IReadOnlyDictionary<string, DateTimeOffset> Offered, IReadOnlyList<string> Keep);

internal static class PersonalMixRules
{
    // Qualified completed plays include enabled imports.
    internal const int RepeatPlays = MixRecipes.RecentDays, TopSongs = 300;
    internal const int SkipDays = MixRecipes.RecentDays, RefreshMinutes = 15, ReleaseDays = MixRecipes.ReleaseDays;
    internal const string TimeOfDay = "time-of-day", OnThisDay = "on-this-day", YourYear = "your-year", TogetherPrefix = "together-";
    internal static readonly string[] Kinds = ["on-repeat", "rewind", "release-radar", "discover-weekly", "daily-1", "daily-2", "daily-3", "daily-4",
        TimeOfDay, OnThisDay, YourYear, .. PersonalMixMoods.Kinds];
    /// <summary>What every listener's apps show until the listener chooses for themselves.</summary>
    internal static readonly string[] InAppsFromStart = ["daily-1", "daily-2", "discover-weekly", "release-radar"];
    /// <summary>Mixes built from when the listener played: the hour, this week in an earlier year, or the year so far.</summary>
    internal static readonly string[] TimeKinds = [TimeOfDay, OnThisDay, YourYear];
    internal static bool IsTogether(string kind) => kind.StartsWith(TogetherPrefix, StringComparison.Ordinal);
    /// <summary>Whether apps list the mix as a playlist. One that found no songs yet would only be an empty playlist.</summary>
    internal static bool ListedInApps(PersonalMix mix) => mix is { Added: true, Generation: > 0, Songs.Count: > 0 };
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

    internal static bool IsBlend(string kind) => kind.StartsWith("daily-", StringComparison.Ordinal);

    internal static IReadOnlyList<MixCandidate> Select(string kind, IReadOnlyList<MixCandidate> candidates,
        DateTimeOffset now, IReadOnlyCollection<string> previous, int? length = null, SeedMixDiagnostics? diagnostics = null, int? selectionLimit = null, bool includeUnqualified = false,
        MixDraw? draw = null)
    {
        using var phase = diagnostics?.Phase("select");
        diagnostics?.Reset("eligible", "artist-checked", "artist-kept", "selected");
        var recipe = MixRecipes.For(kind);
        var (blend, discover, mood) = (IsBlend(kind), kind == "discover-weekly", PersonalMixMoods.Kinds.Contains(kind));
        DateTimeOffset? Offered(MixCandidate item) => !discover || draw is not { Offered.Count: > 0 } ? null
            : IdentityKeys(item.Song).Select(key => draw.Offered.TryGetValue(key, out var at) ? (DateTimeOffset?)at : null).Max();
        // Taste picks between releases of one day, never between the tracks of one release.
        var releaseScores = kind != "release-radar" ? null : candidates.GroupBy(item => item.ReleaseKey ?? item.Song.Id)
            .ToDictionary(group => group.Key, group => group.Max(item => item.Score));
        var ranked = candidates.Where(item => !item.EarlySkipped).DistinctBy(item => Key(item.Song)).Where(item => kind switch
        {
            "on-repeat" => item.RecentPlays > 0 || item.NinetyPlays > 0,
            "rewind" => LongLost(item, now),
            "discover-weekly" => !item.Heard && !item.Loved && item.Plays == 0 && !IdentityKeys(item.Song).Any(previous.Contains),
            "release-radar" => item.ReleasedAt >= now.AddDays(-recipe.WindowDays) && item.ReleasedAt <= now,
            _ => true
        }).Select(item => (Item: item, Offered: Offered(item)))
            // An older Uncharted pick only fills a gap, the one offered longest ago first.
            .OrderBy(row => row.Offered ?? DateTimeOffset.MinValue)
            .ThenBy(row => mood && !row.Item.ClearMood)
            .ThenBy(row => discover || mood ? !row.Item.Song.IsLocal : kind == "custom" && row.Item.ProviderFilled)
            .ThenBy(row => row.Item.Less)
            .ThenBy(row => blend && !Familiar(row.Item))
            .ThenByDescending(row => (discover || mood || blend || kind == "rewind") && row.Item.More)
            .ThenBy(row => kind == "on-repeat" && row.Item.RecentPlays == 0 ? 1 : 0)
            .ThenByDescending(row => kind == "release-radar" ? row.Item.ReleasedAt : null)
            .ThenByDescending(row => kind == "on-repeat" ? row.Item.RecentPlays > 0 ? row.Item.RecentPlays : row.Item.NinetyPlays : kind == "custom" || kind == "release-radar" || IsTogether(kind) ? 0 : row.Item.Plays)
            .ThenByDescending(row => releaseScores?[row.Item.ReleaseKey ?? row.Item.Song.Id] ?? row.Item.Score)
            .ThenByDescending(row => TimeKinds.Contains(kind) && row.Item.More)
            .ThenBy(row => row.Item.ReleaseKey, StringComparer.Ordinal)
            .ThenBy(row => kind == "release-radar" ? row.Item.Song.Track ?? int.MaxValue : 0).ThenBy(row => row.Item.Song.Id, StringComparer.Ordinal);
        if (discover)
        {
            var found = ranked.ToArray();
            var fresh = Uncharted(found.Where(row => row.Offered == null).Select(row => row.Item), draw);
            // Each artist you play gets a share first; what is left goes to whoever still has songs, then to older picks.
            return Pick([(fresh, SeedShare), (fresh, null), (found.Where(row => row.Offered != null).Select(row => row.Item).ToArray(), null)]);
        }
        var rows = ranked.Select(row => row.Item);
        if (diagnostics != null)
        {
            rows = rows.ToArray();
            foreach (var row in rows.Where(row => includeUnqualified || row.PlaybackQualified)) diagnostics.Count(row.Source, "eligible");
        }
        if (kind == "custom") rows = CustomOrder(rows, length ?? recipe.Target);
        if (blend && draw != null) rows = BlendOrder(rows.ToArray(), now, draw.Day);
        return Pick([(rows, null)]);

        IReadOnlyList<MixCandidate> Pick((IEnumerable<MixCandidate> Rows, int? SeedShare)[] passes)
        {
            var selected = new List<MixCandidate>();
            var chosen = new HashSet<string>(StringComparer.Ordinal);
            var artists = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fills = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var seeds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var releases = new HashSet<string>(StringComparer.Ordinal);
            var familiar = 0; var unplayed = 0;
            var target = selectionLimit ?? length ?? recipe.Target;
            if (draw is { Keep.Count: > 0 } && (blend || discover))
            {
                var places = draw.Keep.Select((id, index) => (id, index)).DistinctBy(item => item.id).ToDictionary(item => item.id, item => item.index);
                foreach (var row in passes.SelectMany(pass => pass.Rows).DistinctBy(row => row.Song.Id)
                    .Where(row => !row.Less && places.ContainsKey(row.Song.Id)).OrderBy(row => places[row.Song.Id]).ToArray())
                    if (selected.Count < target) Take(row, null, kept: true);
            }
            var held = selected.Count;
            foreach (var (candidatesLeft, share) in passes)
                foreach (var row in candidatesLeft)
                {
                    if (selected.Count >= target) break;
                    Take(row, share, kept: false);
                }
            diagnostics?.Selected(candidates, selected, length ?? recipe.Target);
            if (blend) return [.. selected.Take(held), .. Alternate(selected.Skip(held).ToArray())];
            if (!discover) return selected;
            var order = passes.SelectMany(pass => pass.Rows).DistinctBy(row => row.Song.Id).Select((row, index) => (row.Song.Id, index))
                .ToDictionary(item => item.Id, item => item.index);
            return [.. selected.Take(held), .. selected.Skip(held).OrderBy(row => order[row.Song.Id])];

            void Take(MixCandidate row, int? share, bool kept)
            {
                if (!includeUnqualified && !row.PlaybackQualified || chosen.Contains(row.Song.Id)) return;
                var known = Familiar(row);
                if (blend && !kept && (known ? familiar : unplayed) >= recipe.Target / 2) return;
                if (share != null && seeds.GetValueOrDefault(row.RelatedTo ?? "") >= share) return;
                var names = row.Song.Artists.Append(row.Song.Artist).Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                diagnostics?.Count(row.Source, "artist-checked");
                if (names.Any(name => artists.GetValueOrDefault(name) >= recipe.ArtistLimit ||
                    kind == "custom" && row.ProviderFilled && fills.GetValueOrDefault(name) >= 2)) return;
                diagnostics?.Count(row.Source, "artist-kept");
                if (kind == "release-radar" && row.ReleaseKey != null && !releases.Add(row.ReleaseKey)) return;
                selected.Add(row);
                chosen.Add(row.Song.Id);
                diagnostics?.Count(row.Source, "selected");
                foreach (var name in names)
                {
                    artists[name] = artists.GetValueOrDefault(name) + 1;
                    if (row.ProviderFilled) fills[name] = fills.GetValueOrDefault(name) + 1;
                }
                seeds[row.RelatedTo ?? ""] = seeds.GetValueOrDefault(row.RelatedTo ?? "") + 1;
                if (known) familiar++; else unplayed++;
            }
        }
    }

    // Songs one played artist may bring to Uncharted before the others have had their turn.
    internal const int SeedShare = 10;
    // A blend draws its familiar half from this many of the most-played songs, so it has something else to play tomorrow.
    internal const int BlendPool = 100, BlendPoolPerArtist = 6, BlendRestDays = 3;

    private static bool Familiar(MixCandidate row) => row.Plays > 0 || row.Loved;

    /// <summary>
    /// The artists the picks came from take turns, a different one first each week, and an artist's second song waits
    /// until every other artist had a first. An artist Uncharted offered lately counts as having had one. Library songs stay ahead of service songs, and songs marked Less stay last.
    /// </summary>
    private static MixCandidate[] Uncharted(IEnumerable<MixCandidate> rows, MixDraw? draw)
    {
        var ranked = rows.ToArray();
        var week = draw?.Week ?? 0;
        var lately = (draw?.Offered.Keys ?? []).Where(key => key.StartsWith("track:", StringComparison.Ordinal))
            .Select(key => key[(key.LastIndexOf(':') + 1)..]).ToHashSet(StringComparer.Ordinal);
        var seeds = ranked.Select(row => row.RelatedTo ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var turn = seeds.Select((seed, index) => (seed, Turn: (index + seeds.Length - week % seeds.Length) % seeds.Length))
            .ToDictionary(item => item.seed, item => item.Turn, StringComparer.OrdinalIgnoreCase);
        return ranked.GroupBy(row => (Service: !row.Song.IsLocal, row.Less)).OrderBy(tier => tier.Key.Service).ThenBy(tier => tier.Key.Less)
            .SelectMany(tier => tier.GroupBy(row => row.RelatedTo ?? "", StringComparer.OrdinalIgnoreCase)
                .SelectMany(seed => seed.GroupBy(row => row.Song.Artist, StringComparer.OrdinalIgnoreCase)
                    .SelectMany(artist =>
                    {
                        var had = lately.Contains(allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(artist.Key)) ? 1 : 0;
                        return artist.Select((row, song) => (Row: row, Song: song + had));
                    }).OrderBy(item => item.Song)
                    .Select((item, place) => (item.Row, Place: place, Turn: turn[seed.Key])))
                .OrderBy(item => item.Place).ThenBy(item => item.Turn).Select(item => item.Row)).ToArray();
    }

    /// <summary>
    /// A blend is drawn anew each day from more songs than it holds. Songs you play, love or asked for more of come up
    /// more often, songs played in the last few days rest, and songs marked Less stay last. The day decides the draw,
    /// so making the mix again on the same day gives the same songs.
    /// </summary>
    private static IEnumerable<MixCandidate> BlendOrder(IReadOnlyList<MixCandidate> ranked, DateTimeOffset now, string day)
    {
        var rested = ranked.Where(row => !row.Less && !(Familiar(row) && row.LastPlayed >= now.AddDays(-BlendRestDays))).ToArray();
        var perArtist = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var pool = rested.Where(Familiar).Where(row => (perArtist[row.Song.Artist] = perArtist.GetValueOrDefault(row.Song.Artist) + 1) <= BlendPoolPerArtist)
            .Take(BlendPool).ToArray();
        return pool.Concat(rested.Where(row => !Familiar(row))).OrderByDescending(Chance).ThenBy(row => row.Song.Id, StringComparer.Ordinal)
            .Concat(rested.Where(Familiar).Except(pool))
            .Concat(ranked.Where(row => !row.Less).Except(rested).OrderBy(row => row.LastPlayed).ThenBy(row => row.Song.Id, StringComparer.Ordinal))
            .Concat(ranked.Where(row => row.Less));

        // A weighted draw: a song with twice the weight is twice as likely to come first.
        double Chance(MixCandidate row)
        {
            var weight = 1 + Math.Log2(1 + row.Plays) + (row.Loved ? 1 : 0) + (row.More ? 3 : 0) + Math.Clamp(row.Score, -.75, 2) +
                (!Familiar(row) && row.Song.IsLocal ? 1 : 0);
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(day + ":" + Key(row.Song)));
            var chance = (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hash) + 1d) / (uint.MaxValue + 2d);
            return Math.Pow(chance, 1 / weight);
        }
    }

    /// <summary>Spreads the smaller half of a blend evenly through the larger, starting with a familiar song.</summary>
    private static IEnumerable<MixCandidate> Alternate(IReadOnlyList<MixCandidate> selected)
    {
        var sides = new[] { selected.Where(Familiar).ToList(), selected.Where(row => !Familiar(row)).ToList() };
        var turns = sides.SelectMany((side, index) => side.Select((_, place) => (Side: side, Index: index, At: (place + .5) / side.Count)))
            .OrderBy(turn => turn.At).ThenBy(turn => turn.Index).Select(turn => turn.Side).ToArray();
        string? last = null;
        foreach (var side in turns)
        {
            var row = side.Find(row => !string.Equals(row.Song.Artist, last, StringComparison.OrdinalIgnoreCase)) ?? side[0];
            side.Remove(row);
            last = row.Song.Artist;
            yield return row;
        }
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
