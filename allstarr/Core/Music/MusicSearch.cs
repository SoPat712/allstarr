using allstarr.Core.Operations;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.Music;

public enum MusicItemKind
{
    Song,
    Album,
    Artist,
    Playlist
}

/// <summary>
/// A backend row kept exactly as the backend sent it, with the few fields search needs to rank it.
/// </summary>
public sealed record NativeMusicItem<TPayload>(
    MusicItemKind Kind,
    string Id,
    string Name,
    string? ArtistText,
    TPayload Payload)
{
    public string? AlbumText { get; init; }
    public string? AlbumArtistText { get; init; }
    public double? DurationSeconds { get; init; }
    public Album? AlbumMetadata { get; init; }
    public int? ExplicitContentLyrics { get; init; }
    /// <summary>How often the listener played it, as the media server says.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int PlayCount { get; init; }
    /// <summary>
    /// The library's own wording of the search, for a song found by the search's words in another spelling or order
    /// ("SHH…DON’T SAY IT" for "shh don't say it"); the song ranks by the better of the two.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LibrarySpelling { get; init; }
}

/// <summary>One merged search row: a native backend payload or a typed provider item.</summary>
public sealed record MusicSearchEntry<TPayload>
{
    public string? TasteReason { get; init; }
    public NativeMusicItem<TPayload>? Native { get; init; }
    /// <summary>The service song a native copy stands in for, when projection replaced one.</summary>
    public Song? Origin { get; init; }
    public Song? Song { get; init; }
    public Album? Album { get; init; }
    public Artist? Artist { get; init; }
    public ExternalPlaylist? Playlist { get; init; }
}

/// <summary>
/// How many provider rows to request, and which slice of them joins the merge.
/// </summary>
public sealed record MusicSearchWindow(int Fetch, int Skip = 0, int? Take = null)
{
    public static readonly MusicSearchWindow None = new(0);

    internal IEnumerable<T> Apply<T>(IEnumerable<T> items)
    {
        var skipped = items.Skip(Skip);
        return Take.HasValue ? skipped.Take(Take.Value) : skipped;
    }
}

public sealed record MusicSearchRequest(
    string Query,
    MusicSearchWindow Songs,
    MusicSearchWindow Albums,
    MusicSearchWindow Artists,
    MusicSearchWindow Playlists,
    bool IncludeProviders = true,
    bool HideLinkedProviderArtists = false)
{
    public bool LimitProviderWait { get; init; }

    /// <summary>
    /// An app's search box, waiting on one whole answer: music services get a short wait once the library has answered
    /// (<see cref="Models.Settings.CacheSettings.SearchAppWait"/>) and the answer goes out with those that replied, or,
    /// when neither the library nor a service has given results by then, with the first service that does
    /// (<see cref="AppSearchAnswer"/>).
    /// </summary>
    public bool ForApp { get; init; }
}

public sealed record MusicSearchResult<TPayload>(
    IReadOnlyList<MusicSearchEntry<TPayload>> Songs,
    IReadOnlyList<MusicSearchEntry<TPayload>> Albums,
    IReadOnlyList<MusicSearchEntry<TPayload>> Artists)
{
    /// <summary>What the lists were scored by.</summary>
    internal SearchReading? Reading { get; init; }
}

