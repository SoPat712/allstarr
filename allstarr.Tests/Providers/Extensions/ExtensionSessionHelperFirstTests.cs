using allstarr.Providers.Extensions;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Fact]
    public async Task SigningInHandsTheVerificationToTheHelper_AndOnlyAskedForIsTheVerificationPageOpened()
    {
        var fixture = await AutomaticVerificationFixtureAsync(expire: false);
        var package = fixture.Package;
        // An administrator signed out on purpose, so nothing signs it in again by itself.
        Assert.Equal(ExtensionSessionStates.SignedOut, (await fixture.Runtime.ClearSignedSessionAsync(package.Id, package.Revision)).State);
        await using (var before = await _factory.CreateDbContextAsync())
            Assert.Empty(await before.Jobs.Where(item => item.State == DurableJobState.Pending).ToListAsync());

        var handed = await fixture.Runtime.StartSignedSessionVerificationAsync(package.Id, package.Revision);

        Assert.NotEqual(ExtensionSessionStates.VerificationPending, handed.State);
        Assert.Null(handed.VerificationUrl);
        Assert.Equal("working", handed.Helper);
        var claim = (await fixture.Queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        var outcome = await new ExtensionSessionVerificationJobHandler(fixture.Runtime).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, outcome.Kind);
        await fixture.Queue.CompleteAsync(claim, outcome);
        var signedIn = await fixture.Runtime.SignedSessionStatusAsync(package.Id);
        Assert.Equal(ExtensionSessionStates.SignedIn, signedIn.State);
        Assert.Equal("ready", signedIn.Helper);
        Assert.Equal(1, fixture.Handler.BrowserCalls);

        // Opening the page by hand stays possible when the administrator asks for it.
        await fixture.Runtime.ClearSignedSessionAsync(package.Id, package.Revision);
        var manual = await fixture.Runtime.StartSignedSessionVerificationAsync(package.Id, package.Revision, manual: true);
        Assert.Equal(ExtensionSessionStates.VerificationPending, manual.State);
        Assert.NotNull(manual.VerificationUrl);
        Assert.Equal(1, fixture.Handler.BrowserCalls);
    }

    [Fact]
    public async Task AHelperThatCouldNotSignInIsReported_SoTheVerificationPageIsOfferedInstead()
    {
        var fixture = await AutomaticVerificationFixtureAsync();
        await fixture.Runtime.RefreshSignedSessionsAsync();
        Assert.Equal("working", (await fixture.Runtime.SignedSessionStatusAsync(fixture.Package.Id)).Helper);
        var claim = (await fixture.Queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        await fixture.Queue.CompleteAsync(claim, DurableJobCompletion.Failure("session_verification_unavailable", "The helper is unavailable."));

        Assert.Equal("failed", (await fixture.Runtime.SignedSessionStatusAsync(fixture.Package.Id)).Helper);
    }

    [Fact]
    public async Task ATryTheServiceTurnedDownSaysWhenTheNextOneIs()
    {
        var fixture = await AutomaticVerificationFixtureAsync();
        await fixture.Runtime.RefreshSignedSessionsAsync();
        Assert.Null((await fixture.Runtime.SignedSessionStatusAsync(fixture.Package.Id)).HelperRetryAt);
        var claim = (await fixture.Queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        await fixture.Queue.CompleteAsync(claim, DurableJobCompletion.Retry("session_bootstrap_unavailable", "The service is busy.", TimeSpan.FromMinutes(5)));

        var waiting = await fixture.Runtime.SignedSessionStatusAsync(fixture.Package.Id);
        Assert.Equal("working", waiting.Helper);
        Assert.NotNull(waiting.HelperRetryAt);
    }

    [Fact]
    public async Task AServiceTheHelperCannotHandleReportsNoHelper()
    {
        var fixture = await AutomaticVerificationFixtureAsync(serviceHost: "api.example.test");

        Assert.Null((await fixture.Runtime.SignedSessionStatusAsync(fixture.Package.Id)).Helper);
    }
}
