using System.Collections.Concurrent;
using allstarr.Core.Caching;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Providers.Apple;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>How far a search for a library album's service albums got, for whoever goes by what it did not find.</summary>
public sealed class AlbumSearchReport
{
    /// <summary>The services were searched, though one of them may not have answered.</summary>
    public bool Searched { get; internal set; }
    /// <summary>Every service answered in time, with the songs of every album it named.</summary>
    public bool Complete { get; internal set; }
    /// <summary>Whether to ask MusicBrainz for the barcodes of an album its songs don't settle; a page never waits for that.</summary>
    public bool ReadBarcodes { get; init; }

    /// <summary>Songs at the same place on the library album and on a service album proven to be it, whose titles differ.</summary>
    internal IReadOnlyList<Matching.AlbumPlace> SamePlaces { get; set; } = [];

    internal void NothingToAsk() => Searched = Complete = true;
    internal void NotRead() => Searched = Complete = false;
}

/// <summary>
/// Extends library artists and albums with what services hold beyond the library. A linked service artist adds its albums;
/// without a link, a same-named artist's are shown only when it has an album the library holds, and that never links them.
/// </summary>
public sealed partial class MusicCatalogMerge(IProtocolProviderGateway providers, ILibraryArtistLinks? links = null, EmptyServiceArtists? emptyArtists = null,
    IApplicationCache? cache = null, TimeProvider? clock = null, LibraryAlbumLinks? albumLinks = null)
{
    // Of the same-named artists a service has, the ones whose albums are compared with the library's.
    private const int CandidatesPerService = 2;

    /// <summary>
    /// How long a library page waits for service additions, the same bound a service artist's page gives other
    /// services. The library's own items never wait longer on a service: what is not ready by then is left out, and
    /// the services' answers still fill their caches for the next visit.
    /// </summary>
    internal static readonly TimeSpan AdditionsWait = TimeSpan.FromSeconds(2.5);

    public async Task<IReadOnlyList<Album>> MissingArtistAlbumsAsync(
        ProtocolExecutionContext context,
        string artistName,
        IReadOnlyCollection<Album> libraryAlbums,
        string? libraryArtistId = null)
    {
        if (FuzzyMatcher.NormalizeForMatching(artistName).Length == 0) return [];
        // A person's answer about who this artist is counts on the next visit, so the links are part of the page.
        var linked = await SongLinksAsync(context, artistName);
        var albums = await KeptAsync(context, "artist-albums", [artistName,
            string.Join(',', linked.Select(link => $"{link.ProviderId}:{link.ArtistId}").Order(StringComparer.Ordinal)),
            .. libraryAlbums.Select(album => album.Title).Order(StringComparer.Ordinal)], AdditionsWait,
            (during, soon) => FindMissingArtistAlbumsAsync(during, artistName, libraryAlbums, linked, soon), KeepArtistAlbums);
        if (libraryArtistId == null) return albums;
        var serviceIds = linked.Select(link => ServiceCatalog.Key(link.ProviderId, link.ArtistId)).ToHashSet(StringComparer.Ordinal);
        return albums.Select(album => StreamingArtistCatalog.FiledUnderLibraryArtist(album, libraryArtistId, artistName, serviceIds)).ToArray();
    }

    /// <summary>
    /// Provider songs missing from a library album: the provider album must have the same
    /// title, or the same title with an edition suffix, and be led by the same artist. A person's answer about
    /// <paramref name="libraryAlbumId"/> goes before both. Only songs a source available to the listener can play are added.
    /// </summary>
    public async Task<IReadOnlyList<Song>> MissingAlbumSongsAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        IReadOnlyCollection<string> librarySongTitles,
        string? libraryAlbumId = null,
        string? release = null)
    {
        // A person's answer about which album this is counts on the next visit, so the answers are part of the page.
        var answers = await AlbumAnswersAsync(context, libraryAlbumId, release);
        var songs = await KeptAsync(context, "album-songs-agreed", [albumTitle, artistName,
            .. answers.Select(fix => $"{fix.ProviderId}:{fix.AlbumId}:{fix.Same}").Order(StringComparer.Ordinal),
            .. librarySongTitles.Order(StringComparer.Ordinal)], AlbumAdditionsWait,
            (during, soon) => FindMissingAlbumSongsAsync(during, albumTitle, artistName, librarySongTitles, answers, soon), KeepAlbumSongs);
        if (songs.Count == 0) return songs;
        // A song played since it was kept goes by its recording's id everywhere else, and hearts are looked up by that id.
        // Should that fail, the songs are still there to play.
        try { await providers.UseKnownSongIdsAsync(context, songs); }
        catch (Exception error) when (error is not OperationCanceledException) { }
        return songs;
    }

    /// <summary>
    /// Service albums a library album may be, with their songs: the same title, or with an edition suffix, by the same artist,
    /// from the listener's automatic services in order. An album still being read when the time is up is left out.
    /// </summary>
    public async Task<IReadOnlyList<Album>> AlbumTwinCandidatesAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        int limit,
        TimeSpan? wait = null,
        AlbumSearchReport? report = null)
    {
        var found = new ConcurrentDictionary<int, Album>();
        var search = new AlbumSearchReport();
        await WithinWaitAsync(context, async () =>
        {
            await FindAlbumTwinCandidatesAsync(context, albumTitle, artistName, limit, found, search);
            return (IReadOnlyList<Album>)[];
        }, wait);
        // Noted before the albums are taken: a search that ran out of time goes on, and what it finds later isn't in them.
        if (report != null) (report.Complete, report.Searched) = (search.Complete, search.Searched);
        return found.ToArray().OrderBy(item => item.Key).Select(item => item.Value).ToArray();
    }

    /// <summary>
    /// The sources a library album's service album may come from, in the listener's search order, including those cooling down.
    /// When two sources read one service, the one listed first names its albums, as it names songs.
    /// </summary>
    public async Task<IReadOnlyList<ProtocolAlbumSource>> AlbumTwinSourcesAsync(ProtocolExecutionContext context) =>
        context.Actor == null ? [] : (await providers.GetAlbumSourcesAsync(context) ?? []).Where(source => source.Playable).ToArray();

    private static async Task<IReadOnlyList<T>> WithinWaitAsync<T>(ProtocolExecutionContext context, Func<Task<IReadOnlyList<T>>> find,
        TimeSpan? wait = null)
    {
        // Some sources do real work before their first await, so this runs off the request to keep the wait honest.
        var work = Task.Run(find);
        // A late failure belongs to the service alone; observing it keeps it out of the unobserved-task log.
        _ = work.ContinueWith(late => _ = late.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            return await work.WaitAsync(wait ?? AdditionsWait, context.CancellationToken);
        }
        catch (TimeoutException)
        {
            return work.IsCompletedSuccessfully ? work.Result : Array.Empty<T>();
        }
    }

    private async Task<Additions<Album>> FindMissingArtistAlbumsAsync(
        ProtocolExecutionContext context,
        string artistName,
        IReadOnlyCollection<Album> libraryAlbums,
        IReadOnlyList<LibraryArtistLink> linked,
        Task soon)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        var owned = libraryAlbums.Select(MusicAlbumReleases.PlainTitleKey).ToHashSet(StringComparer.Ordinal);
        // The artist search does not depend on the linked albums, so both are read at once.
        var searching = owned.Count > 0 ? InTimeAsync(context, () => providers.SearchAsync(context, artistName, 0, 0, 20), soon) : null;
        var linkedAlbums = await Task.WhenAll(linked.Select(link => AlbumsAsync(context, link.ProviderId, link.ArtistId, soon)));
        // A linked source can fail while another of the listener's reads the same service. The service is covered once it
        // gives albums; until then only the linked artist may come from the search.
        var services = linked.Where((_, index) => linkedAlbums[index] is { Count: > 0 }).Select(link => Service(link.ProviderId))
            .ToHashSet(StringComparer.Ordinal);
        var known = linked.ToLookup(link => Service(link.ProviderId), link => ServiceCatalog.Key(link.ProviderId, link.ArtistId), StringComparer.Ordinal);
        bool IsLinked(Artist artist) => known[Service(artist.ExternalProvider!)].Contains(ServiceCatalog.Key(artist.ExternalProvider!, artist.ExternalId!));
        var albums = linkedAlbums.OfType<List<Album>>().SelectMany(found => Led(found, artistKey)).ToList();
        var answered = albums.Count > 0;
        var part = linkedAlbums.Contains(null);
        var late = false;
        if (searching != null)
        {
            var search = await searching;
            part |= late = search?.Incomplete != false;
            var artists = search?.Artists ?? [];
            answered |= artists.Count > 0;
            var candidates = artists
                .Where(artist => !string.IsNullOrEmpty(artist.ExternalId) && !string.IsNullOrEmpty(artist.ExternalProvider) &&
                                 FuzzyMatcher.NormalizeForMatching(artist.Name) == artistKey && emptyArtists?.IsEmpty(artist) != true).ToArray();
            if (links != null && context.Actor?.EffectiveUserId is { } owner)
                await links.RecordCandidatesAsync(owner, [artistName], candidates, context.CancellationToken);
            // Every service gets its turn, in the listener's order. Two sources of one service can both have an artist, so
            // the second is there should the first fail.
            var chosen = candidates.Where(artist => Service(artist.ExternalProvider!) is var service && !services.Contains(service) &&
                    (!known.Contains(service) || IsLinked(artist)))
                .GroupBy(artist => Service(artist.ExternalProvider!), StringComparer.Ordinal)
                .SelectMany(service => service.GroupBy(artist => ServiceCatalog.Key(artist.ExternalProvider!, artist.ExternalId!), StringComparer.Ordinal)
                    .OrderByDescending(artist => artist.Max(item => item.AlbumCount ?? 0)).Take(CandidatesPerService))
                .SelectMany(artist => artist).ToArray();
            // Each candidate's catalog is read at once rather than one after another; they are still weighed in order.
            var catalogs = chosen.Select(candidate => AlbumsAsync(context, candidate.ExternalProvider!, candidate.ExternalId!, soon)).ToArray();
            for (var index = 0; index < chosen.Length; index++)
            {
                var candidate = chosen[index];
                if (services.Contains(Service(candidate.ExternalProvider!))) continue;
                if (await catalogs[index] is not { } catalog)
                {
                    part = true;
                    continue;
                }
                if (catalog.Count == 0 || !IsLinked(candidate) &&
                    !catalog.Any(album => owned.Contains(MusicAlbumReleases.PlainTitleKey(album)))) continue;
                services.Add(Service(candidate.ExternalProvider!));
                albums.AddRange(Led(catalog, artistKey));
            }
        }
        // Somebody was still at work when the time was up, so it is worth a second look.
        late |= part && soon.IsCompleted;
        if (albums.Count == 0) return new([], !answered ? AskAgainAfterNothing : part ? AskAgainAfterPart : AskAgainAfter, late);
        var nativeIds = libraryAlbums.Select(album => album.Id).ToHashSet(StringComparer.Ordinal);
        return new(MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(libraryAlbums.Concat(albums)))
            .Where(album => !album.IsLocal || !nativeIds.Contains(album.Id)).ToList(), part ? AskAgainAfterPart : AskAgainAfter, late);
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
            return (await ListenerArtistSources.OwnAsync(providers, context,
                    found.Select(link => new ArtistServiceLink(link.ProviderId, link.ArtistId, "songs")).ToArray()))
                .Select(link => new LibraryArtistLink(link.Provider, link.ArtistId)).ToArray();
        }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
    }

    private Task<List<Album>?> AlbumsAsync(ProtocolExecutionContext context, string provider, string artistId, Task soon) =>
        InTimeAsync(context, () => providers.GetArtistAlbumsAsync(context, provider, artistId), soon);

    // Some services list what an artist only appears on among their albums, and the page files every one under the artist.
    // A service that knows the artist by another name leads none of them here, so its list stays as it is.
    private static IReadOnlyList<Album> Led(IReadOnlyList<Album> catalog, string artistKey)
    {
        var led = catalog.Where(album => string.IsNullOrWhiteSpace(album.Artist) || LeadArtistMatches(album.Artist, artistKey)).ToArray();
        return led.Length > 0 ? led : catalog;
    }

    private static string Service(string provider) => ServiceCatalog.Of(provider);

    // How many albums of the same name and artist are read to find the library's.
    private const int SameNamedAlbums = 3;

    private async Task<Additions<Song>> FindMissingAlbumSongsAsync(
        ProtocolExecutionContext context,
        string albumTitle,
        string artistName,
        IReadOnlyCollection<string> librarySongTitles,
        IReadOnlyList<LibraryAlbumFix> answers,
        Task soon)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (string.IsNullOrWhiteSpace(albumTitle) || artistKey.Length == 0) return new([], AskAgainAfter);
        // The library's "Back to You" is the service's "Back to You (feat. Bebe Rexha)".
        var owned = librarySongTitles.Select(AlbumSongs.TitleKey).ToHashSet(StringComparer.Ordinal);
        var full = await AnsweredAlbumAsync(context, answers);
        var answered = full != null;
        var someLate = false;
        string[] heard = full == null ? [] : [full.ExternalProvider ?? ""];
        if (full == null)
        {
            var cleanOnly = context.Policy?.Preferences.ExplicitFilter == "CleanOnly";
            var result = await providers.SearchAsync(context, $"{artistName} {albumTitle}", 0, 10, 0);
            // Every service's closest edition first, then every service's next.
            var rounds = result.Albums.Where(album => IsAlbumCandidate(album, albumTitle, artistKey) &&
                !answers.Any(fix => !fix.Same && fix.Covers(album.ExternalProvider!, album.ExternalId!)))
                .GroupBy(album => Service(album.ExternalProvider!), StringComparer.Ordinal)
                .SelectMany(group => group.OrderBy(album => MusicAlbumReleases.EditionDistance(album.Title, album.IsExplicit, albumTitle, cleanOnly))
                    .Select((album, index) => (Album: album, Index: index)))
                .GroupBy(item => item.Index, item => item.Album).OrderBy(round => round.Key).Take(SameNamedAlbums).ToArray();
            if (rounds.Length == 0)
                return new([], result.Albums.Count == 0 ? AskAgainAfterNothing : result.Incomplete ? AskAgainAfterPart : AskAgainAfter, result.Incomplete);
            foreach (var round in rounds)
            {
                (var read, someLate) = await ReadRoundAsync(context, [.. round], soon);
                answered |= read.Count > 0;
                // An artist can have two albums of one name, self-titled ones above all. The one the library has shares a song
                // with it; another one's songs don't belong on its page.
                int Lacking(Album album) => owned.Except(album.Songs.Select(song => AlbumSongs.TitleKey(song.Title)), StringComparer.Ordinal).Count();
                full = AlbumSongs.MostAgreed([.. read.Select(item => item.Album).Where(album => owned.Count == 0 || Lacking(album) < owned.Count)],
                    album => album, Lacking, albumTitle, cleanOnly);
                if (full == null) continue;
                heard = [.. read.Where(item => !ServiceAlbumReads.IsPartial(item.Album)).Select(item => item.Source)];
                break;
            }
        }
        if (full == null) return new([], answered ? AskAgainAfter : AskAgainAfterNothing);
        // An album cut short by its service is read whole a little later.
        var stands = ServiceAlbumReads.IsPartial(full) ? AskAgainAfterPart : AlbumAgainAfter;
        var missing = full.Songs.Where(song => owned.Add(AlbumSongs.TitleKey(song.Title))).ToList();
        // A library album only gains songs this listener can play, as search lists them; the rest would fail in the app.
        if (missing.Count == 0) return new(missing, stands, someLate) { Heard = heard };
        var playable = await providers.ListPlayableSongsAsync(context, missing);
        // None at all is a source that is paused, more likely than an album of songs that never play.
        return playable.Count == 0 ? new(playable, AskAgainAfterPart, someLate) : new(playable, stands, someLate) { Heard = heard };
    }

    // These albums with their songs, as far as their services give them before the page is put together; if none does, the
    // first that comes after it.
    private async Task<(IReadOnlyList<(string Source, Album Album)> Read, bool SomeLate)> ReadRoundAsync(ProtocolExecutionContext context,
        IReadOnlyList<Album> albums, Task soon)
    {
        var reads = albums.Select(async album =>
        {
            try
            {
                return await providers.GetAlbumAsync(context, album.ExternalProvider!, album.ExternalId!) is { Songs.Count: > 0 } full
                    ? (album.ExternalProvider!, full) : ((string Source, Album Album)?)null;
            }
            catch (Exception) when (!context.CancellationToken.IsCancellationRequested) { return null; }
        }).ToArray();
        await Task.WhenAny(Task.WhenAll(reads), soon);
        while (true)
        {
            var late = reads.Where(read => !read.IsCompleted).ToArray();
            var arrived = (await Task.WhenAll(reads.Except(late))).OfType<(string Source, Album Album)>().ToArray();
            if (arrived.Length > 0 || late.Length == 0) return (arrived, late.Length > 0);
            await Task.WhenAny(late);
        }
    }

    // The album a person said this library album is, from the first of the listener's sources that has it. Its songs
    // needn't share a title with the library's.
    private async Task<Album?> AnsweredAlbumAsync(ProtocolExecutionContext context, IReadOnlyList<LibraryAlbumFix> answers)
    {
        var chosen = answers.Where(fix => fix.Same).ToArray();
        if (chosen.Length == 0) return null;
        foreach (var source in await AlbumTwinSourcesAsync(context))
            foreach (var fix in chosen.Where(fix => Service(fix.ProviderId) == Service(source.ProviderId)))
                try
                {
                    if (await providers.GetAlbumAsync(context, source.ProviderId, ServiceCatalog.IdAt(source.ProviderId, fix.ProviderId, fix.AlbumId))
                        is { Songs.Count: > 0 } album) return album;
                }
                // Another source, or the search, may still have it.
                catch (Exception) when (!context.CancellationToken.IsCancellationRequested) { }
        return null;
    }

    private async Task<IReadOnlyList<LibraryAlbumFix>> AlbumAnswersAsync(ProtocolExecutionContext context, string? libraryAlbumId, string? release)
    {
        if (albumLinks == null || string.IsNullOrWhiteSpace(libraryAlbumId)) return [];
        // Without them the songs decide, as for an album nobody answered for.
        try { return (await albumLinks.ReadAsync(context, [libraryAlbumId], context.CancellationToken, _ => release)).GetValueOrDefault(libraryAlbumId) ?? []; }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
    }

    private async Task FindAlbumTwinCandidatesAsync(ProtocolExecutionContext context, string albumTitle, string artistName,
        int limit, ConcurrentDictionary<int, Album> found, AlbumSearchReport report)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (string.IsNullOrWhiteSpace(albumTitle) || artistKey.Length == 0 || context.Actor == null)
        {
            report.NothingToAsk();
            return;
        }
        try
        {
            var order = (await AlbumTwinSourcesAsync(context)).Select(source => source.ProviderId).ToList();
            if (order.Count == 0)
            {
                report.NothingToAsk();
                return;
            }
            var result = await providers.SearchAsync(context, $"{artistName} {albumTitle}", 0, 10, 0);
            int Rank(Album album) => order.IndexOf(AppleMusicClient.NormalizeProviderId(album.ExternalProvider ?? ""));
            // Every service's closest edition goes before any service's second, so a service with several editions of the
            // album doesn't crowd out another service.
            var cleanOnly = context.Policy?.Preferences.ExplicitFilter == "CleanOnly";
            var chosen = (result?.Albums ?? []).Where(album => IsAlbumCandidate(album, albumTitle, artistKey) && Rank(album) >= 0)
                .GroupBy(Rank).SelectMany(group => group.OrderBy(album => MusicAlbumReleases.EditionDistance(album.Title, album.IsExplicit, albumTitle, cleanOnly))
                    .Select((album, index) => (Album: album, Rank: group.Key, Index: index)))
                .OrderBy(item => item.Index).ThenBy(item => item.Rank).Take(limit).OrderBy(item => item.Rank).ThenBy(item => item.Index)
                .Select(item => item.Album).ToArray();
            report.Searched = result != null;
            await CollectAlbumsAsync(context, chosen.Select(album => (album.ExternalProvider!, album.ExternalId!)), found);
            report.Complete = result is { Incomplete: false } && found.Count == chosen.Length;
        }
        // A service failing leaves the library album as it is.
        catch (Exception) when (!context.CancellationToken.IsCancellationRequested) { }
    }

    // The stored album with its songs; one stored without them, or with fewer than it says it has, is asked for again.
    private async Task<Album?> ReadFullAlbumAsync(ProtocolExecutionContext context, string provider, string externalId)
    {
        var stored = await providers.GetStoredAlbumAsync(context, provider, externalId);
        if (stored is { Songs.Count: > 0 } && !ServiceAlbumReads.IsPartial(stored)) return stored;
        try
        {
            return await providers.GetAlbumAsync(context, provider, externalId) is { } read && read.Songs.Count >= (stored?.Songs.Count ?? 0) ? read : stored;
        }
        catch (Exception) when (stored is { Songs.Count: > 0 } && !context.CancellationToken.IsCancellationRequested) { return stored; }
    }

    // Each album is read at once; one its service can't give is left out.
    private Task CollectAlbumsAsync(ProtocolExecutionContext context, IEnumerable<(string Provider, string ExternalId)> albums,
        ConcurrentDictionary<int, Album> found, bool storedOnly = false) => Task.WhenAll(albums.Select(async (album, position) =>
        {
            try
            {
                if (await (storedOnly ? providers.GetStoredAlbumAsync(context, album.Provider, album.ExternalId)
                    : ReadFullAlbumAsync(context, album.Provider, album.ExternalId)) is { Songs.Count: > 0 } full) found[position] = full;
            }
            catch (Exception) when (!context.CancellationToken.IsCancellationRequested) { }
        }));

    /// <summary>Joins the copies these releases of one album have of each song, behind the page that proved them one album.</summary>
    public void RememberAlbumCopies(ProtocolExecutionContext context, IReadOnlyList<IReadOnlyList<Song>> songs) => providers.RememberAlbumCopies(context, songs);

    /// <summary>
    /// These service albums with their songs, for as long as a page waits for service additions: one its service can't
    /// give in time is left out. With <paramref name="storedOnly"/> no service is asked, only what is stored of them.
    /// </summary>
    public async Task<IReadOnlyList<Album>> ReadAlbumsAsync(ProtocolExecutionContext context, IReadOnlyList<(string Provider, string ExternalId)> albums,
        bool storedOnly = false, TimeSpan? wait = null)
    {
        if (albums.Count == 0) return [];
        var found = new ConcurrentDictionary<int, Album>();
        await WithinWaitAsync(context, async () =>
        {
            await CollectAlbumsAsync(context, albums, found, storedOnly);
            return (IReadOnlyList<Album>)[];
        }, wait);
        return found.ToArray().OrderBy(item => item.Key).Select(item => item.Value).ToArray();
    }

    private static bool IsAlbumCandidate(Album album, string albumTitle, string artistKey) =>
        !string.IsNullOrEmpty(album.ExternalId) && !string.IsNullOrEmpty(album.ExternalProvider) &&
        IsSameAlbum(album.Title, albumTitle) &&
        LeadArtistMatches(album.Artist, artistKey);

    // "Visions" matches "Visions (Deluxe Edition)" but not "Starhand Visions" or "Visions of Gideon", and a title a service
    // prints with stars matches the one the file spells out. Whoever asks lets the songs decide in the end.
    internal static bool IsSameAlbum(string? candidate, string libraryTitle)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var (theirs, ours) = (FuzzyMatcher.AlbumNameForMatching(candidate), FuzzyMatcher.AlbumNameForMatching(libraryTitle));
        return FuzzyMatcher.AlbumTitleKey(theirs) == FuzzyMatcher.AlbumTitleKey(ours) ||
            (theirs.Contains('*') || ours.Contains('*')) && FuzzyMatcher.TitlesEqualAllowingCensoring(theirs, ours);
    }

    internal static bool LeadArtistMatches(string? credit, string artistKey)
    {
        if (string.IsNullOrWhiteSpace(credit)) return false;
        if (FuzzyMatcher.NormalizeForMatching(credit) == artistKey) return true;
        var lead = FuzzyMatcher.SplitCredits(credit).FirstOrDefault();
        return lead != null && FuzzyMatcher.NormalizeForMatching(lead) == artistKey;
    }
}
