using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// One streaming artist across services: a service artist's albums plus the same artist's albums on the other
/// services. Another service's same-named artist joins only when it shares an album (barcode or title) with this one,
/// so a namesake never leaks in. Links are kept for a few hours, and a first visit waits only briefly for them.
/// </summary>
public sealed class StreamingArtistCatalog(IProtocolProviderGateway providers, TimeProvider? clock = null,
    EmptyServiceArtists? emptyArtists = null)
{
    private const int CandidatesPerService = 2, KeptLinks = 512;
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(6);
    private readonly Dictionary<string, (DateTimeOffset ExpiresAt, Task<IReadOnlyList<Link>> Work)> links = new(StringComparer.Ordinal);
    private sealed record Link(string Provider, string ArtistId);

    internal TimeSpan FirstWait { get; init; } = TimeSpan.FromSeconds(2.5);

    /// <param name="artistTask">The artist the page already loads; its name finds the artist on other services.</param>
    public async Task<List<Album>> AlbumsAsync(ProtocolExecutionContext context, string provider, string artistId,
        Task<Artist?> artistTask)
    {
        var ownTask = OwnAsync(context, provider, artistId);
        Artist? artist;
        try { artist = await artistTask; }
        catch (Exception error) when (error is not OperationCanceledException) { artist = null; }
        // The other services are asked while this one answers, so the first visit waits for the slower of the two.
        var linkedTask = artist == null || string.IsNullOrWhiteSpace(artist.Name) || emptyArtists?.IsEmpty(artist) == true
            ? null : LinkedAsync(context, provider, artistId, artist.Name, ownTask);
        var own = await ownTask;
        if (artist == null || own.Count == 0) return own;
        var pageId = string.IsNullOrWhiteSpace(artist.Id) ? $"ext-{provider}-artist-{artistId}" : artist.Id;
        own = own.Select(album => FiledUnder(album, pageId, artist.Name)).ToList();
        if (linkedTask == null) return own;
        var linked = await linkedTask;
        if (linked.Count == 0) return own;
        var others = await Task.WhenAll(linked.Select(link => OtherAlbumsAsync(context, link, pageId, artist.Name)));
        return MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(own.Concat(others.SelectMany(found => found))));
    }

    /// <summary>
    /// The same artist on the listener's other services, by the shared-album rule above, as provider and artist id.
    /// Empty when there is none. Finding out taking longer than <paramref name="wait"/>, or a service that could not be
    /// checked, throws instead, so a caller that keeps the answer asks again soon rather than keeping a page without them.
    /// </summary>
    public async Task<IReadOnlyList<(string Provider, string ArtistId)>> LinksAsync(ProtocolExecutionContext context, string provider,
        string artistId, string name, TimeSpan wait)
    {
        if (string.IsNullOrWhiteSpace(name)) return [];
        var linked = await LinkedAsync(context, provider, artistId, name, OwnAsync(context, provider, artistId), wait, unfinishedThrows: true);
        return linked.Select(link => (link.Provider, link.ArtistId)).ToArray();
    }

    private async Task<List<Album>> OwnAsync(ProtocolExecutionContext context, string provider, string artistId)
    {
        var own = MusicAlbumReleases.Collapse(await providers.GetArtistAlbumsAsync(context, provider, artistId));
        // An artist that opens to nothing is left out of later searches.
        emptyArtists?.Record(provider, artistId, own.Count);
        return own;
    }

    private async Task<IReadOnlyList<Link>> LinkedAsync(ProtocolExecutionContext context, string provider, string artistId,
        string name, Task<List<Album>> own, TimeSpan? wait = null, bool unfinishedThrows = false)
    {
        var key = $"{context.Actor?.EffectiveUserId}|{Service(provider)}|{artistId}";
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        Task<IReadOnlyList<Link>> work;
        lock (links)
        {
            if (!links.TryGetValue(key, out var kept) || kept.ExpiresAt <= now || kept.Work.IsFaulted || kept.Work.IsCanceled)
            {
                if (links.Count >= KeptLinks) links.Remove(links.MinBy(item => item.Value.ExpiresAt).Key);
                kept = (now + LinkLifetime, DiscoverAsync(context, provider, name, own));
                links[key] = kept;
            }
            work = kept.Work;
        }
        // A slow first visit shows this service's albums; the links finish in the background for the next one.
        try { return await work.WaitAsync(wait ?? FirstWait, context.CancellationToken); }
        catch (TimeoutException) when (!unfinishedThrows) { return []; }
        catch (OperationCanceledException) when (!unfinishedThrows && !context.CancellationToken.IsCancellationRequested) { return []; }
        catch (Exception error) when (!unfinishedThrows && error is not OperationCanceledException) { return []; }
    }

    private async Task<IReadOnlyList<Link>> DiscoverAsync(ProtocolExecutionContext context, string provider, string name,
        Task<List<Album>> ownTask)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(name);
        var service = Service(provider);
        var candidates = (await providers.SearchAsync(context, name, 0, 0, 20)).Artists
            .Where(artist => !string.IsNullOrEmpty(artist.ExternalId) && !string.IsNullOrEmpty(artist.ExternalProvider) &&
                             Service(artist.ExternalProvider) != service && FuzzyMatcher.NormalizeForMatching(artist.Name) == artistKey)
            .GroupBy(artist => Service(artist.ExternalProvider))
            .Select(group => group.OrderByDescending(artist => artist.AlbumCount ?? 0).Take(CandidatesPerService).ToArray());
        var failed = false;
        var own = new Lazy<Task<(HashSet<string> Titles, HashSet<string> Barcodes)>>(async () =>
        {
            var albums = await ownTask;
            return (albums.Select(album => FuzzyMatcher.NormalizeForMatching(album.Title)).ToHashSet(StringComparer.Ordinal),
                albums.Select(album => MusicAlbumReleases.NormalizeUpc(album.Upc)).OfType<string>().ToHashSet(StringComparer.Ordinal));
        });
        var found = await Task.WhenAll(candidates.Select(async group =>
        {
            foreach (var candidate in group)
            {
                List<Album> albums;
                try { albums = await providers.GetArtistAlbumsAsync(context, candidate.ExternalProvider!, candidate.ExternalId!); }
                catch (Exception error) when (error is not OperationCanceledException) { failed = true; continue; }
                var (titles, barcodes) = await own.Value;
                if (albums.Any(album => MusicAlbumReleases.NormalizeUpc(album.Upc) is { } upc && barcodes.Contains(upc) ||
                        titles.Contains(FuzzyMatcher.NormalizeForMatching(album.Title))))
                    return new Link(candidate.ExternalProvider!, candidate.ExternalId!);
            }
            return null;
        }));
        var result = found.OfType<Link>().ToArray();
        // An answer missing because a service failed is not kept, so the next visit asks again.
        if (result.Length == 0 && failed) throw new InvalidOperationException("A service could not be checked for this artist.");
        return result;
    }

    // Only the artist's own releases come along, filed under the artist being viewed so apps list them as its albums.
    private async Task<IEnumerable<Album>> OtherAlbumsAsync(ProtocolExecutionContext context, Link link, string pageId, string name)
    {
        List<Album> albums;
        try { albums = await providers.GetArtistAlbumsAsync(context, link.Provider, link.ArtistId); }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
        var artistKey = FuzzyMatcher.NormalizeForMatching(name);
        return albums.Where(album => string.IsNullOrWhiteSpace(album.Artist) || MusicCatalogMerge.LeadArtistMatches(album.Artist, artistKey))
            .Select(album => Filed(album, pageId, name)).ToArray();
    }

    /// <summary>
    /// The album with the viewed artist's id where its service only names them. Apps list the albums that carry the id as
    /// the artist's own and show all others as guest appearances, or not at all.
    /// </summary>
    internal static Album FiledUnder(Album album, string artistId, string name) =>
        !album.IsLocal && (string.IsNullOrWhiteSpace(album.ArtistId) || ProviderArtistCreditId.IsStandIn(album.ArtistId)) &&
        !string.IsNullOrWhiteSpace(name) &&
        (string.IsNullOrWhiteSpace(album.Artist) || MusicCatalogMerge.LeadArtistMatches(album.Artist, FuzzyMatcher.NormalizeForMatching(name)))
            ? Filed(album, artistId, name) : album;

    private static Album Filed(Album album, string artistId, string name)
    {
        var copy = album.Copy();
        if (string.IsNullOrWhiteSpace(copy.Artist)) copy.Artist = name;
        copy.ArtistId = artistId;
        // A joint credit such as "Tame Impala & JENNIE" keeps its words and opens the artist it was found under.
        if (album.Artists.Count > 0)
            copy.Artists = [new Artist { Id = artistId, Name = album.Artists[0].Name }, .. album.Artists.Skip(1)];
        return copy;
    }

    private static string Service(string? provider) => Matching.ServiceCatalog.Of(provider ?? "");
}