/// <summary>
/// The backend half of a search, implemented by each protocol dialect.
/// A failed backend search returns no rows rather than failing the whole search.
/// </summary>
public interface INativeMusicSearch<TPayload>
{
    Task<IReadOnlyList<NativeMusicItem<TPayload>>> SearchAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The same search with other words: a name the backend can't find in what was typed, or the spelling the services
    /// corrected it to. The backend looks for all the words in one name and knows no typos.
    /// </summary>
    Task<IReadOnlyList<NativeMusicItem<TPayload>>> SearchAgainAsync(string spelling, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<NativeMusicItem<TPayload>>>([]);

    Task<NativeMusicItem<TPayload>?> GetSongAsync(string id, CancellationToken cancellationToken);

    async Task<IReadOnlyList<NativeMusicItem<TPayload>>> GetSongsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(4);
        var rows = await Task.WhenAll(ids.Select(async id =>
        {
            using (RequestTiming.Current?.Stage("lock")) await slots.WaitAsync(cancellationToken);
            try
            {
                var row = await GetSongAsync(id, cancellationToken);
                return row?.Id == id ? row : null;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { return null; }
            finally { slots.Release(); }
        }));
        return rows.OfType<NativeMusicItem<TPayload>>().ToArray();
    }
}

/// <summary>
/// Integrated search shared by every protocol: backend and provider rows are fetched together,
/// provider songs the listener already owns are replaced by the native copy, and each kind is
/// ranked by relevance with native rows winning ties.
/// </summary>
public sealed partial class MusicSearchService(
    IProtocolProviderGateway providers,
    ILibraryIndexService? libraryIndex = null,
    SavedLibraryReader? savedLibrary = null,
    ILogger<MusicSearchService>? logger = null,
    TimeProvider? timeProvider = null, IRuntimeSettingsChangeSignal? settings = null,
    IDbContextFactory<AllstarrDbContext>? factory = null, ILibraryArtistLinks? artistLinks = null,
    EmptyServiceArtists? emptyArtists = null, SearchLinkResolver? searchLinks = null,
    Microsoft.Extensions.Options.IOptions<Models.Settings.CacheSettings>? cacheSettings = null)
{
    // Once the services' wait is over, putting their rows together (identities, album evidence) gets this much more.
    internal static readonly TimeSpan AppMergeGrace = TimeSpan.FromMilliseconds(650);
    // What asking the library again for a misspelt search may add to it.
    private static readonly TimeSpan SearchAgainWait = TimeSpan.FromMilliseconds(500);

    private const int LinkedArtistLookups = 50;
    // Library songs found by the search's words join the media server's own results; they are read as one batch.
    private const int LibraryWordMatches = 20;
    // Albums typed with their artist; each is one more question to the media server.
    private const int LibraryAlbumMatches = 2;

    private readonly Dictionary<string, OwnedSearchLookup> ownedSearchLookups = new(StringComparer.Ordinal);
    private sealed record OwnedSearchLookup(DateTimeOffset ExpiresAt, Lazy<Task<IReadOnlyDictionary<string, string>>> Work);

    /// <summary>Two songs can only be the same recording when this matches, which makes it a cheap way to narrow down comparisons.</summary>
    internal static string RecordingKey(Song song) => RecordingKey(song.Title, song.Artist);

    internal static string RecordingKey(string title, string? artist) =>
        FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(artist).FirstOrDefault() ?? "") + "\u001f" +
        FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(title));

    internal static bool MetadataRecordingsMatch(Song left, Song right, bool allowSparse = false)
    {
        if (!SameRecordingFacts(left, right, allowSparse)) return false;
        var leftDuration = RecordingDuration(left);
        var rightDuration = RecordingDuration(right);
        var album = FuzzyMatcher.NormalizeForMatching(left.Album);
        var otherAlbum = FuzzyMatcher.NormalizeForMatching(right.Album);
        // Releases can assign different ISRCs to the same ordinary recording. Require matching
        // album evidence as well when the identifiers disagree.
        if (NormalizeIdentifier(left.Isrc) is { } firstIsrc && NormalizeIdentifier(right.Isrc) is { } secondIsrc &&
            firstIsrc != secondIsrc) return leftDuration is > 0 && rightDuration is > 0 && album.Length > 0 && album == otherAlbum;
        return album.Length == 0 || otherAlbum.Length == 0 || album == otherAlbum;
    }

    /// <summary>
    /// Search lists two copies as one row only on proof: the same saved recording, or the same artist, title, version and
    /// length (within two seconds) together with the same ISRC or the same album. Anything less stays its own row, and so
    /// does a remaster beside a copy that doesn't name the same remaster. A remix or another special version needs the same
    /// ISRC: labels like those say too little for an album to settle it.
    /// </summary>
    internal static bool SameSearchRecording(Song left, Song right)
    {
        if (left.CanonicalRecordingId is { } recording && recording != Guid.Empty && right.CanonicalRecordingId == recording) return true;
        if (NormalizeIdentifier(left.Isrc) is { } code && code == NormalizeIdentifier(right.Isrc) && RecordingDuration(left) is > 0 &&
            RecordingDuration(right) is > 0 && RecordingKey(left) == RecordingKey(right) && CanBeOneRecording(left, right)) return true;
        if (!SameRecordingFacts(left, right, allowSparse: false) ||
            FuzzyMatcher.RemasterTag(left.Title + " " + left.Album) != FuzzyMatcher.RemasterTag(right.Title + " " + right.Album)) return false;
        var album = FuzzyMatcher.NormalizeAlbumForMatching(left.Album);
        return NormalizeIdentifier(left.Isrc) is { } isrc && isrc == NormalizeIdentifier(right.Isrc) ||
            album.Length > 0 && album == FuzzyMatcher.NormalizeAlbumForMatching(right.Album);
    }

    /// <summary>
    /// The same proof for the songs of two releases known to be one album, which services often title apart ("Hummer" and
    /// "Hummer - EP"). ISRCs that disagree keep two songs apart: what this joins stays joined.
    /// </summary>
    internal static bool SameAlbumRecording(Song left, Song right)
    {
        if (left.CanonicalRecordingId is { } recording && recording != Guid.Empty && right.CanonicalRecordingId == recording) return true;
        if (NormalizeIdentifier(left.Isrc) is { } isrc && NormalizeIdentifier(right.Isrc) is { } other && isrc != other) return false;
        return SameSearchRecording(left, right) || SameRecordingFacts(left, right, allowSparse: false) &&
            FuzzyMatcher.RemasterTag(left.Title + " " + left.Album) == FuzzyMatcher.RemasterTag(right.Title + " " + right.Album);
    }

    /// <summary>Two services' albums are one release when artist and title agree (ignoring "- Single"), and so do year and track count when both give them.</summary>
    internal static bool SameSearchRelease(Album left, Album right)
    {
        var title = FuzzyMatcher.NormalizeAlbumForMatching(left.Title);
        var artist = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(left.Artist).FirstOrDefault() ?? "");
        return title.Length > 0 && artist.Length > 0 && title == FuzzyMatcher.NormalizeAlbumForMatching(right.Title) &&
            artist == FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(right.Artist).FirstOrDefault() ?? "") &&
            (left.Year is not { } year || right.Year is not { } otherYear || year == otherYear) &&
            (left.SongCount is not > 0 || right.SongCount is not > 0 || left.SongCount == right.SongCount) &&
            (left.IsExplicit is not { } explicitContent || right.IsExplicit is not { } otherExplicit || explicitContent == otherExplicit);
    }

    /// <summary>Whether nothing the two songs say about themselves makes them two recordings: length, version and explicitness.</summary>
    internal static bool CanBeOneRecording(Song left, Song right)
    {
        static string Versions(Song song) => string.Join("|", FuzzyMatcher.SpecialEditionTags(song.Title)
            .Concat(FuzzyMatcher.BackingRecordingTags(song.Title)).Concat(FuzzyMatcher.RecordingVersionTags(song.Title))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return !(RecordingDuration(left) is > 0 and var length && RecordingDuration(right) is > 0 and var other && Math.Abs(length - other) > 2) &&
            !(RecordingExplicitness(left) is { } explicitContent && RecordingExplicitness(right) is { } otherExplicit && explicitContent != otherExplicit) &&
            Versions(left) == Versions(right) && FuzzyMatcher.RemasterTag(left.Title) == FuzzyMatcher.RemasterTag(right.Title) &&
            FuzzyMatcher.IsContinuousMixExcerpt(left.Title, left.Album) == FuzzyMatcher.IsContinuousMixExcerpt(right.Title, right.Album);
    }

    internal static bool SameRecordingFacts(Song left, Song right, bool allowSparse)
    {
        var leftDuration = RecordingDuration(left);
        var rightDuration = RecordingDuration(right);
        if (left.ExternalProvider?.Contains("artistgrid", StringComparison.OrdinalIgnoreCase) == true ||
            right.ExternalProvider?.Contains("artistgrid", StringComparison.OrdinalIgnoreCase) == true ||
            !HasOrdinaryRecordingMetadata(left) || !HasOrdinaryRecordingMetadata(right) ||
            !allowSparse && (leftDuration is not > 0 || rightDuration is not > 0) ||
            leftDuration is > 0 && rightDuration is > 0 && Math.Abs(leftDuration.Value - rightDuration.Value) > 2 ||
            RecordingVersion(left) != RecordingVersion(right)) return false;
        if (RecordingExplicitness(left) is { } firstExplicit && RecordingExplicitness(right) is { } secondExplicit &&
            firstExplicit != secondExplicit) return false;
        var artist = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(left.Artist).FirstOrDefault() ?? "");
        var otherArtist = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(right.Artist).FirstOrDefault() ?? "");
        var title = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(left.Title));
        var otherTitle = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(right.Title));
        return artist.Length > 0 && title.Length > 0 && artist == otherArtist && title == otherTitle;
    }

    internal static IReadOnlyList<List<Song>> PartitionMetadataRecordings(IEnumerable<Song> songs,
        Func<Song, Song, bool>? compatibleEvidence = null)
    {
        var rows = songs.ToArray();
        var groups = new List<List<Song>>();
        var keys = rows.ToDictionary(song => song, RecordingKey, ReferenceEqualityComparer.Instance as IEqualityComparer<Song>);
        var groupsByKey = new Dictionary<string, List<List<Song>>>(StringComparer.Ordinal);
        List<List<Song>> GroupsFor(Song song)
        {
            if (!groupsByKey.TryGetValue(keys[song], out var known)) groupsByKey[keys[song]] = known = [];
            return known;
        }
        void Start(Song song)
        {
            List<Song> group = [song];
            groups.Add(group);
            GroupsFor(song).Add(group);
        }
        bool Compatible(Song left, Song right, bool sparse) =>
            (allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(left.ExternalProvider ?? "") !=
             allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(right.ExternalProvider ?? "") ||
             sparse && RecordingDuration(left) is not > 0 && RecordingDuration(right) is not > 0) &&
            MetadataRecordingsMatch(left, right, sparse) && compatibleEvidence?.Invoke(left, right) != false;
        foreach (var song in rows.Where(song => RecordingDuration(song) is > 0))
        {
            var group = GroupsFor(song).FirstOrDefault(members => members.All(member => Compatible(member, song, false)));
            if (group == null) Start(song);
            else group.Add(song);
        }
        foreach (var song in rows.Where(song => RecordingDuration(song) is not > 0))
        {
            var group = GroupsFor(song).FirstOrDefault(members => members.Any(member => RecordingDuration(member) is > 0) &&
                members.All(member => Compatible(member, song, true)));
            if (group == null) Start(song);
            else group.Add(song);
        }
        return groups;
    }

    internal static string? NormalizeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = new string(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return normalized.Length == 12 ? normalized : null;
    }

    private static double? RecordingDuration(Song song) => song.PreciseDuration?.TotalSeconds ?? song.Duration;

    internal static bool? RecordingExplicitness(Song song) => song.ExplicitContentLyrics switch
    {
        1 => true,
        0 or 3 => false,
        _ => null
    };

    private static string RecordingVersion(Song song) => string.Join("|",
        FuzzyMatcher.SemanticVersionTags(string.Join(" ", song.Title, song.Album)).Order(StringComparer.Ordinal));

    private static bool HasOrdinaryRecordingMetadata(Song song) => !FuzzyMatcher.IsContinuousMixExcerpt(song.Title, song.Album) &&
        !FuzzyMatcher.HasCoverRecordingLabel(string.Join(" ", song.Title, song.Artist, song.Album)) &&
        FuzzyMatcher.BackingRecordingTags(string.Join(" ", song.Title, song.Artist, song.Album)).Count == 0 &&
        FuzzyMatcher.SpecialEditionTags(string.Join(" ", song.Title, song.Album)).Count == 0;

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

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        long Elapsed() => (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        async Task<T> Timed<T>(Task<T> work, long[] finished, int slot, string name)
        {
            using var phase = RequestTiming.Current?.Stage(name);
            try { return await work; }
            finally { finished[slot] = Elapsed(); }
        }
        var phases = new long[3];
        var nativeSearch = native.SearchAsync(cancellationToken);
        var nativeTask = Timed(WithLibraryWordsAsync(context, request.Query, request.Songs.Fetch, native, nativeSearch, cancellationToken),
            phases, 0, "library");
        var clock = timeProvider ?? TimeProvider.System;
        // An app's search answers a short while after the library does, with the services that have replied by then; a
        // cold first search the library can't fill waits for the first service with results instead (AppSearchAnswer).
        var clockStarted = clock.GetTimestamp();
        var libraryFillsPage = LibraryFillsPageAsync();
        var app = request.ForApp && request.IncludeProviders
            ? AppSearchAnswer.Start(libraryFillsPage, (cacheSettings?.Value ?? new()).SearchAppWait, clock, cancellationToken)
            : null;
        var answerBy = app?.Ready;
        async Task<bool> LibraryFillsPageAsync()
        {
            var rows = await nativeTask;
            bool Fills(MusicSearchWindow window, MusicItemKind kind) =>
                window.Fetch <= 0 || rows.Count(item => item.Kind == kind) >= (window.Take ?? window.Fetch);
            return Fills(request.Songs, MusicItemKind.Song) && Fills(request.Albums, MusicItemKind.Album) &&
                Fills(request.Artists, MusicItemKind.Artist);
        }
        var providerTask = request.IncludeProviders
            ? Task.Run(() =>
            {
                using (app == null ? null : ProtocolProviderGateway.AnswerAppBy(app))
                    return providers.SearchAsync(context, request.Query, request.Songs.Fetch, request.Albums.Fetch, request.Artists.Fetch);
            })
            : Task.FromResult(new SearchResult());
        providerTask = Timed(providerTask, phases, 1, "sources");
        _ = providerTask.ContinueWith(_ => app?.ServicesDone(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var playlistTask = request.IncludeProviders && request.Playlists.Fetch > 0
            ? Task.Run(() =>
            {
                using (app == null ? null : ProtocolProviderGateway.AnswerAppBy(app))
                    return providers.SearchPlaylistsAsync(context, request.Query, request.Playlists.Fetch);
            })
            : Task.FromResult(new List<ExternalPlaylist>());
        playlistTask = Timed(playlistTask, phases, 2, "playlists");
        var nativeRows = await nativeTask;
        using var providerWindow = request.LimitProviderWait
            ? new CancellationTokenSource(TimeSpan.FromSeconds(3), timeProvider ?? TimeProvider.System) : null;
        using var providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, context.CancellationToken, providerWindow?.Token ?? default);
        var workToken = providerCancellation.Token;
        try { return await ComposeAsync().WaitAsync(workToken); }
        catch (OperationCanceledException) when (providerWindow?.IsCancellationRequested == true &&
            !cancellationToken.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
        {
            var ready = providerTask.IsCompletedSuccessfully ? providerTask.Result : new SearchResult();
            var readyPlaylists = playlistTask.IsCompletedSuccessfully ? playlistTask.Result : [];
            logger?.LogInformation("Search provider wait budget expired after native search");
            return Merge(request.Query, nativeRows.Where(item => item.Kind == MusicItemKind.Artist ||
                item.Kind == MusicItemKind.Album && context.Policy?.Preferences.ExplicitFilter != "CleanOnly" ||
                context.Policy?.Includes(item.ExplicitContentLyrics) != false),
                request.Songs.Apply(ready.Songs), request.Albums.Apply(OneCopyEach(ready.Albums)),
                request.Artists.Apply(ready.Artists), request.Playlists.Apply(readyPlaylists), null, ready.Reading);
        }

        async Task<MusicSearchResult<TPayload>> ComposeAsync()
        {
            if (answerBy == null) await Task.WhenAll(providerTask, playlistTask).WaitAsync(workToken);
            else
            {
                // Rows that aren't put together shortly after the wait stay out of a page the library fills; they are
                // cached by then. A page it doesn't fill would go out empty or nearly so just before they are ready, so
                // it waits for them as long as a cold search may take.
                var gathering = Task.WhenAll(providerTask, playlistTask);
                await Task.WhenAny(gathering, answerBy).WaitAsync(workToken);
                if (!gathering.IsCompleted)
                    await Task.WhenAny(gathering, Task.Delay(AppMergeGrace, clock, workToken));
                var left = Models.Settings.CacheSettings.SearchAppColdWait + AppMergeGrace - clock.GetElapsedTime(clockStarted);
                if (!providerTask.IsCompleted && left > TimeSpan.Zero && !await libraryFillsPage)
                    await Task.WhenAny(providerTask, Task.Delay(left, clock, workToken));
                workToken.ThrowIfCancellationRequested();
                if (!providerTask.IsCompleted || !playlistTask.IsCompleted)
                    logger?.LogInformation("Search answered without {Parts} still being put together after the app wait",
                        !providerTask.IsCompleted && !playlistTask.IsCompleted ? "service results and playlists"
                        : !providerTask.IsCompleted ? "service results" : "playlists");
            }
            var gathered = Elapsed();
            long savedAt = gathered;
            var provided = answerBy == null ? await providerTask
                : providerTask.IsCompletedSuccessfully ? providerTask.Result : new SearchResult();
            if (provided.Reading?.Spelling is { } spelling)
                nativeRows = await WithSpellingAsync(context, spelling, request.Songs.Fetch, native, nativeRows, clock, workToken);

            var nativeSongs = nativeRows.Where(item => item.Kind == MusicItemKind.Song &&
                context.Policy?.Includes(item.ExplicitContentLyrics) != false).ToList();
            var nativeAlbums = nativeRows.Where(item => item.Kind == MusicItemKind.Album &&
                (context.Policy?.Preferences.ExplicitFilter != "CleanOnly" || context.Policy.Includes(item.ExplicitContentLyrics))).ToList();
            var nativeArtists = nativeRows.Where(item => item.Kind == MusicItemKind.Artist).ToList();
            var songs = request.Songs.Apply(provided.Songs).ToList();
            var albums = provided.Albums.ToList();
            var artists = request.Artists.Apply(provided.Artists).ToList();
            var playlists = request.Playlists.Apply(answerBy == null ? await playlistTask
                : playlistTask.IsCompletedSuccessfully ? playlistTask.Result : []).ToList();

            var originalSongs = songs;
            var originalAlbums = albums;
            songs = songs.Select(song => song.Copy()).ToList();
            albums = albums.Select(album => album.Copy()).ToList();
            using var enrichmentWindow = request.LimitProviderWait || answerBy != null
                ? new CancellationTokenSource(EnrichmentBudget(Elapsed()), timeProvider ?? TimeProvider.System) : null;
            using var enrichmentStop = CancellationTokenSource.CreateLinkedTokenSource(workToken, enrichmentWindow?.Token ?? default);
            var enrichmentToken = enrichmentStop.Token;
            try
            {
                using (RequestTiming.Current?.Stage("queue"))
                    return await Task.Run(EnrichAsync).WaitAsync(enrichmentToken);
            }
            catch (OperationCanceledException) when (enrichmentWindow?.IsCancellationRequested == true && !workToken.IsCancellationRequested)
            {
                logger?.LogInformation("Search enrichment budget expired; keeping {Count} streaming songs", originalSongs.Count);
                return Merge(request.Query, nativeRows.Where(item => item.Kind == MusicItemKind.Artist ||
                    item.Kind == MusicItemKind.Album && context.Policy?.Preferences.ExplicitFilter != "CleanOnly" ||
                    context.Policy?.Includes(item.ExplicitContentLyrics) != false), originalSongs,
                    request.Albums.Apply(OneCopyEach(originalAlbums)), artists, playlists, null, provided.Reading);
            }

            async Task<MusicSearchResult<TPayload>> EnrichAsync()
            {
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
                savedAt = Elapsed();
                using (RequestTiming.Current?.Stage("owned"))
                    await PreferOwnedSongsAsync(context, songs, nativeSongs, native, enrichmentToken);
                // Service artists that open to nothing stay out; same-named ones are checked for next time.
                ProbeArtists(context, artists, nativeArtists.Select(item => item.Name));
                artists = artists.Where(artist => !IsEmptyArtist(artist)).ToList();
                await RecordArtistCandidatesAsync(context, nativeArtists.Select(item => item.Name).ToArray(), artists, enrichmentToken);
                IReadOnlySet<string>? linkedArtists = null;
                if (request.HideLinkedProviderArtists)
                    using (RequestTiming.Current?.Stage("artists"))
                        linkedArtists = await LinkedProviderArtistsAsync(context, nativeArtists.Select(item => item.Name).ToArray(),
                            artists, enrichmentToken);
                logger?.LogInformation("Search timing: library {Library} ms, sources {Sources} ms, playlists {Playlists} ms, saved songs {Saved} ms, owned songs {Owned} ms, total {Total} ms",
                    phases[0], phases[1], phases[2], savedAt - gathered, Elapsed() - savedAt, Elapsed());
                return Merge(
                    request.Query,
                    nativeSongs.Concat(nativeAlbums).Concat(nativeArtists),
                    songs,
                    albums,
                    artists,
                    playlists,
                    linkedArtists,
                    provided.Reading);
            }
        }
    }

    /// <summary>
    /// A pasted link answers with the thing it names: search looks for it by its words, without asking the media server
    /// about the link itself, and keeps only the rows that are it. A link nothing can read finds nothing.
    /// </summary>
    private async Task<MusicSearchResult<TPayload>> SearchLinkAsync<TPayload>(ProtocolExecutionContext context,
        MusicSearchRequest request, INativeMusicSearch<TPayload> native, SearchLink link, CancellationToken cancellationToken)
    {
        if (link.Kind == SearchLinkKind.Playlist)
            return request.Playlists.Fetch > 0 && await searchLinks!.PlaylistAsync(context, link, cancellationToken) is { } playlist
                ? new([], [new() { Playlist = playlist }], []) : new([], [], []);
        var target = await searchLinks!.ResolveAsync(context, link, cancellationToken);
        if (target == null || target.Text.Length == 0) return new([], [], []);
        var found = await SearchAsync(context, request with { Query = target.Text }, new LibraryReadsOnly<TPayload>(native),
            cancellationToken);
        return SearchLinkResolver.Keep(found, target);
    }

    private sealed class LibraryReadsOnly<TPayload>(INativeMusicSearch<TPayload> inner) : INativeMusicSearch<TPayload>
    {
        public Task<IReadOnlyList<NativeMusicItem<TPayload>>> SearchAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NativeMusicItem<TPayload>>>([]);
        public Task<NativeMusicItem<TPayload>?> GetSongAsync(string id, CancellationToken cancellationToken) => inner.GetSongAsync(id, cancellationToken);
        public Task<IReadOnlyList<NativeMusicItem<TPayload>>> GetSongsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
            inner.GetSongsAsync(ids, cancellationToken);
    }

    /// <summary>
    /// The backend's own search with the library songs whose title and artist hold every word of the query added, and the
    /// album and artist the query names together. The media server matches one field at a time and keeps punctuation, so
    /// "vertigo griff" or "shh don't say it" find nothing there. Added songs come after the backend's rows, best first, and are read as one batch; songs a
    /// <paramref name="keep"/> leaves out (a library the listener left out) are not read.
    /// </summary>
    public async Task<IReadOnlyList<NativeMusicItem<TPayload>>> WithLibraryWordsAsync<TPayload>(ProtocolExecutionContext context,
        string query, int limit, INativeMusicSearch<TPayload> native, Task<IReadOnlyList<NativeMusicItem<TPayload>>> searched,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>>? keep = null)
    {
        var words = FindLibraryWordsAsync(context, query, Math.Min(limit, LibraryWordMatches), cancellationToken);
        var named = FindLibraryNamesAsync(context, query, native, cancellationToken);
        var found = (await searched).Where(item => !IsMacLeftover(item)).ToArray();
        found = found.Concat(await named).DistinctBy(item => (item.Kind, item.Id)).ToArray();
        var matches = await words;
        if (matches.Length == 0) return found;
        var spellings = matches.Where(match => match.Spelling != null).DistinctBy(match => match.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(match => match.BackendItemId, match => match.Spelling!, StringComparer.Ordinal);
        NativeMusicItem<TPayload> Spelled(NativeMusicItem<TPayload> item) =>
            item.Kind == MusicItemKind.Song && spellings.TryGetValue(item.Id, out var spelling) ? item with { LibrarySpelling = spelling } : item;
        var listed = found.Where(item => item.Kind == MusicItemKind.Song).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> missing = matches.Select(match => match.BackendItemId).Where(id => !listed.Contains(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        IReadOnlyList<NativeMusicItem<TPayload>> added = [];
        try
        {
            if (missing.Count > 0 && keep != null) missing = await keep(missing, cancellationToken);
            if (missing.Count > 0) added = await native.GetSongsAsync(missing, cancellationToken);
        }
        // The backend's own results stand without them.
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { added = []; }
        var order = missing.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index, StringComparer.Ordinal);
        return found.Select(Spelled).Concat(added.Where(item => item.Kind == MusicItemKind.Song && order.ContainsKey(item.Id) && !IsMacLeftover(item))
                .DistinctBy(item => item.Id, StringComparer.Ordinal).OrderBy(item => order[item.Id]).Select(Spelled))
            .ToArray();
    }

    // The library albums and artist typed together ("evermore taylor swift"), each found under its own name.
    private async Task<IReadOnlyList<NativeMusicItem<TPayload>>> FindLibraryNamesAsync<TPayload>(ProtocolExecutionContext context, string query,
        INativeMusicSearch<TPayload> native, CancellationToken cancellationToken)
    {
        if (libraryIndex == null || string.IsNullOrWhiteSpace(query)) return [];
        try
        {
            if (await libraryIndex.FindNamesAsync(context, query, LibraryAlbumMatches, cancellationToken) is not { } names) return [];
            static string Name(string? text) => FuzzyMatcher.NormalizeForMatching(text ?? "");
            bool Named(NativeMusicItem<TPayload> item) => item.Kind switch
            {
                MusicItemKind.Album => names.Albums.Any(album => Name(album.Title) == Name(item.Name) &&
                    new[] { item.ArtistText, item.AlbumArtistText }.Any(artist => Name(artist) == Name(album.Artist))),
                MusicItemKind.Artist => names.Artist != null && Name(item.Name) == Name(names.Artist),
                _ => false
            };
            var asked = names.Albums.Select(album => album.Title).Concat(names.Artist is { } artist ? [artist] : []).Distinct(StringComparer.OrdinalIgnoreCase);
            var found = await Task.WhenAll(asked.Select(name => native.SearchAgainAsync(name, cancellationToken)));
            return found.SelectMany(rows => rows).Where(Named).ToArray();
        }
        // The backend's own results stand without them.
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { return []; }
    }

    /// <summary>
    /// The library's rows with those for the services' spelling of a misspelt search added, so "metalica" lists the
    /// listener's own Metallica. The rows found first stay when the library takes too long to answer again.
    /// </summary>
    private async Task<IReadOnlyList<NativeMusicItem<TPayload>>> WithSpellingAsync<TPayload>(ProtocolExecutionContext context, string spelling,
        int songs, INativeMusicSearch<TPayload> native, IReadOnlyList<NativeMusicItem<TPayload>> found, TimeProvider clock, CancellationToken cancellationToken)
    {
        using var window = new CancellationTokenSource(SearchAgainWait, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);
        try
        {
            var again = Task.Run(() => native.SearchAgainAsync(spelling, stop.Token), stop.Token);
            var more = await WithLibraryWordsAsync(context, spelling, songs, native, again, stop.Token).WaitAsync(stop.Token);
            return found.Concat(more).DistinctBy(item => (item.Kind, item.Id)).ToArray();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { return found; }
    }

    // A Mac that copies music to another disk leaves a "._" file beside each song. It holds no audio, and a media server
    // that picks it up lists it as a song under its file name.
    private static bool IsMacLeftover<TPayload>(NativeMusicItem<TPayload> item) =>
        item.Kind == MusicItemKind.Song && item.Name.StartsWith("._", StringComparison.Ordinal);

    // The library index answers from memory and never waits for its own build; search goes on without it when it fails.
    private async Task<LibraryWordMatch[]> FindLibraryWordsAsync(ProtocolExecutionContext context, string query, int limit,
        CancellationToken cancellationToken)
    {
        if (libraryIndex == null || limit <= 0 || string.IsNullOrWhiteSpace(query)) return [];
        try { return await libraryIndex.FindByWordsAsync(context, query, limit, cancellationToken) is { } found ? found : []; }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return []; }
    }

    /// <summary>
    /// Service artists that matched songs prove to be one of these library artists. Search hides only those: a
    /// same-named artist without links stays visible and gets song matching queued, so a name alone never hides one.
    /// </summary>
    public async Task<IReadOnlySet<string>> LinkedProviderArtistsAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> libraryArtists, IReadOnlyCollection<Artist> providerArtists, CancellationToken cancellationToken)
    {
        var serviceNames = providerArtists.Where(artist => ArtistKey(artist) != null)
            .Select(artist => FuzzyMatcher.NormalizeForMatching(artist.Name)).ToHashSet(StringComparer.Ordinal);
        if (serviceNames.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var saved = await SavedArtistLinksAsync(context, libraryArtists, cancellationToken);
        foreach (var name in libraryArtists.Where(name => !saved.ContainsKey(name) &&
                     serviceNames.Contains(FuzzyMatcher.NormalizeForMatching(name))).Distinct(StringComparer.Ordinal))
            await QueueArtistLinkAsync(context, name, cancellationToken);
        return LinkedKeys(saved);
    }

    /// <summary>Saved song links for each library artist that has any, keyed by the name as given.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>>> SavedArtistLinksAsync(
        ProtocolExecutionContext context, IReadOnlyCollection<string> libraryArtists, CancellationToken cancellationToken)
    {
        var none = new Dictionary<string, IReadOnlyList<LibraryArtistLink>>(StringComparer.Ordinal);
        if (artistLinks == null || context.Actor?.EffectiveUserId is not { } owner) return none;
        var names = libraryArtists.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal)
            .Take(LinkedArtistLookups).ToArray();
        if (names.Length == 0) return none;
        // Without links every service artist stays visible.
        try
        {
            return (await artistLinks.ReadSavedAsync(owner, names, cancellationToken))
                .Where(item => item.Value.Count > 0).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is not OperationCanceledException) { return none; }
    }

    /// <summary>Queues background song matching for a library artist, at most once a day.</summary>
    public async Task QueueArtistLinkAsync(ProtocolExecutionContext context, string libraryArtist, CancellationToken cancellationToken)
    {
        if (artistLinks == null || context.Actor?.EffectiveUserId is not { } owner) return;
        try { await artistLinks.RequestAsync(owner, libraryArtist, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    public static IReadOnlySet<string> LinkedKeys(IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>> saved) =>
        saved.Values.SelectMany(links => links).Select(link => ArtistKey(link.ProviderId, link.ArtistId)).ToHashSet(StringComparer.Ordinal);

    public async Task RecordArtistCandidatesAsync(ProtocolExecutionContext context, IReadOnlyCollection<string> names,
        IReadOnlyCollection<Artist> artists, CancellationToken token)
    {
        if (artistLinks == null || context.Actor?.EffectiveUserId is not { } owner) return;
        var shown = artists.Where(artist => !IsEmptyArtist(artist)).ToArray();
        // This runs once the search has answered, when the app has often hung up already; its leaving stops nothing here.
        // Same-named artists are only recorded for a person to decide; a search never links them.
        try { await artistLinks.RecordCandidatesAsync(owner, names, shown, CancellationToken.None); }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    public bool IsEmptyArtist(Artist artist) => emptyArtists?.IsEmpty(artist) == true;

    // The checks finish in the background; a later search sees what they found.
    public void ProbeArtists(ProtocolExecutionContext context, IEnumerable<Artist> artists, IEnumerable<string>? libraryNames = null) =>
        _ = emptyArtists?.Probe(providers, context, artists, libraryNames);

    // A service's two sources name an artist by the same id, so a tie to one covers the other.
    public static string ArtistKey(string provider, string artistId) => ServiceCatalog.Key(provider, artistId);

    public static string? ArtistKey(Artist artist) =>
        string.IsNullOrEmpty(artist.ExternalProvider) || string.IsNullOrEmpty(artist.ExternalId)
            ? null : ArtistKey(artist.ExternalProvider, artist.ExternalId);

    public static bool IsLinked(Artist artist, IReadOnlySet<string>? linkedProviderArtists) =>
        linkedProviderArtists != null && ArtistKey(artist) is { } key && linkedProviderArtists.Contains(key);

    /// <summary>
    /// Ranks native and provider rows of each kind; native rows win ties, and other ties keep the services' order as given,
    /// which is what they agree on.
    /// </summary>
    /// <param name="reading">What the services make of the search. Without it, the rows given have to say.</param>
    internal static MusicSearchResult<TPayload> Merge<TPayload>(
        string query,
        IEnumerable<NativeMusicItem<TPayload>> nativeRows,
        IEnumerable<Song> songs,
        IEnumerable<Album> albums,
        IEnumerable<Artist> artists,
        IEnumerable<ExternalPlaylist> playlists,
        IReadOnlySet<string>? linkedProviderArtists,
        SearchReading? reading = null)
    {
        using var merging = RequestTiming.Current?.Stage("merge");
        var native = nativeRows.ToList();
        var providerSongs = songs.ToList();
        var nativeArtists = native.Where(item => item.Kind == MusicItemKind.Artist).ToList();
        var nativeAlbums = native.Where(item => item.Kind == MusicItemKind.Album).ToList();
        var nativeAlbumIds = nativeAlbums.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var nativeAlbumMetadata = nativeAlbums.Select(item => item.AlbumMetadata ?? new Album
        { Id = item.Id, Title = item.Name, Artist = item.ArtistText ?? "", IsLocal = true }).ToArray();
        var ownedAlbumNames = nativeAlbumMetadata.ToLookup(MusicAlbumReleases.FamilyKey, StringComparer.Ordinal);
        var unownedAlbums = albums.Where(album => !ownedAlbumNames[MusicAlbumReleases.FamilyKey(album)]
            .Any(owned => MusicAlbumReleases.Compatible(owned, album)));
        var mergedAlbums = MusicAlbumReleases.Collapse(unownedAlbums.Concat(nativeAlbums.Select(item => item.AlbumMetadata).OfType<Album>()))
            .Where(album => !album.IsLocal || !nativeAlbumIds.Contains(album.Id));
        var songRows = native.Where(item => item.Kind == MusicItemKind.Song).Select(item => new MusicSearchEntry<TPayload> { Native = item })
            .Concat(providerSongs.Select(song => new MusicSearchEntry<TPayload> { Song = song })).ToList();
        var serviceAlbums = mergedAlbums.ToArray();
        var albumRows = nativeAlbums.Select(item => new MusicSearchEntry<TPayload> { Native = item })
            .Concat(serviceAlbums.Select(album => new MusicSearchEntry<TPayload> { Album = album })).ToArray();
        reading ??= SearchReading.Of(query, songRows.Select(Found).ToArray(), albumRows.Select(Found).ToArray());
        return new MusicSearchResult<TPayload>(
            RankSongs(reading, songRows),
            Rank(reading, albumRows.Concat(playlists.Select(playlist => new MusicSearchEntry<TPayload> { Playlist = playlist }))),
            // Beside the library artist, each name has one streaming artist.
            Rank(reading, nativeArtists.Select(item => new MusicSearchEntry<TPayload> { Native = item })
                .Concat(OneServiceArtistPerName(artists.Where(artist => !IsLinked(artist, linkedProviderArtists)))
                    .Select(artist => new MusicSearchEntry<TPayload> { Artist = artist }))))
        { Reading = reading };
    }

    // An album that several services have is one row, as on its artist's page: the copy the listener saved, or else that of
    // the service they put first.
    private static List<Album> OneCopyEach(IReadOnlyList<Album> albums, IReadOnlySet<string>? saved = null) =>
        MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(albums, saved), saved);

    /// <summary>Ranks all kinds together for clients with one combined result limit.</summary>
    public static IEnumerable<MusicSearchEntry<TPayload>> RankTogether<TPayload>(
        string query, MusicSearchResult<TPayload> result)
    {
        var reading = ReadingOf(query, result);
        var knownDurationTitles = KnownDurationTitles(result.Songs);
        return SearchResultOrder.Together([result.Artists, result.Albums, result.Songs], entry =>
        {
            var at = IsSong(entry) ? SongStanding(reading, entry, knownDurationTitles) : Standing(reading, entry);
            return (at.Score, at.Agreed, at.Library, IsSong(entry));
        });
    }

    /// <summary>All kinds together as <see cref="RankTogether"/> ranks them, but with what was most likely meant at the top.</summary>
    internal static List<MusicSearchEntry<TPayload>> TopResultFirst<TPayload>(string query, MusicSearchResult<TPayload> result)
    {
        var ranked = RankTogether(query, result).ToList();
        if (TopResult(query, result) is { } top && ranked.FindIndex(entry => ReferenceEquals(entry, top)) is > 0 and var at)
        {
            ranked.RemoveAt(at);
            ranked.Insert(0, top);
        }
        return ranked;
    }

    private static MusicSearchEntry<TPayload>? TopResult<TPayload>(string query, MusicSearchResult<TPayload> result)
    {
        var reading = ReadingOf(query, result);
        var knownDurationTitles = KnownDurationTitles(result.Songs);
        var made = new Dictionary<MusicSearchEntry<TPayload>, SearchTopCandidate>(ReferenceEqualityComparer.Instance);
        SearchTopCandidate Candidate(MusicSearchEntry<TPayload> entry) => made.TryGetValue(entry, out var known) ? known : made[entry] = Made(entry);
        SearchTopCandidate Made(MusicSearchEntry<TPayload> entry)
        {
            SearchTopCandidate Of(SearchTopKind kind, SearchTopName name, SearchVotes? votes, string? key, bool agreed, int? songCount = null) =>
                new(kind, name, entry.Native != null, Math.Max(1, (votes?.Services(key) ?? 0) + (entry.Native != null ? 1 : 0)), songCount, entry, agreed,
                    votes?.Starts(key) ?? 0, Seconds: entry.Song is { } song ? RecordingDuration(song) : entry.Native?.DurationSeconds);
            if (entry.Playlist is { } playlist) return Of(SearchTopKind.Playlist, new(playlist.Name), null, null, false);
            if (ArtistName(entry) is { } artist)
            {
                var named = SearchListing.ArtistKey(artist);
                return Of(SearchTopKind.Artist, new(artist), reading.Artists, named, !reading.AlbumMeant && reading.Artist != null && named == reading.Artist);
            }
            if (IsSong(entry))
            {
                var key = entry.Song is { } song ? RecordingKey(song) : RecordingKey(entry.Native!.Name, entry.Native.ArtistText);
                return Of(SearchTopKind.Song, new(entry.Song?.Title ?? entry.Native!.Name,
                    entry.Song is { Artists.Count: > 0 } credited ? string.Join(", ", credited.Artists) : entry.Song?.Artist ?? entry.Native?.ArtistText,
                    entry.Song?.Album ?? entry.Native?.AlbumText, query), reading.Songs, key, reading.Songs.Agreed(key));
            }
            var release = entry.Album is { } album ? SearchListing.AlbumKey(album) : SearchListing.AlbumKey(entry.Native!.Name, entry.Native.ArtistText);
            return Of(SearchTopKind.Album, new(entry.Album?.Title ?? entry.Native!.Name, entry.Album?.Artist ?? entry.Native?.ArtistText, typed: query),
                reading.Albums, release, reading.Albums.Agreed(release), entry.Album?.SongCount ?? entry.Native?.AlbumMetadata?.SongCount);
        }
        SearchTopCandidate[] Listed(IEnumerable<MusicSearchEntry<TPayload>> rows) => rows.Take(TopResultWeighs).Select(Candidate).ToArray();
        var best = SearchTopResult.BestFit([.. result.Artists, .. result.Albums, .. result.Songs], entry =>
            (ArtistName(entry), (IsSong(entry) ? SongStanding(reading, entry, knownDurationTitles) : Standing(reading, entry)).Score, entry.Native != null), reading.Texts);
        return SearchTopResult.Pick(reading.Spelling ?? reading.Query, best == null ? null : Candidate(best), Listed(result.Songs),
            Listed(result.Albums.Where(entry => entry.Playlist == null)), Listed(result.Artists))?.Row as MusicSearchEntry<TPayload>;
    }

    // As many rows of each kind as a search page shows. Further down a long list are other people's songs of that name.
    private const int TopResultWeighs = 20;

    private static SearchReading ReadingOf<TPayload>(string query, MusicSearchResult<TPayload> result) => result.Reading ??
        SearchReading.Of(query, result.Songs.Select(Found).ToArray(), result.Albums.Where(entry => entry.Playlist == null).Select(Found).ToArray());

    private static List<MusicSearchEntry<TPayload>> RankSongs<TPayload>(SearchReading reading, List<MusicSearchEntry<TPayload>> rows)
    {
        var knownDurationTitles = KnownDurationTitles(rows);
        return Arrange(rows, entry => SongStanding(reading, entry, knownDurationTitles));
    }

    private static List<MusicSearchEntry<TPayload>> Rank<TPayload>(SearchReading reading, IEnumerable<MusicSearchEntry<TPayload>> rows) =>
        Arrange(rows, entry => Standing(reading, entry));

    private static List<MusicSearchEntry<TPayload>> Arrange<TPayload>(IEnumerable<MusicSearchEntry<TPayload>> rows,
        Func<MusicSearchEntry<TPayload>, SearchStanding> standing) => SearchResultOrder.Arrange(rows.Select((entry, index) => (Entry: entry, Index: index)),
            row => standing(row.Entry) with { Place = (0, row.Index) }).Select(row => row.Entry).ToList();

    private static string? ArtistName<TPayload>(MusicSearchEntry<TPayload> entry) =>
        entry.Artist?.Name ?? (entry.Native?.Kind == MusicItemKind.Artist ? entry.Native.Name : null);

    private static bool IsSong<TPayload>(MusicSearchEntry<TPayload> entry) => entry.Song != null || entry.Native?.Kind == MusicItemKind.Song;

    private static SearchStanding SongStanding<TPayload>(SearchReading reading, MusicSearchEntry<TPayload> entry, IReadOnlySet<string> knownDurationTitles)
    {
        var knownDuration = knownDurationTitles.Contains(RecordingTitle(entry));
        if (entry.Native is not { } item)
        {
            var service = RecordingKey(entry.Song!);
            return new(reading.Score(entry.Song!, knownDuration), false, reading.Songs.For(service), Song: service,
                Seconds: RecordingDuration(entry.Song!), Agreed: reading.Songs.Agreed(service));
        }
        var key = RecordingKey(item.Name, item.ArtistText);
        return new(LibraryScore(item.LibrarySpelling is { } spelling ? [.. reading.Texts, spelling] : reading.Texts, reading.Artist, item,
                text => SearchRelevanceRanker.ScoreSong(text, item.Name, item.ArtistText, item.AlbumText, item.AlbumArtistText, item.DurationSeconds,
                    provenRecording: true, hasKnownDurationVersion: knownDuration)),
            true, reading.Songs.For(key), Song: key, Seconds: item.DurationSeconds, Agreed: reading.Songs.Agreed(key), Plays: item.PlayCount);
    }

    private static SearchStanding Standing<TPayload>(SearchReading reading, MusicSearchEntry<TPayload> entry)
    {
        SearchStanding Album(double score, bool library, string key) =>
            new(score, library, reading.Albums.For(key), Agreed: reading.Albums.Agreed(key));
        return entry switch
        {
            { Native: { Kind: MusicItemKind.Artist } item } => new(reading.Texts.Max(text => SearchRelevanceRanker.ScoreArtist(text, item.Name, item.ArtistText)),
                true, reading.Artists.For(SearchListing.ArtistKey(item.Name))),
            { Native: { } item } => Album(LibraryScore(reading.Texts, reading.AlbumMeant ? null : reading.Artist, item,
                text => SearchRelevanceRanker.Score(text, item.Name, item.ArtistText)), true, SearchListing.AlbumKey(item.Name, item.ArtistText)),
            { Album: { } album } => Album(reading.Score(album), false, SearchListing.AlbumKey(album)),
            { Artist: { } artist } => new(reading.Score(artist), false, reading.Artists.For(SearchListing.ArtistKey(artist.Name))),
            { Playlist: { } playlist } => new(reading.Texts.Max(text => SearchRelevanceRanker.Score(text, playlist.Name, playlist.CuratorName)), false),
            _ => default
        };
    }

    // One of the library that is called exactly what was typed may be what was meant, though it is also an artist's name.
    private static double LibraryScore<TPayload>(IReadOnlyList<string> texts, string? named, NativeMusicItem<TPayload> item, Func<string, double> fit) =>
        SearchRelevanceRanker.ForNamedArtist(texts.Max(fit), named, item.ArtistText, item.AlbumArtistText,
            named != null && texts.Any(text => SearchRelevanceRanker.IsTitled(text, item.Name, item.ArtistText, item.AlbumArtistText)));

    private static SearchRelevanceRanker.FoundName Found<TPayload>(MusicSearchEntry<TPayload> entry) =>
        // A library copy that stands in for a service's song is still what the service answered with.
        (entry.Origin ?? entry.Song) is { } song ? SearchRelevanceRanker.Found(song)
            : entry.Album is { } album ? SearchRelevanceRanker.Found(album)
            : new(entry.Native!.Name, entry.Native.ArtistText, entry.Native.AlbumArtistText, []);

    private static HashSet<string> KnownDurationTitles<TPayload>(IEnumerable<MusicSearchEntry<TPayload>> entries) =>
        entries.Where(entry => entry.Native?.DurationSeconds is > 0 || entry.Song?.Duration is > 0)
            .Select(entry => RecordingTitle(entry))
            .ToHashSet(StringComparer.Ordinal);

    private static string RecordingTitle<TPayload>(MusicSearchEntry<TPayload> entry) =>
        SearchRelevanceRanker.RecordingTitle(entry.Native?.Name ?? entry.Song!.Title,
            entry.Native?.ArtistText ?? entry.Song?.Artist, entry.Native?.AlbumArtistText ?? entry.Song?.AlbumArtist);

    // The library check gets what is left of a two-second search, never under 300 ms, so quick services leave it room
    // and a slow one can't stretch the answer much past the provider cap.
    internal static TimeSpan EnrichmentBudget(long elapsedMilliseconds) =>
        TimeSpan.FromMilliseconds(Math.Max(300, 2_000 - elapsedMilliseconds));

    public async Task<IReadOnlyList<MusicSearchEntry<TPayload>>> ProjectSearchSongsAsync<TPayload>(
        ProtocolExecutionContext context, IReadOnlyList<Song> songs, INativeMusicSearch<TPayload> native,
        CancellationToken cancellationToken = default)
    {
        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(1), timeProvider ?? TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.CancellationToken, window.Token);
        try { return await Task.Run(PrepareAsync).WaitAsync(stop.Token); }
        catch (OperationCanceledException) when (window.IsCancellationRequested && !cancellationToken.IsCancellationRequested &&
            !context.CancellationToken.IsCancellationRequested)
        { return songs.Select(song => new MusicSearchEntry<TPayload> { Song = song }).ToArray(); }

        async Task<IReadOnlyList<MusicSearchEntry<TPayload>>> PrepareAsync()
        {
            var copies = songs.Select(song => song.Copy()).ToArray();
            if (savedLibrary != null) await savedLibrary.PreferSavedIdsAsync(context, copies, [], stop.Token);
            return await ProjectSongsAsync(context, copies, native, stop.Token, cacheSearch: true);
        }
    }

    /// <summary>Projects a provider mix through the same accessible native recording choices as search.</summary>
    public async Task<IReadOnlyList<MusicSearchEntry<TPayload>>> ProjectSongsAsync<TPayload>(
        ProtocolExecutionContext context, IReadOnlyList<Song> songs, INativeMusicSearch<TPayload> native,
        CancellationToken cancellationToken = default, bool cacheSearch = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, NativeMusicItem<TPayload>> owned;
        try
        {
            owned = await ResolveOwnedSongsAsync(context, songs, [], native, cancellationToken, cacheSearch);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            owned = new Dictionary<string, NativeMusicItem<TPayload>>();
        }
        var result = new List<MusicSearchEntry<TPayload>>();
        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        var seenRecordings = new HashSet<Guid>();
        foreach (var song in songs)
        {
            owned.TryGetValue(song.Id, out var copy);
            if (!seenItems.Add(copy == null ? $"provider:{song.Id}" : $"native:{copy.Id}")) continue;
            if (song.CanonicalRecordingId is { } recording && recording != Guid.Empty &&
                !seenRecordings.Add(recording)) continue;
            result.Add(copy == null ? new() { Song = song } : new() { Native = copy, Origin = song });
        }
        return result;
    }

    private async Task PreferOwnedSongsAsync<TPayload>(
        ProtocolExecutionContext context,
        List<Song> songs,
        List<NativeMusicItem<TPayload>> nativeSongs,
        INativeMusicSearch<TPayload> native,
        CancellationToken cancellationToken)
    {
        var owned = await ResolveOwnedSongsAsync(context, songs, nativeSongs, native, cancellationToken, cacheSearch: true);
        var existing = nativeSongs.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var song in songs)
            if (owned.TryGetValue(song.Id, out var copy) && existing.Add(copy.Id)) nativeSongs.Add(copy);
        songs.RemoveAll(song => owned.ContainsKey(song.Id));
    }

    private async Task<IReadOnlyDictionary<string, NativeMusicItem<TPayload>>> ResolveOwnedSongsAsync<TPayload>(
        ProtocolExecutionContext context, IReadOnlyList<Song> songs,
        IReadOnlyList<NativeMusicItem<TPayload>> existing,
        INativeMusicSearch<TPayload> native, CancellationToken cancellationToken, bool cacheSearch = false)
    {
        if (libraryIndex == null || songs.Count == 0) return new Dictionary<string, NativeMusicItem<TPayload>>();
        // Search also ties a service song to a library song by title, main artist and length when no identifier does.
        var lookups = songs.Select(song =>
                new LibraryRecordingLookup(song.Id, song.CanonicalRecordingId, song.Isrc, song.ExternalProvider, song.ExternalId,
                    cacheSearch ? new LibraryRecordingFacts(song.Title, song.Artist, song.Album, RecordingDuration(song)) : null))
            .ToArray();
        var matches = cacheSearch
            ? await FindOwnedSearchTracksAsync(context, lookups, cancellationToken)
            : await libraryIndex.FindKnownRecordingTracksAsync(context, lookups, cancellationToken);
        var ids = matches.Values.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var present = existing.Where(item => ids.Contains(item.Id)).ToArray();
        var missing = ids.Except(present.Select(item => item.Id), StringComparer.Ordinal).ToArray();
        IReadOnlyList<NativeMusicItem<TPayload>> fetched = [];
        try
        {
            if (missing.Length > 0) fetched = await native.GetSongsAsync(missing, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        fetched = present.Concat(fetched.Where(item => ids.Contains(item.Id))).DistinctBy(item => item.Id).ToArray();
        var byId = fetched.OfType<NativeMusicItem<TPayload>>()
            .Where(item => context.Policy?.Includes(item.ExplicitContentLyrics) != false)
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        return matches.Where(item => byId.ContainsKey(item.Value))
            .ToDictionary(item => item.Key, item => byId[item.Value], StringComparer.Ordinal);
    }

    private async Task<IReadOnlyDictionary<string, string>> FindOwnedSearchTracksAsync(
        ProtocolExecutionContext context, LibraryRecordingLookup[] lookups, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.CancellationToken.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        long? libraryRevision = null;
        if (factory != null)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            libraryRevision = db.LibraryReadRevision;
        }
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            context.Protocol,
            context.BackendInstanceId,
            context.VerifiedBackendPrincipalId,
            context.Actor,
            context.Policy,
            Settings = settings?.Version,
            Library = libraryRevision,
            Lookups = lookups
        }))));
        OwnedSearchLookup cached;
        bool shared;
        lock (ownedSearchLookups)
        {
            if (!ownedSearchLookups.TryGetValue(key, out cached!) || cached.ExpiresAt <= clock.GetUtcNow())
            {
                if (ownedSearchLookups.Count >= 256)
                    ownedSearchLookups.Remove(ownedSearchLookups.MinBy(item => item.Value.ExpiresAt).Key);
                // Everyone who searches the same waits for this one lookup, so it goes on when the search that began it is dropped.
                var lasting = context.Detached(context.Deadline, CancellationToken.None);
                cached = new(clock.GetUtcNow().AddMinutes(10), new(async () =>
                    await libraryIndex!.FindKnownRecordingTracksAsync(lasting, lookups, CancellationToken.None)));
                ownedSearchLookups[key] = cached;
            }
            shared = cached.Work.IsValueCreated;
        }
        using var waiting = shared ? RequestTiming.Current?.Stage("lock") : null;
        try { return await cached.Work.Value.WaitAsync(cancellationToken).WaitAsync(context.CancellationToken); }
        catch
        {
            if (cached.Work.IsValueCreated && (cached.Work.Value.IsFaulted || cached.Work.Value.IsCanceled))
                lock (ownedSearchLookups)
                    if (ownedSearchLookups.GetValueOrDefault(key) == cached) ownedSearchLookups.Remove(key);
            throw;
        }
    }
}
