using allstarr.Providers.Spotify;
using allstarr.Providers.Qobuz;
using allstarr.Providers.Deezer;
using allstarr.Providers.Apple;
using allstarr.Controllers;
using allstarr.Providers.Contracts;
using allstarr.Providers.Extensions;
using allstarr.Core.Providers;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System.Text.Json;

namespace allstarr.Tests;

public sealed partial class ProviderAccountsControllerTests
{
    private const string SignedExtension = "fixture-signed";
    private static readonly DateTimeOffset RenewedAt = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SourceOverview_OneSignInTruthPerAccountAndLeftoversFromAnOlderCatalog()
    {
        var current = SignedAccount("Fixture signed", """{"__extensionSessionSource":"local"}""");
        var leftover = SignedAccount("Fixture signed", """{"__extensionSessionSource":"0123456789abcdef0123456789abcdef"}""");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.AddRange(current, leftover);
            db.ExtensionPackages.Add(SignedPackage(ExtensionPackageState.Active));
            await db.SaveChangesAsync();
        }
        var registry = SignedRegistry();
        var status = SignedStatusManager(registry);
        // The current connection was asked to sign in two hours before it signed in again.
        status.RestoreCheckResult(ProviderRuntimeStatusKey.CreateManaged(SignedExtension, "metadata", current.Id), current.Revision,
            status.GetManagedStatus(SignedExtension, "metadata", current.Id, new Dictionary<string, string>(), current.Revision) with
            {
                Health = ProviderHealthState.Degraded,
                ReasonCode = "account-needs-reauthentication",
                TestedAt = RenewedAt.AddHours(-2)
            });
        status.RestoreCheckResult(ProviderRuntimeStatusKey.CreateManaged(SignedExtension, "playlist", current.Id), current.Revision,
            status.GetManagedStatus(SignedExtension, "playlist", current.Id, new Dictionary<string, string>(), current.Revision) with
            {
                Health = ProviderHealthState.Healthy,
                TestedAt = RenewedAt.AddMinutes(5)
            });
        var sessions = new Mock<IProviderSessionViews>();
        sessions.Setup(item => item.ReadAsync(SignedExtension, current.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderAccountSession(ProviderAccountSession.SignedIn, "2099-01-01T00:00:00Z", true, RenewedAt));
        sessions.Setup(item => item.ReadAsync(SignedExtension, leftover.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderAccountSession(ProviderAccountSession.SignedOut, null, false, null));
        await using var services = new ServiceCollection()
            .AddSingleton<IDbContextFactory<AllstarrDbContext>>(_factory)
            .AddSingleton(status)
            .AddSingleton(new ProviderAccountOverviewReader(status, _factory, _secretStore, registry, sessions.Object))
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Items[AdminAuthSessionService.HttpContextSessionItemKey] = Session(_userId, administrator: true);

        var connection = new ProviderConnectionController(NullLogger<ProviderConnectionController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = http } };
        using var rows = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await connection.GetProvidersStatus()).Value));
        var currentRows = rows.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("providerAccountId").ValueKind == JsonValueKind.String &&
                item.GetProperty("providerAccountId").GetGuid() == current.Id)
            .ToDictionary(item => item.GetProperty("capability").GetString()!);
        var metadata = currentRows["metadata"];
        // The "sign in" result from before the latest sign-in is not shown as the current state.
        Assert.Equal("unknown", metadata.GetProperty("health").GetString());
        Assert.Equal(ProviderAccountSummary.PredatesSignInReason, metadata.GetProperty("reasonCode").GetString());
        Assert.False(metadata.GetProperty("signInExpired").GetBoolean());
        Assert.True(metadata.GetProperty("stale").GetBoolean());
        Assert.Equal(RenewedAt.AddHours(-2), metadata.GetProperty("checkedAt").GetDateTimeOffset());
        Assert.Equal(RenewedAt, metadata.GetProperty("sessionRenewedAt").GetDateTimeOffset());
        Assert.False(currentRows["playlist"].GetProperty("stale").GetBoolean());
        Assert.Equal("working", metadata.GetProperty("accountSummary").GetString());
        Assert.False(metadata.GetProperty("accountLeftover").GetBoolean());
        Assert.All(rows.RootElement.EnumerateArray().Where(item =>
                item.GetProperty("providerAccountId").ValueKind == JsonValueKind.String &&
                item.GetProperty("providerAccountId").GetGuid() == leftover.Id),
            item => Assert.True(item.GetProperty("accountLeftover").GetBoolean()));

        var accountsController = Controller(Session(_userId, administrator: true), providerRegistry: registry);
        accountsController.ControllerContext.HttpContext.RequestServices = services;
        using var list = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await accountsController.List()).Value));
        var accounts = list.RootElement.GetProperty("accounts").EnumerateArray()
            .ToDictionary(item => item.GetProperty("Id").GetGuid());
        var own = accounts[current.Id];
        Assert.Equal("working", own.GetProperty("summary").GetString());
        Assert.Equal(new[] { "playlist" }, own.GetProperty("working").EnumerateArray().Select(item => item.GetString()));
        Assert.Empty(own.GetProperty("failing").EnumerateArray());
        Assert.Equal("signed-in", own.GetProperty("session").GetProperty("state").GetString());
        Assert.Equal("2099-01-01T00:00:00Z", own.GetProperty("session").GetProperty("expiresAt").GetString());
        Assert.True(own.GetProperty("session").GetProperty("renewsAutomatically").GetBoolean());
        Assert.Equal(RenewedAt, own.GetProperty("sessionRenewedAt").GetDateTimeOffset());
        Assert.False(own.GetProperty("leftover").GetBoolean());
        Assert.Equal(JsonValueKind.Null, own.GetProperty("leftoverReason").ValueKind);
        var old = accounts[leftover.Id];
        Assert.True(old.GetProperty("leftover").GetBoolean());
        Assert.Equal(ExtensionAccountLeftovers.OlderCatalog, old.GetProperty("leftoverReason").GetString());
        Assert.Equal("off", old.GetProperty("summary").GetString());
        Assert.Equal("signed-out", old.GetProperty("session").GetProperty("state").GetString());

        // Nothing is removed on its own; Remove takes the leftover away and leaves the current connection.
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(2, await db.ProviderAccounts.CountAsync(item => item.ProviderId == SignedExtension));
        Assert.IsType<NoContentResult>(await accountsController.Revoke(leftover.Id));
        using var after = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await accountsController.List()).Value));
        Assert.Equal(new[] { current.Id }, after.RootElement.GetProperty("accounts").EnumerateArray()
            .Select(item => item.GetProperty("Id").GetGuid()));
    }

    // The connection Allstarr made for the extension says so; one a person added does not. A rate limit on the
    // automatic one says when Allstarr uses it again, on its account and on the capability's status row.
    [Fact]
    public async Task SourceOverview_AutomaticConnectionAndRateLimitRetryTime()
    {
        var automatic = SignedAccount("Fixture signed", """{"__extensionSessionSource":"local"}""");
        automatic.CreatedByUserId = null;
        var added = SignedAccount("Fixture signed, added", """{"__extensionSessionSource":"local"}""");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.AddRange(automatic, added);
            db.ExtensionPackages.Add(SignedPackage(ExtensionPackageState.Active));
            await db.SaveChangesAsync();
        }
        var registry = SignedRegistry();
        var health = new allstarr.Core.Health.ProviderRuntimeHealth();
        var status = new ProviderStatusManager(
            new ConfigurationBuilder().Build(), Mock.Of<IHttpClientFactory>(), NullLogger<ProviderStatusManager>.Instance,
            Options.Create(new SpotifyApiSettings()), Options.Create(new AppleDownloadSettings()),
            Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()), health: health,
            services: new ServiceCollection().AddSingleton<IProviderRegistry>(registry).BuildServiceProvider());
        var key = ProviderRuntimeStatusKey.CreateManaged(SignedExtension, "playlist", automatic.Id);
        health.Record(key, automatic.Revision, false, 10, "rate-limited", retryAfter: TimeSpan.FromHours(1));
        var retryAt = health.Get(key, automatic.Revision)!.RetryAfter!.Value;
        var sessions = new Mock<IProviderSessionViews>();
        sessions.Setup(item => item.ReadAsync(SignedExtension, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderAccountSession(ProviderAccountSession.SignedIn, "2099-01-01T00:00:00Z", true, RenewedAt));
        await using var services = new ServiceCollection()
            .AddSingleton<IDbContextFactory<AllstarrDbContext>>(_factory)
            .AddSingleton(status)
            .AddSingleton(new ProviderAccountOverviewReader(status, _factory, _secretStore, registry, sessions.Object))
            .BuildServiceProvider();

        var accountsController = Controller(Session(_userId, administrator: true), providerRegistry: registry);
        accountsController.ControllerContext.HttpContext.RequestServices = services;
        using var list = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await accountsController.List()).Value));
        var accounts = list.RootElement.GetProperty("accounts").EnumerateArray()
            .ToDictionary(item => item.GetProperty("Id").GetGuid());
        Assert.True(accounts[automatic.Id].GetProperty("automatic").GetBoolean());
        Assert.Equal(retryAt, accounts[automatic.Id].GetProperty("retryAt").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, accounts[automatic.Id].GetProperty("retryAt").GetDateTimeOffset().Offset);
        Assert.False(accounts[added.Id].GetProperty("automatic").GetBoolean());
        Assert.Equal(JsonValueKind.Null, accounts[added.Id].GetProperty("retryAt").ValueKind);

        var http = new DefaultHttpContext { RequestServices = services };
        http.Items[AdminAuthSessionService.HttpContextSessionItemKey] = Session(_userId, administrator: true);
        var connection = new ProviderConnectionController(NullLogger<ProviderConnectionController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = http } };
        using var rows = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await connection.GetProvidersStatus()).Value));
        var automaticRows = rows.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("providerAccountId").ValueKind == JsonValueKind.String &&
                item.GetProperty("providerAccountId").GetGuid() == automatic.Id)
            .ToDictionary(item => item.GetProperty("capability").GetString()!);
        Assert.Equal(retryAt, automaticRows["playlist"].GetProperty("retryAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, automaticRows["metadata"].GetProperty("retryAt").ValueKind);
    }

    [Fact]
    public void AutomaticConnection_IsOnlyOneNobodyCreatedOrConfigured()
    {
        var automatic = SignedAccount("Fixture signed", """{"__extensionSessionSource":"local"}""");
        automatic.CreatedByUserId = null;
        Assert.True(ExtensionAccountLeftovers.IsAutomatic(automatic));
        Assert.False(ExtensionAccountLeftovers.IsAutomatic(SignedAccount("Fixture signed", automatic.SettingsJson)));
        automatic.SecretReferenceId = Guid.NewGuid();
        Assert.False(ExtensionAccountLeftovers.IsAutomatic(automatic));
        var withoutSource = SignedAccount("Fixture signed", "{}");
        withoutSource.CreatedByUserId = null;
        Assert.False(ExtensionAccountLeftovers.IsAutomatic(withoutSource));
    }

    private ProviderAccountRecord SignedAccount(string name, string settings) => new()
    {
        Id = Guid.CreateVersion7(),
        ProviderId = SignedExtension,
        DisplayName = name,
        Enabled = true,
        Revision = 1,
        SettingsJson = settings,
        CreatedByUserId = _userId,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static ExtensionPackageRecord SignedPackage(ExtensionPackageState state) => new()
    {
        Id = Guid.CreateVersion7(),
        ExtensionId = SignedExtension,
        DisplayName = "Fixture signed",
        Version = "1.0.0",
        SdkVersion = "1",
        Sha256 = new string('a', 64),
        ContentSha256 = new string('b', 64),
        PackagePath = "/fixture/packages/signed",
        ManifestJson = """{"id":"fixture-signed","signedSession":{"namespace":"fixture","baseUrl":"https://api.example.test/v1"}}""",
        State = state,
        StagedAt = DateTimeOffset.UtcNow,
        ActivatedAt = DateTimeOffset.UtcNow
    };

    private static ProviderRegistry SignedRegistry()
    {
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.SetupGet(item => item.ProviderId).Returns(SignedExtension);
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var playlist = new Mock<IProviderPlaylistCapability>();
        playlist.SetupGet(item => item.ProviderId).Returns(SignedExtension);
        playlist.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        return new ProviderRegistry([new ProviderRegistration(new ProviderDescriptor(
            SignedExtension, "Fixture signed", "Fixture signed extension", ProviderOrigin.Extension, "1", "1.0",
            [
                new(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.Required,
                    "1.0", ["searchTracks", "getTrack"], [ProviderAccountScope.Shared]),
                new(ProviderCapabilityKind.Playlist, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.Required,
                    "1.0", ["getUserPlaylists", "getPlaylistTracks"], [ProviderAccountScope.Shared])
            ], new ProviderPermissionDescriptor(), entryPoint: "index.js")
        { UsesSignedSession = true }, [metadata.Object, playlist.Object])]);
    }

    private static ProviderStatusManager SignedStatusManager(IProviderRegistry registry) => new(
        new ConfigurationBuilder().Build(), Mock.Of<IHttpClientFactory>(), NullLogger<ProviderStatusManager>.Instance,
        Options.Create(new SpotifyApiSettings()), Options.Create(new AppleDownloadSettings()),
        Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()),
        services: new ServiceCollection().AddSingleton(registry).BuildServiceProvider());
}
