using System.Globalization;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;

namespace allstarr.Core.Playlists.Smart;

/// <summary>One part of a designed mix: where its songs come from and its share of the mix in percent.</summary>
public sealed record MixRecipeIngredient(string Source, int Share);

/// <summary>
/// A mix the listener designs: how many songs, which sources fill which share, and when it is made again. The
/// playlist's rules, when present, apply to every song as exclusions ("not live", "after 2015") and are never relaxed.
/// </summary>
public sealed record MixRecipeRequest(int Size, IReadOnlyList<MixRecipeIngredient> Ingredients, int Hour = 6, int? Weekday = null, bool Broaden = true);

public static class DesignedMixes
{
    public const int MinimumSize = 10, MaximumSize = 100;
    public static readonly IReadOnlyList<string> Sources = ["followed", "similar", "rediscover", "hearted", "top", "unplayed"];

    public static MixRecipeRequest Validate(MixRecipeRequest recipe)
    {
        if (recipe.Size is < MinimumSize or > MaximumSize) throw new ArgumentException($"A designed mix holds {MinimumSize}–{MaximumSize} songs.");
        if (recipe.Hour is < 0 or > 23) throw new ArgumentException("Choose an hour from 0 to 23.");
        if (recipe.Weekday is < 0 or > 6) throw new ArgumentException("Choose a weekday from 0 (Sunday) to 6 (Saturday), or none for every day.");
        var ingredients = recipe.Ingredients ?? [];
        if (ingredients.Count is 0 || ingredients.Count > Sources.Count) throw new ArgumentException("Choose one to six sources.");
        var normalized = ingredients.Select(item => item with { Source = Source(item.Source) }).ToArray();
        if (normalized.Select(item => item.Source).Distinct(StringComparer.Ordinal).Count() != normalized.Length) throw new ArgumentException("Use each source once.");
        if (normalized.Any(item => item.Share is < 1 or > 100) || normalized.Sum(item => item.Share) != 100) throw new ArgumentException("Shares are whole percentages adding up to 100.");
        return recipe with { Ingredients = normalized };
    }

    private static string Source(string? name) => Sources.FirstOrDefault(source =>
        source.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Unknown source \"{name}\".");

    public static string Cron(MixRecipeRequest recipe) =>
        $"0 {recipe.Hour.ToString(CultureInfo.InvariantCulture)} * * {(recipe.Weekday is { } day ? day.ToString(CultureInfo.InvariantCulture) : "*")}";

    /// <summary>Song counts per source, adding up to the size; the largest remainders get the leftover songs.</summary>
    public static int[] Quotas(MixRecipeRequest recipe)
    {
        var exact = recipe.Ingredients.Select(item => recipe.Size * item.Share / 100.0).ToArray();
        var quotas = exact.Select(value => (int)Math.Floor(value)).ToArray();
        foreach (var index in exact.Select((value, index) => (Remainder: value - Math.Floor(value), index))
            .OrderByDescending(item => item.Remainder).ThenBy(item => item.index).Take(recipe.Size - quotas.Sum()).Select(item => item.index))
            quotas[index]++;
        return quotas;
    }

    public static string Describe(MixRecipeRequest recipe, string? rules)
    {
        var when = recipe.Weekday is { } day ? "every " + CultureInfo.InvariantCulture.DateTimeFormat.GetDayName((DayOfWeek)day) : "every day";
        var parts = recipe.Ingredients.Select(item => $"{item.Share}% {Label(item.Source)}");
        return $"{recipe.Size} songs {when}: {string.Join(", ", parts)}" + (rules == null ? "" : "; " + char.ToLowerInvariant(rules[0]) + rules[1..]);
    }

    public static string Label(string source) => source switch
    {
        "followed" => "artists you follow",
        "similar" => "similar artists",
        "rediscover" => "rediscoveries",
        "hearted" => "hearted songs",
        "top" => "your most played lately",
        _ => "songs you haven't played"
    };
}

public sealed partial class SmartPlaylistService
{
    public const string RecipeKind = "recipe";
    // Service reads one designed mix may make: artist top songs and similar artists. Each is cached by the gateway.
    private const int RecipeReads = 16;
    private static readonly SmartCriteria Everything = new SmartGroup(true, []);

