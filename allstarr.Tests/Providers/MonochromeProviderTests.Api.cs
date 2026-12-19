using System.Net;
using System.Text;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Monochrome;

namespace allstarr.Tests.Providers;

// Recorded response shapes from the moved Monochrome API, with invented ids.
public sealed partial class MonochromeProviderTests
{
    private const string MovedSearchBody = """
        {"artists":[],"playlists":[],"releases":[],"topResults":[],"tracks":[
        {"artistIds":["100000000000000001"],"artistNames":["Daft Punk"],"artwork":"https://apiv2.monochrome.st/default/proxy/mi/100000000000000002-1A01.jpg",
        "duration":320357,"explicit":false,"id":"100000000000000003","isrc":"GBDUW0000053","playable":true,
        "releaseId":"100000000000000002","title":"One More Time","trackId":"100000000000000003"},
        {"artistIds":["100000000000000001"],"artistNames":["Daft Punk"],"artwork":"https://apiv2.monochrome.st/default/proxy/mi/100000000000000004-1A01.jpg",
        "duration":320293,"explicit":false,"id":"100000000000000005","isrc":"GBDUW0000050","playable":true,
        "releaseId":"100000000000000004","title":"One More Time","trackId":"100000000000000005"}]}
        """;

    [Fact]
    public async Task RecordingLookup_ReadsTheMovedApiSearch()
    {
        var calls = 0;
        using var http = Client(request =>
        {
            calls++;
            Assert.Equal("https://apiv2.monochrome.st/default/search/tracks?q=Daft%20Punk%20One%20More%20Time&limit=6",
                request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.OK) { Content = new StringContent(MovedSearchBody, Encoding.UTF8, "application/json") };
        });
        var result = await new MonochromeStreamingCapabilityAdapter(http).ResolveRecordingAsync(Context(),
            new("sample", "One More Time", ["Daft Punk"], "GBDUW0000053", 320357, new Dictionary<string, string>()),
            ProviderAudioQuality.Lossless);
        Assert.Equal(1, calls);
        Assert.Equal("100000000000000003", result.RequireValue().TrackId!.Value);
    }

    [Fact]
    public async Task Stream_IdSavedBeforeTheMovePlaysUnchangedFromTheNewRoot()
    {
        // The old host answers /track/<id> with a 308 to /default/track/<same id>, so saved matches and playlist
        // entries keep their ids and need no new match.
        using var http = Client(request =>
        {
            Assert.Equal($"https://apiv2.monochrome.st/default/track/{TrackId}", request.RequestUri!.AbsoluteUri);
            return Audio();
        });
        var lease = (await new MonochromeStreamingCapabilityAdapter(http).GetStreamLeaseAsync(Context(), Request())).RequireValue();
        Assert.Equal($"https://apiv2.monochrome.st/default/track/{TrackId}", lease.ProtectedSourceUri.AbsoluteUri);
    }

    [Fact]
    public async Task Stream_FollowsThePermanentRedirectFromTheOldHost()
    {
        var seen = new List<string>();
        using var http = Client(request =>
        {
            seen.Add(request.RequestUri!.AbsoluteUri);
            if (seen.Count > 1) return Audio();
            var moved = new HttpResponseMessage(HttpStatusCode.PermanentRedirect);
            moved.Headers.Location = new Uri($"https://tracks.monochrome.st/track/{TrackId}");
            return moved;
        });
        var outcome = await new MonochromeStreamingCapabilityAdapter(http).GetStreamLeaseAsync(Context(), Request());
        Assert.True(outcome.IsSuccess);
        Assert.Equal($"https://tracks.monochrome.st/track/{TrackId}", seen[1]);
    }

    [Fact]
    public async Task Health_ReportsAnotherMoveAsAContractChangeAfterOneRequest()
    {
        var calls = 0;
        using var http = Client(request =>
        {
            calls++;
            var moved = new HttpResponseMessage(HttpStatusCode.PermanentRedirect);
            moved.Headers.Location = new Uri("https://next.monochrome.st" + request.RequestUri!.PathAndQuery);
            return moved;
        });
        var result = (await new MonochromeHealthCapabilityAdapter(new(http))
            .ProbeAsync(Context(), new(ProviderCapabilityKind.Streaming))).RequireValue();
        Assert.Equal(ProviderProbeStatus.Unavailable, result.Status);
        Assert.Equal("provider-contract-changed", result.SafeCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Health_ReportsTheBrowserCheckInsteadOfATransientFailure()
    {
        var streams = 0;
        using var http = Client(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/default/search/tracks")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                    { tracks = allstarr.Core.Providers.ProviderDiagnosticSamples.Recordings("monochrome").Select(sample => new { id = TrackId, isrc = sample.Isrc }) }))
                };
            streams++;
            return new(HttpStatusCode.Unauthorized)
            { Content = new StringContent("""{"error":"SESSION_REQUIRED"}""", Encoding.UTF8, "application/json") };
        });
        var result = (await new MonochromeHealthCapabilityAdapter(new(http))
            .ProbeAsync(Context(), new(ProviderCapabilityKind.Streaming))).RequireValue();
        Assert.Equal(ProviderProbeStatus.Unavailable, result.Status);
        Assert.Equal(ProviderError.BrowserCheckRequiredCode, result.SafeCode);
        Assert.Equal(1, streams);
        Assert.Equal(ProviderError.BrowserCheckRequiredCode, allstarr.Core.Providers.ProviderCheckHistory.SafeReasonCode(result.SafeCode));
    }

    [Theory]
    [InlineData("""{"results":[]}""")]
    [InlineData("{")]
    public async Task RecordingLookup_ReportsAChangedResponseShapeAsAContractChange(string body)
    {
        using var http = Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        var result = await new MonochromeStreamingCapabilityAdapter(http).ResolveRecordingAsync(Context(),
            new("sample", "One More Time", ["Daft Punk"], "GBDUW0000053", null, new Dictionary<string, string>()), ProviderAudioQuality.Any);
        Assert.Equal("provider-contract-changed", result.Error!.Code);
    }
}
