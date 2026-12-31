using System.Globalization;
using System.Net;
using allstarr.Core.Operations;
using allstarr.Providers.Contracts;

namespace allstarr.Core.ListeningHistory;

/// <summary>The pace of Last.fm and ListenBrainz, which count requests per address whichever part of Allstarr sends them.</summary>
internal sealed class ListeningServicePace(TimeProvider clock)
{
    // Last.fm allows about five requests a second over five minutes. Four leaves some for what somebody waits for.
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private readonly Dictionary<string, RequestRate> hosts =
        new[] { "ws.audioscrobbler.com", "api.listenbrainz.org", "labs.api.listenbrainz.org" }
            .ToDictionary(host => host, _ => new RequestRate(clock, Interval), StringComparer.OrdinalIgnoreCase);

    public RequestRate? For(string host) => hosts.GetValueOrDefault(host);
}

internal sealed class ListeningServicePacingHandler(ListeningServicePace pace) : DelegatingHandler
{
    // Shorter than every caller's timeout. A scrobble cut off while it waits here would look like one Last.fm may have
    // counted; one answered "too many requests" is known not to have been sent and is tried again.
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UnstatedPause = TimeSpan.FromSeconds(30);
    // Requests of a ListenBrainz window that background work leaves for scrobbles and open pages.
    private const int KeptBack = 5;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var host = request.RequestUri!.Host;
        if (pace.For(host) is not { } rate) return await base.SendAsync(request, token);
        var wait = await rate.AcquireAsync(host, token, ahead: !ProviderRequestPriority.IsBackground, LongestWait);
        if (wait > TimeSpan.Zero)
        {
            var refused = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
            refused.Headers.RetryAfter = new(TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds)));
            return refused;
        }
        var response = await base.SendAsync(request, token);
        await FollowAsync(rate, host, response);
        return response;
    }

    private static async Task FollowAsync(RequestRate rate, string host, HttpResponseMessage response)
    {
        TimeSpan? reset = Number(response, "X-RateLimit-Reset-In") is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            await rate.BackoffAsync(host, RetryAfterHeader.Read(response, rate.UtcNow) ?? reset ?? UnstatedPause, CancellationToken.None);
        else if (reset is { } left && Number(response, "X-RateLimit-Remaining") is { } remaining)
        {
            if (remaining == 0) await rate.BackoffAsync(host, left, CancellationToken.None);
            else await rate.PostponeAsync(left / Math.Max(1, remaining - KeptBack), CancellationToken.None);
        }
    }

    private static int? Number(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values) &&
        int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