    private sealed record RecipePick(SmartSong Row, string Source, string Reason);

    private async Task<Evaluated> EvaluateRecipeAsync(UserRecord user, ProtocolExecutionContext context, BackendLibraryAccess access,
        SmartPlaylist playlist, SmartCriteria? criteria, SmartEvaluation evaluation, bool allowProviderReads, CancellationToken token)
    {
        var recipe = playlist.Recipe!;
        var rows = await songs.ReadAsync(context, access, criteria ?? Everything, evaluation.Now, token);
        bool Fits(SmartSong row) => criteria == null || SmartRuleEvaluator.Matches(criteria, row, evaluation);
        var known = rows.Where(Fits).ToArray();
        var byId = rows.GroupBy(row => row.Song.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var followed = follows == null ? [] : await follows.ListAsync(user.Id, token);
        var followedNames = followed.Select(artist => artist.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mostPlayed = rows.Where(row => row.PlayCount > 0).GroupBy(row => row.Song.Artist, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Sum(row => row.PlayCount)).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Take(10).ToArray();
        var topArtists = mostPlayed.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolved = new Dictionary<string, (string Provider, string Id)?>(StringComparer.OrdinalIgnoreCase);
        var budget = allowProviderReads && providers != null ? RecipeReads : 0;
        var services = new Dictionary<string, (List<SmartSong> Songs, string? Seed)>(StringComparer.Ordinal);

        async Task<List<SmartSong>> ArtistSongsAsync(string provider, string artistId, int limit)
        {
            var key = provider + ":" + artistId;
            if (services.TryGetValue(key, out var cached)) return cached.Songs;
            var found = new List<SmartSong>();
            if (budget > 0 && context.Policy?.IsEnabled(provider) != false)
            {
                budget--;
                try
                {
                    foreach (var song in await providers!.GetArtistTracksAsync(context, provider, artistId, limit))
                        if (song.Id.StartsWith("ext-", StringComparison.Ordinal) && context.Policy?.Includes(song) != false)
                            found.Add(byId.GetValueOrDefault(song.Id) ?? SmartSongReader.ServiceRow(song));
                }
                catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException)
                { logger?.LogInformation("A designed mix could not read an artist's songs from {Provider}", provider); }
            }
            services[key] = (found, null);
            return found;
        }

        // The artists the similar ones are looked up from: a few of the followed artists, others each day, or of the
        // most played ones for a listener who follows nobody.
        async Task<List<(string Name, string Provider, string Id)>> SimilarSeedsAsync(int count)
        {
            var seeds = followed.Where(artist => !string.IsNullOrWhiteSpace(artist.ArtistId) && Services(artist.ProviderId))
                .OrderBy(artist => Shuffle(evaluation.Seed + ":similar", artist.ProviderId + ":" + artist.ArtistId))
                .Take(count).Select(artist => (artist.DisplayName, artist.ProviderId, artist.ArtistId)).ToList();
            if (seeds.Count > 0 || budget <= 0) return seeds;
            foreach (var artist in mostPlayed.OrderBy(group => Shuffle(evaluation.Seed + ":similar", group.Key)))
            {
                if (seeds.Count == count) break;
                if (await ServiceArtistAsync(artist) is { } found) seeds.Add((artist.Key, found.Provider, found.Id));
            }
            return seeds;
        }

        // A played song from a service often names its artist there; for any other the services are asked by name.
        async Task<(string Provider, string Id)?> ServiceArtistAsync(IGrouping<string, SmartSong> artist)
        {
            if (resolved.TryGetValue(artist.Key, out var known)) return known;
            var saved = artist.Where(row => row.Song.Artists.Count <= 1).SelectMany(row => row.Song.ArtistIds.Append(row.Song.ArtistId ?? ""))
                .Select(allstarr.Services.Local.LocalLibraryService.ParseExternalResource)
                .FirstOrDefault(id => id.isExternal && id.type == "artist" && context.Policy?.IsEnabled(id.provider!) != false);
            if (saved.isExternal) return resolved[artist.Key] = (saved.provider!, saved.externalId!);
            var name = allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(artist.Key);
            foreach (var provider in await providers!.GetPlayableProviderOrderAsync(context.RequireActor(), token) ?? [])
            {
                if (context.Policy?.IsAutomatic(provider) == false) continue;
                // Looking up an artist is only worth it while their similar artists can still be read.
                if (budget <= 1) return null;
                budget--;
                try
                {
                    var found = (await providers.SearchAsync(context, artist.Key, 0, 0, 5, provider)).Artists
                        .Find(item => item.ExternalId != null && allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(item.Name) == name);
                    if (found != null) return resolved[artist.Key] = (provider, found.ExternalId!);
                }
                catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException)
                { logger?.LogInformation("A designed mix could not look up an artist at {Provider}", provider); }
            }
            return resolved[artist.Key] = null;
        }

        // Each level widens the sources a little; the listener's rules never loosen.
        IReadOnlyList<RecipePick> selected = [];
        var level = 0;
        for (; level <= (recipe.Broaden ? 2 : 0); level++)
        {
            var pools = new List<RecipePick>[recipe.Ingredients.Count];
            for (var index = 0; index < pools.Length; index++)
                pools[index] = await PoolAsync(recipe.Ingredients[index].Source, level);
            selected = Choose(recipe, pools, level, evaluation.Seed);
            if (selected.Count >= recipe.Size) break;
        }
        var blocked = await taste.BlockedSongsAsync(user.Id, selected.Select(pick => pick.Row.Song).ToArray(), token);
        var playable = new List<RecipePick>();
        foreach (var pick in selected.Where(pick => !blocked.Contains(pick.Row.Song)))
            if (pick.Row.Song.IsLocal || providers == null || !allowProviderReads || await CanPlayAsync(context, pick.Row.Song)) playable.Add(pick);
        var shortfall = playable.Count >= recipe.Size
            ? level == 0 ? null : "Too few songs met the recipe as written, so its sources were widened. Your rules were kept."
            : $"Only {playable.Count} songs met the recipe and your rules.";
        return new(playable.Count, playable.Select(pick => new SmartPlaylistItem(Safe(pick.Row.Song), pick.Row.Source, pick.Reason)).ToArray(), shortfall);

        async Task<List<RecipePick>> PoolAsync(string source, int widened)
        {
            var now = evaluation.Now;
            switch (source)
            {
                case "followed":
                    {
                        var names = widened >= 2 ? followedNames.Concat(topArtists).ToHashSet(StringComparer.OrdinalIgnoreCase) : followedNames;
                        var picks = known.Where(row => Artists(row).Any(names.Contains)).Select(row => new RecipePick(row, source, "By an artist you follow")).ToList();
                        foreach (var artist in followed.Where(artist => !string.IsNullOrWhiteSpace(artist.ArtistId) && Services(artist.ProviderId)).Take(widened >= 2 ? 8 : 4))
                            picks.AddRange((await ArtistSongsAsync(artist.ProviderId, artist.ArtistId, 15)).Where(Fits)
                                .Select(row => new RecipePick(row, source, $"By {artist.DisplayName}, whom you follow")));
                        return picks;
                    }
                case "similar":
                    {
                        var picks = new List<RecipePick>();
                        foreach (var seed in await SimilarSeedsAsync(widened >= 2 ? 4 : 2))
                        {
                            if (budget <= 0) break;
                            budget--;
                            List<Artist> similar;
                            try { similar = await providers!.GetSimilarArtistsAsync(context, seed.Provider, seed.Id, 6); }
                            catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException) { similar = []; }
                            foreach (var artist in similar.Where(artist => !followedNames.Contains(artist.Name)).Take(widened >= 2 ? 6 : 3))
                            {
                                var reason = $"Similar to {seed.Name}";
                                picks.AddRange(known.Where(row => Artists(row).Contains(artist.Name, StringComparer.OrdinalIgnoreCase)).Select(row => new RecipePick(row, source, reason)));
                                var parsed = allstarr.Services.Local.LocalLibraryService.ParseExternalResource(artist.Id);
                                var id = artist.ExternalId ?? (parsed.isExternal ? parsed.externalId : null);
                                if (!string.IsNullOrWhiteSpace(id))
                                    picks.AddRange((await ArtistSongsAsync(artist.ExternalProvider ?? parsed.provider ?? seed.Provider, id, 10)).Where(Fits)
                                        .Select(row => new RecipePick(row, source, reason)));
                            }
                        }
                        return picks;
                    }
                case "rediscover":
                    {
                        var (plays, days) = widened >= 2 ? (2, 60) : (3, 180);
                        return known.Where(row => row.PlayCount >= plays && row.LastPlayed < now.AddDays(-days))
                            .Select(row => new RecipePick(row, source, $"Played {row.PlayCount} times, last in {row.LastPlayed:MMM yyyy}")).ToList();
                    }
                case "hearted":
                    return known.Where(row => row.Loved).Select(row => new RecipePick(row, source, "Hearted")).ToList();
                case "top":
                    return known.Where(row => row.PlayCount > 0 && row.LastPlayed >= now.AddDays(widened >= 2 ? -90 : -30))
                        .OrderByDescending(row => row.PlayCount).Select(row => new RecipePick(row, source, $"Played {row.PlayCount} times")).ToList();
                default:
                    return known.Where(row => row.PlayCount == 0 && (widened >= 2 || row.Source == "library"))
                        .Select(row => new RecipePick(row, source, "Not played yet")).ToList();
            }
        }

