using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Extensions;
using allstarr.Core.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Fact]
    public async Task SignIn_ChecksOnlyThatConnectionAndEachConnectionKeepsItsOwnSession()
    {
        var package = await ReviewedPackage("5.0.0", "source-checks", signedSession: true);
        var requests = new Mock<IProviderCheckRequests>();
        var registry = new ProviderRegistry([]);
        var clients = new Mock<IHttpClientFactory>();
        var handler = new SignedSessionHandler();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var options = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_root, "downloads") };
        var coordinator = new ExtensionRuntimeCoordinator(_factory, _service, registry, registry, clients.Object,
            Mock.Of<allstarr.Core.Providers.Spotify.IProviderAccountSecretAccessor>(),
            new ProviderDownloadArtifactResolver(Mock.Of<IProviderDownloadArtifactStore>(), options, audioVerifier: FixtureAudioVerifier.Instance),
            options, _configuration, NullLogger<ExtensionRuntimeCoordinator>.Instance, checkRequests: requests.Object);
        package = await coordinator.ActivateAsync(package.Id, package.Revision);
        var older = await AddAccountAsync(package.ExtensionId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProviderAccounts.SingleAsync(item => item.Id == older.Id)).SettingsJson =
                """{"__extensionSessionSource":"0123456789abcdef0123456789abcdef"}""";
            await db.SaveChangesAsync();
        }
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var signedIn = await coordinator.CompleteSignedSessionGrantAsync(package.Id, package.Revision, "grant-1");

        var current = Assert.IsType<Guid>(signedIn.AccountId);
        Assert.NotEqual(older.Id, current);
        Assert.True(signedIn.RenewedAt >= before);
        requests.Verify(item => item.Request(package.ExtensionId, current), Times.Once);
        requests.Verify(item => item.Request(It.IsAny<string>(), It.Is<Guid?>(id => id != current)), Times.Never);
        // Each connection answers with its own sign-in.
        Assert.Equal(ExtensionSessionStates.SignedIn, (await coordinator.SignedSessionStatusAsync(package.Id, accountId: current)).State);
        var leftover = await coordinator.SignedSessionStatusAsync(package.Id, accountId: older.Id);
        Assert.Equal(older.Id, leftover.AccountId);
        Assert.Equal(ExtensionSessionStates.SignedOut, leftover.State);
        Assert.Null(leftover.RenewedAt);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var accounts = await db.ProviderAccounts.AsNoTracking().ToListAsync();
            var found = await ExtensionAccountLeftovers.FindAsync(db, accounts, default);
            Assert.Equal(ExtensionAccountLeftovers.OlderCatalog, Assert.Single(found, item => item.Key == older.Id).Value);
            Assert.DoesNotContain(found, item => item.Key == current);
        }

        // Renewal skips the leftover: it is neither renewed nor checked.
        await coordinator.RefreshSignedSessionsAsync();
        requests.Verify(item => item.Request(It.IsAny<string>(), older.Id), Times.Never);
        Assert.Equal(ExtensionSessionStates.SignedOut, (await coordinator.SignedSessionStatusAsync(package.Id, accountId: older.Id)).State);
        await coordinator.DisposeAsync();
    }

    // Moving an extension to another catalog gives it a new connection. The one Allstarr had made for the old catalog goes
    // by itself; one a person made stays until they remove it.
    [Fact]
    public async Task ActivatingAnExtensionRemovesTheConnectionAllstarrMadeForItsOlderCatalog()
    {
        var package = await ReviewedPackage("5.1.0", "older-connection", signedSession: true);
        var made = await LeftoverAsync(package.ExtensionId);
        var own = await LeftoverAsync(package.ExtensionId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var person = await db.Users.FirstAsync();
            (await db.ProviderAccounts.SingleAsync(item => item.Id == own.Id)).CreatedByUserId = person.Id;
            await db.SaveChangesAsync();
        }
        var registry = new ProviderRegistry([]);
        var clients = new Mock<IHttpClientFactory>();
        var handler = new SignedSessionHandler();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var options = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_root, "downloads") };
        await using var coordinator = new ExtensionRuntimeCoordinator(_factory, _service, registry, registry, clients.Object,
            Mock.Of<allstarr.Core.Providers.Spotify.IProviderAccountSecretAccessor>(),
            new ProviderDownloadArtifactResolver(Mock.Of<IProviderDownloadArtifactStore>(), options, audioVerifier: FixtureAudioVerifier.Instance),
            options, _configuration, NullLogger<ExtensionRuntimeCoordinator>.Instance);

        package = await coordinator.ActivateAsync(package.Id, package.Revision);

        var current = Assert.IsType<Guid>((await coordinator.SignedSessionStatusAsync(package.Id)).AccountId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var left = await db.ProviderAccounts.AsNoTracking().Where(item => item.ProviderId == package.ExtensionId).ToListAsync();
            Assert.Equal(new[] { own.Id, current }.Order(), left.Select(item => item.Id).Order());
            Assert.DoesNotContain(left, item => item.Id == made.Id);
            Assert.All(left, item => Assert.True(item.Enabled));
        }
    }
}
