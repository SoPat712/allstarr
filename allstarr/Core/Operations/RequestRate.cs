namespace allstarr.Core.Operations;

/// <summary>Spaces the requests of everything that shares it, and holds back a host that asked to be left alone.</summary>
internal sealed class RequestRate(TimeProvider clock, TimeSpan interval)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset next;
    internal DateTimeOffset UtcNow => clock.GetUtcNow();

    /// <summary>
    /// Waits for a turn and answers zero. Once the wait would take more than <paramref name="longest"/> in all, it stops
    /// waiting and answers the time left.
    /// </summary>
    /// <param name="ahead">Goes before requests waiting for their turn; only a host's own pause holds it back.</param>
    internal async Task<TimeSpan> AcquireAsync(string host, CancellationToken token, bool ahead = false, TimeSpan? longest = null)
    {
        var started = clock.GetUtcNow();
        while (true)
        {
            TimeSpan delay, waited;
            await gate.WaitAsync(token);
            try
            {
                var now = clock.GetUtcNow();
                waited = now - started;
                var allowed = retryAfter.GetValueOrDefault(host);
                if (!ahead && next > allowed) allowed = next;
                delay = allowed - now;
                if (delay <= TimeSpan.Zero)
                {
                    // One that went ahead still counts, so those waiting make room for it.
                    next = (next > now ? next : now) + interval;
                    return TimeSpan.Zero;
                }
            }
            finally { gate.Release(); }
            if (waited + delay > longest) return delay;
            await Task.Delay(delay, clock, token);
        }
    }

    internal async Task BackoffAsync(string host, TimeSpan delay, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var until = clock.GetUtcNow() + delay;
            if (until > retryAfter.GetValueOrDefault(host)) retryAfter[host] = until;
        }
        finally { gate.Release(); }
    }

    /// <summary>Puts off the next turn without holding back a request that goes ahead.</summary>
    internal async Task PostponeAsync(TimeSpan delay, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var until = clock.GetUtcNow() + delay;
            if (until > next) next = until;
        }
        finally { gate.Release(); }
    }
}
