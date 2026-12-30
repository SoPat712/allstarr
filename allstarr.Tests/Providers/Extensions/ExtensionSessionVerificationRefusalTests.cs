using allstarr.Providers.Extensions;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Fact]
    public async Task ARefusedSignInQueuesOneVerificationAtOnceHoweverManySongsFail()
    {
        var fixture = await AutomaticVerificationFixtureAsync();
        var account = await VerificationAccountAsync(fixture);

        var asked = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            fixture.Runtime.RequestSessionVerificationAsync(fixture.Package.Id, account, spaced: true, default)));
        Assert.Equal(1, asked.Count(item => item));
        Assert.True(await fixture.Runtime.RequestSessionVerificationAsync(fixture.Package.Id, account, spaced: false, default));

        await using var db = await _factory.CreateDbContextAsync();
        var job = Assert.Single(await db.Jobs.Where(item => item.State != DurableJobState.Cancelled).ToListAsync());
        Assert.Equal(ExtensionSessionVerificationJobHandler.Type, job.Type);
        Assert.Equal(account, job.ProviderAccountId);
        Assert.Equal(3, job.MaxAttempts);

        fixture.Clock.Advance(ExtensionRuntimeCoordinator.VerificationRequestSpacing);
        Assert.True(await fixture.Runtime.RequestSessionVerificationAsync(fixture.Package.Id, account, spaced: true, default));
        Assert.Equal(1, await db.Jobs.CountAsync(item => item.State != DurableJobState.Cancelled));
    }

    [Fact]
    public async Task ARefusedDownloadIsRetriedWhenTheHelperHasJustVerifiedTheSignIn()
    {
        var fixture = await AutomaticVerificationFixtureAsync();
        var account = await VerificationAccountAsync(fixture);
        // The verified sign-in lasts well past the next renewal check, so nothing new is queued after it.
        fixture.Handler.SessionHours = 6;
        await fixture.Runtime.RequestSessionVerificationAsync(fixture.Package.Id, account, spaced: false, default);
        var claim = (await fixture.Queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        var outcome = await new ExtensionSessionVerificationJobHandler(fixture.Runtime).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, outcome.Kind);
        await fixture.Queue.CompleteAsync(claim, outcome);

        Assert.True(await fixture.Runtime.WaitForSessionVerificationAsync(
            fixture.Package.Id, account, fixture.Clock.GetUtcNow().AddSeconds(20), Bounded()));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.Jobs.Where(item => item.State != DurableJobState.Cancelled).ToListAsync(),
            item => item.Type == ExtensionSessionVerificationJobHandler.Type);
    }

    [Fact]
    public async Task ARefusedDownloadDoesNotWaitForAVerificationThatIsBackingOff()
    {
        var fixture = await AutomaticVerificationFixtureAsync();
        var account = await VerificationAccountAsync(fixture);
        await fixture.Runtime.RequestSessionVerificationAsync(fixture.Package.Id, account, spaced: false, default);
        var claim = (await fixture.Queue.ClaimNextAsync("fixture", [ExtensionSessionVerificationJobHandler.Type]))!;
        await fixture.Queue.CompleteAsync(claim, DurableJobCompletion.Retry("session_verification_unavailable", "Try again."));

        Assert.False(await fixture.Runtime.WaitForSessionVerificationAsync(
            fixture.Package.Id, account, fixture.Clock.GetUtcNow().AddSeconds(20), Bounded()));
        Assert.Equal(0, fixture.Handler.BrowserCalls);
    }

    // The fixture clock only moves when a test moves it, so a wait that should end at once must not hang the run.
    private static CancellationToken Bounded() => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    private async Task<Guid> VerificationAccountAsync(AutomaticVerificationFixture fixture)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.ProviderAccounts.Where(item => item.ProviderId == fixture.Package.ExtensionId)
            .Select(item => item.Id).SingleAsync();
    }
}
