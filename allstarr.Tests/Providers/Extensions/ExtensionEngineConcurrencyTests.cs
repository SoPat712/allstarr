using System.Collections.Concurrent;
using System.Net;
using allstarr.Core.Extensions;
using allstarr.Services.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class ExtensionEngineConcurrencyTests : IDisposable
{
    private const string Manifest = """
        {"id":"fixture","name":"Fixture","displayName":"Fixture","version":"1.0.0","sdkVersion":"1","entryPoint":"index.js",
         "capabilities":[{"kind":"Metadata","hooks":["searchTracks"],"accountScopes":[],"accountRequired":false}],"permissions":[]}
        """;

    private const string Script = """
        var remembered = null;
        registerExtension({
          searchTracks: function(request) {
            if (request.mode === 'hold') {
              fetch('https://catalog.example.test/login');
              storage.set('token', 'shared-token');
              remembered = 'first-engine-only';
              return { body: fetch('https://catalog.example.test/hold').text() };
            }
            var checked = fetch('https://catalog.example.test/check').text();
            return { body: checked, token: storage.get('token'), remembered: remembered };
          },
          cleanup: function() { fetch('https://catalog.example.test/bye'); return {}; }
        });
        """;

    private readonly string root = Path.Combine(Path.GetTempPath(), "allstarr-engine-tests", Guid.NewGuid().ToString("N"));
    private readonly HoldingHandler handler = new();

    [Fact]
    public async Task SecondCallRunsWhileTheFirstWaitsOnItsWebRequest()
    {
        var sandbox = Create(engines: 2);
        var first = Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"hold"}"""));
        await handler.HoldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"check"}"""))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(first.IsCompleted);
        Assert.Contains("\"body\":\"checked\"", second);
        Assert.Equal(2, sandbox.EngineCount);
        handler.Release.SetResult();
        Assert.Contains("\"body\":\"held\"", await first.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task OneEngineStillRunsCallsOneAtATime()
    {
        var sandbox = Create(engines: 1);
        var first = Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"hold"}"""));
        await handler.HoldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"check"}"""));
        await Task.Delay(500);

        Assert.False(second.IsCompleted);
        Assert.Equal(0, handler.CheckRequests);
        handler.Release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("\"body\":\"checked\"", await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, sandbox.EngineCount);
    }

    [Fact]
    public async Task QuietExtensionKeepsUsingItsFirstEngine()
    {
        handler.Release.SetResult();
        var sandbox = Create(engines: 2);

        for (var index = 0; index < 3; index++)
            await Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"check"}"""));

        Assert.Equal(1, sandbox.EngineCount);
    }

    [Fact]
    public async Task EnginesShareStorageAndCookiesButNotScriptGlobals()
    {
        var sandbox = Create(engines: 2);
        var first = Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"hold"}"""));
        await handler.HoldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await Task.Run(() => sandbox.InvokeJson("searchTracks", """{"mode":"check"}"""))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("\"token\":\"shared-token\"", second);
        Assert.Contains("\"remembered\":null", second);
        Assert.Contains("sid=one", Assert.Single(handler.CheckCookies));
        handler.Release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        sandbox.Cleanup();
        Assert.Equal(2, handler.CleanupRequests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void EngineCountSettingRejectsValuesOutsideItsRange(int engines)
    {
        Assert.Equal(2, new ExtensionExecutionOptions().GetEnginesPerExtension());
        Assert.Throws<InvalidOperationException>(() =>
            new ExtensionExecutionOptions { EnginesPerExtension = engines }.GetEnginesPerExtension());
    }

    private ExtensionSandbox Create(int engines)
    {
        Directory.CreateDirectory(root);
        return new ExtensionSandbox(root, Manifest, Script, new Factory(handler), NullLogger.Instance,
            new ExtensionRuntimePermissionSet(new HashSet<string>(["https://catalog.example.test/"]),
                new HashSet<string>(["token"]), new HashSet<string>()),
            runtimeStateDirectory: root, engines: engines);
    }

    public void Dispose()
    {
        handler.Release.TrySetResult();
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class HoldingHandler : HttpMessageHandler
    {
        private int checkRequests;
        private int cleanupRequests;
        public TaskCompletionSource HoldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> CheckCookies { get; } = new();
        public int CheckRequests => Volatile.Read(ref checkRequests);
        public int CleanupRequests => Volatile.Read(ref cleanupRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/login":
                    var login = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("in") };
                    login.Headers.Add("Set-Cookie", "sid=one; Path=/");
                    return login;
                case "/hold":
                    HoldStarted.TrySetResult();
                    await Release.Task.WaitAsync(cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("held") };
                case "/check":
                    Interlocked.Increment(ref checkRequests);
                    CheckCookies.Enqueue(request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join("; ", cookies) : "");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("checked") };
                default:
                    Interlocked.Increment(ref cleanupRequests);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
        }
    }
}
