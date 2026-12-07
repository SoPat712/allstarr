using allstarr.Services.Common;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Intelligence;

public sealed record ListeningHistoryImportJobPayload(
    Guid ImportId,
    IntelligenceScope Scope,
    string PreviewRevision,
    int Generation);

public sealed class ListeningHistoryImportJobHandler(
    IDbContextFactory<AllstarrDbContext> factory,
    ListeningHistoryImporterRegistry importers,
    ListeningHistoryImportArtifactStore artifacts,
    ListeningHistoryImportOptions options,
    IPlatformClock clock,
    DurableJobQueue jobs, SharedTagQueue? tags = null) : IDurableJobHandler
{
    public const string JobTypeName = "listening-history.import";
    public string JobType => JobTypeName;

    public async Task<DurableJobCompletion> ExecuteAsync(
        DurableJobExecutionContext execution,
        CancellationToken cancellationToken)
    {
        var payload = execution.Claim.Payload.Deserialize<ListeningHistoryImportJobPayload>();
        if (payload == null || payload.ImportId == Guid.Empty || payload.Generation < 1 ||
            payload.PreviewRevision.Length != 64 || !payload.PreviewRevision.All(Uri.IsHexDigit) ||
            execution.Claim.OwnerUserId != payload.Scope.OwnerUserId)
            return DurableJobCompletion.Failure(
                "history_import_job_scope_invalid",
                "The saved history import scope is invalid.");

        ListeningHistoryImportRecord record;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            if (!await IntelligencePolicyService.OwnsBackendAsync(db, payload.Scope, cancellationToken))
                return DurableJobCompletion.Failure("history_import_user_unavailable", "The history import user is unavailable for this backend.");
            record = await Query(db, payload, execution.Claim.JobId).SingleOrDefaultAsync(cancellationToken)
                     ?? throw new ListeningHistoryImportException(
                         "history_import_job_missing",
                         "The saved history import is unavailable.");
            if (record.State == ListeningHistoryImportState.Completed)
            {
                await ListeningHistoryResolution.EnqueueAsync(factory, jobs, payload.Scope, clock.UtcNow, cancellationToken);
                if (tags != null) await tags.EnqueuePendingAsync(cancellationToken);
                artifacts.Delete(record.Id);
                return DurableJobCompletion.Success();
            }
            if (record.State == ListeningHistoryImportState.Cancelled)
            {
                artifacts.Delete(record.Id);
                return DurableJobCompletion.Cancelled();
            }
            if (record.State is not (ListeningHistoryImportState.Pending or ListeningHistoryImportState.Running))
                return DurableJobCompletion.Failure(
                    "history_import_job_state_invalid",
                    "The saved history import is not ready to run.");
            try
            {
                await artifacts.VerifyAsync(record.Id, record.ContentSha256, record.SizeBytes, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (!await CancellationRequestedAsync(execution.Claim.JobId)) throw;
                await CancelAsync(payload, execution.Claim.JobId);
                return DurableJobCompletion.Cancelled();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await FailAsync(payload, execution.Claim.JobId, "history_import_artifact_invalid", cancellationToken);
                artifacts.Delete(record.Id);
                return DurableJobCompletion.Failure(
                    "history_import_artifact_invalid",
                    "The previewed history file is unavailable or changed.");
            }
            record.State = ListeningHistoryImportState.Running;
            record.UpdatedAt = clock.UtcNow;
            record.Revision++;
            await db.SaveChangesAsync(cancellationToken);
        }

        var preview = JsonSerializer.Deserialize<ListeningHistoryImportPreview>(record.PreviewJson)
                      ?? throw new ListeningHistoryImportException(
                          "history_import_preview_invalid",
                          "The saved history import preview is invalid.");
        var accumulator = new ApplyAccumulator(factory, payload, execution, clock, preview.MusicRows);
        try
        {
            var scan = await importers.ScanAsync(
                () => artifacts.OpenRead(payload.ImportId),
                new(record.CreatedAt, options.MaximumRows),
                accumulator.AddAsync,
                cancellationToken);
            await accumulator.FlushAsync(cancellationToken);
            if (scan.Format != record.Format || scan.Rows != preview.FileRows || scan.MusicRows != preview.MusicRows)
            {
                await FailAsync(payload, execution.Claim.JobId, "history_import_preview_changed", cancellationToken);
                artifacts.Delete(payload.ImportId);
                return DurableJobCompletion.Failure(
                    "history_import_preview_changed",
                    "The history file no longer matches its preview.");
            }
            await CompleteAsync(payload, execution.Claim.JobId, cancellationToken);
            await ListeningHistoryResolution.EnqueueAsync(factory, jobs, payload.Scope, clock.UtcNow, cancellationToken);
            if (tags != null) await tags.EnqueuePendingAsync(cancellationToken);
            artifacts.Delete(payload.ImportId);
            await execution.ReportProgressAsync(new(
                "history-import.complete",
                "Listening history import completed.",
                Completed: (int)Math.Min(int.MaxValue, preview.MusicRows),
                Total: (int)Math.Min(int.MaxValue, preview.MusicRows)), cancellationToken);
            return DurableJobCompletion.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!await CancellationRequestedAsync(execution.Claim.JobId)) throw;
            await CancelAsync(payload, execution.Claim.JobId);
            artifacts.Delete(payload.ImportId);
            return DurableJobCompletion.Cancelled();
        }
        catch (ListeningHistoryImportException exception)
        {
            await FailAsync(payload, execution.Claim.JobId, exception.Code, CancellationToken.None);
            return DurableJobCompletion.Failure(exception.Code, exception.Message);
        }
        catch (Exception)
        {
            if (await IsLastAttemptAsync(execution.Claim.JobId, execution.Claim.AttemptNumber))
                await FailAsync(payload, execution.Claim.JobId, "history_import_temporary_failure", CancellationToken.None);
            return DurableJobCompletion.Retry(
                "history_import_temporary_failure",
                "Listening history import will retry after a temporary failure.");
        }
    }

    private async Task<bool> IsLastAttemptAsync(Guid jobId, int attemptNumber)
    {
        await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
        var maxAttempts = await db.Jobs.AsNoTracking().Where(item => item.Id == jobId)
            .Select(item => item.MaxAttempts).SingleAsync(CancellationToken.None);
        return attemptNumber >= maxAttempts;
    }

    private async Task<bool> CancellationRequestedAsync(Guid jobId)
    {
        await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
        return await db.Jobs.AnyAsync(item => item.Id == jobId && item.CancellationRequestedAt != null);
    }

    private async Task CompleteAsync(
        ListeningHistoryImportJobPayload payload,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var record = await Query(db, payload, jobId).SingleAsync(cancellationToken);
        var now = clock.UtcNow;
        record.State = ListeningHistoryImportState.Completed;
        record.CompletedAt = now;
        record.UpdatedAt = now;
        record.Revision++;
        db.AuditEvents.Add(Audit(record, "completed", "success", now));
        // Earlier imports whose plays this one took over are empty now, and listing them would only suggest the plays are there twice.
        var earlier = await db.ListeningHistoryImports.Where(item => item.Id != record.Id && item.OwnerUserId == record.OwnerUserId &&
            item.Protocol == record.Protocol && item.BackendInstanceId == record.BackendInstanceId &&
            item.State == ListeningHistoryImportState.Completed && (item.ImportedRows > 0 || item.DuplicateRows > 0)).ToListAsync(cancellationToken);
        var merged = new List<Guid>();
        foreach (var other in earlier)
        {
            var prefix = $"history-import:{other.Id:N}:";
            if (await db.ListeningEvents.AnyAsync(item => item.OwnerUserId == other.OwnerUserId && item.ImportProvenance != null &&
                item.ImportProvenance.StartsWith(prefix), cancellationToken)) continue;
            db.AuditEvents.Add(Audit(other, "merged", "success", now));
            db.ListeningHistoryImports.Remove(other);
            merged.Add(other.Id);
        }
        await db.SaveChangesAsync(cancellationToken);
        foreach (var id in merged) artifacts.Delete(id);
    }

    private async Task CancelAsync(ListeningHistoryImportJobPayload payload, Guid jobId)
    {
        await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
        var record = await Query(db, payload, jobId).SingleOrDefaultAsync(CancellationToken.None);
        if (record == null || record.State == ListeningHistoryImportState.Completed) return;
        var now = clock.UtcNow;
        record.State = ListeningHistoryImportState.Cancelled;
        record.CompletedAt = now;
        record.UpdatedAt = now;
        record.Revision++;
        db.AuditEvents.Add(Audit(record, "cancelled", "success", now));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task FailAsync(
        ListeningHistoryImportJobPayload payload,
        Guid jobId,
        string code,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var record = await Query(db, payload, jobId).SingleOrDefaultAsync(cancellationToken);
        if (record == null || record.State is ListeningHistoryImportState.Completed or ListeningHistoryImportState.Cancelled) return;
        var now = clock.UtcNow;
        record.State = ListeningHistoryImportState.Failed;
        record.CompletedAt = now;
        record.UpdatedAt = now;
        record.Revision++;
        db.AuditEvents.Add(Audit(record, "failed", code, now));
        await db.SaveChangesAsync(cancellationToken);
    }

    private static IQueryable<ListeningHistoryImportRecord> Query(
        AllstarrDbContext db,
        ListeningHistoryImportJobPayload payload,
        Guid jobId) =>
        db.ListeningHistoryImports.Where(item => item.Id == payload.ImportId &&
            item.OwnerUserId == payload.Scope.OwnerUserId &&
            item.Protocol == payload.Scope.Protocol && item.BackendInstanceId == payload.Scope.BackendInstanceId &&
            item.JobId == jobId &&
            item.PreviewRevision == payload.PreviewRevision && item.ApplyGeneration == payload.Generation &&
            db.Users.Any(user => user.Id == payload.Scope.OwnerUserId && user.Enabled &&
                user.BackendType == payload.Scope.Protocol && user.BackendInstanceId == payload.Scope.BackendInstanceId));

    private static string? Identifier(CanonicalRecordingRecord? recording, string kind) =>
        recording?.Identifiers.FirstOrDefault(item => item.Kind == kind)?.Value;

    internal static ListeningEventRecord CreateEvent(
        ListeningHistoryImportJobPayload payload,
        ListeningHistoryImportRow row,
        string occurrenceKey,
        ProviderTrackIdentityRecord? identity,
        CanonicalRecordingRecord? canonical,
        LibraryTrackRecord? libraryTrack)
    {
        var completed = row.Classification == ListeningHistoryImportClassification.Completed;
        return new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = payload.Scope.OwnerUserId,
            Protocol = payload.Scope.Protocol,
            BackendInstanceId = payload.Scope.BackendInstanceId,
            OccurrenceKey = occurrenceKey,
            State = row.Classification switch
            {
                ListeningHistoryImportClassification.Completed => ListeningEventState.Completed,
                ListeningHistoryImportClassification.Skipped => ListeningEventState.Skipped,
                _ => ListeningEventState.Abandoned
            },
            StartedAt = row.StartedAt,
            ListenedAt = completed ? row.ListenedAt : null,
            UpdatedAt = row.ListenedAt,
            PositionTicks = row.MillisecondsPlayed * TimeSpan.TicksPerMillisecond,
            DurationMilliseconds = libraryTrack?.DurationMilliseconds ?? row.DurationMilliseconds,
            ClientClass = row.Client,
            SourceKind = "import",
            ImportProvenance = $"history-import:{payload.ImportId:N}:{row.SourceService}:{row.Sequence}:{row.ReasonCode}:{(row.Offline ? "offline" : "online")}:{(row.PrivateSession ? "private" : "standard")}",
            TrackReference = libraryTrack == null ? $"{row.SourceService}:{row.SourceItemKey}" : $"library:{libraryTrack.Id:N}",
            Title = row.Title,
            Artist = row.Artist,
            Album = row.Album,
            RecordingMusicBrainzId = libraryTrack?.MusicBrainzRecordingId ?? Identifier(canonical, RecordingIdentifierKinds.MusicBrainz) ?? row.RecordingMusicBrainzId,
            Isrc = libraryTrack?.Isrc ?? Identifier(canonical, RecordingIdentifierKinds.Isrc),
            MusicBrainzEnrichmentState = MusicBrainzEnrichmentState.NotRequested,
            CanonicalRecordingId = canonical?.Id,
            LibraryTrackId = libraryTrack?.Id,
            ProviderId = row.SourceService,
            ProviderAccountId = identity?.ProviderAccountId,
            ProviderTrackIdentityId = identity?.Id,
            ProviderTrackReference = row.ProviderTrackReference,
            Revision = 1
        };
    }

    private static AuditEventRecord Audit(
        ListeningHistoryImportRecord record,
        string action,
        string outcome,
        DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = record.OwnerUserId,
            Category = "listening-history-import",
            Action = action,
            Outcome = outcome,
            CorrelationId = record.Id.ToString("N"),
            DetailsJson = JsonSerializer.Serialize(new
            {
                importId = record.Id,
                record.ApplyGeneration,
                record.NextSequence,
                record.ImportedRows,
                record.DuplicateRows,
                record.ResolvedRows,
                record.UnresolvedRows,
                sourceProvider = record.Format,
                runId = record.JobId,
                durationMilliseconds = Math.Max(0L, (long)(now - record.CreatedAt).TotalMilliseconds),
                reasonCode = outcome == "success" ? $"history_import_{action}" : outcome
            }),
            CreatedAt = now
        };

    private sealed class ApplyAccumulator(
        IDbContextFactory<AllstarrDbContext> factory,
        ListeningHistoryImportJobPayload payload,
        DurableJobExecutionContext execution,
        IPlatformClock clock,
        long total)
    {
        private readonly Guid jobId = execution.Claim.JobId;
        private readonly List<ListeningHistoryImportRow> _rows = new(500);
        private long _nextSequence = -1;
        private DateTimeOffset? _retentionCutoff;
        private bool _retentionLoaded;

        public async ValueTask AddAsync(ListeningHistoryImportRow row, CancellationToken cancellationToken)
        {
            if (_nextSequence < 0)
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                _nextSequence = await Query(db, payload, jobId)
                    .Select(item => item.NextSequence)
                    .SingleAsync(cancellationToken);
            }
            if (row.Sequence <= _nextSequence) return;
            _rows.Add(row);
            if (_rows.Count == 500) await FlushAsync(cancellationToken);
        }

        public async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (_rows.Count == 0) return;
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var import = await Query(db, payload, jobId).SingleAsync(cancellationToken);
            if (import.State == ListeningHistoryImportState.Cancelled)
                throw new OperationCanceledException(cancellationToken);

            if (!_retentionLoaded)
            {
                var retentionDays = await IntelligencePolicyService.Query(db, payload.Scope).AsNoTracking()
                    .Select(item => (int?)item.RetentionDays)
                    .SingleOrDefaultAsync(cancellationToken);
                _retentionCutoff = retentionDays == null
                    ? null
                    : IntelligencePolicyService.RetentionCutoff(clock.UtcNow, retentionDays.Value);
                _retentionLoaded = true;
            }
            var retainedRows = _retentionCutoff is { } cutoff
                ? _rows.Where(row => row.ListenedAt >= cutoff).ToArray()
                : _rows.ToArray();
            var occurrenceKeys = retainedRows.Select(row => ListeningHistoryImportService.OccurrenceKey(payload.Scope, row)).ToArray();
            var existingRows = await db.ListeningEvents.AsNoTracking().Where(item =>
                    item.OwnerUserId == payload.Scope.OwnerUserId &&
                    occurrenceKeys.Contains(item.OccurrenceKey))
                .Select(item => new { item.Id, item.OccurrenceKey, item.SourceKind, item.ImportProvenance }).ToListAsync(cancellationToken);
            var existing = existingRows.Select(item => item.OccurrenceKey).ToHashSet();
            // A play an earlier import already brought in now belongs to this one, so that import can go once nothing is left in it.
            var own = $"history-import:{payload.ImportId:N}:";
            var taken = existingRows.Where(item => item.SourceKind == "import" && item.ImportProvenance is { Length: > 48 } provenance &&
                provenance.StartsWith("history-import:", StringComparison.Ordinal) && !provenance.StartsWith(own, StringComparison.Ordinal))
                .Select(item => item.Id).ToArray();
            if (taken.Length > 0)
                await db.ListeningEvents.Where(item => taken.Contains(item.Id))
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.ImportProvenance, item => own + item.ImportProvenance!.Substring(48)), cancellationToken);
            var externalHashes = retainedRows.Select(ListeningHistoryImportService.ProviderIdentityHash)
                .OfType<string>().Distinct().ToArray();
            var identities = externalHashes.Length == 0
                ? []
                : await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
                        ListeningHistoryImportService.IdentityProviders.Contains(item.ProviderId) &&
                        item.ResourceKind == ProviderResourceKind.Track && item.Scope == ProviderIdentityScope.Catalog &&
                        externalHashes.Contains(item.ExternalIdHash))
                    .OrderBy(item => item.CatalogNamespace).ThenBy(item => item.Id)
                    .ToListAsync(cancellationToken);
            var identityByHash = identities.GroupBy(item => item.ExternalIdHash)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var canonicalIds = identities.Select(item => item.CanonicalRecordingId).Distinct().ToArray();
            var recordingMbids = retainedRows.Select(item => item.RecordingMusicBrainzId).OfType<string>().Distinct().ToArray();
            var canonicals = canonicalIds.Length == 0 && recordingMbids.Length == 0
                ? []
                : await db.CanonicalRecordings.AsNoTracking().Include(item => item.Identifiers).Where(item =>
                        canonicalIds.Contains(item.Id) ||
                        item.Identifiers.Any(identifier =>
                            identifier.Kind == RecordingIdentifierKinds.MusicBrainz &&
                            recordingMbids.Contains(identifier.Value)))
                    .ToListAsync(cancellationToken);
            var canonicalById = canonicals.ToDictionary(item => item.Id);
            var canonicalByMbid = canonicals
                .Select(item => (item, mbid: Identifier(item, RecordingIdentifierKinds.MusicBrainz)))
                .Where(item => item.mbid != null)
                .GroupBy(item => item.mbid!)
                .ToDictionary(group => group.Key, group => group.First().item, StringComparer.Ordinal);
            var resolvedCanonicalIds = canonicals.Select(item => item.Id).ToArray();
            var libraryTracks = resolvedCanonicalIds.Length == 0
                ? []
                : await db.LibraryTracks.AsNoTracking().Where(item =>
                        item.OwnerUserId == payload.Scope.OwnerUserId && item.Protocol == payload.Scope.Protocol &&
                        item.BackendInstanceId == payload.Scope.BackendInstanceId &&
                        item.CanonicalRecordingId != null && resolvedCanonicalIds.Contains(item.CanonicalRecordingId.Value))
                    .OrderBy(item => item.Id).ToListAsync(cancellationToken);
            var libraryByCanonical = libraryTracks.GroupBy(item => item.CanonicalRecordingId!.Value)
                .ToDictionary(group => group.Key, group => group.First());

            // A play another source already brought in counts once, when this export's times are too rough to tell them apart.
            var nearby = await NearbyPlaysAsync(db, import.Format, retainedRows, own, cancellationToken);
            long imported = 0, duplicates = 0, resolved = 0, unresolved = 0;
            foreach (var row in retainedRows)
            {
                var occurrenceKey = ListeningHistoryImportService.OccurrenceKey(payload.Scope, row);
                if (existing.Contains(occurrenceKey) || nearby?.Invoke(row) == true)
                {
                    duplicates++;
                    continue;
                }
                ProviderTrackIdentityRecord? identity = null;
                var externalHash = ListeningHistoryImportService.ProviderIdentityHash(row);
                if (externalHash != null)
                    identityByHash.TryGetValue(externalHash, out identity);
                LibraryTrackRecord? libraryTrack = null;
                CanonicalRecordingRecord? canonical = null;
                if (identity != null)
                {
                    canonicalById.TryGetValue(identity.CanonicalRecordingId, out canonical);
                }
                else if (row.RecordingMusicBrainzId != null)
                {
                    canonicalByMbid.TryGetValue(row.RecordingMusicBrainzId, out canonical);
                }
                if (canonical != null) libraryByCanonical.TryGetValue(canonical.Id, out libraryTrack);
                db.ListeningEvents.Add(ListeningHistoryImportJobHandler.CreateEvent(
                    payload, row, occurrenceKey, identity, canonical, libraryTrack));
                imported++;
                if (canonical == null) unresolved++; else resolved++;
            }
            _nextSequence = _rows.Max(row => row.Sequence);
            import.NextSequence = _nextSequence;
            import.ImportedRows += imported;
            import.DuplicateRows += duplicates;
            import.ResolvedRows += resolved;
            import.UnresolvedRows += unresolved;
            import.UpdatedAt = clock.UtcNow;
            import.Revision++;
            await db.SaveChangesAsync(cancellationToken);
            await execution.ReportProgressAsync(new("history-import.applying", "Importing listening history.",
                (int)Math.Min(int.MaxValue, import.ImportedRows + import.DuplicateRows),
                (int)Math.Min(int.MaxValue, total)), cancellationToken);
            _rows.Clear();
        }

        private async Task<Func<ListeningHistoryImportRow, bool>?> NearbyPlaysAsync(AllstarrDbContext db, string format,
            IReadOnlyList<ListeningHistoryImportRow> rows, string own, CancellationToken cancellationToken)
        {
            if (ListeningHistoryDuplicateWindows.For(format) is not { } window || rows.Count == 0) return null;
            var from = rows.Min(row => row.ListenedAt) - window;
            var to = rows.Max(row => row.ListenedAt) + window;
            var scope = payload.Scope;
            var plays = (await db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == scope.OwnerUserId &&
                    item.Protocol == scope.Protocol && item.BackendInstanceId == scope.BackendInstanceId &&
                    (item.ImportProvenance == null || !item.ImportProvenance.StartsWith(own)) &&
                    (item.ListenedAt >= from && item.ListenedAt <= to || item.StartedAt >= from && item.StartedAt <= to))
                .Select(item => new { item.Title, item.Artist, item.ListenedAt, item.StartedAt }).ToListAsync(cancellationToken))
                .GroupBy(item => SongKey(item.Title, item.Artist), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(item => item.ListenedAt ?? item.StartedAt).OfType<DateTimeOffset>().ToArray(),
                    StringComparer.Ordinal);
            return row => plays.TryGetValue(SongKey(row.Title, row.Artist), out var times) &&
                times.Any(time => (time - row.ListenedAt).Duration() <= window);
        }

        private static string SongKey(string? title, string? artist) =>
            FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(title ?? "")) + "\u001f" +
            FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(artist).FirstOrDefault() ?? "");
    }
}
