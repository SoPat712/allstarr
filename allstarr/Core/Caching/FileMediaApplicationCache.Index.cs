using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.Caching;

/// <summary>
/// The cache's one record of its entries: each entry's size, expiry, last use and category, with running totals per
/// category and for the whole cache. The usage totals and the quota trim both read it. Reading every sidecar instead
/// took half a minute for the totals and, on every write, kept a thread busy trimming a full cache of ten thousand.
/// <para>
/// An entry is a sidecar at its key's own path whose payload exists, as reads and cleanup judge it. Every write,
/// delete, access-time update and trim keeps the index current. The folder is counted again only after changes it
/// cannot follow entry by entry: a purge removes whole folders, and cleanup removes sidecars it cannot read (so it
/// recounts before its trim). The count runs off the write gate with a few reads in flight; changes made while it
/// runs win over what it found. A trim that finds no index waits for the count with the gate it already holds.
/// </para>
/// </summary>
public sealed partial class FileMediaApplicationCache
{
    private const int IndexScanParallelism = 8;
    private readonly object _indexLock = new();
    // Null until a count starts. Guarded by _indexLock, which never covers file-system work.
    private EntryIndex? _index;
    private HashSet<string>? _indexChangedDuringScan;
    private Dictionary<string, DateTimeOffset>? _indexUsedDuringScan;
    private Task? _indexScan;
    private long _indexGeneration;
    private bool _indexReady;
    private int _indexRebuilds;

    // Test seam: how often the folder has been counted to rebuild the index.
    internal int IndexRebuilds => Volatile.Read(ref _indexRebuilds);

    internal async Task<(ApplicationCacheTierUsage Usage,
            IReadOnlyDictionary<ApplicationCacheCategory, ApplicationCacheCategoryUsage> Categories)>
        GetUsageWithCategoriesAsync(CancellationToken cancellationToken = default)
    {
        await FlushWritesAsync().WaitAsync(cancellationToken);
        var (entries, bytes, categories) = await ReadIndexAsync(index =>
        {
            // Expiry is judged now, not when the entries were counted.
            var now = _clock.UtcNow;
            long live = 0, liveBytes = 0;
            var byCategory = new Dictionary<ApplicationCacheCategory, (long Entries, long Bytes)>();
            foreach (var entry in index.Entries.Values)
            {
                if (entry.ExpiresAt is not null && entry.ExpiresAt <= now) continue;
                live++;
                liveBytes += entry.PayloadBytes;
                var (categoryEntries, categoryBytes) = byCategory.GetValueOrDefault(entry.Category);
                byCategory[entry.Category] = (categoryEntries + 1, categoryBytes + entry.PayloadBytes);
            }
            return (live, liveBytes, byCategory);
        }, cancellationToken);
        var usage = new ApplicationCacheTierUsage(
            "media",
            entries,
            bytes,
            _options.MaximumBytes,
            _options.MaximumEntryBytes,
            IsEnabled,
            Volatile.Read(ref _hits),
            Volatile.Read(ref _misses),
            Volatile.Read(ref _writes),
            Volatile.Read(ref _evictions));
        return (usage, categories.ToDictionary(
            item => item.Key,
            item => new ApplicationCacheCategoryUsage(item.Value.Entries, item.Value.Bytes)));
    }

    /// <summary>Counts the folder unless that has been done; writes and reads go on meanwhile.</summary>
    internal Task CountEntriesAsync(CancellationToken cancellationToken) => ReadIndexAsync(_ => true, cancellationToken);

