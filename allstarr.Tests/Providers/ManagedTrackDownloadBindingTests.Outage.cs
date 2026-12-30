using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;

namespace allstarr.Tests;

public sealed partial class ManagedTrackDownloadBindingTests
{
    [Fact]
    public async Task ADownloadThatHitsAnOutageWaitsWithoutSpendingAnAttempt()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver) { DownloadFailure = new(ProviderErrorKind.TransientFailure) };
        var track = Track(fixture.ProviderId, "track");
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)));

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.Equal(ManagedTrackDownloadService.TemporaryFailureCode, result.ErrorCode);
        Assert.Equal(TestClock.Instance.UtcNow.AddMinutes(1), result.WaitUntil);
        var wait = result.WaitCompletion(result.ErrorCode!)!;
        Assert.True(wait.CountsDeferral);
        Assert.Equal(allstarr.Core.Jobs.DurableJobCompletionKind.Deferred, wait.Kind);
    }

    [Fact]
    public async Task AServiceThatCouldNotBeAskedIsNeverRecordedAsNotHavingTheSong()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver)
        {
            AvailabilityFailure = new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(5))
        };
        var track = Track(fixture.ProviderId, "track");
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)));

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.NotEqual("managed_download_unavailable", result.ErrorCode);
        Assert.Equal(TestClock.Instance.UtcNow.AddMinutes(5), result.WaitUntil);
        Assert.Equal(0, capability.DownloadCalls);
    }

    [Fact]
    public async Task ASongTheServiceDoesNotHaveIsStillReportedUnavailable()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver) { AvailabilityFailure = new(ProviderErrorKind.NotFound) };
        var track = Track(fixture.ProviderId, "track");
        var service = Service(fixture, capability, Plan(fixture, capability, track, track, Account(fixture, 0)));

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));

        Assert.Equal("managed_download_unavailable", result.ErrorCode);
        Assert.Null(result.WaitUntil);
    }
}
