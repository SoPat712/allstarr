using System.Text.Json.Nodes;
using System.Threading.Channels;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.ClientApiV2;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using System.Globalization;

namespace allstarr.Controllers.ClientApi;

internal sealed record RankedSearchRow(JsonObject Item, string Section, Song? Song = null, Artist? Artist = null,
    Album? Album = null, ExternalPlaylist? Playlist = null, NativeMusicItem<object>? Native = null)
{
    internal Dictionary<string, double> Scores { get; } = new(StringComparer.Ordinal);
    /// <summary>The library song Allstarr matched this service song to, which proves the two are one recording.</summary>
    internal string? LibraryCopy { get; init; }
    /// <summary>What people answered about service albums and this library album, or null when that isn't known.</summary>
    internal IReadOnlyList<LibraryAlbumFix>? AlbumFixes { get; set; }
    /// <summary>"Explicit" or "Clean" once both editions of this album are listed.</summary>
    internal string? Edition { get; set; }
    /// <summary>
    /// Where the row stands among equally good ones: the listener's order of services, then the service's own order, by the
    /// best placed of its copies. A service lists the well-known song first, whichever copy of it the row shows.
    /// </summary>
    internal (int Service, int Index) Place { get; set; }
    /// <summary>How well an album, artist or playlist fits what was typed, before a named artist or a corrected spelling counts.</summary>
    internal double? Fit { get; set; }
    /// <summary>The row's names as the top result's rule compares them.</summary>
    internal SearchTopName? TopName { get; set; }
    /// <summary>
    /// Services whose copy joined this row, id to name. It keeps the ones alsoOn leaves out because their copy has an id
    /// already listed.
    /// </summary>
    private Dictionary<string, string> Joined { get; } = new(StringComparer.Ordinal);

    /// <summary>Every service this row stands for, the library included, id to name.</summary>
    internal IReadOnlyDictionary<string, string> Sources()
    {
        var sources = new Dictionary<string, string>(Joined, StringComparer.Ordinal);
        // A combined artist is labelled Allstarr, which is not a service; its parts are all in alsoOn.
        foreach (var part in (Item["alsoOn"] as JsonArray)?.OfType<JsonObject>().Prepend(Item) ?? [Item])
            if (part["source"]?.GetValue<string>() is { Length: > 0 } id && id != V2SearchStream.CombinedSource)
                sources.TryAdd(id, part["sourceName"]?.GetValue<string>() ?? id);
        return sources;
    }

    /// <summary>The other copies joined in this row. Any of them can prove that one more belongs here.</summary>
    internal List<RankedSearchRow> Copies { get; } = [];

    // Whom the joined copies name on the song. One service's "Fortnight" is another's "Fortnight (feat. Post Malone)", and
    // whoever types his name means this row, whichever copy leads it.
    private readonly HashSet<string> guests = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<string> Guests() => guests.Concat(Section != "songs" ? []
        : Song is { } song ? SearchRelevanceRanker.GuestsOf(song.Title, SearchRelevanceRanker.Credits(song))
        : SearchRelevanceRanker.GuestsOf(Native!.Name, Native.ArtistText));

    internal void StandsForToo(RankedSearchRow copy)
    {
        foreach (var (id, name) in copy.Sources()) Joined.TryAdd(id, name);
        Copies.Add(copy);
        Copies.AddRange(copy.Copies);
        var known = guests.Count;
        guests.UnionWith(copy.Guests());
        if (guests.Count > known) Scores.Clear();
    }

    private string? key;
    /// <summary>What it is called and by whom. Two rows can only be the same when this matches, and services vote by it.</summary>
    internal string Key => key ??= this switch
    {
        { Section: "songs", Song: { } song } => SearchListing.SongKey(song),
        { Section: "songs", Native: { } native } => MusicSearchService.RecordingKey(native.Name, native.ArtistText),
        { Section: "albums", Album: { } album } => SearchListing.AlbumKey(album),
        { Section: "albums", Native: { } native } => SearchListing.AlbumKey(native.Name, native.ArtistText),
        { Artist: { } artist } => SearchListing.ArtistKey(artist.Name),
        { Section: "artists", Native: { } native } => SearchListing.ArtistKey(native.Name),
        _ => Item["Id"]?.GetValue<string>() ?? ""
    };

    private string? recordingTitle;
    internal string RecordingTitle => recordingTitle ??= SearchRelevanceRanker.RecordingTitle(Song?.Title ?? Native!.Name,
        Song?.Artist ?? Native?.ArtistText, Song?.AlbumArtist ?? Native?.AlbumArtistText);

    internal double ScoreFor(string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Scores.TryGetValue(query, out var cached)) return cached;
        var value = this switch
        {
            { Song: { } song } => SearchRelevanceRanker.ScoreSong(query, song, guests: guests, cancellationToken: token),
            { Native: { Kind: MusicItemKind.Song } native } => SearchRelevanceRanker.ScoreSong(query, native.Name, native.ArtistText,
                native.AlbumText, native.AlbumArtistText, native.DurationSeconds, provenRecording: true, guests: guests, cancellationToken: token),
            { Native: { Kind: MusicItemKind.Artist } native } => SearchRelevanceRanker.ScoreArtist(query, native.Name, native.ArtistText, token),
            { Native: { } native } => SearchRelevanceRanker.Score(query, native.Name, native.ArtistText, cancellationToken: token),
            { Album: { } album } => SearchRelevanceRanker.ScoreAlbum(query, album, token),
            { Artist: { } artist } => SearchRelevanceRanker.ScoreArtist(query, artist.Name, cancellationToken: token),
            { Playlist: { } playlist } => SearchRelevanceRanker.Score(query, playlist.Name, playlist.CuratorName, cancellationToken: token),
            _ => 0
        };
        Scores[query] = value;
        return value;
    }

    internal static double WithKnownDuration(double score)
    {
        var evidence = score % 5 == 1 ? 1 : 0;
        var adjusted = Math.Max(0, score - evidence - 25);
        return adjusted > 0 ? adjusted + evidence : 0;
    }

    internal double Score
    {
        get
        {
            if (!Item.TryGetPropertyValue("score", out var node) || node is null)
            {
                return 0.0;
            }
            if (node is JsonValue val)
            {
                if (val.TryGetValue<double>(out var d))
                {
                    return d;
                }
                var obj = val.GetValue<object>();
                if (obj is System.Text.Json.JsonElement elem && elem.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    return elem.GetDouble();
                }
                return Convert.ToDouble(obj, CultureInfo.InvariantCulture);
            }
            return 0.0;
        }
    }
}

