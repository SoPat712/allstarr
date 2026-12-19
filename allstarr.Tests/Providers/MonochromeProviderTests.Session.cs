using System.Net;
using System.Text;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Monochrome;

namespace allstarr.Tests.Providers;

public sealed partial class MonochromeProviderTests
{
    [Fact]
    public async Task Stream_SendsThePlaybackSessionOnTheWireButNotInTheLease()
    {
        var sessions = new FixtureSessions("fixture-session-0123456789+/=");
        var seen = new List<string>();
        using var http = Client(request =>
        {
            seen.Add(request.RequestUri!.AbsoluteUri);
            return Audio();
        });
        var lease = (await new MonochromeStreamingCapabilityAdapter(http, null, sessions).GetStreamLeaseAsync(Context(), Request())).RequireValue();
        using var outbound = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        (await lease.ProtectedResponseFactory!(outbound, CancellationToken.None)).Dispose();

        Assert.Equal($"https://apiv2.monochrome.st/default/track/{TrackId}", lease.ProtectedSourceUri.AbsoluteUri);
        Assert.Equal(2, seen.Count);
        Assert.All(seen, uri => Assert.Equal(
            $"https://apiv2.monochrome.st/default/track/{TrackId}?s=fixture-session-0123456789%2B%2F%3D", uri));
        Assert.Empty(sessions.Rejected);
    }

    [Fact]
    public async Task Stream_ThatAsksForASessionReportsTheBrowserCheckAndQueuesOne()
    {
        var sessions = new FixtureSessions("fixture-session-0123456789");
        using var http = Client(_ => new(HttpStatusCode.Unauthorized)
        { Content = new StringContent("""{"error":"SESSION_REQUIRED"}""", Encoding.UTF8, "application/json") });

        var outcome = await new MonochromeStreamingCapabilityAdapter(http, null, sessions).GetStreamLeaseAsync(Context(), Request());

        Assert.Equal(ProviderError.BrowserCheckRequiredCode, outcome.Error!.Code);
        Assert.Equal(["fixture-session-0123456789"], sessions.Rejected);
    }

    [Fact]
    public void Session_ReplacesOneAlreadyOnARedirectTarget()
    {
        var uri = MonochromeStreamingCapabilityAdapter.WithSession(new($"https://apiv2.monochrome.st/default/track/{TrackId}?q=lossless&s=old"), "new-session-value");
        Assert.Equal($"https://apiv2.monochrome.st/default/track/{TrackId}?q=lossless&s=new-session-value", uri.AbsoluteUri);
    }

    private sealed class FixtureSessions(string? session) : IMonochromeSessionSource
    {
        public List<string?> Rejected { get; } = [];
        public ValueTask<string?> CurrentAsync(CancellationToken cancellationToken) => ValueTask.FromResult(session);
        public Task RejectedAsync(string? rejected, CancellationToken cancellationToken)
        {
            Rejected.Add(rejected);
            return Task.CompletedTask;
        }
    }
}
