using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;

namespace allstarr.Tests;

public sealed partial class ManagedTrackDownloadBindingTests
{
    [Fact]
    public async Task AStoppedAccountIsNotAskedAndTheDownloadWaitsWithTheReason()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var track = Track(fixture.ProviderId, "track");
        var guards = new FakeGuards();
        await guards.StopAsync(fixture.ProviderId, fixture.AccountId, 0, "Downloads from Qobuz are stopped: previews only.", default);
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)), guards: guards);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.Equal(0, capability.DownloadCalls);
        Assert.Equal(ManagedTrackDownloadService.AccountStoppedCode, result.ErrorCode);
        Assert.Equal("Downloads from Qobuz are stopped: previews only.", result.SafeMessage);
        Assert.False(result.PlannedWait);
        Assert.True(result.WaitCompletion(result.ErrorCode!)!.CountsDeferral);
    }

    [Fact]
    public async Task AServiceSayingTheAccountGetsOnlyPreviewsStopsItsDownloads()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver) { DownloadFailure = ProviderError.AccountPreviewsOnly() };
        var track = Track(fixture.ProviderId, "track");
        var guards = new FakeGuards();
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)), guards: guards);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        var stopped = Assert.Single(guards.Stopped);
        Assert.Equal((fixture.ProviderId, fixture.AccountId, (long?)0), (stopped.ProviderId, stopped.ProviderAccountId, stopped.AccountRevision));
        Assert.Contains("only short previews", stopped.Reason);
        Assert.Equal(ManagedTrackDownloadService.AccountStoppedCode, result.ErrorCode);
        Assert.Equal(stopped.Reason, result.SafeMessage);
    }

    [Fact]
    public async Task ALossyFileWhereLosslessWasPromisedIsNotUsedAndStopsTheAccount()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver) { Payload = Mp3Frames() };
        var track = Track(fixture.ProviderId, "track");
        var guards = new FakeGuards();
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)), guards: guards);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.False(result.Succeeded);
        Assert.Equal(ManagedTrackDownloadService.AccountStoppedCode, result.ErrorCode);
        Assert.Contains("lossy file where it promised lossless", Assert.Single(guards.Stopped).Reason);
    }

    // MPEG-1 Layer III frames at 128 kbit/s and 44.1 kHz with silent payloads.
    private static byte[] Mp3Frames()
    {
        var frame = new byte[417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        frame[3] = 0x64;
        return Enumerable.Repeat(frame, 2).SelectMany(item => item).ToArray();
    }

    private sealed class FakeGuards : IProviderDownloadGuards
    {
        public List<ProviderDownloadGuardRecord> Stopped { get; } = [];

        public Task<ProviderDownloadGuardRecord?> FindAsync(string providerId, Guid? accountId, long? revision, CancellationToken token) =>
            Task.FromResult(Stopped.FirstOrDefault(item => item.ProviderId == providerId && item.ProviderAccountId == accountId));

        public Task<ProviderDownloadGuardRecord> StopAsync(string providerId, Guid? accountId, long? revision, string reason,
            CancellationToken token)
        {
            var record = new ProviderDownloadGuardRecord
            {
                PacingKey = DownloadPacing.Key(providerId, accountId),
                ProviderId = providerId,
                ProviderAccountId = accountId,
                AccountRevision = revision,
                Reason = reason
            };
            Stopped.Add(record);
            return Task.FromResult(record);
        }
    }
}
