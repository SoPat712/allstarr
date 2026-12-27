using allstarr.Core.Caching;
using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Filters;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

using allstarr.Controllers;
using allstarr.Controllers.ClientApi;

namespace allstarr.Core.ClientApiV2;

public sealed class V2SearchStream(IProtocolProviderGateway providers, MusicSearchService music,
    JellyfinProxyService proxy, JellyfinResponseBuilder builder, JellyfinItemResponseFilter itemFilter,
    IApplicationCache cache, TimeProvider clock, LibraryProviderResolver libraryProvider, IProviderRegistry registry,
    ILibrarySpellings? spellings = null, ListeningLibraries? libraries = null, ILogger<V2SearchStream>? logger = null,
    SearchLinkResolver? searchLinks = null, LibraryAlbumLinks? albumLinks = null)
{
    // Reading what a pasted link names comes before the search, so it gets a bound of its own.
    private static readonly TimeSpan LinkWait = TimeSpan.FromSeconds(4);

    // An answer that takes this long to handle is worth a line saying when each arrived and what it cost.
    private static readonly TimeSpan SlowAnswers = TimeSpan.FromMilliseconds(300);

    internal async Task<IActionResult> StreamAsync(HttpContext http, ProtocolExecutionContext execution, string query,
        int limit, HashSet<string> requested, Func<RankedSearchBatch, CancellationToken, Task> publish,
        Action<IReadOnlyList<RankedSearchRow>, CancellationToken>? prepare = null,
        ConcurrentDictionary<string, JsonElement>? libraryItems = null, IReadOnlySet<string>? sources = null)
    {
        var disconnected = http.RequestAborted;
        // A pasted link searches for what it names by its words and keeps only the rows that are it; a playlist link
        // answers with that playlist, and a link nothing reads with nothing.
        var link = searchLinks == null ? null : SearchLink.Parse(query);
        SearchLinkTarget? target = null;
        ExternalPlaylist? linkedPlaylist = null;
        if (link != null)
        {
            using var linkWait = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
            linkWait.CancelAfter(LinkWait);
            try
            {
                // A playlist only ever comes from the link's own service, or a source of the same catalogue; when neither
                // is among the named services the link isn't read. Other links are read first and then searched for.
                if (link.Kind == SearchLinkKind.Playlist)
                    linkedPlaylist = requested.Contains("Playlist") &&
                        sources?.Any(id => id == link.Service || OdesliService.NormalizeProviderId(id) == link.Service) != false
                        ? await searchLinks!.PlaylistAsync(execution, link, linkWait.Token) : null;
                else target = await searchLinks!.ResolveAsync(execution, link, linkWait.Token);
            }
            catch (OperationCanceledException) when (!disconnected.IsCancellationRequested) { }
            if (linkedPlaylist != null && sources?.Contains(linkedPlaylist.Provider) == false) linkedPlaylist = null;
            if (target is { Text.Length: > 0 }) query = target.Text;
            else target = null;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(2750), clock);
        // Past this nothing a snapshot waits for (song reads, artwork) is waited for any more: the final snapshot goes out
        // with what is known. Only the listener leaving stops it.
        using var publishingDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(disconnected, deadline.Token);
        var token = stop.Token;
        http.RequestAborted = token;
        http.Response.ContentType = "application/x-ndjson";
        http.Response.Headers.CacheControl = "no-store, no-transform";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        var headers = http.Request.Headers;
        // Every item names where it came from, so apps can label a library artist and a same-named service artist apart.
        var library = await libraryProvider.ResolveAsync(http, execution);
        // The library's id names the library alone; the other names are services.
        var asksLibrary = sources?.Contains(library.Id) != false;
        var services = sources?.Where(id => id != library.Id).ToHashSet(StringComparer.Ordinal);
        var asksServices = services is not { Count: 0 };
        var searching = services == null ? execution : execution with { SearchSources = services };
        var native = new NativeSearch(proxy, headers, execution, spellings, libraries, libraryItems, limit, requested);
        // Library songs found by the query's words join the media server's own results, from the chosen libraries only.
        var nativeTask = !asksLibrary ? Task.FromResult<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>>([]) :
            Task.Run(() => music.WithLibraryWordsAsync(execution, query, requested.Contains("Audio") ? limit : 0, native,
                native.ReadAsync(query, limit, requested, token), token, native.KeepChosenAsync), token);
        if (link != null)
        {
            var found = nativeTask;
            nativeTask = target == null ? Task.FromResult<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>>([]) :
                Task.Run(async () => (IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>)(await found)
                    .Where(item => SearchLinkResolver.Keeps(item, target)).ToArray(), token);
        }
        var sentIds = new HashSet<string>(StringComparer.Ordinal);
        var sentArtists = new List<Artist>();
        var seenArtists = new List<Artist>();
        // Per listed artist row: the services already shown on it, its own first.
        var alsoOnSources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using var publishingStop = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        var queuedLinks = new HashSet<string>(StringComparer.Ordinal);
        // Service artists that matched songs tie to a library artist are listed on it as alsoOn rather than as rows.
        var savedLinks = Task.Run(async () => await music.SavedArtistLinksAsync(execution, (await nativeTask)
            .Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Name).ToArray(), token), token);
        var capability = requested.SetEquals(["Playlist"]) ? ProviderCapabilityKind.Playlist : ProviderCapabilityKind.Metadata;
        var available = providers.GetProviderOrder(capability) ?? [];
        var sourceOrder = execution.Policy?.ApplyProviderAvailability(capability, available) ?? available;
        var preferred = sourceOrder.FirstOrDefault(id => services?.Contains(id) != false);
        var sections = new[] { ("Audio", "songs"), ("MusicAlbum", "albums"), ("MusicArtist", "artists"), ("Playlist", "playlists") }
            .Where(kind => requested.Contains(kind.Item1)).Select(kind => kind.Item2).ToArray();
        var snapshots = new RankedSearchSnapshots(query, limit, sections, preferred, clock, publish, async (rows, cancellation) =>
        {
            var artists = rows.Where(row => row.Artist != null).Select(row => row.Artist!).ToArray();
            var albums = rows.Where(row => row.Album != null).Select(row => row.Album!).ToArray();
            var songs = rows.Where(row => row.Song != null).Select(row => row.Song!).ToArray();
            await ArtistArtworkCache.PrepareSearchAsync(cache, execution, [], artists, albums, songs).WaitAsync(cancellation);
            foreach (var row in rows.Where(row => row.Artist != null))
                row.Item["ImageTags"] = JsonSerializer.SerializeToNode(builder.ConvertArtistToJellyfinItem(row.Artist!).GetValueOrDefault("ImageTags"));
        }, prepare, sourceOrder);
        var libraryTask = Task.Run(async () =>
        {
            try
            {
                var owned = await nativeTask;
                if (owned.Count > 0)
                {
                    var links = await savedLinks;
                    var libraryRows = BuildLibraryRows(execution, query, owned, requested, limit, library, links, native.Spelled, token);
                    await ReadAlbumAnswersAsync(libraryRows);
                    if (libraryRows.Count > 0)
                        await snapshots.AddLibraryAsync(libraryRows, token, MusicSearchService.LinkedKeys(links), native.Spelled);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { }
        }, token);
        // Without the answers an album stays a row of its own: someone may have said that it is another one.
        async Task ReadAlbumAnswersAsync(IReadOnlyList<RankedSearchRow> rows)
        {
            var albums = rows.Where(row => row.Native?.Kind == MusicItemKind.Album).ToArray();
            if (albumLinks == null || albums.Length == 0) return;
            try
            {
                var answers = await albumLinks.ReadAsync(execution, [.. albums.Select(row => row.Native!.Id)], token);
                foreach (var row in albums) row.AlbumFixes = answers.GetValueOrDefault(row.Native!.Id) ?? [];
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                logger?.LogDebug("Album answers could not be read for a search ({ErrorType})", error.GetType().Name);
            }
        }
        var publishing = snapshots.RunAsync(publishingStop.Token, publishingDeadline.Token);
        // The library knows no typos. Once the services agree on what a misspelt search means, it is asked for that too.
        var topNames = new List<(string Catalogue, IReadOnlyList<string> TopNames)>();
        var askedAgain = new Dictionary<string, Task>(StringComparer.Ordinal);
        void Hear(string provider, SearchListing? listing)
        {
            if (listing == null || !asksLibrary || link != null) return;
            topNames.Add((ServiceCatalog.Of(provider), listing.TopNames));
            if (SearchSpelling.Agreed(query, topNames) is { } meant && !askedAgain.ContainsKey(meant)) askedAgain[meant] = AskLibraryAgainAsync(meant);
        }
        async Task AskLibraryAgainAsync(string meant)
        {
            await Task.Yield();
            try
            {
                var found = await music.WithLibraryWordsAsync(execution, meant, requested.Contains("Audio") ? limit : 0, native,
                    native.SearchAgainAsync(meant, token), token, native.KeepChosenAsync);
                var known = (await nativeTask).Select(item => (item.Kind, item.Id)).ToHashSet();
                // They rank by the words people mean for as long as the services agree on them, so they carry no wording of their own.
                var more = found.Where(item => !known.Contains((item.Kind, item.Id))).Select(item => item with { LibrarySpelling = null }).ToArray();
                if (more.Length == 0) return;
                var links = await music.SavedArtistLinksAsync(execution,
                    more.Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Name).ToArray(), token);
                var rows = BuildLibraryRows(execution, query, more, requested, limit, library, links, null, token);
                await ReadAlbumAnswersAsync(rows);
                if (rows.Count > 0) await snapshots.AddLibraryAsync(rows, token, MusicSearchService.LinkedKeys(links));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { logger?.LogDebug("The library could not be asked for a corrected search ({ErrorType})", error.GetType().Name); }
        }
        var firstTies = FirstTiesAsync();
        async Task<IReadOnlySet<string>?> FirstTiesAsync()
        {
            try { return MusicSearchService.LinkedKeys(await savedLinks.WaitAsync(TiesWait, token)); }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
        }
        IReadOnlyList<string> late = [];
        // When each service's answer arrived, how long its own library check took and how long until its rows were added.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var answers = new List<(string Provider, double AtMs, double CheckMs, double TookMs)>();
        // Each answer is checked against the library as soon as it arrives, beside the others, so one service's slow
        // check doesn't keep the next from starting. Rows are added one answer at a time, in the order the answers came,
        // and the snapshots let the copy from the service first in the listener's order lead a row the others join.
        var handling = new List<Task>();
        var lastAdded = Task.CompletedTask;
        Task[] Handling() { lock (handling) return handling.ToArray(); }
        var cut = new List<string>();
        try
        {
            Task Answer(string provider, allstarr.Models.Search.SearchResult results, IReadOnlyList<ExternalPlaylist> playlists)
            {
                lock (handling)
                {
                    var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    handling.Add(HandleAsync(provider, results, playlists, lastAdded, added));
                    lastAdded = added.Task;
                }
                return Task.CompletedTask;
            }
            if (link == null && asksServices)
                late = await providers.StreamSearchAsync(searching with { SearchAsks = snapshots.Expect }, query, limit, requested.Contains("Audio"),
                    requested.Contains("MusicAlbum"), requested.Contains("MusicArtist"), requested.Contains("Playlist"),
                    (provider, results, playlists, _) => Answer(provider, results, playlists), token);
            else if (target != null && asksServices)
                late = await providers.StreamSearchAsync(searching, query, limit, requested.Contains("Audio"),
                    requested.Contains("MusicAlbum"), requested.Contains("MusicArtist"), false,
                    (provider, results, _, _) => Answer(provider, SearchLinkResolver.Keep(results, target), []), token);
            else if (linkedPlaylist != null)
                await Answer(linkedPlaylist.Provider, new(), [linkedPlaylist]);
            await Task.WhenAll(Handling());
            // An answer the search ran out of time for while handling it is as late as one that never came.
            lock (cut) if (cut.Count > 0) late = late.Concat(cut).Distinct(StringComparer.Ordinal).ToArray();
            async Task HandleAsync(string provider, allstarr.Models.Search.SearchResult results, IReadOnlyList<ExternalPlaylist> playlists,
                Task earlierAdded, TaskCompletionSource added)
            {
                var arrived = System.Diagnostics.Stopwatch.GetTimestamp();
                var checkMs = 0d;
                try
                {
                    // The services' search moves on to its next answer at once.
                    await Task.Yield();
                    var check = await CheckAsync(results, token);
                    checkMs = System.Diagnostics.Stopwatch.GetElapsedTime(arrived).TotalMilliseconds;
                    await earlierAdded.WaitAsync(token);
                    Task taken;
                    try { taken = await AddRowsAsync(provider, results, playlists, check.Owned, check.NativeSongs, check.Projected, token); }
                    finally { added.TrySetResult(); }
                    // The snapshot loop takes the rows when it is free; the next answer's rows needn't wait for that.
                    await taken;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { lock (cut) cut.Add(provider); }
                finally
                {
                    // An answer that never got to add its rows doesn't hold back the ones after it.
                    added.TrySetResult();
                    lock (answers)
                        answers.Add((provider, System.Diagnostics.Stopwatch.GetElapsedTime(started, arrived).TotalMilliseconds, checkMs,
                            System.Diagnostics.Stopwatch.GetElapsedTime(arrived).TotalMilliseconds));
                }
            }
            // What only this answer needs: its songs checked against the listener's library.
            async Task<(IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>> Owned, Song[] NativeSongs,
                IReadOnlyList<MusicSearchEntry<Dictionary<string, object?>>> Projected)> CheckAsync(
                allstarr.Models.Search.SearchResult results, CancellationToken cancellation)
            {
                var owned = nativeTask.IsCompletedSuccessfully ? nativeTask.Result : [];
                await ArtistArtworkCache.PrepareSearchAsync(cache, execution,
                    owned.Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Payload), results.Artists,
                    results.Albums, results.Songs);
                var nativeSongs = owned.Where(item => item.Kind == MusicItemKind.Song && execution.Policy?.Includes(item.ExplicitContentLyrics) != false)
                    .Select(item => new Song
                    {
                        Title = item.Name,
                        Artist = item.ArtistText ?? "",
                        Album = item.AlbumText ?? "",
                        PreciseDuration = item.DurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                        ExplicitContentLyrics = item.ExplicitContentLyrics
                    }).ToArray();
                var projected = await music.ProjectSearchSongsAsync(execution, results.Songs, native, cancellation).WaitAsync(cancellation);
                // A service song stays a service song when the listener's only copy is in a library they left out.
                if (libraries != null && projected.Where(entry => entry is { Native: not null, Origin: not null })
                        .Select(entry => entry.Native!.Id).Distinct(StringComparer.Ordinal).ToArray() is { Length: > 0 } copies)
                {
                    var chosen = (await libraries.KeepChosenAsync(execution, copies, cancellation)).ToHashSet(StringComparer.Ordinal);
                    if (chosen.Count < copies.Length)
                        projected = projected.Select(entry => entry is { Native: { } copy, Origin: { } origin } && !chosen.Contains(copy.Id)
                            ? new() { Song = origin } : entry).ToArray();
                }
                return (owned, nativeSongs, projected);
            }
            // Returns once the rows are written or handed to the snapshot loop, with the task that ends when the loop takes them.
            async Task<Task> AddRowsAsync(string provider, allstarr.Models.Search.SearchResult results, IReadOnlyList<ExternalPlaylist> playlists,
                IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>> owned, Song[] nativeSongs,
                IReadOnlyList<MusicSearchEntry<Dictionary<string, object?>>> projected, CancellationToken cancellation)
            {
                // A service song Allstarr matched to a library song is kept: it joins that song's row, or stands in for
                // it when the library search didn't list it.
                var libraryCopies = new Dictionary<Song, string>(ReferenceEqualityComparer.Instance);
                foreach (var entry in projected)
                    if (entry is { Native: { } copy, Origin: { } origin }) libraryCopies.TryAdd(origin, copy.Id);
                var projectedSongs = projected.Where(item => item.Song != null).Select(item => item.Song!)
                    .Concat(libraryCopies.Keys).ToArray();
                var knownDurationTitles = nativeSongs.Concat(projectedSongs)
                    .Where(song => (song.PreciseDuration?.TotalSeconds ?? song.Duration) is > 0)
                    .Select(song => SearchRelevanceRanker.RecordingTitle(song.Title, song.Artist, song.AlbumArtist)).ToHashSet(StringComparer.Ordinal);
                var relevance = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
                double Cached(object item, Func<double> read)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!relevance.TryGetValue(item, out var score)) relevance[item] = score = read();
                    return score;
                }
                double SongScore(Song song)
                {
                    var score = Cached(song, () => SearchRelevanceRanker.ScoreSong(query, song, cancellationToken: cancellation));
                    return (song.PreciseDuration?.TotalSeconds ?? song.Duration) is not > 0 &&
                        knownDurationTitles.Contains(SearchRelevanceRanker.RecordingTitle(song.Title, song.Artist, song.AlbumArtist))
                            ? RankedSearchRow.WithKnownDuration(score) : score;
                }
                double AlbumScore(Album album) => Cached(album, () => SearchRelevanceRanker.ScoreAlbum(query, album, cancellation));
                double ArtistScore(Artist artist) => Cached(artist, () => SearchRelevanceRanker.ScoreArtist(query, artist.Name, cancellationToken: cancellation));
                double PlaylistScore(ExternalPlaylist playlist) => Cached(playlist, () => SearchRelevanceRanker.Score(query, playlist.Name, playlist.CuratorName, cancellationToken: cancellation));
                Hear(provider, results.Listing);
                var items = new List<RankedSearchRow>();
                var alsoOn = new List<(string Id, JsonObject Entry)>();
                // Service artists that open to nothing stay out; same-named ones are checked for next time.
                seenArtists.AddRange(results.Artists);
                music.ProbeArtists(execution, seenArtists, owned.Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Name));
                var providerName = registry.TryGet(provider, out var descriptor) ? descriptor!.DisplayName : provider;
                if (savedLinks is { IsCompletedSuccessfully: true })
                {
                    // A same-named library artist without links gets song matching queued so a later search can tie them.
                    var serviceNames = results.Artists.Select(artist => Normalize(artist.Name)).ToHashSet(StringComparer.Ordinal);
                    foreach (var name in owned.Where(item => item.Kind == MusicItemKind.Artist && !savedLinks.Result.ContainsKey(item.Name) &&
                                 serviceNames.Contains(Normalize(item.Name))).Select(item => item.Name))
                        if (queuedLinks.Add(name)) await music.QueueArtistLinkAsync(execution, name, cancellation);
                }
                void Add(Dictionary<string, object?> item, double score, string section, Song? song = null, Artist? artist = null,
                    Album? album = null, ExternalPlaylist? playlist = null)
                {
                    item["score"] = score;
                    var local = song?.IsLocal == true;
                    item["source"] = local ? library.Id : provider;
                    item["sourceName"] = local ? library.Name : providerName;
                    var row = new RankedSearchRow(JsonSerializer.SerializeToNode(item)!.AsObject(), section, song, artist, album, playlist)
                    { LibraryCopy = song != null ? libraryCopies.GetValueOrDefault(song) : null };
                    row.Scores[query] = song != null ? relevance[song] : score;
                    items.Add(row);
                }
                // Every copy is listed; the snapshots join only proven ones into one row. A song that is already listed goes
                // along too, once per service: its place in this service's answer counts.
                foreach (var song in projectedSongs.DistinctBy(song => song.Id).OrderByDescending(SongScore).Take(limit))
                {
                    cancellation.ThrowIfCancellationRequested();
                    Add(builder.ConvertSongToJellyfinItem(song), SongScore(song), "songs", song);
                }
                foreach (var album in results.Albums.OrderByDescending(AlbumScore).Take(limit))
                    // Library albums and artists never hide a same-named service result. The snapshots join another
                    // service's copy of the same release into one row.
                    if (sentIds.Add("MusicAlbum:" + album.Id)) Add(builder.ConvertAlbumToJellyfinItem(album), AlbumScore(album), "albums", album: album);
                // An artist tied to a library artist is shown on that row. It never stands for the same-named artists
                // nothing ties, or they would leave the results with it.
                // The library's ties are read beside the services and are nearly always there first. A service that
                // answers sooner, as a repeated search does, waits a moment for them, once for the whole search; a
                // slow library holds nothing back.
                var tied = savedLinks is { IsCompletedSuccessfully: true } ? MusicSearchService.LinkedKeys(savedLinks.Result) : await firstTies;
                foreach (var artist in results.Artists.Where(artist => !music.IsEmptyArtist(artist) && !MusicSearchService.IsLinked(artist, tied))
                             .OrderByDescending(ArtistScore).Take(limit))
                {
                    if (sentIds.Contains("MusicArtist:" + artist.Id)) continue;
                    // Each name has one streaming artist; a same-named one from any service joins it instead of being its own row.
                    if (sentArtists.FirstOrDefault(sent => Normalize(sent.Name) == Normalize(artist.Name)) is { } twin)
                    {
                        // One entry per service: several same-named accounts on one service add nothing for the app to show.
                        if (alsoOnSources[twin.Id].Add(provider))
                            alsoOn.Add((twin.Id, new JsonObject { ["source"] = provider, ["sourceName"] = providerName, ["id"] = artist.Id }));
                        continue;
                    }
                    sentIds.Add("MusicArtist:" + artist.Id);
                    sentArtists.Add(artist);
                    alsoOnSources[artist.Id] = [provider];
                    Add(requested.SetEquals(["MusicArtist"]) ? builder.ConvertArtistForQuery(artist) : builder.ConvertArtistToJellyfinItem(artist),
                        ArtistScore(artist), "artists", artist: artist);
                }
                foreach (var playlist in playlists.OrderByDescending(PlaylistScore).Take(limit))
                    if (sentIds.Add("Playlist:" + playlist.Id)) Add(builder.ConvertPlaylistToAlbumItem(playlist),
                        PlaylistScore(playlist), "playlists", playlist: playlist);
                var shaped = new JsonResult(new { Items = items.OrderByDescending(item => item.Score).Select(item => item.Item).ToArray() });
                await itemFilter.PrepareAsync(shaped, http).WaitAsync(cancellation);
                var rows = JsonSerializer.SerializeToNode(shaped.Value)!["Items"];
                var byId = items.ToDictionary(item => item.Item["Id"]!.GetValue<string>());
                var prepared = rows!.AsArray().OfType<JsonObject>().Select(row =>
                    byId[row["Id"]!.GetValue<string>()] with { Item = row }).ToArray();
                return snapshots.AddAsync(provider, prepared, cancellation, alsoOn, results.Listing);
            }
            try { await Task.WhenAll(askedAgain.Values.Append(libraryTask)).WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { }
            snapshots.Complete(late);
            await publishing.WaitAsync(publishingStop.Token);
            LogAnswers(answers, late);
            if (!token.IsCancellationRequested)
                http.Response.OnCompleted(async () =>
                {
                    try
                    {
                        if (nativeTask.IsCompletedSuccessfully)
                            await music.RecordArtistCandidatesAsync(execution, nativeTask.Result
                                .Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Name).ToArray(), seenArtists, disconnected);
                    }
                    catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
                });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (disconnected.IsCancellationRequested) { }
        finally
        {
            // However the search ended, a listener still there gets the final snapshot: its waits end by the publishing
            // deadline, so this does not take long.
            if (!publishing.IsCompleted && !disconnected.IsCancellationRequested)
            {
                snapshots.Complete(late);
                try { await publishing.WaitAsync(publishingStop.Token); }
                catch (Exception) { }
            }
            // The final snapshot is the last line, so the app sees the stream end now rather than once reads it no longer
            // needs have wound down.
            if (publishing.IsCompletedSuccessfully && !disconnected.IsCancellationRequested)
                try { await http.Response.CompleteAsync(); }
                catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
                {
                    logger?.LogDebug("Search could not end its response early ({ErrorType})", error.GetType().Name);
                }
            await publishingStop.CancelAsync();
            if (publishing is { IsCompleted: false })
                try { await publishing; }
                catch (OperationCanceledException) when (publishingStop.IsCancellationRequested) { }
            await stop.CancelAsync();
            // An answer still being handled uses this request, so it ends first.
            try { await Task.WhenAll(Handling()); }
            catch (Exception) { }
            http.RequestAborted = disconnected;
        }
        return new EmptyResult();
    }

    // A line goes out whole or not at all: it is serialized in full before any of it is written, in one write, so a
    // cancellation can never leave half a snapshot for the app to choke on.
    internal static async Task WriteResponseAsync(HttpContext http, object value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(line)) JsonSerializer.Serialize(writer, value, value.GetType());
        line.Write("\n"u8);
        await http.Response.Body.WriteAsync(line.WrittenMemory, cancellationToken);
        await http.Response.Body.FlushAsync(cancellationToken);
    }

    // Each answer reads "provider at arrival+check+add": when it arrived, how long its own library check took, and how long
    // adding its rows took after that, waiting for its turn included. Answers are checked side by side, so the slowest one,
    // not their sum, is what a snapshot waits for.
    private void LogAnswers(List<(string Provider, double AtMs, double CheckMs, double TookMs)> answers, IReadOnlyList<string> late)
    {
        (string Provider, double AtMs, double CheckMs, double TookMs)[] handled;
        lock (answers) handled = answers.OrderBy(answer => answer.AtMs).ToArray();
        if (logger == null || handled.Length == 0) return;
        var slowest = handled.Max(answer => answer.TookMs);
        logger.Log(slowest >= SlowAnswers.TotalMilliseconds ? LogLevel.Information : LogLevel.Debug,
            "Search handled {Answers} answers, the first {FirstMs:0} ms in and the last done {DoneMs:0} ms in, the slowest taking {SlowestMs:0} ms, with {Late} late ({Handled})",
            handled.Length, handled[0].AtMs, handled.Max(answer => answer.AtMs + answer.TookMs), slowest, late.Count,
            string.Join(", ", handled.Select(answer => FormattableString.Invariant(
                $"{answer.Provider} at {answer.AtMs:0}+{answer.CheckMs:0}+{answer.TookMs - answer.CheckMs:0}"))));
    }

    internal const string CombinedSource = "allstarr", CombinedSourceName = "Allstarr";
    private static readonly TimeSpan TiesWait = TimeSpan.FromMilliseconds(150);

    private static string Normalize(string? value) => FuzzyMatcher.NormalizeForMatching(value ?? "");

    private List<RankedSearchRow> BuildLibraryRows(ProtocolExecutionContext execution, string query,
        IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>> owned,
        HashSet<string> requested, int limit, ItemDetailsProvider source,
        IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>> links, string? spelled, CancellationToken token)
    {
        // Items found through the library's own spelling of the query are scored against that spelling too.
        var relevance = new Dictionary<object, Dictionary<string, double>>(ReferenceEqualityComparer.Instance);
        double Cached(object item, string text, Func<double> read)
        {
            token.ThrowIfCancellationRequested();
            if (!relevance.TryGetValue(item, out var scores)) relevance[item] = scores = new(StringComparer.Ordinal);
            if (!scores.TryGetValue(text, out var score)) scores[text] = score = read();
            return score;
        }
        double Best(object item, Func<string, double> score) => spelled == null ? Cached(item, query, () => score(query)) :
            Math.Max(Cached(item, query, () => score(query)), Cached(item, spelled, () => score(spelled)));
        var rows = new List<RankedSearchRow>();
        void AddNative(JsonObject item, string section, NativeMusicItem<Dictionary<string, object?>> native, double? score = null)
        {
            token.ThrowIfCancellationRequested();
            var row = new RankedSearchRow(item, section, Native: AsObjectPayload(native));
            row.Scores[query] = score ?? (native.Kind == MusicItemKind.Album && native.AlbumMetadata != null
                ? SearchRelevanceRanker.Score(query, native.Name, native.ArtistText, cancellationToken: token) : relevance[native][query]);
            if (native.Kind == MusicItemKind.Song && spelled != null) row.Scores[spelled] = relevance[native][spelled];
            rows.Add(row);
        }
        if (requested.Contains("Audio"))
        {
            var songs = owned.Where(item => item.Kind == MusicItemKind.Song &&
                execution.Policy?.Includes(item.ExplicitContentLyrics) != false);
            double Scored(NativeMusicItem<Dictionary<string, object?>> s, string q) => SearchRelevanceRanker.ScoreSong(q, s.Name, s.ArtistText, s.AlbumText, s.AlbumArtistText, s.DurationSeconds, provenRecording: true, cancellationToken: token);
            // A song found by the query's words in another spelling or order also scores against the library's own wording.
            double SongScore(NativeMusicItem<Dictionary<string, object?>> s) => Math.Max(Best(s, q => Scored(s, q)),
                s.LibrarySpelling is { } own ? Cached(s, own, () => Scored(s, own)) : 0);
            foreach (var song in songs.OrderByDescending(SongScore).Take(limit))
            {
                var score = SongScore(song);
                var itemNode = JsonSerializer.SerializeToNode(song.Payload)!.AsObject();
                itemNode["score"] = score;
                itemNode["source"] = source.Id;
                itemNode["sourceName"] = source.Name;
                AddNative(itemNode, "songs", song, song.LibrarySpelling != null ? score : null);
            }
        }
        if (requested.Contains("MusicAlbum"))
        {
            var albums = owned.Where(item => item.Kind == MusicItemKind.Album &&
                (execution.Policy?.Preferences.ExplicitFilter != "CleanOnly" || execution.Policy.Includes(item.ExplicitContentLyrics)));
            double AlbumScore(NativeMusicItem<Dictionary<string, object?>> a) => Best(a, q => a.AlbumMetadata != null ? SearchRelevanceRanker.ScoreAlbum(q, a.AlbumMetadata, token) : SearchRelevanceRanker.Score(q, a.Name, a.ArtistText, cancellationToken: token));
            foreach (var album in albums.OrderByDescending(AlbumScore).Take(limit))
            {
                var score = AlbumScore(album);
                var itemNode = JsonSerializer.SerializeToNode(album.Payload)!.AsObject();
                itemNode["score"] = score;
                itemNode["source"] = source.Id;
                itemNode["sourceName"] = source.Name;
                AddNative(itemNode, "albums", album);
            }
        }
        if (requested.Contains("MusicArtist"))
        {
            var artists = owned.Where(item => item.Kind == MusicItemKind.Artist);
            foreach (var artist in artists.OrderByDescending(a => Best(a, q => SearchRelevanceRanker.ScoreArtist(q, a.Name, a.ArtistText, cancellationToken: token))).Take(limit))
            {
                var score = Best(artist, q => SearchRelevanceRanker.ScoreArtist(q, artist.Name, artist.ArtistText, cancellationToken: token));
                var itemNode = JsonSerializer.SerializeToNode(artist.Payload)!.AsObject();
                itemNode["score"] = score;
                itemNode["source"] = source.Id;
                itemNode["sourceName"] = source.Name;
                // A library artist that songs tie to service artists is one combined entry: labelled Allstarr, with every part in alsoOn.
                if (links.GetValueOrDefault(artist.Name) is { Count: > 0 } alsoOn)
                {
                    itemNode["alsoOn"] = JsonSerializer.SerializeToNode(new[] { new { source = source.Id, sourceName = source.Name, id = artist.Id } }
                        .Concat(alsoOn.Select(link => new
                        {
                            source = link.ProviderId,
                            sourceName = registry.TryGet(link.ProviderId, out var descriptor) ? descriptor!.DisplayName : link.ProviderId,
                            id = ProtocolProviderGateway.ProtocolItemId(new(link.ProviderId, ProviderResourceKind.Artist, link.ArtistId))
                        })));
                    itemNode["source"] = CombinedSource;
                    itemNode["sourceName"] = CombinedSourceName;
                }
                AddNative(itemNode, "artists", artist);
            }
        }
        if (requested.Contains("Playlist"))
        {
            var playlists = owned.Where(item => item.Kind == MusicItemKind.Playlist);
            foreach (var playlist in playlists.OrderByDescending(p => Best(p, q => SearchRelevanceRanker.Score(q, p.Name, p.ArtistText, cancellationToken: token))).Take(limit))
            {
                var score = Best(playlist, q => SearchRelevanceRanker.Score(q, playlist.Name, playlist.ArtistText, cancellationToken: token));
                var itemNode = JsonSerializer.SerializeToNode(playlist.Payload)!.AsObject();
                itemNode["score"] = score;
                itemNode["source"] = source.Id;
                itemNode["sourceName"] = source.Name;
                AddNative(itemNode, "playlists", playlist);
            }
        }
        return rows;
    }

    private static NativeMusicItem<object> AsObjectPayload<T>(NativeMusicItem<T> item) where T : class =>
        new(item.Kind, item.Id, item.Name, item.ArtistText, item.Payload)
        {
            AlbumMetadata = item.AlbumMetadata,
            DurationSeconds = item.DurationSeconds,
            PlayCount = item.PlayCount,
            ExplicitContentLyrics = item.ExplicitContentLyrics,
            AlbumText = item.AlbumText,
            AlbumArtistText = item.AlbumArtistText,
            LibrarySpelling = item.LibrarySpelling
        };

    // With libraryItems, the songs found also bring what their tracks are built from, and are kept there, so the tracks
    // are not read from the media server again.
    private sealed class NativeSearch(JellyfinProxyService proxy, IHeaderDictionary headers, ProtocolExecutionContext context,
        ILibrarySpellings? spellings = null, ListeningLibraries? libraries = null,
        ConcurrentDictionary<string, JsonElement>? libraryItems = null, int searchLimit = 0, HashSet<string>? searchTypes = null)
        : INativeMusicSearch<Dictionary<string, object?>>
    {
        private Task<IReadOnlyList<string>?>? chosen;

        private void AskForTracks(Dictionary<string, string> parameters, IEnumerable<string> types)
        {
            if (libraryItems == null || !types.Contains("Audio", StringComparer.OrdinalIgnoreCase)) return;
            parameters["Fields"] = V2TrackReader.LibraryFields;
            parameters["enableUserData"] = "true";
        }

        // A song that came back without its media or the listener's data was not read as asked; its track reads it again.
        private void Keep(JsonElement rows)
        {
            if (libraryItems == null) return;
            foreach (var item in rows.EnumerateArray())
                if (item.TryGetProperty("Type", out var type) && type.GetString() == "Audio" &&
                    item.TryGetProperty("Id", out var id) && id.GetString() is { Length: > 0 } itemId &&
                    item.TryGetProperty("MediaSources", out var media) && media.ValueKind == JsonValueKind.Array &&
                    item.TryGetProperty("UserData", out var data) && data.ValueKind == JsonValueKind.Object)
                    libraryItems[itemId] = item.Clone();
        }

        // The music libraries the listener chose, when that is fewer than they can open; null searches all of them.
        private async Task<IReadOnlyList<string>?> ChosenAsync(CancellationToken token)
        {
            if (libraries == null) return null;
            try { return await libraries.NarrowedAsync(context, token); }
            // Search never fails over the choice; it searches every library instead.
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
        }

        /// <summary>Keeps the library songs in the libraries the listener chose; all of them without a choice.</summary>
        public async Task<IReadOnlyList<string>> KeepChosenAsync(IReadOnlyList<string> ids, CancellationToken token) =>
            libraries != null && await (chosen ??= ChosenAsync(token)) is { } selected
                ? await libraries.KeepInAsync(context, ids, selected, token) : ids;

        /// <summary>The library's own spelling of the query, when it differs ("cybersex" → "Cyber Sex").</summary>
        public string? Spelled { get; private set; }

        public async Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> ReadAsync(string query, int limit,
            HashSet<string> types, CancellationToken token)
        {
            // Both searches share the listener's choice of libraries, read once.
            if (libraries != null) chosen ??= ChosenAsync(token);
            // The media server can't split a joined word, so it is asked again with the library's own spelling, as soon
            // as that is known rather than after the typed word's answer. It starts first: it leaves this thread at once,
            // and the typed search may not.
            var respelled = RespelledAsync(query, limit, types, token);
            var typed = QueryAsync(query, limit, types, token);
            var found = await typed;
            var more = await respelled;
            return more.Count == 0 ? found : found.Concat(more).DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }

        private async Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> RespelledAsync(string query, int limit,
            HashSet<string> types, CancellationToken token)
        {
            if (spellings == null) return [];
            // The spelling is read from the database, which answers on the calling thread; the typed search is not held up.
            await Task.Yield();
            try { Spelled = await spellings.RespellAsync(context, query, token); }
            catch (Exception error) when (error is not OperationCanceledException) { Spelled = null; }
            return Spelled == null ? [] : await QueryAsync(Spelled, limit, types, token);
        }

        public async Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> SearchAgainAsync(string spelling, CancellationToken token) =>
            searchLimit <= 0 || searchTypes == null ? [] : await QueryAsync(spelling, searchLimit, searchTypes, token);

        private async Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> QueryAsync(string query, int limit,
            HashSet<string> types, CancellationToken token)
        {
            var queryTypes = types.ToArray();
            var selected = await (chosen ??= ChosenAsync(token));
            if (selected == null) return await QueryAsync(query, limit, queryTypes, null, token);
            // Library results follow "Your music libraries", as mixes and Made for you do: one search per chosen library.
            // Playlists belong to no music library, so they are searched on their own.
            var music = queryTypes.Where(type => !type.Equals("Playlist", StringComparison.OrdinalIgnoreCase)).ToArray();
            var searches = music.Length == 0 ? [] : selected.Select(library => QueryAsync(query, limit, music, library, token)).ToList();
            if (music.Length < queryTypes.Length) searches.Add(QueryAsync(query, limit, ["Playlist"], null, token));
            return (await Task.WhenAll(searches)).SelectMany(found => found).DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }

        private async Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> QueryAsync(string query, int limit,
            IReadOnlyCollection<string> queryTypes, string? library, CancellationToken token)
        {
            try
            {
                var parameters = new Dictionary<string, string>
                {
                    ["SearchTerm"] = query,
                    ["IncludeItemTypes"] = string.Join(',', queryTypes),
                    ["Fields"] = "ProviderIds",
                    ["Recursive"] = "true",
                    ["Limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
                if (library != null) parameters["ParentId"] = library;
                AskForTracks(parameters, queryTypes);
                // An album hit says how many of its songs the library holds.
                if (queryTypes.Contains("MusicAlbum", StringComparer.OrdinalIgnoreCase)) parameters["Fields"] += ",ChildCount";
                var (body, status) = await proxy.GetJsonAsync(JellyfinItemRoutes.Items(context.VerifiedBackendPrincipalId),
                    parameters, headers, token);
                using (body)
                {
                    if (status != 200 || body?.RootElement.TryGetProperty("Items", out var rows) != true) return [];
                    Keep(rows);
                    return rows.EnumerateArray().Select(item => JellyfinController.ToNativeSearchItem(item.Deserialize<Dictionary<string, object?>>() ?? []))
                        .OfType<NativeMusicItem<Dictionary<string, object?>>>().ToArray();
                }
            }
            catch (HttpRequestException) { return []; }
        }

        public Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> SearchAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>>([]);

        public async Task<IReadOnlyList<NativeMusicItem<Dictionary<string, object?>>>> GetSongsAsync(
            IReadOnlyList<string> ids, CancellationToken cancellationToken)
        {
            if (ids.Count == 0) return [];
            var parameters = new Dictionary<string, string>
            {
                ["Ids"] = string.Join(',', ids),
                ["IncludeItemTypes"] = "Audio",
                ["Limit"] = ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            AskForTracks(parameters, ["Audio"]);
            var (body, status) = await proxy.GetJsonAsync(JellyfinItemRoutes.Items(context.VerifiedBackendPrincipalId),
                parameters, headers, cancellationToken);
            using (body)
            {
                if (status != 200 || body == null || !body.RootElement.TryGetProperty("Items", out var rows)) return [];
                Keep(rows);
                return rows.EnumerateArray().Select(item => JellyfinController.ToNativeSearchItem(item.Deserialize<Dictionary<string, object?>>() ?? []))
                    .OfType<NativeMusicItem<Dictionary<string, object?>>>()
                    .Where(item => item.Kind == MusicItemKind.Song && ids.Contains(item.Id, StringComparer.Ordinal))
                    .DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
            }
        }

        public async Task<NativeMusicItem<Dictionary<string, object?>>?> GetSongAsync(string id, CancellationToken cancellationToken)
        {
            var (body, status) = await proxy.GetJsonAsync(JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, id),
                null, headers, cancellationToken);
            using (body)
            {
                if (status != 200 || body == null || !body.RootElement.TryGetProperty("Id", out var found) || found.GetString() != id)
                    return null;
                var item = JellyfinController.ToNativeSearchItem(body.RootElement.Deserialize<Dictionary<string, object?>>() ?? []);
                return item?.Kind == MusicItemKind.Song ? item : null;
            }
        }
    }
}
