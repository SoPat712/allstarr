using allstarr.Core.Operations;
using System.Collections.Concurrent;

namespace allstarr.Core.Caching;

/// <summary>Lets everyone who asks for the same thing at the same time wait for one fetch.</summary>
public sealed class ApplicationCacheRequestCoalescer(ApplicationCacheActivityMetrics metrics)
{
    private readonly ConcurrentDictionary<string, SharedFetch> _running = new(StringComparer.Ordinal);

    private sealed record SharedFetch(Lazy<Task<object?>> Result, CancellationToken StartedBy);

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> fetch, CancellationToken cancellationToken)
    {
        while (true)
        {
            SharedFetch mine = null!;
            mine = new(new(async () =>
            {
                try { return await fetch(); }
                finally { _running.TryRemove(new KeyValuePair<string, SharedFetch>(key, mine)); }
            }), cancellationToken);
            var running = _running.GetOrAdd(key, mine);
            var joined = !ReferenceEquals(running, mine);
            if (joined) metrics.RecordCoalesced();

            using var wait = joined ? RequestTiming.Current?.Stage("lock") : null;
            try
            {
                return (T)(await running.Result.Value.WaitAsync(cancellationToken))!;
            }
            catch (OperationCanceledException) when (joined && running.StartedBy.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Whoever asked first left and took the fetch along, so ask again.
            }
        }
    }
}