        bool Services(string provider) => !string.IsNullOrWhiteSpace(provider) && provider is not ("jellyfin" or "subsonic" or "library");
    }

    private static IEnumerable<string> Artists(SmartSong row) =>
        row.Song.Artists.Append(row.Song.Artist).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim());

    // Fills each source's share first, at most a few songs per artist; from the first widening on, a short source's
    // songs come from the others. Sources take turns in the final order so the mix does not play in blocks.
    private static IReadOnlyList<RecipePick> Choose(MixRecipeRequest recipe, IReadOnlyList<List<RecipePick>> pools, int level, string seed)
    {
        var quotas = DesignedMixes.Quotas(recipe);
        var artistLimit = level == 0 ? Math.Max(2, recipe.Size / 10) : Math.Max(3, recipe.Size / 5);
        var queues = pools.Select((pool, index) => new Queue<RecipePick>(recipe.Ingredients[index].Source == "top" ? pool
            : pool.OrderBy(pick => Shuffle(seed + ":" + recipe.Ingredients[index].Source, pick.Row.Song.Id)))).ToArray();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var artists = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lanes = pools.Select(_ => new List<RecipePick>()).ToArray();

        bool Take(int index)
        {
            while (queues[index].TryDequeue(out var pick))
            {
                var names = Artists(pick.Row).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (pick.Row.Keys.Any(keys.Contains) || names.Any(name => artists.GetValueOrDefault(name) >= artistLimit)) continue;
                foreach (var key in pick.Row.Keys) keys.Add(key);
                foreach (var name in names) artists[name] = artists.GetValueOrDefault(name) + 1;
                lanes[index].Add(pick);
                return true;
            }
            return false;
        }

        for (var index = 0; index < queues.Length; index++)
            while (lanes[index].Count < quotas[index] && Take(index)) { }
        if (level >= 1)
        {
            var progress = true;
            while (lanes.Sum(lane => lane.Count) < recipe.Size && progress)
            {
                progress = false;
                for (var index = 0; index < queues.Length && lanes.Sum(lane => lane.Count) < recipe.Size; index++)
                    progress |= Take(index);
            }
        }
        var result = new List<RecipePick>();
        for (var position = 0; result.Count < lanes.Sum(lane => lane.Count); position++)
            foreach (var lane in lanes)
                if (position < lane.Count) result.Add(lane[position]);
        return result;
    }

    private static ulong Shuffle(string seed, string id) =>
        BitConverter.ToUInt64(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed + ":" + id)), 0);

    private async Task<bool> CanPlayAsync(ProtocolExecutionContext context, Song song)
    {
        try { return await providers!.CanPlaySongAsync(context, song).WaitAsync(context.CancellationToken); }
        catch (Exception error) when (error is HttpRequestException or TimeoutException) { return false; }
    }
}
