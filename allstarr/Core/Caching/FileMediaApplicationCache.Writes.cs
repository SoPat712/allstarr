namespace allstarr.Core.Caching;

public sealed partial class FileMediaApplicationCache
{
    private sealed record PendingWrite(string Key, string? Value, DateTimeOffset WrittenAt, DateTimeOffset ExpiresAt, Guid? ListenerId, int Bytes,
        MediaEntryMetadata? Access = null)
    {
        public DateTimeOffset LastAccessAt { get; set; } = WrittenAt;
        // A newer write of the same key arrived, so this one must not land after it. Read and set under the pending lock.
        public bool Superseded { get; set; }
    }

    private const int MaximumPendingWrites = 128;
    private readonly object _pendingLock = new();
    private readonly Queue<PendingWrite> _pending = new();
    private readonly Dictionary<string, PendingWrite> _pendingValues = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _directWritesInFlight = [];
    private Task _writer = Task.CompletedTask;
    private long _pendingBytes;
    private int _pendingCount;
    private int _activeReaders;
    private long _directWrites;
    private bool _writing;
    private bool _disposed;

    // Writes that found the queue full and were written on the caller's own task.
    internal long DirectWrites => Interlocked.Read(ref _directWrites);

    // Best effort: a full queue drops the write. Only a read that finds an expired entry uses this, since a read can't
    // wait for the write gate while it counts as an active reader.
    internal bool QueueWrite(string key, string? value, TimeSpan? expiry = null, Guid? listenerId = null) =>
        CreateWrite(key, value, expiry, listenerId) is { } write && Enqueue(write);

    // Queues a value or a removal (a null value), or writes it on the caller's task when the queue or its byte budget is
    // full, so a burst of writes never loses one and a dropped removal can't leave an old value behind.
    internal async Task<bool> WriteAsync(string key, string? value, TimeSpan? expiry = null, Guid? listenerId = null)
    {
        if (CreateWrite(key, value, expiry, listenerId) is not { } write) return false;
        TaskCompletionSource done;
        lock (_pendingLock)
        {
            if (EnqueueLocked(write)) return true;
            if (_disposed) return false;
            Supersede(write);
            done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _directWritesInFlight.Add(done.Task);
        }
        Interlocked.Increment(ref _directWrites);
        _logger.LogDebug("Disk cache write queue is full; writing on the caller's task");
        try { return await ApplyAsync(write); }
        catch (Exception error)
        {
            _logger.LogDebug("Disk cache persistence skipped ({ErrorType})", error.GetType().Name);
            return false;
        }
        finally
        {
            lock (_pendingLock)
            {
                if (ReferenceEquals(_pendingValues.GetValueOrDefault(write.Key), write)) _pendingValues.Remove(write.Key);
                _directWritesInFlight.Remove(done.Task);
            }
            done.SetResult();
        }
    }

    private PendingWrite? CreateWrite(string key, string? value, TimeSpan? expiry, Guid? listenerId)
    {
        if (!CanStore(key)) return null;
        var bytes = value == null ? 0 : System.Text.Encoding.UTF8.GetByteCount(value);
        if (bytes > _options.MaximumEntryBytes) return null;
        var writtenAt = _clock.UtcNow;
        try { return new(key, value, writtenAt, writtenAt.Add(expiry ?? ApplicationCachePolicyRegistry.Resolve(key).FreshFor), listenerId, bytes); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private bool Enqueue(PendingWrite write)
    {
        lock (_pendingLock) return EnqueueLocked(write);
    }

    private bool EnqueueLocked(PendingWrite write)
    {
        // The queue is bounded so slow storage can't grow an unbounded backlog.
        if (_disposed || _pendingCount >= MaximumPendingWrites || _pendingBytes + write.Bytes > MemoryApplicationCache.MaximumBytes)
            return false;
        _pending.Enqueue(write);
        if (write.Access == null) Supersede(write);
        _pendingCount++;
        _pendingBytes += write.Bytes;
        if (!_writing)
        {
            _writing = true;
            _writer = Task.Run(WritePendingAsync);
        }
        return true;
    }

    // Called under the pending lock: the new write becomes the key's pending value and any older one is skipped.
    private void Supersede(PendingWrite write)
    {
        if (_pendingValues.TryGetValue(write.Key, out var older)) older.Superseded = true;
        _pendingValues[write.Key] = write;
    }

    private bool IsSuperseded(PendingWrite write)
    {
        lock (_pendingLock) return write.Superseded;
    }

    // Queued and direct writes land through the same code: a value that can't be kept removes the old entry.
    private async Task<bool> ApplyAsync(PendingWrite write)
    {
        if (write.Value != null && await PersistEntryAsync(write)) return true;
        await DeleteEntryAsync(write.Key, write);
        return write.Value == null;
    }

    internal Task FlushWritesAsync()
    {
        lock (_pendingLock)
            return _directWritesInFlight.Count == 0 ? _writer : Task.WhenAll(_directWritesInFlight.Append(_writer).ToArray());
    }

    private async Task WritePendingAsync()
    {
        while (true)
        {
            PendingWrite write;
            lock (_pendingLock)
            {
                if (!_pending.TryDequeue(out write!))
                {
                    _writing = false;
                    return;
                }
            }
            try
            {
                // Pace background disk work so foreground reads have room to finish.
                await Task.Delay(25);
                if (write.Access is { } access)
                {
                    await WaitForWriteAsync();
                    try
                    {
                        var path = PathsFor(write.Key).Metadata;
                        var current = await ReadMetadataAsync(path);
                        if (current != null && current.WrittenAt == access.WrittenAt && current.PayloadHash == access.PayloadHash)
                        {
                            await WriteMetadataAsync(path, current with { LastAccessAt = access.LastAccessAt });
                            TrackUsed(write.Key, access.LastAccessAt);
                        }
                    }
                    finally { _gate.Release(); }
                }
                else await ApplyAsync(write);
            }
            catch (Exception error)
            {
                _logger.LogDebug("Disk cache persistence skipped ({ErrorType})", error.GetType().Name);
            }
            finally
            {
                lock (_pendingLock)
                {
                    if (ReferenceEquals(_pendingValues.GetValueOrDefault(write.Key), write)) _pendingValues.Remove(write.Key);
                    _pendingCount--;
                    _pendingBytes -= write.Bytes;
                }
            }
        }
    }

    private async Task WaitForWriteAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            lock (_pendingLock)
            {
                if (_activeReaders == 0 && _gate.Wait(0, cancellationToken)) return;
            }
            await Task.Delay(25, cancellationToken);
        }
    }

    private bool CanStore(string key) => IsEnabled && ApplicationCachePayloadPolicy.IsValidKey(key) &&
        ApplicationCachePolicyRegistry.TryClassify(key, out _) &&
        (!ApplicationCachePayloadPolicy.IsMemoryEligible(key) || ApplicationCachePayloadPolicy.IsRestartSafe(key)) &&
        ApplicationCachePolicyRegistry.IsEnabled(key, _settings);
}
