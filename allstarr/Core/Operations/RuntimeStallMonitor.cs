using System.Diagnostics;
using System.Runtime.InteropServices;

namespace allstarr.Core.Operations;

/// <summary>
/// Something that keeps what it worked out to answer the next request sooner. Asked each minute the server is quiet, it
/// lets go of what has expired or hasn't been used for a while.
/// </summary>
public interface IQuietMemoryHolder
{
    /// <summary>Whether that was so much that it is worth collecting right away.</summary>
    bool LetGo();
}

// Every request slows down when the whole process stalls, and nothing else says why. This watches from a thread of its
// own so it keeps running when the shared pool can't: a late tick is a freeze or a collection, a late pool item is starvation.
public sealed class RuntimeStallMonitor(ILogger<RuntimeStallMonitor> logger, IEnumerable<IQuietMemoryHolder>? holders = null) : IHostedService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan WorthLogging = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MemoryEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan QuietEvery = TimeSpan.FromMinutes(1);
    private readonly QuietMemoryRelease release = new();
    private readonly CancellationTokenSource stopping = new();
    private bool settingsLogged;
    private Thread? thread;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        thread = new Thread(Watch) { IsBackground = true, Name = "runtime-stall-monitor" };
        thread.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        stopping.Cancel();
        return Task.CompletedTask;
    }

    private void Watch()
    {
        var clock = Stopwatch.StartNew();
        var pause = GC.GetTotalPauseDuration();
        var collections = GC.CollectionCount(2);
        var last = clock.Elapsed;
        var memoryAt = TimeSpan.FromMinutes(2) - MemoryEvery;
        var quietAt = TimeSpan.Zero;
        var poolSent = TimeSpan.Zero;
        var poolAnswered = 0L;
        while (!stopping.Token.WaitHandle.WaitOne(Tick))
        {
            var now = clock.Elapsed;
            var late = now - last - Tick;
            last = now;
            // Only one probe is out at a time, so a stuck pool is measured from when it first stopped answering.
            var answered = Interlocked.Read(ref poolAnswered);
            var poolLate = answered == 0 && poolSent != TimeSpan.Zero ? now - poolSent : TimeSpan.Zero;
            if (answered != 0 || poolSent == TimeSpan.Zero)
            {
                Interlocked.Exchange(ref poolAnswered, 0);
                poolSent = now;
                ThreadPool.UnsafeQueueUserWorkItem(_ => Interlocked.Exchange(ref poolAnswered, 1), null);
            }

            var totalPause = GC.GetTotalPauseDuration();
            var fullCollections = GC.CollectionCount(2);
            if (late >= WorthLogging || poolLate >= WorthLogging)
            {
                logger.LogWarning(
                    "Runtime stall: monitor thread {ThreadLate} ms late, pool {PoolLate} ms behind; collections paused {Paused} ms ({Full} full); {Queued} queued on {Threads} pool threads",
                    (long)late.TotalMilliseconds, (long)poolLate.TotalMilliseconds, (long)(totalPause - pause).TotalMilliseconds,
                    fullCollections - collections, ThreadPool.PendingWorkItemCount, ThreadPool.ThreadCount);
            }
            pause = totalPause;
            collections = fullCollections;
            if (now - memoryAt >= MemoryEvery)
            {
                memoryAt = now;
                LogMemory();
            }
            if (now - quietAt < QuietEvery) continue;
            quietAt = now;
            if (!release.IsDue(now, GC.GetTotalAllocatedBytes(), LetGo)) continue;
            GiveBack();
            // This pause was asked for, so the next tick doesn't report it as a stall.
            last = clock.Elapsed;
            pause = GC.GetTotalPauseDuration();
            collections = GC.CollectionCount(2);
            poolSent = TimeSpan.Zero;
        }
    }

    private bool LetGo()
    {
        var much = false;
        foreach (var holder in holders ?? [])
            // On the pool and bounded, because a holder may run an extension's own start.
            try
            {
                var letting = Task.Run(holder.LetGo);
                much |= letting.Wait(TimeSpan.FromSeconds(30)) && letting.Result;
            }
            catch (Exception error)
            {
                logger.LogDebug(error, "{Holder} kept its memory", holder.GetType().Name);
            }
        return much;
    }

    // The collector fills the gaps that finished work left only with later work, and the system allocator keeps what was
    // freed for itself. On a server where a job loads much and then nothing happens for hours, both stay in use for nothing.
    private void GiveBack()
    {
        const double Mb = 1024 * 1024;
        using var process = Process.GetCurrentProcess();
        var before = process.WorkingSet64;
        var watch = Stopwatch.StartNew();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var collected = watch.ElapsedMilliseconds;
        // Only glibc has this call; elsewhere there is nothing to ask.
        try { if (OperatingSystem.IsLinux()) _ = TrimSystemAllocator(0); }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
        process.Refresh();
        logger.LogInformation("Runtime memory given back while quiet: process {Before:F0} MB before, {After:F0} MB after; {Collected} ms collecting, {Trimmed} ms trimming",
            before / Mb, process.WorkingSet64 / Mb, collected, watch.ElapsedMilliseconds - collected);
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int TrimSystemAllocator(nuint keep);

    // How much of the process is live data, how much the collector keeps in reserve, and how much is outside it.
    private void LogMemory()
    {
        const double Mb = 1024 * 1024;
        var info = GC.GetGCMemoryInfo();
        var settings = GC.GetConfigurationVariables();
        if (!settingsLogged)
        {
            settingsLogged = true;
            logger.LogInformation("Runtime collector settings: {Settings}", string.Join(", ", settings.Select(item => $"{item.Key}={item.Value}")));
        }
        using var process = Process.GetCurrentProcess();
        logger.LogInformation(
            "Runtime memory: process {Process:F0} MB, collector committed {Committed:F0} MB, live {Heap:F0} MB, fragmented {Fragmented:F0} MB, heaps {Heaps}, adaptive {Adaptive}, server mode {Server}",
            process.WorkingSet64 / Mb, info.TotalCommittedBytes / Mb, info.HeapSizeBytes / Mb, info.FragmentedBytes / Mb,
            settings.GetValueOrDefault("HeapCount"), settings.GetValueOrDefault("GCDynamicAdaptationMode"), System.Runtime.GCSettings.IsServerGC);
    }
}

