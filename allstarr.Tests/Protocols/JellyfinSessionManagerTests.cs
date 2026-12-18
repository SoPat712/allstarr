using allstarr.Core.Artwork;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using allstarr.Core.Identity;
using allstarr.Models.Settings;
using allstarr.Services.Jellyfin;

namespace allstarr.Tests;

public partial class JellyfinSessionManagerTests
{
    [Fact]
    public async Task MarkSessionPotentiallyEnded_DoesNotAutoRemoveSession()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));

        var settings = new JellyfinSettings
        {
            Url = "http://127.0.0.1:1",
            ApiKey = "server-api-key",
            ClientName = "Allstarr",
            DeviceName = "Allstarr",
            DeviceId = "allstarr",
            ClientVersion = "1.0"
        };

        var proxyService = CreateProxyService(handler, settings);
        using var manager = new JellyfinSessionManager(
            proxyService,
            Options.Create(settings),
            NullLogger<JellyfinSessionManager>.Instance);

        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] =
                "MediaBrowser Client=\"Feishin\", Device=\"Desktop\", DeviceId=\"dev-123\", Version=\"1.0\", Token=\"abc\""
        };

        var ensured = await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", headers);
        Assert.True(ensured);

        manager.MarkSessionPotentiallyEnded(Key("dev-123"), TimeSpan.FromMilliseconds(25));

        Assert.True(manager.HasSession(Key("dev-123")));
    }

    [Fact]
    public async Task RemoveSessionAsync_ReportsPlaybackStopButDoesNotLogoutUserSession()
    {
        var requestedPaths = new ConcurrentBag<string>();
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            requestedPaths.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        var settings = new JellyfinSettings
        {
            Url = "http://127.0.0.1:1",
            ApiKey = "server-api-key",
            ClientName = "Allstarr",
            DeviceName = "Allstarr",
            DeviceId = "allstarr",
            ClientVersion = "1.0"
        };

        var proxyService = CreateProxyService(handler, settings);
        using var manager = new JellyfinSessionManager(
            proxyService,
            Options.Create(settings),
            NullLogger<JellyfinSessionManager>.Instance);

        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] =
                "MediaBrowser Client=\"Feishin\", Device=\"Desktop\", DeviceId=\"dev-123\", Version=\"1.0\", Token=\"abc\""
        };

        var ensured = await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", headers);
        Assert.True(ensured);

        manager.UpdatePlayingItem(Key("dev-123"), "item-123", 42);
        await manager.RemoveSessionAsync(Key("dev-123"));

        Assert.Contains("/Sessions/Capabilities/Full", requestedPaths);
        Assert.Contains("/Sessions/Playing/Stopped", requestedPaths);
        Assert.DoesNotContain("/Sessions/Logout", requestedPaths);
    }

    [Fact]
    public async Task GetActivePlaybackStates_ReturnsTrackedPlayingItems()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));

        var settings = new JellyfinSettings
        {
            Url = "http://127.0.0.1:1",
            ApiKey = "server-api-key",
            ClientName = "Allstarr",
            DeviceName = "Allstarr",
            DeviceId = "allstarr",
            ClientVersion = "1.0"
        };

        var proxyService = CreateProxyService(handler, settings);
        using var manager = new JellyfinSessionManager(
            proxyService,
            Options.Create(settings),
            NullLogger<JellyfinSessionManager>.Instance);

        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] =
                "MediaBrowser Client=\"Feishin\", Device=\"Desktop\", DeviceId=\"dev-123\", Version=\"1.0\", Token=\"abc\""
        };

        var userId = Guid.CreateVersion7();
        var ensured = await manager.EnsureSessionAsync(
            new JellyfinSessionKey("main", "backend-user-1", "dev-123"),
            "Feishin",
            "Desktop",
            "1.0",
            headers,
            new AllstarrPrincipal(userId, "jellyfin", "main", "backend-user-1", "Avery", false));
        Assert.True(ensured);

        manager.UpdatePlayingItem(new JellyfinSessionKey("main", "backend-user-1", "dev-123"), "ext-deezer-song-35734823", 45 * TimeSpan.TicksPerSecond);

        var states = manager.GetActivePlaybackStates(TimeSpan.FromMinutes(1));

        var state = Assert.Single(states);
        Assert.Equal("dev-123", state.DeviceId);
        Assert.Equal("ext-deezer-song-35734823", state.ItemId);
        Assert.Equal(45 * TimeSpan.TicksPerSecond, state.PositionTicks);
        Assert.Equal(userId, state.UserId);
        Assert.Equal("backend-user-1", state.BackendUserId);
        Assert.Equal("Avery", state.UserName);
        Assert.Equal("Feishin", state.Client);
        Assert.Equal("Desktop", state.Device);
    }

    [Fact]
    public async Task EnsureSessionAsync_WithProxiedWebSocket_DoesNotPostSyntheticCapabilities()
    {
        var requestedPaths = new ConcurrentBag<string>();
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            requestedPaths.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        var settings = new JellyfinSettings
        {
            Url = "http://127.0.0.1:1",
            ApiKey = "server-api-key",
            ClientName = "Allstarr",
            DeviceName = "Allstarr",
            DeviceId = "allstarr",
            ClientVersion = "1.0"
        };

        var proxyService = CreateProxyService(handler, settings);
        using var manager = new JellyfinSessionManager(
            proxyService,
            Options.Create(settings),
            NullLogger<JellyfinSessionManager>.Instance);

        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] =
                "MediaBrowser Client=\"Finamp\", Device=\"Android Auto\", DeviceId=\"dev-123\", Version=\"1.0\", Token=\"abc\""
        };

        await manager.RegisterProxiedWebSocketAsync(Key("dev-123"));

        var ensured = await manager.EnsureSessionAsync(Key("dev-123"), "Finamp", "Android Auto", "1.0", headers);

        Assert.True(ensured);
        Assert.DoesNotContain("/Sessions/Capabilities/Full", requestedPaths);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, true)]
    [InlineData(HttpStatusCode.Unauthorized, false, false)]
    public async Task EnsureSessionAsync_RefreshFailure_PreservesOnlyTransientSession(
        HttpStatusCode refreshStatus,
        bool expectedResult,
        bool expectedSession)
    {
        var requests = 0;
        var handler = new DelegateHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(Interlocked.Increment(ref requests) == 1
                ? HttpStatusCode.NoContent
                : refreshStatus)));
        var settings = CreateSettings();
        using var manager = new JellyfinSessionManager(
            CreateProxyService(handler, settings),
            Options.Create(settings),
            NullLogger<JellyfinSessionManager>.Instance);
        var headers = CreateHeaders();

        Assert.True(await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", headers));
        Assert.Equal(expectedResult, await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", headers));
        Assert.Equal(expectedSession, manager.HasSession(Key("dev-123")));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task RunKeepAlivePassAsync_DoesNotOverlapCapabilityRefreshes()
    {
        var requests = 0;
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHttpMessageHandler(async (_, _) =>
        {
            if (Interlocked.Increment(ref requests) == 2)
            {
                refreshStarted.SetResult();
                await releaseRefresh.Task;
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var settings = CreateSettings();
        using var manager = new JellyfinSessionManager(
            CreateProxyService(handler, settings),
            Options.Create(settings),
            NullLogger<JellyfinSessionManager>.Instance);

        Assert.True(await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", CreateHeaders()));

        var firstPass = manager.RunKeepAlivePassAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await manager.RunKeepAlivePassAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, requests);

        releaseRefresh.SetResult();
        await firstPass;
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task RunKeepAlivePassAsync_EndsASignedOutSessionWithoutWarnings()
    {
        var signedOut = false;
        var failing = false;
        var handler = new DelegateHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(
            signedOut ? HttpStatusCode.Unauthorized : failing ? HttpStatusCode.BadGateway : HttpStatusCode.NoContent)));
        var settings = CreateSettings();
        var logger = new LevelLogger();
        using var manager = new JellyfinSessionManager(CreateProxyService(handler, settings), Options.Create(settings), logger);
        Assert.True(await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", CreateHeaders()));

        // The app signed out: Jellyfin refuses the token, and the session ends with one information line.
        signedOut = true;
        logger.Levels.Clear();
        await manager.RunKeepAlivePassAsync();
        Assert.False(manager.HasSession(Key("dev-123")));
        Assert.DoesNotContain(logger.Levels, level => level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Single(logger.Levels, level => level == Microsoft.Extensions.Logging.LogLevel.Information);

        // A real failure still warns and keeps the session.
        signedOut = false;
        Assert.True(await manager.EnsureSessionAsync(Key("dev-123"), "Feishin", "Desktop", "1.0", CreateHeaders()));
        failing = true;
        logger.Levels.Clear();
        await manager.RunKeepAlivePassAsync();
        Assert.True(manager.HasSession(Key("dev-123")));
        Assert.Contains(Microsoft.Extensions.Logging.LogLevel.Warning, logger.Levels);
    }

    private sealed class LevelLogger : Microsoft.Extensions.Logging.ILogger<JellyfinSessionManager>
    {
        public ConcurrentQueue<Microsoft.Extensions.Logging.LogLevel> Levels { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // The synthetic websocket to the unreachable fixture server logs on its own schedule.
            if (!formatter(state, exception).Contains("WEBSOCKET", StringComparison.Ordinal)) Levels.Enqueue(logLevel);
        }
    }

    private static JellyfinSettings CreateSettings() => new()
    {
        Url = "http://127.0.0.1:1",
        ApiKey = "server-api-key",
        ClientName = "Allstarr",
        DeviceName = "Allstarr",
        DeviceId = "allstarr",
        ClientVersion = "1.0"
    };

    private static HeaderDictionary CreateHeaders() => new()
    {
        ["X-Emby-Authorization"] =
            "MediaBrowser Client=\"Feishin\", Device=\"Desktop\", DeviceId=\"dev-123\", Version=\"1.0\", Token=\"abc\""
    };

    [Fact]
    public async Task SameDevice_SeparatesPlaybackDedupeAndSocketCleanupByVerifiedOwner()
    {
        var calls = new ConcurrentBag<string>();
        var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var settings = new JellyfinSettings { Url = "http://127.0.0.1:1" };
        using var manager = new JellyfinSessionManager(CreateProxyService(handler, settings),
            Options.Create(settings), NullLogger<JellyfinSessionManager>.Instance);
        var a = new JellyfinSessionKey("backend", "listener-a", "same-device");
        var b = new JellyfinSessionKey("backend", "listener-b", "same-device");
        foreach (var owner in new[] { a, b })
        {
            await manager.RegisterProxiedWebSocketAsync(owner);
            Assert.True(await manager.EnsureSessionAsync(owner, "Client", "Device", "1", CreateHeaders(),
                new AllstarrPrincipal(Guid.CreateVersion7(), "jellyfin", owner.BackendInstanceId,
                    owner.BackendPrincipalId, owner.BackendPrincipalId, false)));
            manager.UpdatePlayingItem(owner, owner.BackendPrincipalId + "-track", 0);
        }
        var states = manager.GetActivePlaybackStates(TimeSpan.FromMinutes(1));
        Assert.Equal(2, states.Count);
        Assert.All(states, state => Assert.Equal("same-device", state.DeviceId));
        Assert.Equal(2, states.Select(state => state.UserId).Distinct().Count());
        manager.MarkExplicitStop(b, "same-track");
        manager.MarkLocalPlayedSignalSent(b, "same-track");
        Assert.False(manager.WasRecentlyExplicitlyStopped(a, "same-track", TimeSpan.FromMinutes(1)));
        Assert.False(manager.HasSentLocalPlayedSignal(a, "same-track"));
        Assert.True(manager.WasRecentlyExplicitlyStopped(b, "same-track", TimeSpan.FromMinutes(1)));
        Assert.True(manager.HasSentLocalPlayedSignal(b, "same-track"));
        manager.UnregisterProxiedWebSocket(b);
        await manager.RemoveSessionAsync(b);
        Assert.True(manager.HasSession(a));
        Assert.False(manager.HasSession(b));
        Assert.Equal("listener-a-track", manager.GetLastPlayingState(a).ItemId);
        await manager.RunKeepAlivePassAsync();
        Assert.DoesNotContain("/Sessions/Capabilities/Full", calls);
        Assert.False(await manager.EnsureSessionAsync(a, "Client", "Device", "1", CreateHeaders(),
            new AllstarrPrincipal(Guid.CreateVersion7(), "jellyfin", "backend", "listener-b", "Other", false)));
    }

    private static JellyfinSessionKey Key(string deviceId) => new("backend", "backend-user", deviceId);

    private static JellyfinProxyService CreateProxyService(HttpMessageHandler handler, JellyfinSettings settings)
    {
        var httpClientFactory = new TestHttpClientFactory(handler);
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };

        var cache = new DisabledApplicationCache();

        return new JellyfinProxyService(
            httpClientFactory,
            Options.Create(settings),
            httpContextAccessor,
            NullLogger<JellyfinProxyService>.Instance,
            cache,
            new MediaAssetResolver(cache, NullLogger<MediaAssetResolver>.Instance),
            new ConfigurationBuilder().Build());
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;

        public TestHttpClientFactory(HttpMessageHandler handler)
        {
            _client = new HttpClient(handler, disposeHandler: false);
        }

        public HttpClient CreateClient(string name)
        {
            return _client;
        }
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return _handler(request, cancellationToken);
        }
    }
}
