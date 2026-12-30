using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using allstarr.Controllers.ClientApi;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Turns the songs of one search into tracks as the answers that list them arrive, so a snapshot rarely waits for them.
/// Songs are read a few at a time in the order they were listed, first without their match summaries, which can take a few
/// hundred milliseconds, and then in full. A full read never keeps a first read waiting.
/// </summary>
internal sealed class V2SearchSongReads(HttpContext http, ProtocolExecutionContext execution, V2TrackReader tracks,
    ListeningLibraries? libraries, bool readsSongs, ILogger? logger)
{
    // About what an app shows before the listener scrolls: a top hit and a few songs, or a screenful of the songs list.
    // Songs are read this many at a time, and a snapshot waits only for the details of the first this many it lists.
    internal const int ShownFirst = 12;

    // Above these, what the first read took and what the first snapshot waited for it go to the regular log.
    private static readonly TimeSpan SlowFirstRead = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SlowFirstWait = TimeSpan.FromMilliseconds(100);

    // A few songs read together.
    private sealed class SongRead
    {
        public List<RankedSearchRow> Songs { get; } = [];
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // The search swaps the request's own token for its deadline, so this one is kept.
    private readonly CancellationToken disconnected = http.RequestAborted;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly ConcurrentDictionary<string, V2Track?> read = new(StringComparer.Ordinal);
    // Linking service songs to library artists needs the library's artists; they are read while the services answer.
    private readonly Task artistLinks = readsSongs ? tracks.WarmArtistLinksAsync(http, execution) : Task.CompletedTask;

    private readonly Lock gate = new();
    private readonly Queue<SongRead> firstReads = new();
    private readonly Queue<SongRead> fullReads = new();
    private readonly Dictionary<string, SongRead> listed = new(StringComparer.Ordinal);
    // The last read queued, while it has not started and has room for more songs.
    private SongRead? open;
    private Task? reading;
    private int reads;

    /// <summary>The library songs the search found, read with what their tracks need, so building the tracks asks for none again.</summary>
    public ConcurrentDictionary<string, JsonElement> LibraryItems { get; } = new(StringComparer.Ordinal);

    /// <summary>The songs read so far by their id in the search; null for one that couldn't be read.</summary>
    public IReadOnlyDictionary<string, V2Track?> Tracks => read;

    /// <summary>Whether a snapshot has had its songs already.</summary>
    public bool Published { get; private set; }

    /// <summary>Queues the songs nobody listed before. Only the snapshot loop calls it.</summary>
    public void Queue(IEnumerable<RankedSearchRow> rows, CancellationToken token)
    {
        lock (gate)
        {
            var songs = rows.Where(row => !listed.ContainsKey(row.Id)).DistinctBy(row => row.Id).ToArray();
            foreach (var row in songs)
            {
                if (open is not { Songs.Count: < ShownFirst }) firstReads.Enqueue(open = new());
                open.Songs.Add(row);
                listed[row.Id] = open;
            }
            if (songs.Length > 0) reading ??= ReadAllAsync(token);
        }
    }

    public bool FullReadsPending(RankedSearchRow[] songs)
    {
        lock (gate) return songs.Any(row => !listed[row.Id].Full.Task.IsCompletedSuccessfully);
    }

    /// <summary>
    /// Waits for the full read of every song, or for the first read of those in <paramref name="shown"/>. Past the search's
    /// deadline, which ends the token, it returns with what is read by then.
    /// </summary>
    public async Task WaitAsync(RankedSearchRow[] songs, HashSet<string> shown, bool full, CancellationToken token)
    {
        Task[] waits;
        int waiting, later = 0;
        lock (gate)
        {
            var songReads = songs.Select(row => (Row: row, Read: listed[row.Id])).ToArray();
            if (full)
            {
                var unfinished = songReads.Where(song => !song.Read.Full.Task.IsCompletedSuccessfully).ToArray();
                waiting = unfinished.Length;
                waits = unfinished.Select(song => song.Read.Full.Task).Distinct().ToArray();
            }
            else
            {
                var unread = songReads.Where(song => !song.Read.First.Task.IsCompletedSuccessfully).ToArray();
                var needed = unread.Where(song => shown.Contains(song.Row.Id)).ToArray();
                (waiting, later) = (needed.Length, unread.Length - needed.Length);
                waits = needed.Select(song => song.Read.First.Task).Distinct().ToArray();
            }
        }
        if (waits.Length > 0)
        {
            var waitStarted = Stopwatch.GetTimestamp();
            try { await Task.WhenAll(waits).WaitAsync(token); }
            catch (OperationCanceledException) when (!disconnected.IsCancellationRequested)
            {
                logger?.LogInformation("Search stopped waiting for {Songs} songs' details at its deadline, {AtMs:0} ms into the search",
                    waiting, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                Published = true;
                return;
            }
            if (!Published)
                logger?.Log(Stopwatch.GetElapsedTime(waitStarted) >= SlowFirstWait ? LogLevel.Information : LogLevel.Debug,
                    "Search's first snapshot waited {WaitMs:0} ms for {Songs} songs' details, leaving {Later} for later, {AtMs:0} ms into the search",
                    Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, waiting, later,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        Published = true;
    }

    /// <summary>Waits for a read still running: it uses the request, so it ends before the request does.</summary>
    public async Task FinishAsync()
    {
        Task? last = null;
        while (true)
        {
            Task? current;
            lock (gate) current = reading;
            if (current == null || ReferenceEquals(current, last)) return;
            last = current;
            try { await current; }
            catch (Exception) { }
        }
    }

    // One read at a time, since one request's reads share state that is not safe to touch from two at once.
    private async Task ReadAllAsync(CancellationToken token)
    {
        // Never on the snapshot loop that queued the songs: database reads finish without yielding and would hold it up.
        await Task.Yield();
        try { await artistLinks; }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
        while (Next(token) is (var next, var songs, var full))
        {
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
            catch (OperationCanceledException) when (token.IsCancellationRequested) { Cancel(next, token); }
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

    // The next read, first reads before full ones; null when there is none left or the search has ended.
    private (SongRead Read, RankedSearchRow[] Songs, bool Full)? Next(CancellationToken token)
    {
        lock (gate)
        {
            if (token.IsCancellationRequested)
            {
                foreach (var left in firstReads.Concat(fullReads)) Cancel(left, token);
                firstReads.Clear();
                fullReads.Clear();
                open = null;
            }
            if (firstReads.TryDequeue(out var first))
            {
                // Songs listed from now on go to a read of their own.
                if (ReferenceEquals(open, first)) open = null;
                return (first, first.Songs.ToArray(), false);
            }
            if (fullReads.TryDequeue(out var second)) return (second, second.Songs.ToArray(), true);
            reading = null;
            return null;
        }
    }

    private static void Cancel(SongRead read, CancellationToken token)
    {
        read.First.TrySetCanceled(token);
        read.Full.TrySetCanceled(token);
    }

    // One song that can't be read is left out alone and doesn't take the search with it: a failed read is done again in
    // halves until that song is alone. When no song can be read, the search says so.
    private async Task<bool> ReadApartAsync(RankedSearchRow[] songs, bool full, CancellationToken token)
    {
        var leftOut = 0;
        Exception? failure = null;
        var matchesLeftOut = await ReadPartAsync(songs);
        if (failure != null && leftOut == songs.Length) ExceptionDispatchInfo.Throw(failure);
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
                if (!full) read[part[0].Id] = null;
                logger?.LogWarning("Search leaves out a song whose details could not be read ({ErrorType})", error.GetType().Name);
                return false;
            }
        }
    }

    // Says whether a first read left out match summaries that a full read would weigh.
    private async Task<bool> ReadAsync(RankedSearchRow[] songs, bool full, CancellationToken token)
    {
        var metadata = songs.Where(row => row.Song != null).ToDictionary(row => row.Id, row => row.Song!, StringComparer.Ordinal);
        var current = new ProtocolExecutionContext(execution.Protocol, execution.BackendInstanceId, execution.VerifiedBackendPrincipalId,
            execution.Principal, execution.CorrelationId, execution.Deadline, token, execution.Client)
        { Policy = execution.Policy };
        // The first read is timed on its own, apart from the services still answering beside it.
        using var timing = !full && Interlocked.Increment(ref reads) == 1 ? RequestTiming.Begin() : null;
        var result = await tracks.ReadWithSourcesAsync(http, current, songs.Select(row => row.Id).ToArray(), false, metadata,
            libraries == null ? null : KeepChosenAsync, LibraryItems, matchSummaries: full);
        var byId = V2SearchEndpoints.Index(result.Response.Tracks);
        foreach (var row in songs)
        {
            var track = byId.GetValueOrDefault(row.Id);
            // A song its full read misses keeps what its first read found.
            if (track != null || !full) read[row.Id] = track;
        }
        if (timing?.Snapshot("search") is { } took)
            logger?.Log(took.TotalMs >= SlowFirstRead.TotalMilliseconds ? LogLevel.Information : LogLevel.Debug,
                "Search read its first {Songs} songs in {ReadMs:0} ms, {WaitedMs:0} ms into the search ({Timing})",
                songs.Length, took.TotalMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds - took.TotalMs, took.Header);
        return !full && result.Response.MatchesLeftOut;
    }

    // A service song reads as the listener's own copy only when that copy is in a library they chose.
    private async Task<IReadOnlyList<string>> KeepChosenAsync(IReadOnlyList<string> copies, CancellationToken token)
    {
        try { return await libraries!.KeepChosenAsync(execution, copies, token); }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return []; }
    }
}
