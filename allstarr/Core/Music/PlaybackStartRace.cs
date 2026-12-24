namespace allstarr.Core.Music;

/// <summary>
/// Starts a play's sources in order and takes the first that is ready. One source starts first; while it has not
/// answered, the next starts once its hedge delay has passed, up to a few at once. A source that fails frees its place
/// and the next starts at once. A source slower than its own limit also gives up its place, but keeps starting: on a
/// slow line it may still be the one that answers. The first ready answer wins: every other start is abandoned,
/// canceled and its answer discarded when it arrives. Only the caller's cancellation ends the race early.
/// </summary>
internal sealed class PlaybackStartRace<T>(TimeProvider clock, int maximumInFlight, int maximumStarts,
    Func<T, bool> isReady, Action<T> discard, Func<int, TimeSpan>? refillAfter = null, object? gate = null) where T : class
{
    // A caller that adds sources under a lock of its own gives that lock: the race asks it questions while it holds
    // this one, and two locks taken in opposite orders would stop the play for good.
    private readonly object sync = gate ?? new();
    private readonly List<Entry> entries = [];
    private readonly List<Running> running = [];
    private readonly long started = clock.GetTimestamp();
    private int next;
    // Sources that started before their turn, which the ones still waiting then pass over.
    private readonly HashSet<int> startedAhead = [];
    private int starts;
    private TimeSpan? lastStart;
    private TimeSpan latest;
    private int latestIndex;
    private bool anyFailed;
    private bool refilled;
    private int[] abandoned = [];
    private int[] overdue = [];
    private readonly Dictionary<int, TimeSpan> ran = [];
    // Sources held back a little longer for one that may still answer, which is -1 when there is none.
    private readonly HashSet<int> heldBack = [];
    private int heldFor = -1;
    private TimeSpan heldUntil;
    // Wakes the race when a source joins it, since the search that found it may go on.
    private TaskCompletionSource joined = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Entry(Func<CancellationToken, CancellationToken, Task<T>> Start, TimeSpan Hedge, TimeSpan NotBefore,
        TimeSpan? Limit, bool Ahead);

    private sealed class Running(int index, Task<T> task, CancellationTokenSource cancellation, CancellationTokenSource abandonment,
        TimeSpan startedAt, TimeSpan? overdueAt)
    {
        public int Index { get; } = index;
        public Task<T> Task { get; } = task;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public CancellationTokenSource Abandonment { get; } = abandonment;
        public TimeSpan StartedAt { get; } = startedAt;
        public TimeSpan? OverdueAt { get; } = overdueAt;
        public bool Overdue { get; set; }
    }

    /// <summary>Sources known so far.</summary>
    public int Count { get { lock (sync) return entries.Count; } }

    /// <summary>The sources still starting, by the order they were added, including those past their limit.</summary>
    public IReadOnlyList<int> InFlight { get { lock (sync) return running.Select(item => item.Index).ToArray(); } }

    /// <summary>The sources still starting when the race ended, which were then abandoned or canceled.</summary>
    public IReadOnlyList<int> Abandoned { get { lock (sync) return abandoned; } }

    /// <summary>The abandoned sources that were past their own limit by then.</summary>
    public IReadOnlyList<int> Overdue { get { lock (sync) return overdue; } }

    /// <summary>How long an abandoned source had been starting when the race ended.</summary>
    public TimeSpan RanFor(int index) { lock (sync) return ran.GetValueOrDefault(index); }

    /// <summary>Time since the race began.</summary>
    public TimeSpan Elapsed => clock.GetElapsedTime(started);

    /// <summary>Whether another source may still start.</summary>
    public bool HasRoom { get { lock (sync) return starts < maximumStarts; } }

    /// <summary>
    /// Adds a source. While another is still starting it waits <paramref name="hedge"/> after the latest start, and
    /// never starts before <paramref name="notBefore"/> from the beginning of the race; alone it starts at once. Once
    /// it has been starting for <paramref name="limit"/> it no longer holds a place or keeps another waiting.
    /// With <paramref name="ahead"/> only <paramref name="notBefore"/> holds it back: it starts before sources still
    /// waiting for their turn, and beside as many as are starting.
    /// </summary>
    public void Add(Func<CancellationToken, CancellationToken, Task<T>> start, TimeSpan hedge, TimeSpan notBefore = default,
        TimeSpan? limit = null, bool ahead = false)
    {
        lock (sync)
        {
            entries.Add(new(start, hedge < TimeSpan.Zero ? TimeSpan.Zero : hedge, notBefore, limit, ahead));
            joined.TrySetResult();
        }
    }

    /// <summary>
    /// Keeps those of the sources given by <paramref name="which"/> that still wait for their moment from starting before
    /// <paramref name="until"/> from the beginning of the race, unless the source at <paramref name="index"/> fails first.
    /// </summary>
    public void HoldBackFor(int index, TimeSpan until, Func<int, bool> which)
    {
        lock (sync)
        {
            if (heldFor >= 0 && until <= heldUntil) return;
            (heldFor, heldUntil) = (index, until);
            heldBack.Clear();
            for (var waiting = next; waiting < entries.Count; waiting++)
                if (waiting != index && !startedAhead.Contains(waiting) && entries[waiting].NotBefore > Elapsed && which(waiting))
                    heldBack.Add(waiting);
        }
    }

    /// <summary>
    /// Runs until a source is ready, returning it and its index, or (null, -1) when every source failed. Each
    /// failed answer is passed to <paramref name="failed"/> and then discarded. A start that throws is passed to
    /// <paramref name="faulted"/>, which says whether the race goes on. <paramref name="pending"/> is outside work
    /// that may add sources when it ends; <paramref name="refill"/> is asked for more, until it finds none, when every source has
    /// failed or is past its limit, or when one has failed, none is left to start and the last to start has been at it
    /// for what <c>refillAfter</c> gives that source: the ones still starting may be hanging.
    /// </summary>
    public async Task<(T? Winner, int Index)> RunAsync(Action<int, T>? failed, Func<int, Exception, bool> faulted,
        Func<Task<bool>>? refill, Func<bool, Task?>? pending, CancellationToken cancellationToken)
    {
        refilled = refill == null;
        Task<bool>? refilling = null;
        Running? winner = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task another;
                lock (sync)
                {
                    if (joined.Task.IsCompleted) joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    another = joined.Task;
                }
                StartDue(cancellationToken);
                Running[] current;
                bool lookForMore;
                lock (sync)
                {
                    current = running.ToArray();
                    lookForMore = !refilled && (running.Count == 0 ||
                        next >= entries.Count && running.All(item => item.Overdue) || RefillDue() <= Elapsed);
                }
                // Outside work is waited for while sources still start; with nothing left to start, only once it is
                // under way (a lookup still waiting for its moment is not worth waiting for).
                var outside = pending?.Invoke(current.Length == 0);
                if (outside?.IsCompleted == true) outside = null;
                if (lookForMore && outside == null)
                {
                    refilled = true;
                    refilling = refill!();
                }
                if (refilling is { IsCompleted: true } answered)
                {
                    refilling = null;
                    var more = false;
                    // The search for others failing must not end a play whose slow sources may still answer.
                    try { more = await answered.ConfigureAwait(false); }
                    catch (Exception) when (current.Length > 0) { }
                    // A search may add one source at a time; the starts allowed per play limit how often it is asked.
                    if (more)
                    {
                        refilled = false;
                        continue;
                    }
                }
                if (current.Length == 0 && outside == null && refilling == null)
                {
                    // A search that ended just now may have left a source to start.
                    if (another.IsCompleted) continue;
                    return (null, -1);
                }
                var waits = current.Select(item => (Task)item.Task).ToList();
                if (outside != null) waits.Add(outside);
                if (refilling != null) waits.Add(refilling);
                waits.Add(another);
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (NextDue(outside == null) is { } due) waits.Add(Task.Delay(due, clock, timer.Token));
                try { await Task.WhenAny(waits).WaitAsync(cancellationToken).ConfigureAwait(false); }
                finally { timer.Cancel(); }
                foreach (var done in current.Where(item => item.Task.IsCompleted))
                {
                    lock (sync) running.Remove(done);
                    T result;
                    try { result = await done.Task.ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        Release(done);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!faulted(done.Index, error)) throw;
                        Freed(done.Index);
                        continue;
                    }
                    if (isReady(result))
                    {
                        winner = done;
                        return (result, done.Index);
                    }
                    Release(done);
                    try { failed?.Invoke(done.Index, result); }
                    finally { discard(result); }
                    Freed(done.Index);
                }
            }
        }
        finally
        {
            Running[] losers;
            lock (sync)
            {
                losers = running.ToArray();
                running.Clear();
                abandoned = losers.Select(item => item.Index).ToArray();
                overdue = losers.Where(item => item.Overdue).Select(item => item.Index).ToArray();
                foreach (var loser in losers) ran[loser.Index] = Elapsed - loser.StartedAt;
            }
            foreach (var loser in losers)
            {
                // A start that lost to another is abandoned; one stopped by the request itself is only canceled.
                if (!cancellationToken.IsCancellationRequested) loser.Abandonment.Cancel();
                loser.Cancellation.Cancel();
                DiscardWhenComplete(loser);
            }
            if (winner != null) Release(winner);
            _ = refilling?.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // A failure frees its place: the next source starts without waiting out a hedge delay.
    private void Freed(int index)
    {
        lock (sync)
        {
            lastStart = null;
            anyFailed = true;
            if (index != heldFor) return;
            heldFor = -1;
            heldBack.Clear();
        }
    }

    // When more sources are looked for although one is still starting; null while nothing calls for it.
    private TimeSpan? RefillDue() => !refilled && anyFailed && refillAfter is { } wait && next >= entries.Count &&
        starts < maximumStarts && running.Count(item => !item.Overdue) < maximumInFlight ? latest + wait(latestIndex) : null;

    private void StartDue(CancellationToken cancellationToken)
    {
        while (true)
        {
            Entry entry;
            int index;
            TimeSpan startedAt;
            lock (sync)
            {
                foreach (var late in running.Where(item => !item.Overdue && item.OverdueAt <= Elapsed))
                {
                    late.Overdue = true;
                    lastStart = null;
                }
                if (starts >= maximumStarts) return;
                index = Ahead(Elapsed);
                if (index < 0)
                {
                    var held = running.Count(item => !item.Overdue);
                    if (next >= entries.Count || held >= maximumInFlight || StartsAt(next, held) > Elapsed) return;
                    index = next;
                }
                startedAhead.Add(index);
                while (startedAhead.Remove(next)) next++;
                entry = entries[index];
                starts++;
                lastStart = latest = startedAt = Elapsed;
                latestIndex = index;
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var abandonment = new CancellationTokenSource();
            Task<T> task;
            try { task = entry.Start(cancellation.Token, abandonment.Token); }
            catch (Exception error) { task = Task.FromException<T>(error); }
            lock (sync) running.Add(new(index, task, cancellation, abandonment, startedAt, startedAt + entry.Limit));
        }
    }

    // The first source that may start ahead of its turn by now, or -1.
    private int Ahead(TimeSpan now)
    {
        for (var index = next; index < entries.Count; index++)
            if (entries[index].Ahead && NotBefore(index) <= now && !startedAhead.Contains(index)) return index;
        return -1;
    }

    // With no place held the next source starts at once, but not ahead of its own moment while an overdue one is still
    // starting: a lower-quality copy goes on waiting for a slow better one.
    private TimeSpan StartsAt(int index, int held) => held > 0 ? Due(index) : running.Count > 0 ? NotBefore(index) : TimeSpan.Zero;

    private TimeSpan Due(int index)
    {
        var due = lastStart is { } last ? last + entries[index].Hedge : TimeSpan.Zero;
        var earliest = NotBefore(index);
        return due > earliest ? due : earliest;
    }

    private TimeSpan NotBefore(int index) =>
        heldBack.Contains(index) && heldUntil > entries[index].NotBefore ? heldUntil : entries[index].NotBefore;

    private TimeSpan? NextDue(bool mayRefill)
    {
        lock (sync)
        {
            var due = running.Where(item => !item.Overdue).Min(item => item.OverdueAt);
            var held = running.Count(item => !item.Overdue);
            if (running.Count > 0 && next < entries.Count && starts < maximumStarts && held < maximumInFlight &&
                StartsAt(next, held) is var start && (due == null || start < due)) due = start;
            if (starts < maximumStarts)
                for (var index = next; index < entries.Count; index++)
                    if (entries[index].Ahead && !startedAhead.Contains(index) && (due == null || NotBefore(index) < due))
                        due = NotBefore(index);
            if (mayRefill && RefillDue() is { } more && (due == null || more < due)) due = more;
            if (due is not { } at) return null;
            var wait = at - Elapsed;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    private static void Release(Running item)
    {
        item.Cancellation.Dispose();
        item.Abandonment.Dispose();
    }

    private void DiscardWhenComplete(Running loser) =>
        _ = loser.Task.ContinueWith(completed =>
        {
            try
            {
                if (completed.IsCompletedSuccessfully) discard(completed.Result);
                else _ = completed.Exception;
            }
            finally { Release(loser); }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}

internal static class PlaybackStartRace
{
    /// <summary>
    /// Whether any of these lookups found the song. They start in order, each once the one before it is done or has had
    /// <paramref name="headStart"/>, at most <paramref name="atOnce"/> at a time: a service that is slow to answer holds
    /// up nobody behind it, and one that answers at once is the only one asked. The first find is enough, and one that
    /// fails found nothing. Lookups still running go on, and what they find is there for the next look.
    /// </summary>
    public static async Task<bool> FirstFoundAsync(IReadOnlyList<Func<Task<bool>>> lookups, int atOnce, TimeSpan headStart,
        TimeProvider clock, CancellationToken token)
    {
        var running = new List<Task<bool>>();
        var next = 0;
        var due = true;
        while (next < lookups.Count || running.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (running.Find(task => task.IsCompleted) is { } done)
            {
                running.Remove(done);
                try { if (await done) return true; }
                catch (Exception error) when (!token.IsCancellationRequested && error is not OutOfMemoryException) { }
                due = true;
            }
            else if (due && next < lookups.Count && running.Count < atOnce)
            {
                var lookup = lookups[next++]();
                _ = lookup.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                running.Add(lookup);
                due = false;
            }
            else if (next == lookups.Count || running.Count == atOnce) await Task.WhenAny(running).WaitAsync(token);
            else
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                var headStartOver = Task.Delay(headStart, clock, waiting.Token);
                due = await Task.WhenAny(running.Append<Task>(headStartOver)) == headStartOver;
                waiting.Cancel();
            }
        }
        return false;
    }
}
