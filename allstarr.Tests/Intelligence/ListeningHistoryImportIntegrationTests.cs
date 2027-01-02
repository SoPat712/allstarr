using allstarr.Core.ListeningHistory;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed partial class ListeningHistoryImportIntegrationTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "allstarr-history-import-tests", Guid.NewGuid().ToString("N"));
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private TestClock _clock = null!;
    private DurableJobQueue _jobs = null!;
    private ListeningHistoryImporterRegistry _importers = null!;
    private ListeningHistoryImportArtifactStore _artifacts = null!;
    private ListeningHistoryImportOptions _importOptions = null!;
    private IntelligenceScope _scope = null!;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new TestDbContextFactory(_database.Options);
        _clock = new TestClock(new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));
        _scope = new(Guid.NewGuid(), "jellyfin", "fixture-server");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.Add(TestRows.User(_scope.OwnerUserId, "history-owner", "History owner", at: _clock.UtcNow, backend: _scope.Protocol,
                instance: _scope.BackendInstanceId));
            await db.SaveChangesAsync();
        }
        var jobOptions = new DurableJobOptions
        {
            DefaultMaxAttempts = 3,

            PollIntervalMilliseconds = 100,
            MaxPayloadBytes = 64 * 1024
        };
        _jobs = new DurableJobQueue(_factory, jobOptions, new JobPayloadPolicy(jobOptions), _clock);
        _importOptions = new() { RootPath = _root, MaximumUploadBytes = 1024 * 1024 };
        _artifacts = new(_importOptions);
        _importers = new([new SpotifyListeningHistoryImporter()]);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task CompletedImportRecovery_AutomaticallyQueuesTagsWithoutDuplicates()
    {
        var service = new ListeningHistoryImportService(_factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var preview = await PreviewAsync(service, "Song", "7777777777777777777777");
        await service.ApplyAsync(_scope, preview.ImportId, preview.Revision, default);
        var claim = await _jobs.ClaimNextAsync("history-recovery", [ListeningHistoryImportJobHandler.JobTypeName]);
        var recording = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            (await db.ListeningHistoryImports.SingleAsync()).State = ListeningHistoryImportState.Completed;
            db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = _scope.OwnerUserId });
            var play = ImportedEvent(preview.ImportId, "tag-history");
            play.CanonicalRecordingId = recording;
            db.ListeningEvents.Add(play);
            await db.SaveChangesAsync();
        }
        var handler = new ListeningHistoryImportJobHandler(_factory, _importers, _artifacts, _importOptions, _clock, _jobs,
            new(_factory, _jobs, _clock));
        using var services = new ServiceCollection().BuildServiceProvider();
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await handler.ExecuteAsync(new(claim!, services), default)).Kind);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await handler.ExecuteAsync(new(claim!, services), default)).Kind);
        await using var read = _factory.CreateDbContext();
        Assert.Single(await read.Jobs.Where(item => item.Type == allstarr.Core.Enrichment.SharedTagQueue.JobType).ToArrayAsync());
    }

    [Fact]
    public async Task ApplyCheckpointsExactScopeWithoutOutboundReplay()
    {
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var source = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Row("2026-07-01T12:00:00Z", "One", "1111111111111111111111", 180_000, "trackdone", false),
            Row("2026-07-02T12:00:00Z", "Two", "2222222222222222222222", 10_000, "forwardbtn", true),
            Row("2026-07-03T12:00:00Z", "One again", "1111111111111111111111", 180_000, "trackdone", false)
        });
        await using var stream = new MemoryStream(source);
        var preview = await service.PreviewAsync(_scope, "history.json", stream, source.Length, CancellationToken.None);
        var queued = await service.ApplyAsync(_scope, preview.ImportId, preview.Revision, CancellationToken.None);

        Assert.NotNull(queued);
        var claim = await _jobs.ClaimNextAsync(
            "history-import-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        Assert.NotNull(claim);
        var handler = new ListeningHistoryImportJobHandler(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        using var services = new ServiceCollection().BuildServiceProvider();
        var completion = await handler.ExecuteAsync(new(claim!, services), CancellationToken.None);
        await _jobs.CompleteAsync(claim!, completion, CancellationToken.None);
        ListeningHistoryImportRecord import;
        await using (var before = await _factory.CreateDbContextAsync())
            import = await before.ListeningHistoryImports.AsNoTracking().SingleAsync(item => item.Id == preview.ImportId);

        await using var reimportStream = new MemoryStream(source);
        var reimportPreview = await service.PreviewAsync(
            _scope, "history.json", reimportStream, source.Length, CancellationToken.None);
        var reimportQueued = await service.ApplyAsync(
            _scope, reimportPreview.ImportId, reimportPreview.Revision, CancellationToken.None);
        var reimportClaim = await _jobs.ClaimNextAsync(
            "history-reimport-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        Assert.NotNull(reimportClaim);
        var reimportCompletion = await handler.ExecuteAsync(new(reimportClaim!, services), CancellationToken.None);
        await _jobs.CompleteAsync(reimportClaim!, reimportCompletion, CancellationToken.None);

        await using var db = await _factory.CreateDbContextAsync();
        // The second import holds every play the first one had, so it takes them over and the first is folded away.
        Assert.False(await db.ListeningHistoryImports.AnyAsync(item => item.Id == preview.ImportId));
        var reimport = await db.ListeningHistoryImports.SingleAsync(item => item.Id == reimportPreview.ImportId);
        var events = await db.ListeningEvents.OrderBy(item => item.StartedAt).ToListAsync();
        Assert.Equal(ListeningHistoryImportState.Completed, import.State);
        Assert.Equal(3, import.ImportedRows);
        Assert.Equal(3, import.NextSequence);
        Assert.Single(await db.Jobs.Where(item => item.Type == ListeningHistoryResolution.JobTypeName && item.OwnerUserId == _scope.OwnerUserId).ToArrayAsync());
        Assert.Equal(ListeningHistoryImportState.Completed, reimport.State);
        Assert.Equal(0, reimport.ImportedRows);
        Assert.Equal(3, reimport.DuplicateRows);
        Assert.Equal(3, reimport.NextSequence);
        Assert.All(events, item => Assert.StartsWith($"history-import:{reimportPreview.ImportId:N}:", item.ImportProvenance));
        Assert.Collection(events,
            item =>
            {
                Assert.Equal(ListeningEventState.Completed, item.State);
                Assert.NotNull(item.ListenedAt);
            },
            item =>
            {
                Assert.Equal(ListeningEventState.Skipped, item.State);
                Assert.Null(item.ListenedAt);
            },
            item =>
            {
                Assert.Equal(ListeningEventState.Completed, item.State);
                Assert.NotNull(item.ListenedAt);
            });
        Assert.Empty(await db.PlaybackDeliveryCheckpoints.ToListAsync());
        var audits = await db.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "listening-history-import")
            .OrderBy(item => item.CreatedAt)
            .ToListAsync();
        var firstAudits = audits.Where(item => item.CorrelationId == preview.ImportId.ToString("N")).ToList();
        var previewAudit = Assert.Single(firstAudits, item => item.Action == "previewed");
        var completedAudit = Assert.Single(firstAudits, item => item.Action == "completed");
        Assert.Single(firstAudits, item => item.Action == "merged");
        var spotifyFormat = new SpotifyListeningHistoryImporter().Format;
        Assert.All(firstAudits, item => Assert.Equal(preview.ImportId.ToString("N"), item.CorrelationId));
        using (var details = JsonDocument.Parse(previewAudit.DetailsJson))
        {
            Assert.Equal(spotifyFormat, details.RootElement.GetProperty("sourceProvider").GetString());
            Assert.Equal("history_import_previewed", details.RootElement.GetProperty("reasonCode").GetString());
            Assert.True(details.RootElement.GetProperty("durationMilliseconds").GetInt64() >= 0);
            Assert.False(details.RootElement.TryGetProperty("title", out _));
            Assert.False(details.RootElement.TryGetProperty("artist", out _));
        }
        using (var details = JsonDocument.Parse(completedAudit.DetailsJson))
        {
            Assert.Equal(spotifyFormat, details.RootElement.GetProperty("sourceProvider").GetString());
            Assert.Equal(queued!.JobId, details.RootElement.GetProperty("runId").GetGuid());
            Assert.Equal(import.ImportedRows, details.RootElement.GetProperty("ImportedRows").GetInt64());
            Assert.Equal(import.DuplicateRows, details.RootElement.GetProperty("DuplicateRows").GetInt64());
            Assert.Equal(import.ResolvedRows, details.RootElement.GetProperty("ResolvedRows").GetInt64());
            Assert.Equal(import.UnresolvedRows, details.RootElement.GetProperty("UnresolvedRows").GetInt64());
            Assert.Equal("history_import_completed", details.RootElement.GetProperty("reasonCode").GetString());
            Assert.True(details.RootElement.GetProperty("durationMilliseconds").GetInt64() >= 0);
        }
        var reimportAudit = Assert.Single(audits,
            item => item.Action == "completed" && item.CorrelationId == reimportPreview.ImportId.ToString("N"));
        using (var details = JsonDocument.Parse(reimportAudit.DetailsJson))
        {
            Assert.Equal(reimportQueued!.JobId, details.RootElement.GetProperty("runId").GetGuid());
            Assert.Equal(0, details.RootElement.GetProperty("ImportedRows").GetInt64());
            Assert.Equal(3, details.RootElement.GetProperty("DuplicateRows").GetInt64());
        }
        var operationalJson = string.Join('\n', audits.Select(item => item.DetailsJson));
        Assert.DoesNotContain("private-user", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("master_metadata", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("spotify:track:", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("history.json", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("One again", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload", operationalJson, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await service.GetAsync(
            _scope with { OwnerUserId = Guid.NewGuid() }, preview.ImportId, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_root, $"{preview.ImportId:N}.json")));
        Assert.False(File.Exists(Path.Combine(_root, $"{reimportPreview.ImportId:N}.json")));
    }

    [Fact]
    public async Task PreviewAndApplyCountOnlyRowsInsideRetentionAndListSavedImports()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IntelligencePolicies.Add(new IntelligencePolicyRecord
            {
                Id = Guid.CreateVersion7(),

                OwnerUserId = _scope.OwnerUserId,
                Protocol = _scope.Protocol,
                BackendInstanceId = _scope.BackendInstanceId,

                Enabled = true,
                RetentionDays = 30,
                AllowedSignalTypesJson = "[]",
                EnabledProvidersJson = "[]",
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow,
                Revision = 1
            });
            await db.SaveChangesAsync();
        }
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var source = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Row("2026-07-20T12:00:00Z", "Recent", "1111111111111111111111", 180_000, "trackdone", false),
            Row("2025-07-20T12:00:00Z", "Expired", "2222222222222222222222", 180_000, "trackdone", false)
        });
        await using var stream = new MemoryStream(source);
        var preview = await service.PreviewAsync(
            _scope, "mixed-history.json", stream, source.Length, CancellationToken.None);

        Assert.Equal(1, preview.Preview.NewRows);
        Assert.Equal(1, preview.Preview.OutsideRetentionRows);
        var queued = await service.ApplyAsync(_scope, preview.ImportId, preview.Revision, CancellationToken.None);
        var claim = await _jobs.ClaimNextAsync(
            "history-retention-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        Assert.NotNull(claim);
        var handler = new ListeningHistoryImportJobHandler(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        using var services = new ServiceCollection().BuildServiceProvider();
        var completion = await handler.ExecuteAsync(new(claim!, services), CancellationToken.None);
        await _jobs.CompleteAsync(claim!, completion, CancellationToken.None);

        var saved = await service.ListAsync(_scope, 50, CancellationToken.None);
        var result = Assert.Single(saved);
        Assert.Equal(queued!.ImportId, result.ImportId);
        Assert.Equal(1, result.ImportedRows);
        await using (var policyDb = await _factory.CreateDbContextAsync())
        {
            var policy = await policyDb.IntelligencePolicies.SingleAsync();
            policy.RetentionDays = 0;
            await policyDb.SaveChangesAsync();
        }
        await using var unlimitedStream = new MemoryStream(source);
        var unlimitedPreview = await service.PreviewAsync(
            _scope, "all-history.json", unlimitedStream, source.Length, CancellationToken.None);
        Assert.Equal(1, unlimitedPreview.Preview.NewRows);
        Assert.Equal(0, unlimitedPreview.Preview.OutsideRetentionRows);
        await service.ApplyAsync(_scope, unlimitedPreview.ImportId, unlimitedPreview.Revision, CancellationToken.None);
        var unlimitedClaim = await _jobs.ClaimNextAsync(
            "history-unlimited-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        Assert.NotNull(unlimitedClaim);
        var unlimitedCompletion = await handler.ExecuteAsync(new(unlimitedClaim!, services), CancellationToken.None);
        await _jobs.CompleteAsync(unlimitedClaim!, unlimitedCompletion, CancellationToken.None);
        await new ListeningHistoryRetentionSweeper(_factory, _clock).SweepAsync();

        await using var verify = await _factory.CreateDbContextAsync();
        var history = await verify.ListeningEvents.OrderBy(item => item.ListenedAt).ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.Equal(["Expired", "Recent"], history.Select(item => item.Title));
    }

    [Fact]
    public async Task UploadsNobodyImportedLeaveRoomForOnlyTwoOfTheLargestFiles()
    {
        var service = new ListeningHistoryImportService(_factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var waiting = await PreviewAsync(service, "Song", "7777777777777777777777");
        await using (var db = await _factory.CreateDbContextAsync())
            await db.ListeningHistoryImports.ExecuteUpdateAsync(set => set.SetProperty(item => item.SizeBytes, 2 * _importOptions.MaximumUploadBytes));

        var refused = await Assert.ThrowsAsync<ListeningHistoryImportException>(() => PreviewAsync(service, "Other", "8888888888888888888888"));

        Assert.Equal("history_import_waiting_limit", refused.Code);
        _clock.UtcNow += TimeSpan.FromHours(_importOptions.PreviewLifetimeHours);
        Assert.NotEqual(waiting.ImportId, (await PreviewAsync(service, "Other", "8888888888888888888888")).ImportId);
    }

    [Fact]
    public async Task PreviewRejectsSpotifyVideoHistoryBeforeSavingAnImport()
    {
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var source = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Row("2026-07-20T12:00:00Z", "Video play", "1111111111111111111111", 180_000, "trackdone", false)
        });
        await using var stream = new MemoryStream(source);

        var exception = await Assert.ThrowsAsync<ListeningHistoryImportException>(() =>
            service.PreviewAsync(
                _scope,
                "Streaming_History_Video_2017-2024.json",
                stream,
                source.Length,
                CancellationToken.None));

        Assert.Equal("history_import_video_unsupported", exception.Code);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.ListeningHistoryImports.ToListAsync());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task RemoveImportDeletesOnlyItsExactImportedListensAndSavedArtifact()
    {
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var preview = await PreviewAsync(service, "Remove me", "7777777777777777777777");
        var removedOccurrence = new string('a', 64);
        var keptOccurrence = new string('b', 64);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var import = await db.ListeningHistoryImports.SingleAsync(item => item.Id == preview.ImportId);
            import.State = ListeningHistoryImportState.Completed;
            import.ImportedRows = 1;
            import.CompletedAt = _clock.UtcNow;
            import.Revision++;
            db.ListeningEvents.AddRange(
                ImportedEvent(preview.ImportId, removedOccurrence),
                ImportedEvent(Guid.NewGuid(), keptOccurrence));
            db.PlaybackDeliveryCheckpoints.AddRange(
                Checkpoint(removedOccurrence, new string('c', 64)),
                Checkpoint(keptOccurrence, new string('d', 64)));
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = _scope.OwnerUserId,
                Protocol = _scope.Protocol,
                BackendInstanceId = _scope.BackendInstanceId,
                ProviderId = "allstarr",
                ResourceKind = "personal-mixes",
                ExternalIdHash = new string('a', 64),
                SnapshotVersion = 1,
                PayloadJson = "{}",
                PayloadSha256 = new string('b', 64)
            });
            await db.SaveChangesAsync();
        }

        var removed = await service.RemoveAsync(
            _scope, preview.ImportId, preview.Revision, CancellationToken.None);

        Assert.Equal(1, removed!.RemovedListens);
        Assert.Null(await service.GetAsync(_scope, preview.ImportId, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_root, $"{preview.ImportId:N}.json")));
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(keptOccurrence, Assert.Single(await verify.ListeningEvents.ToListAsync()).OccurrenceKey);
        var refresh = Assert.Single(await verify.Jobs.Where(item => item.Type == allstarr.Core.Music.PersonalMixService.JobType).ToArrayAsync());
        Assert.Equal(_scope.OwnerUserId, refresh.OwnerUserId);
        Assert.Equal(keptOccurrence, Assert.Single(await verify.PlaybackDeliveryCheckpoints.ToListAsync()).OccurrenceKey);
        Assert.Single(await verify.AuditEvents.Where(item =>
            item.Category == "listening-history-import" && item.Action == "removed" &&
            item.CorrelationId == preview.ImportId.ToString("N")).ToListAsync());
    }

    [Fact]
    public async Task RemoveImportCancelsItsWaitingJob()
    {
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var preview = await PreviewAsync(service, "Remove me", "7777777777777777777777");
        await service.ApplyAsync(_scope, preview.ImportId, preview.Revision, CancellationToken.None);
        var waiting = await service.GetAsync(_scope, preview.ImportId, CancellationToken.None);

        Assert.NotNull(await service.RemoveAsync(_scope, preview.ImportId, waiting!.Revision, CancellationToken.None));

        await using var verify = await _factory.CreateDbContextAsync();
        var job = await verify.Jobs.SingleAsync(item => item.Type == ListeningHistoryImportJobHandler.JobTypeName);
        Assert.Equal(DurableJobState.Cancelled, job.State);
        Assert.Equal(_clock.UtcNow, job.CompletedAt);
        Assert.Equal("cancelled", job.LastAttemptOutcome);
        Assert.Equal(_clock.UtcNow, job.LastAttemptCompletedAt);
    }

    [Fact]
    public async Task FailedApplyPersistsSafeOperationalMetadataWithoutImportContent()
    {
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var preview = await PreviewAsync(service, "Private failure title", "5555555555555555555555");
        var queued = await service.ApplyAsync(
            _scope, preview.ImportId, preview.Revision, CancellationToken.None);
        var claim = await _jobs.ClaimNextAsync(
            "history-import-failure-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        Assert.NotNull(claim);
        _artifacts.Delete(preview.ImportId);
        var handler = new ListeningHistoryImportJobHandler(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        using var services = new ServiceCollection().BuildServiceProvider();

        var completion = await handler.ExecuteAsync(new(claim!, services), CancellationToken.None);
        await _jobs.CompleteAsync(claim!, completion, CancellationToken.None);

        Assert.Equal(DurableJobCompletionKind.Failed, completion.Kind);
        Assert.Equal("history_import_artifact_invalid", completion.ErrorCode);
        await using var db = await _factory.CreateDbContextAsync();
        var audit = Assert.Single(await db.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "listening-history-import" && item.Action == "failed")
            .ToListAsync());
        using var details = JsonDocument.Parse(audit.DetailsJson);
        Assert.Equal("history_import_artifact_invalid", audit.Outcome);
        Assert.Equal(preview.ImportId.ToString("N"), audit.CorrelationId);
        Assert.Equal(queued!.JobId, details.RootElement.GetProperty("runId").GetGuid());
        Assert.Equal(new SpotifyListeningHistoryImporter().Format,
            details.RootElement.GetProperty("sourceProvider").GetString());
        Assert.Equal("history_import_artifact_invalid", details.RootElement.GetProperty("reasonCode").GetString());
        Assert.Equal(0, details.RootElement.GetProperty("ImportedRows").GetInt64());
        Assert.True(details.RootElement.GetProperty("durationMilliseconds").GetInt64() >= 0);
        Assert.DoesNotContain("Private failure title", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5555555555555555555555", audit.DetailsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private-user", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PendingApplyCanCancelAndFailedApplyCanResumeFromItsCheckpoint()
    {
        var service = new ListeningHistoryImportService(
            _factory, _importers, _artifacts, _importOptions, _clock, _jobs);
        var cancelledPreview = await PreviewAsync(service, "Cancelled", "3333333333333333333333");
        await service.ApplyAsync(_scope, cancelledPreview.ImportId, cancelledPreview.Revision, CancellationToken.None);

        var cancelled = await service.CancelAsync(
            _scope, cancelledPreview.ImportId, cancelledPreview.Revision, CancellationToken.None);

        Assert.Equal(ListeningHistoryImportState.Cancelled, cancelled!.State);
        Assert.False(File.Exists(Path.Combine(_root, $"{cancelledPreview.ImportId:N}.json")));

        var failedPreview = await PreviewAsync(service, "Resume", "4444444444444444444444");
        var firstApply = await service.ApplyAsync(
            _scope, failedPreview.ImportId, failedPreview.Revision, CancellationToken.None);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var import = await db.ListeningHistoryImports.SingleAsync(item => item.Id == failedPreview.ImportId);
            var job = await db.Jobs.SingleAsync(item => item.Id == firstApply!.JobId);
            import.State = ListeningHistoryImportState.Failed;
            import.NextSequence = 1;
            import.UpdatedAt = _clock.UtcNow;
            import.Revision++;
            job.State = DurableJobState.Failed;
            job.CompletedAt = _clock.UtcNow;
            job.UpdatedAt = _clock.UtcNow;
            job.Revision++;
            await db.SaveChangesAsync();
        }

        var resumed = await service.ResumeAsync(
            _scope, failedPreview.ImportId, failedPreview.Revision, CancellationToken.None);

        Assert.Equal(ListeningHistoryImportState.Pending, resumed!.State);
        Assert.NotEqual(firstApply!.JobId, resumed.JobId);
        await using var verify = await _factory.CreateDbContextAsync();
        var record = await verify.ListeningHistoryImports.SingleAsync(item => item.Id == failedPreview.ImportId);
        Assert.Equal(2, record.ApplyGeneration);
        Assert.Equal(1, record.NextSequence);
    }

    [Fact]
    public async Task ABasicSpotifyExportLeavesOutAPlayAlreadyHeardWithinItsMinuteWindow()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ListeningEvents.Add(new ListeningEventRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _scope.OwnerUserId,
                Protocol = _scope.Protocol,
                BackendInstanceId = _scope.BackendInstanceId,
                OccurrenceKey = "heard-here",
                State = ListeningEventState.Completed,
                StartedAt = new DateTimeOffset(2026, 7, 1, 11, 57, 0, TimeSpan.Zero),
                ListenedAt = new DateTimeOffset(2026, 7, 1, 12, 0, 40, TimeSpan.Zero),
                UpdatedAt = _clock.UtcNow,
                SourceKind = "protocol",
                TrackReference = "library-item",
                Title = "Get Lucky",
                Artist = "Daft Punk"
            });
            await db.SaveChangesAsync();
        }
        var importers = new ListeningHistoryImporterRegistry([new SpotifyListeningHistoryImporter(), new SpotifyBasicListeningHistoryImporter()]);
        var service = new ListeningHistoryImportService(_factory, importers, _artifacts, _importOptions, _clock, _jobs);
        var source = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new { endTime = "2026-07-01 12:00", artistName = "Daft Punk", trackName = "Get Lucky", msPlayed = 180_000 },
            new { endTime = "2026-07-01 13:00", artistName = "Daft Punk", trackName = "Get Lucky", msPlayed = 180_000 }
        });
        await using var stream = new MemoryStream(source);
        var preview = await service.PreviewAsync(_scope, "StreamingHistory_music_0.json", stream, source.Length, CancellationToken.None);
        await service.ApplyAsync(_scope, preview.ImportId, preview.Revision, CancellationToken.None);
        var claim = await _jobs.ClaimNextAsync("history-basic-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        var handler = new ListeningHistoryImportJobHandler(_factory, importers, _artifacts, _importOptions, _clock, _jobs);
        using var services = new ServiceCollection().BuildServiceProvider();
        await _jobs.CompleteAsync(claim!, await handler.ExecuteAsync(new(claim!, services), CancellationToken.None), CancellationToken.None);

        await using var saved = await _factory.CreateDbContextAsync();
        var import = await saved.ListeningHistoryImports.SingleAsync();
        Assert.Equal(SpotifyBasicListeningHistoryImporter.FormatName, import.Format);
        Assert.Equal(1, import.ImportedRows);
        Assert.Equal(1, import.DuplicateRows);
        Assert.Equal(2, await saved.ListeningEvents.CountAsync());
    }

    [Fact]
    public async Task APlayAnotherSourceAlreadyBroughtInCountsOnceAndASongHeardTwiceInARowStaysTwo()
    {
        var firstStart = new DateTimeOffset(2026, 7, 3, 11, 57, 4, TimeSpan.Zero);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // As Last.fm has it: only when the song began, four seconds after Spotify's clock.
            db.ListeningEvents.Add(new ListeningEventRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _scope.OwnerUserId,
                Protocol = _scope.Protocol,
                BackendInstanceId = _scope.BackendInstanceId,
                OccurrenceKey = "from-another-service",
                State = ListeningEventState.Completed,
                StartedAt = firstStart,
                ListenedAt = firstStart,
                UpdatedAt = _clock.UtcNow,
                SourceKind = "import",
                TrackReference = "lastfm:song",
                Title = "Song",
                Artist = "Artist"
            });
            await db.SaveChangesAsync();
        }
        var importers = new ListeningHistoryImporterRegistry([new SpotifyListeningHistoryImporter()]);
        var service = new ListeningHistoryImportService(_factory, importers, _artifacts, _importOptions, _clock, _jobs);
        var source = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Row("2026-07-03T12:00:00Z", "Song", "7777777777777777777777", 180_000, "trackdone", false),
            Row("2026-07-03T12:03:00Z", "Song", "7777777777777777777777", 180_000, "trackdone", false)
        });
        await using var stream = new MemoryStream(source);
        var preview = await service.PreviewAsync(_scope, "Streaming_History_Audio_2026.json", stream, source.Length, CancellationToken.None);
        await service.ApplyAsync(_scope, preview.ImportId, preview.Revision, CancellationToken.None);
        var claim = await _jobs.ClaimNextAsync("history-twice-test", [ListeningHistoryImportJobHandler.JobTypeName], CancellationToken.None);
        var handler = new ListeningHistoryImportJobHandler(_factory, importers, _artifacts, _importOptions, _clock, _jobs);
        using var services = new ServiceCollection().BuildServiceProvider();
        await _jobs.CompleteAsync(claim!, await handler.ExecuteAsync(new(claim!, services), CancellationToken.None), CancellationToken.None);

        await using var saved = await _factory.CreateDbContextAsync();
        var import = await saved.ListeningHistoryImports.SingleAsync();
        Assert.Equal((1, 1), (import.ImportedRows, import.DuplicateRows));
        Assert.Equal([firstStart, new DateTimeOffset(2026, 7, 3, 12, 0, 0, TimeSpan.Zero)],
            (await saved.ListeningEvents.ToListAsync()).Select(play => play.StartedAt!.Value).Order());
    }

    private async Task<ListeningHistoryImportPreviewResult> PreviewAsync(
        ListeningHistoryImportService service,
        string title,
        string trackId)
    {
        var source = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Row("2026-07-03T12:00:00Z", title, trackId, 180_000, "trackdone", false)
        });
        await using var stream = new MemoryStream(source);
        return await service.PreviewAsync(
            _scope, title + ".json", stream, source.Length, CancellationToken.None);
    }

    private static Dictionary<string, object?> Row(
        string timestamp,
        string title,
        string trackId,
        long milliseconds,
        string reasonEnd,
        bool skipped) => new()
        {
            ["ts"] = timestamp,
            ["username"] = "private-user",
            ["platform"] = "desktop",
            ["ms_played"] = milliseconds,
            ["master_metadata_track_name"] = title,
            ["master_metadata_album_artist_name"] = "Artist",
            ["master_metadata_album_album_name"] = "Album",
            ["spotify_track_uri"] = "spotify:track:" + trackId,
            ["reason_start"] = "trackdone",
            ["reason_end"] = reasonEnd,
            ["skipped"] = skipped,
            ["offline"] = false,
            ["incognito_mode"] = false
        };

    private ListeningEventRecord ImportedEvent(Guid importId, string occurrenceKey) => new()
    {
        Id = Guid.CreateVersion7(),

        OwnerUserId = _scope.OwnerUserId,
        Protocol = _scope.Protocol,
        BackendInstanceId = _scope.BackendInstanceId,

        OccurrenceKey = occurrenceKey,
        State = ListeningEventState.Completed,
        StartedAt = _clock.UtcNow.AddMinutes(-3),
        ListenedAt = _clock.UtcNow,
        UpdatedAt = _clock.UtcNow,
        SourceKind = "import",
        ImportProvenance = $"history-import:{importId:N}:spotify:1:track_finished:online:standard",
        TrackReference = $"spotify:{occurrenceKey}",
        Title = "Imported song",
        Artist = "Imported artist",
        MusicBrainzEnrichmentState = MusicBrainzEnrichmentState.NotRequested,
        Revision = 1
    };

    private PlaybackDeliveryCheckpointEntity Checkpoint(string occurrenceKey, string signalKey) => new()
    {
        Id = Guid.CreateVersion7(),

        OwnerUserId = _scope.OwnerUserId,
        OccurrenceKey = occurrenceKey,
        SignalKey = signalKey,
        TargetId = "fixture-target",
        DetailsJson = "{}",
        UpdatedAt = _clock.UtcNow
    };
}
