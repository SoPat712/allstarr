using System.Net;
using System.Text.Json;
using allstarr.Providers.Extensions;
using Microsoft.AspNetCore.DataProtection;

namespace allstarr.Tests;

public sealed class ExtensionSessionRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "session-retention", Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 10, 17, 8, 10, 0, TimeSpan.Zero));
    private readonly IDataProtector _protector = new EphemeralDataProtectionProvider().CreateProtector("test");
    private readonly List<(string Level, string Code, string Message)> _logs = [];
    private readonly Handler _handler = new();

    [Theory]
    [InlineData(401, "<html>proxy rejected</html>", "verification_required")]
    [InlineData(428, "{}", "verification_required")]
    [InlineData(503, "{}", "provider_unavailable")]
    [InlineData(502, "{\"origin\":\"gateway\",\"code\":\"SESSION_INVALID\",\"action\":\"bootstrap_session\"}", "provider_unavailable")]
    [InlineData(401, "{\"origin\":\"provider\",\"code\":\"SESSION_INVALID\",\"action\":\"bootstrap_session\"}", "verification_required")]
    public async Task SignedFetch_AmbiguousFailureRetainsStoredSessionAndRecordsSafeReason(int status, string body, string reason)
    {
        var client = await SignedInAsync();
        var before = File.ReadAllBytes(StatePath());
        _handler.Status = (HttpStatusCode)status;
        _handler.Body = body;

        client.SignedFetch("GET", "/catalog?private=value", null, null);

        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        var view = await client.ViewAsync(default);
        Assert.Equal(ExtensionSessionStates.SignedIn, view.State);
        Assert.Equal(reason, view.ReasonCode);
        Assert.Equal(reason, view.LastRenewalFailure);
        var log = Assert.Single(_logs, item => item.Code == "session.retained");
        Assert.Equal("session.retained", log.Code);
        Assert.Contains($"status={status}", log.Message);
        Assert.Contains("call=signed_fetch", log.Message);
        Assert.Contains("time_left=true", log.Message);
        AssertSafeLogs();
        _handler.Status = HttpStatusCode.OK;
        _handler.Body = "{}";
        client.SignedFetch("GET", "/catalog", null, null);
        Assert.Null((await client.ViewAsync(default)).ReasonCode);
    }

    [Theory]
    [InlineData(401, "SESSION_INVALID", "bootstrap_session", false)]
    [InlineData(428, "VERIFY_REQUIRED", "verify", false)]
    [InlineData(401, "SESSION_INVALID", "bootstrap_session", true)]
    public async Task ExplicitGatewayRejectionClearsSessionAndRecordsContract(int status, string code, string action, bool refresh)
    {
        var client = await SignedInAsync(refresh);
        _handler.Status = (HttpStatusCode)status;
        _handler.Body = JsonSerializer.Serialize(new { origin = "gateway", code, action });

        if (refresh) await client.RefreshDueAsync(default);
        else client.SignedFetch("GET", "/catalog", null, null);

        var view = await client.ViewAsync(default);
        Assert.NotEqual(ExtensionSessionStates.SignedIn, view.State);
        var log = Assert.Single(_logs, item => item.Code == "session.reset");
        Assert.Contains($"status={status}", log.Message);
        Assert.Contains("origin=gateway", log.Message);
        Assert.Contains($"code={code}", log.Message);
        Assert.Contains($"action={action}", log.Message);
        Assert.Contains(refresh ? "call=refresh" : "call=signed_fetch", log.Message);
        Assert.Contains("time_left=true", log.Message);
        AssertSafeLogs();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TransportFailureRetainsSessionAndRetries(bool refresh, bool timeout)
    {
        var client = await SignedInAsync(refresh);
        var before = File.ReadAllBytes(StatePath());
        _handler.Failure = timeout ? new OperationCanceledException() : new HttpRequestException(HttpRequestError.NameResolutionError, "private failure");

        if (refresh) await client.RefreshDueAsync(default);
        else if (timeout) Assert.ThrowsAny<OperationCanceledException>(() => client.SignedFetch("GET", "/catalog", null, null));
        else client.SignedFetch("GET", "/catalog", null, null);

        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        Assert.Equal(timeout ? "provider_unavailable" : "network_not_ready", (await client.ViewAsync(default)).LastRenewalFailure);
        Assert.Contains(_logs, item => item.Code == "session.retained");
        AssertSafeLogs();
        _handler.Failure = null;
        if (refresh) Assert.Null((await client.RefreshDueAsync(default))!.LastRenewalFailure);
        else client.SignedFetch("GET", "/catalog", null, null);
        Assert.Null((await client.ViewAsync(default)).LastRenewalFailure);
    }

    [Fact]
    public async Task ARefusalHoldsUntilTheTimeTheServiceNamed_ForThatKindOfRequestOnly()
    {
        var client = await SignedInAsync();
        (_handler.Status, _handler.RetryAfter) = (HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(50));
        Dictionary<string, object> Fetch(string path) => (Dictionary<string, object>)client.SignedFetch("GET", path, null, null);
        Assert.Equal(429, Fetch("/catalog/search?private=value")["status"]);
        var sent = _handler.Requests;

        _clock.Advance(TimeSpan.FromMinutes(20));
        _handler.Status = HttpStatusCode.OK;
        var held = Fetch("/catalog/album/1");

        Assert.Equal((429, false, 1800, sent), ((int)held["status"], (bool)held["ok"], (int)held["retryAfterSeconds"], _handler.Requests));
        Assert.Equal("1800", ((IReadOnlyDictionary<string, object>)held["headers"])["retry-after"]);
        Assert.Equal(true, Fetch("/dl/fixture")["ok"]);
        Assert.Equal(true, Fetch("/other/search")["ok"]);
        Assert.Single(_logs, item => item.Code == "session.paused");
        AssertSafeLogs();
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(true, Fetch("/catalog/album/1")["ok"]);
    }

    [Fact]
    public async Task OnlyAFewShortRefusalsAreKept()
    {
        var client = await SignedInAsync();
        _handler.Status = HttpStatusCode.TooManyRequests;
        _handler.Body = new string('x', 1024 * 1024);
        Dictionary<string, object> Fetch(string path) => (Dictionary<string, object>)client.SignedFetch("GET", path, null, null);
        for (var route = 0; route < 70; route++)
        {
            _handler.RetryAfter = TimeSpan.FromMinutes(10 + route / 2);
            Fetch($"/route{route}/search");
        }

        _handler.Status = HttpStatusCode.OK;

        Assert.Equal(true, Fetch("/route0/search")["ok"]);
        var held = Fetch("/route69/search");
        Assert.Equal((429, ""), ((int)held["status"], (string)held["body"]));
    }

    [Fact]
    public async Task ASongRefusedForAMomentIsAskedForAgain_AndANewSignInStartsAfresh()
    {
        var client = await SignedInAsync();
        object Status(string path) => ((Dictionary<string, object>)client.SignedFetch("POST", path, "{}", null))["status"];
        (_handler.Status, _handler.RetryAfter) = (HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(9));
        Assert.Equal(429, Status("/dl/fixture"));
        _handler.Status = HttpStatusCode.OK;
        Assert.Equal(200, Status("/dl/fixture"));

        (_handler.Status, _handler.RetryAfter) = (HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(5));
        Assert.Equal(429, Status("/dl/fixture"));
        _handler.Status = HttpStatusCode.OK;
        Assert.Equal(429, Status("/dl/fixture"));
        Assert.Equal(200, Status("/dl/another"));
        _handler.ExchangeBody = SessionBody(_clock.GetUtcNow().AddHours(6)).Replace("private-session", "another-session", StringComparison.Ordinal);
        await client.CompleteGrantViewAsync("fixture-grant", default);
        Assert.Equal(200, Status("/dl/fixture"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableStoredSessionIsSetAsideOnceAndCountsAsSignedOut(bool validProtection)
    {
        await SignedInAsync();
        var contents = validProtection ? _protector.Protect("null") : "unreadable protected file";
        File.WriteAllText(StatePath(), contents);
        _logs.Clear();
        var client = Client();

        var view = await client.ViewAsync(default);
        Assert.Equal(ExtensionSessionStates.SignedOut, view.State);
        Assert.Equal("session_unreadable", view.ReasonCode);
        Assert.Equal(ExtensionSessionStates.SignedOut, (await client.ViewAsync(default)).State);

        Assert.Equal(contents, File.ReadAllText(SetAsidePath()));
        Assert.NotEqual(contents, File.ReadAllText(StatePath()));
        var log = Assert.Single(_logs, item => item.Code == "session.load-failed");
        Assert.Equal("warning", log.Level);
        Assert.Contains(validProtection ? "reason=invalid_record" : "reason=protection_failed", log.Message, StringComparison.Ordinal);
        Assert.Equal(ExtensionSessionStates.SignedIn, (await client.CompleteGrantViewAsync("fixture-grant", default)).State);
        Assert.Null((await client.ViewAsync(default)).ReasonCode);
        AssertSafeLogs();
    }

    [Fact]
    public async Task ExpiredRestoreRetriesAfterNetworkFailure()
    {
        var client = await SignedInAsync(refresh: true);
        _clock.Advance(TimeSpan.FromHours(1));
        var before = File.ReadAllBytes(StatePath());
        _handler.Failure = new HttpRequestException(HttpRequestError.ConnectionError, "private failure");

        var failed = await client.RefreshDueAsync(default);

        Assert.Equal("network_not_ready", failed!.LastRenewalFailure);
        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        _handler.Failure = null;
        _handler.BootstrapBody = SessionBody(_clock.GetUtcNow().AddHours(6));
        Assert.True((await client.RefreshDueAsync(default))!.Restored);
        Assert.Contains(_logs, item => item.Code == "session.retained" && item.Message.Contains("call=restore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingProtectionKeysSetTheSessionAsideWithoutFailingCallers()
    {
        await SignedInAsync();
        var before = File.ReadAllBytes(StatePath());
        var unreadable = Client(protector: new EphemeralDataProtectionProvider().CreateProtector("test"));

        Assert.Equal(ExtensionSessionStates.SignedOut, (await unreadable.ClearViewAsync(default)).State);
        Assert.False(((ExtensionSignedSessionStatus)unreadable.Status()).Authenticated);

        // The moved copy is untouched, so it can still be read with the original keys.
        Assert.Equal(before, File.ReadAllBytes(SetAsidePath()));
        Assert.Contains(_logs, item => item.Code == "session.load-failed" && item.Level == "warning" &&
            item.Message.Contains("reason=protection_failed", StringComparison.Ordinal));
        AssertSafeLogs();
    }

    [Fact]
    public async Task UnavailableProtectionKeyFileCountsAsSignedOutAndKeepsTheFile()
    {
        await SignedInAsync();
        var before = File.ReadAllBytes(StatePath());
        _logs.Clear();
        var client = Client(protector: new UnavailableProtector());

        Assert.Equal(ExtensionSessionStates.SignedOut, (await client.ViewAsync(default)).State);
        Assert.Equal(ExtensionSessionStates.SignedOut, (await client.ViewAsync(default)).State);

        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        Assert.Empty(Directory.GetFiles(_root, "*" + ExtensionSignedSessionClient.UnreadableSuffix + "*"));
        var log = Assert.Single(_logs, item => item.Code == "session.load-failed");
        Assert.Contains("reason=read_failed", log.Message, StringComparison.Ordinal);
        AssertSafeLogs();
    }

    [Theory]
    [InlineData(401)]
    [InlineData(428)]
    [InlineData(503)]
    public async Task RestoreRetriesAmbiguousHttpFailuresWithoutClearing(int status)
    {
        var client = await SignedInAsync(refresh: true);
        _clock.Advance(TimeSpan.FromHours(1));
        var before = File.ReadAllBytes(StatePath());
        _handler.BootstrapStatus = (HttpStatusCode)status;
        _handler.BootstrapBody = "{}";

        await client.RefreshDueAsync(default);
        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        Assert.Contains(_logs, item => item.Code == "session.retained" && item.Message.Contains("call=restore", StringComparison.Ordinal));
        _handler.BootstrapStatus = HttpStatusCode.OK;
        _handler.BootstrapBody = SessionBody(_clock.GetUtcNow().AddHours(6));
        Assert.True((await client.RefreshDueAsync(default))!.Restored);
    }

    [Fact]
    public async Task RenewalTimeoutUsesInjectedClockAndRetainsSession()
    {
        var client = await SignedInAsync(refresh: true);
        var before = File.ReadAllBytes(StatePath());
        _handler.WaitForCancellation = true;
        var renewal = client.RefreshDueAsync(default);
        await _handler.Waiting.Task;
        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal("provider_unavailable", (await renewal)!.LastRenewalFailure);
        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        Assert.Contains(_logs, item => item.Code == "session.retained");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(428)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task RefreshHttpFailureKeepsSessionAndLogs(int status)
    {
        var client = await SignedInAsync(refresh: true);
        var before = File.ReadAllBytes(StatePath());
        _handler.Status = (HttpStatusCode)status;
        var view = await client.RefreshDueAsync(default);
        Assert.Equal(ExtensionSessionStates.SignedIn, view!.State);
        Assert.Equal(before, File.ReadAllBytes(StatePath()));
        Assert.Contains(_logs, item => item.Code == "session.retained" && item.Message.Contains("call=refresh", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UserClearRecordsResetBeforeRemovingCredentials()
    {
        var client = await SignedInAsync();
        await client.ClearViewAsync(default);
        Assert.Equal(ExtensionSessionStates.SignedOut, (await client.ViewAsync(default)).State);
        Assert.Contains(_logs, item => item.Code == "session.reset" && item.Message.Contains("call=user_clear", StringComparison.Ordinal));
    }

    private async Task<ExtensionSignedSessionClient> SignedInAsync(bool refresh = false)
    {
        _handler.ExchangeBody = SessionBody(_clock.GetUtcNow().AddMinutes(refresh ? 30 : 180));
        var client = Client(refresh);
        Assert.Equal(ExtensionSessionStates.SignedIn, (await client.CompleteGrantViewAsync("fixture-grant", default)).State);
        return client;
    }

    private ExtensionSignedSessionClient Client(bool refresh = false, IDataProtector? protector = null) => new(
        new("fixture", new Uri("https://api.example.test/"), "1.0", "test", "fixture://callback", "sig", "X-Sig-", 30,
            new("/bootstrap", "/challenge", "/exchange", refresh ? "/refresh" : null)),
        new TestHttpClientFactory(_handler), protector ?? _protector, new HashSet<string> { "https://api.example.test/" }, _root, "signed-demo",
        timeProvider: _clock, logSink: (level, code, message) => _logs.Add((level, code, message)));

    private string StatePath() => Assert.Single(Directory.GetFiles(_root, "*.protected"));
    private string SetAsidePath() => Assert.Single(Directory.GetFiles(_root, "*" + ExtensionSignedSessionClient.UnreadableSuffix + "-*"));
    private static string SessionBody(DateTimeOffset expiry) => JsonSerializer.Serialize(new
    {
        session_id = "private-session",
        session_secret = "private-secret",
        expires_at = expiry.ToString("O")
    });

    private void AssertSafeLogs()
    {
        var text = JsonSerializer.Serialize(_logs.Select(item => item.Message));
        foreach (var value in new[] { "private-session", "private-secret", "private failure", "fixture-grant", "<html>", "catalog?" })
            Assert.DoesNotContain(value, text, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class UnavailableProtector : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => throw new InvalidOperationException();
        public byte[] Unprotect(byte[] protectedData) => throw new FileNotFoundException("private failure");
    }

    private sealed class Handler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode BootstrapStatus { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = "{}";
        public string ExchangeBody { get; set; } = "{}";
        public string BootstrapBody { get; set; } = "{\"challenge_id\":\"fixture\"}";
        public Exception? Failure { get; set; }
        public bool WaitForCancellation { get; set; }
        public TimeSpan? RetryAfter { get; set; }
        public int Requests { get; private set; }
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (WaitForCancellation)
            {
                Waiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (Failure != null) throw Failure;
            var path = request.RequestUri!.AbsolutePath;
            var body = path == "/exchange" ? ExchangeBody : path == "/bootstrap" ? BootstrapBody : Body;
            if (path == "/refresh" && Status == HttpStatusCode.OK && Body == "{}")
                body = SessionBody(new DateTimeOffset(2026, 10, 18, 0, 0, 0, TimeSpan.Zero));
            var response = new HttpResponseMessage(path == "/exchange" ? HttpStatusCode.OK : path == "/bootstrap" ? BootstrapStatus : Status)
            {
                RequestMessage = request,
                Content = new StringContent(body)
            };
            if (response.StatusCode == HttpStatusCode.TooManyRequests && RetryAfter is { } wait) response.Headers.RetryAfter = new(wait);
            return response;
        }
    }
}
