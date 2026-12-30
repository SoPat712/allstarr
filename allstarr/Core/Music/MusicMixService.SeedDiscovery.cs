using allstarr.Providers.Contracts;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;

namespace allstarr.Core.Music;

public sealed partial class MusicMixService
{
    private const int RelatedSeedArtists = 4, RelatedSeedTracks = 5, SeedLookupConcurrency = 3;

    // One search for the songs around a song or an artist, and what its parts have found so far.
    private sealed record SeedSearch(ProtocolExecutionContext Context, Song? Seed, Artist? Artist, string? Provider, string? ExternalId,
        string[] Services, SeedMixDiagnostics? Diagnostics, List<Song>[] Found, CancellationToken Caller, CancellationToken Timeout)
    {
        // The seed as each service knows it, for the artist lookups that wait for it.
        public Dictionary<string, TaskCompletionSource<Song?>> Matches { get; } = Services.ToDictionary(source => source,
            _ => new TaskCompletionSource<Song?>(TaskCreationOptions.RunContinuationsAsynchronously));

        // The service that had more similar songs than its first share.
        public (string Provider, string Id)? MoreSimilar { get; set; }

        public CancellationToken Token => Context.CancellationToken;

        // A part that runs out of time leaves what the others found; only the caller's own cancellation ends the search.
        public async Task KeepAsync(Func<Task> read)
        {
            try { await read(); }
            catch (OperationCanceledException) when (Timeout.IsCancellationRequested && !Caller.IsCancellationRequested) { }
        }
    }

