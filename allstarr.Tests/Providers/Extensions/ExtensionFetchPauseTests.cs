using allstarr.Providers.Extensions;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class ExtensionFetchPauseTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("allstarr-fetch-pause-").FullName;
    private readonly ManualTimeProvider clock = new(DateTimeOffset.UtcNow);
    private readonly Service service = new();
    private readonly ExtensionHostBridge bridge;

    public ExtensionFetchPauseTests() => bridge = new(root, new TestHttpClientFactory(service), NullLogger.Instance,
        new ExtensionRuntimePermissionSet(new HashSet<string>(["https://api.example.test/"]), new HashSet<string>(), new HashSet<string>()),
        extensionId: "fixture", timeProvider: clock);

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void AWrongRequestNeverPausesTheSource()
    {
        service.Status = HttpStatusCode.BadRequest;
        for (var request = 0; request < 8; request++) Ask();
        Assert.Equal(8, service.Requests);
    }

    [Fact]
    public void AFailureThatArrivesDuringThePauseDoesNotLengthenIt()
    {
        // The first request is still on its way while the others fail and the pause begins.
        service.WhileAnswering = () =>
        {
            service.WhileAnswering = null;
            while (Ask() == 0) { }
            clock.Advance(TimeSpan.FromMinutes(2));
        };
        Ask();
        Assert.Equal(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(Ask()));
    }

    [Fact]
    public void APauseSoonAfterAnotherIsLongerAndALaterOneStartsOver()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), FailUntilPaused());
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(10), FailUntilPaused());
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.FromMinutes(20), FailUntilPaused());
        clock.Advance(TimeSpan.FromMinutes(20));
        // An answer in between, or a quiet while, and the source has recovered.
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(TimeSpan.FromMinutes(5), FailUntilPaused());
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public void AWaitTheServiceNamesIsKept(HttpStatusCode status)
    {
        service.Status = status;
        service.RetryAfter = TimeSpan.FromMinutes(12);
        Ask();
        Assert.Equal(TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(Ask()));
        clock.Advance(TimeSpan.FromMinutes(12));
        // Never past the longest pause there is.
        service.RetryAfter = TimeSpan.FromHours(9);
        Ask();
        Assert.Equal(TimeSpan.FromHours(1), TimeSpan.FromSeconds(Ask()));
        Assert.Equal(2, service.Requests);
    }

    [Fact]
    public void ARefusalWithoutAWaitPausesLongerUntilTheServiceAnswers()
    {
        service.Status = HttpStatusCode.TooManyRequests;
        foreach (var seconds in new[] { 30, 60, 120, 240, 300, 300 })
        {
            Ask();
            Assert.Equal(seconds, Ask());
            clock.Advance(TimeSpan.FromSeconds(seconds));
        }

        service.Status = HttpStatusCode.OK;
        Assert.Equal(0, Ask());
        service.Status = HttpStatusCode.TooManyRequests;
        Ask();
        Assert.Equal(30, Ask());
    }

    private TimeSpan FailUntilPaused()
    {
        for (var request = 0; request < 10; request++)
            if (Ask() is > 0 and var wait) return TimeSpan.FromSeconds(wait);
        throw new InvalidOperationException("The source was never paused.");
    }

    // The seconds a pause has left, or none when the request went out.
    private int Ask()
    {
        using var answer = JsonDocument.Parse(JsonSerializer.Serialize(bridge.HttpRequest("GET", "https://api.example.test/songs", null, null)));
        return answer.RootElement.TryGetProperty("retryAfterSeconds", out var seconds) ? seconds.GetInt32() : 0;
    }

    private sealed class Service : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.BadGateway;
        public TimeSpan? RetryAfter { get; set; }
        public Action? WhileAnswering { get; set; }
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            WhileAnswering?.Invoke();
            var response = new HttpResponseMessage(Status) { Content = new StringContent(""), RequestMessage = request };
            if (RetryAfter is { } wait) response.Headers.RetryAfter = new(wait);
            return Task.FromResult(response);
        }
    }
}
