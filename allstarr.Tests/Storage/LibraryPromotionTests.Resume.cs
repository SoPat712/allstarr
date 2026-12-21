using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests
{
    [Fact]
    public async Task Album_ASongTheFolderWillNotTakeIsHeldWhileTheOthersArePlacedAndResumes()
    {
        await SaveYearFolderProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => YearFolderSongs(second));
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        // The library now lists the album under the first song's year, so the second song's folder needs a choice.
        var listed = await SeedYearFolderAsync("Album (2020)");

        await ExecuteBatchAsync(batch);

        var held = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Needs review", held.Outcome);
        Assert.Equal("Ready songs were placed; review the held songs individually. Not added yet: \"Second\".", held.Reason);
        var placed = Assert.Single(held.Tracks, track => track.RecordingId == recordingId);
        Assert.Equal("Placed", placed.Outcome);
        var waiting = Assert.Single(held.Tracks, track => track.RecordingId == second);
        Assert.Equal("Needs review", waiting.Outcome);
        Assert.Contains(waiting.Steps, step => step.Name == "Placement" && step.Outcome == "Needs review" &&
            step.Reason == new PromotionException(PromotionFailure.DestinationChoiceRequired).Message);

        await using (var db = factory.CreateDbContext())
        {
            db.LibraryTracks.Remove(await db.LibraryTracks.SingleAsync(item => item.Id == listed));
            await db.SaveChangesAsync();
        }
        var resumed = await batch.ResumeAsync(Context, run.Id);
        Assert.Equal(run.Id, resumed.Id);
        Assert.Equal("Queued", resumed.Outcome);
        await ExecuteBatchAsync(batch);

        var done = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", done.Outcome);
        Assert.All(done.Tracks, track => Assert.Equal("Placed", track.Outcome));
        Assert.Equal(placed.ManagedFileId, Assert.Single(done.Tracks, track => track.RecordingId == recordingId).ManagedFileId);
        Assert.EndsWith(Path.Combine("Album (2019)", "Second.wav"), Assert.Single(done.Tracks, track => track.RecordingId == second).DestinationPath);
        acquisition.Verify(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        await using var verify = factory.CreateDbContext();
        Assert.Equal(2, await verify.ManagedFiles.CountAsync());
    }

    [Fact]
    public async Task Album_ASongWhoseSourceRanOutOfTimeIsHeldWithoutStoppingTheOthers()
    {
        await SaveBatchProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new Song { CanonicalRecordingId = recordingId, Title = "Slow", Artist = "Artist", Album = "Album", Track = 1 },
                new Song { CanonicalRecordingId = second, Title = "Ready", Artist = "Artist", Album = "Album", Track = 2 }
            });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == recordingId),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("The provider execution deadline has expired."));
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == second),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });

        await ExecuteBatchAsync(batch);

        var result = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Needs review", result.Outcome);
        var slow = Assert.Single(result.Tracks, track => track.RecordingId == recordingId);
        Assert.Equal("Needs review", slow.Outcome);
        Assert.Contains(slow.Steps, step => step.Name == "Acquire" && step.Outcome == "Needs review");
        Assert.Equal("Placed", Assert.Single(result.Tracks, track => track.RecordingId == second).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_AsksTheServicesAgainForASongNoSourceHad(bool downloaded)
    {
        await SaveBatchProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new Song { CanonicalRecordingId = recordingId, Title = "Absent", Artist = "Artist", Album = "Album", Track = 1 },
                new Song { CanonicalRecordingId = second, Title = "Ready", Artist = "Artist", Album = "Album", Track = 2 }
            });
        var source = await WaveSourceAsync();
        // A download that finished without a copy good enough, or no source to ask at all.
        var download = downloaded ? (await queue.EnqueueAsync(new DurableJobEnqueueRequest<Guid>(PromotionAcquisition.JobType,
            "finished-download", Guid.NewGuid(), owner))).JobId : (Guid?)null;
        if (download != null)
            await using (var db = factory.CreateDbContext())
            {
                (await db.Jobs.SingleAsync(item => item.Id == download)).State = DurableJobState.Succeeded;
                await db.SaveChangesAsync();
            }
        var available = false;
        var attempts = new List<(Guid? Job, int Attempt)>();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) =>
            {
                if (track.RecordingId == second || available)
                {
                    if (track.RecordingId == recordingId) attempts.Add((track.AcquisitionJobId, track.SourceAttempt));
                    return Task.FromResult(new PromotionAcquisitionResult(source, false, "Verified source."));
                }
                track.AcquisitionJobId = download;
                return Task.FromResult(new PromotionAcquisitionResult(null, false, "No authorized download identity remains for this recording."));
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var held = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Needs review", held.Outcome);
        Assert.Equal("Needs review", Assert.Single(held.Tracks, track => track.RecordingId == recordingId).Outcome);

        available = true;
        await batch.ResumeAsync(Context, run.Id);
        await ExecuteBatchAsync(batch);

        var done = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", done.Outcome);
        Assert.All(done.Tracks, track => Assert.Equal("Placed", track.Outcome));
        // The spent download is not read again; the song is asked for under a new attempt.
        Assert.Equal(((Guid?)null, downloaded ? 1 : 0), Assert.Single(attempts));
    }

    [Fact]
    public async Task AlbumPreview_ShowsTheFolderChoiceAnyOfItsSongsNeeds()
    {
        await SaveYearFolderProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => YearFolderSongs(second));
        await SeedYearFolderAsync("Album (2020)");
        var batch = BatchService(catalog.Object, Mock.Of<IPromotionAcquisition>());
        var request = Request() with { ArtifactId = Guid.Empty, Unit = "album" };

        // The opened song fits the folder the library has; the album's other song does not, and adding checks both.
        var preview = await batch.PreviewAsync(Context, request);
        Assert.True(preview.RequiresDestinationChoice);
        Assert.Equal([2019, 2020], preview.DestinationChoices.Select(choice => choice.Year));
        Assert.Equal(PromotionFailure.DestinationChoiceRequired,
            (await Assert.ThrowsAsync<PromotionException>(() => batch.StartAsync(Context, request))).Failure);

        var chosen = await batch.StartAsync(Context, request with { NamingYear = 2020 });
        Assert.Equal(2, chosen.Tracks.Count);
    }

    [Fact]
    public async Task PromotionCancel_ReturnsWhileAnotherAdditionsPassHoldsTheGate()
    {
        var other = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Guid>(), "song", It.IsAny<CancellationToken>()))
            .Returns<ProtocolExecutionContext, Guid, string, CancellationToken>((_, id, _, _) =>
                Task.FromResult<IReadOnlyList<Song>>([new Song { CanonicalRecordingId = id, Title = "Song " + id.ToString("N")[..6] }]));
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>(async (_, _, _, _, _) =>
            {
                holding.TrySetResult();
                await release.Task;
                return new PromotionAcquisitionResult(null, true, "Waiting for download.");
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        batch.CancelWait = TimeSpan.FromMilliseconds(200);
        var waiting = await batch.StartAsync(Context, Request("waiting") with { Unit = "song", ArtifactId = Guid.Empty });
        var running = await batch.StartAsync(Context, Request("running") with { RecordingId = other, Unit = "song", ArtifactId = Guid.Empty });
        Assert.NotEqual(waiting.Id, running.Id);
        // The first addition's job is not due yet, so the other addition's pass is the one that runs.
        await using (var db = factory.CreateDbContext())
        {
            (await db.Jobs.SingleAsync(item => item.Id == waiting.JobId)).AvailableAt = DateTimeOffset.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }
        var pass = Task.Run(() => ExecuteBatchAsync(batch));
        await holding.Task;

        var cancelling = batch.CancelAsync(Context, waiting.Id);
        var finished = await Task.WhenAny(cancelling, Task.Delay(TimeSpan.FromSeconds(30)));
        release.TrySetResult();
        await pass;

        Assert.Same(cancelling, finished);
        var cancelled = await cancelling;
        Assert.Equal("Cancelled", cancelled.Outcome);
        Assert.Equal("Cancelled", Assert.Single(cancelled.Tracks).Outcome);
        Assert.Equal("Cancelled", (await batch.GetAsync(Context, waiting.Id)).Outcome);
        Assert.Equal("Running", (await batch.GetAsync(Context, running.Id)).Outcome);
    }

    [Fact]
    public async Task Resume_ContinuesACancelledAdditionAsTheSameAddition()
    {
        await SaveBatchProfileAsync();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album" } });
        var download = await queue.EnqueueAsync(new DurableJobEnqueueRequest<object>(PromotionAcquisition.JobType, "pending-download", new { }, owner));
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) =>
            {
                if (track.SourceAttempt > 0) return Task.FromResult(new PromotionAcquisitionResult(source, false, "Verified source."));
                track.AcquisitionJobId = download.JobId;
                return Task.FromResult(new PromotionAcquisitionResult(null, true, "Waiting for download."));
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        await batch.CancelAsync(Context, run.Id);

        var resumed = await batch.ResumeAsync(Context, run.Id);

        Assert.Equal(run.Id, resumed.Id);
        Assert.Equal("Queued", resumed.Outcome);
        Assert.NotEqual(run.JobId, resumed.JobId);
        var queuedTrack = Assert.Single(resumed.Tracks);
        Assert.Equal("Queued", queuedTrack.Outcome);
        Assert.Empty(queuedTrack.Steps);
        await ExecuteBatchAsync(batch);
        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        var track = Assert.Single(placed.Tracks);
        // The cancelled download is started again under a new attempt; nothing else is new.
        Assert.Equal(1, track.SourceAttempt);
        Assert.True(File.Exists(track.DestinationPath));
        await using var db = factory.CreateDbContext();
        Assert.Single(await db.Set<PromotionRunRecord>().ToArrayAsync());
        Assert.Single(await db.ManagedFiles.ToArrayAsync());
    }

    [Fact]
    public async Task Resume_FollowsTheOwnersReplayGainSettingAsItIsNow()
    {
        var profiles = new PromotionProfiles(factory);
        var profile = new PromotionProfile
        {
            NamingConfirmed = true,
            NamingScript = "%title%.%_extension%",
            FakeLosslessCheck = false,
            ReplayGain = true,
            CoverMode = "none",
            LyricsMode = "off"
        };
        await profiles.SaveMineAsync(Context, profile);
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album" } });
        var download = await queue.EnqueueAsync(new DurableJobEnqueueRequest<object>(PromotionAcquisition.JobType, "pending-download-gain", new { }, owner));
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) =>
            {
                track.AcquisitionJobId = download.JobId;
                return Task.FromResult(new PromotionAcquisitionResult(null, true, "Waiting for download."));
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        await batch.CancelAsync(Context, run.Id);

        // ReplayGain stopped the addition (a long album ran out of time), so its owner turns it off and resumes.
        await profiles.SaveMineAsync(Context, profile with { ReplayGain = false });
        await batch.ResumeAsync(Context, run.Id);

        await using var db = factory.CreateDbContext();
        var saved = await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == run.Id);
        Assert.False(LibraryPromotionService.ReadAlbum(saved)!.Profile.ReplayGain);
    }

    [Fact]
    public async Task Resume_AsksTheLibraryAgainWhenOnlyItsConfirmationFailed()
    {
        await SaveBatchProfileAsync();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album" } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        // While the library is still confirming there is nothing to resume.
        Assert.Equal(PromotionFailure.NotResumable,
            (await Assert.ThrowsAsync<PromotionException>(() => batch.ResumeAsync(Context, run.Id))).Failure);
        Guid refreshId;
        await using (var db = factory.CreateDbContext())
        {
            var refresh = await db.Jobs.SingleAsync(item => item.Type == "library.refresh");
            refreshId = refresh.Id;
            refresh.State = DurableJobState.Succeeded;
            await db.SaveChangesAsync();
        }
        var link = await queue.EnqueueAsync(new DurableJobEnqueueRequest<LibraryRecordingLinkPayload>(LibraryRecordingLinkQueue.JobType,
            $"promotion-refresh:{refreshId:N}", new(owner) { RecordingIds = [recordingId], BackendLibraryId = "music" }, owner));
        await using (var db = factory.CreateDbContext())
        {
            var expired = await db.Jobs.SingleAsync(item => item.Id == link.JobId);
            expired.State = DurableJobState.Failed;
            expired.LastErrorMessage = "The library did not confirm the added song in time.";
            await db.SaveChangesAsync();
        }
        Assert.Contains(Assert.Single((await batch.GetAsync(Context, run.Id)).Tracks).Steps, step => step.Name == "Handover" && step.Outcome == "Failed");

        var resumed = await batch.ResumeAsync(Context, run.Id);

        Assert.Equal("Placed", resumed.Outcome);
        Assert.Equal(run.JobId, resumed.JobId);
        await using var verify = factory.CreateDbContext();
        Assert.Single(await verify.Jobs.Where(item => item.Type == LibraryPromotionService.JobType).ToArrayAsync());
        var again = await verify.Jobs.SingleAsync(item => item.Type == "library.refresh" && item.Id != refreshId);
        var payload = JsonSerializer.Deserialize<BackendLibraryRefreshJobPayload>(again.PayloadJson)!;
        Assert.Equal(new[] { recordingId }, payload.RecordingIds);
        Assert.Equal("Song.wav", payload.Placed![recordingId]);
        var track = Assert.Single((await batch.GetAsync(Context, run.Id)).Tracks);
        Assert.Equal(again.Id, track.RefreshJobId);
        Assert.Contains(track.Steps, step => step.Name == "Handover" && step.Outcome == "Pending");
    }

    [Fact]
    public async Task Resume_RefusesAnAdditionThatIsStillGoingWithItsOwnConflict()
    {
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var batch = BatchService(catalog.Object, Mock.Of<IPromotionAcquisition>());
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });

        var result = Assert.IsType<ObjectResult>(await FailureController(promotions: batch).Resume(run.Id, default));

        Assert.Equal(409, result.StatusCode);
        Assert.Equal("promotion-not-resumable", JsonSerializer.SerializeToElement(result.Value).GetProperty("reason").GetString());
        await using var db = factory.CreateDbContext();
        Assert.Single(await db.Jobs.Where(item => item.Type == LibraryPromotionService.JobType).ToArrayAsync());
    }

    [Fact]
    public async Task Album_ASongAnEarlierAdditionSavedIsHandedOverInsteadOfWrittenAgain()
    {
        await SaveBatchProfileAsync();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album", Track = 1 } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var first = await batch.StartAsync(Context, Request("first") with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var placed = Assert.Single((await batch.GetAsync(Context, first.Id)).Tracks).DestinationPath!;

        // The media server has not listed the song yet; only the file the first addition wrote shows it is there.
        var request = Request("second") with { Unit = "song", ArtifactId = Guid.Empty };
        Assert.Equal(1, (await batch.PreviewAsync(Context, request)).AlreadyInLibrary);
        var second = await batch.StartAsync(Context, request);
        var skipped = Assert.Single(second.Tracks);
        Assert.Equal("Skipped", skipped.Outcome);
        Assert.Contains(skipped.Steps, step => step.Name == "Dedupe");
        await ExecuteBatchAsync(batch);

        Assert.Equal("Placed", (await batch.GetAsync(Context, second.Id)).Outcome);
        Assert.Equal(new[] { placed }, Directory.EnumerateFiles(Path.Combine(directory, "library", "music"), "*.wav", SearchOption.AllDirectories).ToArray());
        acquisition.Verify(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var db = factory.CreateDbContext();
        Assert.Single(await db.ManagedFiles.ToArrayAsync());
        var refresh = await db.Jobs.SingleAsync(item => item.Type == "library.refresh" && item.IdempotencyKey == $"promotion:{second.Id:N}");
        Assert.Equal("Song.wav", JsonSerializer.Deserialize<BackendLibraryRefreshJobPayload>(refresh.PayloadJson)!.Placed![recordingId]);
    }

    private Task SaveYearFolderProfileAsync() => new PromotionProfiles(factory).SaveMineAsync(Context, new()
    {
        NamingConfirmed = true,
        NamingScript = @"%album% \(%year%\)/%title%.%_extension%",
        FakeLosslessCheck = false,
        ReplayGain = false,
        CoverMode = "none",
        LyricsMode = "off",
        DefaultUnit = "album"
    });

    // Two songs of one album that carry different years, as a deluxe edition's added song can.
    private IReadOnlyList<Song> YearFolderSongs(Guid second) =>
    [
        new Song { CanonicalRecordingId = recordingId, Title = "First", Artist = "Artist", Album = "Album", Year = 2020, Track = 1 },
        new Song { CanonicalRecordingId = second, Title = "Second", Artist = "Artist", Album = "Album", Year = 2019, Track = 2 }
    ];

    private async Task<Guid> SeedYearFolderAsync(string folder)
    {
        await using var db = factory.CreateDbContext();
        var row = new LibraryTrackRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            BackendLibraryId = "music",
            Protocol = "jellyfin",
            BackendInstanceId = "backend",
            BackendItemId = Guid.CreateVersion7().ToString("N"),
            FilePath = Path.Combine(directory, "library", "music", folder, "Earlier.flac"),
            Title = "Earlier",
            Artist = "Artist",
            Album = "Album",
            AlbumArtist = "Artist",
            IndexedAt = DateTimeOffset.UtcNow,
            SourceModifiedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.LibraryTracks.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }
}
