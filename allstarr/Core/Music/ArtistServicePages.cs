using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;

namespace allstarr.Core.Music;

/// <summary>One service's artist that an artist page shows, and why it counts as the page's artist.</summary>
public sealed record ArtistServiceLink(string Provider, string ArtistId, string By);

/// <summary>What the listener's services hold for one artist: each service's artist, their albums, top songs and similar artists.</summary>
public sealed record ArtistServiceCatalogue(IReadOnlyList<ArtistServiceLink> Links, IReadOnlyDictionary<ArtistServiceLink, Artist> Artists,
    IReadOnlyList<Album> Albums, IReadOnlyList<Song> Songs, IReadOnlyList<Artist> Similar);

/// <summary>
/// The services' side of an artist page. Asking several services takes seconds, so the answers are gathered once, off
/// the request, and kept: a first visit waits only briefly and is told when they are not ready, and later visits
/// answer from what is kept while an older answer is refreshed in the background.
/// </summary>
public sealed class ArtistServicePages(IProtocolProviderGateway providers, StreamingArtistCatalog? catalog = null, TimeProvider? clock = null)
{
    private const int Kept = 256, SongLimit = 20, SimilarLimit = 12;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10), FreshAfterFailure = TimeSpan.FromMinutes(1),
        Discarded = TimeSpan.FromHours(6), Budget = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public Task<(ArtistServiceCatalogue Value, bool Whole)>? Work;
        public ArtistServiceCatalogue? Last;
        public DateTimeOffset FreshUntil, UsedAt;
    }

    /// <summary>How long a visit waits for services that have not answered for this artist before.</summary>
    internal TimeSpan FirstWait { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>How long a gathering waits to learn which of the listener's other services have this artist.</summary>
    internal TimeSpan LinkWait { get; init; } = Budget / 2;

    /// <param name="links">The service artists already known to be this artist, the page's own first.</param>
    /// <param name="discover">
    /// For an artist that is only on services: also look for it on the listener's other services, which join when they
    /// share an album with the first.
    /// </param>
    /// <returns>The catalogue, or null with <c>Complete</c> false when the services have not answered yet.</returns>
    public async Task<(ArtistServiceCatalogue? Value, bool Complete)> ReadAsync(ProtocolExecutionContext context, string name,
        IReadOnlyList<ArtistServiceLink> links, bool discover)
    {
        if (links.Count == 0) return (new([], new Dictionary<ArtistServiceLink, Artist>(), [], [], []), true);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var key = string.Join('|', new[] { context.Actor?.EffectiveUserId?.ToString("N"), context.BackendInstanceId,
            context.Policy?.PreferenceRevision, discover ? "all" : "linked" }
            .Concat(links.Select(link => $"{ServiceCatalog.Key(link.Provider, link.ArtistId)}:{link.By}")));
        Task<(ArtistServiceCatalogue Value, bool Whole)> work;
        ArtistServiceCatalogue? last;
        lock (entries)
        {
            if (!entries.TryGetValue(key, out var entry))
            {
                foreach (var stale in entries.Where(item => now - item.Value.UsedAt > Discarded).Select(item => item.Key).ToArray())
                    entries.Remove(stale);
                if (entries.Count >= Kept) entries.Remove(entries.MinBy(item => item.Value.UsedAt).Key);
                entries[key] = entry = new();
            }
            entry.UsedAt = now;
            var failed = entry.Work is { IsCompleted: true, IsCompletedSuccessfully: false };
            if (entry.Work == null || failed || entry.Work.IsCompleted && entry.FreshUntil <= now)
            {
                var kept = entry;
                // Some sources work before their first await, so the gathering starts off the request.
                entry.Work = Task.Run(async () =>
                {
                    using var limit = new CancellationTokenSource(Budget, clock ?? TimeProvider.System);
                    return await GatherAsync(Detached(context, limit.Token), name, links, discover);
                });
                entry.FreshUntil = DateTimeOffset.MaxValue;
                _ = entry.Work.ContinueWith(done =>
                {
                    lock (entries)
                    {
                        if (done.IsCompletedSuccessfully)
                        {
                            kept.Last = done.Result.Value;
                            kept.FreshUntil = (clock ?? TimeProvider.System).GetUtcNow() + (done.Result.Whole ? Fresh : FreshAfterFailure);
                        }
                        // A failure is observed here and asked for again on the next visit.
                        else _ = done.Exception;
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            work = entry.Work;
            last = entry.Last;
        }
        // An older answer shows at once while the new one is gathered.
        if (last != null && !work.IsCompletedSuccessfully) return (last, true);
        try
        {
            return ((await work.WaitAsync(FirstWait, clock ?? TimeProvider.System, context.CancellationToken)).Value, true);
        }
        catch (TimeoutException) { return (null, false); }
        catch (Exception error) when (error is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
        {
            return (null, false);
        }
    }

    private async Task<(ArtistServiceCatalogue Value, bool Whole)> GatherAsync(ProtocolExecutionContext context, string name,
        IReadOnlyList<ArtistServiceLink> known, bool discover)
    {
        var whole = true;
        async Task<T> TryAsync<T>(Func<Task<T>> read, T otherwise)
        {
            try { return await read(); }
            // One service failing, or the other services not found in time, leaves the others' answers on the page;
            // the page is gathered again sooner.
            catch (Exception error) when (error is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
            {
                whole = false;
                return otherwise;
            }
        }
        var links = known.ToList();
        if (discover && catalog != null)
        {
            var first = known[0];
            var services = links.Select(link => ServiceCatalog.Of(link.Provider)).ToHashSet(StringComparer.Ordinal);
            foreach (var (provider, artistId) in await TryAsync(() => catalog.LinksAsync(context, first.Provider, first.ArtistId, name, LinkWait),
                         (IReadOnlyList<(string Provider, string ArtistId)>)[]))
                if (services.Add(ServiceCatalog.Of(provider))) links.Add(new(provider, artistId, "albums"));
        }
        var artists = links.Select(link => TryAsync(async () =>
            await providers.GetStoredArtistAsync(context, link.Provider, link.ArtistId) ??
            await providers.GetArtistAsync(context, link.Provider, link.ArtistId), null)).ToArray();
        var albums = links.Select(link => TryAsync(() => providers.GetArtistAlbumsAsync(context, link.Provider, link.ArtistId), [])).ToArray();
        // Top songs and similar artists come from the first service that has any, asked in the page's order.
        async Task<List<T>> FirstAsync<T>(Func<ArtistServiceLink, Task<List<T>>> read)
        {
            foreach (var link in links)
                if (await TryAsync(() => read(link), []) is { Count: > 0 } found) return found;
            return [];
        }
        var songs = FirstAsync(link => providers.GetArtistTracksAsync(context, link.Provider, link.ArtistId, SongLimit));
        var similar = FirstAsync(link => providers.GetSimilarArtistsAsync(context, link.Provider, link.ArtistId, SimilarLimit));
        await Task.WhenAll(Task.WhenAll(artists), Task.WhenAll(albums), songs, similar);
        var byLink = new Dictionary<ArtistServiceLink, Artist>();
        for (var index = 0; index < links.Count; index++)
            if (artists[index].Result is { } artist) byLink[links[index]] = artist;
        return (new(links, byLink, albums.SelectMany(found => found.Result ?? []).ToArray(), songs.Result, similar.Result), whole);
    }

    // The gathering outlives the request that started it, so it gets its own time limit and is not cancelled with it.
    private ProtocolExecutionContext Detached(ProtocolExecutionContext context, CancellationToken token) =>
        new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal, context.CorrelationId,
            (clock ?? TimeProvider.System).GetUtcNow() + Budget, token, context.Client)
        {
            Policy = context.Policy,
            IsReadOnly = context.IsReadOnly,
            UseStoredBackendCredentials = context.UseStoredBackendCredentials,
            BackendCredentialReferenceId = context.BackendCredentialReferenceId
        };
}
