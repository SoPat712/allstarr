using allstarr.Core.Caching;
using allstarr.Core.Downloads;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed partial class RecordingKeptFilesTests
{
    [Fact]
    public async Task AKeptSongAndItsQualityCheckOutliveTheDownloadItCameFrom()
    {
        var published = await Service().PublishAsync(Request());
        var (clock, _, _, _) = CreateInterestPipeline();
        await SetJobStateAsync(DurableJobState.Succeeded, clock);

        Assert.Equal(1, (await artifacts.DeleteFinishedWorkspacesAsync(clock.UtcNow.AddDays(8))).Removed);

        Assert.False(File.Exists(artifact.SourcePath));
        await using (var db = await factory.CreateDbContextAsync())
            Assert.Equal(audio, await File.ReadAllBytesAsync((await db.ManagedFiles.SingleAsync(item => item.Id == published.ManagedFileId)).CanonicalPath));
        await queue.EnqueueAsync(AudioQualityCheckJobHandler.Request(artifact.Id, owner, force: true));
        var claim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("quality-after-cleanup", [AudioQualityCheckJobHandler.Type]));
        using var cache = new FileMediaApplicationCache(new FileMediaCacheOptions(Path.Combine(root, "quality-cache")),
            new SystemPlatformClock(), NullLogger<FileMediaApplicationCache>.Instance);
        var completion = await new AudioQualityCheckJobHandler(factory, artifacts, new AudioQualityAnalyzer(cache), queue)
            .ExecuteAsync(new(claim, services), CancellationToken.None);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
    }

    [Fact]
    public async Task AnUnfinishedKeepHoldsItsDownloadUntilItsReservationIsReleased()
    {
        var reservation = await PlaceReservationAsync(ReservationKey());
        var (clock, jobs, kept, _) = CreateInterestPipeline();
        await SetJobStateAsync(DurableJobState.Succeeded, clock);
        clock.UtcNow = clock.UtcNow.AddDays(8);
        Assert.Equal(0, (await artifacts.DeleteFinishedWorkspacesAsync(clock.UtcNow)).Removed);
        Assert.True(File.Exists(artifact.SourcePath));

        Assert.Equal(1, await kept.RecoverReservationsAsync());
        Assert.Equal(1, (await artifacts.DeleteFinishedWorkspacesAsync(clock.UtcNow)).Removed);

        // The records alone still prove that the unpublished copy may go.
        clock.UtcNow = clock.UtcNow.AddDays(1);
        var claim = Assert.IsType<DurableJobClaim>(await jobs.ClaimNextAsync("reservation-cleanup", [RecordingKeptFiles.KeptCleanupJobType]));
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await kept.CleanupAsync(claim)).Kind);
        Assert.False(File.Exists(reservation.File.CanonicalPath));
    }
}
