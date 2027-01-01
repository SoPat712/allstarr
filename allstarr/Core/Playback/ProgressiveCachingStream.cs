namespace allstarr.Core.Playback;

internal readonly record struct ProgressiveCacheReadState(
    long AvailableLength,
    long? TotalLength,
    bool Finished,
    bool Failed,
    Task Changed,
    Task Completion,
    Exception? Failure = null);

/// <summary>
/// Reads a cache file while its owner publishes availability and completion state.
/// </summary>
public sealed class ProgressiveCachingStream : Stream
{
    internal static readonly TimeSpan SeekWaitTimeout = TimeSpan.FromSeconds(8);
    // A song that keeps arriving is worth waiting for: an error in the middle stops the app, and asking again starts over.
    internal static readonly TimeSpan LongestSeekWait = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan InitialReadWaitTimeout = TimeSpan.FromSeconds(60);
    // Well under the seconds of silence after which apps give up on a connection.
    internal static readonly TimeSpan PlaybackEndWait = TimeSpan.FromSeconds(3);
    private readonly Stream source;
    private readonly Func<ProgressiveCacheReadState> readState;
    private readonly Func<ProgressiveCacheReadState>? downloadState;
    private readonly Func<ProgressiveCacheReadState>? playbackState;
    private bool? downloadCompletion;
    private readonly Action closed;
    private readonly Action? started;
    private readonly TimeSpan waitTimeout;
    private readonly TimeSpan initialWaitTimeout;
    private readonly TimeSpan? maximumWaitTimeout;
    private readonly TimeProvider timeProvider;
    private long position;
    private int startedInvoked;
    private int disposed;

    internal ProgressiveCachingStream(
        Stream file,
        Func<ProgressiveCacheReadState> state,
        Action closed,
        TimeSpan waitTimeout,
        Action? started = null,
        TimeSpan? initialWaitTimeout = null,
        TimeProvider? timeProvider = null,
        TimeSpan? maximumWaitTimeout = null,
        Func<ProgressiveCacheReadState>? downloadState = null,
        Func<ProgressiveCacheReadState>? playbackState = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(closed);
        if (waitTimeout < TimeSpan.Zero || waitTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(waitTimeout));
        if (initialWaitTimeout is { } initial && (initial < TimeSpan.Zero || initial == Timeout.InfiniteTimeSpan))
            throw new ArgumentOutOfRangeException(nameof(initialWaitTimeout));

        if (maximumWaitTimeout is { } maximum && (maximum <= TimeSpan.Zero || maximum == Timeout.InfiniteTimeSpan))
            throw new ArgumentOutOfRangeException(nameof(maximumWaitTimeout));

        source = file;
        readState = state;
        this.downloadState = downloadState;
        this.playbackState = playbackState;
        this.closed = closed;
        this.waitTimeout = waitTimeout;
        this.initialWaitTimeout = initialWaitTimeout ?? waitTimeout;
        this.started = started;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.maximumWaitTimeout = maximumWaitTimeout;
    }

    internal void UseDownloadCompletion(bool enabled = true) => downloadCompletion = enabled;

    // Nobody asked for a particular ending: the bytes go to an app as they are.
    private bool Playback => downloadCompletion == null && playbackState != null;

    private ProgressiveCacheReadState State() => Playback ? playbackState!()
        : downloadCompletion == true && downloadState != null ? downloadState() : readState();

    public override bool CanRead => Volatile.Read(ref disposed) == 0 && source.CanRead;

    public override bool CanSeek =>
        Volatile.Read(ref disposed) == 0 && source.CanSeek && TryGetTotalLength(out _);

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            if (!TryGetTotalLength(out var length))
                throw new NotSupportedException();
            return length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return position;
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        ReadReaderAsync(buffer, cancellationToken);

