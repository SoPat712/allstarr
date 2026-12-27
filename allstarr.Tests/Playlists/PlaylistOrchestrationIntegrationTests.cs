using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit.Abstractions;

namespace allstarr.Tests;

[Collection(nameof(PlaylistTimingCollection))]
public sealed partial class PlaylistOrchestrationIntegrationTests(ITestOutputHelper output) : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private DbFactory _factory = null!;
    private FakeSource _source = null!;
    private FakeTarget _target = null!;
    private PlaylistOrchestrationService _service = null!;
    private TrackMatchCommandService _trackMatches = null!;
    private readonly Guid _user = Guid.CreateVersion7();
    private readonly Guid _account = Guid.CreateVersion7();
    private readonly Guid _link = Guid.CreateVersion7();
    private readonly Guid _credential = Guid.CreateVersion7();
    private Guid _canonical;
    private Guid _trackOne;
    private Guid _trackTwo;
    private readonly List<string> _logs = [];
    private readonly DateTimeOffset _now = new(2026, 7, 12, 5, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        _source = new FakeSource();
        _target = new FakeTarget();
        var clock = new Clock(_now);
        var accountResolver = new ProviderAccountResolver(_factory);
        _trackMatches = new TrackMatchCommandService(
            _factory,
            new TrackMatchDecisionEngine(),
            accountResolver,
            clock, new TestBackendLibraryAccess(_factory, "music"));
        _service = new(_factory, _source, new FakeTargetResolver(_target), new PlaylistMaterializationPlanner(),
            new TrackMatchDecisionEngine(), _trackMatches, clock, new KeyedAsyncLock(), new TestBackendLibraryAccess(_factory, "music"),
            new CollectingLogger<PlaylistOrchestrationService>(_logs));
        await using var db = await _factory.CreateDbContextAsync();
        _canonical = Guid.CreateVersion7();
        _trackOne = Guid.CreateVersion7(); _trackTwo = Guid.CreateVersion7();
        db.Users.Add(new UserRecord
        {
            Id = _user,
            BackendType = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = "principal",
            DisplayName = "Owner",
            Enabled = true,
            CreatedAt = _now,
            UpdatedAt = _now,
            LastSeenAt = _now
        });
        db.ProviderAccounts.Add(new ProviderAccountRecord
        {
            Id = _account,
            OwnerUserId = _user,
            ProviderId = "fixture",
            DisplayName = "Fixture",
            Enabled = true,
            CreatedAt = _now,
            UpdatedAt = _now
        });
        db.CanonicalRecordings.Add(new CanonicalRecordingRecord
        {
            Id = _canonical,
            CreatedByUserId = _user,
            CreatedAt = _now,
            UpdatedAt = _now
        });
        db.ProviderTrackIdentities.AddRange(
            ProviderIdentity("source-1"),
            ProviderIdentity("source-alias"));
        db.LibraryTracks.AddRange(Local(_trackOne, "local-1", "source-1", "One"), Local(_trackTwo, "local-2", "source-2", "Two"));
        db.PlaylistLinks.Add(Link());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task MissingServiceAccessPersistsTheRepairCodeInPlaylistSyncProjection()
    {
        _source.Snapshot = Snapshot("missing-service-access", Entry(0, "one", "source-1", "One"));
        _target.WriteStatus = BackendPlaylistTargetStatus.BackendFailure;
        _target.ErrorCode = "backend_access_missing";
        var result = await _service.RunAsync(Context(), new(_link, 1200));
        Assert.Equal(PlaylistSyncState.Failed, result.State);
        Assert.Equal("backend_access_missing", result.ErrorCode);
        var projection = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"))
            .ReadByLinkIdAsync(_user, _link);
        Assert.NotNull(projection);
        Assert.Equal("backend_access_missing", projection.SyncFailureCode);
        Assert.Equal(PlaylistSyncState.Failed, projection.SyncState);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedWriteRetainsTheExactDestinationAndOnlyConfirmedAddedMemberships(bool existing, bool formerSyncSong)
    {
        var targetId = existing ? "manual-target" : "created-before-metadata-failure";
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var link = await setup.PlaylistLinks.SingleAsync();
            link.TargetPlaylistId = existing ? targetId : null;
            link.MirrorStaleEntries = true;
            link.DestinationMode = existing ? PlaylistDestinationMode.Existing : PlaylistDestinationMode.New;
            await setup.SaveChangesAsync();
        }
        if (formerSyncSong)
        {
            _target.Seed(targetId, []);
            _source.Snapshot = Snapshot("original-owned", Entry(0, "one", "source-1", "One"));
            await _service.RunAsync(Context(), new(_link, 1097));
            _source.Snapshot = Snapshot("original-removed");
            await ConfirmEmptySourceAsync();
            await _service.RunAsync(Context(), new(_link, 1098));
            await using var verify = await _factory.CreateDbContextAsync();
            var removed = await verify.PlaylistTargetMemberships.SingleAsync();
            Assert.False(removed.Active);
            Assert.NotNull(removed.RemovalConfirmedAt);
        }
        if (existing) _target.Seed(targetId, ["local-1", "manual"]);
        _source.Snapshot = Snapshot("partial-membership-write",
            Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        _target.WriteStatus = BackendPlaylistTargetStatus.BackendFailure;
        _target.ErrorCode = "metadata-write-failed";
        _target.RecoveryPlaylistId = targetId;
        _target.FailedWriteMembers = existing ? ["local-1", "local-2", "manual"] : ["local-2", "manual"];
        var failed = await _service.RunAsync(Context(), new(_link, 1101));
        Assert.Equal(PlaylistSyncState.Failed, failed.State);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var link = await verify.PlaylistLinks.SingleAsync();
            Assert.Equal(targetId, link.TargetPlaylistId);
            Assert.Equal(existing ? PlaylistDestinationMode.Existing : PlaylistDestinationMode.New, link.DestinationMode);
            // The song the listener already had is the source's first song, so the sync claims it once it sees it there.
            Assert.Equal((existing ? new[] { _trackOne, _trackTwo } : [_trackTwo]).Order(),
                (await verify.PlaylistTargetMemberships.Where(item => item.Active)
                    .Select(item => item.LibraryTrackId).ToListAsync()).Order());
        }
        _target.WriteStatus = BackendPlaylistTargetStatus.Success;
        await _service.RunAsync(Context(), new(_link, 1101));
        Assert.Equal(targetId, _target.LastWrite!.BackendPlaylistId);
        Assert.Equal(existing ? 0 : 1, _target.CreateCalls);
        _source.Snapshot = Snapshot("remove-only-confirmed-owned");
        await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1102));
        var after = await _target.ReadAsync(new("backend", "principal"), targetId, default);
        Assert.Equal(["manual"], after.Value!.Members.Select(item => item.BackendItemId));
        Assert.Equal(existing ? 0 : 1, _target.CreateCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRecoveryReadRetainsCreatedIdWithoutClaimingUnverifiedMemberships(bool mismatchedId)
    {
        _source.Snapshot = Snapshot("failed-read-recovery", Entry(0, "one", "source-1", "One"));
        _target.WriteStatus = BackendPlaylistTargetStatus.BackendFailure;
        _target.ReadStatus = mismatchedId ? BackendPlaylistTargetStatus.Success : BackendPlaylistTargetStatus.BackendFailure;
        _target.ReadReturnedPlaylistId = mismatchedId ? "unrelated-target" : null;
        _target.RecoveryPlaylistId = "created-with-unverified-members";
        _target.FailedWriteMembers = ["local-1"];
        var failed = await _service.RunAsync(Context(), new(_link, 1103));
        Assert.Equal(PlaylistSyncState.Failed, failed.State);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(_target.RecoveryPlaylistId, (await verify.PlaylistLinks.SingleAsync()).TargetPlaylistId);
            Assert.Empty(await verify.PlaylistTargetMemberships.ToListAsync());
        }
        _target.ReadReturnedPlaylistId = null;
        _target.ReadStatus = BackendPlaylistTargetStatus.Success;
        _target.WriteStatus = BackendPlaylistTargetStatus.Success;
        await _service.RunAsync(Context(), new(_link, 1103));
        Assert.Equal(_target.RecoveryPlaylistId, _target.LastWrite!.BackendPlaylistId);
        Assert.Equal(1, _target.CreateCalls);
        // The rerun reads the song in the playlist and only then claims it, as the source's song it is.
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal("local-1", Assert.Single(await final.PlaylistTargetMemberships.ToListAsync()).TargetEntryId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DisabledMetadataSyncPreservesManualTargetFields(bool syncName, bool syncDescription)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            link.TargetPlaylistId = "manual-target";
            // A playlist made for the link: one the listener already had never takes the source's name.
            link.DestinationMode = PlaylistDestinationMode.New;
            link.SyncName = syncName;
            link.SyncDescription = syncDescription;
            link.SyncArtwork = false;
            await db.SaveChangesAsync();
        }
        _target.SeedMetadata("manual-target", "My own name", "My own description", ["local-1"]);
        _source.Snapshot = Snapshot("metadata-source", Entry(0, "one", "source-1", "One")) with
        {
            Name = "Source name",
            Description = "Source description",
            ArtworkReferenceKey = "source-art"
        };
        await _service.RunAsync(Context(), new(_link, 1090));
        Assert.Equal(syncName ? "Source name" : "My own name", _target.LastWrite!.Metadata.Name);
        Assert.Equal(syncDescription ? "Source description" : "My own description", _target.LastWrite.Metadata.Description);
        Assert.Null(_target.LastWrite.Metadata.Artwork);
        Assert.Equal(0, _source.ArtworkCalls);
    }

    [Fact]
    public async Task APlaylistTheListenerAlreadyHadKeepsItsNameAndDescription()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            link.TargetPlaylistId = "manual-target";
            link.DestinationMode = PlaylistDestinationMode.Existing;
            // What the import dialog stored for every link, whichever playlist it pointed at.
            link.SyncName = true;
            link.SyncDescription = true;
            link.SyncArtwork = false;
            await db.SaveChangesAsync();
        }
        _target.SeedMetadata("manual-target", "Liked Songs", "My own description", ["local-1"]);
        _source.Snapshot = Snapshot("metadata-source", Entry(0, "one", "source-1", "One")) with
        {
            Name = "Favorite Songs",
            Description = "Source description"
        };
        await _service.RunAsync(Context(), new(_link, 1091));
        Assert.Equal("Liked Songs", _target.LastWrite!.Metadata.Name);
        Assert.Equal("My own description", _target.LastWrite.Metadata.Description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicImportUsesNoAccountAndProtectsManualTargetMembersIncludingJobReplay(bool oneTime)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            link.ProviderAccountId = null;
            link.ImportMode = oneTime ? PlaylistImportMode.OneTime : PlaylistImportMode.Linked;
            link.TargetPlaylistId = "target-existing";
            link.MirrorStaleEntries = true;
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("public-revision", Entry(0, "entry-public", "source-1", "One")) with { ProviderAccountId = null };
        _target.Seed("target-existing", ["local-2"]);
        var registry = PublicPlaylistTestRegistry.Create("fixture");
        var service = new PlaylistOrchestrationService(_factory, _source, new FakeTargetResolver(_target),
            new PlaylistMaterializationPlanner(), new TrackMatchDecisionEngine(), _trackMatches,
            new Clock(_now), new KeyedAsyncLock(), new TestBackendLibraryAccess(_factory, "music"), registry: registry);
        var result = await service.RunAsync(Context(), new(_link, 1));
        Assert.True(result.State is PlaylistSyncState.Succeeded or PlaylistSyncState.PartiallySucceeded);
        Assert.Equal(1, _source.CollectCalls);
        var target = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "target-existing", default);
        Assert.Contains("local-2", target.Value!.Members.Select(item => item.BackendItemId));
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Null((await verify.PlaylistSourceSnapshots.SingleAsync()).ProviderAccountId);
        Assert.All(await verify.ExternalMetadataSnapshots.ToListAsync(), item => Assert.Null(item.ProviderAccountId));
        Assert.DoesNotContain(await verify.PlaylistTargetMemberships.ToListAsync(), item => item.LibraryTrackId == _trackTwo);
        Assert.Equal(_account, (await verify.ProviderAccounts.SingleAsync()).Id);
        if (oneTime) _source.FailureCode = "must-not-read-frozen-source";
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), new Clock(_now));
        await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "public-replay", new(_link, 2), _user));
        var claim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("public-worker"));
        Assert.Null(claim.ProviderAccountId);
        var completion = await new PlaylistMaterializationJobHandler(_factory, service, new Clock(_now))
            .ExecuteAsync(new DurableJobExecutionContext(claim, EmptyServices.Instance), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        Assert.Equal(oneTime ? 1 : 2, _source.CollectCalls);
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task Sqlite_playlist_baseline_has_bounded_reads_and_linear_writes_at_100_and_1000_tracks()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        var commands = new CommandCounter();
        var options = new DbContextOptionsBuilder<AllstarrDbContext>()
            .UseSqlite(_database.ConnectionString)
            .AddInterceptors(new SqlitePragmaInterceptor(), commands)
            .Options;
        var factory = new DbFactory(options);
        var service = new PlaylistOrchestrationService(
            factory,
            _source,
            new FakeTargetResolver(_target),
            new PlaylistMaterializationPlanner(),
            new TrackMatchDecisionEngine(),
            new TrackMatchCommandService(
                factory,
                new TrackMatchDecisionEngine(),
                new ProviderAccountResolver(factory),
                new Clock(_now), new TestBackendLibraryAccess(factory, "music")),
            new Clock(_now), new KeyedAsyncLock(), new TestBackendLibraryAccess(_factory, "music"));
        var baselines = new List<(int Count, int Commands, long Allocated, long ElapsedTicks)>();

        foreach (var count in new[] { 100, 1_000 })
        {
            _source.Snapshot = Snapshot(
                $"scale-{count}",
                Enumerable.Range(0, count)
                    .Select(index => Entry(
                        index,
                        $"scale-{count}-entry-{index}",
                        $"scale-{count}-source-{index}",
                        "One") with
                    {
                        CanonicalRecordingId = _canonical
                    })
                    .ToArray());
            commands.Reset();
            var allocatedBefore = GC.GetTotalAllocatedBytes();
            var timer = Stopwatch.StartNew();
            var refresh = await service.RefreshAsync(Context(), _link);
            timer.Stop();
            var elapsedTicks = timer.ElapsedTicks;
            var allocated = GC.GetTotalAllocatedBytes() - allocatedBefore;

            await using (var db = await factory.CreateDbContextAsync())
            {
                Assert.Equal(
                    count,
                    await db.PlaylistSourceEntries.CountAsync(
                        item => item.PlaylistSourceSnapshotId == refresh.SnapshotId));
            }
            var measuredCommands = commands.Count - 1;
            Assert.True(
                commands.ReadCount - 1 <= 15 +
                    (int)Math.Ceiling(count / 20d) * 2 +
                    (int)Math.Ceiling(count / 500d),
                $"{commands.ReadCount - 1} SQL reads exceeded the chunk budget for {count} tracks.");
            Assert.True(commands.WriteCount <= 4 * count + 32,
                $"{commands.WriteCount} SQL writes exceeded the linear budget for {count} tracks.");
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30),
                $"Refreshing {count} tracks took {timer.Elapsed.TotalSeconds:F1} seconds.");

            commands.Reset();
            Assert.Equal(
                refresh.SnapshotId,
                (await service.RefreshAsync(Context(), _link)).SnapshotId);
            // Exact-canonical resolution adds a fixed identity lookup set; it remains constant across scale.
            Assert.InRange(commands.ReadCount, 1, 24);
            Assert.True(commands.WriteCount <= 2 * count + 16,
                $"{commands.WriteCount} unchanged-source SQL writes exceeded the linear budget for {count} tracks.");

            commands.Reset();
            allocatedBefore = GC.GetTotalAllocatedBytes();
            timer.Restart();
            var run = await service.RunAsync(
                Context(), new PlaylistOrchestrationRequest(_link, 1, refresh.SnapshotId));
            timer.Stop();
            elapsedTicks += timer.ElapsedTicks;
            allocated += GC.GetTotalAllocatedBytes() - allocatedBefore;
            measuredCommands += commands.Count;
            Assert.Equal(count, run.Plan.Entries.Count);
            Assert.Equal(PlaylistPreviewEntryStatus.Included, run.Plan.Entries[0].Status);
            Assert.All(
                run.Plan.Entries.Skip(1),
                item => Assert.Equal(PlaylistPreviewEntryStatus.Duplicate, item.Status));
            Assert.Equal(["local-1"], run.Plan.OrderedBackendItemIds);
            Assert.True(
                commands.ReadCount <= 15 + (int)Math.Ceiling(count / 20d),
                $"{commands.ReadCount} matching SQL reads exceeded the chunk budget for {count} tracks.");
            Assert.True(commands.WriteCount <= count + 32,
                $"{commands.WriteCount} matching SQL writes exceeded the linear budget for {count} tracks.");

            baselines.Add((count, measuredCommands, allocated, elapsedTicks));
            output.WriteLine(
                $"sqlite-playlist tracks={count} commands={measuredCommands} returned_rows={run.Plan.Entries.Count} accepted_routes={run.Plan.OrderedBackendItemIds.Count} allocated_bytes={allocated} elapsed_ticks={elapsedTicks}");
        }

        Assert.All(baselines.Zip(baselines.Skip(1)), pair =>
            Assert.True(pair.Second.Commands < pair.First.Commands * 30,
                $"SQL command growth from {pair.First.Count} to {pair.Second.Count} tracks was quadratic."));
    }

    [Fact]
    public async Task Refresh_persists_duplicate_source_positions_with_one_external_snapshot()
    {
        _source.Snapshot = Snapshot("revision-duplicates", Entry(0, "entry-0", "source-1", "One"), Entry(1, "entry-1", "source-1", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);

        await using var db = await _factory.CreateDbContextAsync();
        var entries = await db.PlaylistSourceEntries.Where(item => item.PlaylistSourceSnapshotId == refresh.SnapshotId)
            .OrderBy(item => item.SourcePosition).ToListAsync();
        Assert.Equal([0, 1], entries.Select(item => item.SourcePosition));
        Assert.Equal(entries[0].ExternalMetadataSnapshotId, entries[1].ExternalMetadataSnapshotId);
        var external = Assert.Single(await db.ExternalMetadataSnapshots.ToListAsync());
        Assert.Contains("\"DurationMilliseconds\":180000", external.PayloadJson);
        Assert.Contains("\"durationProvenance\":\"fixture\"", external.PayloadJson);
        Assert.Equal(_now, external.RetrievedAt);
        Assert.Equal(2, await db.PlaylistSourceEntries.CountAsync());
    }

    [Fact]
    public async Task Refresh_does_not_reuse_metadata_from_another_provider_account()
    {
        var otherAccount = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = otherAccount,
                OwnerUserId = _user,
                ProviderId = "fixture",
                DisplayName = "Other fixture account",
                Enabled = true,
                CreatedAt = _now,
                UpdatedAt = _now
            });
            var link = await db.PlaylistLinks.SingleAsync();
            link.ProviderAccountId = otherAccount;
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("revision-account", Entry(0, "entry-0", "source-1", "One")) with
        {
            ProviderAccountId = otherAccount
        };
        var other = await _service.RefreshAsync(Context(), _link);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            link.ProviderAccountId = _account;
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("revision-account", Entry(0, "entry-0", "source-1", "One"));
        var current = await _service.RefreshAsync(Context(), _link);

        await using var verify = await _factory.CreateDbContextAsync();
        var snapshots = await verify.ExternalMetadataSnapshots.ToListAsync();
        Assert.Equal(2, snapshots.Count);
        Assert.Contains(snapshots, item => item.ProviderAccountId == otherAccount);
        Assert.Contains(snapshots, item => item.ProviderAccountId == _account);
        Assert.NotEqual(other.SnapshotId, current.SnapshotId);
    }

    [Fact]
    public async Task Refresh_BackfillsNewDurationWithoutMutatingThePriorGeneration()
    {
        var entry = Entry(0, "entry-duration", "source-1", "One");
        _source.Snapshot = Snapshot("revision-duration", entry with { DurationMilliseconds = null });
        var first = await _service.RefreshAsync(Context(), _link);

        _source.Snapshot = Snapshot("revision-duration", entry);
        var second = await _service.RefreshAsync(Context(), _link);
        var repeated = await _service.RefreshAsync(Context(), _link);

        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
        Assert.Equal(1, first.SnapshotVersion);
        Assert.Equal(2, second.SnapshotVersion);
        Assert.Equal(second.SnapshotId, repeated.SnapshotId);
        await using var db = await _factory.CreateDbContextAsync();
        var external = await db.ExternalMetadataSnapshots
            .OrderBy(item => item.SnapshotVersion)
            .ToListAsync();
        Assert.Equal(2, external.Count);
        Assert.DoesNotContain("DurationMilliseconds\":180000", external[0].PayloadJson);
        Assert.Contains("DurationMilliseconds\":180000", external[1].PayloadJson);
    }

    [Fact]
    public async Task Refresh_reuses_identical_content_when_only_provider_revision_changes()
    {
        var entry = Entry(0, "stable-entry", "source-1", "One");
        _source.Snapshot = Snapshot("revision-a", entry);
        var first = await _service.RefreshAsync(Context(), _link);

        _source.Snapshot = Snapshot("revision-b", entry);
        var second = await _service.RefreshAsync(Context(), _link);

        Assert.Equal(first.SnapshotId, second.SnapshotId);
        Assert.Equal(first.SnapshotVersion, second.SnapshotVersion);
        Assert.Equal("revision-a", second.SourceRevision);
    }

    [Fact]
    public async Task Failed_collection_logs_retained_last_good_without_private_metadata()
    {
        _source.Snapshot = Snapshot(
            "retained-revision",
            Entry(0, "retained-entry", "source-1", "Private title"));
        var retained = await _service.RefreshAsync(Context(), _link);
        _source.FailureCode = "capability-unavailable";

        await Assert.ThrowsAsync<PlaylistSourceUnavailableException>(
            () => _service.RefreshAsync(Context(), _link));

        var message = Assert.Single(_logs, item =>
            item.Contains("retained-last-good", StringComparison.Ordinal));
        Assert.Contains($"SnapshotVersion: {retained.SnapshotVersion}", message);
        Assert.Contains("ReasonCode: capability-unavailable", message);
        Assert.DoesNotContain("Private title", message);
        Assert.DoesNotContain(_account.ToString(), message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Same_revision_replacement_and_reorder_create_new_snapshot_and_materialization_key()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot(
            "stable-revision",
            Entry(0, "entry-a", "source-1", "One"),
            Entry(1, "entry-b", "source-2", "Two"),
            Entry(2, "entry-c", "source-3", "Three"));
        var first = await _service.RefreshAsync(Context(), _link);

        _source.Snapshot = Snapshot(
            "stable-revision",
            Entry(0, "entry-c-moved", "source-3", "Three"),
            Entry(1, "entry-new", "source-new", "New"),
            Entry(2, "entry-a-moved", "source-1", "One"));
        var second = await _service.RefreshAsync(Context(), _link);
        var repeated = await _service.RefreshAsync(Context(), _link);
        var firstPlan = await _service.RunAsync(Context(), new(_link, 1, first.SnapshotId));
        var secondPlan = await _service.RunAsync(Context(), new(_link, 2, second.SnapshotId));

        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
        Assert.Equal(first.SnapshotVersion + 1, second.SnapshotVersion);
        Assert.Equal(second.SnapshotId, repeated.SnapshotId);
        Assert.True(firstPlan.Plan.SourceSnapshotIsStale);
        Assert.False(secondPlan.Plan.SourceSnapshotIsStale);
        Assert.NotEqual(firstPlan.Plan.IdempotencyKey, secondPlan.Plan.IdempotencyKey);

        var projection = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"))
            .ReadByLinkIdAsync(_user, _link);
        var reconciliation = Assert.IsType<DurablePlaylistReconciliation>(
            projection!.Reconciliation);
        Assert.Equal(3, reconciliation.ProviderAdvertisedRows);
        Assert.Equal(3, reconciliation.RawRows);
        Assert.Equal(3, reconciliation.MappedRows);
        Assert.Equal(3, reconciliation.PersistedSourceRows);
        Assert.Equal(3, reconciliation.PublishedRows);
        Assert.Equal([1], reconciliation.AddedPositions);
        Assert.Equal([1], reconciliation.RemovedPositions);
        Assert.Equal([0, 2], reconciliation.MovedPositions);
        Assert.Empty(reconciliation.ChangedPositions);
        Assert.Equal(
            reconciliation.PublishedRows,
            reconciliation.Accepted +
            reconciliation.Tentative +
            reconciliation.Rejected +
            reconciliation.Unresolved);
        Assert.Equal(reconciliation.PublishedRows, reconciliation.ProtocolVisibleRows);
    }

    [Fact]
    public async Task Reconciliation_ignores_artwork_refreshes_but_reports_metadata_changes()
    {
        _source.Snapshot = Snapshot(
            "stable-revision",
            Entry(0, "entry-a", "source-1", "One") with { ArtworkUrl = "https://art/old" });
        await _service.RefreshAsync(Context(), _link);

        _source.Snapshot = Snapshot(
            "stable-revision",
            Entry(0, "entry-a", "source-1", "One") with { ArtworkUrl = "https://art/new" });
        await _service.RefreshAsync(Context(), _link);
        var artworkOnly = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"))
            .ReadByLinkIdAsync(_user, _link);
        Assert.Empty(artworkOnly!.Reconciliation!.ChangedPositions);

        _source.Snapshot = Snapshot(
            "stable-revision",
            Entry(0, "entry-a", "source-1", "Renamed") with { ArtworkUrl = "https://art/new" });
        await _service.RefreshAsync(Context(), _link);
        var renamed = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"))
            .ReadByLinkIdAsync(_user, _link);
        Assert.Equal([0], renamed!.Reconciliation!.ChangedPositions);
    }

    [Fact]
    public async Task Manual_pin_and_reject_take_precedence_and_virtual_mode_never_calls_target()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot("revision-manual", Entry(0, "entry-0", "source-1", "One"), Entry(1, "entry-1", "source-2", "Two"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var externals = await db.ExternalMetadataSnapshots.OrderBy(item => item.ExternalIdHash).ToListAsync();
            var first = externals.Single(item => item.ExternalIdHash == Hash("source-1"));
            var second = externals.Single(item => item.ExternalIdHash == Hash("source-2"));
            db.ManualTrackOverrides.AddRange(
                Override(first.Id, ManualOverrideDecision.Pin, _trackTwo),
                Override(second.Id, ManualOverrideDecision.Reject, null));
            await db.SaveChangesAsync();
        }

        var result = await _service.RunAsync(Context(), new(_link, 1, refresh.SnapshotId));

        Assert.False(result.BackendWriteAttempted);
        Assert.Null(result.RunId);
        Assert.Equal(PlaylistPlanMode.Virtual, result.Plan.Mode);
        Assert.Equal("local-2", Assert.Single(result.Plan.OrderedBackendItemIds));
        Assert.Equal(PlaylistPreviewEntryStatus.Included, result.Plan.Entries[0].Status);
        Assert.Equal(PlaylistPreviewEntryStatus.Rejected, result.Plan.Entries[1].Status);
        Assert.Equal(0, _target.TotalCalls);
    }

    [Fact]
    public async Task Review_states_are_persisted_without_promoting_suggestions()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        var suggestedId = Guid.CreateVersion7();
        var ambiguousOneId = Guid.CreateVersion7();
        var ambiguousTwoId = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var suggestedCandidate = Local(suggestedId, "suggested", "unused-1", "Suggestion");
            suggestedCandidate.ProviderIdsJson = "{}";
            suggestedCandidate.Title = "A Suggestion About Our Journey";
            suggestedCandidate.Album = null;
            suggestedCandidate.DurationMilliseconds = 180_000;
            var ambiguousOne = Local(ambiguousOneId, "ambiguous-1", "unused-2", "Ambiguous");
            var ambiguousTwo = Local(ambiguousTwoId, "ambiguous-2", "unused-3", "Ambiguous");
            ambiguousOne.ProviderIdsJson = ambiguousTwo.ProviderIdsJson = "{}";
            ambiguousOne.MusicBrainzRecordingId = Guid.CreateVersion7().ToString();
            ambiguousTwo.MusicBrainzRecordingId = Guid.CreateVersion7().ToString();
            db.LibraryTracks.AddRange(suggestedCandidate, ambiguousOne, ambiguousTwo);
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot(
            "revision-states",
            Entry(0, "entry-suggested", "source-suggested", "A Suggestion About The Journey Home"),
            Entry(1, "entry-ambiguous", "source-ambiguous", "Ambiguous"),
            Entry(2, "entry-unresolved", "source-unresolved", "No Candidate"));

        await _service.RefreshAsync(Context(), _link);

        await using var verify = await _factory.CreateDbContextAsync();
        var snapshots = await verify.ExternalMetadataSnapshots
            .ToDictionaryAsync(item => item.ExternalIdHash);
        var decisions = await verify.TrackMatches.ToDictionaryAsync(item => item.ExternalSnapshotId);
        var suggested = decisions[snapshots[Hash("source-suggested")].Id];
        var ambiguous = decisions[snapshots[Hash("source-ambiguous")].Id];
        var unresolved = decisions[snapshots[Hash("source-unresolved")].Id];
        Assert.Equal(TrackMatchState.Suggested, suggested.State);
        Assert.Equal(suggestedId, suggested.LibraryTrackId);
        Assert.Equal(TrackMatchDecisionEngine.AlgorithmVersion, suggested.MatcherVersion);
        Assert.Contains("NormalizedCandidateTitle", suggested.CandidateResultsJson);
        Assert.Contains("ArtistOverlap", suggested.CandidateResultsJson);
        Assert.Contains("DurationDeltaMilliseconds", suggested.CandidateResultsJson);
        Assert.Equal(suggestedId,
            TrackMatchOverridePolicy.TopCandidateLibraryTrackId(suggested.CandidateResultsJson));
        Assert.Equal(TrackMatchState.Ambiguous, ambiguous.State);
        Assert.Null(ambiguous.LibraryTrackId);
        Assert.Contains("ambiguous_top_candidates", ambiguous.WarningsJson);
        Assert.Equal(TrackMatchState.Unresolved, unresolved.State);
        Assert.Null(unresolved.LibraryTrackId);
        Assert.Contains("no_indexed_candidate", unresolved.WarningsJson);
    }

    [Fact]
    public async Task Accepted_canonical_mapping_is_reused_for_aliases_and_duplicate_rows()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot(
            "revision-canonical-source",
            Entry(0, "entry-source", "source-1", "One"));
        await _service.RefreshAsync(Context(), _link);

        _source.Snapshot = Snapshot(
            "revision-canonical-alias",
            Entry(0, "entry-alias-1", "source-alias", "Different metadata"),
            Entry(1, "entry-alias-2", "source-alias", "Different metadata"));
        var aliasRefresh = await _service.RefreshAsync(Context(), _link);
        var plan = await _service.RunAsync(Context(), new(_link, 2, aliasRefresh.SnapshotId));

        Assert.Equal(["local-1"], plan.Plan.OrderedBackendItemIds);
        await using var db = await _factory.CreateDbContextAsync();
        var aliasSnapshotIds = await db.ExternalMetadataSnapshots
            .Where(item => item.ExternalIdHash == Hash("source-alias"))
            .Select(item => item.Id)
            .ToArrayAsync();
        var aliasDecision = Assert.Single(await db.TrackMatches
            .Where(item => aliasSnapshotIds.Contains(item.ExternalSnapshotId))
            .ToListAsync());
        Assert.Equal(2, await db.PlaylistSourceEntries.CountAsync(item =>
            item.PlaylistSourceSnapshotId == aliasRefresh.SnapshotId));
        Assert.Equal(TrackMatchState.Accepted, aliasDecision.State);
        Assert.Equal(_trackOne, aliasDecision.LibraryTrackId);
        Assert.Equal(_canonical, aliasDecision.CanonicalRecordingId);
        Assert.Contains("canonical_recording_id_exact", aliasDecision.ReasonsJson);
    }

    [Fact]
    public async Task Stale_decisions_rescore_and_forced_rematch_preserves_manual_override()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot("revision-freshness", Entry(0, "entry-0", "source-1", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        Guid externalId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            externalId = await db.PlaylistSourceEntries
                .Where(item => item.PlaylistSourceSnapshotId == refresh.SnapshotId)
                .Select(item => item.ExternalMetadataSnapshotId)
                .SingleAsync();
            db.ManualTrackOverrides.Add(Override(externalId, ManualOverrideDecision.Pin, _trackTwo));
            await db.SaveChangesAsync();
        }

        var unchanged = await _service.RunAsync(Context(), new(_link, 1, refresh.SnapshotId));
        Assert.Equal("local-2", Assert.Single(unchanged.Plan.OrderedBackendItemIds));
        Assert.Equal(1, await DecisionCount());

        await MakeLatestDecisionStale(match => match.MatcherVersion = "retired");
        await _service.RunAsync(Context(), new(_link, 2, refresh.SnapshotId));
        await MakeLatestDecisionStale(match => match.SourceSnapshotVersion = 0);
        await _service.RunAsync(Context(), new(_link, 3, refresh.SnapshotId));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            link.PolicyVersion = "policy-v2";
            await db.SaveChangesAsync();
        }
        await _service.RunAsync(Context(), new(_link, 4, refresh.SnapshotId));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var local = await db.LibraryTracks.SingleAsync(item => item.Id == _trackOne);
            local.Title = "One changed";
            await db.SaveChangesAsync();
        }
        await _service.RunAsync(Context(), new(_link, 5, refresh.SnapshotId));

        var actor = new TrackMatchActor(_user, false);
        var rematch = await _trackMatches.RematchSnapshotAsync(
            actor, externalId, "forced-rematch");

        Assert.True(rematch.Succeeded);
        Assert.Equal(6, rematch.DecisionVersion);
        await AssertActiveOverride(ManualOverrideDecision.Pin);

        var previous = await _trackMatches.GetActiveOverrideAsync(Context(), externalId);
        var rejected = await _trackMatches.ResolveSnapshotAsync(
            actor, externalId, new ResolveTrackMatchCommand("reject",
                ExpectedAuthority: new(previous!.Id, previous.Revision)), "reject");
        Assert.True(rejected.Succeeded);
        var rejectedRematch = await _trackMatches.RematchSnapshotAsync(
            actor, externalId, "forced-rematch-rejected");

        Assert.True(rejectedRematch.Succeeded);
        Assert.Equal(7, rejectedRematch.DecisionVersion);
        await AssertActiveOverride(ManualOverrideDecision.Reject);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(7, await verify.TrackMatches.CountAsync(item => item.ExternalSnapshotId == externalId));
            var latest = await verify.TrackMatches.Where(item => item.ExternalSnapshotId == externalId)
                .OrderByDescending(item => item.DecisionVersion).FirstAsync();
            Assert.Equal(TrackMatchDecisionEngine.AlgorithmVersion, latest.MatcherVersion);
            Assert.Equal(1, latest.SourceSnapshotVersion);
            Assert.NotEqual(0, latest.LibraryIndexRevision);
        }

        async Task AssertActiveOverride(ManualOverrideDecision decision)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var active = await db.ManualTrackOverrides.Where(item =>
                item.ExternalSnapshotId == externalId && item.RevokedAt == null).ToListAsync();
            Assert.Equal(decision, Assert.Single(active).Decision);
        }
    }

    [Fact]
    public async Task Controlled_rematch_is_confirmed_resumable_and_preserves_manual_choices()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot(
            "revision-controlled-rematch",
            Entry(0, "entry-rematch", "source-1", "One"),
            Entry(1, "entry-protected", "source-alias", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        await _service.RunAsync(Context(), new(_link, 1, refresh.SnapshotId));
        Guid rematchedExternalId;
        Guid originalPublishedMatchId;
        Guid rematchedDecisionId;
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var snapshots = await setup.PlaylistSourceEntries
                .Where(item => item.PlaylistSourceSnapshotId == refresh.SnapshotId)
                .OrderBy(item => item.SourcePosition)
                .Select(item => item.ExternalMetadataSnapshotId)
                .ToArrayAsync();
            rematchedExternalId = snapshots[0];
            originalPublishedMatchId = (await setup.PlaylistSourceEntries.SingleAsync(item =>
                item.PlaylistSourceSnapshotId == refresh.SnapshotId && item.SourcePosition == 0))
                .PublishedTrackMatchId!.Value;
            setup.ManualTrackOverrides.Add(Override(snapshots[1], ManualOverrideDecision.Pin, _trackOne));
            var decisions = await setup.TrackMatches.Where(item => snapshots.Contains(item.ExternalSnapshotId)).ToListAsync();
            Assert.Equal(2, decisions.Count);
            foreach (var decision in decisions) decision.MatcherVersion = "retired";
            await setup.SaveChangesAsync();
        }

        var rematches = new PlaylistRematchService(
            _factory,
            new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music")),
            new TrackMatchDecisionEngine(), new TestBackendLibraryAccess(_factory, "music"));
        var preview = await rematches.PreviewAsync(_user);
        Assert.Equal(2, preview.TotalRows);
        Assert.Equal(2, preview.StaleRevisionRows);
        Assert.Equal(1, preview.ConfirmedManualRows);
        Assert.Equal(1, preview.UniqueTracksToRematch);

        var claim = new DurableJobClaim(
            Guid.CreateVersion7(),
            1,
            TrackRematchJobHandler.Type,
            JsonSerializer.SerializeToElement(new PlaylistRematchJobPayload(
                preview.ConfirmationId,
                preview.ScopeFingerprint,
                preview.Targets)),
            _user,
            null,
            null,
            JsonSerializer.SerializeToElement(new { }),
            "controlled-rematch");
        var handler = new PlaylistRematchJobHandler(
            _factory, rematches, _trackMatches, _service, new Clock(_now));
        var completion = await handler.ExecuteAsync(
            new DurableJobExecutionContext(claim, EmptyServices.Instance), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);

        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var latest = await verify.TrackMatches
                .Where(item => item.ExternalSnapshotId == rematchedExternalId)
                .OrderByDescending(item => item.DecisionVersion)
                .FirstAsync();
            rematchedDecisionId = latest.Id;
            var entry = await verify.PlaylistSourceEntries.SingleAsync(item =>
                item.PlaylistSourceSnapshotId == refresh.SnapshotId && item.SourcePosition == 0);
            Assert.Equal(latest.Id, entry.PublishedTrackMatchId);
            Assert.Single(await verify.ManualTrackOverrides.Where(item => item.RevokedAt == null).ToListAsync());
            Assert.Single(await verify.AuditEvents.Where(item => item.Category == "playlist-rematch").ToListAsync());
            foreach (var identity in await verify.ProviderTrackIdentities.ToListAsync())
                identity.ProviderId = "detached";
            await verify.SaveChangesAsync();
        }

        var after = await rematches.PreviewAsync(_user);
        Assert.False(after.CanApply);
        await using (var interrupted = await _factory.CreateDbContextAsync())
        {
            var entry = await interrupted.PlaylistSourceEntries.SingleAsync(item =>
                item.PlaylistSourceSnapshotId == refresh.SnapshotId && item.SourcePosition == 0);
            entry.PublishedTrackMatchId = originalPublishedMatchId;
            await interrupted.SaveChangesAsync();
        }

        var resumed = await handler.ExecuteAsync(
            new DurableJobExecutionContext(claim with { AttemptNumber = 2 }, EmptyServices.Instance), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, resumed.Kind);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(
            ["rematched", "republished"],
            await final.AuditEvents.Where(item => item.Category == "playlist-rematch")
                .OrderBy(item => item.CreatedAt)
                .Select(item => item.Outcome)
                .ToArrayAsync());
        var finalLatest = await final.TrackMatches
            .Where(item => item.ExternalSnapshotId == rematchedExternalId)
            .OrderByDescending(item => item.DecisionVersion)
            .FirstAsync();
        Assert.Equal(rematchedDecisionId, finalLatest.Id);
        Assert.Equal(finalLatest.Id, (await final.PlaylistSourceEntries.SingleAsync(item =>
            item.PlaylistSourceSnapshotId == refresh.SnapshotId && item.SourcePosition == 0))
            .PublishedTrackMatchId);
    }

    [Fact]
    public async Task Playlist_rematch_retries_unavailable_local_library_and_keeps_published_selection()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot("retry-local-library", Entry(0, "entry-local", "source-1", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        await _service.RunAsync(Context(), new(_link, 1, refresh.SnapshotId));
        Guid originalId;
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var original = await setup.TrackMatches.SingleAsync();
            originalId = original.Id;
            original.MatcherVersion = "retired";
            foreach (var track in await setup.LibraryTracks.ToListAsync())
                track.IndexedAt = _now.AddMinutes(-61);
            await setup.SaveChangesAsync();
        }
        var access = new TestBackendLibraryAccess(_factory, "music");
        var rematches = new PlaylistRematchService(_factory,
            new DurablePlaylistProjectionReader(_factory, access), new TrackMatchDecisionEngine(), access);
        var preview = await rematches.PreviewAsync(_user, playlistLinkId: _link);
        var claim = new DurableJobClaim(Guid.CreateVersion7(), 1, TrackRematchJobHandler.Type,
            JsonSerializer.SerializeToElement(new PlaylistRematchJobPayload(preview.ConfirmationId,
                preview.ScopeFingerprint, preview.Targets, _link)), _user, null, null,
            JsonSerializer.SerializeToElement(new { }), "retry-local-library");
        var handler = new PlaylistRematchJobHandler(_factory, rematches, _trackMatches, _service, new Clock(_now));

        var result = await handler.ExecuteAsync(new(claim, EmptyServices.Instance), default);

        Assert.Equal(DurableJobCompletionKind.Retry, result.Kind);
        Assert.Equal("playlist_rematch_local_library_unavailable", result.ErrorCode);
        await using var verification = await _factory.CreateDbContextAsync();
        Assert.Equal(originalId, (await verification.TrackMatches.SingleAsync()).Id);
        Assert.Equal(originalId, (await verification.PlaylistSourceEntries.SingleAsync()).PublishedTrackMatchId);
        Assert.Equal("retry_local_library_unavailable", (await verification.AuditEvents.SingleAsync(item =>
            item.Category == "playlist-rematch")).Outcome);
    }

    [Fact]
    public async Task Playlist_rematch_changes_only_that_playlist_match_rows()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        var otherLinkId = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderTrackIdentities.Add(ProviderIdentity("source-other"));
            var other = Link();
            other.Id = otherLinkId;
            other.SourcePlaylistId = "playlist-2";
            other.SourcePlaylistIdHash = Hash("playlist-2");
            db.PlaylistLinks.Add(other);
            await db.SaveChangesAsync();
        }

        _source.Snapshot = Snapshot(
            "revision-scoped-a",
            Entry(0, "entry-scoped-a", "source-1", "One"));
        var firstRefresh = await _service.RefreshAsync(Context(), _link);
        await _service.RunAsync(Context(), new(_link, 1, firstRefresh.SnapshotId));

        _source.Snapshot = new CollectedPlaylistSourceSnapshot(
            "fixture",
            _account,
            Hash("playlist-2"),
            "revision-scoped-b",
            "etag-revision-scoped-b",
            "Other Mix",
            "Description",
            "provider-artwork:stable:key",
            [Entry(0, "entry-scoped-b", "source-other", "Two")]);
        var otherRefresh = await _service.RefreshAsync(Context(), otherLinkId);
        await _service.RunAsync(Context(), new(otherLinkId, 1, otherRefresh.SnapshotId));

        Guid firstSnapshotId;
        Guid otherSnapshotId;
        string otherMatcherVersion;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            firstSnapshotId = await db.PlaylistSourceEntries
                .Where(item => item.PlaylistSourceSnapshotId == firstRefresh.SnapshotId)
                .Select(item => item.ExternalMetadataSnapshotId)
                .SingleAsync();
            otherSnapshotId = await db.PlaylistSourceEntries
                .Where(item => item.PlaylistSourceSnapshotId == otherRefresh.SnapshotId)
                .Select(item => item.ExternalMetadataSnapshotId)
                .SingleAsync();
            foreach (var decision in await db.TrackMatches.ToListAsync())
                decision.MatcherVersion = "retired";
            await db.SaveChangesAsync();
            otherMatcherVersion = (await db.TrackMatches
                .Where(item => item.ExternalSnapshotId == otherSnapshotId)
                .OrderByDescending(item => item.DecisionVersion)
                .FirstAsync()).MatcherVersion;
        }

        var rematches = new PlaylistRematchService(
            _factory,
            new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music")),
            new TrackMatchDecisionEngine(),
            new TestBackendLibraryAccess(_factory, "music"));
        var preview = await rematches.PreviewAsync(_user, playlistLinkId: _link);
        Assert.Equal(_link, Assert.Single(preview.Targets.Select(item => item.PlaylistLinkId).Distinct()));
        Assert.DoesNotContain(otherSnapshotId, preview.Targets.Select(item => item.ExternalSnapshotId));

        var handler = new PlaylistRematchJobHandler(
            _factory, rematches, _trackMatches, _service, new Clock(_now));
        var completion = await handler.ExecuteAsync(
            new DurableJobExecutionContext(
                new DurableJobClaim(
                    Guid.CreateVersion7(),
                    1,
                    TrackRematchJobHandler.Type,
                    JsonSerializer.SerializeToElement(new PlaylistRematchJobPayload(
                        preview.ConfirmationId,
                        preview.ScopeFingerprint,
                        preview.Targets,
                        _link)),
                    _user,
                    null,
                    null,
                    JsonSerializer.SerializeToElement(new { }),
                    "scoped-playlist-rematch"),
                EmptyServices.Instance),
            default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);

        await using var verify = await _factory.CreateDbContextAsync();
        var firstLatest = await verify.TrackMatches
            .Where(item => item.ExternalSnapshotId == firstSnapshotId)
            .OrderByDescending(item => item.DecisionVersion)
            .FirstAsync();
        var otherLatest = await verify.TrackMatches
            .Where(item => item.ExternalSnapshotId == otherSnapshotId)
            .OrderByDescending(item => item.DecisionVersion)
            .FirstAsync();
        Assert.Equal(TrackMatchDecisionEngine.AlgorithmVersion, firstLatest.MatcherVersion);
        Assert.Equal(otherMatcherVersion, otherLatest.MatcherVersion);
        Assert.Equal(1, await verify.TrackMatches.CountAsync(item => item.ExternalSnapshotId == otherSnapshotId));
    }

    [Fact]
    public async Task Repeat_materialization_does_not_rewrite_a_fresh_unresolved_decision()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot(
            "revision-unresolved-noop",
            Entry(0, "entry-unresolved-noop", "missing-unresolved-noop", "No match"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        await _service.RunAsync(Context(), new(_link, 1, refresh.SnapshotId));
        var firstCount = await DecisionCount();

        await _service.RunAsync(Context(), new(_link, 2, refresh.SnapshotId));

        Assert.Equal(firstCount, await DecisionCount());
    }

    [Fact]
    public async Task Provider_selection_preserves_unidentified_source_and_shared_catalog()
    {
        _source.Snapshot = Snapshot(
            "revision-provider-review",
            Entry(0, "entry-provider-review", "unindexed-source", "Manual target"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        Guid externalSnapshotId;
        int canonicalCount, identifierCount;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            canonicalCount = await db.CanonicalRecordings.CountAsync();
            identifierCount = await db.RecordingIdentifiers.CountAsync();
            externalSnapshotId = await db.PlaylistSourceEntries
                .Where(item => item.PlaylistSourceSnapshotId == refresh.SnapshotId)
                .Select(item => item.ExternalMetadataSnapshotId)
                .SingleAsync();
            Assert.Null((await db.ExternalMetadataSnapshots.SingleAsync(item =>
                item.Id == externalSnapshotId)).ProviderTrackIdentityId);
        }

        var result = await _trackMatches.ResolveSnapshotAsync(
            new TrackMatchActor(_user, false),
            externalSnapshotId,
            new ResolveTrackMatchCommand(
                "provider",
                ExternalProvider: "deezer",
                ExternalId: "manual-deezer-track"),
            "manual-provider-review");

        Assert.True(result.Succeeded);
        var previous = await _trackMatches.GetActiveOverrideAsync(Context(), externalSnapshotId);
        Assert.True((await _trackMatches.ResolveSnapshotAsync(
            new TrackMatchActor(_user, false),
            externalSnapshotId,
            new ResolveTrackMatchCommand(
                "provider",
                ExternalProvider: "deezer",
                ExternalId: "manual-deezer-track",
                ExpectedAuthority: new(previous!.Id, previous.Revision)),
            "manual-provider-review-repeat")).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        var snapshot = await verify.ExternalMetadataSnapshots.SingleAsync(item =>
            item.Id == externalSnapshotId);
        Assert.Null(snapshot.ProviderTrackIdentityId);
        Assert.Equal(canonicalCount, await verify.CanonicalRecordings.CountAsync());
        Assert.Equal(identifierCount, await verify.RecordingIdentifiers.CountAsync());
        Assert.False(await verify.ProviderTrackIdentities.AnyAsync(item =>
            item.ProviderId == "deezer" && item.ExternalId == "manual-deezer-track"));
        var selected = await verify.ManualTrackOverrides.SingleAsync(item => item.RevokedAt == null);
        Assert.Equal(_user, selected.OwnerUserId);
        Assert.Equal(snapshot.ProviderId, selected.SourceProviderId);
        Assert.Equal(snapshot.ExternalIdHash, selected.SourceExternalIdHash);
        Assert.Equal("deezer", selected.TargetProviderId);
        Assert.Equal("manual-deezer-track", selected.TargetExternalId);
        var review = await _trackMatches.GetReviewDataAsync(new TrackMatchActor(_user, false),
            externalSnapshotId: externalSnapshotId);
        Assert.Equal(selected.Id, Assert.Single(review.ActiveOverrides).Id);
        var projection = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"))
            .ReadByLinkIdAsync(_user, _link);
        Assert.Equal("external", Assert.Single(projection!.Entries).RouteKind);
        Assert.Equal("deezer", Assert.Single(projection.Entries).RouteProviderId);
    }

    [Fact]
    public async Task Automated_source_projection_keeps_provider_choice_over_automatic_local_match()
    {
        _source.Snapshot = Snapshot("manual-provider-precedence", Entry(0, "entry", "source-1", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        await using var db = await _factory.CreateDbContextAsync();
        var snapshot = await db.PlaylistSourceEntries.Where(item => item.PlaylistSourceSnapshotId == refresh.SnapshotId)
            .Select(item => item.ExternalMetadataSnapshotId).SingleAsync();
        Assert.True((await _trackMatches.ResolveSnapshotAsync(new(_user, false), snapshot,
            new("provider", ExternalProvider: "deezer", ExternalId: "chosen-track"), "pin")).Succeeded);
        var result = Assert.Single(await _trackMatches.MatchSourceTracksAsync(
            [new SourceTrackSeed("fixture", "source-1", "One", "Artist", "Album", 180000, null, null, "1")], "project"));
        Assert.Equal(TrackMatchReviewState.Pinned, result.State);
        Assert.Null(result.LocalBackendItemId);
    }

    [Fact]
    public async Task Provider_selection_rejects_metadata_only_routes()
    {
        _source.Snapshot = Snapshot(
            "revision-metadata-only-review",
            Entry(0, "entry-metadata-only-review", "unindexed-source", "Manual target"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        Guid externalSnapshotId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            externalSnapshotId = await db.PlaylistSourceEntries
                .Where(item => item.PlaylistSourceSnapshotId == refresh.SnapshotId)
                .Select(item => item.ExternalMetadataSnapshotId)
                .SingleAsync();
        }

        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming))
            .Returns(["deezer"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Download))
            .Returns(["apple-download"]);
        var matcher = new TrackMatchDecisionEngine();
        var matches = new TrackMatchCommandService(
            _factory,
            matcher,
            new ProviderAccountResolver(_factory),
            new Clock(_now), new TestBackendLibraryAccess(_factory, "music"),
            new TrackMatchPlayableSearch(
                gateway.Object,
                matcher,
                NullLogger<TrackMatchPlayableSearch>.Instance));

        var result = await matches.ResolveSnapshotAsync(
            new TrackMatchActor(_user, false),
            externalSnapshotId,
            new ResolveTrackMatchCommand(
                "provider",
                ExternalProvider: "musicbrainz",
                ExternalId: "release-id"),
            "manual-metadata-only-review");

        Assert.False(result.Succeeded);
        Assert.Equal(TrackMatchCommandFailure.Invalid, result.Failure);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.DoesNotContain(
            await verify.ProviderTrackIdentities.ToListAsync(),
            item => item.ProviderId == "musicbrainz");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduled_refresh_matches_added_rows_and_reused_unresolved_rows_once(bool previouslyImported)
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        var existing = Entry(0, "existing", "source-1", "One");
        var added = Entry(1, "added", "new-source", "New Song");
        _source.Snapshot = previouslyImported
            ? Snapshot("initial", existing, added)
            : Snapshot("initial", existing);
        await _service.RefreshAsync(Context(), _link);
        _source.Snapshot = Snapshot("expanded", existing, added,
            Entry(2, "duplicate", "new-source", "New Song"),
            Entry(3, "later", "later-source", "Later Song"));
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["deezer"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
        gateway.Setup(item => item.SearchMatchingSongsAsync(
                It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 15))
            .ReturnsAsync(new MatchingSongSearchResult([
                new Song { ExternalProvider = "deezer", ExternalId = "new-song", Title = "New Song",
                    Artist = "Artist", Album = "Album", Duration = 180 },
                new Song { ExternalProvider = "deezer", ExternalId = "later-song", Title = "Later Song",
                    Artist = "Artist", Album = "Album", Duration = 180 }
            ], []));
        var matcher = new TrackMatchDecisionEngine();
        var matches = new TrackMatchCommandService(_factory, matcher, new ProviderAccountResolver(_factory),
            new Clock(_now), new TestBackendLibraryAccess(_factory, "music"),
            new TrackMatchPlayableSearch(gateway.Object, matcher, NullLogger<TrackMatchPlayableSearch>.Instance));
        var service = new PlaylistOrchestrationService(_factory, _source, new FakeTargetResolver(_target),
            new PlaylistMaterializationPlanner(), matcher, matches, new Clock(_now), new KeyedAsyncLock(),
            new TestBackendLibraryAccess(_factory, "music"), providerGateway: gateway.Object);
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), new Clock(_now));
        await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistSyncScheduledPayload>(
            "playlist.materialize", "scheduled-refresh",
            new(Guid.CreateVersion7(), _link, _now, 1, "default", "default"),
            _user, ProviderAccountId: _account, Capability: "playlist"));
        var claim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("scheduled-refresh-worker"));

        var completion = await new PlaylistMaterializationJobHandler(_factory, service, new Clock(_now))
            .ExecuteAsync(new DurableJobExecutionContext(claim, EmptyServices.Instance), default);

        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        gateway.Verify(item => item.SearchMatchingSongsAsync(
            It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        await queue.CompleteAsync(claim, completion);
        var rematchClaim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("scheduled-rematch-worker"));
        Assert.Equal(DurableJobCompletionKind.Succeeded,
            (await ExecuteRefreshRematch(service, matches, rematchClaim)).Kind);
        gateway.Verify(item => item.SearchMatchingSongsAsync(It.IsAny<ProtocolExecutionContext>(), "New Song Artist", 15), Times.Once);
        gateway.Verify(item => item.SearchMatchingSongsAsync(It.IsAny<ProtocolExecutionContext>(), "Later Song Artist", 15), Times.Once);
        var projection = await new DurablePlaylistProjectionReader(_factory,
            new TestBackendLibraryAccess(_factory, "music"), gateway.Object).ReadByLinkIdAsync(_user, _link);
        Assert.NotNull(projection);
        Assert.Equal(4, projection.TotalCount);
        Assert.Equal(1, projection.LocalCount);
        Assert.Equal(3, projection.ExternalCount);
        Assert.Equal(4, projection.PlayableCount);
        Assert.Equal(0, projection.MissingCount);
        Assert.Equal(0, projection.ReviewCount);
        await using var db = await _factory.CreateDbContextAsync();
        var entries = await db.PlaylistSourceEntries.Where(item => item.PlaylistSourceSnapshotId == projection.SnapshotId)
            .OrderBy(item => item.SourcePosition).ToArrayAsync();
        Assert.Equal(entries[1].ExternalMetadataSnapshotId, entries[2].ExternalMetadataSnapshotId);
        foreach (var entry in entries.Skip(1))
        {
            var published = await db.TrackMatches.SingleAsync(item => item.Id == entry.PublishedTrackMatchId);
            Assert.Equal(TrackMatchState.Accepted, published.State);
            Assert.Null(published.LibraryTrackId);
            Assert.NotNull(published.CanonicalRecordingId);
            Assert.NotEqual("[]", published.CandidateResultsJson);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Automatic_suggestion_persists_ranked_provider_fallbacks_but_wrong_versions_stay_unresolved(
        bool differentVersion, bool otherCode)
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot(
            "revision-provider-suggestion",
            Entry(0, "entry-provider-suggestion", "unindexed-source", "Feels") with { Isrc = otherCode ? "USAAA2600001" : null });
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming))
            .Returns(["apple-download", "deezer"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["apple-download", "deezer"]);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Download))
            .Returns(["apple-download", "deezer"]);
        gateway.Setup(item => item.SearchMatchingSongsAsync(
                It.IsAny<ProtocolExecutionContext>(), "Feels", 15))
            .ReturnsAsync(new MatchingSongSearchResult(
            [
                new Song
                {
                    ExternalProvider = "apple-download",
                    ExternalId = "apple-feels",
                    Title = differentVersion ? "Feels (Live)" : otherCode ? "Feels" : "Fiels",
                    Isrc = otherCode ? "GBAAA2600002" : null,
                    Artist = "Artist",
                    Album = "Album",
                    Duration = 180
                },
                new Song
                {
                    ExternalProvider = "deezer",
                    ExternalId = "deezer-feels",
                    Title = differentVersion ? "Feels (Live)" : otherCode ? "Feels" : "Fiels",
                    Isrc = otherCode ? "GBAAA2600002" : null,
                    Artist = "Artist",
                    Album = "Album",
                    Duration = 180
                }
            ], []));
        var matcher = new TrackMatchDecisionEngine();
        var trackMatches = new TrackMatchCommandService(
            _factory,
            matcher,
            new ProviderAccountResolver(_factory),
            new Clock(_now), new TestBackendLibraryAccess(_factory, "music"),
            new TrackMatchPlayableSearch(
                gateway.Object,
                matcher,
                NullLogger<TrackMatchPlayableSearch>.Instance));
        var service = new PlaylistOrchestrationService(
            _factory,
            _source,
            new FakeTargetResolver(_target),
            new PlaylistMaterializationPlanner(),
            matcher,
            trackMatches,
            new Clock(_now), new KeyedAsyncLock(), new TestBackendLibraryAccess(_factory, "music"));

        await service.RefreshAsync(Context(), _link);
        var claim = Assert.IsType<DurableJobClaim>(await RematchQueue().ClaimNextAsync("suggestion-worker"));
        Assert.Equal(DurableJobCompletionKind.Succeeded,
            (await ExecuteRefreshRematch(service, trackMatches, claim)).Kind);

        await using var db = await _factory.CreateDbContextAsync();
        var decision = await db.TrackMatches.OrderByDescending(item => item.DecisionVersion).FirstAsync();
        Assert.Equal(differentVersion ? TrackMatchState.Unresolved : TrackMatchState.Suggested, decision.State);
        Assert.Null(decision.LibraryTrackId);
        if (differentVersion) Assert.Null(decision.CanonicalRecordingId);
        else Assert.NotNull(decision.CanonicalRecordingId);
        Assert.Null((await db.ExternalMetadataSnapshots.SingleAsync()).ProviderTrackIdentityId);
        var routes = await db.ProviderTrackIdentities
            .Where(item =>
                item.CanonicalRecordingId == decision.CanonicalRecordingId &&
                (item.ProviderId == "apple-musickit" || item.ProviderId == "deezer"))
            .OrderBy(item => item.ProviderId)
            .ToListAsync();
        // The same release under another code waits for a person, so neither copy is linked or played yet.
        var linked = !differentVersion && !otherCode;
        Assert.Equal(linked ? 2 : 0, routes.Count);
        Assert.All(routes, item => Assert.Equal("automatic-suggestion", item.VerificationMethod));
        var projection = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"), gateway.Object)
            .ReadByLinkIdAsync(_user, _link);
        Assert.NotNull(projection);
        Assert.Equal(1, projection.TotalCount);
        Assert.Equal(linked ? 1 : 0, projection.PlayableCount);
        Assert.Equal(linked ? 1 : 0, projection.ExternalCount);
        Assert.Equal(differentVersion ? 0 : 1, projection.ReviewCount);
        Assert.Equal(linked ? 0 : 1, projection.MissingCount);
        Assert.Equal(linked ? new[] { "apple-musickit", "deezer" } : [],
            Assert.Single(projection.Entries).ProviderRoutes.Select(item => item.ProviderId));
    }

    [Fact]
    public async Task Two_source_tracks_converge_on_existing_provider_without_stale_aliases()
    {
        _source.Snapshot = Snapshot("shared-provider",
            Entry(0, "first", "unindexed-first", "Shared source"),
            Entry(1, "second", "unindexed-second", "Shared source"));
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["deezer"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
        gateway.Setup(item => item.SearchMatchingSongsAsync(
                It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 15))
            .ReturnsAsync(new MatchingSongSearchResult([new Song
            {
                ExternalProvider = "deezer", ExternalId = "shared-provider-track",
                Title = "Shared source", Artist = "Artist", Duration = 180
            }], []));
        var matcher = new TrackMatchDecisionEngine();
        var matches = new TrackMatchCommandService(
            _factory, matcher, new ProviderAccountResolver(_factory), new Clock(_now), new TestBackendLibraryAccess(_factory, "music"),
            new TrackMatchPlayableSearch(
                gateway.Object, matcher, NullLogger<TrackMatchPlayableSearch>.Instance));
        var service = new PlaylistOrchestrationService(
            _factory, _source, new FakeTargetResolver(_target), new PlaylistMaterializationPlanner(), matcher,
            matches, new Clock(_now), new KeyedAsyncLock(), new TestBackendLibraryAccess(_factory, "music"));

        await service.RefreshAsync(Context(), _link);
        var claim = Assert.IsType<DurableJobClaim>(await RematchQueue().ClaimNextAsync("shared-provider-worker"));
        Assert.Equal(DurableJobCompletionKind.Succeeded,
            (await ExecuteRefreshRematch(service, matches, claim)).Kind);

        await using var db = await _factory.CreateDbContextAsync();
        var provider = await db.ProviderTrackIdentities.SingleAsync(item => item.ProviderId == "deezer");
        var sources = await db.ProviderTrackIdentities.Where(item =>
            item.VerificationMethod == "source-snapshot-hash").ToArrayAsync();
        Assert.Equal(2, sources.Length);
        Assert.All(sources, item => Assert.Equal(provider.CanonicalRecordingId, item.CanonicalRecordingId));
        var identifierCount = await db.RecordingIdentifiers.CountAsync();
        Assert.Equal(2, await db.TrackMatches.CountAsync(item => item.State == TrackMatchState.Accepted));
        foreach (var source in sources)
            await matches.RematchSnapshotAsync(Context(),
                (await db.ExternalMetadataSnapshots.SingleAsync(item => item.ExternalIdHash == source.ExternalIdHash)).Id,
                "repeated-source-rematch", "test");
        Assert.Equal(identifierCount, await db.RecordingIdentifiers.CountAsync());
        Assert.All(await db.ProviderTrackIdentities.Where(item =>
                item.VerificationMethod == "source-snapshot-hash").ToArrayAsync(),
            item => Assert.Equal(provider.CanonicalRecordingId, item.CanonicalRecordingId));
    }

    [Fact]
    public async Task Concurrent_external_rematches_coalesce_identity_and_decision_writes()
    {
        var sourceHash = Hash("concurrent-external-source");
        var snapshotIds = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var payload = """
            {"Title":"Concurrent external","Artist":"Artist","Album":"Album","DurationMilliseconds":180000}
            """;
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            setup.ExternalMetadataSnapshots.AddRange(snapshotIds.Select((id, index) =>
                new ExternalMetadataSnapshotRecord
                {
                    Id = id,
                    OwnerUserId = _user,
                    ProviderAccountId = _account,
                    BackendInstanceId = "backend",
                    BackendPrincipalId = "principal",
                    Protocol = "jellyfin",
                    ProviderId = "fixture",
                    ResourceKind = "track",
                    ExternalIdHash = sourceHash,
                    SnapshotVersion = index + 1,
                    ProviderRevision = $"concurrent-{index + 1}",
                    PayloadJson = payload,
                    PayloadSha256 = Hash(payload),
                    CorrelationId = "concurrent-external",
                    RetrievedAt = _now
                }));
            await setup.SaveChangesAsync();
        }

        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming))
            .Returns(["apple-download"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["apple-download"]);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Download))
            .Returns(["apple-download"]);
        const int rematches = 8;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var joined = 0;
        // Rematches of one snapshot share a single in-flight run. Searching stays blocked until
        // every caller has joined, so none can arrive after a run finished and start another.
        void ReleaseWhenAllJoined()
        {
            if (Volatile.Read(ref entered) >= snapshotIds.Length && Volatile.Read(ref joined) == rematches)
                release.TrySetResult();
        }
        gateway.Setup(item => item.SearchMatchingSongsAsync(
                It.IsAny<ProtocolExecutionContext>(), "Concurrent external", 15))
            .Returns(async () =>
            {
                Interlocked.Increment(ref entered);
                ReleaseWhenAllJoined();
                await release.Task;
                return new MatchingSongSearchResult(
                [
                    new Song
                    {
                        ExternalProvider = "apple-download",
                        ExternalId = "apple-concurrent",
                        Title = "Concurrent external",
                        Artist = "Artist",
                        Album = "Album",
                        Duration = 180
                    }
                ], []);
            });
        var overlap = new ConcurrentIdentityLookup(Hash("apple-concurrent"));
        var concurrentFactory = new DbFactory(new DbContextOptionsBuilder<AllstarrDbContext>(_database.Options)
            .AddInterceptors(overlap).Options);
        var matcher = new TrackMatchDecisionEngine();
        var trackMatches = new TrackMatchCommandService(
            concurrentFactory,
            matcher,
            new ProviderAccountResolver(_factory),
            new Clock(_now), new TestBackendLibraryAccess(concurrentFactory, "music"),
            new TrackMatchPlayableSearch(
                gateway.Object,
                matcher,
                NullLogger<TrackMatchPlayableSearch>.Instance));

        var results = await Task.WhenAll(Enumerable.Range(0, rematches).Select(async index =>
        {
            var pending = trackMatches.RematchSnapshotAsync(
                Context(),
                snapshotIds[index % snapshotIds.Length],
                $"concurrent-external-{index}",
                "concurrent-policy");
            Interlocked.Increment(ref joined);
            ReleaseWhenAllJoined();
            var result = await pending;
            overlap.ReleaseAfterFirstSave();
            return result;
        }));
        Assert.True(overlap.LookupCount >= 3, "The overlapping lookup must retry against committed identity state.");

        Assert.All(results, result =>
        {
            Assert.True(result.Succeeded);
            Assert.Equal(1, result.DecisionVersion);
        });
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.TrackMatches.CountAsync());
        Assert.Equal(1, await verify.ProviderTrackIdentities.CountAsync(item =>
            item.Scope == ProviderIdentityScope.Account &&
            item.ExternalIdHash == sourceHash));
        Assert.Equal(1, await verify.ProviderTrackIdentities.CountAsync(item =>
            item.Scope == ProviderIdentityScope.Catalog &&
            item.ProviderId == "apple-musickit" &&
            item.ExternalIdHash == Hash("apple-concurrent")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DestinationEditDuringBackendWriteKeepsTheNewSelectionAndRetiresTheStaleRun(bool writeFails)
    {
        _source.Snapshot = Snapshot("destination-race", Entry(0, "one", "source-1", "One"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _target.WriteStarted = started;
        _target.WriteBlock = released.Task;
        if (writeFails)
        {
            _target.WriteStatus = BackendPlaylistTargetStatus.BackendFailure;
            _target.RecoveryPlaylistId = "stale-created-target";
            _target.FailedWriteMembers = ["local-1"];
        }
        var run = _service.RunAsync(Context(), new(_link, 1045));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var persistence = new PlaylistPersistenceService(_factory, new ProviderAccountResolver(_factory),
                new Clock(_now), Mock.Of<ITrackMatchRepository>(), new TestBackendLibraryAccess(_factory, "music"));
            var link = await persistence.GetLinkAsync(Context(), _link);
            await persistence.UpdateLinkAsync(Context(), _link, new PlaylistLinkUpdate(link.Revision,
                PlaylistLinkMode.Hybrid, PlaylistMaterializationMode.Reconcile, link.RuleVersion, link.PolicyVersion,
                null, "new-selection", true, true, true, true, true));
        }
        finally { released.TrySetResult(); }
        var result = await run;
        Assert.Equal(PlaylistSyncState.Conflicted, result.State);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal("new-selection", (await verify.PlaylistLinks.SingleAsync()).TargetPlaylistId);
        Assert.Empty(await verify.PlaylistTargetMemberships.Where(item => item.Active || item.RemovalConfirmedAt == null).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingDestinationNeverTransfersOwnershipFromTheOldPlaylist(bool inactiveRemovalPending)
    {
        _source.Snapshot = Snapshot("owned-original", Entry(0, "one", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 1041));
        if (inactiveRemovalPending)
        {
            await using var pending = await _factory.CreateDbContextAsync();
            var membership = await pending.PlaylistTargetMemberships.SingleAsync();
            membership.Active = false;
            membership.RemovalConfirmedAt = null;
            await pending.SaveChangesAsync();
        }
        var persistence = new PlaylistPersistenceService(_factory, new ProviderAccountResolver(_factory),
            new Clock(_now), Mock.Of<ITrackMatchRepository>(), new TestBackendLibraryAccess(_factory, "music"));
        var link = await persistence.GetLinkAsync(Context(), _link);
        await persistence.UpdateLinkAsync(Context(), _link, new PlaylistLinkUpdate(link.Revision,
            PlaylistLinkMode.Hybrid, PlaylistMaterializationMode.Reconcile, link.RuleVersion, link.PolicyVersion,
            null, "chosen-existing", true, true, true, true, true));
        _target.Seed("chosen-existing", ["local-1"]);
        _source.Snapshot = Snapshot("empty-source-new-target");
        await ConfirmEmptySourceAsync();

        await _service.RunAsync(Context(), new(_link, 1042));

        Assert.Empty(_target.LastWrite!.SyncOwnedBackendItemIds);
        var after = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "chosen-existing", default);
        Assert.Equal(["local-1"], after.Value!.Members.Select(item => item.BackendItemId));
    }

    [Theory]
    [InlineData(PlaylistImportMode.OneTime)]
    [InlineData(PlaylistImportMode.Linked)]
    public async Task NewDestinationCreatesOnceWithoutAdoptingASameNamedPlaylist(PlaylistImportMode mode)
    {
        await SetLink(importMode: mode);
        _target.Seed("someone-elses-playlist", ["manual"]);
        _target.FindSeededPlaylist = true;
        _source.Snapshot = Snapshot("new-target", Entry(0, "one", "source-1", "One"));

        await _service.RunAsync(Context(), new(_link, 1031));
        Assert.Null(_target.LastWrite!.BackendPlaylistId);
        Assert.Equal(0, _target.FindCalls);
        await _service.RunAsync(Context(), new(_link, 1032));
        Assert.Equal("target-created", _target.LastWrite!.BackendPlaylistId);
        Assert.Equal(BackendPlaylistWriteMode.Reconcile, _target.LastWrite.Mode);
        Assert.Equal(0, _target.FindCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Lane", "ReleaseCritical")]
    public async Task MembershipRemovalUpgradeConfirmsOnlyLegacyInactiveRemovals(bool confirmationMigrationAlreadyApplied)
    {
        _source.Snapshot = Snapshot("legacy-owned",
            Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 1050));
        await using var db = await _factory.CreateDbContextAsync();
        var membership = await db.PlaylistTargetMemberships.SingleAsync(item => item.TargetEntryId == "local-1");
        membership.Active = false;
        await db.SaveChangesAsync();
        await db.GetService<IMigrator>().MigrateAsync(confirmationMigrationAlreadyApplied
            ? "20261014162517_PreservePlaylistDestinationMode"
            : "20261010083000_CancelLegacyRematchJobs");
        await db.Database.MigrateAsync();
        db.ChangeTracker.Clear();
        var migrated = await db.PlaylistTargetMemberships.SingleAsync(item => item.TargetEntryId == "local-1");
        Assert.Equal(membership.Id, migrated.Id);
        Assert.Equal("local-1", migrated.TargetEntryId);
        Assert.False(migrated.Active);
        Assert.Equal(membership.UpdatedAt, migrated.RemovalConfirmedAt);
        var active = await db.PlaylistTargetMemberships.SingleAsync(item => item.TargetEntryId == "local-2");
        Assert.True(active.Active);
        Assert.Null(active.RemovalConfirmedAt);
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task RemovalBackfillPreservesActiveAndAlreadyConfirmedMemberships()
    {
        _source.Snapshot = Snapshot("confirmed-owned",
            Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 1060));
        await using var db = await _factory.CreateDbContextAsync();
        await db.GetService<IMigrator>().MigrateAsync("20261014170945_PublicPlaylistSources");
        var confirmed = await db.PlaylistTargetMemberships.SingleAsync(item => item.TargetEntryId == "local-1");
        confirmed.Active = false;
        confirmed.RemovalConfirmedAt = _now.AddMinutes(-5);
        await db.SaveChangesAsync();
        await db.Database.MigrateAsync();
        db.ChangeTracker.Clear();
        var preserved = await db.PlaylistTargetMemberships.SingleAsync(item => item.Id == confirmed.Id);
        Assert.Equal(confirmed.UpdatedAt, preserved.UpdatedAt);
        Assert.Equal(confirmed.RemovalConfirmedAt, preserved.RemovalConfirmedAt);
        var active = await db.PlaylistTargetMemberships.SingleAsync(item => item.TargetEntryId == "local-2");
        Assert.True(active.Active);
        Assert.Null(active.RemovalConfirmedAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Lane", "ReleaseCritical")]
    public async Task UpgradeKeepsAManuallyReaddedFormerSyncSongUnlessTheSourceListsIt(bool sourceStillContainsSong, bool confirmationMigrationAlreadyApplied)
    {
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            (await setup.PlaylistLinks.SingleAsync()).MirrorStaleEntries = true;
            await setup.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("before-upgrade-owned", Entry(0, "one", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 1061));
        _source.Snapshot = Snapshot("before-upgrade-removed");
        await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1062));
        await using (var upgrade = await _factory.CreateDbContextAsync())
        {
            Assert.False((await upgrade.PlaylistTargetMemberships.SingleAsync()).Active);
            await upgrade.GetService<IMigrator>().MigrateAsync(confirmationMigrationAlreadyApplied
                ? "20261014162517_PreservePlaylistDestinationMode"
                : "20261010083000_CancelLegacyRematchJobs");
            if (confirmationMigrationAlreadyApplied)
                await upgrade.Database.ExecuteSqlRawAsync("UPDATE playlist_target_memberships SET RemovalConfirmedAt = NULL WHERE Active = 0");
            _target.Seed("target-created", ["local-1"]);
            await upgrade.Database.MigrateAsync();
        }

        _source.Snapshot = sourceStillContainsSong
            ? Snapshot("after-upgrade-present", Entry(0, "one-again", "source-1", "One"))
            : Snapshot("after-upgrade-absent");
        await _service.RunAsync(Context(), new(_link, 1063));
        Assert.Empty(_target.LastWrite!.SyncOwnedBackendItemIds);
        await using (var verify = await _factory.CreateDbContextAsync())
            Assert.Equal(sourceStillContainsSong ? 1 : 0, await verify.PlaylistTargetMemberships.CountAsync(item => item.Active));
        var after = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "target-created", default);
        Assert.Equal(["local-1"], after.Value!.Members.Select(item => item.BackendItemId));

        // Once the source lists the song again the sync owns it, so it follows the source out; otherwise it stays.
        _source.Snapshot = Snapshot("after-upgrade-source-removed");
        if (sourceStillContainsSong) await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1064));
        Assert.Equal(sourceStillContainsSong ? new[] { "local-1" } : [], _target.LastWrite!.SyncOwnedBackendItemIds);
        var final = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "target-created", default);
        Assert.Equal(sourceStillContainsSong ? [] : new[] { "local-1" }, final.Value!.Members.Select(item => item.BackendItemId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedBackendRemovalKeepsOwnershipAndRetriesEvenIfPreviouslyInactive(bool previouslyInactive)
    {
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            (await setup.PlaylistLinks.SingleAsync()).MirrorStaleEntries = true;
            await setup.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("removal-owned", Entry(0, "one", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 1051));
        if (previouslyInactive)
        {
            await using var setup = await _factory.CreateDbContextAsync();
            (await setup.PlaylistTargetMemberships.SingleAsync()).Active = false;
            await setup.SaveChangesAsync();
        }
        _target.IgnoreRemovals = true;
        _source.Snapshot = Snapshot("removal-failed");
        await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1052));
        Assert.Equal(["local-1"], _target.LastWrite!.SyncOwnedBackendItemIds);
        await using (var verify = await _factory.CreateDbContextAsync())
            Assert.True((await verify.PlaylistTargetMemberships.SingleAsync()).Active);

        _target.IgnoreRemovals = false;
        await _service.RunAsync(Context(), new(_link, 1053));
        Assert.Equal(["local-1"], _target.LastWrite!.SyncOwnedBackendItemIds);
        var after = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "target-created", default);
        Assert.Empty(after.Value!.Members);
        await using var final = await _factory.CreateDbContextAsync();
        var removed = await final.PlaylistTargetMemberships.SingleAsync();
        Assert.False(removed.Active);
        Assert.NotNull(removed.RemovalConfirmedAt);
    }

    [Fact]
    public async Task SyncReclaimsASongReaddedByHandOnceTheSourceListsItAgain()
    {
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            (await setup.PlaylistLinks.SingleAsync()).MirrorStaleEntries = true;
            await setup.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot("first-owned", Entry(0, "one", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 1011));
        _source.Snapshot = Snapshot("remove-owned");
        await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1012));
        _target.Seed("target-created", ["local-1"]);
        _source.Snapshot = Snapshot("manual-reappears", Entry(0, "one-again", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 1013));
        await using (var verify = await _factory.CreateDbContextAsync())
            Assert.Equal("local-1", Assert.Single(await verify.PlaylistTargetMemberships.Where(item => item.Active).ToListAsync()).TargetEntryId);
        _source.Snapshot = Snapshot("remove-source-again");
        await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1014));
        var after = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "target-created", default);
        Assert.Empty(after.Value!.Members);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AccountlessMaterializationJobOnlyReplaysAFrozenOneTimeImport(bool oneTime, bool imported)
    {
        if (oneTime) await SetLink(importMode: PlaylistImportMode.OneTime);
        _source.Snapshot = Snapshot("frozen-job", Entry(0, "one", "source-1", "One"));
        if (imported) await _service.RunAsync(Context(), new(_link, 1021));
        if (oneTime)
        {
            await using var setup = await _factory.CreateDbContextAsync();
            (await setup.ProviderAccounts.SingleAsync()).Enabled = false;
            await setup.SaveChangesAsync();
        }
        _source.FailureCode = "source-must-not-be-read";
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), new Clock(_now));
        await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "frozen-replay", new(_link, 1022), _user));
        var claim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("frozen-worker"));
        var completion = await new PlaylistMaterializationJobHandler(_factory, _service, new Clock(_now))
            .ExecuteAsync(new DurableJobExecutionContext(claim, EmptyServices.Instance), default);
        Assert.Equal(oneTime && imported ? DurableJobCompletionKind.Succeeded : DurableJobCompletionKind.Failed, completion.Kind);
        Assert.Equal(imported ? 1 : 0, _source.CollectCalls);
        Assert.Equal(imported ? oneTime ? 2 : 1 : 0, _target.WriteCalls);
    }

    [Fact]
    public async Task SyncClaimsAPreexistingSourceSongButNeverAManualOne()
    {
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var link = await setup.PlaylistLinks.SingleAsync();
            link.TargetPlaylistId = "existing";
            link.MirrorStaleEntries = true;
            await setup.SaveChangesAsync();
        }
        _target.Seed("existing", ["manual", "local-1"]);
        _source.Snapshot = Snapshot("with-both",
            Entry(0, "first", "source-1", "One"), Entry(1, "second", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 1001));
        var synced = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "existing", default);
        Assert.Equal(["local-1", "local-2", "manual"], synced.Value!.Members.Select(item => item.BackendItemId));
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var owned = await verify.PlaylistTargetMemberships.Where(item => item.Active).ToListAsync();
            Assert.Equal(["local-1", "local-2"], owned.Select(item => item.TargetEntryId).Order());
        }

        _source.Snapshot = Snapshot("removed-both");
        await ConfirmEmptySourceAsync();
        await _service.RunAsync(Context(), new(_link, 1002));

        Assert.Equal(["local-1", "local-2"], _target.LastWrite!.SyncOwnedBackendItemIds.Order());
        var after = await _target.ReadAsync(new BackendPlaylistTargetContext("backend", "principal"), "existing", default);
        Assert.Equal(["manual"], after.Value!.Members.Select(item => item.BackendItemId));
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Empty(await final.PlaylistTargetMemberships.Where(item => item.Active).ToListAsync());
    }

    [Fact]
    public async Task Reconcile_writes_order_records_skips_propagates_credential_and_same_generation_is_idempotent()
    {
        _source.Snapshot = Snapshot("revision-reconcile", Entry(0, "entry-0", "source-2", "Two"), Entry(1, "entry-1", "source-1", "One"), Entry(2, "entry-2", "missing", "Missing"));

        var first = await _service.RunAsync(Context(), new(_link, 7));
        var retry = await _service.RunAsync(Context(), new(_link, 7));

        Assert.True(first.BackendWriteAttempted);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, first.State);
        Assert.Equal(["local-2", "local-1"], _target.LastWrite!.OrderedBackendItemIds);
        Assert.Equal(BackendPlaylistWriteMode.Reconcile, _target.LastWrite.Mode);
        Assert.Equal(_credential.ToString(), _target.Contexts.Last().CredentialReference);
        Assert.Equal("backend", _target.Contexts.Last().BackendInstanceId);
        Assert.True(retry.ReusedRun);
        Assert.False(retry.BackendWriteAttempted);
        Assert.Equal(first.RunId, retry.RunId);
        Assert.Equal(1, _target.WriteCalls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.PlaylistSyncRuns.ToListAsync());
        Assert.Equal(3, await db.PlaylistSyncEntryResults.CountAsync());
        Assert.Equal(2, await db.PlaylistTargetMemberships.CountAsync(item => item.Active));
        Assert.Equal("target-created", (await db.PlaylistLinks.SingleAsync()).TargetPlaylistId);
        var run = await db.PlaylistSyncRuns.SingleAsync();
        Assert.Equal(2, run.PlannedTargetTrackCount);
        Assert.Equal(360_000, run.PlannedTargetDurationMilliseconds);
        Assert.Equal(2, run.VerifiedTargetTrackCount);
        Assert.Equal(360_000, run.VerifiedTargetDurationMilliseconds);
        Assert.Equal("verified", run.VerificationCode);
        Assert.Equal(_now, run.VerifiedAt);
    }

    [Fact]
    public async Task OneTimeImport_ReusesPublishedSnapshotWithoutReadingSourceAgain()
    {
        await SetLink(importMode: PlaylistImportMode.OneTime);
        _target.CanWriteArtwork = true;
        _source.Snapshot = Snapshot(
            "revision-imported",
            Entry(0, "entry-imported", "source-1", "One"));

        var imported = await _service.RunAsync(Context(), new(_link, 51));
        Assert.Equal(1, _source.CollectCalls);
        Assert.Equal(1, _source.ArtworkCalls);
        Assert.Equal("One", Assert.Single(imported.Plan.Entries).SourceMetadata?.Title);
        var frozenSnapshotId = imported.Plan.SourceSnapshotId;
        var laterSnapshotId = Guid.CreateVersion7();
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            seed.PlaylistSourceSnapshots.Add(new PlaylistSourceSnapshotRecord
            {
                Id = laterSnapshotId,
                OwnerUserId = _user,
                PlaylistLinkId = _link,
                ProviderAccountId = _account,
                SnapshotVersion = 2,
                ProviderRevision = "revision-later",
                Name = "Later snapshot",
                PayloadSha256 = Hash("later-snapshot"),
                CorrelationId = "later-snapshot",
                RetrievedAt = _now.AddMinutes(1),
                PublishedAt = _now.AddMinutes(1)
            });
            await seed.SaveChangesAsync();
        }

        _source.Snapshot = Snapshot(
            "revision-ignored",
            Entry(0, "entry-ignored", "source-2", "Two"));
        _source.FailureCode = "source-must-not-be-read";

        var overrideError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RunAsync(Context(), new(_link, 52, SourceSnapshotId: laterSnapshotId)));
        Assert.Contains("first published snapshot", overrideError.Message, StringComparison.Ordinal);

        var rebuilt = await _service.RunAsync(Context(), new(_link, 53));

        Assert.Equal(1, _source.CollectCalls);
        Assert.Equal(1, _source.ArtworkCalls);
        Assert.Equal(frozenSnapshotId, rebuilt.Plan.SourceSnapshotId);
        Assert.Equal("One", Assert.Single(rebuilt.Plan.Entries).SourceMetadata?.Title);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RefreshAsync(Context(), _link));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await db.PlaylistSourceSnapshots.CountAsync());
    }

    [Fact]
    public async Task Materialization_count_drift_is_persisted_and_actionable()
    {
        _target.ReportedTrackCountAdjustment = 1;
        _source.Snapshot = Snapshot(
            "revision-drift",
            Entry(0, "entry-drift", "source-1", "One"));

        var result = await _service.RunAsync(Context(), new(_link, 8));

        Assert.Equal(PlaylistSyncState.PartiallySucceeded, result.State);
        Assert.Equal("count_mismatch", result.ErrorCode);
        await using var db = await _factory.CreateDbContextAsync();
        var run = await db.PlaylistSyncRuns.SingleAsync();
        Assert.Equal(1, run.PlannedTargetTrackCount);
        Assert.Equal(2, run.VerifiedTargetTrackCount);
        Assert.Equal("count_mismatch", run.VerificationCode);
    }

    [Fact]
    public async Task Materialization_duration_drift_is_persisted_and_actionable()
    {
        _target.ReportedDurationAdjustmentMilliseconds = 5_000;
        _source.Snapshot = Snapshot(
            "revision-duration-drift",
            Entry(0, "entry-duration-drift", "source-1", "One"));

        var result = await _service.RunAsync(Context(), new(_link, 9));

        Assert.Equal(PlaylistSyncState.PartiallySucceeded, result.State);
        Assert.Equal("duration_mismatch", result.ErrorCode);
        await using var db = await _factory.CreateDbContextAsync();
        var run = await db.PlaylistSyncRuns.SingleAsync();
        Assert.Equal(180_000, run.PlannedTargetDurationMilliseconds);
        Assert.Equal(185_000, run.VerifiedTargetDurationMilliseconds);
        Assert.Equal("duration_mismatch", run.VerificationCode);
    }

    [Fact]
    public async Task Materialization_verification_read_failure_is_persisted_without_hiding_the_write()
    {
        _target.ReadStatus = BackendPlaylistTargetStatus.BackendFailure;
        _target.ErrorCode = "verification_unavailable";
        _source.Snapshot = Snapshot(
            "revision-verification-read",
            Entry(0, "entry-verification-read", "source-1", "One"));

        var result = await _service.RunAsync(Context(), new(_link, 10));

        Assert.True(result.BackendWriteAttempted);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, result.State);
        Assert.Equal("verification_read_verification_unavailable", result.ErrorCode);
        await using var db = await _factory.CreateDbContextAsync();
        var run = await db.PlaylistSyncRuns.SingleAsync();
        Assert.Equal("verification_read_verification_unavailable", run.VerificationCode);
        Assert.Null(run.VerifiedTargetTrackCount);
        Assert.Null(run.VerifiedTargetDurationMilliseconds);
    }

    [Fact]
    public async Task Recreate_and_target_conflicts_are_recorded_with_correct_attempt_accounting()
    {
        await SetLink(materialization: PlaylistMaterializationMode.Recreate);
        _source.Snapshot = Snapshot("revision-recreate", Entry(0, "entry-0", "source-1", "One"));
        var recreate = await _service.RunAsync(Context(), new(_link, 1));
        Assert.Equal(BackendPlaylistWriteMode.Recreate, _target.LastWrite!.Mode);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, recreate.State);

        _source.Snapshot = Snapshot("revision-conflict", Entry(0, "entry-0b", "source-1", "One"));
        _target.WriteStatus = BackendPlaylistTargetStatus.Conflict;
        _target.ErrorCode = "target_changed";
        var conflict = await _service.RunAsync(Context(), new(_link, 2));
        Assert.True(conflict.BackendWriteAttempted);
        Assert.Equal(PlaylistSyncState.Conflicted, conflict.State);
        Assert.Equal("target_changed", conflict.ErrorCode);

        _target.WriteStatus = BackendPlaylistTargetStatus.Success;
        _target.ReadStatus = BackendPlaylistTargetStatus.BackendFailure;
        _target.ErrorCode = "read_failed";
        var readFailure = await _service.RunAsync(Context(), new(_link, 3));
        Assert.False(readFailure.BackendWriteAttempted);
        Assert.Equal(PlaylistSyncState.Failed, readFailure.State);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(3, await db.PlaylistSyncRuns.CountAsync());
        Assert.Equal([PlaylistSyncState.PartiallySucceeded, PlaylistSyncState.Conflicted, PlaylistSyncState.Failed],
            await db.PlaylistSyncRuns.OrderBy(item => item.Generation).Select(item => item.State).ToListAsync());
    }

    [Fact]
    public async Task Foreign_owner_cannot_load_link_or_snapshot_and_no_target_call_occurs()
    {
        _source.Snapshot = Snapshot("revision-scope", Entry(0, "entry-0", "source-1", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        var foreignUser = Guid.CreateVersion7();
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            setup.Users.Add(new UserRecord
            {
                Id = foreignUser,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "foreign",
                DisplayName = "Foreign",
                Enabled = true,
                CreatedAt = _now,
                UpdatedAt = _now,
                LastSeenAt = _now
            });
            await setup.SaveChangesAsync();
        }
        var foreign = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "foreign",
            new AllstarrPrincipal(foreignUser, "jellyfin", "backend", "foreign", "Foreign", false),
            "foreign-correlation", _now.AddMinutes(2), default);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.RunAsync(foreign, new(_link, 1, refresh.SnapshotId)));
        Assert.Equal(0, _target.TotalCalls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.PlaylistSyncRuns.ToListAsync());
    }

    [Fact]
    public async Task Artwork_is_ephemeral_and_resolution_failure_does_not_block_membership()
    {
        _target.CanWriteArtwork = true;
        _source.Artwork = ProviderOutcome<ProviderPlaylistArtwork>.Success(
            new ProviderPlaylistArtwork([9, 8, 7], "image/webp"));
        _source.Snapshot = Snapshot("revision-art", Entry(0, "entry-art", "source-1", "One"));

        var success = await _service.RunAsync(Context(), new(_link, 41));

        Assert.Equal([9, 8, 7], _target.LastWrite!.Metadata.Artwork);
        Assert.Equal("image/webp", _target.LastWrite.Metadata.ArtworkContentType);
        Assert.Equal(PlaylistSyncState.Succeeded, success.State);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.DoesNotContain("CQgH", string.Join('|', await db.PlaylistSyncRuns.Select(item => item.ConflictCode).ToListAsync()));
        }

        _source.Artwork = ProviderOutcome<ProviderPlaylistArtwork>.Failure(
            new ProviderError(ProviderErrorKind.TransientFailure));
        _source.Snapshot = Snapshot("revision-art-failure", Entry(0, "entry-art-2", "source-1", "One"));
        var degraded = await _service.RunAsync(Context(), new(_link, 42));

        Assert.True(degraded.BackendWriteAttempted);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, degraded.State);
        Assert.Equal("artwork_transientfailure", degraded.ErrorCode);
        Assert.Null(_target.LastWrite!.Metadata.Artwork);
        Assert.Equal(["local-1"], _target.LastWrite.OrderedBackendItemIds);
    }

    [Fact]
    public async Task Durable_projection_reads_latest_generation_metrics_and_receipt()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var local = await db.LibraryTracks.SingleAsync(item => item.Id == _trackOne);
            local.DurationMilliseconds = 200_000;
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot(
            "revision-projection",
            Entry(0, "entry-projection-1", "source-1", "One") with { DurationMilliseconds = 200_000 },
            Entry(1, "entry-projection-2", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 73));

        var reader = new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"));
        var projection = await reader.ReadByNameAsync(_user, "Provider Mix");
        var projectionByLink = await reader.ReadByLinkIdAsync(null, _link);

        Assert.NotNull(projection);
        Assert.NotNull(projectionByLink);
        Assert.Equal(projection.SnapshotId, projectionByLink.SnapshotId);
        Assert.Equal(2, projectionByLink.LocalCount);
        Assert.Equal(2, projection.Entries.Count);
        Assert.Equal(2, projection.LocalCount);
        Assert.Equal(0, projection.MissingCount);
        Assert.Equal(380000, projection.DurationMilliseconds);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, projection.SyncState);
        Assert.Equal(_now, projection.CompletedAt);
        Assert.Equal(2, projection.PlannedTargetTrackCount);
        Assert.Equal(380_000, projection.PlannedTargetDurationMilliseconds);
        Assert.Equal(2, projection.VerifiedTargetTrackCount);
        Assert.Equal(360_000, projection.VerifiedTargetDurationMilliseconds);
        Assert.Equal("duration_mismatch", projection.VerificationCode);
        Assert.Equal(_now, projection.VerifiedAt);
        Assert.All(projection.Entries, item =>
        {
            Assert.NotNull(item.BackendItemId);
            Assert.Equal("jellyfin", item.DurationProvenance);
            Assert.Equal(_now, item.DurationRetrievedAt);
        });

        _source.Snapshot = Snapshot(
            "revision-after-sync",
            Entry(0, "entry-after-sync", "source-1", "One"));
        await _service.RefreshAsync(Context(), _link);
        var refreshed = await reader.ReadByLinkIdAsync(_user, _link);
        Assert.Equal(_now, refreshed!.CompletedAt);
        Assert.Equal(_now, refreshed.LastMatchedAt);
    }

    [Fact]
    public async Task Duplicate_provider_track_rows_keep_their_own_raw_metadata_provenance()
    {
        _source.Snapshot = Snapshot(
            "duplicate-provenance",
            Entry(0, "duplicate-entry-0", "same-provider-track", "First metadata"),
            Entry(1, "duplicate-entry-1", "same-provider-track", "Second metadata"));

        var result = await _service.RefreshAsync(Context(), _link);

        await using var db = await _factory.CreateDbContextAsync();
        var entries = await db.PlaylistSourceEntries.AsNoTracking()
            .Where(item => item.PlaylistSourceSnapshotId == result.SnapshotId)
            .OrderBy(item => item.SourcePosition)
            .ToListAsync();
        var externalIds = entries.Select(item => item.ExternalMetadataSnapshotId).ToArray();
        var externals = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => externalIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id);

        Assert.Equal(2, entries.Count);
        Assert.NotEqual(entries[0].ExternalMetadataSnapshotId, entries[1].ExternalMetadataSnapshotId);
        Assert.Contains("First metadata", externals[entries[0].ExternalMetadataSnapshotId].PayloadJson);
        Assert.Contains("Second metadata", externals[entries[1].ExternalMetadataSnapshotId].PayloadJson);
        Assert.All(externals.Values, item => Assert.Equal(Hash("same-provider-track"), item.ExternalIdHash));
    }

    [Fact]
    public async Task Durable_projection_classifies_each_source_row_once()
    {
        var externalCanonical = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new CanonicalRecordingRecord
            {
                Id = externalCanonical,
                CreatedByUserId = _user,
                CreatedAt = _now,
                UpdatedAt = _now
            });
            var externalIdentity = ProviderIdentity("source-external");
            externalIdentity.CanonicalRecordingId = externalCanonical;
            var qobuzIdentity = ProviderIdentity("qobuz-external");
            qobuzIdentity.CanonicalRecordingId = externalCanonical;
            qobuzIdentity.ProviderId = "qobuz";
            qobuzIdentity.ExternalIdHash = Hash(qobuzIdentity.ExternalId);
            var deezerIdentity = ProviderIdentity("deezer-external");
            deezerIdentity.CanonicalRecordingId = externalCanonical;
            deezerIdentity.ProviderId = "deezer";
            deezerIdentity.ExternalIdHash = Hash(deezerIdentity.ExternalId);
            deezerIdentity.Verification = ProviderIdentityVerification.Pinned;
            db.ProviderTrackIdentities.AddRange(externalIdentity, qobuzIdentity, deezerIdentity);
            await db.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot(
            "revision-classification",
            Entry(0, "entry-local", "source-1", "One"),
            Entry(1, "entry-external", "source-external", "External"),
            Entry(2, "entry-unmatched", "source-unmatched", "Missing") with
            {
                DurationMilliseconds = null
            });
        await SetLink(mode: PlaylistLinkMode.Virtual);
        await _service.RefreshAsync(Context(), _link);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var external = await db.ExternalMetadataSnapshots.SingleAsync(item => item.ExternalIdHash == Hash("source-external"));
            var pin = Override(external.Id, ManualOverrideDecision.Pin, null);
            pin.TargetProviderId = "deezer";
            pin.TargetExternalId = "deezer-external";
            db.ManualTrackOverrides.Add(pin);
            await db.SaveChangesAsync();
        }

        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming))
            .Returns(["deezer"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer", "qobuz"]);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Download))
            .Returns(["qobuz"]);
        var projection = await new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"), gateway.Object)
            .ReadByNameAsync(_user, "Provider Mix");

        Assert.NotNull(projection);
        Assert.Equal(3, projection.TotalCount);
        Assert.Equal(1, projection.LocalCount);
        Assert.Equal(1, projection.ExternalCount);
        Assert.Equal(1, projection.MissingCount);
        Assert.Equal(projection.TotalCount,
            projection.LocalCount + projection.ExternalCount + projection.MissingCount);
        Assert.Equal(1, projection.UnknownDurationCount);
        Assert.Equal(360_000, projection.DurationMilliseconds);
        Assert.Equal(["local", "external", "unmatched"],
            projection.Entries.Select(item => item.RouteKind));
        Assert.Equal(TrackMatchState.Pinned, projection.Entries[1].MatchState);
        Assert.Equal("deezer", projection.Entries[1].RouteProviderId);
        Assert.Equal(["deezer", "qobuz"],
            projection.Entries[1].ProviderRoutes.Select(item => item.ProviderId));
        var virtualization = new PlaylistVirtualizationService(
            _factory, new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"), gateway.Object), new TestBackendLibraryAccess(_factory, "music"));
        var virtualPlaylist = await virtualization.ReadAsync(
            Context(), PlaylistVirtualizationService.CreateProtocolId(_link));
        var sourceAlias = await virtualization.ReadBySourceAsync(
            Context(), "fixture", "playlist");
        Assert.Equal(projection.TotalCount, virtualPlaylist!.Tracks.Count);
        Assert.Equal(virtualPlaylist.ProtocolId, sourceAlias!.ProtocolId);
        Assert.Equal(virtualPlaylist.Tracks.Count, sourceAlias.Tracks.Count);
        var localTrack = virtualPlaylist.Tracks.Single(item => item.SourcePosition == 0);
        var externalTrack = virtualPlaylist.Tracks.Single(item => item.SourcePosition == 1);
        var unresolvedTrack = virtualPlaylist.Tracks.Single(item => item.SourcePosition == 2);
        Assert.Equal(TrackRouteKind.Local, localTrack.RouteKind);
        Assert.Equal("fixture", localTrack.SourceProviderId);
        Assert.Equal("source-1", localTrack.SourceExternalId);
        Assert.Null(localTrack.RouteProviderId);
        Assert.Null(localTrack.RouteExternalId);
        Assert.Equal(TrackRouteKind.External, externalTrack.RouteKind);
        Assert.Equal("ext-deezer-song-deezer-external", externalTrack.BackendItemId);
        Assert.Equal("fixture", externalTrack.SourceProviderId);
        Assert.Equal("source-external", externalTrack.SourceExternalId);
        Assert.Equal("deezer", externalTrack.RouteProviderId);
        Assert.Equal("deezer-external", externalTrack.RouteExternalId);
        Assert.Equal(TrackRouteKind.Unresolved, unresolvedTrack.RouteKind);
        Assert.StartsWith(PlaylistVirtualizationService.UnresolvedItemPrefix,
            unresolvedTrack.BackendItemId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Projection_ChoosesAccessibleCanonicalCopyThenFallsBackWhenAccessIsRemoved()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot("permissions", Entry(0, "entry", "source-1", "One"));
        await _service.RefreshAsync(Context(), _link);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var original = await db.LibraryTracks.SingleAsync(item => item.Id == _trackOne);
            original.CanonicalRecordingId = _canonical;
            foreach (var id in new[] { "copy-z", "copy-a" })
            {
                var copy = Local(Guid.CreateVersion7(), id, "source-1", "Accessible copy");
                copy.BackendLibraryId = "second-library";
                copy.CanonicalRecordingId = _canonical;
                db.LibraryTracks.Add(copy);
            }
            await db.SaveChangesAsync();
        }
        var permissions = new TestBackendLibraryAccess(_factory, "second-library");
        var projections = new DurablePlaylistProjectionReader(_factory, permissions);
        var virtualization = new PlaylistVirtualizationService(_factory, projections, permissions);
        var projected = await projections.ReadByLinkIdAsync(_user, _link);
        var local = Assert.Single(projected!.Entries);
        Assert.Equal("local", local.RouteKind);
        Assert.Equal("copy-a", local.BackendItemId);
        var visible = await virtualization.ReadAsync(Context(), PlaylistVirtualizationService.CreateProtocolId(_link));
        Assert.Equal("copy-a", Assert.Single(visible!.Tracks).BackendItemId);

        permissions.Permissions[_user] = BackendLibraryAccess.Unavailable;
        projected = await projections.ReadByLinkIdAsync(_user, _link);
        var fallback = Assert.Single(projected!.Entries);
        Assert.Equal("external", fallback.RouteKind);
        Assert.Null(fallback.BackendItemId);
        visible = await virtualization.ReadAsync(Context(), PlaylistVirtualizationService.CreateProtocolId(_link));
        var external = Assert.Single(visible!.Tracks);
        Assert.Equal(TrackRouteKind.External, external.RouteKind);
        Assert.Contains(external.BackendItemId, new[] { "ext-fixture-song-source-1", "ext-fixture-song-source-alias" });
        Assert.Equal("One", external.Title);
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task Backend_shared_projection_uses_viewer_routes_and_keeps_source_management_private(ProtocolKind protocol)
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot("shared", Entry(0, "entry", "source-1", "One"));
        await _service.RefreshAsync(Context(), _link);
        var viewer = Guid.CreateVersion7();
        var backendType = protocol.ToString().ToLowerInvariant();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.Add(new UserRecord
            {
                Id = viewer,
                BackendType = backendType,
                BackendInstanceId = "backend",
                BackendPrincipalId = "viewer",
                DisplayName = "Viewer",
                Enabled = true,
                CreatedAt = _now,
                UpdatedAt = _now,
                LastSeenAt = _now
            });
            var link = await db.PlaylistLinks.SingleAsync();
            link.TargetProtocol = backendType;
            link.TargetPlaylistId = "shared-target";
            link.Mode = PlaylistLinkMode.Hybrid;
            await db.SaveChangesAsync();
        }
        var context = new ProtocolExecutionContext(protocol, "backend", "viewer",
            new AllstarrPrincipal(viewer, backendType, "backend", "viewer", "Viewer", false),
            "shared-check", _now.AddMinutes(1), default);
        var access = new TestBackendLibraryAccess(_factory, "music");
        access.Permissions[viewer] = new BackendLibraryAccess(true, []);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        IReadOnlyList<string> routes = ["fixture"];
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderActorContext actor, CancellationToken _) =>
            {
                Assert.Equal(viewer, actor.EffectiveUserId);
                return routes;
            });
        var projections = new DurablePlaylistProjectionReader(_factory, access, gateway.Object);
        var virtualization = new PlaylistVirtualizationService(_factory, projections, access, new FakeTargetResolver(_target));
        var id = PlaylistVirtualizationService.CreateProtocolId(_link);
        _target.ReadStatus = BackendPlaylistTargetStatus.Unauthorized;
        Assert.Null(await virtualization.ReadAsync(context, id));
        Assert.Empty(await virtualization.ListAsync(context));
        Assert.Null(await virtualization.ReadBySourceAsync(context, "fixture", "playlist"));
        gateway.VerifyNoOtherCalls();

        _target.ReadStatus = BackendPlaylistTargetStatus.Success;
        var shared = await virtualization.ReadAsync(context, id);
        Assert.Equal(TrackRouteKind.External, Assert.Single(shared!.Tracks).RouteKind);
        Assert.Single(await virtualization.ListAsync(context));
        Assert.Equal(id, (await virtualization.ReadBySourceAsync(context, "fixture", "playlist"))!.ProtocolId);
        Assert.All(_target.Contexts, target =>
        {
            Assert.Equal("viewer", target.VerifiedPrincipalId);
            Assert.Null(target.CredentialReference);
        });
        routes = [];
        Assert.Equal(TrackRouteKind.Unresolved, Assert.Single((await virtualization.ReadAsync(context, id))!.Tracks).RouteKind);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.RefreshAsync(context, _link));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            Assert.Equal(_account, link.ProviderAccountId);
            Assert.Equal(_user, link.OwnerUserId);
            link.TargetPlaylistId = " ";
            await db.SaveChangesAsync();
            Assert.Null(await virtualization.ReadAsync(context, id));
            link.TargetPlaylistId = null;
            link.Mode = PlaylistLinkMode.Virtual;
            await db.SaveChangesAsync();
        }
        Assert.Null(await virtualization.ReadAsync(context, id));
        Assert.Empty(await virtualization.ListAsync(context));
        Assert.Null(await virtualization.ReadBySourceAsync(context, "fixture", "playlist"));
    }

    [Fact]
    public async Task Virtualization_reads_are_scoped_and_source_alias_requires_unambiguous_account()
    {
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot(
            "revision-virtualization-scope",
            Entry(0, "entry-virtualization-scope", "source-1", "One"));
        await _service.RefreshAsync(Context(), _link);

        var virtualization = new PlaylistVirtualizationService(
            _factory, new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music")), new TestBackendLibraryAccess(_factory, "music"));
        var protocolId = PlaylistVirtualizationService.CreateProtocolId(_link);
        var visible = await virtualization.ReadAsync(Context(), protocolId);
        Assert.NotNull(visible);
        Assert.Single(await virtualization.ListAsync(Context()));
        Assert.Equal(protocolId,
            (await virtualization.ReadBySourceAsync(Context(), "fixture", "playlist"))!.ProtocolId);

        foreach (var inaccessible in new[]
        {
            ScopedContext(Guid.CreateVersion7(), "backend"),
            ScopedContext(_user, "other-backend"),
            ScopedContext(_user, "backend", "other-principal")
        })
        {
            Assert.Empty(await virtualization.ListAsync(inaccessible));
            Assert.Null(await virtualization.ReadAsync(inaccessible, protocolId));
            Assert.Null(await virtualization.ReadBySourceAsync(inaccessible, "fixture", "playlist"));
        }

        var ambiguousAccount = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = ambiguousAccount,
                OwnerUserId = _user,
                ProviderId = "fixture",
                DisplayName = "Fixture duplicate",
                Enabled = true,
                CreatedAt = _now,
                UpdatedAt = _now
            });
            db.PlaylistLinks.Add(new PlaylistLinkRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _user,
                ProviderAccountId = ambiguousAccount,
                SourceProviderId = "fixture",
                SourcePlaylistId = "playlist",
                SourcePlaylistIdHash = Hash("playlist"),
                TargetProtocol = "jellyfin",
                TargetBackendInstanceId = "backend",
                Mode = PlaylistLinkMode.Virtual,
                MaterializationMode = PlaylistMaterializationMode.Reconcile,
                PreserveManualEntries = true,
                SyncName = true,
                SyncDescription = true,
                SyncArtwork = true,
                RuleVersion = "rules-v1",
                PolicyVersion = "policy-v1",
                CreatedAt = _now.AddMinutes(1),
                UpdatedAt = _now.AddMinutes(1)
            });
            await db.SaveChangesAsync();
        }

        Assert.Null(await virtualization.ReadBySourceAsync(Context(), "fixture", "playlist"));
        Assert.Equal(visible!.LinkId,
            (await virtualization.ReadAsync(Context(), protocolId))!.LinkId);
    }

    [Fact]
    public async Task Durable_projection_keeps_the_published_generation_until_the_next_publish()
    {
        _source.Snapshot = Snapshot(
            "revision-published",
            Entry(0, "entry-published", "source-1", "One"));
        var first = await _service.RefreshAsync(Context(), _link);

        PlaylistSourceSnapshotRecord building;
        PlaylistSourceEntryRecord buildingEntry;
        TrackMatchRecord firstMatch;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var firstEntry = await db.PlaylistSourceEntries
                .SingleAsync(item => item.PlaylistSourceSnapshotId == first.SnapshotId);
            firstMatch = await db.TrackMatches
                .SingleAsync(item => item.Id == firstEntry.PublishedTrackMatchId);
            building = new PlaylistSourceSnapshotRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _user,
                PlaylistLinkId = _link,
                ProviderAccountId = _account,
                SnapshotVersion = first.SnapshotVersion + 1,
                ProviderRevision = "revision-building",
                Name = "Provider Mix",
                Description = "Building",
                ArtworkReferenceKey = "provider-artwork:building",
                PayloadSha256 = Hash("building"),
                CorrelationId = "building",
                RetrievedAt = _now.AddMinutes(1)
            };
            buildingEntry = new PlaylistSourceEntryRecord
            {
                Id = Guid.CreateVersion7(),
                PlaylistSourceSnapshotId = building.Id,
                ExternalMetadataSnapshotId = firstEntry.ExternalMetadataSnapshotId,
                SourcePosition = 0,
                SourceEntryIdHash = Hash("building-entry")
            };
            db.AddRange(building, buildingEntry);
            await db.SaveChangesAsync();
        }
        var rejected = await _trackMatches.RecordDecisionAsync(Context(), new MatchDecisionInput(
            firstMatch.ExternalSnapshotId,
            null,
            firstMatch.CanonicalRecordingId,
            TrackMatchState.Rejected,
            0,
            firstMatch.Threshold,
            firstMatch.DecisionVersion + 1,
            firstMatch.SourceSnapshotVersion,
            firstMatch.LibraryIndexRevision,
            firstMatch.MatcherVersion,
            firstMatch.PolicyVersion,
            "[]",
            "[\"test\"]",
            "[]"));

        var reader = new DurablePlaylistProjectionReader(_factory, new TestBackendLibraryAccess(_factory, "music"));
        var active = await reader.ReadByNameAsync(_user, "Provider Mix");
        Assert.NotNull(active);
        Assert.Equal(first.SnapshotId, active.SnapshotId);
        Assert.True(active.HasNewerSourceGeneration);
        Assert.Equal(building.SnapshotVersion, active.LatestSourceSnapshotVersion);
        Assert.Equal("local", Assert.Single(active.Entries).RouteKind);
        Assert.Equal("provider-artwork:stable:key", active.ArtworkReferenceKey);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var snapshot = await db.PlaylistSourceSnapshots.SingleAsync(item => item.Id == building.Id);
            var entry = await db.PlaylistSourceEntries.SingleAsync(item => item.Id == buildingEntry.Id);
            entry.PublishedTrackMatchId = rejected.Id;
            snapshot.PublishedAt = _now.AddMinutes(2);
            await db.SaveChangesAsync();
        }

        active = await reader.ReadByNameAsync(_user, "Provider Mix");
        Assert.NotNull(active);
        Assert.Equal(building.Id, active.SnapshotId);
        Assert.False(active.HasNewerSourceGeneration);
        var publishedEntry = Assert.Single(active.Entries);
        Assert.Equal("external", publishedEntry.RouteKind);
        Assert.Equal(TrackMatchState.Rejected, publishedEntry.MatchState);
        Assert.Equal("provider-artwork:building", active.ArtworkReferenceKey);
    }

    [Fact]
    public async Task Concurrent_rematch_through_durable_job_survives_connection_restart()
    {
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var local = await setup.LibraryTracks.SingleAsync(item => item.Id == _trackOne);
            local.CanonicalRecordingId = _canonical;
            await setup.SaveChangesAsync();
        }
        _source.Snapshot = Snapshot(
            "revision-job-restart",
            Entry(0, "entry-job-restart", "source-1", "One"));
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(
            _factory,
            options,
            new JobPayloadPolicy(options),
            new Clock(_now));
        var requests = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
                "playlist.materialize",
                "playlist-restart-fixture",
                new(_link, 81),
                _user, ProviderAccountId: _account, Capability: "playlist"))));

        Assert.Single(requests, item => item.Created);
        Assert.Single(requests.Select(item => item.JobId).Distinct());
        var claim = Assert.IsType<DurableJobClaim>(
            await queue.ClaimNextAsync("playlist-restart-worker"));
        var handler = new PlaylistMaterializationJobHandler(
            _factory,
            _service,
            new Clock(_now));
        var completion = await handler.ExecuteAsync(
            new DurableJobExecutionContext(claim, EmptyServices.Instance)
            {
                ReportProgressAsync = (update, token) =>
                    queue.ReportProgressAsync(claim, update, token)
            },
            default);
        await queue.CompleteAsync(claim, completion);

        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        Assert.Equal(1, _target.WriteCalls);
        Guid snapshotId;
        await using (var beforeRestart = await _factory.CreateDbContextAsync())
        {
            snapshotId = await beforeRestart.ExternalMetadataSnapshots
                .Select(item => item.Id)
                .SingleAsync();
        }
        var actor = new TrackMatchActor(_user, false);
        using var rematchGate = new Barrier(8);
        var rematches = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            Task.Factory.StartNew(() =>
            {
                Assert.True(rematchGate.SignalAndWait(TimeSpan.FromSeconds(15)));
                return _trackMatches.RematchSnapshotAsync(actor, snapshotId, $"job-rematch-{index}");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));
        Assert.All(rematches, result =>
        {
            Assert.True(result.Succeeded);
            Assert.Equal(2, result.DecisionVersion);
        });

        var restartedFactory = new DbFactory(_database.Options);
        var projection = await new DurablePlaylistProjectionReader(restartedFactory, new TestBackendLibraryAccess(restartedFactory, "music"))
            .ReadByNameAsync(_user, "Provider Mix");
        Assert.NotNull(projection);
        Assert.Equal(1, projection.TotalCount);
        Assert.Equal(1, projection.LocalCount);
        Assert.Equal(0, projection.ExternalCount);
        Assert.Equal(0, projection.MissingCount);
        Assert.Equal("local", Assert.Single(projection.Entries).RouteKind);

        await using var db = await restartedFactory.CreateDbContextAsync();
        var decisions = await db.TrackMatches
            .OrderBy(item => item.DecisionVersion)
            .ToListAsync();
        Assert.Equal([1, 2], decisions.Select(item => item.DecisionVersion));
        Assert.All(decisions, item => Assert.Equal(_canonical, item.CanonicalRecordingId));
        Assert.Single(await db.CanonicalRecordings.ToListAsync());
        Assert.Single(await db.PlaylistSyncRuns.ToListAsync());
        Assert.Equal(
            DurableJobState.Succeeded,
            (await db.Jobs.SingleAsync()).State);
        Assert.Contains(
            await db.AuditEvents
                .Where(item => item.Category == "job-progress")
                .Select(item => item.Action)
                .ToListAsync(),
            eventType => eventType.Contains("playlist.complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_sync_claims_once_and_failed_claim_retries_with_the_same_run()
    {
        _source.Snapshot = Snapshot(
            "revision-sync-claim",
            Entry(0, "entry-sync-claim", "source-1", "One"));
        var refresh = await _service.RefreshAsync(Context(), _link);
        var request = new PlaylistOrchestrationRequest(_link, 91, refresh.SnapshotId);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _target.WriteStarted = writeStarted;
        _target.WriteBlock = releaseWrite.Task;

        var first = _service.RunAsync(Context(), request);
        await writeStarted.Task;
        var duplicate = await _service.RunAsync(Context(), request);

        Assert.True(duplicate.ReusedRun);
        Assert.Equal(PlaylistSyncState.Running, duplicate.State);
        Assert.Equal(1, _target.WriteCalls);

        releaseWrite.SetResult();
        var completed = await first;
        Assert.Equal(completed.RunId, duplicate.RunId);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, completed.State);

        var retryRequest = request with { Generation = 92 };
        _target.WriteStarted = null;
        _target.WriteBlock = null;
        _target.WriteStatus = BackendPlaylistTargetStatus.BackendFailure;
        var failed = await _service.RunAsync(Context(), retryRequest);
        Assert.Equal(PlaylistSyncState.Failed, failed.State);

        _target.WriteStatus = BackendPlaylistTargetStatus.Success;
        var retried = await _service.RunAsync(Context(), retryRequest);
        Assert.Equal(failed.RunId, retried.RunId);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, retried.State);
        Assert.False(retried.ReusedRun);
    }

    private PlaylistLinkRecord Link() => new()
    {
        Id = _link,
        OwnerUserId = _user,
        ProviderAccountId = _account,
        SourceProviderId = "fixture",
        SourcePlaylistId = "playlist",
        SourcePlaylistIdHash = Hash("playlist"),
        TargetProtocol = "jellyfin",
        TargetBackendInstanceId = "backend",
        TargetCredentialReferenceId = _credential,
        Mode = PlaylistLinkMode.Materialized,
        MaterializationMode = PlaylistMaterializationMode.Reconcile,
        PreserveManualEntries = true,
        SyncName = true,
        SyncDescription = true,
        SyncArtwork = true,
        Enabled = true,
        RuleVersion = "rules-v1",
        PolicyVersion = "policy-v1",
        CreatedAt = _now,
        UpdatedAt = _now
    };

    private LibraryTrackRecord Local(Guid id, string backendItem, string sourceId, string title) => new()
    {
        Id = id,
        OwnerUserId = _user,
        BackendLibraryId = "music",
        Protocol = "jellyfin",
        BackendInstanceId = "backend",
        BackendItemId = backendItem,
        FilePath = $"/music/{backendItem}.flac",
        Title = title,
        Artist = "Artist",
        Album = "Album",
        DurationMilliseconds = 180000,
        ProviderIdsJson = $"{{\"fixture\":\"{Hash(sourceId)}\"}}",
        IndexedAt = _now,
        SourceModifiedAt = _now,
        UpdatedAt = _now
    };

    private ProviderTrackIdentityRecord ProviderIdentity(string externalId) => new()
    {
        Id = Guid.CreateVersion7(),
        CanonicalRecordingId = _canonical,
        ProviderId = "fixture",
        ResourceKind = ProviderResourceKind.Track,
        CatalogNamespace = "default",
        Scope = ProviderIdentityScope.Catalog,
        ExternalId = externalId,
        ExternalIdHash = Hash(externalId),
        Verification = ProviderIdentityVerification.Verified,
        VerificationMethod = "fixture",
        DecisionVersion = 1,
        VerifiedAt = _now,
        CreatedAt = _now,
        UpdatedAt = _now
    };

    private ManualTrackOverrideRecord Override(Guid external, ManualOverrideDecision decision, Guid? track)
    {
        using var db = _factory.CreateDbContext();
        var snapshot = db.ExternalMetadataSnapshots.Single(item => item.Id == external);
        return new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _user,
            ExternalSnapshotId = external,
            SourceProviderId = snapshot.ProviderId,
            SourceExternalIdHash = snapshot.ExternalIdHash,
            LibraryTrackId = track,
            Decision = decision,
            Reason = "reviewed",
            DecisionVersion = 1,
            CreatedAt = _now
        };
    }

    private async Task SetLink(
        PlaylistLinkMode? mode = null,
        PlaylistMaterializationMode? materialization = null,
        PlaylistImportMode? importMode = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var link = await db.PlaylistLinks.SingleAsync();
        if (mode.HasValue) link.Mode = mode.Value;
        if (materialization.HasValue) link.MaterializationMode = materialization.Value;
        if (importMode.HasValue) link.ImportMode = importMode.Value;
        await db.SaveChangesAsync();
    }

    private async Task<int> DecisionCount()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.TrackMatches.CountAsync();
    }

    private async Task MakeLatestDecisionStale(Action<TrackMatchRecord> change)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var match = await db.TrackMatches.OrderByDescending(item => item.DecisionVersion).FirstAsync();
        change(match);
        await db.SaveChangesAsync();
    }

    private ProtocolExecutionContext Context() => new(ProtocolKind.Jellyfin, "backend", "principal",
        new AllstarrPrincipal(_user, "jellyfin", "backend", "principal", "Owner", false),
        "correlation", _now.AddMinutes(5), default);
    private ProtocolExecutionContext ScopedContext(Guid user, string backend, string principal = "principal") => new(
        ProtocolKind.Jellyfin, backend, principal,
        new AllstarrPrincipal(user, "jellyfin", backend, principal, "Owner", false),
        "correlation", _now.AddMinutes(5), default);
    private CollectedPlaylistSourceSnapshot Snapshot(string revision, params CollectedPlaylistSourceEntry[] entries) =>
        new("fixture", _account, Hash("playlist"), revision, $"etag-{revision}", "Provider Mix", "Description",
            "provider-artwork:stable:key", entries);
    private static CollectedPlaylistSourceEntry Entry(int position, string entry, string source, string title) =>
        new(position, Hash(entry), Hash(source), null, title, ["Artist"], "Album", 180_000, null, false);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public async Task DisposeAsync() => await _database.DisposeAsync();
    private sealed class Clock(DateTimeOffset now) : IPlatformClock { public DateTimeOffset UtcNow => now; }
    private sealed class DbFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
    private sealed class ConcurrentIdentityLookup(string externalHash) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource bothLookups = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource firstSaved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int lookupCount;
        public int LookupCount => Volatile.Read(ref lookupCount);
        public void ReleaseAfterFirstSave() => firstSaved.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT ", StringComparison.Ordinal) &&
                command.CommandText.Contains("provider_track_identities", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, externalHash)))
            {
                var lookup = Interlocked.Increment(ref lookupCount);
                if (lookup == 2) bothLookups.TrySetResult();
                if (lookup <= 2)
                {
                    await bothLookups.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    if (lookup == 2)
                        await firstSaved.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
            }
            return result;
        }
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;
        private int _readCount;
        private int _writeCount;
        public int Count => Volatile.Read(ref _count);
        public int ReadCount => Volatile.Read(ref _readCount);
        public int WriteCount => Volatile.Read(ref _writeCount);
        public void Reset()
        {
            Interlocked.Exchange(ref _count, 0);
            Interlocked.Exchange(ref _readCount, 0);
            Interlocked.Exchange(ref _writeCount, 0);
        }
        private void Increment(DbCommand command)
        {
            Interlocked.Increment(ref _count);
            var sql = command.CommandText.TrimStart();
            if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _readCount);
            else if (sql.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) || sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) || sql.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _writeCount);
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Increment(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Increment(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Increment(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
    private sealed class EmptyServices : IServiceProvider
    {
        public static EmptyServices Instance { get; } = new();
        public object? GetService(Type serviceType) => null;
    }
    private sealed class FakeSource : IProviderPlaylistSourceGateway
    {
        public CollectedPlaylistSourceSnapshot Snapshot { get; set; } = null!;
        public string? FailureCode { get; set; }
        public ProviderError? FailureError { get; set; }
        public int CollectCalls { get; private set; }
        public int SummaryCalls { get; private set; }
        public Task<CollectedPlaylistSourceSnapshot> CollectArtworkSummaryAsync(ProtocolExecutionContext context,
            PlaylistLinkRecord link, CancellationToken cancellationToken)
        {
            SummaryCalls++;
            return Task.FromResult(Snapshot);
        }
        public int ArtworkCalls { get; private set; }
        public ProviderOutcome<ProviderPlaylistArtwork> Artwork { get; set; } =
            ProviderOutcome<ProviderPlaylistArtwork>.Failure(new ProviderError(ProviderErrorKind.CapabilityUnavailable));
        // Runs while the source is being read, for changes that land in the middle of a sync.
        public Func<Task>? DuringCollect { get; set; }
        public async Task<CollectedPlaylistSourceSnapshot> CollectAsync(ProtocolExecutionContext context, PlaylistLinkRecord link, CancellationToken cancellationToken)
        {
            CollectCalls++;
            if (DuringCollect != null) await DuringCollect();
            return await (FailureCode == null
                ? Task.FromResult(Snapshot)
                : Task.FromException<CollectedPlaylistSourceSnapshot>(
                    new PlaylistSourceUnavailableException(FailureCode, FailureError, link.SourceProviderId)));
        }
        public Task<ProviderOutcome<ProviderPlaylistArtwork>> ResolveArtworkAsync(
            ProtocolExecutionContext context, PlaylistLinkRecord link, ProviderPlaylistArtworkRequest request,
            CancellationToken cancellationToken)
        {
            ArtworkCalls++;
            return Task.FromResult(Artwork);
        }
    }
    private sealed class CollectingLogger<T>(List<string> messages) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            messages.Add(formatter(state, exception));
    }
    private sealed class FakeTargetResolver(FakeTarget target) : IBackendPlaylistTargetResolver
    {
        public IBackendPlaylistTarget Resolve(string targetProtocol) => target;
    }
    private sealed class FakeTarget : IBackendPlaylistTarget
    {
        public BackendPlaylistTargetStatus DeleteStatus { get; set; } = BackendPlaylistTargetStatus.Unsupported;
        public int DeleteCalls { get; private set; }
        public Func<Task>? BeforeDelete { get; set; }
        public async Task<BackendPlaylistTargetResult<bool>> DeleteAsync(BackendPlaylistTargetContext context,
            string backendPlaylistId, CancellationToken cancellationToken)
        {
            if (BeforeDelete != null) await BeforeDelete();
            DeleteCalls++;
            if (DeleteStatus == BackendPlaylistTargetStatus.Success) LastSnapshot = null;
            return new BackendPlaylistTargetResult<bool>(DeleteStatus, DeleteStatus == BackendPlaylistTargetStatus.Success);
        }
        public BackendPlaylistFamily Family => BackendPlaylistFamily.Jellyfin;
        public bool CanWriteArtwork { get; set; }
        public byte[]? ArtworkOnlyBytes { get; private set; }
        public Task<BackendPlaylistTargetResult<bool>> WriteArtworkOnlyAsync(BackendPlaylistTargetContext context,
            string backendPlaylistId, BackendPlaylistArtwork artwork, CancellationToken cancellationToken)
        {
            ArtworkOnlyBytes = artwork.Bytes;
            return Task.FromResult(new BackendPlaylistTargetResult<bool>(BackendPlaylistTargetStatus.Success, true));
        }
        public bool IgnoreRemovals { get; set; }
        public bool FindSeededPlaylist { get; set; }
        public BackendPlaylistTargetCapabilities Capabilities => new(true, true, true, true, true, true, CanWriteArtwork, true, true);
        public BackendPlaylistTargetStatus ReadStatus { get; set; } = BackendPlaylistTargetStatus.Success;
        public BackendPlaylistTargetStatus WriteStatus { get; set; } = BackendPlaylistTargetStatus.Success;
        public string? ErrorCode { get; set; }
        public string? ArtworkReference { get; set; }
        public int FindCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public string? RecoveryPlaylistId { get; set; }
        public string[]? FailedWriteMembers { get; set; }
        public string? ReadReturnedPlaylistId { get; set; }
        public int TotalCalls => FindCalls + ReadCalls + WriteCalls;
        public int ReportedTrackCountAdjustment { get; set; }
        public long ReportedDurationAdjustmentMilliseconds { get; set; }
        public TaskCompletionSource? WriteStarted { get; set; }
        public Task? WriteBlock { get; set; }
        public BackendPlaylistWriteRequest? LastWrite { get; private set; }
        private BackendPlaylistSnapshot? LastSnapshot { get; set; }
        public void Seed(string id, IEnumerable<string> members) => LastSnapshot = Backend(id, members);
        public void SeedMetadata(string id, string name, string? description, IEnumerable<string> members)
        {
            var snapshot = Backend(id, members);
            LastSnapshot = snapshot with
            {
                Name = name,
                Description = description,
                Fingerprint = BackendPlaylistSnapshot.ComputeFingerprint(id, name, snapshot.Members, description)
            };
        }
        public List<BackendPlaylistTargetContext> Contexts { get; } = [];
        public Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListAsync(BackendPlaylistTargetContext context, string? query, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>(BackendPlaylistTargetStatus.Success, []));
        public Task<BackendPlaylistTargetResult<BackendPlaylistArtwork>> ReadArtworkAsync(BackendPlaylistTargetContext context, string backendPlaylistId, string? artworkReference, CancellationToken cancellationToken) =>
            Task.FromResult(new BackendPlaylistTargetResult<BackendPlaylistArtwork>(BackendPlaylistTargetStatus.NotFound));
        public Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot?>> FindByNameAsync(BackendPlaylistTargetContext context, string name, CancellationToken cancellationToken)
        {
            FindCalls++; Contexts.Add(context);
            return Task.FromResult(FindSeededPlaylist && LastSnapshot != null
                ? new BackendPlaylistTargetResult<BackendPlaylistSnapshot?>(BackendPlaylistTargetStatus.Success, LastSnapshot)
                : new BackendPlaylistTargetResult<BackendPlaylistSnapshot?>(BackendPlaylistTargetStatus.NotFound, ErrorCode: ErrorCode));
        }
        public Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot>> ReadAsync(BackendPlaylistTargetContext context, string backendPlaylistId, CancellationToken cancellationToken)
        {
            ReadCalls++; Contexts.Add(context);
            var snapshot = ReadStatus == BackendPlaylistTargetStatus.Success
                ? LastSnapshot is { } last && last.BackendPlaylistId == backendPlaylistId
                    ? last
                    : Backend(backendPlaylistId)
                : null;
            if (snapshot != null && ArtworkReference != null) snapshot = snapshot with { ArtworkReference = ArtworkReference };
            if (snapshot != null && ReadReturnedPlaylistId != null)
                snapshot = snapshot with { BackendPlaylistId = ReadReturnedPlaylistId };
            return Task.FromResult(new BackendPlaylistTargetResult<BackendPlaylistSnapshot>(ReadStatus, snapshot, ErrorCode: ErrorCode));
        }
        public async Task<BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>> WriteAsync(BackendPlaylistTargetContext context, BackendPlaylistWriteRequest request, CancellationToken cancellationToken)
        {
            WriteCalls++; Contexts.Add(context); LastWrite = request;
            if (request.BackendPlaylistId == null) CreateCalls++;
            WriteStarted?.TrySetResult();
            if (WriteBlock != null)
                await WriteBlock.WaitAsync(cancellationToken);
            var current = (LastSnapshot?.BackendPlaylistId == request.BackendPlaylistId ? LastSnapshot?.Members ?? [] : [])
                .Select(item => item.BackendItemId).ToArray();
            var written = IgnoreRemovals
                ? new BackendPlaylistWriteRequest(request.Mode, request.Metadata, request.OrderedBackendItemIds,
                    request.IdempotencyKey).FinalOrder(current)
                : request.FinalOrder(current);
            LastSnapshot = WriteStatus == BackendPlaylistTargetStatus.Success
                ? Backend(request.BackendPlaylistId ?? "target-created", written)
                : FailedWriteMembers == null ? null : Backend(RecoveryPlaylistId!, FailedWriteMembers);
            var receipt = WriteStatus != BackendPlaylistTargetStatus.Success || LastSnapshot == null
                ? null
                : new BackendPlaylistWriteReceipt(LastSnapshot, true, []);
            return new BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>(
                WriteStatus, receipt, ErrorCode: ErrorCode, RecoveryPlaylistId: RecoveryPlaylistId);
        }
        private BackendPlaylistSnapshot Backend(string id, IEnumerable<string>? members = null)
        {
            var values = (members ?? [])
                .Select(item => new BackendPlaylistMember(item, item, 180_000))
                .ToArray();
            return new(id, "Provider Mix", values,
                BackendPlaylistSnapshot.ComputeFingerprint(id, "Provider Mix", values),
                "native-1",
                ReportedTrackCount: values.Length + ReportedTrackCountAdjustment,
                DurationMilliseconds: values.LongLength * 180_000 +
                                      ReportedDurationAdjustmentMilliseconds);
        }
    }
}
