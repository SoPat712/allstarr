using System.Diagnostics;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Settings;
using allstarr.Models.Subsonic;

namespace allstarr.Core.Music;

public sealed partial class MusicSearchService
{
    // One search while it runs: what was asked, the answers on their way, and when each arrived.
    private sealed class SearchRun<TPayload>(ProtocolExecutionContext context, MusicSearchRequest request,
        INativeMusicSearch<TPayload> native, TimeProvider clock)
    {
        private readonly long started = Stopwatch.GetTimestamp();

        public ProtocolExecutionContext Context => context;
        public MusicSearchRequest Request => request;
        public INativeMusicSearch<TPayload> Native => native;
        public TimeProvider Clock => clock;
        public long ClockStarted { get; set; }

        public Task<IReadOnlyList<NativeMusicItem<TPayload>>> Library { get; set; } = null!;
        public Task<SearchResult> Services { get; set; } = null!;
        public Task<List<ExternalPlaylist>> Playlists { get; set; } = null!;
        public Task<bool> LibraryFillsPage { get; set; } = null!;
        /// <summary>When an app's search may answer; null for a search that waits for every service.</summary>
        public AppSearchAnswer? App { get; set; }

        /// <summary>The library's rows, and those for the services' spelling once it is known.</summary>
        public IReadOnlyList<NativeMusicItem<TPayload>> Rows { get; set; } = [];
        public List<Artist> Artists { get; set; } = [];

        public SearchResult ReadyServices => Services.IsCompletedSuccessfully ? Services.Result : new SearchResult();
        public List<ExternalPlaylist> ReadyPlaylists => Playlists.IsCompletedSuccessfully ? Playlists.Result : [];

        /// <summary>When the library, the services and their playlists had answered.</summary>
        public long[] Answered { get; } = new long[3];

        public long Elapsed() => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        public async Task<T> TimedAsync<T>(Task<T> work, int slot, string name)
        {
            using var phase = RequestTiming.Current?.Stage(name);
            try { return await work; }
            finally { Answered[slot] = Elapsed(); }
        }
    }

    public async Task<MusicSearchResult<TPayload>> SearchAsync<TPayload>(
        ProtocolExecutionContext context,
        MusicSearchRequest request,
        INativeMusicSearch<TPayload> native,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(native);
        if (searchLinks != null && SearchLink.Parse(request.Query) is { } link)
            return await SearchLinkAsync(context, request, native, link, cancellationToken);

        var run = new SearchRun<TPayload>(context, request, native, timeProvider ?? TimeProvider.System);
        Ask(run, cancellationToken);
        run.Rows = await run.Library;
        using var providerWindow = request.LimitProviderWait
            ? new CancellationTokenSource(TimeSpan.FromSeconds(3), run.Clock) : null;
        using var providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, context.CancellationToken, providerWindow?.Token ?? default);
        var workToken = providerCancellation.Token;
        try { return await ComposeAsync(run, workToken).WaitAsync(workToken); }
        catch (OperationCanceledException) when (providerWindow?.IsCancellationRequested == true &&
            !cancellationToken.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
        {
            var ready = run.ReadyServices;
            var readyPlaylists = run.ReadyPlaylists;
            logger?.LogInformation("Search provider wait budget expired after native search");
            return Merge(request.Query, RowsAsAllowed(run), request.Songs.Apply(ready.Songs), request.Albums.Apply(OneCopyEach(ready.Albums)),
                request.Artists.Apply(ready.Artists), request.Playlists.Apply(readyPlaylists), null, ready.Reading);
        }
    }

