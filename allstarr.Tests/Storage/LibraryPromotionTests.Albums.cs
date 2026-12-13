using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests
{
    [Fact]
    public void PromotionNaming_CollisionSuffixRetainsTheSegmentLimit()
    {
        var rendered = PromotionNaming.Render("%title%.%_extension%", new Dictionary<string, string?> { ["title"] = new string('é', 200), ["_extension"] = "flac" });
        var collision = PromotionNaming.AddCollisionSuffix(rendered.RelativePath!, 2);
        Assert.EndsWith(" (2).flac", collision);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(collision), 1, 180);
    }

    [Fact]
    public async Task Promotion_ExistingSingleSongReviewRemainsAvailable()
    {
        await using (var db = factory.CreateDbContext())
        {
            (await db.Set<ProviderDownloadArtifactEntity>().SingleAsync()).QualityCheckJson =
                System.Text.Json.JsonSerializer.Serialize(new allstarr.Core.Playback.AudioQualityCheck(96000, 24, 18000, "upsampled", .8));
            await db.SaveChangesAsync();
        }
        var run = await service.StartAsync(Context, Request());
        await ExecuteAsync();
        Assert.Equal("Needs review", (await service.GetAsync(Context, run.Id)).Outcome);
        var current = BatchService(Mock.Of<IPromotionCatalog>(), Mock.Of<IPromotionAcquisition>());
        var approved = await current.ApproveAsync(Context, run.Id, "Reviewed this file");
        Assert.Equal("Queued", approved.Outcome);
        Assert.Equal("Reviewed this file", approved.ApprovalReason);
    }

    [Fact]
    public async Task Album_DefaultUsesProfileAndKeepsPerTrackProgress()
    {
        var sources = new Mock<IPromotionAcquisition>();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Codec = "flac", BitDepth = 16, SampleRate = 44100 } });
        var batch = BatchService(catalog.Object, sources.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        var read = await batch.GetAsync(Context, run.Id);
        Assert.Single(read.Tracks);
        Assert.Equal(recordingId, read.Tracks[0].RecordingId);
        Assert.Equal("Queued", read.Tracks[0].Outcome);
        Assert.Equal(run.Id, (await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty })).Id);
    }

    [Fact]
    public async Task Song_ExplicitUnitOverridesAlbumDefault()
    {
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var batch = BatchService(catalog.Object, Mock.Of<IPromotionAcquisition>());
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty, Unit = "song" });
        Assert.Single((await batch.GetAsync(Context, run.Id)).Tracks);
        catalog.VerifyAll();
        await Assert.ThrowsAsync<ArgumentException>(() => batch.StartAsync(Context, Request("invalid") with { Unit = "playlist" }));
    }

    [Fact]
    public async Task Review_RejectsUnknownActionAndMissingReason()
    {
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var batch = BatchService(catalog.Object, Mock.Of<IPromotionAcquisition>());
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty, Unit = "song" });
        await Assert.ThrowsAsync<ArgumentException>(() => batch.ReviewAsync(Context, run.Id, recordingId, "add-anyway", ""));
        await Assert.ThrowsAsync<ArgumentException>(() => batch.ReviewAsync(Context, run.Id, recordingId, "unknown", null));
    }

    [Fact]
    public async Task Album_ContinuesOtherSongsWhileReviewIsPending()
    {
        await SaveBatchProfileAsync();
        var second = Guid.NewGuid();
        var firstSong = new Song { CanonicalRecordingId = recordingId, Title = "Missing source", Artist = "Artist", Album = "Album", Track = 1 };
        var nextSong = new Song { CanonicalRecordingId = second, Title = "Ready song", Artist = "Artist", Album = "Album", Track = 2 };
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { firstSong, nextSong });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == recordingId),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PromotionAcquisitionResult(null, false, "No source meets the floor."));
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.Is<PromotionTrack>(track => track.RecordingId == second),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var review = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Needs review", review.Outcome);
        Assert.Equal("Needs review", review.Tracks[0].Outcome);
        Assert.Equal("Placed", review.Tracks[1].Outcome);
        Assert.Contains(review.Tracks[1].Steps, step => step.Name == "Lyrics" && step.Outcome == "None fits");
        await using (var db = factory.CreateDbContext()) Assert.Single(await db.ManagedFiles.ToArrayAsync());
        await Assert.ThrowsAsync<PromotionException>(() => batch.ReviewAsync(Context, run.Id, recordingId, "add-anyway", "Accept source"));
        await batch.ReviewAsync(Context, run.Id, recordingId, "skip", null);
        await ExecuteBatchAsync(batch);
        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        Assert.Equal("Skipped", placed.Tracks[0].Outcome);
        Assert.Equal("Placed", placed.Tracks[1].Outcome);
        Assert.True(File.Exists(placed.Tracks[1].DestinationPath));
        Assert.True(File.Exists(source.SourcePath));
        await using var verify = factory.CreateDbContext();
        var refresh = await verify.Jobs.SingleAsync(item => item.Type == "library.refresh");
        var payload = System.Text.Json.JsonSerializer.Deserialize<BackendLibraryRefreshJobPayload>(refresh.PayloadJson)!;
        Assert.Equal(new[] { second }, payload.RecordingIds);
    }

    [Fact]
    public async Task Album_ReachesTheLibraryOnlyOnceEverySongIsReady()
    {
        await SaveBatchProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new Song { CanonicalRecordingId = recordingId, Title = "Slow", Artist = "Artist", Album = "Album", Track = 1 },
                new Song { CanonicalRecordingId = second, Title = "Quick", Artist = "Artist", Album = "Album", Track = 2 }
            });
        var source = await WaveSourceAsync();
        var slowTries = 0;
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) => Task.FromResult(
                track.RecordingId == recordingId && ++slowTries == 1
                    ? new PromotionAcquisitionResult(null, true, "Waiting for download.")
                    : new PromotionAcquisitionResult(source, false, "Verified source.")));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });

        await ExecuteBatchAsync(batch);

        var waiting = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Running", waiting.Outcome);
        Assert.Equal("1 of 2 songs are ready; they go into the library together once the rest are.", waiting.Reason);
        Assert.Equal("Ready", Assert.Single(waiting.Tracks, track => track.RecordingId == second).Outcome);
        Assert.Null(Assert.Single(waiting.Tracks, track => track.RecordingId == second).DestinationPath);
        var library = Path.Combine(directory, "library", "music");
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(library), path => Path.GetFileName(path) != ".allstarr-staging");
        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(await db.ManagedFiles.ToArrayAsync());
            Assert.Empty(await db.Jobs.Where(item => item.Type == "library.refresh").ToArrayAsync());
            (await db.Jobs.SingleAsync(item => item.Id == run.JobId)).AvailableAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        await ExecuteBatchAsync(batch);

        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        Assert.All(placed.Tracks, track => Assert.True(File.Exists(track.DestinationPath)));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(library, ".allstarr-staging"), "*.partial"));
        await using var verify = factory.CreateDbContext();
        Assert.Equal(2, await verify.ManagedFiles.CountAsync());
        var refresh = await verify.Jobs.SingleAsync(item => item.Type == "library.refresh");
        Assert.Equal(2, System.Text.Json.JsonSerializer.Deserialize<BackendLibraryRefreshJobPayload>(refresh.PayloadJson)!.RecordingIds!.Length);
    }

    [Fact]
    public void Album_HeldSongsAreNamedInTheReason()
    {
        var held = Enumerable.Range(1, 7).Select(index => new PromotionTrack { Song = new Song { Title = $"Song {index}" } });

        Assert.Equal("Not added yet: \"Song 1\", \"Song 2\", \"Song 3\", \"Song 4\", \"Song 5\" and 2 more.",
            LibraryPromotionService.MissingSongs(held));
    }

    [Fact]
    public async Task Album_ChecksTheReadyBatchBeforePlacingAnyTrack()
    {
        await SaveBatchProfileAsync();
        var second = Guid.NewGuid();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new Song { CanonicalRecordingId = recordingId, Title = "First", Artist = "Artist", Album = "Album", Track = 1 },
                new Song { CanonicalRecordingId = second, Title = "Second", Artist = "Artist", Album = "Album", Track = 2 }
            });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        var reads = 0;
        var capacity = source.Length * 3 / 2;
        var constrained = new PromotionRoots(settings.Object, factory, new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Promotion:AllowedBase"] = Path.Combine(directory, "library"),
                ["Promotion:MinimumFreeBytes"] = "0"
            }).Build(), _ => ++reads < 3 ? capacity : 0);

        await ExecuteBatchAsync(BatchService(catalog.Object, acquisition.Object, promotionRoots: constrained));

        var failed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Failed", failed.Outcome);
        Assert.All(failed.Tracks, track => Assert.Null(track.ManagedFileId));
        Assert.Equal(1, reads);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.ManagedFiles.ToArrayAsync());
    }

    [Fact]
    public async Task Album_AlreadyPlacedQueuesRefreshWithoutCheckingSpaceAgain()
    {
        await SaveBatchProfileAsync();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album" } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(),
            It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty, Unit = "song" });
        await ExecuteBatchAsync(batch);
        await using (var db = factory.CreateDbContext())
        {
            var stored = await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == run.Id);
            var album = System.Text.Json.JsonSerializer.Deserialize<PromotionAlbumPlan>(stored.PlanJson)!;
            album.RefreshJobId = null;
            foreach (var track in album.Tracks) track.RefreshJobId = null;
            var queued = await queue.EnqueueAsync(new DurableJobEnqueueRequest<Guid>(
                LibraryPromotionService.JobType, $"promotion:{run.Id:N}:resume", run.Id, owner));
            stored.JobId = queued.JobId;
            stored.Outcome = "Running";
            stored.PlanJson = System.Text.Json.JsonSerializer.Serialize(album);
            stored.Revision++;
            await db.SaveChangesAsync();
        }
        var reads = 0;
        var constrained = new PromotionRoots(settings.Object, factory, new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Promotion:AllowedBase"] = Path.Combine(directory, "library"),
                ["Promotion:MinimumFreeBytes"] = "1"
            }).Build(), _ => { reads++; return 0; });

        await ExecuteBatchAsync(BatchService(catalog.Object, acquisition.Object, promotionRoots: constrained));

        Assert.Equal("Placed", (await batch.GetAsync(Context, run.Id)).Outcome);
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData(false)]
    // A copy the media server no longer has is not in the library, so the song can be added again.
    [InlineData(true)]
    public async Task Album_DedupeSkipsSameIsrcBeforeAcquisition(bool deleted)
    {
        await using (var db = factory.CreateDbContext())
        {
            db.LibraryTracks.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                BackendInstanceId = "backend",
                BackendLibraryId = "music",
                BackendItemId = "existing",
                Protocol = "jellyfin",
                Title = "Existing",
                Isrc = "USRC17607839"
            });
            await db.SaveChangesAsync();
        }
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Isrc = "us-rc1-76-07839" } });
        var acquisition = new Mock<IPromotionAcquisition>(MockBehavior.Strict);
        var scanner = new Mock<IBackendLibraryCatalogScanner>();
        scanner.SetupGet(item => item.Protocol).Returns(ProtocolKind.Jellyfin);
        scanner.Setup(item => item.GoneAsync(It.IsAny<ProtocolExecutionContext>(), "music",
                It.Is<IReadOnlyCollection<string>>(ids => ids.Single() == "existing"), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlySet<string>)new HashSet<string>(deleted ? ["existing"] : []));
        var batch = BatchService(catalog.Object, acquisition.Object, catalogScanners: new([scanner.Object]));
        var run = await batch.StartAsync(Context, Request() with { ArtifactId = Guid.Empty });
        if (deleted)
        {
            Assert.NotEqual("Skipped", run.Tracks[0].Outcome);
            Assert.Empty(run.Tracks[0].Steps);
            return;
        }
        Assert.Equal("Skipped", run.Tracks[0].Outcome);
        await ExecuteBatchAsync(batch);
        Assert.Equal("Placed", (await batch.GetAsync(Context, run.Id)).Outcome);
        await using var verify = factory.CreateDbContext();
        var refresh = await verify.Jobs.SingleAsync(item => item.Type == "library.refresh");
        Assert.Equal(new[] { recordingId }, System.Text.Json.JsonSerializer.Deserialize<BackendLibraryRefreshJobPayload>(refresh.PayloadJson)!.RecordingIds);
    }

    [Fact]
    public async Task Album_ASongDeletedFromTheLibraryIsAddedAgainUnderItsOwnName()
    {
        await SaveBatchProfileAsync();
        var song = new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album", Track = 1 };
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { song });
        var acquisition = new Mock<IPromotionAcquisition>();
        var source = await WaveSourceAsync();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var first = await batch.StartAsync(Context, Request("first") with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var placed = Assert.Single((await batch.GetAsync(Context, first.Id)).Tracks).DestinationPath!;

        // Someone deletes the file in the media server; Allstarr's record of it still holds the name.
        File.Delete(placed);
        var second = await batch.StartAsync(Context, Request("second") with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);

        Assert.Equal(placed, Assert.Single((await batch.GetAsync(Context, second.Id)).Tracks).DestinationPath);
        Assert.True(File.Exists(placed));
        await using var db = factory.CreateDbContext();
        var records = await db.ManagedFiles.AsNoTracking().OrderBy(item => item.CreatedAt).ToArrayAsync();
        Assert.Equal(2, records.Length);
        Assert.NotNull(records[0].RemovedAt);
        Assert.Equal(0, records[0].ReferenceCount);
        Assert.StartsWith(placed + "#deleted-", records[0].CanonicalPath);
        Assert.Null(records[1].RemovedAt);
        Assert.Equal(placed, records[1].CanonicalPath);
    }

    [Fact]
    public async Task Album_PlacementPreservesUnownedCollision()
    {
        await SaveBatchProfileAsync();
        var song = new Song { CanonicalRecordingId = recordingId, Title = "Song", Artist = "Artist", Album = "Album", Track = 1 };
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { song });
        var acquisition = new Mock<IPromotionAcquisition>();
        var source = await WaveSourceAsync();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var target = Path.Combine(directory, "library", "music", "Song.wav");
        await File.WriteAllTextAsync(target, "unowned");
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        Assert.EndsWith("Song (2).wav", placed.Tracks[0].DestinationPath);
        Assert.Equal("unowned", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task PromotionRefresh_QueuesFocusedLibraryLinkAfterAcceptedRefresh()
    {
        var backend = new Mock<IBackendLibraryRefresher>();
        backend.SetupGet(item => item.Protocol).Returns(ProtocolKind.Jellyfin);
        backend.Setup(item => item.RefreshAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<BackendLibraryRefreshRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryRefreshResult(true));
        var queued = await queue.EnqueueAsync(new DurableJobEnqueueRequest<BackendLibraryRefreshJobPayload>("library.refresh", "refresh-test",
            new("music", "backend", "principal") { RecordingIds = [recordingId], RemoveKeptCopy = true }, owner));
        var claim = await queue.ClaimNextAsync("promotion-test", ["library.refresh"]);
        Assert.Equal(queued.JobId, claim!.JobId);
        var handler = new BackendLibraryRefreshJobHandler(factory, new([backend.Object]), new SystemPlatformClock(), new TestBackendLibraryAccess(factory, "music"), queue);
        var result = await handler.ExecuteAsync(new(claim, services), default);
        await queue.CompleteAsync(claim, result);
        await using var db = factory.CreateDbContext();
        var link = await db.Jobs.SingleAsync(item => item.Type == LibraryRecordingLinkQueue.JobType);
        var payload = System.Text.Json.JsonSerializer.Deserialize<LibraryRecordingLinkPayload>(link.PayloadJson)!;
        Assert.Equal(new[] { recordingId }, payload.RecordingIds);
        Assert.True(payload.RemoveKeptCopy);
        Assert.Equal("music", payload.BackendLibraryId);
    }

    [Fact]
    public async Task PromotionLibraryLink_WaitsForIndexConfirmationDespiteEarlierBackfill()
    {
        await using (var db = factory.CreateDbContext())
        {
            db.AuditEvents.Add(new() { Id = Guid.NewGuid(), ActorUserId = owner, Action = "library-recording-link.complete", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<allstarr.Core.Capabilities.ProviderActorContext>(), recordingId.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CanonicalRecordingIdentity(recordingId, owner, null, null, 1));
        identities.Setup(item => item.LinkLibraryRecordingsAsync(It.IsAny<allstarr.Core.Capabilities.ProviderActorContext>(), It.IsAny<string>(), recordingId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibraryRecordingLinkResult(1, 0, 0));
        await queue.EnqueueAsync(new DurableJobEnqueueRequest<LibraryRecordingLinkPayload>(LibraryRecordingLinkQueue.JobType, "promotion-link-test",
            new(owner) { RecordingIds = [recordingId], BackendLibraryId = "music", RemoveKeptCopy = true }, owner));
        var claim = await queue.ClaimNextAsync("promotion-test", [LibraryRecordingLinkQueue.JobType]);
        var handler = new LibraryRecordingLinkJobHandler(identities.Object, factory, new SystemPlatformClock());
        var completion = await handler.ExecuteAsync(new(claim!, services), default);
        await queue.CompleteAsync(claim!, completion);
        await using var verify = factory.CreateDbContext();
        Assert.Equal(DurableJobState.RetryScheduled, (await verify.Jobs.SingleAsync(item => item.Id == claim!.JobId)).State);
        identities.Verify(item => item.LinkLibraryRecordingsAsync(It.IsAny<allstarr.Core.Capabilities.ProviderActorContext>(), It.IsAny<string>(), recordingId, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Album_RestartRecoversAnInterruptedMetadataSwap()
    {
        await SaveBatchProfileAsync();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var writer = new InterruptingWriter(new TagLibManagedMetadataWriter(mutator, new PhysicalManagedFileOperations()), mutator);
        var batch = BatchService(catalog.Object, acquisition.Object, writer);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        mutator.Interrupt = true;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ExecuteBatchAsync(batch));
        await queue.RecoverInterruptedAsync();
        await ExecuteBatchAsync(batch);
        Assert.Equal("Placed", (await batch.GetAsync(Context, run.Id)).Outcome);
        Assert.Equal(2, mutator.Writes);
        acquisition.Verify(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PromotionCeiling_ConvertsHigherResolutionBeforePlacement()
    {
        await new PromotionProfiles(factory).SaveMineAsync(Context, new()
        {
            NamingConfirmed = true,
            DefaultUnit = "album",
            NamingScript = "%title%.%_extension%",
            FakeLosslessCheck = false,
            ReplayGain = false,
            CoverMode = "none",
            LyricsMode = "off",
            HiResCeiling = new(16, 48000)
        });
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var source = await WaveSourceAsync(192000, 24);
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        var track = Assert.Single(placed.Tracks);
        Assert.Equal(16, track.Song.BitDepth);
        Assert.Equal(48000, track.Song.SampleRate);
        using var file = TagLib.File.Create(track.DestinationPath!);
        Assert.Equal(16, file.Properties.BitsPerSample);
        Assert.Equal(48000, file.Properties.AudioSampleRate);
        // The header gives the song's length (one second of audio), as the media server and tag readers need.
        Assert.InRange(file.Properties.Duration.TotalSeconds, 0.95, 1.05);
        Assert.InRange(FlacTotalSamples(track.DestinationPath!), 47000, 49000);
    }

    [Theory]
    [InlineData(200.0, 200.4, true)]
    [InlineData(200.0, 0.0, false)]
    [InlineData(200.0, 150.0, false)]
    [InlineData(600.0, 609.0, true)]
    [InlineData(0.0, 180.0, true)]
    [InlineData(0.0, 0.0, false)]
    public void PromotionCeiling_RefusesAConvertedFileWithoutItsSourcesLength(double source, double converted, bool fits) =>
        Assert.Equal(fits, LibraryPromotionService.ConvertedLengthFits(TimeSpan.FromSeconds(source), TimeSpan.FromSeconds(converted)));

    // The total samples a FLAC file's STREAMINFO block states; zero when the encoder never went back to fill it in.
    private static long FlacTotalSamples(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 4;
        while (offset + 4 <= bytes.Length)
        {
            var type = bytes[offset] & 0x7F;
            var length = bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3];
            if (type == 0)
            {
                var info = bytes.AsSpan(offset + 4, length);
                return (long)(info[13] & 0x0F) << 32 | (long)info[14] << 24 | (long)info[15] << 16 | (long)info[16] << 8 | info[17];
            }
            if ((bytes[offset] & 0x80) != 0) break;
            offset += 4 + length;
        }
        throw new InvalidDataException("The file has no STREAMINFO block.");
    }

    [Fact]
    public async Task PromotionLyrics_EmbeddedModeWritesLinesWhereEverythingReadsThemAndWordsInATagOfTheirOwn()
    {
        await new PromotionProfiles(factory).SaveMineAsync(Context, new()
        {
            NamingConfirmed = true,
            DefaultUnit = "album",
            NamingScript = "%title%.%_extension%",
            FakeLosslessCheck = false,
            ReplayGain = false,
            CoverMode = "none",
            LyricsMode = "embedded"
        });
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Duration = 200, ExternalProvider = "deezer", ExternalId = "1" } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var lyrics = new Mock<IProtocolLyricsResolver>();
        lyrics.Setup(item => item.FindAllAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<ProtocolLyricsSources>()))
            .ReturnsAsync(new[]
            {
                new ProtocolLyricsCandidate("source", new allstarr.Models.Lyrics.LyricsInfo
                {
                    SyncedLyrics = "structured timing",
                    TimedLines =
                    [
                        new("I'm a working bitch", TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500),
                            [new("I'm ", TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)), new("a ", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(100)),
                             new("work", TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100)), new("ing ", TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(100)),
                             new("bitch", TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(100))]),
                        new("Last line", TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(100),
                            [new("Last ", TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(50)), new("line", TimeSpan.FromMilliseconds(850), TimeSpan.FromMilliseconds(50))])
                    ]
                })
            });
        var batch = BatchService(catalog.Object, acquisition.Object, lyricsResolver: lyrics.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);

        var track = Assert.Single((await batch.GetAsync(Context, run.Id)).Tracks);
        Assert.Equal("Placed", track.Outcome);
        Assert.False(File.Exists(Path.ChangeExtension(track.DestinationPath!, ".lrc")));
        const string lines = "[00:00.10]I'm a working bitch\n[00:00.80]Last line";
        using (var file = TagLib.File.Create(track.DestinationPath!)) Assert.Equal(lines, file.Tag.Lyrics);
        var words = TagLibManagedTagFileMutator.ReadWordLyrics(track.DestinationPath!)!;
        Assert.StartsWith("[00:00.100]<00:00.100>I'm <00:00.200>a <00:00.300>work<00:00.400>ing <00:00.500>bitch", words);

        // A media server hands on only the lines. Allstarr puts the word times back from the file, under whatever path
        // the server knows the folder by, and only while the file still holds those same lines.
        var value = System.Text.Json.JsonSerializer.Serialize(new[] { new PromotionRoot(rootId, "Music", Path.Combine(directory, "library", "music"), "/srv/media/music", "music") });
        var mounted = new Mock<IDurableRuntimeSettings>();
        mounted.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        var reader = new allstarr.Core.Music.LibraryFileLyrics(new PromotionRoots(mounted.Object, factory, new ConfigurationBuilder().Build()));
        var theirs = "/srv/media/music/" + Path.GetFileName(track.DestinationPath!);
        allstarr.Models.Lyrics.LyricsInfo FromServer(string text) => new() { SyncedLyrics = text };

        Assert.Equal(words, (await reader.WithWordTimesAsync(FromServer(lines), theirs, default))!.SyncedLyrics);
        Assert.Equal("[00:00.10]Other words", (await reader.WithWordTimesAsync(FromServer("[00:00.10]Other words"), theirs, default))!.SyncedLyrics);
        Assert.Equal(lines, (await reader.WithWordTimesAsync(FromServer(lines), "/elsewhere/" + Path.GetFileName(track.DestinationPath!), default))!.SyncedLyrics);
        Assert.Equal(lines, (await reader.WithWordTimesAsync(FromServer(lines), "/srv/media/music/../" + Path.GetFileName(track.DestinationPath!), default))!.SyncedLyrics);
    }

    [Fact]
    public async Task PromotionLyrics_SidecarModePlacesOnlyDurationCheckedLyrics()
    {
        await new PromotionProfiles(factory).SaveMineAsync(Context, new()
        {
            NamingConfirmed = true,
            DefaultUnit = "album",
            NamingScript = "%title%.%_extension%",
            FakeLosslessCheck = false,
            ReplayGain = false,
            CoverMode = "none",
            LyricsMode = ".lrc"
        });
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song", Duration = 200, ExternalProvider = "deezer", ExternalId = "1" } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        const string lrc = "[00:00.100]First\n[00:00.800]Last";
        var lyrics = new Mock<IProtocolLyricsResolver>();
        lyrics.Setup(item => item.FindAllAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<ProtocolLyricsSources>()))
            .ReturnsAsync(new[] { new ProtocolLyricsCandidate("source", new allstarr.Models.Lyrics.LyricsInfo { SyncedLyrics = lrc }) });
        var batch = BatchService(catalog.Object, acquisition.Object, lyricsResolver: lyrics.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        var track = Assert.Single(placed.Tracks);
        Assert.Equal(lrc, await File.ReadAllTextAsync(Path.ChangeExtension(track.DestinationPath!, ".lrc")));
        using var file = TagLib.File.Create(track.DestinationPath!);
        Assert.True(string.IsNullOrEmpty(file.Tag.Lyrics));
    }

    [Fact]
    public async Task PromotionRun_ProjectsRefreshAndConfirmedHandoverSteps()
    {
        await SaveBatchProfileAsync();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var source = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        Assert.Contains((await batch.GetAsync(Context, run.Id)).Tracks[0].Steps, step => step.Name == "Refresh" && step.Outcome == "Pending");
        Guid refreshId;
        await using (var db = factory.CreateDbContext())
        {
            var refresh = await db.Jobs.SingleAsync(item => item.Type == "library.refresh");
            refreshId = refresh.Id;
            refresh.State = DurableJobState.Succeeded;
            await db.SaveChangesAsync();
        }
        var linked = await queue.EnqueueAsync(new DurableJobEnqueueRequest<LibraryRecordingLinkPayload>(LibraryRecordingLinkQueue.JobType,
            $"promotion-refresh:{refreshId:N}", new(owner) { RecordingIds = [recordingId], BackendLibraryId = "music" }, owner));
        await using (var db = factory.CreateDbContext())
        {
            (await db.Jobs.SingleAsync(item => item.Id == linked.JobId)).State = DurableJobState.Succeeded;
            await db.SaveChangesAsync();
        }
        Assert.Contains((await batch.GetAsync(Context, run.Id)).Tracks[0].Steps, step => step.Name == "Handover" && step.Outcome == "Complete");
    }

    [Fact]
    public async Task PromotionQuality_ReviewCanTryAnotherSourceWithoutCarryingApproval()
    {
        await new PromotionProfiles(factory).SaveMineAsync(Context, new()
        { NamingConfirmed = true, NamingScript = "%title%.%_extension%", ReplayGain = false, LyricsMode = "off", CoverMode = "none", DefaultUnit = "album" });
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var held = await WaveSourceAsync(44100, 24, padded: true);
        var firstPath = Path.Combine(directory, "first.wav");
        File.Copy(held.SourcePath, firstPath);
        var first = held with { SourcePath = firstPath };
        var second = await WaveSourceAsync();
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) =>
                Task.FromResult(new PromotionAcquisitionResult(track.SourceAttempt == 0 ? first : second with { ProviderId = "qobuz" }, false, "Verified source.")));
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var review = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Needs review", review.Tracks[0].Outcome);
        Assert.Equal("Quality", review.Tracks[0].Step);
        await Assert.ThrowsAsync<ArgumentException>(() => batch.ReviewAsync(Context, run.Id, recordingId, "add-anyway", ""));
        await batch.ReviewAsync(Context, run.Id, recordingId, "try-next-source", null);
        await ExecuteBatchAsync(batch);
        var placed = await batch.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        Assert.Equal("qobuz", placed.Tracks[0].Provider);
        Assert.Null(placed.Tracks[0].ApprovedByUserId);
        Assert.Equal("deezer", Assert.Single(placed.Tracks[0].SourceAttempts).Provider);
    }

    [Fact]
    public async Task PromotionCancel_StopsPendingTrackDownloadsAndRemovesPrivateWork()
    {
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Song { CanonicalRecordingId = recordingId, Title = "Song" } });
        var child = await queue.EnqueueAsync(new DurableJobEnqueueRequest<object>(PromotionAcquisition.JobType, "pending-download", new { }, owner));
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) =>
            {
                track.AcquisitionJobId = child.JobId;
                return Task.FromResult(new PromotionAcquisitionResult(null, true, "Waiting for download."));
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var cancelled = await batch.CancelAsync(Context, run.Id);
        Assert.Equal("Cancelled", cancelled.Outcome);
        var track = Assert.Single(cancelled.Tracks);
        Assert.Equal("Cancelled", track.Outcome);
        // No step is left looking as if it were still under way.
        Assert.Contains(track.Steps, step => step.Name == "Acquire" && step.Outcome == "Cancelled");
        Assert.DoesNotContain(track.Steps, step => step.Outcome is "Running" or "Queued" or "Pending");
        Assert.DoesNotContain(Assert.Single((await batch.GetAsync(Context, run.Id)).Tracks).Steps, step => step.Outcome == "Running");
        Assert.False(Directory.Exists(Path.Combine(directory, "workspaces", "promotions", run.Id.ToString("N"))));
        await using var db = factory.CreateDbContext();
        Assert.Equal(DurableJobState.Cancelled, (await db.Jobs.SingleAsync(item => item.Id == child.JobId)).State);
    }

    private Task SaveBatchProfileAsync() => new PromotionProfiles(factory).SaveMineAsync(Context, new()
    {
        NamingConfirmed = true,
        DefaultUnit = "album",
        NamingScript = "%title%.%_extension%",
        FakeLosslessCheck = false,
        ReplayGain = false,
        CoverMode = "none",
        LyricsMode = "off"
    });

    private async Task<VerifiedProviderDownloadArtifact> WaveSourceAsync(int rate = 44100, int bits = 16, bool padded = false)
    {
        var path = Path.Combine(directory, "source.wav");
        await using (var stream = File.Create(path))
        {
            using var wave = new BinaryWriter(stream);
            var length = rate * bits / 8;
            wave.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); wave.Write(36 + length);
            wave.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); wave.Write(16); wave.Write((short)1);
            wave.Write((short)1); wave.Write(rate); wave.Write(length); wave.Write((short)(bits / 8)); wave.Write((short)bits);
            wave.Write(System.Text.Encoding.ASCII.GetBytes("data")); wave.Write(length);
            for (var index = 0; index < rate; index++)
            {
                var sample = (int)((bits == 24 ? 2000000 : 10000) * Math.Sin(2 * Math.PI * 440 * index / rate));
                // A file that claims 24 bits and holds 16: the finding the quality screen is surest of.
                if (padded) sample &= ~0xFF;
                if (bits == 16) wave.Write((short)sample);
                else { wave.Write((byte)sample); wave.Write((byte)(sample >> 8)); wave.Write((byte)(sample >> 16)); }
            }
        }
        var bytes = await File.ReadAllBytesAsync(path);
        return new(Guid.NewGuid(), Guid.NewGuid(), path, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length,
            owner, Guid.NewGuid(), "deezer", null, ProviderDownloadArtifactState.Verified, null)
        { Codec = bits == 24 ? "pcm_s24le" : "pcm_s16le", BitDepth = bits, SampleRate = rate };
    }

    private async Task ExecuteBatchAsync(LibraryPromotionService batch)
    {
        var claim = await queue.ClaimNextAsync("promotion-test", [LibraryPromotionService.JobType]);
        Assert.NotNull(claim);
        var completion = await batch.ExecuteAsync(new(claim, services), default);
        await queue.CompleteAsync(claim, completion);
    }

    private LibraryPromotionService BatchService(IPromotionCatalog catalog, IPromotionAcquisition acquisition, IManagedMetadataWriter? writer = null,
        IProtocolLyricsResolver? lyricsResolver = null, ITrackIdentityService? identityService = null, PromotionRoots? promotionRoots = null,
        allstarr.Core.ClientEvents.IClientEventPublisher? clientEvents = null, BackendLibraryCatalogScannerResolver? catalogScanners = null,
        TimeProvider? clock = null, IProtocolProviderGateway? gateway = null, allstarr.Core.Notifications.IListenerNotifications? notifications = null)
    {
        var options = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(directory, "workspaces") };
        var resolver = new ProviderDownloadArtifactResolver(new EfProviderDownloadArtifactStore(factory), options);
        var cache = new allstarr.Core.Caching.FileMediaApplicationCache(new allstarr.Core.Caching.FileMediaCacheOptions(Path.Combine(directory, "batch-cache")),
            new SystemPlatformClock(), Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Core.Caching.FileMediaApplicationCache>.Instance);
        return new(factory, queue, promotionRoots ?? roots, resolver, options, services.GetRequiredService<IServiceScopeFactory>(),
            writer ?? new TagLibManagedMetadataWriter(new TagLibManagedTagFileMutator(), new PhysicalManagedFileOperations()), new allstarr.Core.Playback.AudioQualityAnalyzer(cache), new TestBackendLibraryAccess(factory, "music"),
            identities: identityService, promotionCatalog: catalog, promotionAcquisition: acquisition, lyrics: lyricsResolver, events: clientEvents,
            scanners: catalogScanners, time: clock, providers: gateway, notifications: notifications);
    }
}
