using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Extensions;
using Microsoft.AspNetCore.DataProtection;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace allstarr.Tests;

/// <summary>A sign-in service whose extensions share one sign-in; it checks every proof as the real one does.</summary>
internal sealed class SharedSignInGateway(TimeProvider clock) : HttpMessageHandler, IHttpClientFactory
{
    private readonly object _gate = new();
    private readonly HashSet<string> _receipts = [];
    private int _issued;
    public List<(string Path, Dictionary<string, string> Headers, string Body)> Requests { get; } = [];
    public HashSet<string> Listed { get; } = [];
    public HttpStatusCode ListStatus { get; set; } = HttpStatusCode.OK;
    public HttpStatusCode SharedStatus { get; set; } = HttpStatusCode.OK;
    public DateTimeOffset? SupporterUntil { get; set; }
    public string? BrowserGrant { get; set; }
    public int BrowserCalls { get; private set; }
    public const string Grant = "gr_ordinary0000000000000000";
    public const string SupporterGrant = "gr_supporter000000000000000";
    public const string SupporterCode = "482913";
    public HttpStatusCode CodeStatus { get; set; } = HttpStatusCode.OK;
    public bool SessionsEnded { get; set; }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    public void ForgetReceipts() { lock (_gate) _receipts.Clear(); }
    public int Count(string path) { lock (_gate) return Requests.Count(item => item.Path.EndsWith(path, StringComparison.Ordinal)); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(item => item.Key, item => string.Join(",", item.Value), StringComparer.OrdinalIgnoreCase);
        var sent = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((path, headers, sent));
            var (status, body) = Answer(request.RequestUri, path, headers, sent);
            return new(status) { RequestMessage = request, Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private (HttpStatusCode, string) Answer(Uri uri, string path, Dictionary<string, string> headers, string sent)
    {
        if (uri.Host == "verifier.test")
        {
            BrowserCalls++;
            return (HttpStatusCode.OK, JsonSerializer.Serialize(new { callback_url = "spotiflac://session-grant?grant=" + BrowserGrant }));
        }
        if (path == "/.well-known/mornye-device-catalog.json")
            return (ListStatus, JsonSerializer.Serialize(new
            {
                version = 1,
                scopes = new[] { new { basePath = "/v2", @namespace = "shared-v2", packages = Listed.Select(hash => new { id = "fixture", version = "8.0.0", sha256 = hash }) } }
            }));
        if (path == "/v2/bootstrap")
        {
            if (!headers.TryGetValue("x-mornye-device-key", out var key)) return (HttpStatusCode.OK, "{\"challenge_id\":\"own\"}");
            if (SharedStatus != HttpStatusCode.OK) return (SharedStatus, "{}");
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            Check(key, headers["x-mornye-device-proof"], "bootstrap", query["app_version"]!, query["install_id"]!, "extension",
                headers["x-mornye-device-time"], headers["x-mornye-device-nonce"], headers["x-mornye-device-receipt"]);
            _keys[query["install_id"]!] = key;
            // A receipt signs in, but never as a supporter: the service marks only the session a supporter's code was for.
            return _receipts.Contains(headers["x-mornye-device-receipt"])
                ? (HttpStatusCode.OK, Session(false, null))
                : (HttpStatusCode.OK, "{\"challenge_id\":\"shared\",\"device_verification\":1,\"auth_url\":\"https://elsewhere.example.test/\"}");
        }
        if (path == "/v2/challenge/verify")
        {
            var asked = JsonDocument.Parse(sent).RootElement;
            Assert.Equal("shared", asked.GetProperty("challenge_id").GetString());
            if (CodeStatus != HttpStatusCode.OK) return (CodeStatus, "{\"error\":\"refused\"}");
            if (asked.GetProperty("supporter_action").GetString() != "confirm") return (HttpStatusCode.OK, "{\"ok\":true}");
            return asked.GetProperty("code").GetString() == SupporterCode
                ? (HttpStatusCode.OK, JsonSerializer.Serialize(new { grant = SupporterGrant })) : (HttpStatusCode.Forbidden, "{}");
        }
        if (path == "/v2/session/exchange")
        {
            var body = JsonDocument.Parse(sent).RootElement;
            if (!body.TryGetProperty("device_proof", out var proof)) return (HttpStatusCode.OK, Session(false, null));
            var install = body.GetProperty("install_id").GetString()!;
            var grant = body.GetProperty("grant").GetString()!;
            Check(_keys[install], proof.GetString()!, "exchange", body.GetProperty("app_version").GetString()!, install, "extension", grant);
            var receipt = $"{clock.GetUtcNow().ToUnixTimeMilliseconds()}.sess_{++_issued:D20}.{new string('t', 43)}";
            // A supporter's answer carries no receipt.
            if (grant == SupporterGrant) return (HttpStatusCode.OK, Session(true, null));
            _receipts.Add(receipt);
            return (HttpStatusCode.OK, Session(false, receipt));
        }
        if (SessionsEnded && path == "/v2/tickets")
            return (HttpStatusCode.Unauthorized, "{\"error\":\"SESSION_INVALID\",\"code\":\"SESSION_INVALID\",\"origin\":\"gateway\",\"action\":\"bootstrap_session\"}");
        return path.EndsWith("/refresh", StringComparison.Ordinal) ? (HttpStatusCode.OK, Session(false, null)) : (HttpStatusCode.OK, "{}");
    }

    private readonly Dictionary<string, string> _keys = [];
    private int _sessions;

    private string Session(bool supporter, string? receipt)
    {
        var values = new Dictionary<string, object>
        {
            ["session_id"] = $"session-{++_sessions}",
            ["session_secret"] = "fixture-secret",
            ["expires_at"] = clock.GetUtcNow().AddHours(6).ToString("O")
        };
        if (receipt != null) values["device_receipt"] = receipt;
        if (supporter)
        {
            values["auth_type"] = "verified_supporter";
            if (SupporterUntil is { } until) values["supporter_access_expires_at"] = until.ToString("O");
        }
        return JsonSerializer.Serialize(values);
    }

    private static void Check(string key, string proof, params string[] fields)
    {
        static byte[] Bytes(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));
        Assert.Equal("device-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Bytes(key))).ToLowerInvariant(), fields[2]);
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(Bytes(key)));
        var message = Encoding.UTF8.GetBytes(string.Join('\n', fields.Prepend("MORNYE-V2-DEVICE-V1")));
        verifier.BlockUpdate(message, 0, message.Length);
        Assert.True(verifier.VerifySignature(Bytes(proof)));
    }
}

public sealed class ExtensionSharedSignInTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "allstarr-shared-sign-in-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly IDataProtector _protector = new EphemeralDataProtectionProvider().CreateProtector("fixture");
    private readonly SharedSignInGateway _gateway;
    private readonly ExtensionSharedSignIns _signIns;