/// <summary>
/// Says when memory is worth giving back: a busy stretch left something behind, and it has been over for two minutes, so
/// hardly anybody waits for the pause it takes.
/// </summary>
internal sealed class QuietMemoryRelease
{
    // The regular checks, a song that plays and an app that is open stay well below this; an import or a scan doesn't.
    internal const long QuietBytesPerMinute = 192L * 1024 * 1024;
    internal const long WorkBefore = 512L * 1024 * 1024;
    internal static readonly TimeSpan AtMostEvery = TimeSpan.FromMinutes(15);
    private long lastAllocated;
    private long work;
    private TimeSpan releasedAt;
    private int quietMinutes;

    /// <summary>
    /// Asked once a minute with the bytes the process has allocated since it started. <paramref name="letGo"/> runs while
    /// it is quiet and says whether that alone is reason enough: what a busy stretch left is often let go of much later.
    /// </summary>
    public bool IsDue(TimeSpan now, long allocated, Func<bool>? letGo = null)
    {
        var minute = allocated - lastAllocated;
        lastAllocated = allocated;
        if (minute > QuietBytesPerMinute)
        {
            work += minute;
            quietMinutes = 0;
            return false;
        }
        if (++quietMinutes < 2 || now - releasedAt < AtMostEvery) return false;
        if (letGo?.Invoke() != true && work < WorkBefore) return false;
        work = 0;
        releasedAt = now;
        return true;
    }
}
