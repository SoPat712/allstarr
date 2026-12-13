using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests
{
    // A pass over a long album runs for many minutes; a reverse proxy gives up on a request after about two.
    [Fact]
    public async Task Review_AndResumeAnswerWhileAnotherAdditionsPassIsUnderWay()
    {
        var other = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Guid>(), "song", It.IsAny<CancellationToken>()))
            .Returns<ProtocolExecutionContext, Guid, string, CancellationToken>((_, id, _, _) =>
                Task.FromResult<IReadOnlyList<Song>>([new Song { CanonicalRecordingId = id, Title = "Song " + id.ToString("N")[..6] }]));
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == recordingId),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PromotionAcquisitionResult(null, false, "No source meets the floor."));
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == other),
                It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>(async (_, _, _, _, _) =>
            {
                holding.TrySetResult();
                await release.Task;
                return new PromotionAcquisitionResult(null, true, "Waiting for download.");
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var held = await batch.StartAsync(Context, Request("held") with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        Assert.Equal("Needs review", Assert.Single((await batch.GetAsync(Context, held.Id)).Tracks).Outcome);
        var running = await batch.StartAsync(Context, Request("running") with { RecordingId = other, Unit = "song", ArtifactId = Guid.Empty });
        var pass = Task.Run(() => ExecuteBatchAsync(batch));
        await holding.Task;

        var resuming = batch.ResumeAsync(Context, held.Id);
        var resumeAnswered = await Task.WhenAny(resuming, Task.Delay(TimeSpan.FromSeconds(30)));
        var skipping = batch.ReviewAsync(Context, held.Id, recordingId, "skip", null);
        var skipAnswered = await Task.WhenAny(skipping, Task.Delay(TimeSpan.FromSeconds(30)));
        release.TrySetResult();
        await pass;

        // Nothing is left to resume while the song waits for its review; the answer says so at once.
        Assert.Same(resuming, resumeAnswered);
        Assert.Equal(PromotionFailure.NotResumable, (await Assert.ThrowsAsync<PromotionException>(() => resuming)).Failure);
        Assert.Same(skipping, skipAnswered);
        var skipped = await skipping;
        Assert.Equal("Queued", skipped.Outcome);
        Assert.Equal("Skipped", Assert.Single(skipped.Tracks).Outcome);
        // The other addition's pass ran to its own end.
        Assert.Equal("Running", (await batch.GetAsync(Context, running.Id)).Outcome);
        acquisition.Verify(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == other),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Review_StopsTheAdditionsOwnPassAtItsCurrentStepAndTheAdditionCarriesOn()
    {
        await SaveBatchProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new Song { CanonicalRecordingId = recordingId, Title = "Missing source", Artist = "Artist", Album = "Album", Track = 1 },
                new Song { CanonicalRecordingId = second, Title = "Slow song", Artist = "Artist", Album = "Album", Track = 2 }
            });
        var source = await WaveSourceAsync();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = true;
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == recordingId),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PromotionAcquisitionResult(null, false, "No source meets the floor."));
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == second),
                It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>(async (_, _, _, _, token) =>
            {
                if (slow)
                {
                    holding.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return new PromotionAcquisitionResult(source, false, "Verified source.");
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        var pass = Task.Run(() => ExecuteBatchAsync(batch));
        await holding.Task;

        // The first song is held while the same pass still works on the second.
        var skipping = batch.ReviewAsync(Context, run.Id, recordingId, "skip", null);
        var answered = await Task.WhenAny(skipping, Task.Delay(TimeSpan.FromSeconds(30)));
        slow = false;
        Assert.Same(skipping, answered);
        var skipped = await skipping;
        Assert.Equal("Skipped", Assert.Single(skipped.Tracks, track => track.RecordingId == recordingId).Outcome);
        await pass;
        await using (var db = factory.CreateDbContext())
        {
            // The stopped pass's job comes back shortly and then ends, since the review queued the addition's next pass.
            var stopped = await db.Jobs.AsNoTracking().SingleAsync(item => item.Id == run.JobId);
            Assert.Equal(DurableJobState.RetryScheduled, stopped.State);
            Assert.Equal(0, stopped.FailureCount);
        }

        for (var attempt = 0; attempt < 3 && (await batch.GetAsync(Context, run.Id)).Outcome != "Placed"; attempt++)
            await ExecuteBatchAsync(batch);

        var done = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", done.Outcome);
        Assert.Equal("Skipped", Assert.Single(done.Tracks, track => track.RecordingId == recordingId).Outcome);
        Assert.Equal("Placed", Assert.Single(done.Tracks, track => track.RecordingId == second).Outcome);
    }

    [Fact]
    public async Task Album_ASongTheFolderRefusesSaysWhatTheFolderAnswered()
    {
        await new PromotionProfiles(factory).SaveMineAsync(Context, new()
        {
            NamingConfirmed = true,
            DefaultUnit = "album",
            NamingScript = "%album%/%title%.%_extension%",
            FakeLosslessCheck = false,
            ReplayGain = false,
            CoverMode = "none",
            LyricsMode = "off"
        });
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album", Track = 1 } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        // A file where the album's folder belongs: making the folder fails the way a refusing share does.
        await File.WriteAllTextAsync(Path.Combine(directory, "library", "music", "Album"), "");

        await ExecuteBatchAsync(batch);

        var track = Assert.Single((await batch.GetAsync(Context, run.Id)).Tracks);
        Assert.Equal("Needs review", track.Outcome);
        var placement = Assert.Single(track.Steps, step => step.Name == "Placement");
        Assert.StartsWith("This song could not be written to the library folder: ", placement.Reason);
        Assert.EndsWith(". Check the folder, then resume the addition.", placement.Reason);
    }
}
