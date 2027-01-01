using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Providers.Extensions;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Providers.Monochrome;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests.Providers;

public sealed class MonochromePlaybackSessionTests : IAsyncLifetime
{
    private const string Session = "fixture-monochrome-session-0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "allstarr-tests", Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly List<string> _helperRequests = [];
    private HttpStatusCode _helperAnswer = HttpStatusCode.OK;
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private EncryptedSecretStore _secrets = null!;
    private DurableJobQueue _queue = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        var options = new SecretStoreOptions { KeyRingPath = Path.Combine(_root, "keyring.json") };
        var ring = new FileSecretKeyRingProvider(options);
        await ring.CreateIfMissingAsync(false);
        _secrets = new(_factory, ring, options, new SystemPlatformClock());
        var jobs = new DurableJobOptions();
        _queue = new(_factory, jobs, new JobPayloadPolicy(jobs), new SystemPlatformClock());
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task MissingSession_QueuesOneHelperCheck_WhoseSessionIsStoredEncryptedAndSurvivesARestart()
    {
        var session = Create();

        Assert.Null(await session.CurrentAsync(default));
        Assert.Null(await session.CurrentAsync(default));

        var job = await SingleOpenJobAsync();
        Assert.Null(job.OwnerUserId);
        Assert.Null(job.ProviderAccountId);
        Assert.DoesNotContain(Session, job.PayloadJson, StringComparison.Ordinal);
        var claim = (await _queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        Assert.True((await new DurableJobContextAuthorizer(_factory).ReauthorizeAsync(claim)).Authorized);
        var outcome = await new ExtensionSessionVerificationJobHandler(null!, session)
            .ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, outcome.Kind);
        await _queue.CompleteAsync(claim, outcome);

        Assert.Equal(["https://monochrome.st/challenge"], _helperRequests);
        Assert.Equal(Session, await session.CurrentAsync(default));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var reference = await db.SecretReferences.SingleAsync();
            Assert.Null(reference.UserId);
            Assert.Equal(MonochromePlaybackSession.Purpose, reference.Purpose);
            var version = await db.SecretVersions.SingleAsync();
            Assert.DoesNotContain(Session, Encoding.UTF8.GetString(version.Ciphertext), StringComparison.Ordinal);
        }
        // A restart reads the saved session back instead of opening a browser again.
        var restarted = Create();
        Assert.Equal(Session, await restarted.CurrentAsync(default));
        await restarted.RenewIfDueAsync(default);
        Assert.Equal(0, await OpenJobCountAsync());
    }

    [Fact]
    public async Task RefusedSession_IsDroppedAndRenewedAtMostOncePerFewMinutes()
    {
        var session = Create();
        await session.SaveAsync(Session, _clock.Now.AddHours(12), default);
        _clock.Now = _clock.Now.AddHours(2);
        var refusals = 0;
        using var http = new HttpClient(new StubHttpHandler(_ =>
        {
            refusals++;
            return new(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":"SESSION_REQUIRED"}""", Encoding.UTF8, "application/json") };
        }));
        var adapter = new MonochromeStreamingCapabilityAdapter(http, null, session);

        Assert.Equal(ProviderError.BrowserCheckRequiredCode, (await adapter.GetStreamLeaseAsync(Context(), Request())).Error!.Code);
        Assert.Null(await session.CurrentAsync(default));
        var claim = (await _queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        await _queue.CompleteAsync(claim, DurableJobCompletion.Failure("session_verification_unavailable", "The helper is unavailable."));

        _clock.Now = _clock.Now.AddMinutes(2);
        Assert.Equal(ProviderError.BrowserCheckRequiredCode, (await adapter.GetStreamLeaseAsync(Context(), Request())).Error!.Code);
        Assert.Equal(0, await OpenJobCountAsync());

        _clock.Now = _clock.Now.AddMinutes(4);
        Assert.Equal(ProviderError.BrowserCheckRequiredCode, (await adapter.GetStreamLeaseAsync(Context(), Request())).Error!.Code);
        Assert.Equal(1, await OpenJobCountAsync());
        Assert.Equal(3, refusals);
    }

    [Fact]
    public async Task SessionNearItsEnd_IsRenewedByTheRenewalLoop()
    {
        var session = Create();
        await session.SaveAsync(Session, _clock.Now.AddHours(12), default);
        await session.RenewIfDueAsync(default);
        Assert.Equal(0, await OpenJobCountAsync());

        _clock.Now = _clock.Now.AddHours(11).AddMinutes(15);
        await session.RenewIfDueAsync(default);

        Assert.Equal(1, await OpenJobCountAsync());
        // The old session still plays while the helper renews it.
        Assert.Equal(Session, await session.CurrentAsync(default));
    }

    // While Monochrome was down, the loop opened a browser three times every 15 minutes, all day.
    [Fact]
    public async Task FailingChecks_AreSpacedFurtherApart()
    {
        var session = Create();
        _helperAnswer = HttpStatusCode.ServiceUnavailable;
        await session.RenewIfDueAsync(default);
        for (var attempt = 0; attempt < 3; attempt++)
            await Assert.ThrowsAsync<HttpRequestException>(() => session.RenewAsync(default));
        var claim = (await _queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        await _queue.CompleteAsync(claim, DurableJobCompletion.Failure("session_verification_http_error", "The helper answered HTTP 503."));

        _clock.Now = _clock.Now.AddMinutes(30);
        await session.RenewIfDueAsync(default);
        Assert.Equal(0, await OpenJobCountAsync());

        _clock.Now = _clock.Now.AddMinutes(15);
        await session.RenewIfDueAsync(default);
        Assert.Equal(1, await OpenJobCountAsync());
    }

    [Fact]
    public async Task WithoutTheHelper_MonochromeStaysDegradedAndQueuesNothing()
    {
        var session = Create(helper: false);

        Assert.False(session.HelperEnabled);
        Assert.Null(await session.CurrentAsync(default));
        await session.RenewIfDueAsync(default);
        await session.RejectedAsync(null, default);

        Assert.Equal(0, await OpenJobCountAsync());
    }

    private MonochromePlaybackSession Create(bool helper = true) =>
        new(_factory, _secrets, () => _queue, Verifier(helper), null, _clock);

    private ExtensionSessionVerificationClient Verifier(bool enabled)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(ExtensionSessionVerificationClient.HttpClientName)).Returns(() => new HttpClient(new StubHttpHandler(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            _helperRequests.Add(body.RootElement.GetProperty("verification_url").GetString()!);
            return new(_helperAnswer)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { session = Session, expires = _clock.Now.AddHours(12).ToUnixTimeSeconds() }),
                    Encoding.UTF8, "application/json")
            };
        })));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Extensions:SessionVerification:BaseUrl"] = enabled ? "http://session-verifier.example.test:8000" : "" }).Build();
        return new(clients.Object, configuration);
    }

    private async Task<DurableJobRecord> SingleOpenJobAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.Jobs.AsNoTracking().SingleAsync(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled));
    }

    private async Task<int> OpenJobCountAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.Jobs.CountAsync(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.Running || item.State == DurableJobState.RetryScheduled));
    }

    private static ProviderStreamLeaseRequest Request() =>
        new(new("monochrome", ProviderResourceKind.Track, "100000000000000003"), ProviderAudioQuality.Lossless);

    private static ProviderExecutionContext Context() => new(new(ProviderActorKind.SystemJob, null, durableJobId: Guid.NewGuid()), "monochrome", null,
        new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true), ProviderExplicitContentPolicy.Allow,
            true, false, false), "monochrome-test", "monochrome-test", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
