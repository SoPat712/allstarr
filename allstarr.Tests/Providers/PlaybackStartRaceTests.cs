using allstarr.Core.Music;

namespace allstarr.Tests;

// The race a play's sources start in, on a manual clock: who starts when, who wins, and that every loser is let go.
public sealed class PlaybackStartRaceTests
{
    [Theory]
    [InlineData("FastStart", 2)]
    [InlineData("Balanced", 2)]
    [InlineData("BestQuality", 6)]
    public async Task StartsOnlyOneSourceUntilTheHedgeDelayAndAbandonsTheLoser(string mode, int seconds)
    {
        var clock = new ManualTimeProvider();
        var started = 0;
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Result> First(CancellationToken cancellation, CancellationToken abandon)
        {
            using var registration = abandon.Register(() => abandoned.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return new(true);
        }
        Task<Result> Second(CancellationToken _, CancellationToken __)
        {
            Interlocked.Increment(ref started);
            return Task.FromResult(new Result(true));
        }
        var race = Race(clock);
        race.Add(First, TimeSpan.Zero);
        race.Add(Second, PlaybackStartPolicy.HedgeDelay(mode));
        var opening = race.RunAsync(null, (_, _) => false, null, null, CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(seconds));
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        Assert.Equal(0, Volatile.Read(ref started));
        Assert.False(opening.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        var (winner, index) = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        using var opened = winner;
        Assert.Equal(1, index);
        Assert.Equal(1, Volatile.Read(ref started));
        await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AFastFirstSourceNeverStartsAnotherAndALateLoserIsDisposed()
    {
        var secondCalls = 0;
        var winner = new Result(true);
        var race = Race(TimeProvider.System);
        race.Add((_, _) => Task.FromResult(winner), TimeSpan.Zero);
        race.Add((_, _) =>
        {
            secondCalls++;
            return Task.FromResult(new Result(true));
        }, TimeSpan.FromSeconds(2));
        Assert.Same(winner, (await race.RunAsync(null, (_, _) => false, null, null, default)).Winner);
        Assert.Equal(0, secondCalls);

        var clock = new ManualTimeProvider();
        var late = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        race = Race(clock);
        race.Add((_, _) => late.Task, TimeSpan.Zero);
        race.Add((_, _) => Task.FromResult(winner), TimeSpan.FromSeconds(2));
        var opening = race.RunAsync(null, (_, _) => false, null, null, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Same(winner, (await opening.WaitAsync(TimeSpan.FromSeconds(5))).Winner);
        var discarded = new Result(true);
        late.SetResult(discarded);
        await discarded.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(winner.Disposed.Task.IsCompleted);
        winner.Dispose();
    }

    // Three sources hang and hold every place while a fourth waits its turn. A source that may start ahead doesn't queue
    // behind them, and the waiting one still gets its own turn, once.
    [Fact]
    public async Task ASourceThatMayStartAheadStartsBesideAFullRaceAndOnce()
    {
        var clock = new ManualTimeProvider();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var ready = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = Race(clock);
        Func<CancellationToken, CancellationToken, Task<Result>> Hang(int number) => async (token, _) =>
        {
            asked.Enqueue(number);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(false);
        };
        for (var index = 0; index < 3; index++) race.Add(Hang(index), TimeSpan.Zero, limit: TimeSpan.FromSeconds(6));
        race.Add(Hang(3), TimeSpan.Zero, limit: TimeSpan.FromSeconds(6));
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = race.RunAsync(null, (_, _) => false, null, _ => found.Task, default);
        await WaitUntilAsync(() => asked.Count == 3);

        race.Add((_, _) => { asked.Enqueue(4); return ready.Task; }, TimeSpan.Zero, limit: TimeSpan.FromSeconds(6), ahead: true);
        found.SetResult();
        await WaitUntilAsync(() => asked.Count == 4);
        Assert.Equal([0, 1, 2, 4], asked);

        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(6));
        clock.Advance(TimeSpan.FromSeconds(6));
        await WaitUntilAsync(() => asked.Count == 5);
        Assert.Equal([0, 1, 2, 4, 3], asked);
        using var winner = new Result(true);
        ready.SetResult(winner);
        var outcome = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(winner, outcome.Winner);
        Assert.Equal(4, outcome.Index);
        Assert.Equal(5, asked.Count);
    }

    [Fact]
    public async Task RequestCancellationStopsEveryStartWithoutMarkingAnOrdinaryAbortAsAbandoned()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var starts = 0;
        var stopped = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var abandonment = new CancellationToken[3];
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Result> Open(int attempt, CancellationToken token, CancellationToken abandon)
        {
            abandonment[attempt] = abandon;
            Interlocked.Increment(ref starts);
            if (attempt == 2) thirdStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException error) when (token.IsCancellationRequested)
            {
                Assert.Equal(token, error.CancellationToken);
                stopped[attempt].TrySetResult();
                throw;
            }
            return new(true);
        }
        var race = Race(clock);
        for (var index = 0; index < 3; index++)
        {
            var attempt = index;
            race.Add((token, abandon) => Open(attempt, token, abandon), index == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(2));
        }
        var opening = race.RunAsync(null, (_, _) => false, null, null, cancellation.Token);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref starts));
        Assert.All(stopped, attempt => Assert.False(attempt.Task.IsCompleted));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(stopped.Select(attempt => attempt.Task)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(abandonment, token => Assert.False(token.IsCancellationRequested));
        Assert.Equal(3, Volatile.Read(ref starts));
    }

