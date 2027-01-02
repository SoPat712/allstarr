using allstarr.Core.Operations;

namespace allstarr.Tests;

public class OutboundRequestGuardTests
{
    [Fact]
    public void TryCreateSafeHttpUri_WithPublicHttpsUrl_AllowsRequest()
    {
        var allowed = OutboundRequestGuard.TryCreateSafeHttpUri(
            "https://example.com/cover.jpg",
            out var uri,
            out var reason);

        Assert.True(allowed);
        Assert.NotNull(uri);
        Assert.Equal("https://example.com/cover.jpg", uri!.ToString());
        Assert.Equal(string.Empty, reason);
    }

    [Theory]
    [InlineData("http://localhost/test")]
    [InlineData("http://127.0.0.1/test")]
    [InlineData("http://10.0.0.5/album.png")]
    [InlineData("http://192.168.1.10/album.png")]
    [InlineData("http://100.64.0.25/path")]
    [InlineData("http://192.0.2.1/path")]
    [InlineData("http://198.51.100.1/path")]
    [InlineData("http://203.0.113.1/path")]
    [InlineData("http://[::1]/image")]
    [InlineData("http://[fd00::1]/image")]
    [InlineData("http://[2001:db8::1]/image")]
    [InlineData("http://[100::1]/image")]
    [InlineData("http://[64:ff9b::7f00:1]/image")]
    [InlineData("http://[::127.0.0.1]/image")]
    [InlineData("http://[2002:7f00:1::]/image")]
    public void TryCreateSafeHttpUri_WithLocalOrPrivateHost_BlocksRequest(string rawUrl)
    {
        var allowed = OutboundRequestGuard.TryCreateSafeHttpUri(rawUrl, out var uri, out var reason);

        Assert.False(allowed);
        Assert.Null(uri);
        Assert.NotEmpty(reason);
    }

    [Theory]
    [InlineData("ftp://example.com/file")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative/path")]
    public void TryCreateSafeHttpUri_WithInvalidSchemeOrRelativeUrl_BlocksRequest(string rawUrl)
    {
        var allowed = OutboundRequestGuard.TryCreateSafeHttpUri(rawUrl, out var uri, out var reason);

        Assert.False(allowed);
        Assert.Null(uri);
        Assert.NotEmpty(reason);
    }

    [Fact]
    public void TryCreateSafeHttpUri_WithUserInfo_BlocksRequest()
    {
        var allowed = OutboundRequestGuard.TryCreateSafeHttpUri(
            "https://user:pass@example.com/image.jpg",
            out var uri,
            out var reason);

        Assert.False(allowed);
        Assert.Null(uri);
        Assert.Contains("Userinfo", reason, StringComparison.OrdinalIgnoreCase);
    }

    // An address that names this machine (here "localhost") is refused at connect time, before any byte is sent, so
    // neither a DNS name nor a redirect can point a cover fetch or an extension at local services.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataAndExtensionClients_DoNotConnectToALocalAddressBehindAName(bool extension)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            using var client = new HttpClient(extension
                ? OutboundRequestGuard.CreateServiceHandler() : OutboundRequestGuard.CreateMetadataHandler());
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://localhost:{port}/cover.jpg"));
            Assert.Contains("local or private", error.Message + error.InnerException?.Message);
            Assert.False(listener.Pending());
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void ExtensionClient_MayUseTheServersOwnProxyAtHome()
    {
        var proxy = new System.Net.WebProxy("http://192.168.50.2:3128");

        Assert.True(OutboundRequestGuard.IsProxy(new("192.168.50.2", 3128), proxy));
        Assert.False(OutboundRequestGuard.IsProxy(new("192.168.50.2", 443), proxy));
        Assert.False(OutboundRequestGuard.IsProxy(new("192.168.50.3", 3128), proxy));
    }

    [Theory]
    [InlineData("198.18.0.7", true)]
    [InlineData("198.20.0.7", false)]
    [InlineData("192.168.50.2", false)]
    public void RouterPlaceholder_IsOnlyTheRangeNoDeviceHas(string address, bool expected) =>
        Assert.Equal(expected, OutboundRequestGuard.IsRouterPlaceholder(System.Net.IPAddress.Parse(address)));

    [Fact]
    public void MetadataClient_FollowsRedirectsOnlyThroughTheCheckedConnection()
    {
        using var handler = OutboundRequestGuard.CreateMetadataHandler();
        Assert.True(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Theory]
    [InlineData("image/png", new byte[] { 1, 2, 3 }, "image/png")]
    [InlineData("text/html", new byte[] { 0xFF, 0xD8, 0xFF, 0 }, null)]
    [InlineData("image/svg+xml", new byte[] { 60, 115, 118, 103 }, null)]
    [InlineData("application/json", new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, null)]
    [InlineData(null, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(null, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0 }, "image/png")]
    [InlineData(null, new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "image/gif")]
    [InlineData(null, new byte[] { 0x7B, 0x22, 0x61, 0x22, 0x3A, 0x31, 0x7D }, null)]
    [InlineData(null, new byte[0], null)]
    public void ArtworkWithoutAnImageTypeOrImageBytesIsRefused(string? declared, byte[] bytes, string? expected)
    {
        Assert.Equal(expected, allstarr.Core.Artwork.ImageContent.ContentType(declared, bytes));
        Assert.Equal(declared != null && expected != null, allstarr.Core.Artwork.ImageContent.IsPicture(declared));
    }
}