    public ExtensionSharedSignInTests()
    {
        _gateway = new(_clock) { SupporterUntil = _clock.GetUtcNow().AddDays(30) };
        _signIns = SignIns();
        foreach (var name in new[] { "one", "two", "three" }) _gateway.Listed.Add(name);
    }

    private ExtensionSharedSignIns SignIns() => new(Path.Combine(_root, "shared"), _protector, _clock);

    private static ExtensionSignedSessionConfig Config(string name, bool shared = true) => new("shared-v2", new Uri("https://api.zarz.moe/v2"), name + "@1.0.0",
        "extension", "spotiflac://session-grant", "FIXTURE-HMAC-V1", "X-Test-", 300, new("/bootstrap", "/challenge", "/session/exchange", "/session/refresh"), shared);

    private ExtensionSignedSessionClient Client(string name, Guid? owner = null, ExtensionSharedSignIns? signIns = null, List<string>? log = null) =>
        new(Config(name), _gateway, _protector, new HashSet<string>(["https://api.zarz.moe/"]), Path.Combine(_root, name), name, timeProvider: _clock,
            logSink: (_, _, message) => log?.Add(message))
        {
            Shared = (signIns ?? _signIns).For(Config(name), owner, name, "8.0.0")
        };

    [Fact]
    public async Task OneVerificationSignsInEveryExtensionOfTheService()
    {
        var one = Client("one");
        var started = await one.StartVerificationViewAsync(default);
        Assert.Equal(ExtensionSessionStates.VerificationPending, started.State);
        // Always the service's own page, whatever address the answer carries.
        Assert.StartsWith("https://api.zarz.moe/v2/challenge?id=shared&", started.VerificationUrl, StringComparison.Ordinal);
        Assert.Equal(ExtensionSessionStates.SignedIn, (await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default)).State);

