using System.Net;
using System.Text;
using allstarr.Controllers;
using allstarr.Core.Extensions;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using allstarr.Services.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class ExtensionControllerControlPlaneTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "allstarr-extension-controller", Guid.NewGuid().ToString("N"));
    private SqliteTestDatabase _database = null!;
    private ExtensionControlPlaneService _service = null!;
    private ExtensionManager _manager = null!;
    private allstarr.Core.Settings.DurableRuntimeSettingsService _settings = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database = await SqliteTestDatabase.CreateAsync();
        var factory = new DbFactory(_database.Options);
        await using var db = await factory.CreateDbContextAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Extensions:Directory"] = Path.Combine(_root, "extensions"),
            ["Admin:TrustedSubnets"] = "192.168.1.0/24"
        }).Build();
        _settings = new(factory, configuration, new Clock(), new allstarr.Core.Settings.RuntimeSettingsChangeSignal());
        _service = new ExtensionControlPlaneService(factory, new Clock(), configuration, _settings);
        var clientFactory = new Mock<IHttpClientFactory>();
        clientFactory.Setup(item => item.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new RegistryResponseHandler()));
        _manager = new ExtensionManager(
            clientFactory.Object,
            NullLogger<ExtensionManager>.Instance,
            configuration,
            _service);
    }

    [Fact]
    public async Task RegistryEndpoints_RequireAdministratorAndReturnSafeRecords()
    {
        var anonymous = Controller();
        Assert.IsType<UnauthorizedObjectResult>(await anonymous.ListRegistries(default));

        var ordinaryUser = Controller(Session(administrator: false));
        var forbidden = Assert.IsType<ObjectResult>(await ordinaryUser.ListRegistries(default));
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);

        var administrator = Controller(Session(administrator: true));
        Assert.IsType<OkObjectResult>(await administrator.AddRegistry(
            new RegistryRequest { Name = "Official", RegistryUrl = "https://extensions.example.test/index.json" }, default));
        var result = Assert.IsType<OkObjectResult>(await administrator.ListRegistries(default));
        var serialized = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("extensions.example.test", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("packagePath", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RegistryRemovalRequiresAdministratorAndHonorsRevision()
    {
        var registry = await _service.AddRegistryAsync(new("Disposable", "https://extensions.example.test/disposable.json"));
        var anonymous = Controller();
        Assert.IsType<UnauthorizedObjectResult>(await anonymous.RemoveRegistry(registry.Id, registry.Revision, default));

        var administrator = Controller(Session(administrator: true));
        var removed = Assert.IsType<OkObjectResult>(await administrator.RemoveRegistry(
            registry.Id, registry.Revision, default));
        Assert.Contains("removed", System.Text.Json.JsonSerializer.Serialize(removed.Value), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _service.ListRegistriesAsync());
    }

    [Fact]
    public async Task RegistryMutationErrors_MapToStableControlPlaneResponses()
    {
        var administrator = Controller(Session(administrator: true));
        var missing = await administrator.SetRegistryEnabled(
            Guid.CreateVersion7(), new RegistryStateRequest { Enabled = true }, default);
        Assert.IsType<NotFoundObjectResult>(missing);

        var registry = await _service.AddRegistryAsync(
            new("Revisioned", "https://extensions.example.test/revisioned.json"));
        var conflict = Assert.IsType<ConflictObjectResult>(await administrator.SetRegistryEnabled(
            registry.Id,
            new RegistryStateRequest { Enabled = false, ExpectedRevision = registry.Revision + 1 },
            default));
        Assert.Contains("changed before this update", System.Text.Json.JsonSerializer.Serialize(conflict.Value),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Controller_HasSingleDependencyInjectionConstructor()
    {
        Assert.Single(typeof(ExtensionController).GetConstructors());
    }

    [Fact]
    public async Task PackageListRetainsHistoryWithoutCountingRetiredVersionsAsInstalled()
    {
        await using (var db = new AllstarrDbContext(_database.Options))
        {
            foreach (var state in new[] { ExtensionPackageState.Active, ExtensionPackageState.Disabled,
                         ExtensionPackageState.RolledBack, ExtensionPackageState.Uninstalled })
                db.ExtensionPackages.Add(new ExtensionPackageRecord
                {
                    Id = Guid.CreateVersion7(),
                    ExtensionId = "fixture",
                    DisplayName = "Fixture",
                    Version = "1.0.0",
                    SdkVersion = "1",
                    Sha256 = new string('a', 64),
                    ContentSha256 = new string('b', 64),
                    PackagePath = Path.Combine(_root, state.ToString()),
                    State = state,
                    StagedAt = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
        }
        var response = Assert.IsType<OkObjectResult>(await Controller(Session(administrator: true)).ListPackages(null, default));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(response.Value));
        var packages = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(4, packages.Length);
        Assert.Equal(2, packages.Count(item => item.GetProperty("installed").GetBoolean()));
        Assert.All(packages.Where(item => item.GetProperty("state").GetString() is "rolledback" or "uninstalled"),
            item => Assert.False(item.GetProperty("installed").GetBoolean()));
    }

    [Fact]
    public async Task GoingBackIsForAdministratorsAndShowsWhatIsKeptAndHeld()
    {
        await InstallAsync("1.0.0");
        var second = await InstallAsync("2.0.0");
        var request = new RevisionRequest { ExpectedRevision = second.Revision };
        Assert.IsType<UnauthorizedObjectResult>(await Controller().GoBack(second.Id, request, default));
        Assert.Equal(StatusCodes.Status403Forbidden,
            Assert.IsType<ObjectResult>(await Controller(Session(administrator: false)).GoBack(second.Id, request, default)).StatusCode);
        var administrator = Controller(Session(administrator: true));
        Assert.True(Assert.Single(await PackagesAsync(administrator), item => item.GetProperty("Version").GetString() == "1.0.0")
            .GetProperty("kept").GetBoolean());

        var staged = Assert.IsType<OkObjectResult>(await administrator.GoBack(second.Id, request, default));

        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(staged.Value));
        Assert.Equal("1.0.0", json.RootElement.GetProperty("Version").GetString());
        Assert.True(json.RootElement.GetProperty("goingBack").GetBoolean());
        Assert.IsType<OkObjectResult>(await administrator.Activate(json.RootElement.GetProperty("Id").GetGuid(),
            new RevisionRequest { ExpectedRevision = json.RootElement.GetProperty("Revision").GetInt64() }, default));
        var packages = await PackagesAsync(administrator);
        var running = Assert.Single(packages, item => item.GetProperty("active").GetBoolean());
        Assert.Equal("1.0.0", running.GetProperty("Version").GetString());
        Assert.Equal("2.0.0", running.GetProperty("HeldVersion").GetString());
        Assert.False(running.GetProperty("goingBack").GetBoolean());
        Assert.DoesNotContain(packages, item => item.GetProperty("kept").GetBoolean());
        // Nothing is left to go back to, and that is said plainly.
        var refused = Assert.IsType<BadRequestObjectResult>(await administrator.GoBack(running.GetProperty("Id").GetGuid(),
            new RevisionRequest { ExpectedRevision = running.GetProperty("Revision").GetInt64() }, default));
        Assert.Contains("no earlier version of Fixture to go back to", System.Text.Json.JsonSerializer.Serialize(refused.Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyAnAdministratorWhoMayInstallTurnsAutomaticUpdatesOn()
    {
        var registry = await _service.AddRegistryAsync(new("Fixture", "https://extensions.example.test/index.json"));
        var installed = await InstallAsync("1.0.0", registry.Id);
        ExtensionUpdatesRequest Switch(bool enabled, long revision) => new() { Enabled = enabled, ExpectedRevision = revision };
        Assert.Equal(401, StatusOf(await Controller().SetUpdatesItself(installed.Id, Switch(true, installed.Revision), default)));
        Assert.Equal(401, StatusOf(await Controller().NewExtensionUpdates(default)));
        var listener = Controller(Session(administrator: false), "192.168.1.25");
        Assert.Equal(403, StatusOf(await listener.SetUpdatesItself(installed.Id, Switch(true, installed.Revision), default)));
        Assert.Equal(403, StatusOf(await listener.NewExtensionUpdates(default)));
        Assert.Equal(403, StatusOf(await listener.SetNewExtensionUpdates(new() { NewExtensions = true }, default)));
        var remote = Controller(Session(administrator: true), "203.0.113.25");
        Assert.Equal(403, StatusOf(await remote.SetUpdatesItself(installed.Id, Switch(true, installed.Revision), default)));
        Assert.Equal(403, StatusOf(await remote.SetNewExtensionUpdates(new() { NewExtensions = true }, default)));

        var administrator = Controller(Session(administrator: true), "192.168.1.25");
        Assert.False(await NewExtensionsAsync());
        Assert.Equal(200, StatusOf(await administrator.SetNewExtensionUpdates(new() { NewExtensions = true }, default)));
        Assert.True(await NewExtensionsAsync());
        Assert.Equal(200, StatusOf(await administrator.SetUpdatesItself(installed.Id, Switch(true, installed.Revision), default)));
        var row = Assert.Single(await PackagesAsync(administrator));
        Assert.True(row.GetProperty("UpdatesItself").GetBoolean());
        Assert.False(row.GetProperty("HeldVersionFailed").GetBoolean());
        // A page that was open before the change is told so.
        Assert.Equal(409, StatusOf(await administrator.SetUpdatesItself(installed.Id, Switch(false, installed.Revision), default)));

        // Turning it off takes nothing but an administrator.
        Assert.Equal(200, StatusOf(await remote.SetUpdatesItself(installed.Id, Switch(false, row.GetProperty("Revision").GetInt64()), default)));
        Assert.Equal(200, StatusOf(await remote.SetNewExtensionUpdates(new() { NewExtensions = false }, default)));
        Assert.False(await NewExtensionsAsync());

        async Task<bool> NewExtensionsAsync() => System.Text.Json.JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await administrator.NewExtensionUpdates(default)).Value).GetProperty("newExtensions").GetBoolean();
    }

    private static async Task<System.Text.Json.JsonElement[]> PackagesAsync(ExtensionController controller)
    {
        var response = Assert.IsType<OkObjectResult>(await controller.ListPackages(null, default));
        return System.Text.Json.JsonSerializer.SerializeToElement(response.Value).EnumerateArray().ToArray();
    }

    private async Task<ExtensionPackageRecord> InstallAsync(string version, Guid? registryId = null)
    {
        var folder = Path.Combine(_root, "extensions", ".staging", version);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""
            {"id":"fixture","displayName":"Fixture","version":"{{version}}","sdkVersion":"1","entryPoint":"index.js",
             "capabilities":[{"kind":"metadata","hooks":["searchTracks"],"accountRequired":false,"accountScopes":[]}],"permissions":[]}
            """);
        File.WriteAllText(Path.Combine(folder, "index.js"), "registerExtension({ searchTracks: function() { return []; } });");
        var manifest = ExtensionSdkV1.ParseManifest(File.ReadAllText(Path.Combine(folder, "manifest.json")));
        var package = await _service.StageAsync(new(manifest, new string('a', 64), 1, 1, 2, folder, ExtensionSdkV1.ComputePackageContentSha256(folder)), registryId);
        return await _service.ActivateAsync(package.Id, package.Revision);
    }

    [Fact]
    public async Task StoreDoesNotCountLegacyRollbackRowsAsInstalled()
    {
        var registry = await _service.AddRegistryAsync(new("Fixture", "https://extensions.example.test/index.json"));
        await using (var db = new AllstarrDbContext(_database.Options))
        {
            db.ExtensionPackages.Add(new ExtensionPackageRecord
            {
                Id = Guid.CreateVersion7(),
                RegistryId = registry.Id,
                ExtensionId = "fixture-extension",
                DisplayName = "Fixture",
                Version = "1.0.0",
                SdkVersion = "1",
                Sha256 = new string('a', 64),
                ContentSha256 = new string('b', 64),
                PackagePath = Path.Combine(_root, "legacy"),
                State = ExtensionPackageState.RolledBack,
                StagedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var catalog = await _manager.FetchStoreCatalogAsync();
        Assert.Empty(catalog.Errors);
        Assert.False(Assert.Single(catalog.Items).IsInstalled);
        Assert.False(Assert.Single(catalog.Items).IsEnabled);
    }

    [Fact]
    public async Task StoreReportsABrokenRegistryOnceUntilItRecovers()
    {
        await _service.AddRegistryAsync(new("Fixture", "https://extensions.example.test/index.json"));
        var handler = new RegistryResponseHandler { Status = HttpStatusCode.BadGateway };
        var clientFactory = new Mock<IHttpClientFactory>();
        clientFactory.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));
        var logger = new RecordingLogger();
        var manager = new ExtensionManager(clientFactory.Object, logger,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Extensions:Directory"] = Path.Combine(_root, "extensions")
            }).Build(), _service);

        for (var attempt = 0; attempt < 3; attempt++)
            Assert.Single((await manager.FetchStoreCatalogAsync()).Errors);
        Assert.Equal([LogLevel.Error, LogLevel.Debug, LogLevel.Debug], logger.Levels);

        handler.Status = HttpStatusCode.NotFound;
        await manager.FetchStoreCatalogAsync();
        Assert.Equal(LogLevel.Error, logger.Levels[^1]);

        handler.Status = HttpStatusCode.OK;
        Assert.Empty((await manager.FetchStoreCatalogAsync()).Errors);
        await manager.FetchStoreCatalogAsync();
        Assert.Equal([LogLevel.Error, LogLevel.Debug, LogLevel.Debug, LogLevel.Error, LogLevel.Information], logger.Levels);
    }

    [Fact]
    public async Task ReviewEndpoint_RequiresPlatformUserLinkedAdministratorSession()
    {
        var administrator = Controller(Session(administrator: true, allstarrUserId: null));
        var result = await administrator.ReviewPermissions(Guid.CreateVersion7(), new PermissionReviewRequest(), default);
        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task AddRegistry_RejectsRepositoryPagesWithActionableApiFeedback()
    {
        var administrator = Controller(Session(administrator: true));

        var result = Assert.IsType<BadRequestObjectResult>(await administrator.AddRegistry(
            new RegistryRequest
            {
                Name = "SpotiFLAC",
                RegistryUrl = "https://github.com/spotiflacapp/SpotiFLAC-Extension"
            },
            default));
        var serialized = System.Text.Json.JsonSerializer.Serialize(result.Value);

        Assert.Contains("GitHub project page", serialized, StringComparison.Ordinal);
        Assert.Contains("raw registry.json", serialized, StringComparison.Ordinal);
        Assert.Empty(await _service.ListRegistriesAsync());
    }

    [Fact]
    public async Task LogEndpoint_RejectsUnboundedRequests()
    {
        var administrator = Controller(Session(administrator: true));
        var result = await administrator.ListLogs(null, null, 501, default);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task StagingEndpoints_DoNotBypassAdministratorAuthentication()
    {
        var controller = Controller();
        Assert.IsType<UnauthorizedObjectResult>(await controller.GetStoreExtensions(default));
        Assert.IsType<UnauthorizedObjectResult>(await controller.InstallExtension(new InstallRequest(), default));
        Assert.IsType<UnauthorizedObjectResult>(await controller.UninstallPackage(
            Guid.CreateVersion7(), new RevisionRequest(), default));
        Assert.IsType<UnauthorizedObjectResult>(await controller.RevokePermissionGrants(
            Guid.CreateVersion7(), new RevisionRequest(), default));
    }

    [Fact]
    public async Task SignedSessionEndpoints_AreAdministratorOnly()
    {
        var package = Guid.CreateVersion7();
        foreach (var (controller, status) in new[]
                 {
                     (Controller(), StatusCodes.Status401Unauthorized),
                     (Controller(Session(administrator: false)), StatusCodes.Status403Forbidden)
                 })
        {
            Assert.Equal(status, StatusOf(await controller.SignedSessionStatus(package)));
            Assert.Equal(status, StatusOf(await controller.StartSignedSession(package, new SignedSessionStartRequest(), default)));
            Assert.Equal(status, StatusOf(await controller.CompleteSignedSession(
                package, new SignedSessionGrantRequest { Grant = "grant" }, default)));
            Assert.Equal(status, StatusOf(await controller.ClearSignedSession(package, new RevisionRequest(), default)));
        }

        var unavailable = Controller(Session(administrator: true));
        Assert.IsType<ConflictObjectResult>(await unavailable.StartSignedSession(package, new SignedSessionStartRequest(), default));
    }

    private static int? StatusOf(IActionResult result) => (result as IStatusCodeActionResult)?.StatusCode;

    [Fact]
    public async Task Install_AllowsTrustedLanAndRejectsUntrustedRemoteClientByDefault()
    {
        var lan = Controller(Session(administrator: true), "192.168.1.25");
        Assert.IsType<BadRequestObjectResult>(await lan.InstallExtension(new InstallRequest(), default));

        var remote = Controller(Session(administrator: true), "203.0.113.25");
        var denied = Assert.IsType<ObjectResult>(await remote.InstallExtension(new InstallRequest(), default));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        Assert.Contains("outside that boundary", System.Text.Json.JsonSerializer.Serialize(denied.Value),
            StringComparison.Ordinal);
    }

    private ExtensionController Controller(AdminAuthSession? session = null, string? remoteIp = null)
    {
        var context = new DefaultHttpContext();
        if (remoteIp != null) context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        if (session != null)
            context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = session;
        return new ExtensionController(_manager, _service, null, NullLogger<ExtensionController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static AdminAuthSession Session(bool administrator, Guid? allstarrUserId = null) => new()
    {
        SessionId = "fixture",
        UserId = "backend-user",
        UserName = "Fixture",
        IsAdministrator = administrator,
        AllstarrUserId = allstarrUserId,
        JellyfinAccessToken = "fixture",
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
        LastSeenUtc = DateTime.UtcNow
    };

    public async Task DisposeAsync()
    {
        _settings.Dispose();
        await _database.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class Clock : IPlatformClock
    {
        public DateTimeOffset UtcNow => new(2026, 7, 12, 8, 0, 0, TimeSpan.Zero);
    }

    private sealed class RecordingLogger : ILogger<ExtensionManager>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private sealed class RegistryResponseHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(Status));
            const string registry = """
            {
              "extensions": [
                {
                  "id": "fixture-extension",
                  "downloadUrl": "https://extensions.example.test/fixture.zip",
                  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                }
              ]
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(registry, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class DbFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
