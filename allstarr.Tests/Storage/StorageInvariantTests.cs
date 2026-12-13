using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Intelligence;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Core.Storage;
using allstarr.Core.Storage.Invariants;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed class StorageInvariantTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConsistentDatabasePassesEveryInvariant()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await Baseline.CreateAsync(database);

        var results = await RunAsync(database);

        Assert.Equal(StorageInvariants.All.Select(item => item.Id), results.Select(item => item.Id));
        Assert.All(results, result =>
        {
            Assert.True(result.Passed, $"{result.Id}: {result.Count} {string.Join(", ", result.Examples)} {result.Error}");
            Assert.Null(result.Skipped);
        });
    }

    [Fact]
    public void EveryInvariantHasABrokenStateItMustFind()
    {
        Assert.Equal(StorageInvariants.All.Select(item => item.Id).Order(StringComparer.Ordinal),
            BrokenStates.Select(item => item.Invariant).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(StorageInvariants.All.Count, StorageInvariants.All.Select(item => item.Id).Distinct().Count());
    }

    public static TheoryData<string, string> BrokenStateNames()
    {
        var data = new TheoryData<string, string>();
        foreach (var state in BrokenStates) data.Add(state.Invariant, state.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(BrokenStateNames))]
    public async Task InvariantFindsItsBrokenStateAndNoOtherInvariantDoes(string invariant, string name)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var baseline = await Baseline.CreateAsync(database);
        await using (var db = new AllstarrDbContext(database.Options))
        {
            BrokenStates.Single(item => item.Invariant == invariant && item.Name == name).Apply(db, baseline);
            await db.SaveChangesAsync();
        }

        var results = await RunAsync(database);

        var broken = Assert.Single(results, item => item.Id == invariant);
        Assert.Null(broken.Error);
        Assert.True(broken.Count > 0, $"{invariant} missed: {name}");
        Assert.NotEmpty(broken.Examples);
        Assert.All(results.Where(item => item.Id != invariant), other =>
            Assert.True(other.Passed, $"{other.Id} also fired for {name}: {other.Count} {other.Error}"));
    }

    [Fact]
    public async Task ServiceIdCheckSaysItWasSkippedWithoutARegistry()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await Baseline.CreateAsync(database);
        await using var db = new AllstarrDbContext(database.Options);

        var results = await StorageInvariants.RunAsync(new(db, Now), default);

        var skipped = Assert.Single(results, item => item.Skipped != null);
        Assert.Equal("providers.unregistered-id", skipped.Id);
        Assert.True(skipped.Passed);
    }

    [Fact]
    public async Task CheckThatCannotRunReportsItsErrorWhileTheOthersStillRun()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await Baseline.CreateAsync(database);
        await using (var db = new AllstarrDbContext(database.Options))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE download_pacing_slots");

        var results = await RunAsync(database);

        var failed = results.Where(item => item.Error != null).Select(item => item.Id).ToArray();
        Assert.Contains("download-pacing.slot-without-live-job", failed);
        Assert.All(failed, id => Assert.Contains(id, new[]
        {
            "download-pacing.slot-without-live-job", "providers.unregistered-id", "providers.download-account-mismatch"
        }));
        Assert.All(results.Where(item => !failed.Contains(item.Id)), item => Assert.True(item.Passed, item.Id));
    }

    [Fact]
    public async Task LatestActivityIsTheNewestJobChange()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var db = new AllstarrDbContext(database.Options);
        Assert.Null(await StorageInvariants.LatestActivityAsync(db, default));

        await Baseline.CreateAsync(database);

        Assert.Equal(Now - TimeSpan.FromMinutes(5), await StorageInvariants.LatestActivityAsync(db, default));
    }

    private static async Task<IReadOnlyList<StorageInvariantResult>> RunAsync(SqliteTestDatabase database)
    {
        // A registry with only Apple Music, which also answers to its catalog name, as the running app registers it.
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.SetupGet(item => item.ProviderId).Returns("apple-musickit");
        metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        var registry = new ProviderRegistry([new ProviderRegistration(
            AppleMusicKitPlaylistCapabilityAdapter.Descriptor([AppleMusicKitPlaylistCapabilityAdapter.MetadataDescriptor]),
            [metadata.Object], ["apple-download"])]);
        await using var db = new AllstarrDbContext(database.Options);
        return await StorageInvariants.RunAsync(new(db, Now, id => registry.TryGet(id, out _)), default);
    }

    private sealed record BrokenState(string Invariant, string Name, Action<AllstarrDbContext, Baseline> Apply);

    private static readonly BrokenState[] BrokenStates =
    [
        new("jobs.running-too-long", "attempt started two days ago", (db, _) =>
            db.Add(Job(DurableJobState.Running, started: Now - TimeSpan.FromDays(2)))),
        new("jobs.cancellation-ignored", "cancel asked two hours ago", (db, _) =>
        {
            var job = Job(DurableJobState.Running, started: Now - TimeSpan.FromHours(3));
            job.CancellationRequestedAt = Now - TimeSpan.FromHours(2);
            db.Add(job);
        }),
        new("jobs.completion-mismatch", "failed without a completion time", (db, _) =>
        {
            var job = Job(DurableJobState.Failed);
            job.CompletedAt = null;
            db.Add(job);
        }),
        new("jobs.completion-mismatch", "pending with a completion time", (db, _) =>
        {
            var job = Job(DurableJobState.Pending);
            job.CompletedAt = Now - TimeSpan.FromHours(1);
            db.Add(job);
        }),
        new("download-pacing.slot-without-live-job", "unstarted turn of a cancelled download", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Cancelled));
            db.Add(Slot(baseline, job.Id, "apple-musickit", started: null));
        }),
        new("download-pacing.slot-without-live-job", "turn of a job that is gone", (db, baseline) =>
        {
            db.Add(Slot(baseline, Guid.NewGuid(), "apple-musickit", started: Now - TimeSpan.FromMinutes(1)));
        }),
        new("promotions.run-active-after-job-ended", "running addition whose job failed", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Failed));
            db.Add(Run(baseline, job.Id, "Running", "{}"));
        }),
        new("promotions.song-active-after-run-ended", "queued song in a placed addition", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Succeeded));
            db.Add(Run(baseline, job.Id, "Placed", Album(new PromotionTrack { RecordingId = baseline.Recording, Outcome = "Queued" })));
        }),
        new("promotions.song-active-after-run-ended", "download step still running in a cancelled addition", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Cancelled));
            db.Add(Run(baseline, job.Id, "Cancelled", Album(new PromotionTrack
            {
                RecordingId = baseline.Recording,
                Outcome = "Cancelled",
                Steps = [new("Acquire", "Running", "Downloading.")]
            })));
        }),
        new("promotions.song-job-missing", "song names a download job that is gone", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Succeeded));
            db.Add(Run(baseline, job.Id, "Placed", Album(new PromotionTrack
            {
                RecordingId = baseline.Recording,
                Outcome = "Placed",
                AcquisitionJobId = Guid.NewGuid(),
                Steps = [new("Placement", "Complete", "Placed.")]
            })));
        }),
        new("playlist-sync.run-active-after-job-ended", "running sync whose job succeeded", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Succeeded));
            db.Add(SyncRun(baseline, job.Id, PlaylistSyncState.Running, 3));
        }),
        new("listening-history.import-active-after-job-ended", "running import whose job succeeded", (db, baseline) =>
        {
            var job = Add(db, Job(DurableJobState.Succeeded));
            db.Add(Import(baseline, job.Id, ListeningHistoryImportState.Running));
        }),
        new("listening-history.import-active-after-job-ended", "pending import whose job is gone", (db, baseline) =>
        {
            db.Add(Import(baseline, Guid.NewGuid(), ListeningHistoryImportState.Pending));
        }),
        new("providers.unregistered-id", "song identity named by a retired service", (db, baseline) =>
        {
            db.Add(Identity(baseline.Recording, "retired-service", '7'));
        }),
        new("providers.unregistered-id", "account for a service no longer installed", (db, baseline) =>
        {
            db.Add(new ProviderAccountRecord
            {
                Id = Guid.NewGuid(), OwnerUserId = baseline.User, ProviderId = "retired-service", DisplayName = "Old",
                Enabled = true, CreatedAt = Now, UpdatedAt = Now, Revision = 1
            });
        }),
        new("providers.download-account-mismatch", "pacing turn named by the catalog alias of its account's service", (db, baseline) =>
        {
            db.Add(Slot(baseline, baseline.PendingJob, "apple-download", started: Now - TimeSpan.FromMinutes(1)));
        }),
        new("recordings.merge-chain", "merged into a recording that was merged again", (db, baseline) =>
        {
            db.Add(NewRecording(Guid.NewGuid(), baseline.User, mergedInto: baseline.MergedRecording));
        }),
        new("recordings.reference-to-merged", "song identity left on a merged recording", (db, baseline) =>
        {
            db.Add(Identity(baseline.MergedRecording, "apple-musickit", '8'));
        }),
        new("orphans.loose-reference", "wanted song for an addition that is gone", (db, baseline) =>
        {
            db.Add(Wanted(baseline, Guid.NewGuid(), null));
        }),
        new("orphans.loose-reference", "quarantine entry for a library file that is gone", (db, baseline) =>
        {
            db.Add(new LibraryQuarantineRecord
            {
                Id = Guid.NewGuid(), ManagedFileId = Guid.NewGuid(), OriginalPath = "/music/a.flac",
                QuarantinePath = "/data/quarantine/a.flac", Protocol = "jellyfin", BackendInstanceId = "home",
                BackendItemId = "item-2", KeptBackendItemId = "item-3", Title = "Song", Artist = "Artist",
                QuarantinedAt = Now, Revision = 1
            });
        })
    ];

    /// <summary>A small household whose rows cover every checked table in states that are allowed.</summary>
    private sealed record Baseline(Guid User, Guid Account, Guid Recording, Guid MergedRecording, Guid PendingJob,
        Guid Link, Guid Snapshot)
    {
        public static async Task<Baseline> CreateAsync(SqliteTestDatabase database)
        {
            var user = Guid.NewGuid();
            var account = Guid.NewGuid();
            var recording = Guid.NewGuid();
            var merged = Guid.NewGuid();
            await using var db = new AllstarrDbContext(database.Options);
            db.AddRange(
                new UserRecord
                {
                    Id = user,
                    DisplayName = "Listener",
                    Enabled = true,
                    BackendType = "jellyfin",
                    BackendInstanceId = "home",
                    BackendPrincipalId = "listener-a",
                    CreatedAt = Now,
                    UpdatedAt = Now,
                    LastSeenAt = Now
                },
                new ProviderAccountRecord
                {
                    Id = account,
                    OwnerUserId = user,
                    ProviderId = "apple-musickit",
                    DisplayName = "Listener",
                    Enabled = true,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                    Revision = 1
                },
                NewRecording(recording, user),
                new ExtensionPackageRecord
                {
                    Id = Guid.NewGuid(),
                    ExtensionId = "fixture-extension",
                    DisplayName = "Fixture",
                    Version = "1.0.0",
                    SdkVersion = "1",
                    Sha256 = new string('a', 64),
                    ContentSha256 = new string('b', 64),
                    PackagePath = "/data/extensions/fixture",
                    ManifestJson = "{}",
                    State = ExtensionPackageState.Staged,
                    StagedAt = Now,
                    Revision = 1
                });
            await db.SaveChangesAsync();
            db.Add(NewRecording(merged, user, mergedInto: recording));

            var done = Add(db, Job(DurableJobState.Succeeded));
            var running = Add(db, Job(DurableJobState.Running, started: Now - TimeSpan.FromMinutes(10)));
            var pending = Add(db, Job(DurableJobState.Pending));
            var placedJob = Add(db, Job(DurableJobState.Succeeded));
            var activeJob = Add(db, Job(DurableJobState.RetryScheduled));
            await db.SaveChangesAsync();

            var baseline = new Baseline(user, account, recording, merged, pending.Id, Guid.NewGuid(), Guid.NewGuid());
            // A started turn stays after its download ends: it counts toward the account's daily limit.
            db.Add(Slot(baseline, done.Id, "apple-musickit", started: Now - TimeSpan.FromHours(2)));
            db.Add(Slot(baseline, pending.Id, "apple-musickit", started: null));
            db.Add(Identity(recording, "apple-download", '1'));
            db.Add(Identity(recording, "apple-musickit", '2'));
            db.Add(new RecordingIdentifierRecord
            {
                Id = Guid.NewGuid(),
                RecordingId = recording,
                Kind = RecordingIdentifierKinds.Isrc,
                Value = "USRC17607839",
                Source = "fixture",
                CreatedAt = Now
            });
            db.Add(new RecordingLyricsChoiceRecord
            {
                Id = Guid.NewGuid(),
                CanonicalRecordingId = recording,
                OwnerUserId = user,
                SourceId = "lrclib",
                CreatedAt = Now,
                UpdatedAt = Now,
                Revision = 1
            });
            db.Add(new LibraryTrackRecord
            {
                Id = Guid.NewGuid(),
                OwnerUserId = user,
                CanonicalRecordingId = recording,
                Protocol = "jellyfin",
                BackendInstanceId = "home",
                BackendLibraryId = "music",
                BackendItemId = "item-1",
                FilePath = "/media/Music/Artist/Song.flac",
                Title = "Song",
                Artist = "Artist",
                DurationMilliseconds = 180000,
                ProviderIdsJson = "{}",
                AcceptedDecisionVersion = 1,
                IndexedAt = Now,
                SourceModifiedAt = Now,
                UpdatedAt = Now
            });
            db.Add(ExternalSnapshot(user, "allstarr", '3'));
            db.Add(ExternalSnapshot(user, "fixture-extension", '4'));
            db.Add(Run(baseline, placedJob.Id, "Placed", Album(new PromotionTrack
            {
                RecordingId = recording,
                Outcome = "Placed",
                AcquisitionJobId = done.Id,
                RefreshJobId = done.Id,
                Steps = [new("Acquire", "Complete", "Downloaded."), new("Placement", "Complete", "Placed.")]
            })));
            // An addition still waiting on its downloads may have songs queued and steps running.
            db.Add(Run(baseline, activeJob.Id, "Running", Album(new PromotionTrack
            {
                RecordingId = recording,
                Outcome = "Queued",
                AcquisitionJobId = pending.Id,
                Steps = [new("Acquire", "Running", "Waiting for the download.")]
            })));
            db.Add(new PlaylistLinkRecord
            {
                Id = baseline.Link,
                OwnerUserId = user,
                ProviderAccountId = account,
                SourceProviderId = "apple-musickit",
                SourcePlaylistId = "playlist-1",
                SourcePlaylistIdHash = new string('c', 64),
                TargetProtocol = "jellyfin",
                TargetBackendInstanceId = "home",
                Mode = PlaylistLinkMode.Materialized,
                MaterializationMode = PlaylistMaterializationMode.Reconcile,
                RuleVersion = "rules-v1",
                PolicyVersion = "policy-v1",
                CreatedAt = Now,
                UpdatedAt = Now
            });
            await db.SaveChangesAsync();
            db.Add(new PlaylistSourceSnapshotRecord
            {
                Id = baseline.Snapshot,
                OwnerUserId = user,
                PlaylistLinkId = baseline.Link,
                ProviderAccountId = account,
                SnapshotVersion = 1,
                ProviderRevision = "rev-1",
                Name = "Favorites",
                PayloadSha256 = new string('d', 64),
                CorrelationId = "fixture",
                RetrievedAt = Now
            });
            await db.SaveChangesAsync();
            db.Add(SyncRun(baseline, done.Id, PlaylistSyncState.Succeeded, 1));
            db.Add(SyncRun(baseline, running.Id, PlaylistSyncState.Running, 2));
            db.Add(Import(baseline, done.Id, ListeningHistoryImportState.Completed));
            var placed = await db.Set<PromotionRunRecord>().Where(item => item.JobId == placedJob.Id).Select(item => item.Id).SingleAsync();
            db.Add(Wanted(baseline, placed, baseline.Link));
            await db.SaveChangesAsync();
            return baseline;
        }
    }

    private static T Add<T>(AllstarrDbContext db, T entity) where T : class
    {
        db.Add(entity);
        return entity;
    }

    private static DurableJobRecord Job(DurableJobState state, DateTimeOffset? started = null)
    {
        var id = Guid.NewGuid();
        var finished = state is DurableJobState.Succeeded or DurableJobState.Failed or DurableJobState.Cancelled;
        return new DurableJobRecord
        {
            Id = id,
            ScopeKey = "household",
            Type = "fixture.invariants",
            IdempotencyKey = id.ToString("N"),
            RequestFingerprint = id.ToString("N"),
            CorrelationId = id.ToString("N"),
            State = state,
            MaxAttempts = 3,
            AvailableAt = Now - TimeSpan.FromHours(4),
            StartedAt = started,
            LastAttemptStartedAt = started,
            CompletedAt = finished ? Now - TimeSpan.FromMinutes(30) : null,
            CreatedAt = Now - TimeSpan.FromHours(4),
            UpdatedAt = Now - TimeSpan.FromMinutes(5)
        };
    }

    private static DownloadPacingSlotRecord Slot(Baseline baseline, Guid job, string provider, DateTimeOffset? started) => new()
    {
        Id = Guid.NewGuid(),
        PacingKey = $"{provider}:{baseline.Account:N}",
        ProviderId = provider,
        ProviderAccountId = baseline.Account,
        DurableJobId = job,
        SlotAt = started ?? Now + TimeSpan.FromMinutes(1),
        StartedAt = started
    };

    private static CanonicalRecordingRecord NewRecording(Guid id, Guid user, Guid? mergedInto = null) => new()
    {
        Id = id,
        CreatedByUserId = user,
        Title = "Song",
        MergedIntoId = mergedInto,
        CreatedAt = Now,
        UpdatedAt = Now,
        Revision = 1
    };

    private static ProviderTrackIdentityRecord Identity(Guid recording, string provider, char hash) => new()
    {
        Id = Guid.NewGuid(),
        CanonicalRecordingId = recording,
        ProviderId = provider,
        ResourceKind = ProviderResourceKind.Track,
        Scope = ProviderIdentityScope.Catalog,
        ExternalId = $"track-{hash}",
        ExternalIdHash = new string(hash, 64),
        Verification = ProviderIdentityVerification.Verified,
        VerificationMethod = "fixture",
        DecisionVersion = 1,
        VerifiedAt = Now,
        CreatedAt = Now,
        UpdatedAt = Now
    };

    private static ExternalMetadataSnapshotRecord ExternalSnapshot(Guid user, string provider, char hash) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = user,
        BackendInstanceId = "home",
        BackendPrincipalId = "listener-a",
        Protocol = "jellyfin",
        ProviderId = provider,
        ResourceKind = "track",
        ExternalIdHash = new string(hash, 64),
        SnapshotVersion = 1,
        ProviderRevision = "rev-1",
        PayloadJson = "{\"title\":\"Song\"}",
        PayloadSha256 = new string(hash, 64),
        CorrelationId = "fixture",
        RetrievedAt = Now
    };

    private static string Album(params PromotionTrack[] tracks) =>
        JsonSerializer.Serialize(new PromotionAlbumPlan(null!, [.. tracks]));

    private static PromotionRunRecord Run(Baseline baseline, Guid job, string outcome, string plan) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = baseline.User,
        JobId = job,
        RequestKey = job.ToString("N"),
        RequestJson = "{}",
        RootPath = "/music",
        PlanJson = plan,
        SourceSha256 = new string('e', 64),
        SourceLength = 1,
        Outcome = outcome,
        Reason = "Fixture.",
        CreatedAt = Now,
        Revision = 1
    };

    private static PlaylistSyncRunRecord SyncRun(Baseline baseline, Guid job, PlaylistSyncState state, int generation) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = baseline.User,
        PlaylistLinkId = baseline.Link,
        PlaylistSourceSnapshotId = baseline.Snapshot,
        JobId = job,
        Generation = generation,
        IdempotencyKey = $"link:rev-1:rules-v1:{generation}",
        RuleVersion = "rules-v1",
        MaterializationMode = PlaylistMaterializationMode.Reconcile,
        State = state,
        StartedAt = Now - TimeSpan.FromHours(1),
        CompletedAt = state is PlaylistSyncState.Pending or PlaylistSyncState.Running ? null : Now - TimeSpan.FromMinutes(30)
    };

    private static ListeningHistoryImportRecord Import(Baseline baseline, Guid job, ListeningHistoryImportState state) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = baseline.User,
        Protocol = "jellyfin",
        BackendInstanceId = "home",
        DisplayFileName = "history.json",
        Format = "json",
        ContentSha256 = new string('f', 64),
        SizeBytes = 10,
        PreviewRevision = "1",
        State = state,
        JobId = job,
        CreatedAt = Now - TimeSpan.FromHours(1),
        UpdatedAt = Now - TimeSpan.FromMinutes(30),
        ExpiresAt = Now + TimeSpan.FromDays(1),
        CompletedAt = state == ListeningHistoryImportState.Completed ? Now - TimeSpan.FromMinutes(30) : null,
        Revision = 1
    };

    private static WantedSongRecord Wanted(Baseline baseline, Guid? run, Guid? link) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = baseline.User,
        Kind = "addition",
        SubjectKey = $"addition:{Guid.NewGuid():N}",
        PromotionRunId = run,
        PlaylistLinkId = link,
        Title = "Song",
        Artist = "Artist",
        Reason = "Waiting for a source.",
        FirstSeenAt = Now,
        NextTryAt = Now + TimeSpan.FromHours(1),
        Revision = 1
    };
}
