using allstarr.Core.NewReleases;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;

namespace allstarr.Core.Playlists.Smart;

public sealed partial class SmartPlaylistService
{
    // Finds the songs each source of a designed mix offers, within one budget of service reads for the whole mix.
    private sealed class RecipeSources(ProtocolExecutionContext context, SmartCriteria? criteria, SmartEvaluation evaluation,
        IReadOnlyList<SmartSong> rows, IReadOnlyList<FollowedReleaseArtist> followed, IProtocolProviderGateway? providers,
        ILogger? logger, CancellationToken token)
    {
        private readonly SmartSong[] _known = rows.Where(row => Fits(criteria, row, evaluation)).ToArray();
        private readonly Dictionary<string, SmartSong> _byId = rows.GroupBy(row => row.Song.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        private readonly HashSet<string> _followedNames = followed.Select(artist => artist.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        private readonly IGrouping<string, SmartSong>[] _mostPlayed = rows.Where(row => row.PlayCount > 0)
            .GroupBy(row => row.Song.Artist, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Sum(row => row.PlayCount)).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Take(10).ToArray();
        private readonly Dictionary<string, (string Provider, string Id)?> _resolved = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<SmartSong>> _artistSongs = new(StringComparer.Ordinal);
        private int _budget = providers != null ? RecipeReads : 0;

        public async Task<List<RecipePick>> PoolAsync(string source, int widened)
        {
            var now = evaluation.Now;
            switch (source)
            {
                case "followed":
                    return await FollowedAsync(source, widened);
                case "similar":
                    return await SimilarAsync(source, widened);
                case "rediscover":
                    {
                        var (plays, days) = widened >= 2 ? (2, 60) : (3, 180);
                        return _known.Where(row => row.PlayCount >= plays && row.LastPlayed < now.AddDays(-days))
                            .Select(row => new RecipePick(row, source, $"Played {row.PlayCount} times, last in {row.LastPlayed:MMM yyyy}")).ToList();
                    }
                case "hearted":
                    return _known.Where(row => row.Loved).Select(row => new RecipePick(row, source, "Hearted")).ToList();
                case "top":
                    return _known.Where(row => row.PlayCount > 0 && row.LastPlayed >= now.AddDays(widened >= 2 ? -90 : -30))
                        .OrderByDescending(row => row.PlayCount).Select(row => new RecipePick(row, source, $"Played {row.PlayCount} times")).ToList();
                default:
                    return _known.Where(row => row.PlayCount == 0 && (widened >= 2 || row.Source == "library"))
                        .Select(row => new RecipePick(row, source, "Not played yet")).ToList();
            }
        }

        private async Task<List<RecipePick>> FollowedAsync(string source, int widened)
        {
            var names = widened >= 2
                ? _followedNames.Concat(_mostPlayed.Select(group => group.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase) : _followedNames;
            var picks = _known.Where(row => Artists(row).Any(names.Contains))
                .Select(row => new RecipePick(row, source, "By an artist you follow")).ToList();
            foreach (var artist in FollowedAtServices().Take(widened >= 2 ? 8 : 4))
                picks.AddRange((await ArtistSongsAsync(artist.ProviderId, artist.ArtistId, 15))
                    .Select(row => new RecipePick(row, source, $"By {artist.DisplayName}, whom you follow")));
            return picks;
        }

        private async Task<List<RecipePick>> SimilarAsync(string source, int widened)
        {
            var picks = new List<RecipePick>();
            foreach (var seed in await SimilarSeedsAsync(widened >= 2 ? 4 : 2))
            {
                if (_budget <= 0) break;
                _budget--;
                List<Artist> similar;
                try { similar = await providers!.GetSimilarArtistsAsync(context, seed.Provider, seed.Id, 6); }
                catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException) { similar = []; }
                foreach (var artist in similar.Where(artist => !_followedNames.Contains(artist.Name)).Take(widened >= 2 ? 6 : 3))
                {
                    var reason = $"Similar to {seed.Name}";
                    picks.AddRange(_known.Where(row => Artists(row).Contains(artist.Name, StringComparer.OrdinalIgnoreCase))
                        .Select(row => new RecipePick(row, source, reason)));
                    var parsed = LocalLibraryService.ParseExternalResource(artist.Id);
                    var id = artist.ExternalId ?? (parsed.isExternal ? parsed.externalId : null);
                    if (!string.IsNullOrWhiteSpace(id))
                        picks.AddRange((await ArtistSongsAsync(artist.ExternalProvider ?? parsed.provider ?? seed.Provider, id, 10))
                            .Select(row => new RecipePick(row, source, reason)));
                }
            }
            return picks;
        }

        // An artist's songs from a service that meet the listener's rules, read once per mix.
        private async Task<IEnumerable<SmartSong>> ArtistSongsAsync(string provider, string artistId, int limit)
        {
            var key = provider + ":" + artistId;
            if (!_artistSongs.TryGetValue(key, out var found))
            {
                found = [];
                if (_budget > 0 && context.Policy?.IsEnabled(provider) != false)
                {
                    _budget--;
                    try
                    {
                        foreach (var song in await providers!.GetArtistTracksAsync(context, provider, artistId, limit))
                            if (song.Id.StartsWith("ext-", StringComparison.Ordinal) && context.Policy?.Includes(song) != false)
                                found.Add(_byId.GetValueOrDefault(song.Id) ?? SmartSongReader.ServiceRow(song));
                    }
                    catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException)
                    { logger?.LogInformation("A designed mix could not read an artist's songs from {Provider}", provider); }
                }
                _artistSongs[key] = found;
            }
            return found.Where(row => Fits(criteria, row, evaluation));
        }

        // The artists the similar ones are looked up from: a few of the followed artists, others each day, or of the
        // most played ones for a listener who follows nobody.
        private async Task<List<(string Name, string Provider, string Id)>> SimilarSeedsAsync(int count)
        {
            var seeds = FollowedAtServices()
                .OrderBy(artist => Shuffle(evaluation.Seed + ":similar", artist.ProviderId + ":" + artist.ArtistId))
                .Take(count).Select(artist => (artist.DisplayName, artist.ProviderId, artist.ArtistId)).ToList();
            if (seeds.Count > 0 || _budget <= 0) return seeds;
            foreach (var artist in _mostPlayed.OrderBy(group => Shuffle(evaluation.Seed + ":similar", group.Key)))
            {
                if (seeds.Count == count) break;
                if (await ServiceArtistAsync(artist) is { } found) seeds.Add((artist.Key, found.Provider, found.Id));
            }
            return seeds;
        }

        // A played song from a service often names its artist there; for any other the services are asked by name.
        private async Task<(string Provider, string Id)?> ServiceArtistAsync(IGrouping<string, SmartSong> artist)
        {
            if (_resolved.TryGetValue(artist.Key, out var known)) return known;
            var saved = artist.Where(row => row.Song.Artists.Count <= 1).SelectMany(row => row.Song.ArtistIds.Append(row.Song.ArtistId ?? ""))
                .Select(LocalLibraryService.ParseExternalResource)
                .FirstOrDefault(id => id.isExternal && id.type == "artist" && context.Policy?.IsEnabled(id.provider!) != false);
            if (saved.isExternal) return _resolved[artist.Key] = (saved.provider!, saved.externalId!);
            var name = FuzzyMatcher.NormalizeForMatching(artist.Key);
            foreach (var provider in await providers!.GetPlayableProviderOrderAsync(context.RequireActor(), token) ?? [])
            {
                if (context.Policy?.IsAutomatic(provider) == false) continue;
                // Looking up an artist is only worth it while their similar artists can still be read.
                if (_budget <= 1) return null;
                _budget--;
                try
                {
                    var found = (await providers.SearchAsync(context, artist.Key, 0, 0, 5, provider)).Artists
                        .Find(item => item.ExternalId != null && FuzzyMatcher.NormalizeForMatching(item.Name) == name);
                    if (found != null) return _resolved[artist.Key] = (provider, found.ExternalId!);
                }
                catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException)
                { logger?.LogInformation("A designed mix could not look up an artist at {Provider}", provider); }
            }
            return _resolved[artist.Key] = null;
        }

        private IEnumerable<FollowedReleaseArtist> FollowedAtServices() => followed.Where(artist =>
            !string.IsNullOrWhiteSpace(artist.ArtistId) && !string.IsNullOrWhiteSpace(artist.ProviderId) &&
            artist.ProviderId is not ("jellyfin" or "subsonic" or "library"));

        private static bool Fits(SmartCriteria? criteria, SmartSong row, SmartEvaluation evaluation) =>
            criteria == null || SmartRuleEvaluator.Matches(criteria, row, evaluation);
    }
}
