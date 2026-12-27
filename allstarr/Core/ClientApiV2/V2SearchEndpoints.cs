using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using allstarr.Controllers.ClientApi;
using allstarr.Core.ClientApi;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Local;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Core.ClientApiV2;

/// <summary>Listener-scoped search reads using the shared ranked stream and stored lyrics index.</summary>
public sealed class V2SearchEndpoints(V2SearchStream stream, V2TrackReader tracks, LyricsSearchReader lyrics,
    ILogger<V2SearchEndpoints>? logger = null, ListeningLibraries? libraries = null)
{
    private static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal) { "songs", "albums", "artists", "playlists" };

    // Turning a snapshot's songs into tracks is what this stream adds to the ranked one; a slow first one is worth a line.
    private static readonly TimeSpan SlowFirstRead = TimeSpan.FromMilliseconds(250);
    // What the first snapshot still waits for once the reads started early; anything above this is worth a line.
    private static readonly TimeSpan SlowFirstWait = TimeSpan.FromMilliseconds(100);
    // About what an app shows before the listener scrolls: a top hit and a few songs, or a screenful of the songs list.
    // Songs are read this many at a time, and a snapshot waits only for the details of the first this many it lists.
    private const int ShownFirst = 12;

    public async Task<IActionResult> StreamAsync(HttpContext http, ProtocolExecutionContext execution, string? q, int limit, string? types,
        string? sources = null)
    {
        var query = q?.Trim() ?? "";
        if (query.Length is < 1 or > 200 || limit is < 1 or > 200 ||
            !V2Query.TryNames(types, Types, out var selected) || (types != null || http.Request.Query.ContainsKey("types")) && selected.Count == 0 ||
            new[] { "q", "limit", "types", "sources" }.Any(key => http.Request.Query[key].Count > 1)) return new BadRequestResult();
        HashSet<string>? named = null;
        if ((sources != null || http.Request.Query.ContainsKey("sources")) && !V2Query.TrySources(sources, out named)) return new BadRequestResult();
        if (types == null) selected = new(Types, StringComparer.Ordinal);
        var requested = selected.Select(type => type switch { "songs" => "Audio", "albums" => "MusicAlbum", "artists" => "MusicArtist", _ => "Playlist" })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Snapshots are written until the listener leaves; the stream swaps the request's own token for its search deadline.
        var disconnected = http.RequestAborted;
        var read = new ConcurrentDictionary<string, V2Track?>(StringComparer.Ordinal);
        // The library songs the search found, read with what their tracks need, so building the tracks asks for none again.
        var libraryItems = new ConcurrentDictionary<string, JsonElement>(StringComparer.Ordinal);
        var started = Stopwatch.GetTimestamp();
        var reads = 0;
        var published = false;
        // A service song reads as the listener's own copy only when that copy is in a library they chose.
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>>? keepCopies = libraries == null ? null :
            async (copies, token) =>
            {
                try { return await libraries.KeepChosenAsync(execution, copies, token); }
                catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return []; }
            };
        // Songs are read as the answers that list them arrive, not when a snapshot is due, so a snapshot rarely waits for
        // them. Each read takes a few songs in the order they were listed, best ranked first, so the songs an app shows first
        // are not held back by the details of the ones further down. Only the snapshot loop queues songs.
        // A song is read twice when it has a match to weigh. Its first read leaves out the match summaries, which weigh it
        // against the library as it is now and can take a few hundred milliseconds when the library's match index is due to
        // be rebuilt; its second read is the full one. Snapshots list a song once it has had its first read, the last
        // snapshot waits for every second read, and a second read never keeps a first read waiting. The reads take turns,
        // since one request's reads share state that is not safe to touch from two at once.
        var gate = new object();
        var firstReads = new Queue<SongRead>();
        var fullReads = new Queue<SongRead>();
        var listed = new Dictionary<string, SongRead>(StringComparer.Ordinal);
        // The last read queued, while it has not started and has room for more songs.
        SongRead? open = null;
        Task? reading = null;
        // Linking service songs to library artists needs the library's artists; they are read while the services answer.
        var warm = requested.Contains("Audio") ? tracks.WarmArtistLinksAsync(http, execution) : Task.CompletedTask;
        void Queue(IEnumerable<RankedSearchRow> rows, CancellationToken token)
        {
            lock (gate)
            {
                var songs = rows.Where(row => !listed.ContainsKey(Id(row))).DistinctBy(Id).ToArray();
                foreach (var row in songs)
                {
                    if (open is not { Songs.Count: < ShownFirst }) firstReads.Enqueue(open = new());
                    open.Songs.Add(row);
                    listed[Id(row)] = open;
                }
                if (songs.Length > 0) reading ??= ReadAllAsync(token);
            }
        }
        async Task ReadAllAsync(CancellationToken token)
        {
            // Never on the snapshot loop that queued the songs: database reads finish without yielding, and the loop would
            // wait for them before its next snapshot.
            await Task.Yield();
            try { await warm; }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
            while (true)
            {
                SongRead next;
                bool full;
                RankedSearchRow[] songs;
                lock (gate)
                {
                    if (token.IsCancellationRequested)
                    {
                        foreach (var left in firstReads.Concat(fullReads))
                        {
                            left.First.TrySetCanceled(token);
                            left.Full.TrySetCanceled(token);
                        }
                        firstReads.Clear();
                        fullReads.Clear();
                        open = null;
                        reading = null;
                        return;
                    }
                    if (firstReads.TryDequeue(out var first))
                    {
                        (next, full) = (first, false);
                        // Songs listed from now on go to a read of their own.
                        if (ReferenceEquals(open, first)) open = null;
                    }
                    else if (fullReads.TryDequeue(out var second)) (next, full) = (second, true);
                    else
                    {
                        reading = null;
                        return;
                    }
                    songs = next.Songs.ToArray();
                }
                try
                {
                    var matchesLeftOut = await ReadApartAsync(songs, full, token);
                    if (full) next.Full.TrySetResult();
                    else
                    {
                        next.First.TrySetResult();
                        // Songs the first read found nothing to weigh for are read in full already.
                        if (matchesLeftOut) lock (gate) fullReads.Enqueue(next);
                        else next.Full.TrySetResult();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    next.First.TrySetCanceled(token);
                    next.Full.TrySetCanceled(token);
                }
                // A failed first read is reported by the snapshot that needs its songs; a failed full read leaves its songs
                // as their first read found them.
                catch (Exception error) when (!full)
                {
                    next.First.TrySetException(error);
                    next.Full.TrySetException(error);
                }
                catch (Exception) { next.Full.TrySetResult(); }
            }
        }
        // One song that can't be read is left out alone and doesn't take the search with it: a failed read is done again in
        // halves until that song is alone. When no song can be read, the search says so.
        async Task<bool> ReadApartAsync(RankedSearchRow[] songs, bool full, CancellationToken token)
        {
            var leftOut = 0;
            Exception? failure = null;
            var matchesLeftOut = await ReadPartAsync(songs);
            if (failure != null && leftOut == songs.Length) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return matchesLeftOut;

            async Task<bool> ReadPartAsync(RankedSearchRow[] part)
            {
                try { return await ReadAsync(part, full, token); }
                catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    if (part.Length > 1)
                    {
                        var first = await ReadPartAsync(part[..(part.Length / 2)]);
                        return await ReadPartAsync(part[(part.Length / 2)..]) || first;
                    }
                    failure ??= error;
                    leftOut++;
                    if (!full) read[Id(part[0])] = null;
                    logger?.LogWarning("Search leaves out a song whose details could not be read ({ErrorType})", error.GetType().Name);
                    return false;
                }
            }
        }
        // Says whether a first read left out match summaries that a full read would weigh.
        async Task<bool> ReadAsync(RankedSearchRow[] songs, bool full, CancellationToken token)
        {
            var metadata = songs.Where(row => row.Song != null).ToDictionary(Id, row => row.Song!, StringComparer.Ordinal);
            var current = new ProtocolExecutionContext(execution.Protocol, execution.BackendInstanceId, execution.VerifiedBackendPrincipalId,
                execution.Principal, execution.CorrelationId, execution.Deadline, token, execution.Client)
            { Policy = execution.Policy };
            // The first read is timed on its own, apart from the services still answering beside it.
            using var timing = !full && Interlocked.Increment(ref reads) == 1 ? RequestTiming.Begin() : null;
            var result = await tracks.ReadWithSourcesAsync(http, current, songs.Select(Id).ToArray(), false, metadata, keepCopies, libraryItems,
                matchSummaries: full);
            var byId = Index(result.Response.Tracks);
            foreach (var row in songs)
            {
                var track = byId.GetValueOrDefault(Id(row));
                // A song its full read misses keeps what its first read found.
                if (track != null || !full) read[Id(row)] = track;
            }
            if (timing?.Snapshot("search") is { } took)
                logger?.Log(took.TotalMs >= SlowFirstRead.TotalMilliseconds ? LogLevel.Information : LogLevel.Debug,
                    "Search read its first {Songs} songs in {ReadMs:0} ms, {WaitedMs:0} ms into the search ({Timing})",
                    songs.Length, took.TotalMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds - took.TotalMs, took.Header);
            return !full && result.Response.MatchesLeftOut;
        }
        bool FullReadsPending(RankedSearchRow[] songs)
        {
            lock (gate) return songs.Any(row => !listed[Id(row)].Full.Task.IsCompletedSuccessfully);
        }
        async Task WaitAsync(RankedSearchRow[] songs, HashSet<string> shown, bool full, CancellationToken token)
        {
            Task[] waits;
            int waiting, later = 0;
            lock (gate)
            {
                var songReads = songs.Select(row => (Row: row, Read: listed[Id(row)])).ToArray();
                if (full)
                {
                    var unfinished = songReads.Where(song => !song.Read.Full.Task.IsCompletedSuccessfully).ToArray();
                    waiting = unfinished.Length;
                    waits = unfinished.Select(song => song.Read.Full.Task).Distinct().ToArray();
                }
                else
                {
                    var unread = songReads.Where(song => !song.Read.First.Task.IsCompletedSuccessfully).ToArray();
                    var needed = unread.Where(song => shown.Contains(Id(song.Row))).ToArray();
                    (waiting, later) = (needed.Length, unread.Length - needed.Length);
                    waits = needed.Select(song => song.Read.First.Task).Distinct().ToArray();
                }
            }
            if (waits.Length > 0)
            {
                var waitStarted = Stopwatch.GetTimestamp();
                try { await Task.WhenAll(waits).WaitAsync(token); }
                // Past the search's deadline a snapshot lists what is read by then: a song without its full read keeps what
                // its first read gave, and one without a first read waits for no one.
                catch (OperationCanceledException) when (!disconnected.IsCancellationRequested)
                {
                    logger?.LogInformation("Search stopped waiting for {Songs} songs' details at its deadline, {AtMs:0} ms into the search",
                        waiting, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    published = true;
                    return;
                }
                if (!published)
                    logger?.Log(Stopwatch.GetElapsedTime(waitStarted) >= SlowFirstWait ? LogLevel.Information : LogLevel.Debug,
                        "Search's first snapshot waited {WaitMs:0} ms for {Songs} songs' details, leaving {Later} for later, {AtMs:0} ms into the search",
                        Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, waiting, later,
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            published = true;
        }
        async Task WriteAsync(RankedSearchBatch batch, RankedSearchRow[] rows, int revision, IReadOnlyList<string>? late)
        {
            var hits = rows.Select(row => Project(row, read.GetValueOrDefault(Id(row)))).Where(hit => hit.HasValue)
                .Select(hit => hit!.Value).ToDictionary(hit => hit.Key, hit => hit.Value);
            V2SearchHit[] Hits(IEnumerable<RankedSearchRow> values) => OneHitPerTrack(values
                .Select(row => (Source: Id(row), Hit: hits.GetValueOrDefault(Id(row)))).Where(pair => pair.Hit != null)
                .Select(pair => (pair.Source, pair.Hit!)));
            var items = Hits(batch.Items);
            var sections = batch.Sections.ToDictionary(pair => pair.Key, pair => Hits(pair.Value));
            var first = batch.Top == null ? null : hits.GetValueOrDefault(Id(batch.Top));
            // The top hit carries the same alsoOn as its row in the lists.
            var top = first == null ? null : sections.Values.SelectMany(values => values).Concat(items)
                .FirstOrDefault(hit => hit.Kind == first.Kind && hit.Id == first.Id) ?? first;
            var (matches, sourceNames) = Matches(batch.Ranked, read);
            await V2SearchStream.WriteResponseAsync(http, new V2SearchSnapshot(revision, late != null, batch.Providers, matches, sourceNames,
                top, items, sections, late), disconnected);
        }
        try
        {
            return await Run();
        }
        finally
        {
            // A read started for songs no snapshot needed may still run; it uses this request, so it ends first.
            Task? last = null;
            while (true)
            {
                Task? current;
                lock (gate) current = reading;
                if (current == null || ReferenceEquals(current, last)) break;
                last = current;
                try { await current; }
                catch (Exception) { }
            }
        }

        Task<IActionResult> Run() => stream.StreamAsync(http, execution, query, limit, requested, async (batch, token) =>
        {
            var rows = batch.Sections.Values.SelectMany(rows => rows).Concat(batch.Items)
                .Concat(batch.Top == null ? [] : new[] { batch.Top }).DistinctBy(row => Id(row)).ToArray();
            var songs = rows.Where(row => row.Section == "songs").ToArray();
            Queue(songs, token);
            // A snapshot waits for the first read of the songs an app shows first. A song further down is left out until it
            // has had its first read, and the last snapshot waits for every song it lists to be read in full. Waits end at the
            // search's deadline (the token's end); the snapshot is still written then, with what has been read.
            var shown = (batch.Sections.GetValueOrDefault("songs") ?? []).Take(ShownFirst).Concat(batch.Items.Take(ShownFirst))
                .Concat(batch.Top == null ? [] : new[] { batch.Top }).Select(Id).ToHashSet(StringComparer.Ordinal);
            var revision = batch.Revision;
            // When every service answered before anything was shown, as a repeated search's often do, the last snapshot is
            // also the first. It is then sent twice: once after the first reads, as any first snapshot, and once more when
            // the full reads are done.
            if (batch.Late != null && !published && FullReadsPending(songs))
            {
                await WaitAsync(songs, shown, full: false, token);
                await WriteAsync(batch, rows, revision++, null);
            }
            await WaitAsync(songs, shown, full: batch.Late != null, token);
            await WriteAsync(batch, rows, revision, batch.Late);
        }, Queue, libraryItems, named);
    }

    public async Task<V2Result> LyricsAsync(HttpContext http, ProtocolExecutionContext execution, string? q, int limit)
    {
        var query = q?.Trim() ?? "";
        if (query.Length is < 2 or > 200 || limit is < 1 or > 50 ||
            new[] { "q", "limit" }.Any(key => http.Request.Query[key].Count > 1)) return new(400, null);
        // The read that checks library hits are visible also brings what their tracks need, so they are not read twice more.
        var library = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var result = await lyrics.ReadAsync(http, execution, query, limit, V2TrackReader.LibraryFields, library);
        var found = (await tracks.ReadWithSourcesAsync(http, execution, result.Results.Select(hit => hit.ItemId).ToArray(), false,
            libraryItems: library)).Response;
        var byId = Index(found.Tracks);
        // A service song whose lyrics were found before anyone played it has no stored details yet; its hit names it.
        var named = result.Results.Where(hit => hit.IsExternal && !byId.ContainsKey(hit.ItemId))
            .Select(hit => (Hit: hit, Parsed: LocalLibraryService.ParseExternalResource(hit.ItemId)))
            .Where(item => item.Parsed is { isExternal: true, type: "song", provider: not null, externalId: not null })
            .DistinctBy(item => item.Hit.ItemId)
            .ToDictionary(item => item.Hit.ItemId, item => new Song
            {
                Id = item.Hit.ItemId,
                Title = item.Hit.Title,
                Artist = item.Hit.Artist,
                Artists = [item.Hit.Artist],
                Album = item.Hit.Album ?? "",
                AlbumId = item.Hit.AlbumId,
                ExternalProvider = item.Parsed.provider,
                ExternalId = item.Parsed.externalId
            }, StringComparer.Ordinal);
        if (named.Count > 0)
            foreach (var pair in Index((await tracks.ReadWithSourcesAsync(http, execution, named.Keys.ToArray(), false, named)).Response.Tracks))
                byId.TryAdd(pair.Key, pair.Value);
        var hits = result.Results.Where(hit => byId.ContainsKey(hit.ItemId)).Select(hit =>
            new V2LyricsSearchHit(byId[hit.ItemId], hit.Line, hit.Highlights, hit.Score, hit.Source)).ToArray();
        return new(200, new V2LyricsSearchResponse(hits, result.Truncated));
    }

    private static Dictionary<string, V2Track> Index(IReadOnlyList<V2Track> values) => values
        .SelectMany(track => track.Aliases.Prepend(track.Id).Select(id => (Id: id, Track: track)))
        .GroupBy(item => item.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Track, StringComparer.Ordinal);

    private static string Id(RankedSearchRow row) => row.Item["Id"]!.GetValue<string>();

    // Hits per service and section before the cut. Songs already read count as the lists show them: one per track id, and
    // none for a song that couldn't be read. Songs below the cut are not read, so each counts as ranked.
    private static (IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Matches, IReadOnlyDictionary<string, string> Names) Matches(
        IReadOnlyDictionary<string, RankedSearchRow[]> ranked, IReadOnlyDictionary<string, V2Track?> read)
    {
        var matches = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (section, rows) in ranked)
        {
            var counted = new HashSet<(string Source, string Hit)>();
            foreach (var row in rows)
            {
                var source = Id(row);
                var hit = section == "songs" && !read.ContainsKey(source) ? source : HitId(section, source, read.GetValueOrDefault(source));
                if (hit == null) continue;
                foreach (var (id, name) in row.Sources())
                {
                    if (!counted.Add((id, hit))) continue;
                    names.TryAdd(id, name);
                    if (!matches.TryGetValue(id, out var sections)) matches[id] = sections = new Dictionary<string, int>(StringComparer.Ordinal);
                    var counts = (Dictionary<string, int>)sections;
                    counts[section] = counts.GetValueOrDefault(section) + 1;
                }
            }
        }
        return (matches, names);
    }

    // A few songs a search reads together: first without their match summaries, then in full.
    private sealed class SongRead
    {
        public List<RankedSearchRow> Songs { get; } = [];
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Song rows the track read finds to be one recording share a track id, so they are one hit: the first keeps its place
    // and lists the others' sources in alsoOn.
    private static V2SearchHit[] OneHitPerTrack(IEnumerable<(string Source, V2SearchHit Hit)> values)
    {
        var result = new List<(string Source, V2SearchHit Hit)>();
        foreach (var (source, hit) in values)
        {
            var index = hit.Kind == "track" ? result.FindIndex(known => known.Hit.Kind == "track" && known.Hit.Id == hit.Id) : -1;
            if (index < 0)
            {
                result.Add((source, hit));
                continue;
            }
            var known = result[index];
            var also = (known.Hit.AlsoOn ?? Own(known.Hit, known.Source)).ToList();
            foreach (var entry in hit.AlsoOn ?? Own(hit, source))
                if (also.All(item => item.Source != entry.Source)) also.Add(entry);
            result[index] = (known.Source, known.Hit with { AlsoOn = also });
        }
        return result.Select(item => item.Hit).ToArray();
    }

    private static IReadOnlyList<V2SearchSource> Own(V2SearchHit hit, string source) =>
        V2Ids.IsValidSource(source, V2IdKind.Track) ? [new(hit.Source, hit.SourceName, V2Ids.TrackSource(source))] : [];

    // A service album often comes without an artist id, so its media-server item has no AlbumArtists entry; the album's
    // own credits still name the artist, with an id when the service gave one.
    private static IReadOnlyList<V2Ref> AlbumArtists(JsonElement item, Album? album)
    {
        var credits = V2TrackReader.Refs(item, "AlbumArtists");
        if (album == null) return credits;
        // The media-server item marks service names for other apps; here the album says itself that it is external.
        if (credits.Count > 0) return credits.Select(credit => credit with { Name = ExternalTrackPresentation.Unmarked(credit.Name) }).ToArray();
        if (!string.IsNullOrWhiteSpace(album.Artist)) return [new V2Ref(V2Ids.ArtistRef(album.ArtistId), album.Artist.Trim())];
        return album.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist.Name))
            .Select(artist => new V2Ref(V2Ids.ArtistRef(artist.Id), artist.Name.Trim())).ToArray();
    }

    // Null for a row that can't be a hit: a song without its track, or an id this API has no form for.
    private static string? HitId(string section, string source, V2Track? track) => section switch
    {
        "songs" => track?.Id,
        "albums" => V2Ids.IsValidSource(source, V2IdKind.Album) ? V2Ids.Album(source) : null,
        "artists" => V2Ids.ArtistRef(source),
        _ => V2Ids.IsValidSource(source, V2IdKind.Playlist) ? V2Ids.Playlist(source) : null
    };

    private static KeyValuePair<string, V2SearchHit>? Project(RankedSearchRow row, V2Track? track)
    {
        var item = JsonSerializer.SerializeToElement(row.Item);
        var source = Id(row);
        var name = row.Artist?.Name ?? row.Album?.Title ?? row.Playlist?.Name ?? row.Native?.Name ?? Text(item, "Name") ?? "";
        var external = row.Native == null;
        var artwork = V2ArtworkUrls.For(source, item.TryGetProperty("ImageTags", out var tags) ? Text(tags, "Primary") : null);
        var kind = row.Section switch { "songs" => "track", "albums" => "album", "artists" => "artist", _ => "playlist" };
        var id = HitId(row.Section, source, track);
        if (id == null) return null;
        var hit = new V2SearchHit(id, kind, row.Score, Text(item, "source") ?? "", Text(item, "sourceName") ?? "");
        IReadOnlyList<V2SearchSource>? Copies(V2IdKind copyKind, Func<string, string> v2) => Entries(item, "alsoOn")
            .Where(entry => Text(entry, "id") is { } value && V2Ids.IsValidSource(value, copyKind))
            .Select(entry => new V2SearchSource(Text(entry, "source") ?? "", Text(entry, "sourceName") ?? "", v2(Text(entry, "id")!)))
            .ToArray() is { Length: > 0 } listed ? listed : null;
        hit = kind switch
        {
            "track" => hit with { Track = track, AlsoOn = Copies(V2IdKind.Track, V2Ids.TrackSource) },
            "album" => hit with
            {
                Album = new(id, row.Edition == null ? name : $"{name} ({row.Edition})", AlbumArtists(item, row.Album),
                    V2TrackReader.Int(item, "ProductionYear"), external, artwork)
                { Explicit = row.Album?.IsExplicit, SongCount = SongCount(item, row.Album) },
                AlsoOn = Copies(V2IdKind.Album, V2Ids.Album)
            },
            "artist" => hit with
            {
                Artist = new(id, name, external, artwork, Entries(item, "alsoOn")
                .Where(entry => Text(entry, "id") is { } value && V2Ids.IsValidSource(value, V2IdKind.Artist))
                .Select(entry => new V2SearchSource(Text(entry, "source") ?? "", Text(entry, "sourceName") ?? "", V2Ids.Artist(Text(entry, "id")!))).ToArray(),
                Entries(item, "namesakes").Where(entry => Text(entry, "id") is { } value && V2Ids.IsValidSource(value, V2IdKind.Artist))
                    .Select(entry => new V2Ref(V2Ids.Artist(Text(entry, "id")!), Text(entry, "name") ?? "")).ToArray())
            },
            _ => hit with
            {
                Playlist = new(id, name, row.Playlist?.CuratorName ?? Text(item, "AlbumArtist"),
                row.Playlist?.TrackCount ?? V2TrackReader.Int(item, "ChildCount"), external, artwork)
            }
        };
        return new(source, hit);
    }

    private static string? Text(JsonElement item, string name) => V2TrackReader.String(item, name);
    private static IEnumerable<JsonElement> Entries(JsonElement item, string name) =>
        item.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray() : [];

    // The media server's count of the songs it holds for a library album; a service album's own track count.
    private static int? SongCount(JsonElement item, Album? album)
    {
        if (V2TrackReader.Int(item, "ChildCount") is > 0 and var held) return held;
        if (album?.SongCount is > 0) return album.SongCount;
        return album?.Songs.Count is > 0 and var listed ? listed : null;
    }
}