    private async Task DiscoverSeedSourcesAsync(ProtocolExecutionContext context, Song? seed, Artist? artist,
        string? provider, string? externalId, CancellationToken cancellationToken, SeedMixDiagnostics? diagnostics,
        List<Song>[] sources)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, cancellationToken);
        caller.Token.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        var duration = context.Deadline - clock.GetUtcNow();
        if (duration <= TimeSpan.Zero) return;
        if (duration > TimeSpan.FromSeconds(3)) duration = TimeSpan.FromSeconds(3);
        using var timeout = new CancellationTokenSource(duration, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
        var token = bounded.Token;
        context = new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal,
            context.CorrelationId, clock.GetUtcNow() + duration, token, context.Client)
        { Policy = context.Policy, IsReadOnly = false };
        var available = providers.GetProviderOrder(ProviderCapabilityKind.Metadata) ?? [];
        var order = context.Policy?.ApplyAutomaticProviderAvailability(ProviderCapabilityKind.Metadata, available) ?? available;
        var services = (provider == null ? order : new[] { provider }.Concat(order))
            .Where(source => context.Policy?.IsAutomatic(source) != false).Distinct(StringComparer.Ordinal).ToArray();
        var search = new SeedSearch(context, seed, artist, provider, externalId, services, diagnostics, sources, caller.Token, timeout.Token);
        await Task.WhenAll(search.KeepAsync(() => ArtistSongsAsync(search)), search.KeepAsync(SimilarAsync), search.KeepAsync(async () =>
        {
            if (seed != null) await SimilarSeedCandidatesAsync(context, seed, token, diagnostics, sources[3]);
        }));
        if (seed == null)
            foreach (var track in sources[0].Take(3).ToArray())
                await search.KeepAsync(async () =>
                {
                    await SimilarForSongAsync(search, track);
                    await SimilarSeedCandidatesAsync(context, track, token, diagnostics, sources[3]);
                });
        var kept = CapSeedCandidates(seed, artist, sources, null).Count;
        if (!token.IsCancellationRequested && search.MoreSimilar is { } more && kept < SeedCandidateLimit)
            await search.KeepAsync(() => RefillSimilarAsync(search, more.Provider, more.Id, SeedCandidateLimit - kept));
        caller.Token.ThrowIfCancellationRequested();

        async Task SimilarAsync()
        {
            try { if (seed != null) await SimilarForSongAsync(search, seed); }
            finally { foreach (var match in search.Matches.Values) match.TrySetResult(null); }
        }
    }

    // The songs similar to this one, from the first service that knows it and has any.
    private async Task SimilarForSongAsync(SeedSearch search, Song seed)
    {
        var (context, diagnostics, token) = (search.Context, search.Diagnostics, search.Token);
        var resolved = false;
        var lookup = MusicLyrics.ForLookup(seed);
        lookup.ExplicitContentLyrics = seed.ExplicitContentLyrics;
        foreach (var source in search.Services)
        {
            token.ThrowIfCancellationRequested();
            var id = source == seed.ExternalProvider ? seed.ExternalId : null;
            Song? match = string.IsNullOrWhiteSpace(id) ? null : seed;
            if (string.IsNullOrWhiteSpace(id))
            {
                using var phase = diagnostics?.Phase("seed-provider");
                var answer = await ReadRadioSourceAsync(providers.SearchAutomaticProviderSongsAsync(context, source, lookup.Title + " " + lookup.Artist, 3), token);
                var found = answer?.IsSuccess == true ? answer.RequireValue() : [];
                diagnostics?.Add("seed-search-found", found.Count);
                match = found.FirstOrDefault(song => song.ExternalProvider == source && !string.IsNullOrWhiteSpace(song.ExternalId) &&
                    MusicSearchService.MetadataRecordingsMatch(lookup, song));
                id = match?.ExternalId;
            }
            search.Matches[source].TrySetResult(match);
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (!resolved) { diagnostics?.Add("seed-resolved", 1); resolved = true; }
            using var similarPhase = diagnostics?.Phase("provider-similar");
            var similar = await ReadRadioSourceAsync(providers.GetSimilarSongsAsync(context, source, id, SeedSourceCandidateShare), token) ?? [];
            diagnostics?.Add("provider-similar", similar.Count);
            search.Found[1].AddRange(similar.Take(SeedSourceCandidateShare));
            if (similar.Count == 0) continue;
            if (similar.Count >= SeedSourceCandidateShare) search.MoreSimilar = (source, id);
            break;
        }
    }

    private async Task RefillSimilarAsync(SeedSearch search, string provider, string id, int missing)
    {
        var similar = search.Found[1];
        var limit = Math.Min(SeedCandidateLimit + 1, similar.Count + missing + 1);
        using var phase = search.Diagnostics?.Phase("provider-similar");
        var found = await ReadRadioSourceAsync(providers.GetSimilarSongsAsync(search.Context, provider, id, limit), search.Token) ?? [];
        search.Diagnostics?.Add("provider-similar", found.Count);
        foreach (var song in found.Take(limit))
            if (!similar.Any(other => SameRadioRecording(song, other))) similar.Add(song);
    }

    // The artist's own songs and those of related artists, each from the first service that has any.
    private async Task ArtistSongsAsync(SeedSearch search)
    {
        var name = MusicLyrics.StripPresentationLabels(search.Seed?.Artist ?? search.Artist?.Name);
        var ownFound = false;
        var relatedFound = false;
        using var phase = search.Diagnostics?.Phase("artist-tracks");
        foreach (var source in search.Services)
        {
            search.Token.ThrowIfCancellationRequested();
            var id = await SeedArtistIdAsync(search, source, name);
            if (string.IsNullOrWhiteSpace(id)) continue;
            await Task.WhenAll(search.KeepAsync(async () =>
            {
                if (ownFound) return;
                var own = await ReadRadioSourceAsync(providers.GetArtistTracksAsync(search.Context, source, id, SeedSourceCandidateShare), search.Token) ?? [];
                search.Diagnostics?.Add("artist-tracks", own.Count);
                search.Found[0].AddRange(own.Take(SeedSourceCandidateShare));
                ownFound = own.Count > 0;
            }), search.KeepAsync(async () =>
            {
                if (!relatedFound) relatedFound = await RelatedArtistSongsAsync(search, source, id);
            }));
            if (ownFound && relatedFound) break;
        }
    }

    private async Task<string?> SeedArtistIdAsync(SeedSearch search, string source, string? name)
    {
        string? id = search.Artist != null && source == search.Provider ? search.ExternalId : null;
        id ??= ArtistIdAt(source, search.Seed?.ArtistId);
        if (id == null && !string.IsNullOrWhiteSpace(name))
        {
            var found = await ReadRadioSourceAsync(providers.SearchAsync(search.Context, name, 0, 0, 3, source), search.Token);
            id = found?.Artists.FirstOrDefault(item => item.ExternalProvider == source &&
                FuzzyMatcher.NormalizeForMatching(MusicLyrics.StripPresentationLabels(item.Name)) == FuzzyMatcher.NormalizeForMatching(name))?.ExternalId;
        }
        if (id == null && search.Seed != null)
            id = ArtistIdAt(source, (await search.Matches[source].Task.WaitAsync(search.Token))?.ArtistId);
        return id;
    }

    private static string? ArtistIdAt(string source, string? artistId)
    {
        if (artistId == null) return null;
        var parsed = LocalLibraryService.ParseExternalResource(artistId);
        return parsed.isExternal && parsed.type == "artist" && parsed.provider == source ? parsed.externalId : null;
    }

    private async Task<bool> RelatedArtistSongsAsync(SeedSearch search, string source, string id)
    {
        var (context, diagnostics, token) = (search.Context, search.Diagnostics, search.Token);
        var related = await ReadRadioSourceAsync(providers.GetSimilarArtistsAsync(context, source, id, RelatedSeedArtists), token) ?? [];
        diagnostics?.Add("related-artists", related.Count);
        using var slots = new SemaphoreSlim(SeedLookupConcurrency);
        var tracks = await Task.WhenAll(related.Take(RelatedSeedArtists).Select(async neighbour =>
        {
            List<Song> found = [];
            await search.KeepAsync(async () =>
            {
                if (neighbour.ExternalProvider == null || neighbour.ExternalId == null || context.Policy?.IsAutomatic(neighbour.ExternalProvider) == false) return;
                await slots.WaitAsync(token);
                try
                {
                    found = await ReadRadioSourceAsync(providers.GetArtistTracksAsync(context, neighbour.ExternalProvider, neighbour.ExternalId, RelatedSeedTracks), token) ?? [];
                    diagnostics?.Add("related-tracks", found.Count);
                }
                finally { slots.Release(); }
            });
            return found.Take(RelatedSeedTracks).ToArray();
        }));
        search.Found[2].AddRange(tracks.SelectMany(items => items));
        return tracks.Any(items => items.Length > 0);
    }
}
