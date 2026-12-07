using System.Collections.Concurrent;
using System.Net;
using System.Text;
using allstarr.Core.Configuration;

namespace allstarr.Tests;

public sealed class BackendDiscoveryTests
{
    // A Docker route table whose default route points at 192.0.2.1 (printed little-endian by the kernel).
    private const string RouteTable = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n" +
        "eth0\t00000000\t010200C0\t0003\t0\t0\t0\t00000000\t0\t0\t0\n" +
        "eth0\t000200C0\t00000000\t0001\t0\t0\t0\t00FFFFFF\t0\t0\t0\n";

    [Fact]
    public async Task SetupFindsJellyfinAndSubsonicServersAtTheUsualDockerAddresses()
    {
        var handler = new FakeServers(new()
        {
            ["http://jellyfin:8096/System/Info/Public"] = (HttpStatusCode.OK,
                "{\"LocalAddress\":\"http://192.0.2.5:8096\",\"ServerName\":\"Living room\",\"Version\":\"10.11.2\",\"ProductName\":\"Jellyfin Server\",\"Id\":\"fixture\"}"),
            // Navidrome answers an unauthenticated ping with an error that still names the server.
            ["http://navidrome:4533/rest/ping.view"] = (HttpStatusCode.OK,
                "{\"subsonic-response\":{\"status\":\"failed\",\"version\":\"1.16.1\",\"type\":\"navidrome\",\"serverVersion\":\"0.58.0\",\"openSubsonic\":true,\"error\":{\"code\":10,\"message\":\"Missing required parameter\"}}}"),
            // Emby shares the address shape but is not a supported media server.
            ["http://host.docker.internal:8096/System/Info/Public"] = (HttpStatusCode.OK,
                "{\"ServerName\":\"Other\",\"Version\":\"4.9\",\"ProductName\":\"Emby Server\"}"),
            ["http://192.0.2.1:4747/rest/ping.view"] = (HttpStatusCode.OK, "<html>not a music server</html>")
        });
        var discovery = new BackendDiscovery(new Factory(handler), () => RouteTable);

        var found = await discovery.FindAsync(default);

        Assert.Equal(2, found.Count);
        var jellyfin = Assert.Single(found, item => item.Backend == "Jellyfin");
        Assert.Equal(new BackendCandidate("Jellyfin", "http://jellyfin:8096", "Jellyfin Server", "10.11.2", "Living room", false), jellyfin);
        var subsonic = Assert.Single(found, item => item.Backend == "Subsonic");
        Assert.Equal(new BackendCandidate("Subsonic", "http://navidrome:4533", "navidrome", "0.58.0", null, true), subsonic);
        Assert.Contains("https://jellyfin:8920/System/Info/Public", handler.Requested);
    }

    [Fact]
    public async Task DiscoveryProbesOnlyTheFixedListOfHostsAndPorts()
    {
        var handler = new FakeServers(new());
        await new BackendDiscovery(new Factory(handler), () => RouteTable).FindAsync(default);
        var authorities = handler.Requested.Select(url => new Uri(url).Authority).Distinct().ToHashSet();
        var expected = new[] { "jellyfin", "navidrome", "gonic", "host.docker.internal", "192.0.2.1" }
            .SelectMany(host => new[] { 8096, 8920, 4533, 4747 }.Select(port => $"{host}:{port}")).ToHashSet();
        Assert.Equal(expected, authorities);
        Assert.Equal(40, handler.Requested.Count);
    }

    [Fact]
    public async Task RepeatedDiscoveryWithinHalfAMinuteReusesTheLastSweep()
    {
        var handler = new FakeServers(new());
        var discovery = new BackendDiscovery(new Factory(handler), () => null);
        await discovery.FindAsync(default);
        var first = handler.Requested.Count;
        await discovery.FindAsync(default);
        Assert.Equal(first, handler.Requested.Count);
        Assert.Equal(32, first);
    }

    [Theory]
    [InlineData(RouteTable, "192.0.2.1")]
    [InlineData("Iface\tDestination\tGateway\neth0\t000200C0\t00000000\n", null)]
    [InlineData("", null)]
    public void DefaultGatewayIsReadFromTheRouteTable(string table, string? expected) =>
        Assert.Equal(expected, BackendDiscovery.DefaultGateway(table));

    private sealed class FakeServers(Dictionary<string, (HttpStatusCode Status, string Body)> answers) : HttpMessageHandler
    {
        public ConcurrentBag<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
            Requested.Add(url);
            if (!answers.TryGetValue(url, out var answer))
                throw new HttpRequestException("Name or service not known");
            return Task.FromResult(new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
