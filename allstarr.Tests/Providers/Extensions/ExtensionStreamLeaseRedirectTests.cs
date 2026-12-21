using System.Net;
using allstarr.Core.Extensions;
using allstarr.Core.Capabilities;
using allstarr.Services.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

/// <summary>
/// An extension's stream link is opened by the server, so each redirect must stay on an origin the extension was
/// approved for, the same as every other request an extension makes.
/// </summary>
public sealed class ExtensionStreamLeaseRedirectTests
{
    private const string Manifest = """
        {"id":"stream-redirect","displayName":"Redirect","version":"1.0.0","sdkVersion":"1","entryPoint":"index.js",
         "capabilities":[{"kind":"Streaming","hooks":["getStreamLease","probeStream"],"accountScopes":[],"accountRequired":false}],
         "permissions":[]}
        """;
    private const string Script = """
        registerExtension({
          getStreamLease:function(request){
            return {leaseId:'lease',sourceUri:'https://media.example.test/track',expiresAt:new Date(Date.now()+60000).toISOString(),
              supportsByteRanges:true,supportsSeeking:true,retryBehavior:'DoNotRetry',
              media:{mimeType:'audio/flac',container:'flac',codec:'flac'}};
          },
          probeStream:function(){ return {available:true,observedAt:new Date().toISOString()}; }
        });
        """;

    [Theory]
    [InlineData("https://cdn.example.test/track", true)]
    [InlineData("https://elsewhere.example.test/track", false)]
    [InlineData("https://10.0.0.5/track", false)]
    [InlineData("http://media.example.test/track", false)]
    public async Task StreamRedirects_StayOnApprovedOrigins(string location, bool followed)
    {
        var handler = new RedirectHandler(location);
        var lease = await LeaseAsync(handler);

        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 3);
        var factory = Assert.IsType<ProviderStreamResponseFactory>(lease.ProtectedResponseFactory);
        if (!followed)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => factory(request, CancellationToken.None));
            Assert.Equal(["https://media.example.test/track"], handler.Requested);
            return;
        }

        using var response = await factory(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(["https://media.example.test/track", location], handler.Requested);
        Assert.All(handler.Ranges, range => Assert.Equal("bytes=0-3", range));
    }

    private static async Task<ProviderStreamLease> LeaseAsync(HttpMessageHandler handler)
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-stream-redirect", Guid.NewGuid().ToString("N"));
        var manifest = ExtensionSdkV1.ParseManifest(Manifest);
        var sandbox = new ExtensionSandbox(root, Manifest, Script, new Factory(handler), NullLogger.Instance,
            new ExtensionRuntimePermissionSet(new HashSet<string>(["https://media.example.test/", "https://cdn.example.test/"]),
                new HashSet<string>(), new HashSet<string>()), Path.Combine(root, "runtime"));
        var adapter = new ExtensionStreamingCapabilityAdapter(sandbox, manifest);
        var actor = new ProviderActorContext(ProviderActorKind.User, Guid.CreateVersion7(),
            new ProviderBackendPrincipal("jellyfin", "fixture", "user"));
        var context = new ProviderExecutionContext(actor, manifest.Id, null,
            new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, true, false, true, [manifest.Id]),
            "stream-test", "stream-test-correlation", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None, "stream-test-idempotency");
        var outcome = await adapter.GetStreamLeaseAsync(context,
            new(new ProviderExternalResourceId(manifest.Id, ProviderResourceKind.Track, "track")));
        Assert.True(outcome.IsSuccess, outcome.Error?.Kind.ToString());
        return outcome.RequireValue();
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RedirectHandler(string location) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];
        public List<string> Ranges { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.AbsoluteUri);
            Ranges.Add(request.Headers.Range?.ToString() ?? "");
            if (request.RequestUri.AbsoluteUri == "https://media.example.test/track")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request };
                redirect.Headers.Location = new Uri(location);
                return Task.FromResult(redirect);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([1, 2, 3, 4]),
                RequestMessage = request
            });
        }
    }
}