/// <param name="Ranked">Every section before the cut by the limit.</param>
internal sealed record RankedSearchBatch(int Revision, IReadOnlyList<string> Providers, RankedSearchRow? Top,
    IReadOnlyList<RankedSearchRow> Items, IReadOnlyDictionary<string, RankedSearchRow[]> Sections, IReadOnlyList<string>? Late,
    IReadOnlyDictionary<string, RankedSearchRow[]> Ranked);

/// <param name="publish">Given each snapshot when it is due; the last one has its late providers set.</param>
/// <param name="prepare">
/// Told, whenever answers arrive, which songs now rank within the limit, so the caller can start on them before the next
/// snapshot is due. It must return at once; a snapshot may still list songs it was not told about.
/// </param>
/// <param name="sourceOrder">
/// The listener's order of services. It decides which service's copy leads a row several services list, and breaks ties,
/// so the same answers give the same snapshot whichever service answered first.
/// </param>
internal sealed partial class RankedSearchSnapshots(string query, int limit, IReadOnlyList<string> requested,
    string? preferred, TimeProvider clock, Func<RankedSearchBatch, CancellationToken, Task> publish,
    Func<IReadOnlyList<RankedSearchRow>, CancellationToken, Task>? refresh = null,
    Action<IReadOnlyList<RankedSearchRow>, CancellationToken>? prepare = null,
    IReadOnlyList<string>? sourceOrder = null)
{
    private sealed record Update(string? Provider, IReadOnlyList<RankedSearchRow> Rows,
        IReadOnlyList<string>? Late, TaskCompletionSource? Accepted = null, IReadOnlySet<string>? Linked = null,
        IReadOnlyList<(string Id, JsonObject Entry)>? AlsoOn = null, string? Spelled = null, SearchListing? Listing = null);
    private readonly Channel<Update> updates = Channel.CreateUnbounded<Update>(new() { SingleReader = true });
    private readonly Dictionary<string, List<RankedSearchRow>> sections = requested.ToDictionary(section => section, _ => new List<RankedSearchRow>());
    private readonly List<string> providers = [];
    // What the services make of the search, from everything each of them listed.
    private readonly SearchReader reader = new(query);
    // The rows a newcomer could be a copy of, by everything that can prove it.
    private readonly Dictionary<string, List<RankedSearchRow>> handles = new(StringComparer.Ordinal);
    private int revision;
    // How many services were asked for songs, albums and artists, or none when nobody said, and how many have answered.
    private volatile int asked;
    private int answered;
    // The top result apps were last given.
    private RankedSearchRow? lastTop;
    // Service artists that matched songs tie to a library artist; they live in that artist's alsoOn instead.
    private IReadOnlySet<string> linked = new HashSet<string>();
    // Library artists by normalized name, so a same-named service artist can name the one it might be.
    private ILookup<string, RankedSearchRow> libraryArtists = Array.Empty<RankedSearchRow>().ToLookup(row => "");
    // The library's own spelling of the query ("Cyber Sex" for "cybersex"); every row scores against both.
    private string? spelled;

    /// <summary>
    /// Says how many services were asked. The top result is then held back until it is likely to stay: the first answers
    /// often name another song than the rest do, and apps show it large.
    /// </summary>
    internal void Expect(int services) => asked = services;

    /// <param name="alsoOn">Service artists proven to be an artist already listed; each joins that row's alsoOn.</param>
    /// <param name="listing">Everything the service listed in its own order; without it the rows given count as that.</param>
    internal async Task AddAsync(string provider, IReadOnlyList<RankedSearchRow> rows, CancellationToken token,
        IReadOnlyList<(string Id, JsonObject Entry)>? alsoOn = null, SearchListing? listing = null)
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WriteAsync(new(provider, rows, null, accepted, AlsoOn: alsoOn, Listing: listing), token);
        await accepted.Task.WaitAsync(token);
    }

    internal async Task AddLibraryAsync(IReadOnlyList<RankedSearchRow> rows, CancellationToken token,
        IReadOnlySet<string>? linkedArtists = null, string? spelling = null)
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WriteAsync(new(null, rows, null, accepted, linkedArtists, Spelled: spelling), token);
        await accepted.Task.WaitAsync(token);
    }

    // An answer that comes after the snapshots failed reports what they failed of, not that they ended.
    private async Task WriteAsync(Update update, CancellationToken token)
    {
        try { await updates.Writer.WriteAsync(update, token); }
        catch (ChannelClosedException closed) when (closed.InnerException is { } cause)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cause);
        }
    }

    internal void Complete(IReadOnlyList<string> late)
    {
        updates.Writer.TryWrite(new(null, [], late));
        updates.Writer.TryComplete();
    }

    /// <param name="token">Stops the snapshots outright: the listener left.</param>
    /// <param name="waitLimit">
    /// After this nothing a snapshot waits for (artwork, the caller's reads) is waited for any more, but snapshots, the
    /// final one above all, are still published with what is known. <c>refresh</c>, <c>prepare</c> and <c>publish</c>
    /// are given a token that ends at either.
    /// </param>
    internal async Task RunAsync(CancellationToken token, CancellationToken waitLimit = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, waitLimit);
        var firstPaint = clock.GetUtcNow().AddMilliseconds(400);
        DateTimeOffset? last = null;
        IReadOnlyList<string>? late = null;
        var dirty = true;
        var unprepared = false;
        Update? taking = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                while (updates.Reader.TryRead(out var update))
                {
                    token.ThrowIfCancellationRequested();
                    taking = update;
                    if (update.Provider is { } provider && !providers.Contains(provider, StringComparer.Ordinal)) providers.Add(provider);
                    // The library is asked again for a misspelt search, so its rows can come twice.
                    if (update.Linked is { Count: > 0 } artists) linked = linked.Union(artists).ToHashSet();
                    if (update.Spelled is { Length: > 0 } spelling) spelled = spelling;
                    if (update.Listing != null) answered++;
                    if (update.Provider is { } service)
                        reader.Add(service, update.Listing ?? SearchListing.Of(update.Rows.Select(row => row.Song).OfType<Song>().ToArray(),
                            update.Rows.Select(row => row.Album).OfType<Album>().ToArray(), update.Rows.Select(row => row.Artist).OfType<Artist>().ToArray()));
                    if (update.Provider == null && update.Rows.Count > 0)
                    {
                        PruneLinkedArtists();
                        libraryArtists = libraryArtists.SelectMany(rows => rows).Concat(update.Rows.Where(row => row.Native?.Kind == MusicItemKind.Artist))
                            .ToLookup(row => FuzzyMatcher.NormalizeForMatching(row.Native!.Name));
                    }
                    var source = SourceRank(update.Provider);
                    foreach (var section in update.Rows.GroupBy(row => row.Section))
                        foreach (var (row, index) in section.Select((row, index) => (row, index)))
                        {
                            token.ThrowIfCancellationRequested();
                            // Services the listener's order doesn't name stay in the order they answered.
                            row.Place = row.Native != null ? (-1, index) : (source, source == int.MaxValue ? 0 : index);
                            if (IsLinked(row) || !sections.TryGetValue(row.Section, out var rows)) continue;
                            // A copy may be what ties two listed rows together.
                            var joined = row;
                            while (Twin(joined, token) is { } listed)
                            {
                                rows.Remove(listed);
                                rows.Remove(joined);
                                joined = Merge(listed, joined);
                            }
                            if (!rows.Contains(joined)) rows.Add(joined);
                            Remember(joined);
                        }
                    TagNamesakes(token);
                    foreach (var (id, entry) in update.AlsoOn ?? [])
                        if (sections.GetValueOrDefault("artists")?.FirstOrDefault(row => row.Item["Id"]?.GetValue<string>() == id) is { } listed)
                        {
                            // The first joined part makes the row a combined entry: labelled Allstarr, listing its own part first.
                            if (listed.Item["alsoOn"] is not JsonArray also)
                            {
                                listed.Item["alsoOn"] = also = [new JsonObject
                                {
                                    ["source"] = listed.Item["source"]?.DeepClone(),
                                    ["sourceName"] = listed.Item["sourceName"]?.DeepClone(),
                                    ["id"] = id
                                }];
                                listed.Item["source"] = V2SearchStream.CombinedSource;
                                listed.Item["sourceName"] = V2SearchStream.CombinedSourceName;
                            }
                            also.Add(entry);
                        }
                    late = update.Late ?? late;
                    dirty = true;
                    unprepared |= update.Rows.Count > 0;
                    update.Accepted?.TrySetResult();
                }
                if (unprepared && prepare != null && sections.TryGetValue("songs", out var songs) && songs.Count > 0)
                    prepare(songs.OrderByDescending(row => spelled == null ? row.ScoreFor(query, token)
                            : Math.Max(row.ScoreFor(query, token), row.ScoreFor(spelled, token)))
                        .ThenBy(row => row.Place).Take(limit).ToArray(), waiting.Token);
                unprepared = false;
                var ready = providers.Count >= 2 && (preferred == null || providers.Contains(preferred, StringComparer.Ordinal));
                var due = last?.AddMilliseconds(250) ?? (ready ? clock.GetUtcNow() : firstPaint);
                if (dirty && (late != null || clock.GetUtcNow() >= due))
                {
                    await EmitAsync(late, token, waiting.Token);
                    last = clock.GetUtcNow();
                    dirty = false;
                    if (late != null) return;
                }
                if (!dirty)
                {
                    if (!await updates.Reader.WaitToReadAsync(token)) return;
                    continue;
                }
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                var incoming = updates.Reader.WaitToReadAsync(wake.Token).AsTask();
                var timer = Task.Delay(MaxDelay(due - clock.GetUtcNow()), clock, wake.Token);
                await Task.WhenAny(incoming, timer);
                if (incoming.IsCompletedSuccessfully && !incoming.Result) await timer;
                await wake.CancelAsync();
                token.ThrowIfCancellationRequested();
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            updates.Writer.TryComplete(error);
            throw;
        }
        finally
        {
            updates.Writer.TryComplete();
            // Whoever adds an answer that ends the snapshots must not wait for it forever.
            taking?.Accepted?.TrySetCanceled();
            while (updates.Reader.TryRead(out var unread)) unread.Accepted?.TrySetCanceled();
        }
    }

    // A service artist that shares a library artist's name without being tied to it lists that library artist, so an app can ask "Same artist?".
    private void TagNamesakes(CancellationToken token)
    {
        if (!sections.TryGetValue("artists", out var rows)) return;
        foreach (var row in rows.Where(row => row.Native == null && row.Artist != null && row.Item["namesakes"] == null))
        {
            token.ThrowIfCancellationRequested();
            if (libraryArtists[FuzzyMatcher.NormalizeForMatching(row.Artist!.Name)].ToArray() is { Length: > 0 } namesakes)
                row.Item["namesakes"] = new JsonArray(namesakes.Select(library => (JsonNode)new JsonObject
                {
                    ["id"] = library.Native!.Id,
                    ["name"] = library.Native.Name
                }).ToArray());
        }
    }

    private bool IsLinked(RankedSearchRow row) => row.Native == null && row.Artist != null && MusicSearchService.IsLinked(row.Artist, linked);

    private void PruneLinkedArtists()
    {
        if (linked.Count == 0) return;
        if (sections.TryGetValue("artists", out var artistRows)) artistRows.RemoveAll(IsLinked);
    }

    // One row per recording: a copy proven to be a listed song (the same service song from another source, say), or a service's
    // copy of a listed album, joins that row. Two library albums of one name stay separate rows, and so does any copy without proof.
    private RankedSearchRow? Twin(RankedSearchRow row, CancellationToken token) => row.Section is not ("songs" or "albums") ? null
        : Handles(row).SelectMany(handle => handles.GetValueOrDefault(handle) ?? []).FirstOrDefault(listed =>
        {
            token.ThrowIfCancellationRequested();
            return Same(listed, row);
        });

    private static IEnumerable<string> Handles(RankedSearchRow row) => row.Copies.Prepend(row).SelectMany(copy =>
    {
        var found = new List<string> { copy.Section + ":" + copy.Key };
        if (copy.Album is { ExternalProvider: { Length: > 0 } service, ExternalId: { Length: > 0 } release }) found.Add("release:" + ServiceCatalog.Key(service, release));
        // An album someone said is this one may be called something else.
        found.AddRange((copy.AlbumFixes ?? []).Where(fix => fix.Same).Select(fix => "release:" + ServiceCatalog.Key(fix.ProviderId, fix.AlbumId)));
        if (copy.Section != "songs") return found;
        if ((copy.Native?.Id ?? copy.LibraryCopy) is { } library) found.Add("library:" + library);
        if (copy.Song is not { } song) return found;
        if (song.Id.Length > 0) found.Add("id:" + song.Id);
        if (song.CanonicalRecordingId is { } recording && recording != Guid.Empty) found.Add("recording:" + recording);
        if (song is { ExternalProvider: { Length: > 0 } provider, ExternalId: { Length: > 0 } id }) found.Add("service:" + ServiceCatalog.Key(provider, id));
        return found;
    }).Distinct(StringComparer.Ordinal);

    private void Remember(RankedSearchRow row)
    {
        if (row.Section is not ("songs" or "albums")) return;
        foreach (var handle in Handles(row))
        {
            if (!handles.TryGetValue(handle, out var rows)) handles[handle] = rows = [];
            if (!rows.Contains(row)) rows.Add(row);
        }
    }

    private void Forget(RankedSearchRow row)
    {
        foreach (var handle in Handles(row)) handles.GetValueOrDefault(handle)?.Remove(row);
    }

    private static bool Same(RankedSearchRow listed, RankedSearchRow row)
    {
        if (ReferenceEquals(listed, row) || listed.Native != null && row.Native != null) return false;
        var pairs = listed.Copies.Prepend(listed).SelectMany(left => row.Copies.Prepend(row).Select(right => (left, right)));
        if (listed.Section == "albums") return SameAlbum(pairs.ToArray());
        // One proof is enough, as long as the two rows shown don't contradict it.
        return Proven(listed, row) || pairs.Any(pair => Proven(pair.left, pair.right)) &&
            (listed.Song ?? AsSong(listed.Native)) is { } left && (row.Song ?? AsSong(row.Native)) is { } right &&
            MusicSearchService.CanBeOneRecording(left, right);
    }

    // What someone answered about a library album settles it. Otherwise the copies have to agree, a library album with a
    // service's by the rule that leaves an owned album out of the services' lists.
    private static bool SameAlbum((RankedSearchRow left, RankedSearchRow right)[] pairs)
    {
        static bool? Answered(RankedSearchRow library, RankedSearchRow service) => service.Album is { ExternalProvider: { } provider, ExternalId: { } id }
            ? library.AlbumFixes?.FirstOrDefault(fix => fix.Covers(provider, id))?.Same : null;
        var answers = pairs.Select(pair => Answered(pair.left, pair.right) ?? Answered(pair.right, pair.left)).ToArray();
        if (answers.Contains(false)) return false;
        if (answers.Contains(true)) return true;
        // Many libraries hold a song or two of an album. A service that doesn't say how many songs its copy has can't tell
        // such an album from the whole one, so another copy has to have as many as the library's.
        var copies = pairs.SelectMany(pair => new[] { pair.left, pair.right }).ToArray();
        if (copies.Select(copy => copy.Native?.AlbumMetadata?.SongCount).FirstOrDefault(count => count > 0) is { } songs &&
            !copies.Any(copy => copy.Album?.SongCount == songs)) return false;
        return pairs.All(pair => pair switch
        {
            ({ Album: { } left }, { Album: { } right }) => MusicSearchService.SameSearchRelease(left, right),
            ({ Native.AlbumMetadata: { } owned, AlbumFixes: not null }, { Album: { } service }) => MusicAlbumReleases.Compatible(owned, service),
            ({ Album: { } service }, { Native.AlbumMetadata: { } owned, AlbumFixes: not null }) => MusicAlbumReleases.Compatible(owned, service),
            _ => false
        });
    }

    private static bool Proven(RankedSearchRow listed, RankedSearchRow row)
    {
        if (listed.Native != null && row.Native != null) return false;
        // A song Allstarr knows has one id whichever service answers with it.
        if (row.Song is { Id.Length: > 0 } same && listed.Song?.Id == same.Id) return true;
        if (listed.LibraryCopy != null && (listed.LibraryCopy == row.LibraryCopy || listed.LibraryCopy == row.Native?.Id) ||
            row.LibraryCopy != null && row.LibraryCopy == listed.Native?.Id) return true;
        // Two sources reading one service's catalogue (the Deezer extension and the built-in Deezer) name its song by the same id.
        if (listed.Song is { ExternalProvider: { Length: > 0 } provider, ExternalId: { Length: > 0 } id } &&
            row.Song is { ExternalProvider: { Length: > 0 } otherProvider, ExternalId: { Length: > 0 } otherId } &&
            ServiceCatalog.Same(provider, id, otherProvider, otherId)) return true;
        return (listed.Song ?? AsSong(listed.Native)) is { } left && (row.Song ?? AsSong(row.Native)) is { } right &&
            MusicSearchService.SameSearchRecording(left, right);
    }

    // A library copy wins: it takes the place of every service row proven to be it. Among services, the copy from the one
    // listed first in the listener's order leads, whichever came first.
    private RankedSearchRow Merge(RankedSearchRow listed, RankedSearchRow row)
    {
        Forget(listed);
        Forget(row);
        var (kept, copy) = row.Native != null || listed.Native == null && Leads(row, listed) ? (row, listed) : (listed, row);
        var place = kept.Place.CompareTo(copy.Place) <= 0 ? kept.Place : copy.Place;
        if (kept.Native != null || ReferenceEquals(kept, listed)) Join(kept, copy);
        else TakeOver(copy, kept);
        kept.Place = place;
        return kept;
    }

    private static Song? AsSong(NativeMusicItem<object>? native) => native?.Kind != MusicItemKind.Song ? null : new Song
    {
        Title = native.Name,
        Artist = native.ArtistText ?? "",
        Album = native.AlbumText ?? "",
        PreciseDuration = native.DurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
        ExplicitContentLyrics = native.ExplicitContentLyrics
    };

    // The listed row keeps its place and names every copy in alsoOn, its own first and then the others in the listener's
    // order of services (services it doesn't name in the order they answered), one entry per service. A copy from a source already listed adds nothing, so a row joined only by
    // its own service's copies has no alsoOn. Neither does a copy with an id already listed: choosing it would play the same song.
    private void Join(RankedSearchRow listed, RankedSearchRow copy)
    {
        listed.StandsForToo(copy);
        var listedAlso = listed.Item["alsoOn"] as JsonArray;
        var also = listedAlso ?? [Entry(listed)];
        foreach (var entry in copy.Item["alsoOn"] is JsonArray copies ? copies.OfType<JsonObject>().Select(part => part.DeepClone().AsObject()) : [Entry(copy)])
            if (!also.OfType<JsonObject>().Any(known => known["source"]?.GetValue<string>() == entry["source"]?.GetValue<string>() || IdOf(known) == IdOf(entry)))
                also.Add(entry);
        if (also.Count > 2)
        {
            var others = also.Skip(1).OfType<JsonObject>().OrderBy(entry => SourceRank(entry["source"]?.GetValue<string>())).ToArray();
            for (var index = also.Count - 1; index > 0; index--) also.RemoveAt(index);
            foreach (var entry in others) also.Add(entry);
        }
        if (listedAlso == null && also.Count > 1) listed.Item["alsoOn"] = also;
    }

    private int SourceRank(string? source)
    {
        if (sourceOrder == null || source == null) return int.MaxValue;
        for (var index = 0; index < sourceOrder.Count; index++)
            if (string.Equals(sourceOrder[index], source, StringComparison.OrdinalIgnoreCase)) return index;
        return int.MaxValue;
    }

    private int RowRank(RankedSearchRow row) => row.Native != null ? -1 : SourceRank(row.Item["source"]?.GetValue<string>());

    // A song already known keeps its ID, so a copy nobody has linked to it joins it wherever its source stands in the order.
    private bool Leads(RankedSearchRow copy, RankedSearchRow listed) => listed.Native == null && copy.Native == null &&
        (Known(copy) == Known(listed) ? RowRank(copy) < RowRank(listed) : Known(copy));

    private static bool Known(RankedSearchRow row) => row.Song?.CanonicalRecordingId != null;

    // The new copy takes the listed row's place, and the row it replaces becomes one of its copies.
    private void TakeOver(RankedSearchRow listed, RankedSearchRow copy)
    {
        static IEnumerable<JsonObject> Parts(RankedSearchRow row) => row.Item["alsoOn"] is JsonArray parts
            ? parts.OfType<JsonObject>().Select(part => part.DeepClone().AsObject()) : [Entry(row)];
        copy.StandsForToo(listed);
        var own = copy.Item["source"]?.GetValue<string>();
        var also = new JsonArray(Entry(copy));
        foreach (var part in Parts(copy).Skip(1).Concat(Parts(listed))
                     .Where(part => part["source"]?.GetValue<string>() != own && IdOf(part) != copy.Item["Id"]?.GetValue<string>())
                     .DistinctBy(part => part["source"]?.GetValue<string>())
                     .OrderBy(part => SourceRank(part["source"]?.GetValue<string>())).ToArray())
            also.Add(part);
        if (also.Count > 1) copy.Item["alsoOn"] = also;
    }

    private static string? IdOf(JsonObject part) => part["id"]?.GetValue<string>();

    private static JsonObject Entry(RankedSearchRow row) => new()
    {
        ["source"] = row.Item["source"]?.DeepClone(),
        ["sourceName"] = row.Item["sourceName"]?.DeepClone(),
        ["id"] = row.Item["Id"]?.DeepClone()
    };

    // Explicit and clean editions stay separate rows; once both are listed each says which it is, as artist pages do.
    private void LabelEditions()
    {
        if (!sections.TryGetValue("albums", out var albums)) return;
        foreach (var family in albums.Where(row => row.Native == null && row.Album?.IsExplicit != null)
                     .GroupBy(row => MusicAlbumReleases.FamilyKey(row.Album!), StringComparer.Ordinal))
        {
            if (!family.Any(row => row.Album!.IsExplicit == true) || !family.Any(row => row.Album!.IsExplicit == false)) continue;
            foreach (var row in family.Where(row => row.Edition == null &&
                         !EditionSuffix().IsMatch(row.Album!.Title)))
            {
                row.Edition = row.Album!.IsExplicit == true ? "Explicit" : "Clean";
                if (row.Item["Name"]?.GetValue<string>() is { } name)
                    row.Item["Name"] = name.EndsWith(" [A]", StringComparison.Ordinal)
                        ? $"{name[..^4]} ({row.Edition}) [A]" : $"{name} ({row.Edition})";
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[\(\[](?:explicit|clean)[\)\]]\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex EditionSuffix();

    private async Task EmitAsync(IReadOnlyList<string>? late, CancellationToken token, CancellationToken waiting)
    {
        var all = sections.Values.SelectMany(rows => rows).ToArray();
        if (refresh != null)
            // Past the wait limit a snapshot goes out without what the refresh would have added.
            try { await refresh(all, waiting); }
            catch (OperationCanceledException) when (waiting.IsCancellationRequested && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        LabelEditions();
        var knownDurationTitles = all.Where(row => (row.Song?.PreciseDuration?.TotalSeconds ?? row.Song?.Duration ?? row.Native?.DurationSeconds) is > 0)
            .Select(row => row.RecordingTitle).ToHashSet(StringComparer.Ordinal);
        var reading = reader.Empty ? SearchReading.Of(query, all.Where(IsSong).Select(Found).ToArray(), all.Where(IsAlbum).Select(Found).ToArray()) : reader.Read();
        var corrected = reading.Spelling;
        double DurationScore(RankedSearchRow row, double score)
        {
            if ((row.Song?.PreciseDuration?.TotalSeconds ?? row.Song?.Duration ?? row.Native?.DurationSeconds) is > 0 ||
                !knownDurationTitles.Contains(row.RecordingTitle)) return score;
            return RankedSearchRow.WithKnownDuration(score);
        }
        foreach (var row in all)
        {
            token.ThrowIfCancellationRequested();
            var score = IsSong(row) ? row.ScoreFor(query, token) : row.Fit ??= row.Score;
            if (IsSong(row) && spelled != null) score = Math.Max(score, row.ScoreFor(spelled, token));
            if (corrected != null) score = Math.Max(score, row.ScoreFor(corrected, token));
            if (IsSong(row)) score = DurationScore(row, score);
            if ((IsSong(row) || IsAlbum(row) && !reading.AlbumMeant) && reading.Artist is { } named)
            {
                var (title, artist, albumArtist) = Credits(row);
                score = SearchRelevanceRanker.ForNamedArtist(score, named, artist, albumArtist, (row.Native != null || row.LibraryCopy != null) &&
                    new[] { query, spelled, corrected }.Any(text => text != null && SearchRelevanceRanker.IsTitled(text, title, artist, albumArtist)));
            }
            row.Item["score"] = score;
        }
        foreach (var rows in sections.Values)
        {
            token.ThrowIfCancellationRequested();
            var arranged = SearchResultOrder.Arrange(rows, row => new(row.Score, row.Native != null, Votes(row)?.For(row.Key) ?? 0,
                // Which edition of an album a copy joins can depend on who answered first, so for albums only the votes count.
                IsAlbum(row) ? 1 : row.Copies.Count + 1, row.Place, IsSong(row) ? row.Key : null,
                row.Song?.PreciseDuration?.TotalSeconds ?? row.Song?.Duration ?? row.Native?.DurationSeconds, Agreed(row),
                IsSong(row) ? row.Native?.PlayCount ?? 0 : 0));
            rows.Clear();
            rows.AddRange(arranged);
        }
        var mixed = SearchResultOrder.Together(new[] { "artists", "albums", "playlists", "songs" }.Select(section => sections.GetValueOrDefault(section) ?? []),
            row => (row.Score, Agreed(row), row.Native != null, IsSong(row)));
        SearchVotes? Votes(RankedSearchRow row) => row.Section switch
        {
            "songs" => reading.Songs,
            "albums" => reading.Albums,
            "artists" => reading.Artists,
            _ => null
        };
        // An artist's name is what it is; only songs and albums come with more in their titles than anybody types.
        bool Agreed(RankedSearchRow row) => (IsSong(row) || IsAlbum(row)) && Votes(row)?.Agreed(row.Key) == true;
        string? ArtistName(RankedSearchRow row) => row.Artist?.Name ?? (row.Native?.Kind == MusicItemKind.Artist ? row.Native.Name : null);
        // In the order just made, so the pick depends on what was answered and not on who answered first.
        all = sections.Values.SelectMany(rows => rows).ToArray();
        // While services are still answering, a row that hardly fits isn't shown as the answer: what was meant may be on its way.
        var best = SearchTopResult.BestFit(all, row =>
        {
            token.ThrowIfCancellationRequested();
            return (ArtistName(row), row.Score, row.Native != null);
        }, new[] { query, spelled, corrected }.OfType<string>(), late != null ? 0 : FittingScore);
        var visible = sections.ToDictionary(pair => pair.Key, pair => pair.Value.Take(limit).ToArray());
        // The best fit by its names is only proposed. Whether it leads is for the rest of the answer to say.
        var (lead, leadAgreed) = Lead(best, visible, reading, Agreed, row => Votes(row)?.Starts(row.Key) ?? 0, token);
        // Until half of the services have answered, and they or the listener's library stand behind it, it may still be another.
        // One that was named stays until a surer one is.
        if (late == null && asked > 0 && (answered * 2 < asked || !leadAgreed && lead?.Native == null))
            lead = lastTop == null ? null : all.FirstOrDefault(row => row == lastTop || row.Copies.Contains(lastTop));
        lastTop = lead;
        if (lead != null && !visible[lead.Section].Contains(lead))
            visible[lead.Section] = visible[lead.Section].Take(limit - 1).Append(lead).ToArray();
        ++revision;
        await publish(new(revision, providers.ToArray(), lead, mixed.Take(limit).ToArray(), visible, late,
            sections.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray())), waiting);
    }

    private static (RankedSearchRow?, bool) Lead(RankedSearchRow? proposed, Dictionary<string, RankedSearchRow[]> visible, SearchReading reading,
        Func<RankedSearchRow, bool> agreed, Func<RankedSearchRow, int> starts, CancellationToken token)
    {
        SearchTopCandidate? Candidate(RankedSearchRow row) => AsCandidate(row, reading.Query) is { } made ? made with
        {
            Agreed = made.Kind == SearchTopKind.Artist ? !reading.AlbumMeant && reading.Artist != null && row.Key == reading.Artist : agreed(row),
            Starts = starts(row)
        } : null;
        SearchTopCandidate[] Listed(string section) => visible.TryGetValue(section, out var rows)
            ? rows.Select(Candidate).OfType<SearchTopCandidate>().ToArray() : [];
        token.ThrowIfCancellationRequested();
        var candidate = proposed == null ? null : Candidate(proposed);
        // A row without names of its own can't be weighed and stands as proposed.
        if (proposed != null && candidate == null) return (proposed, false);
        var found = SearchTopResult.Pick(reading.Spelling ?? reading.Query, candidate, Listed("songs"), Listed("albums"), Listed("artists"));
        return (found?.Row as RankedSearchRow, found?.Agreed == true);
    }

    private static SearchTopCandidate? AsCandidate(RankedSearchRow row, string query)
    {
        var kind = IsSong(row) ? SearchTopKind.Song : IsAlbum(row) ? SearchTopKind.Album
            : row.Artist != null || row.Native?.Kind == MusicItemKind.Artist ? SearchTopKind.Artist
            : row.Playlist != null ? SearchTopKind.Playlist : (SearchTopKind?)null;
        if (kind == null) return null;
        row.TopName ??= kind switch
        {
            SearchTopKind.Song => SongName(row, query),
            SearchTopKind.Album => new(row.Album?.Title ?? row.Native!.Name, row.Album?.Artist ?? row.Native?.ArtistText, typed: query),
            SearchTopKind.Artist => new(row.Artist?.Name ?? row.Native!.Name),
            _ => new(row.Playlist!.Name),
        };
        return new(kind.Value, row.TopName, row.Native != null, Math.Max(1, row.Sources().Count),
            row.Album?.SongCount ?? row.Native?.AlbumMetadata?.SongCount, row,
            OtherNames: kind == SearchTopKind.Song ? row.Copies.Select(copy => copy.TopName ??= SongName(copy, query)).ToArray() : null,
            Seconds: row.Song?.PreciseDuration?.TotalSeconds ?? row.Song?.Duration ?? row.Native?.DurationSeconds);
    }

    private static SearchTopName SongName(RankedSearchRow row, string query) => new(row.Song?.Title ?? row.Native!.Name,
        row.Song is { Artists.Count: > 0 } song ? string.Join(", ", song.Artists) : row.Song?.Artist ?? row.Native?.ArtistText,
        row.Song?.Album ?? row.Native?.AlbumText, query);

    private static bool IsSong(RankedSearchRow row) => row.Song != null || row.Native?.Kind == MusicItemKind.Song;

    private static bool IsAlbum(RankedSearchRow row) => row.Album != null || row.Native?.Kind == MusicItemKind.Album;

    private static SearchRelevanceRanker.FoundName Found(RankedSearchRow row)
    {
        var (title, artist, albumArtist) = Credits(row);
        return new(title, artist, albumArtist, SearchRelevanceRanker.Catalogues(row.Copies.Prepend(row)
            .Where(copy => copy.Native == null).Select(copy => copy.Item["source"]?.GetValue<string>())));
    }

    private static (string Title, string? Artist, string? AlbumArtist) Credits(RankedSearchRow row) => (
        row.Song?.Title ?? row.Album?.Title ?? row.Native!.Name,
        row.Song is { } song ? SearchRelevanceRanker.Credits(song) : row.Album?.Artist ?? row.Native?.ArtistText,
        row.Song?.AlbumArtist ?? row.Native?.AlbumArtistText);

    // Below a mistyped name ("bohemain rapsody" scores 65), above letters found inside another word.
    private const double FittingScore = 60;

    private static TimeSpan MaxDelay(TimeSpan delay) => delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
}