    // Test seam: the index as it stands, in key order, to compare with a fresh count from disk.
    internal async Task<(string Key, long PayloadBytes, DateTimeOffset? ExpiresAt, DateTimeOffset LastAccessAt,
        ApplicationCacheCategory Category)[]> IndexedEntriesAsync()
    {
        await FlushWritesAsync();
        return await ReadIndexAsync(index => index.Entries
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => (item.Key, item.Value.PayloadBytes, item.Value.ExpiresAt, item.Value.LastAccessAt,
                item.Value.Category))
            .ToArray(), CancellationToken.None);
    }

    // Called with the write gate held, which keeps every other change out of the index until the files are gone.
    private async Task<int> TrimToQuotaAsync()
    {
        var overflow = await ReadIndexAsync(QuotaOverflow, CancellationToken.None);
        foreach (var key in overflow) DeleteFiles(key);
        return overflow.Count;
    }

    // Each kind of entry has its own count: a search leaves a small record of everything it found, and under one count
    // for all of them those pushed out every cover, lyric and artist page within minutes.
    private List<string> QuotaOverflow(EntryIndex index) => index.Overflow(
        category => ApplicationCachePolicyRegistry.Resolve(category, _settings) is var policy && category == ApplicationCacheCategory.Artwork
            ? policy with { MaximumEntries = Math.Min(policy.MaximumEntries, _options.MaximumCleanupFiles) } : policy,
        _options.MaximumBytes);

    // Runs read under the index lock once the index is complete, counting the folder first if nothing has yet.
    private async Task<T> ReadIndexAsync<T>(Func<EntryIndex, T> read, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task scan;
            lock (_indexLock)
            {
                if (_indexReady) return read(_index!);
                if (_indexScan is null)
                {
                    _index = new();
                    _indexChangedDuringScan = new(StringComparer.Ordinal);
                    _indexUsedDuringScan = new(StringComparer.Ordinal);
                    var generation = _indexGeneration;
                    Interlocked.Increment(ref _indexRebuilds);
                    _indexScan = Task.Run(() => RebuildIndexAsync(generation), CancellationToken.None);
                }

                scan = _indexScan;
            }

            // A purge during the count discards it; the loop then starts a fresh one.
            await scan.WaitAsync(cancellationToken);
        }
    }

    private async Task RebuildIndexAsync(long generation)
    {
        try
        {
            // Listing the folders shows which payloads exist, so no entry needs its own file check.
            var files = CacheFiles("*").Select(Path.GetFullPath).ToArray();
            var payloads = files.Where(path => path.EndsWith(".payload", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.Ordinal);
            var found = new ConcurrentBag<(string Key, IndexEntry Entry)>();
            await Parallel.ForEachAsync(
                files.Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)),
                new ParallelOptions { MaxDegreeOfParallelism = IndexScanParallelism },
                async (path, token) =>
                {
                    MediaEntryMetadata? metadata;
                    try
                    {
                        metadata = JsonSerializer.Deserialize<MediaEntryMetadata>(
                            await File.ReadAllTextAsync(path, Encoding.UTF8, token), JsonOptions);
                    }
                    catch
                    {
                        // Removed or replaced mid-count, or unreadable: not an entry, as for every other sidecar read.
                        return;
                    }

                    if (metadata is null || !ApplicationCachePayloadPolicy.IsValidKey(metadata.Key)) return;
                    var expected = PathsFor(metadata.Key);
                    if (!string.Equals(path, Path.GetFullPath(expected.Metadata), StringComparison.Ordinal) ||
                        !payloads.Contains(Path.GetFullPath(expected.Payload)))
                        return;
                    found.Add((metadata.Key, IndexEntry.For(
                        metadata.Key, metadata.PayloadBytes, metadata.ExpiresAt, metadata.LastAccessAt)));
                });

            lock (_indexLock)
            {
                if (generation != _indexGeneration) return;
                foreach (var (key, entry) in found)
                {
                    if (_indexChangedDuringScan!.Contains(key)) continue;
                    _index!.Set(key, _indexUsedDuringScan!.TryGetValue(key, out var used) && used > entry.LastAccessAt
                        ? entry with { LastAccessAt = used }
                        : entry);
                }

                _indexChangedDuringScan = null;
                _indexUsedDuringScan = null;
                _indexReady = true;
            }
        }
        catch
        {
            lock (_indexLock)
            {
                if (generation == _indexGeneration) ForgetIndex();
            }

            throw;
        }
    }

    // Called right after a sidecar is written.
    private void TrackStored(string key, long payloadBytes, DateTimeOffset? expiresAt, DateTimeOffset lastAccessAt)
    {
        lock (_indexLock)
        {
            if (_index is null) return;
            _index.Set(key, IndexEntry.For(key, payloadBytes, expiresAt, lastAccessAt));
            _indexChangedDuringScan?.Add(key);
        }
    }

    // Called right after a read's last use reaches the sidecar; the trim drops the least recently used first.
    private void TrackUsed(string key, DateTimeOffset lastAccessAt)
    {
        lock (_indexLock)
        {
            if (_index is null || _index.Touch(key, lastAccessAt)) return;
            // The count may have read this sidecar before the update; it takes the later time when it lands.
            if (_indexUsedDuringScan is { } used && (!used.TryGetValue(key, out var seen) || seen < lastAccessAt))
                used[key] = lastAccessAt;
        }
    }

    // Called once an entry's payload is gone; the index never holds an entry without one.
    private void TrackRemoved(string key)
    {
        lock (_indexLock)
        {
            if (_index is null) return;
            _index.Remove(key);
            _indexChangedDuringScan?.Add(key);
        }
    }

    // After a change the entries cannot follow one by one; the next read or trim counts the folder again.
    private void ResetIndex()
    {
        lock (_indexLock) ForgetIndex();
    }

    private void ForgetIndex()
    {
        _indexGeneration++;
        _index = null;
        _indexChangedDuringScan = null;
        _indexUsedDuringScan = null;
        _indexScan = null;
        _indexReady = false;
    }

    private readonly record struct IndexEntry(
        long PayloadBytes,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset LastAccessAt,
        ApplicationCacheCategory Category)
    {
        public static IndexEntry For(string key, long payloadBytes, DateTimeOffset? expiresAt, DateTimeOffset lastAccessAt) =>
            new(Math.Max(0, payloadBytes), expiresAt, lastAccessAt, ApplicationCachePolicyRegistry.Classify(key));
    }

    /// <summary>Entries by key with running totals; in memory only, guarded by its owner.</summary>
    private sealed class EntryIndex
    {
        // A full cache passes its limits by one entry on most writes, so the trim finds the oldest entry by a pass
        // over the index this many times before it sorts the whole index instead.
        private const int OldestEntryPasses = 16;
        // Of a kind with many entries, one in this many is dropped at once, so it isn't sorted again on the next write.
        private const int LargeCategory = 1_000, SpareShare = 50;
        private readonly Dictionary<string, IndexEntry> _entries = new(StringComparer.Ordinal);
        private readonly Dictionary<ApplicationCacheCategory, (int Entries, long Bytes)> _categories = [];
        private long _bytes;

        public IReadOnlyDictionary<string, IndexEntry> Entries => _entries;

        public void Set(string key, IndexEntry entry)
        {
            Remove(key);
            _entries[key] = entry;
            Count(entry, 1);
        }

        public void Remove(string key)
        {
            if (_entries.Remove(key, out var old)) Count(old, -1);
        }

        public bool Touch(string key, DateTimeOffset lastAccessAt)
        {
            if (!_entries.TryGetValue(key, out var entry)) return false;
            _entries[key] = entry with { LastAccessAt = lastAccessAt };
            return true;
        }

        /// <summary>
        /// The entries over the quota, in the order the cache has always dropped them: least recently used first
        /// (then by key), each category down to its own limits, then the whole cache down to its size.
        /// </summary>
        public List<string> Overflow(
            Func<ApplicationCacheCategory, ApplicationCacheCategoryPolicy> policyFor,
            long maximumBytes)
        {
            var dropped = new List<string>();
            var droppedKeys = new HashSet<string>(StringComparer.Ordinal);
            var entries = _entries.Count;
            var bytes = _bytes;
            foreach (var (category, totals) in _categories)
            {
                var policy = policyFor(category);
                var (left, leftBytes) = totals;
                if (left <= policy.MaximumEntries && leftBytes <= policy.MaximumBytes) continue;
                var (keep, keepBytes) = left < LargeCategory ? (policy.MaximumEntries, policy.MaximumBytes)
                    : (policy.MaximumEntries - policy.MaximumEntries / SpareShare, policy.MaximumBytes - policy.MaximumBytes / SpareShare);
                foreach (var (key, entry) in LeastRecentlyUsed(_entries.Where(item => item.Value.Category == category)))
                {
                    if (left <= keep && leftBytes <= keepBytes) break;
                    Drop(key, entry);
                    left--;
                    leftBytes -= entry.PayloadBytes;
                }
            }

            for (var pass = 0; OverAll() && pass < OldestEntryPasses && entries > 0; pass++)
            {
                var (key, entry) = Oldest();
                Drop(key, entry);
            }

            if (OverAll())
                foreach (var (key, entry) in LeastRecentlyUsed(_entries.Where(item => !droppedKeys.Contains(item.Key))))
                {
                    if (!OverAll()) break;
                    Drop(key, entry);
                }

            return dropped;

            bool OverAll() => bytes > maximumBytes;

            void Drop(string key, IndexEntry entry)
            {
                dropped.Add(key);
                droppedKeys.Add(key);
                entries--;
                bytes -= entry.PayloadBytes;
            }

            KeyValuePair<string, IndexEntry> Oldest()
            {
                KeyValuePair<string, IndexEntry>? oldest = null;
                foreach (var item in _entries)
                {
                    if (droppedKeys.Contains(item.Key)) continue;
                    if (oldest is not { } current ||
                        item.Value.LastAccessAt < current.Value.LastAccessAt ||
                        (item.Value.LastAccessAt == current.Value.LastAccessAt &&
                         string.CompareOrdinal(item.Key, current.Key) < 0))
                        oldest = item;
                }

                return oldest!.Value;
            }
        }

        private static IEnumerable<KeyValuePair<string, IndexEntry>> LeastRecentlyUsed(
            IEnumerable<KeyValuePair<string, IndexEntry>> entries) =>
            entries.OrderBy(item => item.Value.LastAccessAt).ThenBy(item => item.Key, StringComparer.Ordinal);

        private void Count(IndexEntry entry, int sign)
        {
            var (entries, bytes) = _categories.GetValueOrDefault(entry.Category);
            entries += sign;
            bytes += sign * entry.PayloadBytes;
            if (entries == 0) _categories.Remove(entry.Category);
            else _categories[entry.Category] = (entries, bytes);
            _bytes += sign * entry.PayloadBytes;
        }
    }
}
