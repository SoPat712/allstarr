using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Controllers.ClientApi;
using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Filters;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using LibraryItem = allstarr.Core.Music.NativeMusicItem<System.Collections.Generic.Dictionary<string, object?>>;
using SearchEntry = allstarr.Core.Music.MusicSearchEntry<System.Collections.Generic.Dictionary<string, object?>>;

namespace allstarr.Core.ClientApiV2;

/// <summary>Searches the library and the services at once and publishes ranked snapshots as their answers arrive.</summary>
public sealed partial class V2SearchStream(IProtocolProviderGateway providers, MusicSearchService music,
    JellyfinProxyService proxy, JellyfinResponseBuilder builder, JellyfinItemResponseFilter itemFilter,
    IApplicationCache cache, TimeProvider clock, LibraryProviderResolver libraryProvider, IProviderRegistry registry,
    ILibrarySpellings? spellings = null, ListeningLibraries? libraries = null, ILogger<V2SearchStream>? logger = null,
    SearchLinkResolver? searchLinks = null, LibraryAlbumLinks? albumLinks = null)
{
    internal const string CombinedSource = "allstarr", CombinedSourceName = "Allstarr";

    // Reading what a pasted link names comes before the search, so it gets a bound of its own.
    private static readonly TimeSpan LinkWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TiesWait = TimeSpan.FromMilliseconds(150);
    // An answer that takes this long to handle is worth a line in the regular log.
    private static readonly TimeSpan SlowAnswers = TimeSpan.FromMilliseconds(300);

    // One search while it runs. The services' answers are checked side by side but added one at a time, so what only
    // adding them touches needs no lock.
    private sealed class SearchRun(HttpContext http, ProtocolExecutionContext execution, string query, int limit, HashSet<string> requested,
        ItemDetailsProvider library, CancellationToken token)
    {
        public readonly HttpContext Http = http;
        public readonly ProtocolExecutionContext Execution = execution;
        public readonly string Query = query;
        public readonly int Limit = limit;
        public readonly HashSet<string> Requested = requested;
        public readonly ItemDetailsProvider Library = library;
        public readonly CancellationToken Token = token;
        public required bool AsksLibrary { get; init; }
        public required bool FromLink { get; init; }
        public required NativeSearch Native { get; init; }

        public Task<IReadOnlyList<LibraryItem>> Owned = null!;
        /// <summary>Service artists that matched songs tie to a library artist; they are listed on it as alsoOn, not as rows.</summary>
        public Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>>> SavedLinks = null!;
        public Task<IReadOnlySet<string>?> FirstTies = null!;
        public RankedSearchSnapshots Snapshots = null!;

        public readonly HashSet<string> SentIds = new(StringComparer.Ordinal);
        public readonly List<Artist> SentArtists = [];
        public readonly List<Artist> SeenArtists = [];
        /// <summary>Per listed artist row: the services already shown on it, its own first.</summary>
        public readonly Dictionary<string, HashSet<string>> AlsoOnSources = new(StringComparer.Ordinal);
        public readonly HashSet<string> QueuedLinks = new(StringComparer.Ordinal);
        public readonly List<(string Catalogue, IReadOnlyList<string> TopNames)> TopNames = [];
        public readonly Dictionary<string, Task> AskedAgain = new(StringComparer.Ordinal);

        public readonly long AskedAt = Stopwatch.GetTimestamp();
        private readonly List<Task> handling = [];
        private readonly List<AnswerTiming> timings = [];
        private readonly List<string> cut = [];
        private Task lastAdded = Task.CompletedTask;

        /// <summary>Starts handling an answer; it is given the task that ends when the answer before it has added its rows.</summary>
        public void Take(Func<Task, TaskCompletionSource, Task> handle)
        {
            lock (handling)
            {
                var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                handling.Add(handle(lastAdded, added));
                lastAdded = added.Task;
            }
        }

        public Task Handled()
        {
            lock (handling) return Task.WhenAll(handling.ToArray());
        }

        public void Cut(string provider)
        {
            lock (cut) cut.Add(provider);
        }

        /// <summary>An answer the search ran out of time for while handling it is as late as one that never came.</summary>
        public IReadOnlyList<string> WithCut(IReadOnlyList<string> late)
        {
            lock (cut) return cut.Count == 0 ? late : late.Concat(cut).Distinct(StringComparer.Ordinal).ToArray();
        }

        public void Timed(AnswerTiming timing)
        {
            lock (timings) timings.Add(timing);
        }

        public AnswerTiming[] Timings()
        {
            lock (timings) return timings.OrderBy(answer => answer.AtMs).ToArray();
        }
    }

    // When a service's answer arrived, how long its own library check took and how long until its rows were added.
    private sealed record AnswerTiming(string Provider, double AtMs, double CheckMs, double TookMs);

    internal async Task<IActionResult> StreamAsync(HttpContext http, ProtocolExecutionContext execution, string query,
        int limit, HashSet<string> requested, Func<RankedSearchBatch, CancellationToken, Task> publish,
        Action<IReadOnlyList<RankedSearchRow>, CancellationToken>? prepare = null,
        ConcurrentDictionary<string, JsonElement>? libraryItems = null, IReadOnlySet<string>? sources = null)
    {
        var disconnected = http.RequestAborted;
        // A pasted link searches for what it names by its words and keeps only the rows that are it; a playlist link
        // answers with that playlist, and a link nothing reads with nothing.
        var link = searchLinks == null ? null : SearchLink.Parse(query);
        var (target, linkedPlaylist) = link == null ? (null, null) : await ReadLinkAsync(execution, link, requested, sources, disconnected);
        query = target?.Text ?? query;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(2750), clock);
        // Past this no snapshot waits for song reads or artwork any more: the final one goes out with what is known.
        using var publishingDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(disconnected, deadline.Token);
        using var publishingStop = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        var token = stop.Token;
        http.RequestAborted = token;
        StartResponse(http);
        // The library's id names the library alone; the other sources are services.
        var library = await libraryProvider.ResolveAsync(http, execution);
        var services = sources?.Where(id => id != library.Id).ToHashSet(StringComparer.Ordinal);
        var search = new SearchRun(http, execution, query, limit, requested, library, token)
        {
            AsksLibrary = sources?.Contains(library.Id) != false,
            FromLink = link != null,
            Native = new(proxy, http.Request.Headers, execution, spellings, libraries, libraryItems, limit, requested)
        };
        search.Owned = !search.AsksLibrary || link != null && target == null ? Task.FromResult<IReadOnlyList<LibraryItem>>([])
            : Task.Run(() => ReadLibraryAsync(search, target), token);
        search.SavedLinks = Task.Run(async () => await music.SavedArtistLinksAsync(execution, ArtistNames(await search.Owned), token), token);
        var capability = requested.SetEquals(["Playlist"]) ? ProviderCapabilityKind.Playlist : ProviderCapabilityKind.Metadata;
        var available = providers.GetProviderOrder(capability) ?? [];
        var sourceOrder = execution.Policy?.ApplyProviderAvailability(capability, available) ?? available;
        var sections = new[] { ("Audio", "songs"), ("MusicAlbum", "albums"), ("MusicArtist", "artists"), ("Playlist", "playlists") }
            .Where(kind => requested.Contains(kind.Item1)).Select(kind => kind.Item2).ToArray();
        search.Snapshots = new RankedSearchSnapshots(query, limit, sections, sourceOrder.FirstOrDefault(id => services?.Contains(id) != false), clock,
            publish, (rows, cancellation) => PrepareArtworkAsync(execution, rows, cancellation), prepare, sourceOrder);
        var libraryRows = Task.Run(() => AddLibraryRowsAsync(search), token);
        var publishing = search.Snapshots.RunAsync(publishingStop.Token, publishingDeadline.Token);
        search.FirstTies = FirstTiesAsync(search);
        IReadOnlyList<string> late = [];
        try
        {
            if (services is { Count: 0 } || link != null && target == null)
            {
                if (linkedPlaylist != null) TakeAnswer(search, linkedPlaylist.Provider, new(), [linkedPlaylist]);
            }
            else late = await AskServicesAsync(search, services, target);
            await search.Handled();
            late = search.WithCut(late);
            try { await Task.WhenAll(search.AskedAgain.Values.Append(libraryRows)).WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { }
            search.Snapshots.Complete(late);
            await publishing.WaitAsync(publishingStop.Token);
            LogAnswers(search.Timings(), late);
            if (!token.IsCancellationRequested) http.Response.OnCompleted(() => RecordArtistsAsync(search, disconnected));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (disconnected.IsCancellationRequested) { }
        finally
        {
            // However the search ended, a listener still there gets the final snapshot; its waits end by the publishing deadline.
            if (!publishing.IsCompleted && !disconnected.IsCancellationRequested)
            {
                search.Snapshots.Complete(late);
                try { await publishing.WaitAsync(publishingStop.Token); }
                catch (Exception) { }
            }
            // The app sees the stream end now rather than once reads it no longer needs have wound down.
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
            try { await search.Handled(); }
            catch (Exception) { }
            http.RequestAborted = disconnected;
        }
        return new EmptyResult();
    }

    private async Task<(SearchLinkTarget? Target, ExternalPlaylist? Playlist)> ReadLinkAsync(ProtocolExecutionContext execution, SearchLink link,
        HashSet<string> requested, IReadOnlySet<string>? sources, CancellationToken disconnected)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        wait.CancelAfter(LinkWait);
        try
        {
            if (link.Kind != SearchLinkKind.Playlist)
                return (await searchLinks!.ResolveAsync(execution, link, wait.Token) is { Text.Length: > 0 } target ? target : null, null);
            // A playlist only ever comes from the link's own service, or a source of the same catalogue.
            var asked = requested.Contains("Playlist") &&
                sources?.Any(id => id == link.Service || OdesliService.NormalizeProviderId(id) == link.Service) != false;
            var playlist = asked ? await searchLinks!.PlaylistAsync(execution, link, wait.Token) : null;
            return (null, playlist != null && sources?.Contains(playlist.Provider) == false ? null : playlist);
        }
        catch (OperationCanceledException) when (!disconnected.IsCancellationRequested) { return (null, null); }
    }

    private static void StartResponse(HttpContext http)
    {
        http.Response.ContentType = "application/x-ndjson";
        http.Response.Headers.CacheControl = "no-store, no-transform";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    }

    private async Task PrepareArtworkAsync(ProtocolExecutionContext execution, IReadOnlyList<RankedSearchRow> rows, CancellationToken cancellation)
    {
        var artists = rows.Where(row => row.Artist != null).Select(row => row.Artist!).ToArray();
        var albums = rows.Where(row => row.Album != null).Select(row => row.Album!).ToArray();
        var songs = rows.Where(row => row.Song != null).Select(row => row.Song!).ToArray();
        await ArtistArtworkCache.PrepareSearchAsync(cache, execution, [], artists, albums, songs).WaitAsync(cancellation);
        foreach (var row in rows.Where(row => row.Artist != null))
            row.Item["ImageTags"] = JsonSerializer.SerializeToNode(builder.ConvertArtistToJellyfinItem(row.Artist!).GetValueOrDefault("ImageTags"));
    }

    private Task<IReadOnlyList<string>> AskServicesAsync(SearchRun search, HashSet<string>? services, SearchLinkTarget? target)
    {
        var execution = services == null ? search.Execution : search.Execution with { SearchSources = services };
        if (target == null) execution = execution with { SearchAsks = search.Snapshots.Expect };
        var requested = search.Requested;
        return providers.StreamSearchAsync(execution, search.Query, search.Limit, requested.Contains("Audio"), requested.Contains("MusicAlbum"),
            requested.Contains("MusicArtist"), target == null && requested.Contains("Playlist"), (provider, results, playlists, _) =>
            {
                TakeAnswer(search, provider, target == null ? results : SearchLinkResolver.Keep(results, target), target == null ? playlists : []);
                return Task.CompletedTask;
            }, search.Token);
    }

    // Each answer is checked against the library as soon as it arrives, so one service's slow check doesn't keep the next
    // from starting. Rows are added one answer at a time, in the order the answers came.
    private void TakeAnswer(SearchRun search, string provider, SearchResult results, IReadOnlyList<ExternalPlaylist> playlists) =>
        search.Take((earlierAdded, added) => HandleAnswerAsync(search, provider, results, playlists, earlierAdded, added));

    private async Task HandleAnswerAsync(SearchRun search, string provider, SearchResult results, IReadOnlyList<ExternalPlaylist> playlists,
        Task earlierAdded, TaskCompletionSource added)
    {
        var arrived = Stopwatch.GetTimestamp();
        var checkMs = 0d;
        try
        {
            // The services' search moves on to its next answer at once.
            await Task.Yield();
            var owned = search.Owned.IsCompletedSuccessfully ? search.Owned.Result : [];
            var songs = await CheckSongsAsync(search, results, owned);
            checkMs = Stopwatch.GetElapsedTime(arrived).TotalMilliseconds;
            await earlierAdded.WaitAsync(search.Token);
            Task taken;
            try { taken = await AddRowsAsync(search, provider, results, playlists, owned, songs); }
            finally { added.TrySetResult(); }
            // The snapshot loop takes the rows when it is free; the next answer's rows needn't wait for that.
            await taken;
        }
        catch (OperationCanceledException) when (search.Token.IsCancellationRequested) { search.Cut(provider); }
        finally
        {
            // An answer that never got to add its rows doesn't hold back the ones after it.
            added.TrySetResult();
            search.Timed(new(provider, Stopwatch.GetElapsedTime(search.AskedAt, arrived).TotalMilliseconds, checkMs,
                Stopwatch.GetElapsedTime(arrived).TotalMilliseconds));
        }
    }

    // The answer's songs, each with the listener's own copy when Allstarr matched one.
    private async Task<IReadOnlyList<SearchEntry>> CheckSongsAsync(SearchRun search, SearchResult results, IReadOnlyList<LibraryItem> owned)
    {
        await ArtistArtworkCache.PrepareSearchAsync(cache, search.Execution,
            owned.Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Payload), results.Artists, results.Albums, results.Songs);
        var songs = await music.ProjectSearchSongsAsync(search.Execution, results.Songs, search.Native, search.Token).WaitAsync(search.Token);
        // A service song stays a service song when the listener's only copy is in a library they left out.
        if (libraries == null || songs.Where(entry => entry is { Native: not null, Origin: not null })
                .Select(entry => entry.Native!.Id).Distinct(StringComparer.Ordinal).ToArray() is not { Length: > 0 } copies) return songs;
        var chosen = (await libraries.KeepChosenAsync(search.Execution, copies, search.Token)).ToHashSet(StringComparer.Ordinal);
        return chosen.Count == copies.Length ? songs : songs.Select(entry =>
            entry is { Native: { } copy, Origin: { } origin } && !chosen.Contains(copy.Id) ? new() { Song = origin } : entry).ToArray();
    }

    // Returns once the rows are written or handed to the snapshot loop, with the task that ends when the loop takes them.
    private async Task<Task> AddRowsAsync(SearchRun search, string provider, SearchResult results, IReadOnlyList<ExternalPlaylist> playlists,
        IReadOnlyList<LibraryItem> owned, IReadOnlyList<SearchEntry> songs)
    {
        var (query, limit, library, token) = (search.Query, search.Limit, search.Library, search.Token);
        AskLibraryForMeant(search, provider, results.Listing);
        // Service artists that open to nothing stay out; same-named ones are checked for next time.
        search.SeenArtists.AddRange(results.Artists);
        music.ProbeArtists(search.Execution, search.SeenArtists, ArtistNames(owned));
        await QueueArtistLinksAsync(search, results.Artists, owned);

        var providerName = registry.TryGet(provider, out var descriptor) ? descriptor!.DisplayName : provider;
        var items = new List<RankedSearchRow>();
        void Add(RankedSearchRow row, double fit)
        {
            row.Scores[query] = fit;
            items.Add(row);
        }
        JsonObject Labelled(Dictionary<string, object?> item, double score) => LabelledItem(item, score, provider, providerName);

        // Every copy is listed; the snapshots join only proven ones into one row. A song that is already listed goes
        // along too, once per service: its place in this service's answer counts.
        foreach (var (song, copy, fit, score) in RankSongs(search, owned, songs))
        {
            var item = builder.ConvertSongToJellyfinItem(song);
            var labelled = song.IsLocal ? LabelledItem(item, score, library.Id, library.Name) : Labelled(item, score);
            Add(new(labelled, "songs", Song: song) { LibraryCopy = copy }, fit);
        }
        // Library albums and artists never hide a same-named service result. The snapshots join another service's copy of
        // the same release into one row.
        foreach (var (album, score) in Best(results.Albums, album => SearchRelevanceRanker.ScoreAlbum(query, album, token), limit))
            if (search.SentIds.Add("MusicAlbum:" + album.Id))
                Add(new(Labelled(builder.ConvertAlbumToJellyfinItem(album), score), "albums", Album: album), score);

        // An artist tied to a library artist is shown on that row. The library's ties are nearly always read before a
        // service answers; one that answers sooner waits a moment for them, once for the whole search.
        var tied = search.SavedLinks.IsCompletedSuccessfully ? MusicSearchService.LinkedKeys(search.SavedLinks.Result) : await search.FirstTies;
        var alsoOn = new List<(string Id, JsonObject Entry)>();
        foreach (var (artist, score) in Best(results.Artists.Where(artist => !music.IsEmptyArtist(artist) && !MusicSearchService.IsLinked(artist, tied)),
                     artist => SearchRelevanceRanker.ScoreArtist(query, artist.Name, cancellationToken: token), limit))
        {
            if (search.SentIds.Contains("MusicArtist:" + artist.Id)) continue;
            // Each name has one streaming artist; a same-named one from any service joins it instead of being its own row.
            if (search.SentArtists.FirstOrDefault(sent => Normalize(sent.Name) == Normalize(artist.Name)) is { } twin)
            {
                // One entry per service: several same-named accounts on one service add nothing for the app to show.
                if (search.AlsoOnSources[twin.Id].Add(provider))
                    alsoOn.Add((twin.Id, new JsonObject { ["source"] = provider, ["sourceName"] = providerName, ["id"] = artist.Id }));
                continue;
            }
            search.SentIds.Add("MusicArtist:" + artist.Id);
            search.SentArtists.Add(artist);
            search.AlsoOnSources[artist.Id] = [provider];
            Add(new(Labelled(search.Requested.SetEquals(["MusicArtist"]) ? builder.ConvertArtistForQuery(artist) : builder.ConvertArtistToJellyfinItem(artist),
                score), "artists", Artist: artist), score);
        }
        foreach (var (playlist, score) in Best(playlists,
                     playlist => SearchRelevanceRanker.Score(query, playlist.Name, playlist.CuratorName, cancellationToken: token), limit))
            if (search.SentIds.Add("Playlist:" + playlist.Id))
                Add(new(Labelled(builder.ConvertPlaylistToAlbumItem(playlist), score), "playlists", Playlist: playlist), score);

        var shaped = new JsonResult(new { Items = items.OrderByDescending(item => item.Score).Select(item => item.Item).ToArray() });
        await itemFilter.PrepareAsync(shaped, search.Http).WaitAsync(token);
        var byId = items.ToDictionary(item => item.Item["Id"]!.GetValue<string>());
        var prepared = JsonSerializer.SerializeToNode(shaped.Value)!["Items"]!.AsArray().OfType<JsonObject>()
            .Select(row => byId[row["Id"]!.GetValue<string>()] with { Item = row }).ToArray();
        return search.Snapshots.AddAsync(provider, prepared, token, alsoOn, results.Listing);
    }

    // The best fitting songs of an answer. One Allstarr matched to a library song is kept: it joins that song's row, or
    // stands in for it when the library search didn't list it. A song of unknown length ranks below its measured copies.
    private static IEnumerable<(Song Song, string? LibraryCopy, double Fit, double Score)> RankSongs(SearchRun search,
        IReadOnlyList<LibraryItem> owned, IReadOnlyList<SearchEntry> songs)
    {
        var libraryCopies = new Dictionary<Song, string>(ReferenceEqualityComparer.Instance);
        foreach (var entry in songs)
            if (entry is { Native: { } copy, Origin: { } origin }) libraryCopies.TryAdd(origin, copy.Id);
        var listed = songs.Where(entry => entry.Song != null).Select(entry => entry.Song!).Concat(libraryCopies.Keys).ToArray();
        static bool Measured(Song song) => (song.PreciseDuration?.TotalSeconds ?? song.Duration) is > 0;
        static string Title(Song song) => SearchRelevanceRanker.RecordingTitle(song.Title, song.Artist, song.AlbumArtist);
        var measuredTitles = listed.Where(Measured).Select(Title)
            .Concat(owned.Where(item => item.Kind == MusicItemKind.Song && item.DurationSeconds is > 0 &&
                    search.Execution.Policy?.Includes(item.ExplicitContentLyrics) != false)
                .Select(item => SearchRelevanceRanker.RecordingTitle(item.Name, item.ArtistText ?? "")))
            .ToHashSet(StringComparer.Ordinal);
        return listed.DistinctBy(song => song.Id).Select(song =>
        {
            var fit = SearchRelevanceRanker.ScoreSong(search.Query, song, cancellationToken: search.Token);
            var unmeasured = !Measured(song) && measuredTitles.Contains(Title(song));
            return (Song: song, LibraryCopy: libraryCopies.GetValueOrDefault(song), Fit: fit, Score: unmeasured ? RankedSearchRow.WithKnownDuration(fit) : fit);
        }).OrderByDescending(item => item.Score).Take(search.Limit);
    }

    private static IEnumerable<(T Item, double Score)> Best<T>(IEnumerable<T> items, Func<T, double> score, int limit) =>
        items.Select(item => (Item: item, Score: score(item))).OrderByDescending(item => item.Score).Take(limit);

    private static JsonObject LabelledItem(Dictionary<string, object?> item, double score, string source, string sourceName)
    {
        var node = JsonSerializer.SerializeToNode(item)!.AsObject();
        node["score"] = score;
        node["source"] = source;
        node["sourceName"] = sourceName;
        return node;
    }

    // A same-named library artist without links gets song matching queued, so a later search can tie them.
    private async Task QueueArtistLinksAsync(SearchRun search, IReadOnlyList<Artist> artists, IReadOnlyList<LibraryItem> owned)
    {
        if (!search.SavedLinks.IsCompletedSuccessfully) return;
        var serviceNames = artists.Select(artist => Normalize(artist.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var name in ArtistNames(owned).Where(name => !search.SavedLinks.Result.ContainsKey(name) && serviceNames.Contains(Normalize(name))))
            if (search.QueuedLinks.Add(name)) await music.QueueArtistLinkAsync(search.Execution, name, search.Token);
    }

    private async Task<IReadOnlySet<string>?> FirstTiesAsync(SearchRun search)
    {
        try { return MusicSearchService.LinkedKeys(await search.SavedLinks.WaitAsync(TiesWait, search.Token)); }
        catch (Exception error) when (error is not OperationCanceledException || !search.Token.IsCancellationRequested) { return null; }
    }

    private async Task RecordArtistsAsync(SearchRun search, CancellationToken disconnected)
    {
        try
        {
            if (search.Owned.IsCompletedSuccessfully)
                await music.RecordArtistCandidatesAsync(search.Execution, ArtistNames(search.Owned.Result), search.SeenArtists, disconnected);
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
    }

    // A line is serialized in full before any of it is written, so a cancellation never leaves the app half a snapshot.
    internal static async Task WriteResponseAsync(HttpContext http, object value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(line)) JsonSerializer.Serialize(writer, value, value.GetType());
        line.Write("\n"u8);
        await http.Response.Body.WriteAsync(line.WrittenMemory, cancellationToken);
        await http.Response.Body.FlushAsync(cancellationToken);
    }

    // Each answer reads "provider at arrival+check+add"; the add includes waiting for its turn.
    private void LogAnswers(AnswerTiming[] handled, IReadOnlyList<string> late)
    {
        if (logger == null || handled.Length == 0) return;
        var slowest = handled.Max(answer => answer.TookMs);
        logger.Log(slowest >= SlowAnswers.TotalMilliseconds ? LogLevel.Information : LogLevel.Debug,
            "Search handled {Answers} answers, the first {FirstMs:0} ms in and the last done {DoneMs:0} ms in, the slowest taking {SlowestMs:0} ms, with {Late} late ({Handled})",
            handled.Length, handled[0].AtMs, handled.Max(answer => answer.AtMs + answer.TookMs), slowest, late.Count,
            string.Join(", ", handled.Select(answer => FormattableString.Invariant(
                $"{answer.Provider} at {answer.AtMs:0}+{answer.CheckMs:0}+{answer.TookMs - answer.CheckMs:0}"))));
    }

    private static string[] ArtistNames(IEnumerable<LibraryItem> items) =>
        items.Where(item => item.Kind == MusicItemKind.Artist).Select(item => item.Name).ToArray();

    private static string Normalize(string? value) => FuzzyMatcher.NormalizeForMatching(value ?? "");
}