        var two = await Client("two").StartVerificationViewAsync(default);

        Assert.Equal(ExtensionSessionStates.SignedIn, two.State);
        Assert.Null(two.VerificationUrl);
        Assert.Equal(1, _gateway.Count("/exchange"));
        _clock.Advance(TimeSpan.FromHours(5.5));
        Assert.Null((await one.RefreshDueAsync(default))!.LastRenewalFailure);
        var renewal = JsonDocument.Parse(_gateway.Requests.Last().Body).RootElement.GetProperty("install_id").GetString();
        Assert.StartsWith("device-", renewal, StringComparison.Ordinal);
        // Another person's own connection is verified by itself.
        Assert.Equal(ExtensionSessionStates.VerificationPending, (await Client("three", Guid.NewGuid()).StartVerificationViewAsync(default)).State);
    }

    [Fact]
    public async Task TheSharedSignInOutlivesARestart_AndNothingOfItIsStoredInTheClear()
    {
        var one = Client("one");
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);

        Assert.Equal(ExtensionSessionStates.SignedIn, (await Client("two", signIns: SignIns()).StartVerificationViewAsync(default)).State);
        Assert.All(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), file => Assert.DoesNotContain("sess_", File.ReadAllText(file), StringComparison.Ordinal));
        Assert.Single(_gateway.Requests.Where(item => item.Path == "/v2/bootstrap").Select(item => item.Headers["x-mornye-device-key"]).Distinct());
    }

    [Fact]
    public async Task ASupportersPageOpensWhileSignedIn_AndItsSignInIsThatExtensionsAlone()
    {
        var (one, two) = (Client("one"), Client("two"));
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);
        await two.StartVerificationViewAsync(default);
        Assert.False(one.SupporterAccess()!.Active);

        var page = await one.StartSupporterVerificationViewAsync(default);
        Assert.NotNull(page.VerificationUrl);
        Assert.Equal(ExtensionSessionStates.SignedIn, page.State);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var done = await one.CompleteGrantViewAsync(SharedSignInGateway.SupporterGrant, default);

        Assert.Equal(ExtensionSessionStates.SignedIn, done.State);
        Assert.Null(done.ReasonCode);
        Assert.Equal((true, _gateway.SupporterUntil), (one.SupporterAccess()!.Active, one.SupporterAccess()!.Until));
        // The service didn't mark the other extension, and a sign-in that works is left alone, a supporter's too.
        Assert.False(two.SupporterAccess()!.Active);
        var requests = _gateway.Count("/bootstrap");
        Assert.False(await two.UseSharedSignInAsync(default));
        Assert.False(await one.UseSharedSignInAsync(default));
        Assert.Equal(requests, _gateway.Count("/bootstrap"));
        Assert.True(one.SupporterAccess()!.Active);
    }

    [Fact]
    public async Task ASupporterSignsInWithAnEmailAndItsCode_WhileTheOldSignInStays()
    {
        const string email = "someone@example.com";
        var logged = new List<string>();
        var one = Client("one", log: logged);
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);
        Assert.Equal("supporter_email_required", (await one.SendSupporterCodeAsync("nobody", default)).ReasonCode);

        var sent = await one.SendSupporterCodeAsync($" {email} ", default);
        Assert.Equal((ExtensionSessionStates.SignedIn, null), (sent.State, sent.ReasonCode));
        Assert.Equal("s•••@example.com", one.SupporterAccess()!.Code!.Email);
        Assert.Equal("supporter_code_wait", (await one.SendSupporterCodeAsync(null, default)).ReasonCode);
        _clock.Advance(TimeSpan.FromSeconds(46));
        Assert.Null((await one.SendSupporterCodeAsync(null, default)).ReasonCode);
        // A mistyped code can be typed again.
        Assert.Equal("supporter_code_rejected", (await one.CompleteSupporterCodeAsync("111111", default)).ReasonCode);
        Assert.NotNull(one.SupporterAccess()!.Code);
        var done = await one.CompleteSupporterCodeAsync("482 913", default);

        Assert.Equal((ExtensionSessionStates.SignedIn, null), (done.State, done.ReasonCode));
        var access = one.SupporterAccess()!;
        Assert.Equal((true, "s•••@example.com", null), (access.Active, access.Email, access.Code));
        var asked = _gateway.Requests.Where(item => item.Path == "/v2/challenge/verify").ToArray();
        Assert.Equal(["send", "resend", "confirm", "confirm"], asked.Select(item => JsonDocument.Parse(item.Body).RootElement.GetProperty("supporter_action").GetString()));
        Assert.Equal(email, JsonDocument.Parse(asked[1].Body).RootElement.GetProperty("email").GetString());
        Assert.All(asked, item => Assert.Equal("Allstarr", item.Headers["User-Agent"]));
        Assert.All(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), file => Assert.DoesNotContain(email, File.ReadAllText(file), StringComparison.Ordinal));
        Assert.All(logged, line => Assert.False(line.Contains(email, StringComparison.Ordinal) || line.Contains(SharedSignInGateway.SupporterCode, StringComparison.Ordinal)));
        // The email is known after a restart too, until it is forgotten.
        Assert.Null((await Client("two", signIns: SignIns()).SendSupporterCodeAsync(null, default)).ReasonCode);
        await one.CancelSupporterCodeAsync(forget: true, default);
        Assert.Null(one.SupporterAccess()!.Email);
        Assert.Equal(ExtensionSessionStates.SignedIn, (await one.ViewAsync(default)).State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "supporter_code_not_sent")]
    [InlineData(HttpStatusCode.TooManyRequests, "supporter_code_wait")]
    [InlineData(HttpStatusCode.NotFound, "supporter_code_expired")]
    [InlineData(HttpStatusCode.BadGateway, "provider_unavailable")]
    public async Task ACodeThatIsNotSentLeavesTheSignInAsItWas(HttpStatusCode status, string reason)
    {
        var one = Client("one");
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);
        _gateway.CodeStatus = status;

        var refused = await one.SendSupporterCodeAsync("someone@example.com", default);

        Assert.Equal((ExtensionSessionStates.SignedIn, reason), (refused.State, refused.ReasonCode));
        Assert.Equal((null, null), (one.SupporterAccess()!.Code, one.SupporterAccess()!.Email));
        Assert.Equal("supporter_code_expired", (await one.CompleteSupporterCodeAsync(SharedSignInGateway.SupporterCode, default)).ReasonCode);
    }

    [Fact]
    public async Task ACodeOnItsWayStillCounts_WhenTheServiceEndsTheOldSignIn()
    {
        var one = Client("one");
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);
        await one.SendSupporterCodeAsync("someone@example.com", default);
        _gateway.SessionsEnded = true;
        _gateway.ForgetReceipts();
        one.SignedFetch("GET", "/tickets", null, null);
        Assert.NotEqual(ExtensionSessionStates.SignedIn, (await one.ViewAsync(default)).State);

        var done = await one.CompleteSupporterCodeAsync(SharedSignInGateway.SupporterCode, default);

        Assert.Equal((ExtensionSessionStates.SignedIn, null), (done.State, done.ReasonCode));
        Assert.True(one.SupporterAccess()!.Active);
    }

    [Fact]
    public async Task ACodeIsAwaitedForTenMinutes_OrUntilItIsCancelled()
    {
        var one = Client("one");
        await one.SendSupporterCodeAsync("someone@example.com", default);
        await one.CancelSupporterCodeAsync(forget: false, default);
        Assert.Null(one.SupporterAccess()!.Code);
        Assert.Equal(ExtensionSessionStates.SignedOut, (await one.ViewAsync(default)).State);

        await one.SendSupporterCodeAsync("someone@example.com", default);
        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(one.SupporterAccess()!.Code);
        Assert.Equal("supporter_code_expired", (await one.CompleteSupporterCodeAsync(SharedSignInGateway.SupporterCode, default)).ReasonCode);
    }

    [Fact]
    public async Task ASupportersAccessLastsThroughRenewals_AndEndsWhenAnOrdinarySignInTakesItsPlace()
    {
        var one = Client("one");
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);
        await one.SendSupporterCodeAsync("someone@example.com", default);
        await one.CompleteSupporterCodeAsync(SharedSignInGateway.SupporterCode, default);
        _clock.Advance(TimeSpan.FromHours(5.5));
        Assert.Null((await one.RefreshDueAsync(default))!.LastRenewalFailure);
        Assert.Equal((true, _gateway.SupporterUntil), (one.SupporterAccess()!.Active, one.SupporterAccess()!.Until));

        _clock.Advance(TimeSpan.FromHours(7));
        Assert.Equal(ExtensionSessionStates.SignedIn, (await one.StartVerificationViewAsync(default)).State);

        Assert.Equal((false, true), (one.SupporterAccess()!.Active, one.SupporterAccess()!.Ended));
        Assert.Equal("s•••@example.com", one.SupporterAccess()!.Email);
        await one.ClearViewAsync(default);
        Assert.False(one.SupporterAccess()!.Ended);
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("refused")]
    [InlineData("no-list")]
    public async Task WhereTheServiceDoesNotShareASignIn_TheExtensionSignsInOnItsOwn(string reason)
    {
        if (reason == "unlisted") _gateway.Listed.Clear();
        else if (reason == "refused") _gateway.SharedStatus = HttpStatusCode.Forbidden;
        else _gateway.ListStatus = HttpStatusCode.NotFound;
        var one = Client("one");

        var started = await one.StartVerificationViewAsync(default);
        Assert.StartsWith("https://api.zarz.moe/v2/challenge?id=own&", started.VerificationUrl, StringComparison.Ordinal);
        Assert.Equal(ExtensionSessionStates.SignedIn, (await one.CompleteGrantViewAsync("ordinary-grant", default)).State);

        Assert.DoesNotContain("device_proof", _gateway.Requests.Single(item => item.Path.EndsWith("/exchange", StringComparison.Ordinal)).Body, StringComparison.Ordinal);
        // A supporter's page needs the shared one, and trying it changes nothing.
        var supporter = await one.StartSupporterVerificationViewAsync(default);
        Assert.Equal((ExtensionSessionStates.SignedIn, "shared_sign_in_unavailable", null), (supporter.State, supporter.ReasonCode, supporter.VerificationUrl));
    }

    [Fact]
    public async Task AScriptLearnsNothingOfTheSharedSignIn_AndCannotSendItsHeaders()
    {
        var one = Client("one");
        await one.StartVerificationViewAsync(default);
        await one.CompleteGrantViewAsync(SharedSignInGateway.Grant, default);

        var status = one.Status();
        Assert.True(status.Authenticated);
        Assert.Equal(("", null), (status.InstallId, status.SessionId));
        one.SignedFetch("GET", "/tickets", null, new Dictionary<string, string> { ["X-Mornye-Device-Receipt"] = "forged", ["X-Kept"] = "yes" });
        var sent = _gateway.Requests.Last().Headers;
        Assert.Equal("yes", sent["X-Kept"]);
        Assert.False(sent.ContainsKey("X-Mornye-Device-Receipt"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
