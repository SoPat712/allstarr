using allstarr.Core.Health;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class SidecarReadinessTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "allstarr-sidecar-readiness",
        Guid.NewGuid().ToString("N"));
    private SqliteTestDatabase _database = null!;
    private DurableStorageState _storageState = null!;
    private FakeClock _clock = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database = await SqliteTestDatabase.CreateAsync();
        var storage = new StorageOptions
        {
            DataDirectory = _database.StorageOptions.DataDirectory,
            DatabaseFileName = _database.StorageOptions.DatabaseFileName
        };
        _storageState = new DurableStorageState(storage);
        _storageState.Set(DurableStorageReadiness.Ready, "fixture");
        _clock = new FakeClock(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task MissingOptionalSidecar_DegradesOnlyItsCapabilityAndKeepsPlatformReady()
    {
        var sidecarOptions = new SidecarHealthOptions
        {
            Targets =
            [
                new SidecarProbeTarget
                {
                    Id = "apple-download",
                    ProviderId = "applemusic",
                    Required = false,
                    BaseUrl = null
                }
            ]
        };
        var catalog = new ProviderRuntimeHealth(sidecars: sidecarOptions);
        var readiness = Readiness(catalog, new ReadinessOptions());

        var snapshot = await readiness.CheckAsync();

        Assert.True(snapshot.Ready);
        var sidecar = Assert.Single(snapshot.Components, item => item.Id == "sidecar:apple-download");
        Assert.Equal("not_installed", sidecar.State);
        Assert.False(sidecar.Required);
        var blocked = new SidecarJobGate(catalog).Check("apple-download", TimeSpan.FromSeconds(30));
        Assert.NotNull(blocked);
        Assert.Equal(DurableJobCompletionKind.Deferred, blocked.Kind);
        Assert.Equal("sidecar_not_installed", blocked.ErrorCode);
    }

    [Fact]
    public async Task StorageFailureIsReflectedByReadinessImmediately()
    {
        _storageState.Set(DurableStorageReadiness.Unavailable, errorCode: "database_unavailable");
        var readiness = Readiness(
            new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()),
            new ReadinessOptions());

        var snapshot = await readiness.CheckAsync();

        Assert.False(snapshot.Ready);
        Assert.Contains(snapshot.Components, component =>
            component.Id == "storage:sqlite" &&
            component.State == "unavailable" &&
            component.ErrorCode == "database_unavailable");
    }

    [Fact]
    public async Task AProcessAboutToRestartIsNotReady()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
        var readiness = new PlatformReadinessService(_storageState, new ReadinessOptions(),
            new FileSecretKeyRingProvider(new SecretStoreOptions { KeyRingPath = Path.Combine(_root, "missing-keyring.json") }),
            new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()), configuration);
        Assert.True((await readiness.CheckAsync()).Ready);

        // Set by the automatic import or a dashboard change just before the process stops for its restart.
        configuration["Setup:RestartPending"] = "true";
        var snapshot = await readiness.CheckAsync();

        Assert.False(snapshot.Ready);
        Assert.Contains(snapshot.Components, component =>
            component.Id == "process" && component.State == "restarting" && component.ErrorCode == "restart_pending");
    }

    [Fact]
    public async Task MissingRequiredSidecar_FailsReadinessWithActionableComponent()
    {
        var sidecarOptions = new SidecarHealthOptions
        {
            Targets =
            [
                new SidecarProbeTarget
                {
                    Id = "required-sidecar",
                    ProviderId = "fixture",
                    Required = true
                }
            ]
        };
        var readiness = Readiness(new ProviderRuntimeHealth(sidecars: sidecarOptions), new ReadinessOptions());

        var snapshot = await readiness.CheckAsync();

        Assert.False(snapshot.Ready);
        Assert.Contains(snapshot.Components, item =>
            item.Id == "sidecar:required-sidecar" &&
            item.ErrorCode == "sidecar_not_installed");
    }

    [Fact]
    public async Task IncompatibleThenHealthySidecar_UpdatesCatalog()
    {
        var options = new SidecarHealthOptions
        {
            ProbeTimeoutSeconds = 2,
            Targets =
            [
                new SidecarProbeTarget
                {
                    Id = "apple-download",
                    ProviderId = "applemusic",
                    BaseUrl = "http://sidecar.test/",
                    HealthPath = "/health",
                    ExpectedApiVersion = "0.0.2",
                    RequireAuthenticated = true
                }
            ]
        };
        var catalog = new ProviderRuntimeHealth(sidecars: options);
        var handler = new QueueHandler(
            Json("""{"api_version":"0.0.1","logged_in":true}"""),
            Json("""{"api_version":"0.0.2","logged_in":true}"""));
        var monitor = new SidecarHealthMonitor(
            new HandlerFactory(handler),
            options,
            catalog,
            NullLogger<SidecarHealthMonitor>.Instance,
            _clock);

        await monitor.ProbeAllOnceAsync();
        Assert.Equal(SidecarRuntimeState.Incompatible, Assert.Single(catalog.GetAll()).State);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await monitor.ProbeAllOnceAsync();
        Assert.Equal(SidecarRuntimeState.Ready, Assert.Single(catalog.GetAll()).State);
        Assert.Null(new SidecarJobGate(catalog).Check("apple-download"));
    }

    [Fact]
    public async Task DisabledProbe_PerformsNoRequestOrHealthMutation()
    {
        var options = new SidecarHealthOptions
        {
            Targets =
            [
                new SidecarProbeTarget
                {
                    Id = "apple-download",
                    ProviderId = "applemusic",
                    BaseUrl = "http://sidecar.test/",
                    ProbeEnabled = false
                }
            ]
        };
        var handler = new QueueHandler(Json("{}"));
        var catalog = new ProviderRuntimeHealth(sidecars: options);
        var monitor = new SidecarHealthMonitor(
            new HandlerFactory(handler),
            options,
            catalog,
            NullLogger<SidecarHealthMonitor>.Instance,
            _clock);

        await monitor.ProbeAllOnceAsync();

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(SidecarRuntimeState.ProbeDisabled, Assert.Single(catalog.GetAll()).State);
    }

    [Fact]
    public async Task UnauthorizedProbe_CanRecoverOnNextScheduledCheck()
    {
        var options = new SidecarHealthOptions
        {
            Targets =
            [
                new SidecarProbeTarget
                {
                    Id = "apple-download",
                    ProviderId = "applemusic",
                    BaseUrl = "http://sidecar.test/"
                }
            ]
        };
        var handler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.Unauthorized),
            Json("{}"));
        var catalog = new ProviderRuntimeHealth(sidecars: options);
        var monitor = new SidecarHealthMonitor(
            new HandlerFactory(handler),
            options,
            catalog,
            NullLogger<SidecarHealthMonitor>.Instance,
            _clock);

        await monitor.ProbeAllOnceAsync();
        await monitor.ProbeAllOnceAsync();

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(SidecarRuntimeState.Ready, Assert.Single(catalog.GetAll()).State);
    }

    [Fact]
    public void ProbePolicy_ClampsEarlierOrAggressiveTimingInsteadOfBlockingStartup()
    {
        var earlier = new SidecarHealthOptions { ProbeIntervalSeconds = 900, ProbeTimeoutSeconds = 60 };
        var aggressive = new SidecarHealthOptions { ProbeIntervalSeconds = 1, ProbeTimeoutSeconds = 0 };
        var supported = new SidecarHealthOptions { ProbeIntervalSeconds = 10, ProbeTimeoutSeconds = 3 };

        _ = new SidecarHealthMonitor(
            new HandlerFactory(new QueueHandler()),
            earlier,
            new ProviderRuntimeHealth(sidecars: earlier),
            NullLogger<SidecarHealthMonitor>.Instance,
            _clock);

        Assert.Equal((30, 5), (earlier.ProbeIntervalSeconds, earlier.ProbeTimeoutSeconds));
        Assert.True(aggressive.ClampProbePolicy());
        Assert.Equal((5, 1), (aggressive.ProbeIntervalSeconds, aggressive.ProbeTimeoutSeconds));
        Assert.False(supported.ClampProbePolicy());
        Assert.Equal((10, 3), (supported.ProbeIntervalSeconds, supported.ProbeTimeoutSeconds));
    }

    [Fact]
    public void ProbePolicy_RejectsTooManyTargets()
    {
        var options = new SidecarHealthOptions
        {
            Targets = Enumerable.Range(0, 257)
                .Select(index => new SidecarProbeTarget { Id = $"sidecar-{index}", ProviderId = "provider" })
                .ToList()
        };

        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void UndeclaredSidecar_IsAConfigurationFailureInsteadOfAnInfiniteDeferral()
    {
        var gate = new SidecarJobGate(new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()));

        var result = gate.Check("missing-definition");

        Assert.NotNull(result);
        Assert.Equal(DurableJobCompletionKind.Failed, result.Kind);
        Assert.Equal("sidecar_unknown", result.ErrorCode);
    }

    [Fact]
    public async Task RequiredSecretKeyRing_IsAReadinessDependencyWithoutExposingPath()
    {
        var readiness = Readiness(
            new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()),
            new ReadinessOptions { RequireSecretKeyRing = true });

        var snapshot = await readiness.CheckAsync();

        Assert.False(snapshot.Ready);
        var keyRing = Assert.Single(snapshot.Components, item => item.Id == "secret-key-ring");
        Assert.Equal("secret_key_ring_unavailable", keyRing.ErrorCode);
        Assert.DoesNotContain(_root, System.Text.Json.JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadinessPreservesCallerCancellationFromSecretProbe()
    {
        var keyRingPath = Path.Combine(_root, "keyring.json");
        await File.WriteAllTextAsync(keyRingPath, JsonSerializer.Serialize(new
        {
            activeKeyId = "active",
            keys = new Dictionary<string, string>
            {
                ["active"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        }));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyRingPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Readiness(
            new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()),
            new ReadinessOptions { RequireSecretKeyRing = true },
            keyRingPath: keyRingPath).CheckAsync(cancellation.Token));
    }

    [Fact]
    public async Task SidecarProbePreservesCallerCancellation()
    {
        var options = new SidecarHealthOptions
        {
            Targets =
            [
                new SidecarProbeTarget
                {
                    Id = "blocking",
                    ProviderId = "fixture",
                    BaseUrl = "http://sidecar.test/"
                }
            ]
        };
        var monitor = new SidecarHealthMonitor(
            new HandlerFactory(new BlockingHandler()),
            options,
            new ProviderRuntimeHealth(sidecars: options),
            NullLogger<SidecarHealthMonitor>.Instance,
            _clock);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => monitor.ProbeAllOnceAsync(cancellation.Token));
    }

    [Fact]
    public async Task RequiredDirectory_MustExistAndAcceptAWriteProbeWithoutExposingItsPath()
    {
        var existing = await Readiness(
            new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()),
            new ReadinessOptions
            {
                MinimumFreeBytes = 0,
                RequiredDirectories = [_root]
            }).CheckAsync();

        Assert.True(existing.Ready);
        Assert.Contains(existing.Components, item =>
            item.Id == "directory:0" && item.State == "ready");

        var missingPath = Path.Combine(_root, "private", "missing");
        var missing = await Readiness(
            new ProviderRuntimeHealth(sidecars: new SidecarHealthOptions()),
            new ReadinessOptions
            {
                MinimumFreeBytes = 0,
                RequiredDirectories = [missingPath]
            }).CheckAsync();

        Assert.False(missing.Ready);
        Assert.Contains(missing.Components, item =>
            item.Id == "directory:0" && item.ErrorCode == "required_directory_missing");
        Assert.DoesNotContain(missingPath, JsonSerializer.Serialize(missing), StringComparison.Ordinal);
    }

    private PlatformReadinessService Readiness(
        ProviderRuntimeHealth catalog,
        ReadinessOptions options,
        string? keyRingPath = null)
    {
        var secretOptions = new SecretStoreOptions
        {
            KeyRingPath = keyRingPath ?? Path.Combine(_root, "missing-keyring.json")
        };
        return new PlatformReadinessService(
            _storageState,
            options,
            new FileSecretKeyRingProvider(secretOptions),
            catalog);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class FakeClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; private set; } = now;
        public void Advance(TimeSpan duration) => UtcNow = UtcNow.Add(duration);
    }

}
