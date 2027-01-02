using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Protocols;
using allstarr.Filters;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Moq;
using Moq.Protected;
using allstarr.Models.Settings;
using allstarr.Services.Jellyfin;
using System.Net;
using System.Text.Json;

namespace allstarr.Tests;

public class JellyfinProxyServiceTests
{
    [Fact]
    public async Task PlaylistResponses_DoNotRebuildSongMembershipDates()
    {
        _service.RememberServerId("primary", "library-server");
        var storage = new Mock<Microsoft.EntityFrameworkCore.IDbContextFactory<allstarr.Core.Storage.AllstarrDbContext>>(MockBehavior.Strict);
        using var services = new ServiceCollection()
            .AddSingleton(new allstarr.Core.Music.SavedLibraryReader(storage.Object)).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Path = "/Items/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0";
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener",
            new allstarr.Core.Identity.AllstarrPrincipal(Guid.NewGuid(), "jellyfin", "primary", "listener", "Listener", false),
            "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var result = new JsonResult(new { Id = "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0", Type = "Playlist" });
        await new JellyfinItemResponseFilter(_service).PrepareAsync(result, http);
        storage.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeLyricsJsonAndMetadataReadsHonorCallerCancellation(bool metadata)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockHandler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage _, CancellationToken token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });
        using var cancellation = new CancellationTokenSource();
        var pending = metadata ? _service.GetItemAsync("native-song", cancellationToken: cancellation.Token)
            : _service.GetJsonAsync("Audio/native-song/Lyrics", cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private readonly JellyfinProxyService _service;
    private readonly Mock<HttpMessageHandler> _mockHandler;
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;
    private readonly IApplicationCache _cache;
    private readonly JellyfinSettings _settings;

    public JellyfinProxyServiceTests()
    {
        _mockHandler = new Mock<HttpMessageHandler>();
        var httpClient = new HttpClient(_mockHandler.Object);

        _mockHttpClientFactory = new Mock<IHttpClientFactory>();
        _mockHttpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);
        _cache = new DisabledApplicationCache();

        _settings = new JellyfinSettings
        {
            Url = "http://localhost:8096",
            ApiKey = "test-api-key-12345",
            UserId = "user-guid-here",
            ClientName = "TestClient",
            DeviceName = "TestDevice",
            DeviceId = "test-device-id",
            ClientVersion = "1.0.3"
        };

        var httpContext = new DefaultHttpContext();
        var httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };
        var mockLogger = new Mock<ILogger<JellyfinProxyService>>();

        // Initialize cache settings for tests
        var serviceCollection = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        serviceCollection.Configure<CacheSettings>(options => { }); // Use defaults
        var serviceProvider = serviceCollection.BuildServiceProvider();
        CacheExtensions.InitializeCacheSettings(serviceProvider);

        _service = new JellyfinProxyService(
            _mockHttpClientFactory.Object,
            Options.Create(_settings),
            httpContextAccessor,
            mockLogger.Object,
            _cache,
            new MediaAssetResolver(
                _cache,
                new Mock<ILogger<MediaAssetResolver>>().Object),
            new ConfigurationBuilder().Build());
    }

    [Theory]
    [InlineData("/Playlists/list/Items", true)]
    [InlineData("/Playlists/list/Items", false)]
    [InlineData("/Items", true)]
    [InlineData("/Items", false)]
    [InlineData("/Items/ext-deezer-song-1", true)]
    [InlineData("/Items/ext-deezer-song-1", false)]
    public async Task ExternalArtwork_EmitsOnlyCachedPrimaryHash(string path, bool known)
    {
        _service.RememberServerId("primary", "library-server");
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        if (path.StartsWith("/Playlists/", StringComparison.Ordinal))
            http.Items[JellyfinItemFields.PlaylistMembersKey] = true;
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener", null, "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var artwork = new Mock<IMediaAssetResolver>(MockBehavior.Strict);
        artwork.Setup(value => value.GetCachedBlurHashAsync(new MediaAssetIdentity(null, null, "deezer", "song", "1", null, null, null)))
            .ReturnsAsync(known ? "L00000fQfQfQfQfQfQfQfQfQfQfQ" : null);
        const string native = """{"Id":"native","Type":"Audio","ImageBlurHashes":{"Primary":{"native-tag":"original"}}}""";
        var result = new JsonResult(JsonNode.Parse("""
            {"Items":[{"Id":"ext-deezer-song-1","Type":"Audio","ImageTags":{"Primary":"art-v3"},"AlbumPrimaryImageTag":"album-art-v3"},NATIVE]}
            """.Replace("NATIVE", native, StringComparison.Ordinal)));
        await new JellyfinItemResponseFilter(_service, artwork.Object).PrepareAsync(result, http);
        var items = JsonSerializer.SerializeToNode(result.Value)!["Items"]!;
        Assert.Equal(known, items[0]!.AsObject().ContainsKey("ImageBlurHashes"));
        if (known) Assert.Equal("L00000fQfQfQfQfQfQfQfQfQfQfQ", items[0]!["ImageBlurHashes"]!["Primary"]!["art-v3"]!.GetValue<string>());
        if (known) Assert.Equal(items[0]!["ImageBlurHashes"]!["Primary"]!["art-v3"]!.GetValue<string>(),
            items[0]!["ImageBlurHashes"]!["Primary"]!["album-art-v3"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(native), items[1]));
        artwork.VerifyAll();
        artwork.VerifyNoOtherCalls();
        _mockHandler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task GetServerIdAsync_FetchesAndCachesTheBackendIdentity()
    {
        SetupMockResponse(HttpStatusCode.OK, "{\"Id\":\"backend-server\"}", "application/json");

        Assert.Equal("backend-server", await _service.GetServerIdAsync("primary"));
        Assert.Equal("backend-server", await _service.GetServerIdAsync("primary"));
        Assert.Equal("backend-server", await _service.GetServerIdAsync("second"));
        _mockHandler.Protected().Verify("SendAsync", Times.Exactly(2),
            ItExpr.Is<HttpRequestMessage>(request => request.RequestUri!.AbsolutePath == "/System/Info/Public"),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task GetServerIdAsync_KeepsBackendInstancesSeparate()
    {
        SetupMockResponse(HttpStatusCode.OK, "{\"Id\":\"first-server\"}", "application/json");
        Assert.Equal("first-server", await _service.GetServerIdAsync("first"));
        SetupMockResponse(HttpStatusCode.OK, "{\"Id\":\"second-server\"}", "application/json");
        Assert.Equal("second-server", await _service.GetServerIdAsync("second"));
        Assert.Equal("first-server", await _service.GetServerIdAsync("first"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"Id\":null}")]
    [InlineData("{\"Id\":\"\"}")]
    [InlineData("invalid-json")]
    public async Task GetServerIdAsync_UnknownIdentityNeverUsesTheDeviceIdOrCachesFailure(string body)
    {
        SetupMockResponse(HttpStatusCode.OK, body, "application/json");
        await Assert.ThrowsAsync<HttpRequestException>(() => _service.GetServerIdAsync("primary"));
        SetupMockResponse(HttpStatusCode.OK, "{\"Id\":\"backend-server\"}", "application/json");
        Assert.Equal("backend-server", await _service.GetServerIdAsync("primary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalItemResponses_UseNeighboringServerIdAndPreserveNativeItems(bool content)
    {
        const string body = """
            {"Items":[
              {"Id":"local","Type":"Audio","ServerId":"library-server","UnknownFutureField":null},
              {"Id":"ext-deezer-song-1","Type":"Audio","MediaSources":[{"Id":"ext-deezer-song-1","Type":"Default"}]}
            ]}
            """;
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?Fields=MediaSources");
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener", null, "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        IActionResult result = content
            ? new ContentResult { ContentType = "application/json", Content = body }
            : new JsonResult(JsonNode.Parse(body));
        await new JellyfinItemResponseFilter(_service).PrepareAsync(result, http);
        var actual = content ? JsonNode.Parse(((ContentResult)result).Content!)!
            : JsonSerializer.SerializeToNode(((JsonResult)result).Value)!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body)!["Items"]![0], actual["Items"]![0]));
        Assert.Equal("library-server", actual["Items"]![1]!["ServerId"]!.GetValue<string>());
        Assert.Null(actual["Items"]![1]!["MediaSources"]![0]!["ServerId"]);
        Assert.Equal("library-server", await _service.GetServerIdAsync("primary"));
        _mockHandler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task ExternalOnlyResponses_FetchTheBackendIdentity()
    {
        SetupMockResponse(HttpStatusCode.OK, "{\"Id\":\"backend-server\"}", "application/json");
        var http = new DefaultHttpContext();
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener", null, "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var result = new JsonResult(new JellyfinResponseBuilder().ConvertSongToJellyfinItem(
            new allstarr.Models.Domain.Song { Id = "ext-deezer-song-1", Title = "Track", ExternalProvider = "deezer" }));
        await new JellyfinItemResponseFilter(_service).PrepareAsync(result, http);
        var actual = JsonSerializer.SerializeToNode(result.Value)!;
        Assert.Equal("backend-server", actual["ServerId"]!.GetValue<string>());
        Assert.False(actual.AsObject().ContainsKey("MediaSources"));
    }

    [Theory]
    [InlineData("/Items/ext-deezer-song-1")]
    [InlineData("/Users/listener/Items/ext-deezer-song-1")]
    public async Task SingleItemResponses_PreserveOptionalFieldsWhileReplacingServerId(string path)
    {
        SetupMockResponse(HttpStatusCode.OK, "{\"Id\":\"backend-server\"}", "application/json");
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        http.Request.QueryString = new QueryString("?Fields=Genres");
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener", null, "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var result = new JsonResult(JsonNode.Parse("""
            {"Id":"ext-deezer-song-1","Type":"Audio","ServerId":"old-server",
             "ProviderIds":{"deezer":"1"},"Overview":"Description","MediaSources":[{"DirectStreamUrl":"/Audio/stream"}]}
            """));
        await new JellyfinItemResponseFilter(_service).PrepareAsync(result, http);
        var actual = JsonSerializer.SerializeToNode(result.Value)!;
        Assert.Equal("backend-server", actual["ServerId"]!.GetValue<string>());
        Assert.Equal("1", actual["ProviderIds"]!["deezer"]!.GetValue<string>());
        Assert.Equal("Description", actual["Overview"]!.GetValue<string>());
        Assert.Equal("/Audio/stream", actual["MediaSources"]![0]!["DirectStreamUrl"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task PlaybackInfoResponses_PreserveAllSourceProperties(string method)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = "/Items/ext-deezer-song-1/PlaybackInfo";
        http.Request.QueryString = new QueryString("?Fields=Genres");
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener", null, "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var result = new JsonResult(new
        {
            MediaSources = new JellyfinResponseBuilder().CreatePlaybackMediaSources(
                new allstarr.Models.Domain.Song { Id = "ext-deezer-song-1", Title = "Track", ExternalProvider = "deezer" }),
            PlaySessionId = "session",
            ErrorCode = (string?)null
        });
        var before = JsonSerializer.Serialize(result.Value);
        await new JellyfinItemResponseFilter(_service).PrepareAsync(result, http);
        Assert.Equal(before, JsonSerializer.Serialize(result.Value));
        var source = JsonSerializer.SerializeToNode(result.Value)!["MediaSources"]![0]!;
        Assert.Equal("/Audio/ext-deezer-song-1/stream?static=true", source["DirectStreamUrl"]!.GetValue<string>());
        _mockHandler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"Id":"local","Type":"Audio","ServerId":"native-server"}""")]
    [InlineData("""{"Id":"local","Type":"Audio","UnknownFutureField":{"Id":"ext-deezer-song-1","Type":"Audio"}}""")]
    [InlineData("""{"Id":"ext-deezer-song-1","ItemId":"ext-deezer-song-1","Type":"Audio"}""")]
    public async Task NativeItemsAndSearchHints_DoNotResolveOrRewriteServerIdentity(string body)
    {
        var result = new ContentResult
        {
            ContentType = "application/json",
            Content = body
        };
        var before = result.Content;
        var http = new DefaultHttpContext();
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
            ProtocolKind.Jellyfin, "primary", "listener", null, "test", DateTimeOffset.UtcNow.AddMinutes(1), default);
        await new JellyfinItemResponseFilter(_service).PrepareAsync(result, http);
        Assert.Equal(before, result.Content);
        _mockHandler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task GetJsonAsync_ValidResponse_ReturnsJsonDocument()
    {
        var jsonResponse = "{\"Items\":[{\"Id\":\"123\",\"Name\":\"Test Song\"}],\"TotalRecordCount\":1}";
        SetupMockResponse(HttpStatusCode.OK, jsonResponse, "application/json");

        var (body, statusCode) = await _service.GetJsonAsync("Items");

        Assert.NotNull(body);
        Assert.Equal(200, statusCode);
        Assert.True(body.RootElement.TryGetProperty("Items", out var items));
        Assert.Equal(1, items.GetArrayLength());
    }

    [Fact]
    public async Task GetJsonAsync_ServerError_ReturnsNull()
    {
        SetupMockResponse(HttpStatusCode.InternalServerError, "", "text/plain");

        var (body, statusCode) = await _service.GetJsonAsync("Items");

        Assert.Null(body);
        Assert.Equal(500, statusCode);
    }

    [Fact]
    public async Task PostJsonAsync_UpstreamFailure_DoesNotLogResponseBodyOrQuerySecret()
    {
        const string responseSecret = "upstream-session-secret";
        const string querySecret = "client-token-secret";
        SetupMockResponse(
            HttpStatusCode.InternalServerError,
            $$"""{"error":"{{responseSecret}}"}""",
            "application/json");

        var messages = new List<string>();
        var service = new JellyfinProxyService(
            _mockHttpClientFactory.Object,
            Options.Create(_settings),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new CollectingLogger<JellyfinProxyService>(messages),
            _cache,
            new MediaAssetResolver(
                _cache,
                new Mock<ILogger<MediaAssetResolver>>().Object),
            new ConfigurationBuilder().Build());

        var (_, statusCode) = await service.PostJsonAsync(
            $"Items?api_key={querySecret}",
            "{}",
            new HeaderDictionary());

        Assert.Equal(500, statusCode);
        Assert.DoesNotContain(messages, message => message.Contains(responseSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains(querySecret, StringComparison.Ordinal));
        Assert.Contains(messages, message => message.Contains("<redacted>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetJsonAsync_WithoutClientHeaders_SendsNoAuth()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });

        await _service.GetJsonAsync("Items");

        Assert.NotNull(captured);
        Assert.False(captured!.Headers.Contains("Authorization"));
        Assert.False(captured.Headers.Contains("X-Emby-Authorization"));
    }

    [Fact]
    public async Task GetJsonAsync_WithXEmbyToken_UsesModernAuthorization()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });

        var headers = new HeaderDictionary
        {
            ["X-Emby-Token"] = "token-123"
        };

        await _service.GetJsonAsync("Items", null, headers);

        Assert.NotNull(captured);
        Assert.True(captured!.Headers.TryGetValues("Authorization", out var values));
        Assert.Contains(values, value => value.Contains("Token=\"token-123\"", StringComparison.Ordinal));
        Assert.False(captured.Headers.Contains("X-Emby-Token"));
    }

    [Fact]
    public async Task GetBytesAsync_ReturnsBodyAndContentType()
    {
        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 }; // PNG magic bytes
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(imageBytes)
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");

        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);

        var (body, contentType) = await _service.GetBytesAsync("Items/123/Images/Primary");

        Assert.Equal(imageBytes, body);
        Assert.Equal("image/png", contentType);
    }

    [Fact]
    public async Task GetBytesSafeAsync_OnError_ReturnsSuccessFalse()
    {
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var (body, contentType, success) = await _service.GetBytesSafeAsync("Items/123/Images/Primary");

        Assert.False(success);
        Assert.Null(body);
        Assert.Null(contentType);
    }

    [Fact]
    public async Task SearchAsync_BuildsCorrectQueryParams()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Items\":[],\"TotalRecordCount\":0}")
            });

        await _service.SearchAsync("test query", new[] { "Audio", "MusicAlbum" }, 25);

        Assert.NotNull(captured);
        var url = captured!.RequestUri!.ToString();

        // Verify the query parameters are properly URL encoded
        Assert.Contains("searchTerm=", url);
        Assert.Contains("test", url);
        Assert.Contains("query", url);
        Assert.Contains("includeItemTypes=", url);
        Assert.Contains("Audio", url);
        Assert.Contains("MusicAlbum", url);
        Assert.Contains("limit=25", url);
        Assert.Contains("recursive=true", url);

        // Verify spaces are encoded (either as %20 or +)
        var uri = captured.RequestUri;
        var searchTermValue = System.Web.HttpUtility.ParseQueryString(uri!.Query).Get("searchTerm");
        Assert.Equal("test query", searchTermValue);
    }

    [Fact]
    public async Task GetItemAsync_RequestsCorrectEndpoint()
    {
        HttpRequestMessage? captured = null;
        var itemJson = "{\"Items\":[{\"Id\":\"abc-123\",\"Name\":\"My Song\",\"Type\":\"Audio\"}],\"TotalRecordCount\":1}";
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(itemJson)
            });

        var (body, statusCode) = await _service.GetItemAsync("abc-123");

        Assert.NotNull(captured);
        Assert.Contains("/Items?", captured!.RequestUri!.ToString());
        Assert.Contains("ids=abc-123", captured.RequestUri.ToString());
        Assert.Contains("limit=1", captured.RequestUri.ToString());
        Assert.Contains("userId=user-guid-here", captured.RequestUri.ToString());
        Assert.Contains("Token=\"test-api-key-12345\"", captured.Headers.GetValues("Authorization").Single());
        Assert.NotNull(body);
        Assert.Equal("abc-123", body.RootElement.GetProperty("Id").GetString());
        Assert.Equal(200, statusCode);
    }

    [Fact]
    public async Task GetItemAsync_WithClientTokenPreservesCallerScope()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"Items\":[{\"Id\":\"abc-123\",\"Type\":\"Audio\"}],\"TotalRecordCount\":1}")
            });
        var headers = new HeaderDictionary
        {
            ["X-Emby-Token"] = "caller-token"
        };

        var (body, statusCode) = await _service.GetItemAsync("abc-123", headers);

        Assert.Equal(200, statusCode);
        Assert.NotNull(body);
        Assert.NotNull(captured);
        Assert.DoesNotContain("userId=", captured!.RequestUri!.Query);
        Assert.Contains("Token=\"caller-token\"", captured.Headers.GetValues("Authorization").Single());
    }

    // A player that signs only the address (?api_key=) must not have an item read with Allstarr's own key, which sees
    // libraries the player's user cannot open; the lyrics route reads the item this way.
    [Fact]
    public async Task GetItemAsync_ForAQuerySignedCaller_AsksAsThatCaller()
    {
        var captured = new List<HttpRequestMessage>();
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => captured.Add(request))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Items\":[{\"Id\":\"abc-123\",\"Type\":\"Audio\"}],\"TotalRecordCount\":1}")
            });
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?api_key=caller-token");

        await _service.GetItemAsync("abc-123", JellyfinAuthFilter.CallerHeaders(http.Request));

        var asCaller = Assert.Single(captured);
        Assert.Contains("Token=\"caller-token\"", asCaller.Headers.GetValues("Authorization").Single());
        Assert.DoesNotContain("test-api-key-12345", asCaller.Headers.GetValues("Authorization").Single());
        Assert.DoesNotContain("userId=", asCaller.RequestUri!.Query);
    }

    [Fact]
    public void CallerHeaders_KeepsAHeaderCredentialAndAddsNothing()
    {
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Emby-Token"] = "header-token";
        http.Request.QueryString = new QueryString("?api_key=other-token");

        var headers = JellyfinAuthFilter.CallerHeaders(http.Request);

        Assert.Equal("header-token", headers["X-Emby-Token"].ToString());
        Assert.False(headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task GetArtistAsync_WithClientTokenDoesNotInjectConfiguredUser()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Id\":\"00112233445566778899aabbccddeeff\",\"Type\":\"MusicArtist\"}")
            });
        var headers = new HeaderDictionary { ["X-Emby-Token"] = "caller-token" };

        await _service.GetArtistAsync("00112233445566778899aabbccddeeff", headers);

        Assert.NotNull(captured);
        Assert.DoesNotContain("userId=", captured!.RequestUri!.Query);
        Assert.Contains("Token=\"caller-token\"", captured.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task GetJsonAsync_WithEndpointQuery_PreservesCallerParameters()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Id\":\"abc-123\"}")
            });

        await _service.GetJsonAsync(
            "Users/user-abc/Items/abc-123?api_key=query-token&Fields=DateCreated,PremiereDate,ProductionYear");

        Assert.NotNull(captured);
        var requestUri = captured!.RequestUri!;
        // The older user route is asked for in the shape Jellyfin 12 answers.
        Assert.Equal("/Items/abc-123", requestUri.AbsolutePath);

        var query = System.Web.HttpUtility.ParseQueryString(requestUri.Query);
        Assert.Equal("user-abc", query.Get("userId"));
        Assert.Equal("query-token", query.Get("ApiKey"));
        Assert.DoesNotContain("api_key=", requestUri.Query, StringComparison.Ordinal);
        Assert.Equal("DateCreated,PremiereDate,ProductionYear", query.Get("Fields"));
    }

    [Theory]
    [InlineData("Users/u-1/Items?ParentId=p&userId=other", "Items?ParentId=p&userId=u-1")]
    [InlineData("users/u-1/items/item-1?Fields=Genres", "Items/item-1?Fields=Genres&userId=u-1")]
    [InlineData("Users/u-1/Items/Latest?Limit=5", "Items/Latest?Limit=5&userId=u-1")]
    [InlineData("Users/u-1/Items/Root", "Items/Root?userId=u-1")]
    [InlineData("Users/u-1/Items/Resume?MediaTypes=Audio", "UserItems/Resume?MediaTypes=Audio&userId=u-1")]
    [InlineData("Users/u-1/Items/item-1/UserData", "UserItems/item-1/UserData?userId=u-1")]
    [InlineData("Users/u-1/Items/item-1/Rating?Likes=true", "UserItems/item-1/Rating?Likes=true&userId=u-1")]
    [InlineData("Users/u-1/Items/item-1/Intros", "Items/item-1/Intros?userId=u-1")]
    [InlineData("Users/u-1/Views?IncludeHidden=true", "UserViews?IncludeHidden=true&userId=u-1")]
    [InlineData("Users/u-1/GroupingOptions", "UserViews/GroupingOptions?userId=u-1")]
    [InlineData("Users/u-1/Suggestions?Limit=1", "Items/Suggestions?Limit=1&userId=u-1")]
    [InlineData("Users/u-1/Search/Hints?SearchTerm=a", "Search/Hints?SearchTerm=a&userId=u-1")]
    [InlineData("Users/u-1/FavoriteItems/item-1", "UserFavoriteItems/item-1?userId=u-1")]
    [InlineData("Users/u-1/PlayedItems/item-1?DatePlayed=20260101000000", "UserPlayedItems/item-1?DatePlayed=20260101000000&userId=u-1")]
    [InlineData("Users/u-1/Images/Primary?tag=t", "UserImage?tag=t&userId=u-1")]
    [InlineData("Users/u-1", "Users/u-1")]
    [InlineData("Users/Me", "Users/Me")]
    [InlineData("Users/AuthenticateByName", "Users/AuthenticateByName")]
    [InlineData("Users/u-1/Policy", "Users/u-1/Policy")]
    [InlineData("Items?userId=u-1", "Items?userId=u-1")]
    public void ItemRoutes_RewriteOlderUserRoutesToTheJellyfin12Shape(string endpoint, string expected) =>
        Assert.Equal(expected, JellyfinItemRoutes.Current(endpoint));

    [Fact]
    public async Task SendPassthroughResponseAsync_AsksJellyfinForTheCurrentShapeOfAnOlderUserRoute()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NoContent));
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = "/Users/user-abc/FavoriteItems/item-1";

        using var response = await _service.SendPassthroughResponseAsync(http.Request, "Users/user-abc/FavoriteItems/item-1?api_key=query-token");

        Assert.Equal("/UserFavoriteItems/item-1", captured!.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(captured.RequestUri.Query);
        Assert.Equal("user-abc", query.Get("userId"));
        Assert.Equal("query-token", query.Get("ApiKey"));
    }

    [Fact]
    public async Task GetJsonAsync_WithRepeatedFields_PreservesAllFieldParameters()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Items\":[]}")
            });

        await _service.GetJsonAsync(
            "Playlists/playlist-123/Items?Fields=Genres&Fields=DateCreated&Fields=MediaSources&UserId=user-abc");

        Assert.NotNull(captured);
        var query = captured!.RequestUri!.Query;
        Assert.Contains("Fields=Genres", query);
        Assert.Contains("Fields=DateCreated", query);
        Assert.Contains("Fields=MediaSources", query);
        Assert.Contains("UserId=user-abc", query);
    }

    [Fact]
    public async Task SendAsync_WithNoBody_PreservesEmptyRequestBody()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NoContent));

        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] = "MediaBrowser Token=\"abc\""
        };

        var (_, statusCode) = await _service.SendAsync(
            HttpMethod.Post,
            "Sessions/session-123/Playing/Pause?controllingUserId=user-123",
            null,
            headers);

        Assert.Equal(204, statusCode);
        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Post, captured!.Method);
        Assert.Null(captured.Content);
    }

    [Fact]
    public async Task SendAsync_WithCustomContentType_PreservesOriginalType()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NoContent));

        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] = "MediaBrowser Token=\"abc\""
        };

        await _service.SendAsync(
            HttpMethod.Put,
            "Sessions/session-123/Command/DisplayMessage",
            "{\"Text\":\"hello\"}",
            headers,
            "application/json; charset=utf-8");

        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Put, captured!.Method);
        Assert.NotNull(captured.Content);
        Assert.Equal("application/json; charset=utf-8", captured.Content!.Headers.ContentType!.ToString());
    }

    [Theory]
    [InlineData("text/html", "text/html")]
    [InlineData("not a type", "application/json; charset=utf-8")]
    [InlineData(null, "application/json; charset=utf-8")]
    public async Task SendAsync_ABodyGoesToTheMediaServerAndIsNotPartOfTheAnswer(string? contentType, string sentType)
    {
        const string page = "<script>alert(1)</script>";
        string? sentBody = null, sentContentType = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                sentBody = await request.Content!.ReadAsStringAsync(token);
                sentContentType = request.Content.Headers.ContentType?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""") };
            });

        var (answer, status) = await _service.SendAsync(
            HttpMethod.Post, "Sessions/session-123/Message", page, new HeaderDictionary(), contentType);

        using (answer)
        {
            Assert.Equal(200, status);
            Assert.Equal("""{"ok":true}""", answer!.RootElement.GetRawText());
        }
        Assert.Equal(page, sentBody);
        Assert.Equal(sentType, sentContentType);
    }

    [Fact]
    public async Task GetJsonAsync_WithEndpointAndExplicitQuery_MergesWithExplicitPrecedence()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Items\":[]}")
            });

        await _service.GetJsonAsync(
            "Items/abc-123?api_key=endpoint-token&Fields=DateCreated",
            new Dictionary<string, string>
            {
                ["api_key"] = "explicit-token",
                ["UserId"] = "route-user"
            });

        Assert.NotNull(captured);
        var query = System.Web.HttpUtility.ParseQueryString(captured!.RequestUri!.Query);
        Assert.Equal("explicit-token", query.Get("ApiKey"));
        Assert.DoesNotContain("api_key=", captured.RequestUri.Query, StringComparison.Ordinal);
        Assert.Equal("DateCreated", query.Get("Fields"));
        Assert.Equal("route-user", query.Get("UserId"));
    }

    [Fact]
    public async Task GetArtistsAsync_WithSearchTerm_IncludesInQuery()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Items\":[],\"TotalRecordCount\":0}")
            });

        await _service.GetArtistsAsync("Beatles", 10);

        Assert.NotNull(captured);
        var url = captured!.RequestUri!.ToString();
        Assert.Contains("/Artists", url);
        Assert.Contains("searchTerm=Beatles", url);
        Assert.Contains("limit=10", url);
    }

    [Fact]
    public async Task GetImageAsync_WithDimensions_IncludesMaxWidthHeight()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            });

        await _service.GetImageAsync("item-123", "Primary", maxWidth: 300, maxHeight: 300);

        Assert.NotNull(captured);
        var url = captured!.RequestUri!.ToString();
        Assert.Contains("/Items/item-123/Images/Primary", url);
        Assert.Contains("maxWidth=300", url);
        Assert.Contains("maxHeight=300", url);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task GetImageAsync_ReadsNoMoreThanAPicturesWorth(int megabytes, bool read)
    {
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[megabytes * 1024 * 1024]) { Headers = { ContentType = new("image/png") } }
            });

        Assert.Equal(read, (await _service.GetImageAsync("item-123", "Primary")).Body != null);
    }

    [Fact]
    public async Task GetImageAsync_WithTag_IncludesTagInQuery()
    {
        HttpRequestMessage? captured = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, ct) => captured = req)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            });

        await _service.GetImageAsync("item-123", "Primary", imageTag: "playlist-art-v2");

        Assert.NotNull(captured);
        var query = System.Web.HttpUtility.ParseQueryString(captured!.RequestUri!.Query);
        Assert.Equal("playlist-art-v2", query.Get("tag"));
    }



    [Fact]
    public async Task TestConnectionAsync_ValidServer_ReturnsSuccess()
    {
        var serverInfo = "{\"ServerName\":\"My Jellyfin\",\"Version\":\"10.8.0\"}";
        SetupMockResponse(HttpStatusCode.OK, serverInfo, "application/json");

        var (success, serverName, version) = await _service.TestConnectionAsync();

        Assert.True(success);
        Assert.Equal("My Jellyfin", serverName);
        Assert.Equal("10.8.0", version);
    }

    [Fact]
    public async Task TestConnectionAsync_ServerDown_ReturnsFalse()
    {
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var (success, serverName, version) = await _service.TestConnectionAsync();

        Assert.False(success);
        Assert.Null(serverName);
        Assert.Null(version);
    }

    [Fact]
    public async Task SendPassthroughResponseAsync_PreservesMethodQueryBodyAndConditionalHeaders()
    {
        string? observedMethod = null;
        string? observedPathAndQuery = null;
        string? observedBody = null;
        string? observedContentType = null;
        string[] observedIfMatch = [];
        string[] observedAuth = [];
        string[] observedClientHeader = [];
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                observedMethod = request.Method.Method;
                observedPathAndQuery = request.RequestUri!.PathAndQuery;
                observedBody = request.Content!.ReadAsStringAsync(_).GetAwaiter().GetResult();
                observedContentType = request.Content.Headers.ContentType?.ToString();
                observedIfMatch = request.Headers.GetValues("If-Match").ToArray();
                observedAuth = request.Headers.GetValues("Authorization").ToArray();
                observedClientHeader = request.Headers.GetValues("X-Jellyfin-Client-Capability").ToArray();
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("accepted", System.Text.Encoding.UTF8, "text/plain")
            });
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Patch;
        context.Request.ContentType = "application/merge-patch+json";
        context.Request.Headers.Append("If-Match", "\"one\"");
        context.Request.Headers.Append("If-Match", "\"two\"");
        context.Request.Headers["X-Emby-Authorization"] = "MediaBrowser Token=\"client-token\"";
        context.Request.Headers["X-Jellyfin-Client-Capability"] = "gapless";
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"Name\":\"Updated\"}");
        context.Request.ContentLength = payload.Length;
        context.Request.Body = new MemoryStream(payload);

        using var response = await _service.SendPassthroughResponseAsync(
            context.Request,
            "Items/item-1?api_key=client-token&Fields=Name");

        Assert.Equal("PATCH", observedMethod);
        Assert.Equal("/Items/item-1?ApiKey=client-token&Fields=Name", observedPathAndQuery);
        Assert.Equal("{\"Name\":\"Updated\"}", observedBody);
        Assert.Equal("application/merge-patch+json", observedContentType);
        Assert.Equal(["\"one\"", "\"two\""], observedIfMatch);
        Assert.Equal(["MediaBrowser Token=\"client-token\""], observedAuth);
        Assert.Equal(["gapless"], observedClientHeader);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Theory]
    [InlineData("http://jellyfin/Items/1?api_key=legacy&Fields=Name", "http://jellyfin/Items/1?ApiKey=legacy&Fields=Name")]
    [InlineData("http://jellyfin/Items/1?access_token=legacy", "http://jellyfin/Items/1?ApiKey=legacy")]
    [InlineData("http://jellyfin/Items/1?api_key=old&ApiKey=modern", "http://jellyfin/Items/1?ApiKey=modern")]
    public void NormalizeQueryCredentials_UpgradesLegacyJellyfinTokens(string input, string expected)
    {
        Assert.Equal(expected, JellyfinProxyService.NormalizeQueryCredentials(input));
    }

    [Fact]
    public async Task SendPassthroughResponseAsync_ForwardsDetectedBodyWithoutLength()
    {
        string? observedBody = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) =>
                observedBody = request.Content!.ReadAsStringAsync(_).GetAwaiter().GetResult())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NoContent));
        var context = new DefaultHttpContext();
        var bodyFeature = new Mock<IHttpRequestBodyDetectionFeature>();
        bodyFeature.SetupGet(feature => feature.CanHaveBody).Returns(true);
        context.Features.Set(bodyFeature.Object);
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            """{"Name":"HTTP/2"}"""));

        using var response = await _service.SendPassthroughResponseAsync(
            context.Request, "Playlists/playlist-1");

        Assert.Equal("""{"Name":"HTTP/2"}""", observedBody);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task SendPassthroughResponseAsync_PreservesEmptyBodyWithoutLength()
    {
        var observedContent = false;
        long? observedContentLength = null;
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                observedContent = request.Content != null;
                observedContentLength = request.Content?.Headers.ContentLength;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NoContent));
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;

        using var response = await _service.SendPassthroughResponseAsync(
            context.Request, "Playlists/playlist-1/Items/item-1/Move/0");

        Assert.True(observedContent);
        Assert.Equal(0, observedContentLength);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private void SetupMockResponse(HttpStatusCode statusCode, string content, string contentType)
    {
        _mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(statusCode) { Content = new StringContent(content) };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
                return response;
            });
    }

    private sealed class CollectingLogger<T>(List<string> messages) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            messages.Add(formatter(state, exception));
        }
    }
}
