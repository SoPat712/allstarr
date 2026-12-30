using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Jobs;

namespace allstarr.Tests;

public sealed partial class ManagedTrackDownloadBindingTests
{
    [Fact]
    public async Task ADownloadWhoseAccountIsCoolingDownWaitsForItsTurnWithoutAskingTheService()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var track = Track(fixture.ProviderId, "track");
        var turn = new DateTimeOffset(2026, 12, 7, 18, 5, 0, TimeSpan.Zero);
        var pacing = new FakePacing(new DownloadPacingTicket("spotify", Guid.NewGuid(), turn));
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)), pacing: pacing);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.False(result.Succeeded);
        Assert.Equal(ManagedTrackDownloadService.WaitingTurnCode, result.ErrorCode);
        Assert.Equal(turn, result.WaitUntil);
        Assert.True(result.PlannedWait);
        Assert.Equal(0, capability.DownloadCalls);
        Assert.Equal((fixture.ProviderId, fixture.AccountId), pacing.Claims.Single());
        var wait = result.WaitCompletion(result.ErrorCode!)!;
        Assert.Equal(DurableJobCompletionKind.Deferred, wait.Kind);
        Assert.Equal(turn, wait.WaitingUntil);
        Assert.False(wait.CountsDeferral);
    }

    [Fact]
    public async Task AServiceThatRefusesBeforeSendingAnythingGivesTheTurnBack()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver) { DownloadFailure = new(ProviderErrorKind.NotFound) };
        var track = Track(fixture.ProviderId, "track");
        var pacing = new FakePacing(new DownloadPacingTicket("spotify", Guid.NewGuid(), null));
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)), pacing: pacing);

        await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.Equal(1, capability.DownloadCalls);
        Assert.Single(pacing.Released);
    }

    [Fact]
    public async Task AnAdmittedDownloadKeepsItsStartWhenTheServiceSentAFile()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var track = Track(fixture.ProviderId, "track");
        var pacing = new FakePacing(new DownloadPacingTicket("spotify", Guid.NewGuid(), null));
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)), pacing: pacing);

        Assert.True((await service.ExecuteAsync(Command(fixture, "recording-keep", "track"))).Succeeded);
        Assert.Empty(pacing.Released);
    }

    private sealed class FakePacing(DownloadPacingTicket answer) : IDownloadPacing
    {
        public List<(string Provider, Guid? Account)> Claims { get; } = [];
        public List<DownloadPacingTicket> Released { get; } = [];

        public Task<DownloadPacingTicket> ClaimAsync(string providerId, Guid? accountId, Guid jobId, CancellationToken token)
        {
            Claims.Add((providerId, accountId));
            return Task.FromResult(answer);
        }

        public Task ReleaseAsync(DownloadPacingTicket ticket, CancellationToken token)
        {
            Released.Add(ticket);
            return Task.CompletedTask;
        }
    }
}
