using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// Extends native artists and albums with what providers hold beyond the library.
/// A linked service artist (shared songs or a person's answer) adds its albums to the library artist's page. Without a
/// link, a same-named artist's albums are shown there only when it has an album the library holds, so a namesake's
/// discography never leaks in; that shared album only shapes this page and never links the two artists anywhere else.
/// Every linked service contributes, and names alone never link.
/// </summary>
public sealed class MusicCatalogMerge(IProtocolProviderGateway providers, ILibraryArtistLinks? links = null, EmptyServiceArtists? emptyArtists = null)
{
    private const int CandidateArtists = 5;

    /// <summary>
    /// How long a library page waits for service additions, the same bound a service artist's page gives other
    /// services. The library's own items never wait longer on a service: what is not ready by then is left out, and
    /// the services' answers still fill their caches for the next visit.
    /// </summary>
    internal static readonly TimeSpan AdditionsWait = TimeSpan.FromSeconds(2.5);

    public Task<IReadOnlyList<Album>> MissingArtistAlbumsAsync(
        ProtocolExecutionContext context,
        string artistName,
        IReadOnlyCollection<Album> libraryAlbums) =>
        WithinWaitAsync(context, () => FindMissingArtistAlbumsAsync(context, artistName, libraryAlbums));

    /// <summary>
    /// Provider songs missing from a library album: the provider album must have the same
    /// title, or the same title with an edition suffix, and be led by the same artist. Only songs a source available
    /// to the listener can play are added.
    /// </summary>
    public Task<IReadOnlyList<Song>> MissingAlbumSongsAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        IReadOnlyCollection<string> librarySongTitles) =>
        WithinWaitAsync(context, () => FindMissingAlbumSongsAsync(context, albumTitle, artistName, librarySongTitles));

    /// <summary>
    /// Service albums a library album may be, with their songs: the same title, or the same title with an edition
    /// suffix, led by the same artist, from the services the listener plays from automatically, in the listener's
    /// order. Bounded like the protocols' missing songs; nothing found in time, or a service failing, gives none.
    /// </summary>
    public Task<IReadOnlyList<Album>> AlbumTwinCandidatesAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        int limit) =>
        WithinWaitAsync(context, () => FindAlbumTwinCandidatesAsync(context, albumTitle, artistName, limit));

    private static async Task<IReadOnlyList<T>> WithinWaitAsync<T>(ProtocolExecutionContext context, Func<Task<IReadOnlyList<T>>> find)
    {
        // Some sources do real work before their first await, so this runs off the request to keep the wait honest.
        var work = Task.Run(find);
        // A late failure belongs to the service alone; observing it keeps it out of the unobserved-task log.
        _ = work.ContinueWith(late => _ = late.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            return await work.WaitAsync(AdditionsWait, context.CancellationToken);
        }
        catch (TimeoutException)
        {
            return work.IsCompletedSuccessfully ? work.Result : Array.Empty<T>();
        }
    }

    private async Task<IReadOnlyList<Album>> FindMissingArtistAlbumsAsync(
        ProtocolExecutionContext context,
        string artistName,
        IReadOnlyCollection<Album> libraryAlbums)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (artistKey.Length == 0) return [];
        var owned = libraryAlbums.Select(album => FuzzyMatcher.NormalizeForMatching(album.Title)).ToHashSet(StringComparer.Ordinal);
        // The artist search does not depend on the linked albums, so both are read at once.
        var searching = owned.Count > 0 ? providers.SearchAsync(context, artistName, 0, 0, 20) : null;
        var linked = await SongLinksAsync(context, artistName);
        var services = linked.Select(link => Service(link.ProviderId)).ToHashSet(StringComparer.Ordinal);
        var albums = (await Task.WhenAll(linked.Select(link => AlbumsAsync(context, link.ProviderId, link.ArtistId))))
            .SelectMany(found => found).ToList();
        if (searching != null)
        {
            var candidates = (await searching).Artists
                .Where(artist => !string.IsNullOrEmpty(artist.ExternalId) && !string.IsNullOrEmpty(artist.ExternalProvider) &&
                                 FuzzyMatcher.NormalizeForMatching(artist.Name) == artistKey && emptyArtists?.IsEmpty(artist) != true).ToArray();
            if (links != null && context.Actor?.EffectiveUserId is { } owner)
                await links.RecordCandidatesAsync(owner, [artistName], candidates, context.CancellationToken);
            var chosen = candidates.Where(artist => !services.Contains(Service(artist.ExternalProvider!)))
                .OrderByDescending(artist => artist.AlbumCount ?? 0).Take(CandidateArtists).ToArray();
            // Each candidate's catalog is read at once rather than one after another; they are still weighed in order.
            var catalogs = chosen.Select(candidate => AlbumsAsync(context, candidate.ExternalProvider!, candidate.ExternalId!)).ToArray();
            for (var index = 0; index < chosen.Length; index++)
            {
                var candidate = chosen[index];
                if (services.Contains(Service(candidate.ExternalProvider!))) continue;
                var catalog = await catalogs[index];
                if (!catalog.Any(album => owned.Contains(FuzzyMatcher.NormalizeForMatching(album.Title)))) continue;
                services.Add(Service(candidate.ExternalProvider!));
                albums.AddRange(catalog);
            }
        }
        if (albums.Count == 0) return [];
        var nativeIds = libraryAlbums.Select(album => album.Id).ToHashSet(StringComparer.Ordinal);
        return MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(libraryAlbums.Concat(albums)))
            .Where(album => !album.IsLocal || !nativeIds.Contains(album.Id)).ToList();
    }

    private async Task<IReadOnlyList<LibraryArtistLink>> SongLinksAsync(ProtocolExecutionContext context, string artistName)
    {
        if (links == null || context.Actor?.EffectiveUserId is not { } owner) return [];
        // Links only add albums; when they can't be read the page falls back to shared albums.
        try
        {
            var found = await links.ReadAsync(owner, artistName, context.CancellationToken);
            // Matching runs in the background, so the next visit can use songs instead of names.
            if (found.Count == 0) await links.RequestAsync(owner, artistName, context.CancellationToken);
            return found;
        }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
    }

    // One service failing leaves the others' albums on the page.
    private async Task<List<Album>> AlbumsAsync(ProtocolExecutionContext context, string provider, string artistId)
    {
        try { return await providers.GetArtistAlbumsAsync(context, provider, artistId); }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
    }

    private static string Service(string provider) => ServiceCatalog.Of(provider);

    private async Task<IReadOnlyList<Song>> FindMissingAlbumSongsAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        IReadOnlyCollection<string> librarySongTitles)
    {
        var titleKey = FuzzyMatcher.NormalizeForMatching(albumTitle);
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (titleKey.Length == 0 || artistKey.Length == 0) return [];
        var result = await providers.SearchAsync(context, $"{artistName} {albumTitle}", 0, 10, 0);
        var match = result.Albums.FirstOrDefault(album => IsAlbumCandidate(album, albumTitle, artistKey));
        if (match == null) return [];
        var full = await providers.GetAlbumAsync(context, match.ExternalProvider!, match.ExternalId!);
        if (full == null) return [];
        var owned = librarySongTitles.Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal);
        var missing = full.Songs.Where(song => owned.Add(FuzzyMatcher.NormalizeForMatching(song.Title))).ToList();
        // A library album only gains songs this listener can play, as search lists them; the rest would fail in the app.
        return missing.Count == 0 ? missing : await providers.ListPlayableSongsAsync(context, missing);
    }

    private async Task<IReadOnlyList<Album>> FindAlbumTwinCandidatesAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        int limit)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (FuzzyMatcher.NormalizeForMatching(albumTitle).Length == 0 || artistKey.Length == 0 || context.Actor is not { } actor) return [];
        try
        {
            // Songs offered in place of the library's must be playable for this listener, from a source used automatically.
            var order = (await providers.GetPlayableProviderOrderAsync(actor, context.CancellationToken))
                .Where(provider => context.Policy?.IsAutomatic(provider) != false).ToArray();
            if (order.Length == 0) return [];
            var result = await providers.SearchAsync(context, $"{artistName} {albumTitle}", 0, 10, 0);
            // A service's "Hi, It's Me - EP" is the library's "Hi, It's Me", as for a service album's library album.
            var plain = FuzzyMatcher.WithoutAlbumFormat(albumTitle);
            int Rank(Album album) => Array.IndexOf(order, AppleMusicClient.NormalizeProviderId(album.ExternalProvider ?? ""));
            var chosen = (result?.Albums ?? []).Where(album => IsAlbumCandidate(album, plain, artistKey, withoutFormat: true) && Rank(album) >= 0)
                .OrderBy(Rank).Take(limit).ToArray();
            // Each album is read at once; an album its service can't give is left out, as stored metadata comes first.
            var full = await Task.WhenAll(chosen.Select(async album =>
            {
                try
                {
                    var stored = await providers.GetStoredAlbumAsync(context, album.ExternalProvider!, album.ExternalId!);
                    return stored is { Songs.Count: > 0 } ? stored
                        : await providers.GetAlbumAsync(context, album.ExternalProvider!, album.ExternalId!) ?? stored;
                }
                catch (Exception error) when (error is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
                {
                    return null;
                }
            }));
            return full.OfType<Album>().Where(album => album.Songs.Count > 0).ToArray();
        }
        // A service failing leaves the library album as it is.
        catch (Exception error) when (error is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    private static bool IsAlbumCandidate(Album album, string albumTitle, string artistKey, bool withoutFormat = false) =>
        !string.IsNullOrEmpty(album.ExternalId) && !string.IsNullOrEmpty(album.ExternalProvider) &&
        IsSameAlbum(withoutFormat ? FuzzyMatcher.WithoutAlbumFormat(album.Title) : album.Title, albumTitle) &&
        LeadArtistMatches(album.Artist, artistKey);

    // "Visions" matches "Visions (Deluxe Edition)" but not "Starhand Visions" or "Visions of Gideon".
    internal static bool IsSameAlbum(string? candidate, string libraryTitle)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var candidateKey = FuzzyMatcher.NormalizeForMatching(candidate);
        var titleKey = FuzzyMatcher.NormalizeForMatching(libraryTitle);
        if (candidateKey == titleKey) return true;
        return FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(candidate)) == titleKey ||
               FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(libraryTitle)) == candidateKey;
    }

    internal static bool LeadArtistMatches(string? credit, string artistKey)
    {
        if (string.IsNullOrWhiteSpace(credit)) return false;
        if (FuzzyMatcher.NormalizeForMatching(credit) == artistKey) return true;
        var lead = FuzzyMatcher.SplitCredits(credit).FirstOrDefault();
        return lead != null && FuzzyMatcher.NormalizeForMatching(lead) == artistKey;
    }
}
