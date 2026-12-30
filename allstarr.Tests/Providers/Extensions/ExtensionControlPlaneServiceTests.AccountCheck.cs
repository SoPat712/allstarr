using allstarr.Providers.Spotify;
using allstarr.Providers.Qobuz;
using allstarr.Providers.Deezer;
using allstarr.Providers.Apple;
using allstarr.Providers.Contracts;
using allstarr.Core.Providers;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    // The account check behind "Check again" and the Test on one capability agree: the same connection, the same
    // sign-in rule, and a real probe of each capability.
    [Fact]
    public async Task AccountCheck_WholeAccountAndOneCapabilityAgreeForTheAutomaticConnection()
    {
        var fixture = await SignedRoutesAsync("amazon", false);
        await using var runtime = fixture.Runtime;
        var provider = fixture.Signed.ExtensionId;
        await LeftoverAsync(provider);
        var account = await CurrentAccountAsync(fixture.Account.Id);
        var manager = CheckManager(fixture);

        var single = await manager.TestManagedProviderCapabilityAsync(provider, ProviderCapabilities.Metadata, account.Id,
            new Dictionary<string, string>(), accountRevision: account.Revision);
        var calls = fixture.Handler.CatalogCalls;
        var whole = await manager.TestManagedProviderConnectionDetailsAsync(provider, account.Id,
            new Dictionary<string, string>(), accountRevision: account.Revision);

        var seen = Describe(whole);
        Assert.True(single.Health == ProviderHealthState.Healthy, $"single {single.Health}/{single.ReasonCode}; whole {seen}");
        Assert.True(single.Health == Assert.Single(whole.Statuses, item => item.Capability == ProviderCapabilities.Metadata).Health, seen);
        Assert.False(whole.Statuses.Any(item => item.ReasonCode == ProviderCheckSignIn.NeedsSignIn), seen);
        Assert.True(whole.SignInProven, seen);
        // The account check contacted the service; it didn't answer from the sign-in alone.
        Assert.True(fixture.Handler.CatalogCalls > calls, seen);
    }

    // A connection left from an older catalog keeps no sign-in Allstarr reads; checking it must not say "sign in again".
    [Fact]
    public async Task AccountCheck_LeftoverConnectionIsNotUsedAndNeverAsksToSignIn()
    {
        var fixture = await SignedRoutesAsync("amazon", false);
        await using var runtime = fixture.Runtime;
        var provider = fixture.Signed.ExtensionId;
        var leftover = await LeftoverAsync(provider);
        var manager = CheckManager(fixture);
        var calls = fixture.Handler.CatalogCalls;

        var whole = await manager.TestManagedProviderConnectionDetailsAsync(provider, leftover.Id,
            new Dictionary<string, string>(), accountRevision: leftover.Revision);
        var single = await manager.TestManagedProviderCapabilityAsync(provider, ProviderCapabilities.Metadata, leftover.Id,
            new Dictionary<string, string>(), accountRevision: leftover.Revision);

        var seen = Describe(whole);
        Assert.False(whole.Statuses.Any(item => item.ReasonCode == ProviderCheckSignIn.NeedsSignIn || item.SignInExpired), seen);
        Assert.Contains(whole.Statuses, item => item.Capability == ProviderCapabilities.Metadata &&
            item.ReasonCode == ProviderCheckSignIn.ConnectionNotUsed && item.Health == ProviderHealthState.Unknown);
        Assert.False(whole.Healthy);
        Assert.Equal(ProviderCheckSignIn.ConnectionNotUsed, single.ReasonCode);
        Assert.NotEqual(ProviderHealthState.Degraded, single.Health);
        Assert.False(manager.GetAccountSignInStatus(provider, leftover.Id, leftover.Revision).SignInExpired);
        Assert.Equal(calls, fixture.Handler.CatalogCalls);

        // A check asked for by name (as after an account change) records it as not used, never as a sign-in failure.
        var history = new ProviderCheckHistory(_factory, TimeProvider.System);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ProviderChecks:PauseMilliseconds"] = "0" }).Build();
        var runner = new ProviderAccountCheckRunner(_factory, manager, history, config, TimeProvider.System,
            NullLogger<ProviderAccountCheckRunner>.Instance, registry: fixture.Registry,
            sessions: new ProviderCheckSessions(_factory, fixture.Runtime));
        await runner.SweepAsync(default, provider, leftover.Id);
        var recorded = (await history.ReadLatestAsync(default)).Where(item => item.Key.ProviderAccountId == leftover.Id).ToArray();
        Assert.NotEmpty(recorded);
        Assert.All(recorded, item => Assert.Equal(ProviderCheckSignIn.ConnectionNotUsed, item.Status.ReasonCode));
        Assert.False(manager.GetAccountSignInStatus(provider, leftover.Id, leftover.Revision).SignInExpired);
    }

    [Fact]
    public async Task AccountCheck_ExpiredSignedSessionStillAsksToSignIn()
    {
        var fixture = await SignedRoutesAsync("amazon", false);
        await using var runtime = fixture.Runtime;
        var provider = fixture.Expired.ExtensionId;
        ProviderAccountRecord expired;
        await using (var db = await _factory.CreateDbContextAsync())
            expired = await db.ProviderAccounts.AsNoTracking().SingleAsync(item => item.ProviderId == provider && item.OwnerUserId == null);
        var manager = CheckManager(fixture);

        var single = await manager.TestManagedProviderCapabilityAsync(provider, ProviderCapabilities.Metadata, expired.Id,
            new Dictionary<string, string>(), accountRevision: expired.Revision);
        var whole = await manager.TestManagedProviderConnectionDetailsAsync(provider, expired.Id,
            new Dictionary<string, string>(), accountRevision: expired.Revision);

        var seen = Describe(whole);
        Assert.True(single.ReasonCode == ProviderCheckSignIn.NeedsSignIn, $"single {single.Health}/{single.ReasonCode}");
        Assert.True(whole.Statuses.Any(item => item.Capability == ProviderCapabilities.Metadata), seen);
        Assert.True(whole.Statuses.Where(item => item.IsSupported && item.TestedAt.HasValue)
            .All(item => item.ReasonCode == ProviderCheckSignIn.NeedsSignIn && item.Health == ProviderHealthState.Degraded), seen);
        Assert.True(manager.GetAccountSignInStatus(provider, expired.Id, expired.Revision).SignInExpired);
    }

    private static string Describe(ProviderConnectionTestResult result) =>
        string.Join("; ", result.Statuses.Select(item => $"{item.Capability}={item.Health}/{item.ReasonCode}"));

    private async Task<ProviderAccountRecord> LeftoverAsync(string provider)
    {
        var leftover = await AddAccountAsync(provider);
        await using var db = await _factory.CreateDbContextAsync();
        var row = await db.ProviderAccounts.SingleAsync(item => item.Id == leftover.Id);
        row.SettingsJson = """{"__extensionSessionSource":"0123456789abcdef0123456789abcdef"}""";
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<ProviderAccountRecord> CurrentAccountAsync(Guid id)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.ProviderAccounts.AsNoTracking().SingleAsync(item => item.Id == id);
    }

    private ProviderStatusManager CheckManager(SignedRouteFixture fixture)
    {
        var sessions = new ProviderCheckSessions(_factory, fixture.Runtime);
        var services = new ServiceCollection()
            .AddSingleton<IProviderRegistry>(fixture.Registry)
            .AddSingleton<IDbContextFactory<AllstarrDbContext>>(_factory)
            .AddSingleton<IProviderCheckSessions>(sessions)
            .AddSingleton(new ProviderDiagnosticExecutionFactory(fixture.Registry, fixture.Accounts, sessions))
            .AddSingleton(new ProviderTryOperations(fixture.Registry))
            .BuildServiceProvider();
        return new(new ConfigurationBuilder().Build(), fixture.Clients, NullLogger<ProviderStatusManager>.Instance,
            Options.Create(new SpotifyApiSettings()), Options.Create(new AppleDownloadSettings()),
            Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()), services: services);
    }
}
