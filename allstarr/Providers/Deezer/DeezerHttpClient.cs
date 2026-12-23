using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using allstarr.Core.Capabilities;

namespace allstarr.Core.Providers.Deezer;

// Adapted from V1ck3s/octo-fiesta, revision 6841a2ea9c227b212157d81acc4aafa5965419b2.
// Modified 2026-10-08; see docs/architecture/reference-projects.md#deezer-implementation-notice.

/// <summary>
/// Keeps the requests to each of Deezer's hosts within its limit and bounds retries for transient provider throttling.
/// Deezer takes 50 requests in five seconds on its public API. Background work sends them evenly and leaves room; what a
/// listener waits for (a search, a page) uses more of that room at once, and a play has some no search can use up.
/// </summary>
public sealed class DeezerHttpClient
{
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
    private static readonly TimeSpan RetryWaitBudget = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private readonly HttpClient _http;
    private readonly TimeSpan _requestInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<string, Lane> _lanes = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Lane
    {
        private readonly Queue<DateTimeOffset> _sent = new();
        private DateTimeOffset? _last;

        // One request of a kind waits for its turn at a time, so none waits behind a kind that matters less.
        public Turns Background { get; } = new(20);
        public Turns Browsing { get; } = new(35);
        public Turns Plays { get; } = new(45);

        /// <summary>How long a request has to wait before it may go; zero when it goes now and is counted.</summary>
        public TimeSpan TakeTurn(int most, TimeSpan spacing, DateTimeOffset now)
        {
            lock (_sent)
            {
                while (_sent.TryPeek(out var oldest) && now - oldest >= Window) _sent.Dequeue();
                var wait = _last is { } last ? spacing - (now - last) : TimeSpan.Zero;
                if (_sent.Count >= most)
                {
                    var room = Window - (now - _sent.ElementAt(_sent.Count - most));
                    if (room > wait) wait = room;
                }
                if (wait > TimeSpan.Zero) return wait;
                _sent.Enqueue(now);
                _last = now;
                return TimeSpan.Zero;
            }
        }
    }

    /// <param name="Most">The requests a host may have had in the last five seconds, of any kind, for one of these to go.</param>
    private sealed record Turns(int Most)
    {
        public SemaphoreSlim Next { get; } = new(1, 1);
    }

    public DeezerHttpClient(
        HttpClient http,
        int minRequestIntervalMs = 200,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentOutOfRangeException.ThrowIfNegative(minRequestIntervalMs);
        _http = http;
        _requestInterval = TimeSpan.FromMilliseconds(minRequestIntervalMs);
        _delay = delay ?? Task.Delay;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public Task<HttpResponseMessage> GetAsync(string url, CancellationToken cancellationToken, bool urgent = false) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken, urgent);

    public async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken,
        bool urgent = false)
    {
        ArgumentNullException.ThrowIfNull(requestFactory);
        var waited = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await SendOnceAsync(requestFactory, urgent, cancellationToken);
            bool quotaError;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                quotaError = response.StatusCode == HttpStatusCode.OK &&
                    await IsQuotaErrorAsync(response, cancellationToken);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            var transient = quotaError || response.StatusCode == HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500;
            if (!transient) return response;

            if (attempt >= RetryDelays.Length)
            {
                if (!quotaError) return response;
                response.Dispose();
                throw Throttled();
            }

            var delay = RetryDelays[attempt];
            var retryAfter = response.Headers.RetryAfter;
            var requestedDelay = retryAfter?.Delta ??
                (retryAfter?.Date is { } date ? date - _utcNow() : TimeSpan.Zero);
            if (requestedDelay > delay) delay = requestedDelay;
            response.Dispose();
            if (delay > RetryWaitBudget - waited) throw Throttled();
            await _delay(delay, cancellationToken);
            waited += delay;
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<HttpRequestMessage> requestFactory,
        bool urgent,
        CancellationToken cancellationToken)
    {
        using var request = requestFactory();
        var lane = _lanes.GetOrAdd(request.RequestUri?.Host ?? string.Empty, _ => new());
        var background = ProviderRequestPriority.IsBackground;
        var turns = urgent ? lane.Plays : background ? lane.Background : lane.Browsing;
        await turns.Next.WaitAsync(cancellationToken);
        try
        {
            while (lane.TakeTurn(turns.Most, background ? _requestInterval : TimeSpan.Zero, _utcNow()) is var wait && wait > TimeSpan.Zero)
                await _delay(wait, cancellationToken);
        }
        finally
        {
            turns.Next.Release();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static async Task<bool> IsQuotaErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var value) && value == 4;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static HttpRequestException Throttled() =>
        new("Deezer request is temporarily rate limited.", null, HttpStatusCode.TooManyRequests);
}
