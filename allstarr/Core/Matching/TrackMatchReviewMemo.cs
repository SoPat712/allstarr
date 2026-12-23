using System.Collections.Concurrent;
using allstarr.Core.Operations;

namespace allstarr.Core.Matching;

// The Matches page lists every reviewed song: building those rows reads thousands of snapshots, decisions and library
// songs and takes a second or more on a large household. Paging, sorting and switching filters all reuse the same rows,
// so they are kept while the revision of everything they read is unchanged. A few minutes' limit covers anything a
// revision can't see. Requests that arrive together (the page and the next page fetched ahead) share one build.
public sealed class TrackMatchReviewMemo(IPlatformClock clock) : IQuietMemoryHolder
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int MaxEntries = 8;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed record Entry(string Revision, DateTimeOffset Expires, Lazy<Task<object>> Rows);

    bool IQuietMemoryHolder.LetGo()
    {
        DropExpired(clock.UtcNow);
        return false;
    }

    private void DropExpired(DateTimeOffset now)
    {
        foreach (var stale in _entries.Where(item => item.Value.Expires <= now).ToArray()) _entries.TryRemove(stale);
    }

    internal async Task<T> GetAsync<T>(string key, string revision, Func<Task<T>> build, CancellationToken cancellationToken)
        where T : class
    {
        while (true)
        {
            var now = clock.UtcNow;
            if (_entries.TryGetValue(key, out var saved) && saved.Revision == revision && saved.Expires > now &&
                !(saved.Rows.IsValueCreated && (saved.Rows.Value.IsFaulted || saved.Rows.Value.IsCanceled)))
            {
                // A build started by another request reads through that request's scope; if that request ends first
                // the build fails, and this request builds its own instead of failing too.
                try { return (T)await saved.Rows.Value.WaitAsync(cancellationToken); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested &&
                    (saved.Rows.Value.IsFaulted || saved.Rows.Value.IsCanceled))
                {
                    continue;
                }
            }
            if (saved == null && _entries.Count >= MaxEntries)
            {
                DropExpired(now);
                if (_entries.Count >= MaxEntries) _entries.Clear();
            }
            // The shared build doesn't stop when the request that started it goes away; the next request reuses it.
            var created = new Entry(revision, now.Add(Lifetime), new(() => Task.Run(async () => (object)await build(), CancellationToken.None),
                LazyThreadSafetyMode.ExecutionAndPublication));
            if (!(saved == null ? _entries.TryAdd(key, created) : _entries.TryUpdate(key, created, saved))) continue;
            try { return (T)await created.Rows.Value.WaitAsync(cancellationToken); }
            catch (Exception) when (created.Rows.Value.IsFaulted || created.Rows.Value.IsCanceled)
            {
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, created));
                throw;
            }
        }
    }
}
