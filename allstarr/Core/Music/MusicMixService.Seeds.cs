using allstarr.Core.Protocols;
using allstarr.Models.Domain;

namespace allstarr.Core.Music;

public sealed partial class MusicMixService
{
    internal const int SeedCandidateLimit = 60, SeedArtistCandidateLimit = 4;
    private const int SeedSourceCandidateShare = 20;

    internal async Task<IReadOnlyList<Song>> SeedCandidatesAsync(ProtocolExecutionContext context, Song? seed, Artist? artist,
        string? provider, string? externalId, CancellationToken token, SeedMixDiagnostics? diagnostics = null)
    {
        List<Song>[] sources = [[], [], [], []];
        await DiscoverSeedSourcesAsync(context, seed, artist, provider, externalId, token, diagnostics, sources);
        return CapSeedCandidates(seed, artist, sources, diagnostics);
    }

    private static IReadOnlyList<Song> CapSeedCandidates(Song? seed, Artist? artist, List<Song>[] sources, SeedMixDiagnostics? diagnostics)
    {
        sources[2] = InterleaveArtists(sources[2]).ToList();
        var selected = new List<Song>();
        var positions = new int[4];
        var counts = new int[4];
        for (var source = 0; source < sources.Length; source++) Add(source, SeedSourceCandidateShare);
        for (var source = 0; source < sources.Length; source++) Add(source, SeedCandidateLimit);
        string[] names = ["capped-artist-tracks", "capped-provider-similar", "capped-related-tracks", "capped-suggestions"];
        for (var source = 0; source < sources.Length; source++) diagnostics?.Add(names[source], counts[source]);
        return selected;

        void Add(int source, int limit)
        {
            var added = 0;
            while (selected.Count < SeedCandidateLimit && added < limit && positions[source] < sources[source].Count)
            {
                var song = sources[source][positions[source]++];
                if (seed != null && SameRadioRecording(seed, song) || selected.Any(other => SameRadioRecording(other, song))) continue;
                if (SeedArtist(song) && selected.Count(SeedArtist) >= SeedArtistCandidateLimit) continue;
                selected.Add(song);
                counts[source]++;
                added++;
            }
        }

        bool SeedArtist(Song song) => song.Artists.Append(song.Artist)
            .Any(name => string.Equals(name.Trim(), seed?.Artist ?? artist?.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<Song> InterleaveArtists(IEnumerable<Song> songs)
    {
        var artists = songs.GroupBy(song => song.Artist.Trim(), StringComparer.OrdinalIgnoreCase).Select(group => new Queue<Song>(group)).ToArray();
        while (artists.Any(artist => artist.Count > 0))
            foreach (var artist in artists)
                if (artist.TryDequeue(out var song)) yield return song;
    }

    private async Task SimilarSeedCandidatesAsync(ProtocolExecutionContext context, Song seed,
        CancellationToken token, SeedMixDiagnostics? diagnostics, List<Song> found)
    {
        if (similarSongs == null) { diagnostics?.LastFm("lastfm: unavailable"); return; }
        IReadOnlyList<SimilarTrackSuggestion> suggestions;
        using (diagnostics?.Phase("similar-tracks"))
        {
            try
            {
                var answer = await similarSongs.FindAsync(context, seed.Artist, seed.Title, seed.Id, SuggestionLookups, token).WaitAsync(token);
                suggestions = answer.Suggestions;
                diagnostics?.LastFm(answer.Outcome);
            }
            catch (OperationCanceledException) { diagnostics?.LastFm("lastfm: timeout"); throw; }
        }
        diagnostics?.Add("similar-tracks", suggestions.Count);
        foreach (var suggestion in suggestions)
        {
            using var phase = diagnostics?.Phase("suggestion-search");
            var songs = await ReadRadioSourceAsync(providers.SearchAutomaticSongsAsync(context, suggestion.Title + " " + suggestion.Artist, 3), token) ?? [];
            diagnostics?.Add("suggestions-found", songs.Count);
            var match = songs.FirstOrDefault(song => MusicSearchService.MetadataRecordingsMatch(
                new Song { Title = suggestion.Title, Artist = suggestion.Artist }, song, allowSparse: true));
            if (match != null) { found.Add(match); diagnostics?.Add("suggestions-resolved", 1); }
        }
    }
}