    // A source that fails frees its place: the next one starts at once instead of after its hedge delay.
    [Fact]
    public async Task AFailureStartsTheNextSourceAtOnce()
    {
        var clock = new ManualTimeProvider();
        var failing = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new List<int>();
        var race = Race(clock);
        race.Add((_, _) => failing.Task, TimeSpan.Zero);
        race.Add((_, _) =>
        {
            secondStarted.TrySetResult();
            return Task.FromResult(new Result(true));
        }, TimeSpan.FromSeconds(3));
        var opening = race.RunAsync((source, _) => failed.Add(source), (_, _) => false, null, null, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var refused = new Result(false);
        failing.SetResult(refused);
        var (winner, index) = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        using var opened = winner;
        Assert.Equal(1, index);
        Assert.Equal(TimeSpan.FromMilliseconds(500), race.Elapsed);
        Assert.Equal([0], failed);
        await refused.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Sources that hang are raced, a few at a time: never more than the limit in flight, and a failure lets the next in.
    [Fact]
    public async Task HangingSourcesAreRacedUpToTheLimitAndTheNextStartsWhenOneFails()
    {
        var clock = new ManualTimeProvider();
        var answers = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var starts = 0;
        var race = Race(clock, inFlight: 3);
        for (var index = 0; index < 4; index++)
        {
            var source = index;
            race.Add((_, _) =>
            {
                Interlocked.Increment(ref starts);
                return answers[source].Task;
            }, TimeSpan.FromSeconds(1));
        }
        var opening = race.RunAsync(null, (_, _) => false, null, null, default);
        for (var second = 0; second < 2; second++)
        {
            await clock.WaitForTimersAsync(TimeSpan.FromSeconds(1));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await WaitUntilAsync(() => Volatile.Read(ref starts) == 3);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.Equal(3, Volatile.Read(ref starts));
        Assert.Equal([0, 1, 2], race.InFlight);
        answers[1].SetResult(new Result(false));
        await WaitUntilAsync(() => Volatile.Read(ref starts) == 4);
        var winner = new Result(true);
        answers[3].SetResult(winner);
        Assert.Equal((winner, 3), await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([0, 2], race.Abandoned);
        var late = new Result(true);
        answers[0].SetResult(late);
        await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        winner.Dispose();
    }

    // A lower-quality source waits out its patience from the start of the play while a better one is starting, but
    // not once that better one has failed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APatientSourceWaitsWhileABetterOneStartsButNotAfterItFails(bool betterFails)
    {
        var clock = new ManualTimeProvider();
        var better = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lowerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = Race(clock);
        race.Add((_, _) => better.Task, TimeSpan.Zero);
        race.Add((_, _) =>
        {
            lowerStarted.TrySetResult();
            return Task.FromResult(new Result(true));
        }, TimeSpan.FromSeconds(2), notBefore: TimeSpan.FromSeconds(10));
        var opening = race.RunAsync(null, (_, _) => false, null, null, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Assert.False(lowerStarted.Task.IsCompleted);
        if (betterFails) better.SetResult(new Result(false));
        else clock.Advance(TimeSpan.FromSeconds(7));
        var (winner, index) = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        using var opened = winner;
        Assert.Equal(1, index);
        Assert.Equal(TimeSpan.FromSeconds(betterFails ? 3 : 10), race.Elapsed);
        better.TrySetResult(new Result(true));
    }

    // A better copy found while a lower one waits holds it back a little longer: until it is ready, until its time is up,
    // or until it fails.
    [Theory]
    [InlineData("ready", 2, 2)]
    [InlineData("slow", 1, 3)]
    [InlineData("fails", 1, 2)]
    public async Task ALowerQualityIsHeldBackForABetterCopyFoundMeanwhile(string outcome, int wins, int seconds)
    {
        var clock = new ManualTimeProvider();
        var better = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lowerStarted = 0;
        var betterStarted = 0;
        var race = Race(clock);
        race.Add(async (token, _) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(false);
        }, TimeSpan.Zero);
        race.Add((_, _) =>
        {
            Interlocked.Increment(ref lowerStarted);
            return Task.FromResult(new Result(true));
        }, TimeSpan.Zero, notBefore: TimeSpan.FromSeconds(2), ahead: true);
        var opening = race.RunAsync(null, (_, _) => false, null, _ => found.Task, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));

        race.Add((_, _) =>
        {
            Interlocked.Increment(ref betterStarted);
            return better.Task;
        }, TimeSpan.Zero, ahead: true);
        race.HoldBackFor(2, TimeSpan.FromSeconds(3), index => index == 1);
        found.SetResult();
        await WaitUntilAsync(() => Volatile.Read(ref betterStarted) == 1);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        Assert.Equal(0, Volatile.Read(ref lowerStarted));
        if (outcome == "slow") clock.Advance(TimeSpan.FromSeconds(1));
        else better.SetResult(new Result(outcome == "ready"));

        var (winner, index) = await opening.WaitAsync(TimeSpan.FromSeconds(5));

        using var opened = winner;
        Assert.Equal(wins, index);
        Assert.Equal(TimeSpan.FromSeconds(seconds), race.Elapsed);
        better.TrySetResult(new Result(true));
    }

    // When every known source failed, the race asks once for more; when none come it ends with no winner.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EverySourceFailingAsksOnceForMoreBeforeGivingUp(bool moreFound)
    {
        var race = Race(TimeProvider.System);
        var failures = new List<int>();
        var refills = 0;
        race.Add((_, _) => Task.FromResult(new Result(false)), TimeSpan.Zero);
        race.Add((_, _) => throw new InvalidOperationException("broken"), TimeSpan.Zero);
        var found = new Result(true);
        var (winner, index) = await race.RunAsync((source, _) => failures.Add(source), (source, _) =>
        {
            failures.Add(source);
            return true;
        }, () =>
        {
            refills++;
            if (moreFound) race.Add((_, _) => Task.FromResult(found), TimeSpan.Zero);
            return Task.FromResult(moreFound);
        }, null, default);
        Assert.Equal(1, refills);
        Assert.Equal([0, 1], failures);
        Assert.Equal(moreFound ? found : null, winner);
        Assert.Equal(moreFound ? 2 : -1, index);
    }

    [Fact]
    public async Task APlayStartsNoMoreThanItsLimitOfSources()
    {
        var race = Race(TimeProvider.System, starts: 2);
        var starts = 0;
        for (var index = 0; index < 4; index++)
            race.Add((_, _) =>
            {
                Interlocked.Increment(ref starts);
                return Task.FromResult(new Result(false));
            }, TimeSpan.Zero);
        var (winner, _) = await race.RunAsync(null, (_, _) => false, () => Task.FromResult(false), null, default);
        Assert.Null(winner);
        Assert.Equal(2, starts);
        Assert.False(race.HasRoom);
    }

    // A search for other sources that is under way is waited for once nothing else is starting; one that hasn't begun
    // is not, so a play with nothing left ends at once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutsideWorkUnderWayIsWaitedForOnceNothingElseStarts(bool underway)
    {
        var race = Race(TimeProvider.System);
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new Result(true);
        race.Add((_, _) => Task.FromResult(new Result(false)), TimeSpan.Zero);
        var opening = race.RunAsync(null, (_, _) => false, null,
            idle => lookup.Task.IsCompleted || idle && !underway ? null : lookup.Task, default);
        if (underway)
        {
            await Task.Delay(50);
            Assert.False(opening.IsCompleted);
            race.Add((_, _) => Task.FromResult(found), TimeSpan.Zero);
            lookup.SetResult();
        }
        var (winner, _) = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(underway ? found : null, winner);
    }

    // A source past its limit frees its place at once but goes on, and still wins if it answers first.
    [Fact]
    public async Task ASourcePastItsLimitGivesUpItsPlaceAndMayStillWin()
    {
        var clock = new ManualTimeProvider();
        var slow = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken stopped = default;
        var race = Race(clock, inFlight: 1);
        race.Add((token, _) =>
        {
            stopped = token;
            return slow.Task;
        }, TimeSpan.Zero, limit: TimeSpan.FromSeconds(6));
        race.Add((_, _) =>
        {
            nextStarted.TrySetResult();
            return next.Task;
        }, TimeSpan.FromSeconds(2), limit: TimeSpan.FromSeconds(6));
        var opening = race.RunAsync(null, (_, _) => false, null, null, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(6));
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(nextStarted.Task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await nextStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stopped.IsCancellationRequested);
        Assert.Equal([0, 1], race.InFlight);
        var winner = new Result(true);
        slow.SetResult(winner);
        Assert.Equal((winner, 0), await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([1], race.Abandoned);
        Assert.Empty(race.Overdue);
        next.SetResult(new Result(false));
        winner.Dispose();
    }

    // With every source past its limit, others are looked for while the slow ones go on; that search failing changes
    // nothing for them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoreSourcesAreLookedForBesideOverdueOnes(bool searchFails)
    {
        var clock = new ManualTimeProvider();
        var slow = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new Result(true);
        var race = Race(clock);
        race.Add((_, _) => slow.Task, TimeSpan.Zero, limit: TimeSpan.FromSeconds(6));
        var opening = race.RunAsync(null, (_, _) => false, async () =>
        {
            asked.TrySetResult();
            await Task.Yield();
            if (searchFails) throw new InvalidOperationException("search failed");
            race.Add((_, _) => Task.FromResult(found), TimeSpan.Zero);
            return true;
        }, null, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(6));
        clock.Advance(TimeSpan.FromSeconds(6));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (searchFails)
        {
            await Task.Delay(50);
            Assert.False(opening.IsCompleted);
            slow.SetResult(found);
        }
        Assert.Equal((found, searchFails ? 0 : 1), await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        if (!searchFails) Assert.Equal([0], race.Overdue);
        slow.TrySetResult(new Result(false));
        found.Dispose();
    }

    // One source failed and the other may be hanging: others are looked for without waiting for its limit, but not while
    // it has only just started.
    [Fact]
    public async Task MoreSourcesAreLookedForOnceOneFailedAndTheRestTakeLong()
    {
        var clock = new ManualTimeProvider();
        var hanging = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new Result(true);
        var race = new PlaybackStartRace<Result>(clock, 3, 6, result => result.Ready, result => result.Dispose(),
            index => TimeSpan.FromSeconds(index == 1 ? 3 : 60));
        race.Add((_, _) => Task.FromResult(new Result(false)), TimeSpan.Zero);
        race.Add((_, _) => hanging.Task, TimeSpan.FromSeconds(2), limit: TimeSpan.FromSeconds(15));
        var opening = race.RunAsync(null, (_, _) => false, () =>
        {
            asked.TrySetResult();
            race.Add((_, _) => Task.FromResult(found), TimeSpan.Zero);
            return Task.FromResult(true);
        }, null, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        Assert.False(asked.Task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((found, 2), await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([1], race.Abandoned);
        hanging.SetResult(new Result(false));
        found.Dispose();
    }

    // A found source is added under the lock its caller numbers sources with, and the race asks under its own how long the
    // latest source may take. Both at the same moment must not wait for each other for good.
    [Fact]
    public async Task ASourceAddedWhileTheRaceDecidesToLookFurtherDoesNotStopThePlay()
    {
        var gate = new object();
        var found = new Result(true);
        var adding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deciding = new ManualResetEventSlim();
        var race = new PlaybackStartRace<Result>(TimeProvider.System, 3, 6, result => result.Ready, result => result.Dispose(), _ =>
        {
            deciding.Set();
            lock (gate) return TimeSpan.FromMinutes(1);
        }, gate);
        race.Add((_, _) => Task.FromResult(new Result(false)), TimeSpan.Zero);
        race.Add(async (cancellation, _) => { await Task.Delay(Timeout.Infinite, cancellation); return new Result(false); }, TimeSpan.Zero);
        var search = Task.Run(() =>
        {
            lock (gate)
            {
                adding.SetResult();
                deciding.Wait(TimeSpan.FromMilliseconds(500));
                race.Add((_, _) => Task.FromResult(found), TimeSpan.Zero);
            }
        });
        await adding.Task;
        var opening = Task.Run(() => race.RunAsync(null, (_, _) => false, () => Task.FromResult(false), null, default));
        Assert.Equal((found, 2), await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        await search.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The search that found a source may go on for more. The one it found doesn't wait for that.
    [Fact]
    public async Task ASourceFoundWhileTheSearchGoesOnStartsAtOnce()
    {
        var race = Race(TimeProvider.System);
        var search = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new Result(true);
        race.Add(async (cancellation, _) => { await Task.Delay(Timeout.Infinite, cancellation); return new Result(false); }, TimeSpan.Zero);
        var opening = race.RunAsync(null, (_, _) => false, null, _ => search.Task, default);
        await Task.Delay(50);
        Assert.False(opening.IsCompleted);
        race.Add((_, _) => Task.FromResult(found), TimeSpan.Zero);
        var (winner, index) = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(found, winner);
        Assert.Equal(1, index);
    }

    // The search for another source is an extra chance: its failure is no failure of the play.
    [Fact]
    public async Task OutsideWorkThatFailsDoesNotEndTheRaceWithAnError()
    {
        var race = Race(TimeProvider.System);
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        race.Add((_, _) => Task.FromResult(new Result(false)), TimeSpan.Zero);
        var opening = race.RunAsync(null, (_, _) => false, null, _ => lookup.Task.IsCompleted ? null : lookup.Task, default);
        await Task.Delay(50);
        lookup.SetException(new InvalidOperationException("lookup failed"));
        Assert.Equal((null, -1), await opening.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static PlaybackStartRace<Result> Race(TimeProvider clock, int inFlight = 3, int starts = 6) =>
        new(clock, inFlight, starts, item => item.Ready, item => item.Dispose());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Result(bool ready) : IDisposable
    {
        public bool Ready { get; } = ready;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Disposed.TrySetResult();
    }

    [Theory]
    [InlineData("finds", false, true)]
    [InlineData("finds nothing", true, true)]
    [InlineData("fails", true, true)]
    [InlineData("hangs", true, true)]
    public async Task AnotherSourceIsAlsoLookedForByNameWhenTheFirstWayDoesNotFindOne(string first, bool asksSecond, bool found)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var asked = false;
        var looking = first switch
        {
            "finds" => Task.FromResult(true),
            "finds nothing" => Task.FromResult(false),
            "fails" => Task.FromException<bool>(new HttpRequestException()),
            _ => new TaskCompletionSource<bool>().Task
        };
        var result = PlaybackStartRace.FirstFoundAsync([() => looking, () => { asked = true; return Task.FromResult(true); }], 2,
            TimeSpan.FromSeconds(2), clock, default);
        if (first == "hangs")
        {
            await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
            Assert.False(asked);
            clock.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(found, await result.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(asksSecond, asked);
    }

    [Fact]
    public async Task ASlowFirstWayStillCountsWhenTheSecondFindsNothing()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var looking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = PlaybackStartRace.FirstFoundAsync([() => looking.Task, () => Task.FromResult(false)], 2, TimeSpan.FromSeconds(2), clock, default);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        looking.SetResult(true);
        Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // Services slow to answer about a song hold up nobody behind them, and no more than the limit are asked at once.
    [Fact]
    public async Task ServicesSlowToAnswerDoNotHoldUpTheOnesBehindThem()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var answers = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var asked = new List<int>();
        var result = PlaybackStartRace.FirstFoundAsync(answers.Select((answer, index) => (Func<Task<bool>>)(() =>
        {
            lock (asked) asked.Add(index);
            return answer.Task;
        })).ToArray(), 3, TimeSpan.FromMilliseconds(250), clock, default);

        Assert.Equal([0], asked);
        for (var next = 1; next < 3; next++)
        {
            await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(250));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await WaitUntilAsync(() => asked.Count > next);
        }
        Assert.Equal([0, 1, 2], asked);

        // One that has nothing, or fails, makes room for the next at once.
        answers[1].SetResult(false);
        await WaitUntilAsync(() => asked.Count > 3);
        answers[0].SetException(new HttpRequestException());
        await WaitUntilAsync(() => asked.Count > 4);
        Assert.Equal([0, 1, 2, 3, 4], asked);
        Assert.False(result.IsCompleted);

        answers[4].SetResult(true);
        Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(5)));

        async Task WaitUntilAsync(Func<bool> condition)
        {
            for (var tries = 0; tries < 500; tries++)
            {
                lock (asked) if (condition()) return;
                await Task.Delay(10);
            }
            Assert.Fail("The next service was not asked.");
        }
    }

    [Fact]
    public async Task AServiceThatAnswersAtOnceIsTheOnlyOneAsked()
    {
        var asked = 0;
        Func<Task<bool>> Service(bool found) => () => { asked++; return Task.FromResult(found); };

        Assert.True(await PlaybackStartRace.FirstFoundAsync([Service(false), Service(true), Service(true)], 3,
            TimeSpan.FromMilliseconds(250), TimeProvider.System, default));
        Assert.Equal(2, asked);
        Assert.False(await PlaybackStartRace.FirstFoundAsync([Service(false), Service(false)], 3,
            TimeSpan.FromMilliseconds(250), TimeProvider.System, default));
        Assert.False(await PlaybackStartRace.FirstFoundAsync([], 3, TimeSpan.FromMilliseconds(250), TimeProvider.System, default));
    }

    [Fact]
    public async Task ALookupTheListenerLeftIsNotWaitedFor()
    {
        using var left = new CancellationTokenSource();
        var result = PlaybackStartRace.FirstFoundAsync([() => new TaskCompletionSource<bool>().Task, () => new TaskCompletionSource<bool>().Task], 3,
            TimeSpan.FromMilliseconds(10), TimeProvider.System, left.Token);
        left.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