    private async ValueTask<int> ReadReaderAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (buffer.IsEmpty) return 0;
        cancellationToken.ThrowIfCancellationRequested();
        InvokeStarted();
        var waitingSince = timeProvider.GetTimestamp();
        var waitingStarted = waitingSince;
        long observedLength = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = State();
            if (snapshot.Failed && snapshot.Failure is LocalCapacityException local) throw new LocalCapacityException(local.Resource);
            if (snapshot.Failed || snapshot.AvailableLength < 0 || snapshot.TotalLength is < 0 ||
                snapshot.TotalLength is { } total && snapshot.AvailableLength > total)
                throw FailedTransfer();
            if (snapshot.AvailableLength > observedLength)
            {
                observedLength = snapshot.AvailableLength;
                waitingSince = timeProvider.GetTimestamp();
            }
            var available = snapshot.AvailableLength - position;
            if (available > 0)
            {
                var count = (int)Math.Min(available, buffer.Length);
                try
                {
                    source.Position = position;
                    var read = await source.ReadAsync(buffer[..count], cancellationToken);
                    if (read <= 0 || read > count) throw FailedTransfer();
                    position += read;
                    return read;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch { throw FailedTransfer(); }
            }
            if (snapshot.Finished)
            {
                if (!Playback) await AwaitCompletionAsync(snapshot.Completion, cancellationToken);
                // An app that was given no length only learns that the song is over when the answer ends. Checking and
                // saving the copy get a moment, so a cut-off song still ends in an error and the app asks again, but on
                // a slow server they take longer than apps wait.
                else if (!snapshot.Completion.IsCompleted &&
                    await CompletedInTimeAsync(snapshot.Completion, cancellationToken)) continue;
                return 0;
            }
            var timeout = observedLength == 0 ? initialWaitTimeout : waitTimeout;
            var remaining = timeout - timeProvider.GetElapsedTime(waitingSince);
            if (maximumWaitTimeout is { } maximum && (position > 0 || observedLength > 0))
            {
                var budget = maximum - timeProvider.GetElapsedTime(waitingStarted);
                if (budget < remaining) remaining = budget;
            }
            await WaitForChangeAsync(snapshot.Changed, remaining, cancellationToken);
        }
    }

    internal async Task WaitForRangeAsync(System.Net.Http.Headers.RangeHeaderValue range, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var asked = range.Ranges.Single();
        if (asked is { From: 0, To: null }) return;
        // Players on Apple devices ask for the first two bytes to learn a song's size from the answer, and give up on a
        // song without one. Some sources only know it once the whole song is here, which is worth the wait.
        var asksForSize = asked.From == 0;
        InvokeStarted();
        var waitingStarted = timeProvider.GetTimestamp();
        var advanced = waitingStarted;
        var reached = -1L;
        while (true)
        {
            var snapshot = State();
            if (asksForSize && (snapshot.TotalLength != null || snapshot.Failed || snapshot.Finished)) return;
            if (snapshot.Failed && snapshot.Failure is LocalCapacityException local) throw new LocalCapacityException(local.Resource);
            if (snapshot.Failed) throw FailedTransfer();
            if (snapshot.TotalLength is { } total)
            {
                if (!StreamByteRanges.TryResolve(range, total, out var start, out _) || snapshot.AvailableLength > start)
                    return;
            }
            if (snapshot.Finished) throw FailedTransfer();
            if (snapshot.AvailableLength > reached)
            {
                reached = snapshot.AvailableLength;
                advanced = timeProvider.GetTimestamp();
            }
            var left = SeekWaitTimeout - timeProvider.GetElapsedTime(advanced);
            var longest = LongestSeekWait - timeProvider.GetElapsedTime(waitingStarted);
            if (longest < left) left = longest;
            if (left <= TimeSpan.Zero && asksForSize) return;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException("The progressive media cache did not reach the requested position before the seek timeout.");
            // The song may have advanced just before the wait ran out, so its state decides.
            try { await snapshot.Changed.WaitAsync(left, timeProvider, cancellationToken); }
            catch (TimeoutException) { }
        }
    }

    private bool TryGetTotalLength(out long length)
    {
        length = 0;
        if (Volatile.Read(ref disposed) != 0)
            return false;
        var total = State().TotalLength;
        if (total is not { } value || value < 0)
            return false;
        length = value;
        return true;
    }

    private async ValueTask WaitForChangeAsync(
        Task changed,
        TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        if (remaining <= TimeSpan.Zero)
            throw new IOException("The progressive media cache did not advance before the read timeout.");
        try
        {
            await changed.WaitAsync(remaining, timeProvider, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            // The producer may have advanced before this continuation was scheduled.
            // Recheck published state before deciding whether the stall budget expired.
        }
        catch
        {
            throw FailedTransfer();
        }
    }

    private static async ValueTask AwaitCompletionAsync(
        Task completion,
        CancellationToken cancellationToken)
    {
        try
        {
            await completion.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            throw FailedTransfer();
        }
    }

    private async ValueTask<bool> CompletedInTimeAsync(Task completion, CancellationToken cancellationToken)
    {
        try
        {
            await completion.WaitAsync(PlaybackEndWait, timeProvider, cancellationToken);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    private void InvokeStarted()
    {
        if (Interlocked.Exchange(ref startedInvoked, 1) == 0)
            started?.Invoke();
    }

    private long RequireTotalLength()
    {
        ThrowIfDisposed();
        if (!source.CanSeek || !TryGetTotalLength(out var length))
            throw new NotSupportedException();
        return length;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(ProgressiveCachingStream));
    }

    private static IOException FailedTransfer() =>
        new("The progressive media transfer failed.");

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin)
    {
        var total = RequireTotalLength();
        long target;
        try
        {
            target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(position + offset),
                SeekOrigin.End => checked(total + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
        }
        catch (OverflowException)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (target < 0 || target > total)
            throw new ArgumentOutOfRangeException(nameof(offset));
        try
        {
            source.Seek(target, SeekOrigin.Begin);
        }
        catch
        {
            throw FailedTransfer();
        }

        position = target;
        return position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        if (disposing)
        {
            try
            {
                source.Dispose();
            }
            finally
            {
                closed();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            await source.DisposeAsync();
        }
        finally
        {
            closed();
            GC.SuppressFinalize(this);
        }
    }

}
