using System.Net;
using allstarr.Core.ListeningHistory;
using allstarr.Providers.Contracts;

namespace allstarr.Tests;

public sealed class ListeningServicePacingTests
{
    private const string LastFm = "https://ws.audioscrobbler.com/2.0/";
    private const string ListenBrainz = "https://api.listenbrainz.org/1/submit-listens";
    private readonly ManualTimeProvider clock = new();
    private readonly Service service = new();
    private readonly ListeningServicePace pace;

    public ListeningServicePacingTests() => pace = new(clock);

    // Every part of Allstarr has a client of its own; only the pace is shared.
    private HttpClient Client() => new(new ListeningServicePacingHandler(pace) { InnerHandler = service });

    [Fact]
    public async Task ARefusalHoldsBackEveryCallerOfThatServiceOnly()
    {
        using HttpClient tags = Client(), scrobbles = Client();
        service.Answers.Enqueue(Refusal(TimeSpan.FromSeconds(60)));
        using var refused = await tags.GetAsync(LastFm);

        using var waiting = ProviderRequestPriority.SomebodyWaits();
        clock.Advance(TimeSpan.FromSeconds(20));
        using var held = await scrobbles.GetAsync(LastFm);
        using var other = await scrobbles.GetAsync(ListenBrainz);

        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(40), held.Headers.RetryAfter!.Delta);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal([LastFm, ListenBrainz], service.Asked);

        clock.Advance(TimeSpan.FromSeconds(40));
        using var after = await scrobbles.GetAsync(LastFm);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task AScrobbleGoesBeforeWaitingBackgroundRequests()
    {
        using var client = Client();
        using var first = await client.GetAsync(LastFm);
        var background = client.GetAsync(LastFm + "?background");
        Assert.Equal(TimeSpan.FromMilliseconds(250), await clock.NextTimerAsync());

        using (ProviderRequestPriority.SomebodyWaits()) (await client.GetAsync(LastFm + "?scrobble")).Dispose();
        Assert.False(background.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(TimeSpan.FromMilliseconds(250), await clock.NextTimerAsync());
        clock.Advance(TimeSpan.FromMilliseconds(250));
        using var last = await background;
        Assert.Equal([LastFm, LastFm + "?scrobble", LastFm + "?background"], service.Asked);
    }

    [Fact]
    public async Task BackgroundWorkLeavesTheLastRequestsOfAListenBrainzWindow()
    {
        using var client = Client();
        service.Answers.Enqueue(Allowance(remaining: 5, resetIn: 8));
        using var first = await client.GetAsync(ListenBrainz);

        using var background = await client.GetAsync(ListenBrainz);
        Assert.Equal(TimeSpan.FromSeconds(8), background.Headers.RetryAfter!.Delta);

        using var waiting = ProviderRequestPriority.SomebodyWaits();
        using var scrobble = await client.GetAsync(ListenBrainz);
        Assert.Equal(HttpStatusCode.OK, scrobble.StatusCode);
    }

    [Fact]
    public async Task NobodyAsksListenBrainzWhenItsWindowIsUsedUp()
    {
        using var client = Client();
        using var waiting = ProviderRequestPriority.SomebodyWaits();
        service.Answers.Enqueue(Allowance(remaining: 0, resetIn: 8));
        using var last = await client.GetAsync(ListenBrainz);

        using var held = await client.GetAsync(ListenBrainz);

        Assert.Equal(TimeSpan.FromSeconds(8), held.Headers.RetryAfter!.Delta);
        Assert.Single(service.Asked);
    }

    private static HttpResponseMessage Refusal(TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new(retryAfter);
        return response;
    }

    private static HttpResponseMessage Allowance(int remaining, int resetIn)
    {
        var response = new HttpResponseMessage();
        response.Headers.Add("X-RateLimit-Remaining", remaining.ToString());
        response.Headers.Add("X-RateLimit-Reset-In", resetIn.ToString());
        return response;
    }

    private sealed class Service : HttpMessageHandler
    {
        public Queue<HttpResponseMessage> Answers { get; } = new();
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Answers.TryDequeue(out var answer) ? answer : new HttpResponseMessage());
        }
    }
}
