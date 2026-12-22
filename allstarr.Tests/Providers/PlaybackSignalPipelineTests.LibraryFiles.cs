using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PlaybackSignalPipelineTests
{
    [Theory]
    [InlineData(PlaybackTransition.Start, 1)]
    [InlineData(PlaybackTransition.InferredStart, 1)]
    [InlineData(PlaybackTransition.Submission, 1)]
    [InlineData(PlaybackTransition.Progress, 0)]
    [InlineData(PlaybackTransition.Stop, 0)]
    public async Task APlayReportQueuesTheLibraryFileToBeChecked(PlaybackTransition transition, int expected)
    {
        await new PlaybackSignalPipeline(jobs).RecordAsync(Signal(transition, "track-1", TimeSpan.FromSeconds(20).Ticks));

        Assert.Equal(expected, (await PlayedFilesAsync()).Length);
    }

    [Fact]
    public async Task APlayReportedLaterQueuesTheLibraryFileAndASongFromAServiceNever()
    {
        await new PlaybackSignalPipeline(jobs).RecordAsync(Signal(PlaybackTransition.Start, "ext-deezer-song-1", 0));
        Assert.Empty(await PlayedFilesAsync());

        var (results, _, _) = await RecordDatedAsync([new("track-1", clock.UtcNow.AddHours(-3), 100, "offline-1")]);
        Assert.Equal("counted", Assert.Single(results).State);
        // The helper above ran those jobs without a file check, so the same play is reported once more under another name.
        await new allstarr.Core.ClientApiV2.V2DatedPlays(null!, new PlaybackSignalPipeline(jobs), factory, TimeProvider.System)
            .RecordResolvedAsync(DatedExecution(), [new("track-1", clock.UtcNow.AddHours(-2), 100, "offline-2")], DatedItems);
        var job = Assert.Single(await PlayedFilesAsync());
        Assert.Equal(user, job.OwnerUserId);
        // Behind everything a listener waits for.
        Assert.True(job.Priority < 0);
    }

    [Fact]
    public async Task AFileCheckThatCannotBeQueuedDoesNotTouchThePlay()
    {
        await new PlaybackSignalPipeline(jobs).RecordAsync(Signal(PlaybackTransition.Start, "track-1", 0));

        Assert.Empty(await PlayedFilesAsync(new LibraryFileDamageTests.MediaServer()));
    }

    private async Task<DurableJobRecord[]> PlayedFilesAsync(LibraryFileDamageTests.MediaServer? server = null)
    {
        server ??= new() { File = (AudioDamageCheckTests.Wave(2, 2), clock.UtcNow) };
        var files = LibraryFileDamageTests.Create(factory, jobs, clock, new TestBackendLibraryAccess(factory, "music"), server,
            Path.Combine(Path.GetTempPath(), "allstarr-played-files"));
        var handler = new PlaybackSignalJobHandler(new Scrobbles(), new Lyrics(), factory, playbackTracks, libraryFiles: files);
        while (await jobs.ClaimNextAsync("played", [PlaybackSignalPipeline.JobType]) is { } claim)
        {
            var completion = await handler.ExecuteAsync(new(claim, EmptyServices.Instance), default);
            Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
            await jobs.CompleteAsync(claim, completion);
        }
        await using var db = await factory.CreateDbContextAsync();
        return await db.Jobs.AsNoTracking().Where(job => job.Type == LibraryFileCheckJobHandler.Type).ToArrayAsync();
    }
}
