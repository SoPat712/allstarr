using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using allstarr.Middleware;
using allstarr.Models.Settings;

namespace allstarr.Tests;

public class WebSocketProxyMiddlewareTests
{
    [Fact]
    public void BuildMaskedQuery_RedactsSensitiveParams()
    {
        var qs = "?api_key=secret&deviceId=abc&token=othertoken";
        var masked = allstarr.Middleware.WebSocketProxyMiddleware.BuildMaskedQuery(qs);

        Assert.Contains("api_key=<redacted>", masked);
        Assert.Contains("deviceId=abc", masked);
        Assert.Contains("token=<redacted>", masked);
        Assert.DoesNotContain("secret", masked);
        Assert.DoesNotContain("othertoken", masked);
    }

    [Fact]
    public void BuildMaskedQuery_EmptyOrNull_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, allstarr.Middleware.WebSocketProxyMiddleware.BuildMaskedQuery(null));
        Assert.Equal(string.Empty, allstarr.Middleware.WebSocketProxyMiddleware.BuildMaskedQuery(string.Empty));
    }

    [Theory]
    [InlineData("?api_key=client-token&deviceId=phone-1", "ws://jellyfin.test:8096/socket?ApiKey=client-token&deviceId=phone-1")]
    [InlineData("?access_token=client-token", "ws://jellyfin.test:8096/socket?ApiKey=client-token")]
    [InlineData("?deviceId=phone-1", "ws://jellyfin.test:8096/socket?deviceId=phone-1")]
    [InlineData("", "ws://jellyfin.test:8096/socket")]
    public void Socket_address_renames_the_client_query_credential_to_ApiKey(string query, string expected)
    {
        Assert.Equal(expected, WebSocketProxyMiddleware.BuildUpstreamSocketUrl("http://jellyfin.test:8096/", query));
    }

    [Fact]
    public void Socket_address_uses_a_secure_socket_for_an_https_backend()
    {
        Assert.Equal(
            "wss://jellyfin.test/socket?ApiKey=client-token",
            WebSocketProxyMiddleware.BuildUpstreamSocketUrl("https://jellyfin.test", "?api_key=client-token"));
    }

    [Fact]
    public void Masked_socket_query_hides_every_credential_spelling()
    {
        var masked = WebSocketProxyMiddleware.BuildMaskedQuery("?access_token=one&ApiKey=two&X-Emby-Token=three&refreshToken=four");

        Assert.DoesNotContain("one", masked);
        Assert.DoesNotContain("two", masked);
    }

    [Fact]
    public async Task ProxyMessagesAsync_ReassemblesTextAndBinaryFramesAndForwardsClose()
    {
        var source = new ScriptedWebSocket(
            Frame.Text("hello ", endOfMessage: false),
            Frame.Text("world"),
            Frame.Binary(Enumerable.Range(0, 3_000).Select(index => (byte)(index % 251)).ToArray(), false),
            Frame.Binary(Enumerable.Range(3_000, 2_000).Select(index => (byte)(index % 251)).ToArray(), false),
            Frame.Binary([1, 2, 3]),
            Frame.Close(WebSocketCloseStatus.NormalClosure, "finished"));
        var destination = new ScriptedWebSocket();
        var middleware = CreateMiddleware();

        await middleware.ProxyMessagesAsync(source, destination, "test", WebSocketProxyMiddleware.MaximumMessageBytes, CancellationToken.None);

        Assert.Collection(
            destination.Sent,
            message =>
            {
                Assert.Equal(WebSocketMessageType.Text, message.Type);
                Assert.Equal("hello world", Encoding.UTF8.GetString(message.Data));
            },
            message =>
            {
                Assert.Equal(WebSocketMessageType.Binary, message.Type);
                Assert.Equal(5_003, message.Data.Length);
                Assert.Equal([1, 2, 3], message.Data[^3..]);
            });
        Assert.Equal(WebSocketCloseStatus.NormalClosure, destination.CloseStatus);
        Assert.Equal("finished", destination.CloseStatusDescription);
    }

    [Fact]
    public async Task ProxyMessagesAsync_ClosesAConnectionWhoseMessageNeverEnds()
    {
        var chunk = new byte[4096];
        var source = new ScriptedWebSocket(Enumerable.Range(0, 9)
            .Select(_ => Frame.Binary(chunk, false)).ToArray());
        var destination = new ScriptedWebSocket();

        await CreateMiddleware().ProxyMessagesAsync(source, destination, "test", 8 * chunk.Length, CancellationToken.None);

        Assert.Empty(destination.Sent);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, source.CloseStatus);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(400, true)]
    [InlineData(401, false)]
    public async Task SocketOwner_UsesVerifiedCurrentUserAndNeverClaimedIdentity(int status, bool queryToken)
    {
        var paths = new List<string>();
        var handler = new StubHttpHandler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (queryToken) Assert.Contains("ApiKey=fixture", request.RequestUri.Query, StringComparison.Ordinal);
            return new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status)
            {
                Content = new StringContent("{\"Id\":\"verified-owner\",\"Name\":\"Owner\"}", Encoding.UTF8, "application/json")
            };
        });
        var settings = Options.Create(new JellyfinSettings { Url = "http://localhost:8096" });
        var cache = new DisabledApplicationCache();
        var proxy = new allstarr.Services.Jellyfin.JellyfinProxyService(new TestHttpClientFactory(handler), settings,
            new HttpContextAccessor(), Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Services.Jellyfin.JellyfinProxyService>.Instance,
            cache, new allstarr.Core.Artwork.MediaAssetResolver(cache,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Core.Artwork.MediaAssetResolver>.Instance),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var middleware = new WebSocketProxyMiddleware(_ => Task.CompletedTask, settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebSocketProxyMiddleware>.Instance, [], proxy,
            new allstarr.Core.Identity.IdentityOptions { BackendInstanceId = "backend" });
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(queryToken ? "?api_key=fixture&UserId=claimed-owner" : "?UserId=claimed-owner");
        if (!queryToken) http.Request.Headers["X-Emby-Token"] = "fixture";
        var key = await middleware.ResolveSessionKeyAsync(http, "same-device");
        if (status == 200)
        {
            Assert.Equal(new allstarr.Services.Jellyfin.JellyfinSessionKey("backend", "verified-owner", "same-device"), key);
        }
        else Assert.Null(key);
        Assert.Equal(["/Users/Me"], paths);
        paths.Clear();
        http.Request.Headers.Clear();
        http.Request.QueryString = new QueryString("?UserId=claimed-owner");
        Assert.Null(await middleware.ResolveSessionKeyAsync(http, "same-device"));
        Assert.Empty(paths);
    }

    [Theory]
    [InlineData("401 Unauthorized", 403)]
    [InlineData("403 Forbidden", 403)]
    [InlineData("503 Service Unavailable", 502)]
    [InlineData(null, 502)]
    public async Task ARefusedLiveConnectionTellsTheAppWhy(string? jellyfinSays, int appHears)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var settings = Options.Create(new JellyfinSettings { Url = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}" });
        using var sessions = new allstarr.Services.Jellyfin.JellyfinSessionManager(null!, settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Services.Jellyfin.JellyfinSessionManager>.Instance);
        var middleware = new WebSocketProxyMiddleware(_ => Task.CompletedTask, settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebSocketProxyMiddleware>.Instance, [sessions]);
        var http = new DefaultHttpContext();
        http.Request.Path = "/socket";
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new NeverAccepted());

        var asking = middleware.InvokeAsync(http);
        using (var jellyfin = await listener.AcceptTcpClientAsync())
        {
            // A connection closed without an answer is tried again; nobody would answer that one.
            listener.Stop();
            var stream = jellyfin.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            if (jellyfinSays != null) await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {jellyfinSays}\r\nContent-Length: 0\r\n\r\n"));
        }
        await asking.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(appHears, http.Response.StatusCode);
    }

    private sealed class NeverAccepted : Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new InvalidOperationException("Jellyfin refused, so nothing may be accepted.");
    }

    private static WebSocketProxyMiddleware CreateMiddleware() => new(
        _ => Task.CompletedTask,
        Options.Create(new JellyfinSettings { Url = "http://localhost:8096" }),
        LoggerFactory.Create(_ => { }).CreateLogger<WebSocketProxyMiddleware>(),
        []);

    private sealed record Frame(
        WebSocketMessageType Type,
        byte[] Data,
        bool EndOfMessage = true,
        WebSocketCloseStatus? CloseStatus = null,
        string? CloseDescription = null)
    {
        public static Frame Text(string value, bool endOfMessage = true) =>
            new(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(value), endOfMessage);
        public static Frame Binary(byte[] value, bool endOfMessage = true) =>
            new(WebSocketMessageType.Binary, value, endOfMessage);
        public static Frame Close(WebSocketCloseStatus status, string description) =>
            new(WebSocketMessageType.Close, [], true, status, description);
    }

    private sealed class ScriptedWebSocket(params Frame[] frames) : WebSocket
    {
        private readonly Queue<Frame> _frames = new(frames);
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;
        private WebSocketState _state = WebSocketState.Open;

        public List<(WebSocketMessageType Type, byte[] Data)> Sent { get; } = [];
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken) =>
            CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = _frames.Dequeue();
            frame.Data.AsSpan().CopyTo(buffer.AsSpan());
            if (frame.Type == WebSocketMessageType.Close)
            {
                _closeStatus = frame.CloseStatus;
                _closeStatusDescription = frame.CloseDescription;
                _state = WebSocketState.CloseReceived;
            }

            return Task.FromResult(new WebSocketReceiveResult(
                frame.Data.Length,
                frame.Type,
                frame.EndOfMessage,
                frame.CloseStatus,
                frame.CloseDescription));
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            Sent.Add((messageType, buffer.ToArray()));
            return Task.CompletedTask;
        }
    }
}