    // Asks the library and the services at once; nothing is waited for here.
    private void Ask<TPayload>(SearchRun<TPayload> run, CancellationToken cancellationToken)
    {
        var (context, request) = (run.Context, run.Request);
        var nativeSearch = run.Native.SearchAsync(cancellationToken);
        run.Library = run.TimedAsync(WithLibraryWordsAsync(context, request.Query, request.Songs.Fetch, run.Native, nativeSearch, cancellationToken),
            0, "library");
        // An app's search answers a short while after the library does, with the services that have replied by then; a
        // cold first search the library can't fill waits for the first service with results instead (AppSearchAnswer).
        run.ClockStarted = run.Clock.GetTimestamp();
        run.LibraryFillsPage = LibraryFillsPageAsync(run);
        var app = run.App = request.ForApp && request.IncludeProviders
            ? AppSearchAnswer.Start(run.LibraryFillsPage, (cacheSettings?.Value ?? new()).SearchAppWait, run.Clock, cancellationToken)
            : null;
        var services = request.IncludeProviders
            ? Task.Run(() =>
            {
                using (app == null ? null : ProtocolProviderGateway.AnswerAppBy(app))
                    return providers.SearchAsync(context, request.Query, request.Songs.Fetch, request.Albums.Fetch, request.Artists.Fetch);
            })
            : Task.FromResult(new SearchResult());
        run.Services = run.TimedAsync(services, 1, "sources");
        _ = run.Services.ContinueWith(_ => app?.ServicesDone(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var playlists = request.IncludeProviders && request.Playlists.Fetch > 0
            ? Task.Run(() =>
            {
                using (app == null ? null : ProtocolProviderGateway.AnswerAppBy(app))
                    return providers.SearchPlaylistsAsync(context, request.Query, request.Playlists.Fetch);
            })
            : Task.FromResult(new List<ExternalPlaylist>());
        run.Playlists = run.TimedAsync(playlists, 2, "playlists");
    }

    private static async Task<bool> LibraryFillsPageAsync<TPayload>(SearchRun<TPayload> run)
    {
        var rows = await run.Library;
        bool Fills(MusicSearchWindow window, MusicItemKind kind) =>
            window.Fetch <= 0 || rows.Count(item => item.Kind == kind) >= (window.Take ?? window.Fetch);
        return Fills(run.Request.Songs, MusicItemKind.Song) && Fills(run.Request.Albums, MusicItemKind.Album) &&
            Fills(run.Request.Artists, MusicItemKind.Artist);
    }

    private static IEnumerable<NativeMusicItem<TPayload>> RowsAsAllowed<TPayload>(SearchRun<TPayload> run) =>
        run.Rows.Where(item => item.Kind == MusicItemKind.Artist ||
            item.Kind == MusicItemKind.Album && run.Context.Policy?.Preferences.ExplicitFilter != "CleanOnly" ||
            run.Context.Policy?.Includes(item.ExplicitContentLyrics) != false);

    private async Task<MusicSearchResult<TPayload>> ComposeAsync<TPayload>(SearchRun<TPayload> run, CancellationToken workToken)
    {
        var request = run.Request;
        if (run.App == null) await Task.WhenAll(run.Services, run.Playlists).WaitAsync(workToken);
        else await WaitForAppAsync(run, run.App, workToken);
        var gathered = run.Elapsed();
        var provided = run.App == null ? await run.Services : run.ReadyServices;
        if (provided.Reading?.Spelling is { } spelling)
            run.Rows = await WithSpellingAsync(run.Context, spelling, request.Songs.Fetch, run.Native, run.Rows, run.Clock, workToken);

        var songs = request.Songs.Apply(provided.Songs).ToList();
        run.Artists = request.Artists.Apply(provided.Artists).ToList();
        var playlists = request.Playlists.Apply(run.App == null ? await run.Playlists : run.ReadyPlaylists).ToList();

        using var enrichmentWindow = request.LimitProviderWait || run.App != null
            ? new CancellationTokenSource(EnrichmentBudget(run.Elapsed()), run.Clock) : null;
        using var enrichmentStop = CancellationTokenSource.CreateLinkedTokenSource(workToken, enrichmentWindow?.Token ?? default);
        var enrichmentToken = enrichmentStop.Token;
        try
        {
            using (RequestTiming.Current?.Stage("queue"))
                return await Task.Run(() => EnrichAsync(run, provided, songs, playlists, gathered, enrichmentToken)).WaitAsync(enrichmentToken);
        }
        catch (OperationCanceledException) when (enrichmentWindow?.IsCancellationRequested == true && !workToken.IsCancellationRequested)
        {
            logger?.LogInformation("Search enrichment budget expired; keeping {Count} streaming songs", songs.Count);
            return Merge(request.Query, RowsAsAllowed(run), songs, request.Albums.Apply(OneCopyEach(provided.Albums)),
                run.Artists, playlists, null, provided.Reading);
        }
    }

    // Rows that aren't put together shortly after the wait stay out of a page the library fills; they are cached by then. A
    // page it doesn't fill would go out empty or nearly so just before they are ready, so it waits for them as long as a cold
    // search may take.
    private async Task WaitForAppAsync<TPayload>(SearchRun<TPayload> run, AppSearchAnswer app, CancellationToken workToken)
    {
        var gathering = Task.WhenAll(run.Services, run.Playlists);
        await Task.WhenAny(gathering, app.Ready).WaitAsync(workToken);
        if (!gathering.IsCompleted)
            await Task.WhenAny(gathering, Task.Delay(AppMergeGrace, run.Clock, workToken));
        var left = CacheSettings.SearchAppColdWait + AppMergeGrace - run.Clock.GetElapsedTime(run.ClockStarted);
        if (!run.Services.IsCompleted && left > TimeSpan.Zero && !await run.LibraryFillsPage)
            await Task.WhenAny(run.Services, Task.Delay(left, run.Clock, workToken));
        workToken.ThrowIfCancellationRequested();
        if (!run.Services.IsCompleted || !run.Playlists.IsCompleted)
            logger?.LogInformation("Search answered without {Parts} still being put together after the app wait",
                !run.Services.IsCompleted && !run.Playlists.IsCompleted ? "service results and playlists"
                : !run.Services.IsCompleted ? "service results" : "playlists");
    }

    // Works on copies of the songs and albums: when its time runs out, the answer goes out with those the services gave.
    private async Task<MusicSearchResult<TPayload>> EnrichAsync<TPayload>(SearchRun<TPayload> run, SearchResult provided,
        List<Song> givenSongs, List<ExternalPlaylist> playlists, long gathered, CancellationToken enrichmentToken)
    {
        var (context, request) = (run.Context, run.Request);
        var nativeSongs = run.Rows.Where(item => item.Kind == MusicItemKind.Song &&
            context.Policy?.Includes(item.ExplicitContentLyrics) != false).ToList();
        var nativeAlbums = run.Rows.Where(item => item.Kind == MusicItemKind.Album &&
            (context.Policy?.Preferences.ExplicitFilter != "CleanOnly" || context.Policy.Includes(item.ExplicitContentLyrics))).ToList();
        var nativeArtists = run.Rows.Where(item => item.Kind == MusicItemKind.Artist).ToList();
        var songs = givenSongs.Select(song => song.Copy()).ToList();
        var albums = provided.Albums.Select(album => album.Copy()).ToList();
        IReadOnlySet<string>? savedAlbums = null;
        if (savedLibrary != null)
        {
            try
            {
                using (RequestTiming.Current?.Stage("saved"))
                    savedAlbums = await savedLibrary.PreferSavedIdsAsync(context, songs, albums, enrichmentToken);
            }
            catch (Exception) when (!enrichmentToken.IsCancellationRequested) { }
            songs = songs.DistinctBy(song => song.Id, StringComparer.Ordinal).ToList();
        }
        albums = request.Albums.Apply(OneCopyEach(albums, savedAlbums)).ToList();
        var savedAt = run.Elapsed();
        using (RequestTiming.Current?.Stage("owned"))
            await PreferOwnedSongsAsync(context, songs, nativeSongs, run.Native, enrichmentToken);
        // Service artists that open to nothing stay out; same-named ones are checked for next time.
        ProbeArtists(context, run.Artists, nativeArtists.Select(item => item.Name));
        run.Artists = run.Artists.Where(artist => !IsEmptyArtist(artist)).ToList();
        await RecordArtistCandidatesAsync(context, nativeArtists.Select(item => item.Name).ToArray(), run.Artists);
        IReadOnlySet<string>? linkedArtists = null;
        if (request.HideLinkedProviderArtists)
            using (RequestTiming.Current?.Stage("artists"))
                linkedArtists = await LinkedProviderArtistsAsync(context, nativeArtists.Select(item => item.Name).ToArray(),
                    run.Artists, enrichmentToken);
        logger?.LogInformation("Search timing: library {Library} ms, sources {Sources} ms, playlists {Playlists} ms, saved songs {Saved} ms, owned songs {Owned} ms, total {Total} ms",
            run.Answered[0], run.Answered[1], run.Answered[2], savedAt - gathered, run.Elapsed() - savedAt, run.Elapsed());
        return Merge(
            request.Query,
            nativeSongs.Concat(nativeAlbums).Concat(nativeArtists),
            songs,
            albums,
            run.Artists,
            playlists,
            linkedArtists,
            provided.Reading);
    }
}
