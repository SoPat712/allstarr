using allstarr.Providers.Extensions;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Fact]
    public async Task AnUpdateKeepsTheVersionItReplacedAndOnlyThatOne()
    {
        var first = await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");
        Assert.True(Directory.Exists(first.PackagePath));
        Assert.Equal(first.Id, Assert.Single(await KeptPackages()).Id);

        var third = await InstalledVersion("3.0.0");

        Assert.Equal(second.Id, Assert.Single(await KeptPackages()).Id);
        Assert.False(Directory.Exists(first.PackagePath));
        Assert.True(Directory.Exists(second.PackagePath));
        Assert.True(Directory.Exists(third.PackagePath));
        // A restart cleans up what updates left behind, but not the kept version.
        await _service.ReconcileSupersededPackagesAsync(default);
        Assert.True(Directory.Exists(second.PackagePath));
    }

    [Fact]
    public async Task GoingBackTakesTheReviewAndActivationOfAnUpdateAndHoldsTheVersionItLeaves()
    {
        var coordinator = Coordinator(new SignedSessionHandler());
        var first = await InstalledVersion("1.0.0", coordinator);
        var second = await InstalledVersion("2.0.0", coordinator);
        var account = await AddAccountAsync(first.ExtensionId);

        var back = await _service.StageGoingBackAsync(second.Id, second.Revision);

        Assert.Equal("1.0.0", back.Version);
        Assert.Equal(second.Id, back.PreviousPackageId);
        Assert.Equal(first.Sha256, back.Sha256);
        Assert.Equal(first.ContentSha256, back.ContentSha256);
        Assert.NotEqual(first.PackagePath, back.PackagePath);
        Assert.Equal(ExtensionPackageState.ReviewRequired, back.State);
        Assert.All(await _service.ListPermissionReviewsAsync(back.Id),
            item => Assert.Equal(ExtensionPermissionDecision.Pending, item.Decision));
        // Until it is reviewed and turned on, the newer version runs on.
        Assert.Equal("2.0.0", (await RunningPackage()).Version);

        back = await coordinator.ActivateAsync((await Approve(back)).Id, back.Revision + 1);

        Assert.Equal(ExtensionPackageState.Active, back.State);
        Assert.Equal("2.0.0", back.HeldVersion);
        Assert.Equal("1.0.0", (await RunningPackage()).Version);
        Assert.Empty(await KeptPackages());
        Assert.False(Directory.Exists(first.PackagePath));
        Assert.False(Directory.Exists(second.PackagePath));
        Assert.True(Directory.Exists(back.PackagePath));
        Assert.Contains(await _service.ListLogsAsync(back.Id), item => item.EventCode == "package.went-back" &&
            item.Message.Contains("2.0.0", StringComparison.Ordinal) && item.Message.Contains("1.0.0", StringComparison.Ordinal));
        await using var db = await _factory.CreateDbContextAsync();
        var kept = await db.ProviderAccounts.AsNoTracking().SingleAsync(item => item.Id == account.Id);
        Assert.Equal((account.SettingsJson, account.Revision, true), (kept.SettingsJson, kept.Revision, kept.Enabled));
    }

    [Fact]
    public async Task TheSignInStaysWhenGoingBackWithinOneCatalog()
    {
        var coordinator = Coordinator(new SignedSessionHandler());
        var first = await ReviewedPackage("1.0.0", "signed-one", signedSession: true);
        first = await coordinator.ActivateAsync(first.Id, first.Revision);
        var signedIn = await coordinator.CompleteSignedSessionGrantAsync(first.Id, first.Revision, "grant-1");
        var second = await ReviewedPackage("2.0.0", "signed-two", signedSession: true);
        second = await coordinator.ActivateAsync(second.Id, second.Revision);

        var back = await Approve(await _service.StageGoingBackAsync(second.Id, second.Revision));
        back = await coordinator.ActivateAsync(back.Id, back.Revision);

        var session = await coordinator.SignedSessionStatusAsync(back.Id);
        Assert.Equal(ExtensionSessionStates.SignedIn, session.State);
        Assert.Equal(signedIn.AccountId, session.AccountId);
    }

    [Theory]
    [InlineData("2.0.0", true)]
    [InlineData("1.5.0", true)]
    [InlineData("2.0.0-rc.1", true)]
    [InlineData("2.0.1", false)]
    [InlineData("3.0.0-beta.1", false)]
    public void AHeldVersionStaysHeldUntilANewerOneAppears(string offered, bool held)
    {
        Assert.Equal(held, ExtensionControlPlaneService.IsHeld(offered, "2.0.0"));
        Assert.False(ExtensionControlPlaneService.IsHeld(offered, null));
    }

    [Theory]
    [InlineData("1.5.0", "2.0.0")] // Still older than the version somebody went back from.
    [InlineData("2.0.0", null)]    // Put back by hand.
    [InlineData("2.1.0", null)]    // The newer version the hold waited for.
    public async Task AHoldEndsWithTheHeldVersionOrANewerOne(string installed, string? held)
    {
        await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");
        var back = await Approve(await _service.StageGoingBackAsync(second.Id, second.Revision));
        await _service.ActivateAsync(back.Id, back.Revision);

        var next = await InstalledVersion(installed, suffix: "again");

        Assert.Equal(held, next.HeldVersion);
        // An update after going back can be gone back on as well.
        Assert.Equal("1.0.0", Assert.Single(await KeptPackages()).Version);
    }

    [Fact]
    public async Task InstallingAnOlderVersionByHandHoldsTheNewerOne()
    {
        await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");

        var older = await InstalledVersion("1.5.0");

        Assert.Equal("2.0.0", older.HeldVersion);
        Assert.Empty(await KeptPackages());
        Assert.False(Directory.Exists(second.PackagePath));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    public async Task AKeptVersionThatNoLongerPassesTheChecksIsRefusedAndTheRunningOneStays(string damage)
    {
        var first = await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");
        if (damage == "missing") Directory.Delete(first.PackagePath, true);
        else File.AppendAllText(Path.Combine(first.PackagePath, "index.js"), "// changed");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.StageGoingBackAsync(second.Id, second.Revision));

        Assert.StartsWith("Version 1.0.0 can't be used any more:", error.Message, StringComparison.Ordinal);
        Assert.EndsWith("Fixture stays on version 2.0.0.", error.Message, StringComparison.Ordinal);
        Assert.Equal(second.Id, (await RunningPackage()).Id);
        Assert.Equal(second.Revision, (await RunningPackage()).Revision);
        Assert.True(Directory.Exists(second.PackagePath));
        // It isn't offered a second time.
        Assert.Empty(await KeptPackages());
        Assert.False(Directory.Exists(first.PackagePath));
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.StageGoingBackAsync(second.Id, second.Revision));
        Assert.Equal("There's no earlier version of Fixture to go back to.", error.Message);
        Assert.Equal(2, (await _service.ListPackagesAsync()).Count);
    }

    [Fact]
    public async Task ACopyThatFailsItsStartLeavesTheRunningVersionAlone()
    {
        var coordinator = Coordinator(new SignedSessionHandler());
        var first = await InstalledVersion("1.0.0", coordinator);
        var second = await InstalledVersion("2.0.0", coordinator);
        var back = await Approve(await _service.StageGoingBackAsync(second.Id, second.Revision));
        File.AppendAllText(Path.Combine(back.PackagePath, "index.js"), "// changed");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ActivateAsync(back.Id, back.Revision));

        Assert.StartsWith("Version 1.0.0 can't be used any more:", error.Message, StringComparison.Ordinal);
        var packages = await _service.ListPackagesAsync();
        Assert.Equal(second.Id, Assert.Single(packages, item => item.State != ExtensionPackageState.Uninstalled).Id);
        Assert.Equal(second.Revision, packages.Single(item => item.Id == second.Id).Revision);
        Assert.False(Directory.Exists(back.PackagePath));
        Assert.False(Directory.Exists(first.PackagePath));
        Assert.True(Directory.Exists(second.PackagePath));
    }

    [Fact]
    public async Task DenyingANeededPermissionKeepsTheRunningVersionAndTheKeptOne()
    {
        var first = await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");
        var back = await _service.StageGoingBackAsync(second.Id, second.Revision);

        back = await _service.ReviewAsync(back.Id, _reviewer, back.Revision,
            [new("network", "https://api.example.test/", true), new("secret", "accountToken", false)]);

        Assert.Equal(ExtensionPackageState.Uninstalled, back.State);
        Assert.Equal("required_permission_denied", back.FailureCode);
        Assert.False(Directory.Exists(back.PackagePath));
        Assert.Equal(second.Id, (await RunningPackage()).Id);
        Assert.Equal(first.Id, Assert.Single(await KeptPackages()).Id);
    }

    [Fact]
    public async Task AWaitingCopyCanBeGivenUpAndAskedForAgain()
    {
        await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");
        var back = await _service.StageGoingBackAsync(second.Id, second.Revision);
        var again = await _service.StageGoingBackAsync(second.Id, second.Revision);
        Assert.NotEqual(back.Id, again.Id);
        Assert.False(Directory.Exists(back.PackagePath));

        await _service.UninstallAsync(again.Id, again.Revision);

        Assert.Equal(second.Id, Assert.Single(await _service.ListPackagesAsync(), item => item.State != ExtensionPackageState.Uninstalled).Id);
        Assert.Single(await KeptPackages());
        // An ordinary update still has to be reviewed first.
        var update = await _service.StageAsync(Package("3.0.0", "waiting-update"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UninstallAsync(update.Id, update.Revision));
    }

    [Fact]
    public async Task AnUpdateTurnedOnMeanwhileTakesTheWaitingCopyAway()
    {
        await InstalledVersion("1.0.0");
        var second = await InstalledVersion("2.0.0");
        var back = await _service.StageGoingBackAsync(second.Id, second.Revision);

        await InstalledVersion("3.0.0");

        Assert.Equal(ExtensionPackageState.Uninstalled, (await _service.ListPackagesAsync()).Single(item => item.Id == back.Id).State);
        Assert.False(Directory.Exists(back.PackagePath));
        Assert.Equal(second.Id, Assert.Single(await KeptPackages()).Id);
    }

    [Fact]
    public async Task UninstallingTheExtensionTakesTheKeptVersionWithIt()
    {
        var coordinator = Coordinator(new SignedSessionHandler());
        var first = await InstalledVersion("1.0.0", coordinator);
        var second = await InstalledVersion("2.0.0", coordinator);
        await coordinator.DisableAsync(second.Id, second.Revision);
        // Turned off, it can still go back.
        var back = await _service.StageGoingBackAsync(second.Id, second.Revision + 1);

        await coordinator.UninstallAsync(second.Id, second.Revision + 1);

        Assert.All(await _service.ListPackagesAsync(), item => Assert.Equal(ExtensionPackageState.Uninstalled, item.State));
        Assert.Empty(await KeptPackages());
        Assert.False(Directory.Exists(first.PackagePath));
        Assert.False(Directory.Exists(back.PackagePath));
    }

    [Fact]
    public async Task UninstallingARunningExtensionTurnsItOffFirst()
    {
        var coordinator = Coordinator(new SignedSessionHandler());
        var first = await InstalledVersion("1.0.0", coordinator);
        var running = await InstalledVersion("2.0.0", coordinator);
        Assert.Equal(ExtensionPackageState.Active, running.State);

        // Somebody else changed it in the meantime: nothing is turned off or removed.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => coordinator.UninstallAsync(running.Id, running.Revision - 1));
        Assert.Equal(ExtensionPackageState.Active, (await _service.ListPackagesAsync()).Single(item => item.Id == running.Id).State);

        var removed = await coordinator.UninstallAsync(running.Id, running.Revision);

        Assert.Equal(ExtensionPackageState.Uninstalled, removed.State);
        Assert.All(await _service.ListPackagesAsync(), item => Assert.Equal(ExtensionPackageState.Uninstalled, item.State));
        Assert.False(Directory.Exists(running.PackagePath));
        Assert.False(Directory.Exists(first.PackagePath));
    }

    [Fact]
    public async Task GoingBackNeedsTheInstalledPackageAsItWasRead()
    {
        var first = await InstalledVersion("1.0.0");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.StageGoingBackAsync(first.Id, first.Revision));
        Assert.Equal("There's no earlier version of Fixture to go back to.", error.Message);
        var second = await InstalledVersion("2.0.0");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _service.StageGoingBackAsync(second.Id, second.Revision - 1));
        first = (await _service.ListPackagesAsync()).Single(item => item.Id == first.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.StageGoingBackAsync(first.Id, first.Revision));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.StageGoingBackAsync(Guid.CreateVersion7(), 0));
    }

    private async Task<ExtensionPackageRecord> InstalledVersion(
        string version, ExtensionRuntimeCoordinator? coordinator = null, string suffix = "version")
    {
        var package = await ReviewedPackage(version, $"{suffix}-{version}");
        return coordinator == null
            ? await _service.ActivateAsync(package.Id, package.Revision)
            : await coordinator.ActivateAsync(package.Id, package.Revision);
    }

    private Task<ExtensionPackageRecord> Approve(ExtensionPackageRecord package) => _service.ReviewAsync(package.Id, _reviewer,
        package.Revision, [new("network", "https://api.example.test/", true), new("secret", "accountToken", true)]);

    private async Task<ExtensionPackageRecord> RunningPackage() =>
        (await _service.ListPackagesAsync()).Single(item => item.State == ExtensionPackageState.Active);

    private async Task<ExtensionPackageRecord[]> KeptPackages() =>
        (await _service.ListPackagesAsync()).Where(item => item.KeptAt != null).ToArray();
}
