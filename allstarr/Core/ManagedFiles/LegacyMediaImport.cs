using System.Globalization;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ManagedFiles;

public sealed record LegacyMediaImportPayload(Guid ImportId);

public sealed class LegacyMediaImport(IDbContextFactory<AllstarrDbContext> factory, IServiceScopeFactory scopes,
    DurableJobQueue jobs, ITrackIdentityService identities, IPlatformClock clock, LegacyMediaInventory inventory)
{
    public const string JobType = "configuration.legacy-media";
    private const string CheckpointKind = "legacy-media-import-checkpoint";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // One attempt records at most this many files (each is read in full for its fingerprint, about a minute for 250
    // songs on an ordinary disk) or walks this many files and folders, then saves its place and continues, so a restart
    // loses little and other jobs get their turn.
    internal int BatchFiles { get; init; } = 250;
    internal int BatchEntries { get; init; } = 20000;
    internal TimeSpan BatchPause { get; init; } = TimeSpan.FromSeconds(1);

    // Next: the next file the preview listed. RootIndex and After: where the walk of the remaining folders stands.
    private sealed record Checkpoint(int Next, int RootIndex, string[]? After, int Handled, int Skipped, int Failed,
        LegacyMediaProblem[] Problems);

    private sealed class ExecutionNotCurrentException() : Exception("The administrator or import execution is no longer current.");

    internal Task<DurableJobEnqueueResult> StageAsync(AllstarrDbContext db, Guid importId, Guid administrator,
        string correlationId, CancellationToken token) => jobs.EnqueueInExistingTransactionAsync(db,
            new DurableJobEnqueueRequest<LegacyMediaImportPayload>(JobType, Key(importId), new(importId), administrator,
                MaxAttempts: 12, CorrelationId: correlationId), token);

    /// <summary>
    /// Queues another run of an applied import when its last run has finished but files are still unrecorded, so
    /// running the import again picks them up; recorded files are left alone. Returns the newest run and whether it
    /// was queued now, or null when the import has no file job.
    /// </summary>
    internal async Task<(Guid JobId, bool Queued)?> ResumeAsync(string sourceSha256, bool previewFoundUnrecorded,
        string correlationId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var receipt = await db.LegacyEnvImports.AsNoTracking().Where(item => item.SourceSha256 == sourceSha256)
            .OrderByDescending(item => item.AppliedAt).Select(item => new { item.Id, item.ActorUserId }).FirstOrDefaultAsync(token);
        if (receipt?.ActorUserId is not { } owner) return null;
        var key = Key(receipt.Id);
        var runs = await db.Jobs.AsNoTracking().Where(item => item.Type == JobType &&
                (item.IdempotencyKey == key || item.IdempotencyKey.StartsWith(key + ":")))
            .Select(item => new { item.Id, item.State, item.CreatedAt }).ToListAsync(token);
        var latest = runs.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).FirstOrDefault();
        if (latest == null) return null;
        if (latest.State is DurableJobState.Pending or DurableJobState.Running or DurableJobState.RetryScheduled ||
            (latest.State == DurableJobState.Succeeded && !previewFoundUnrecorded))
            return (latest.Id, false);
        // The run number makes a repeated request for the same finished run queue one job only.
        var queued = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<LegacyMediaImportPayload>(JobType,
            $"{key}:{runs.Count}", new(receipt.Id), owner, MaxAttempts: 12, CorrelationId: correlationId), token);
        return (queued.JobId, true);
    }

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        try { return await RunAsync(execution, token); }
        // Lost authority stops the run; it is never counted as a problem with a file.
        catch (ExecutionNotCurrentException error) { throw new UnauthorizedAccessException(error.Message); }
    }

    private async Task<DurableJobCompletion> RunAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        var claim = execution.Claim;
        var payload = claim.Payload.Deserialize<LegacyMediaImportPayload>();
        if (payload == null || payload.ImportId == Guid.Empty) return DurableJobCompletion.Failure("legacy_media_invalid", "Preview the legacy files again.");
        await using var db = await factory.CreateDbContextAsync(token);
        await RequireCurrentAsync(db, claim, payload.ImportId, token);
        var receipt = await db.LegacyEnvImports.AsNoTracking().SingleAsync(item => item.Id == payload.ImportId, token);
        LegacyMediaPlan plan;
        using (var provenance = JsonDocument.Parse(receipt.ProvenanceJson))
            plan = provenance.RootElement.GetProperty("media").Deserialize<LegacyMediaPlan>(JsonOptions)
                ?? throw new InvalidOperationException("The saved media inventory is unavailable.");
        var owner = await db.Users.AsNoTracking().SingleAsync(item => item.Id == claim.OwnerUserId, token);
        var checkpointKey = CanonicalCatalogKeys.Hash(claim.JobId.ToString("D"));
        // Stored snapshots are never edited: each save adds the next version and the newest one is the checkpoint.
        var saved = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner.Id &&
            item.ProviderAccountId == null && item.ProviderId == "allstarr" && item.ResourceKind == CheckpointKind &&
            item.ExternalIdHash == checkpointKey).OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(token);
        Checkpoint checkpoint;
        try { checkpoint = saved == null ? new(0, 0, null, 0, 0, 0, []) : JsonSerializer.Deserialize<Checkpoint>(saved.PayloadJson, JsonOptions) ?? throw new JsonException(); }
        catch (JsonException)
        {
            return DurableJobCompletion.Failure("legacy_media_checkpoint_invalid", "The saved file import progress is invalid. Run the import again.");
        }
        // Receipts saved before folders were recorded name their folders through their files.
        var roots = plan.Roots.Count > 0 ? plan.Roots : plan.Files.Select(item => new LegacyMediaRoot(item.RootId, item.RootPath, item.Kept))
            .DistinctBy(item => item.RootPath).ToArray();
        var rootPaths = roots.Select(item => item.RootPath).ToArray();
        var listed = plan.Files.Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
        int? total = plan.MoreThanOnePass ? null : plan.Files.Count;
        var work = 0;
        var walked = 0;

        // Files the preview listed are held to what the preview saw, so a file replaced since then is not recorded.
        while (checkpoint.Next < plan.Files.Count)
        {
            if (work >= BatchFiles) return await PauseAsync();
            token.ThrowIfCancellationRequested();
            var snapshot = plan.Files[checkpoint.Next];
            var (recorded, problem) = await RecordAsync(claim, payload.ImportId, snapshot, token);
            checkpoint = checkpoint with { Next = checkpoint.Next + 1, Handled = checkpoint.Handled + 1 };
            if (problem != null) await FailAsync(snapshot.Path, problem);
            if (recorded || problem != null) { work++; await ProgressAsync(); }
        }

        // The rest of every folder: files past the preview's bound, files added since and files it could not read.
        using var scope = scopes.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<FilePlacementService>();
        for (; checkpoint.RootIndex < roots.Count; checkpoint = checkpoint with { RootIndex = checkpoint.RootIndex + 1, After = null })
        {
            var root = roots[checkpoint.RootIndex];
            if (!inventory.IsAllowed(root.RootPath))
            {
                await FailAsync(root.RootPath, "Its folder is no longer mounted or approved.");
                continue;
            }
            foreach (var entry in inventory.Walk(root, rootPaths, checkpoint.After, token))
            {
                walked++;
                // Files the preview listed were counted above, whatever they have become since.
                var kind = entry.IsFile && listed.Contains(entry.FullPath) ? LegacyMediaEntryKind.Other : entry.Kind;
                string? problem = null;
                var skipped = kind == LegacyMediaEntryKind.Skipped;
                var recorded = false;
                if (kind == LegacyMediaEntryKind.Problem) problem = entry.Reason;
                else if (kind == LegacyMediaEntryKind.Audio && !await IsAllstarrFileAsync(db, entry.FullPath, token))
                {
                    try
                    {
                        entry.File!.Refresh();
                        (recorded, problem) = await RecordAsync(claim, payload.ImportId, inventory.Snapshot(files, root, entry.File!), token);
                    }
                    catch (Exception error) when (LegacyMediaInventory.IsFileProblem(error))
                    {
                        problem = LegacyMediaInventory.Describe(error, entry.FullPath);
                    }
                    checkpoint = checkpoint with { Handled = checkpoint.Handled + 1 };
                }
                if (entry.IsFile) checkpoint = checkpoint with { After = entry.Position };
                if (problem != null) await FailAsync(entry.FullPath, problem);
                else if (skipped)
                {
                    checkpoint = checkpoint with { Skipped = checkpoint.Skipped + 1 };
                    await SaveAsync();
                }
                if (recorded || problem != null) { work++; await ProgressAsync(); }
                if (entry.IsFile && (work >= BatchFiles || walked >= BatchEntries)) return await PauseAsync();
            }
        }

        var recordedHere = await db.Set<LegacyMediaAdoptionRecord>().CountAsync(item => item.ImportId == payload.ImportId, token);
        var recordedBefore = await (from adoption in db.Set<LegacyMediaAdoptionRecord>()
                                    join file in db.ManagedFiles on adoption.ManagedFileId equals file.Id
                                    where adoption.ImportId != payload.ImportId && rootPaths.Contains(file.TargetRootPath)
                                    select adoption.Id).CountAsync(token);
        await SaveAsync();
        var summary = Summary(recordedHere, recordedBefore, checkpoint);
        await execution.ReportProgressAsync(new("completed", summary, checkpoint.Handled, checkpoint.Handled), token);
        return checkpoint.Failed == 0 ? DurableJobCompletion.Success() : DurableJobCompletion.Failure("legacy_media_needs_review", summary);

        async Task FailAsync(string path, string reason)
        {
            checkpoint = checkpoint with
            {
                Failed = checkpoint.Failed + 1,
                Problems = checkpoint.Problems.Length < LegacyMediaInventory.ProblemListLimit
                    ? [.. checkpoint.Problems, inventory.DescribeProblem(path, reason)] : checkpoint.Problems
            };
            await SaveAsync();
        }

        Task ProgressAsync() => execution.ReportProgressAsync(new("adopting", "Verifying original files without moving or changing them.",
            checkpoint.Handled, total), token);

        async Task<DurableJobCompletion> PauseAsync()
        {
            await SaveAsync();
            return DurableJobCompletion.Continue(BatchPause);
        }

        async Task SaveAsync()
        {
            await RequireCurrentAsync(db, claim, payload.ImportId, token);
            var json = JsonSerializer.Serialize(checkpoint, JsonOptions);
            saved = new ExternalMetadataSnapshotRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = owner.Id,
                Protocol = owner.BackendType,
                BackendInstanceId = owner.BackendInstanceId,
                BackendPrincipalId = owner.BackendPrincipalId,
                ProviderId = "allstarr",
                ResourceKind = CheckpointKind,
                ExternalIdHash = checkpointKey,
                SnapshotVersion = (saved?.SnapshotVersion ?? 0) + 1,
                ProviderRevision = "checkpoint",
                PayloadJson = json,
                PayloadSha256 = CanonicalCatalogKeys.Hash(json),
                CorrelationId = claim.CorrelationId,
                RetrievedAt = clock.UtcNow
            };
            db.ExternalMetadataSnapshots.Add(saved);
            await db.SaveChangesAsync(token);
        }
    }

    private static string Summary(int recorded, int recordedBefore, Checkpoint checkpoint)
    {
        static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
        var text = new StringBuilder(recorded == 1 ? "1 original file recorded where it is" : $"{Number(recorded)} original files recorded where they are");
        if (recordedBefore > 0) text.Append(CultureInfo.InvariantCulture, $" ({Number(recordedBefore)} more were recorded by an earlier import)");
        text.Append(CultureInfo.InvariantCulture, $"; {Number(checkpoint.Skipped)} skipped (links, empty files or folders nested too deep)");
        if (checkpoint.Failed == 0) return text.Append('.').ToString();
        text.Append(CultureInfo.InvariantCulture, $"; {Number(checkpoint.Failed)} could not be recorded. Fix them and run the import again; recorded files stay as they are: ");
        text.AppendJoin("; ", checkpoint.Problems.Take(3).Select(item => $"{item.Path} ({item.Reason.TrimEnd('.')})"));
        if (checkpoint.Failed > 3) text.Append(CultureInfo.InvariantCulture, $"; and {Number(checkpoint.Failed - 3)} more");
        return text.Append('.').ToString();
    }

    private static Task<bool> IsAllstarrFileAsync(AllstarrDbContext db, string path, CancellationToken token) =>
        // Files Allstarr placed itself inside an old mount are not version 2 originals.
        db.ManagedFiles.AsNoTracking().AnyAsync(item => item.CanonicalPath == path &&
            item.PlacementMethod != ManagedFilePlacementMethod.Adopted, token);

    private async Task<(bool Recorded, string? Problem)> RecordAsync(DurableJobClaim claim, Guid importId,
        LegacyMediaFileSnapshot snapshot, CancellationToken token)
    {
        try { return (await AdoptAsync(claim, importId, snapshot, token), null); }
        catch (Exception error) when (LegacyMediaInventory.IsFileProblem(error))
        { return (false, LegacyMediaInventory.Describe(error, snapshot.Path)); }
    }

    // Returns false when the file was already recorded.
    private async Task<bool> AdoptAsync(DurableJobClaim claim, Guid importId, LegacyMediaFileSnapshot snapshot, CancellationToken token)
    {
        if (!inventory.IsAllowed(snapshot.RootPath)) throw new IOException("The legacy root is no longer mounted for adoption.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
        var files = scope.ServiceProvider.GetRequiredService<FilePlacementService>();
        await RequireCurrentAsync(db, claim, importId, token);
        var prior = await (from adoption in db.Set<LegacyMediaAdoptionRecord>().AsNoTracking()
                           join file in db.ManagedFiles.AsNoTracking() on adoption.ManagedFileId equals file.Id
                           where file.CanonicalPath == snapshot.Path
                           select file).SingleOrDefaultAsync(token);
        if (prior != null)
        {
            if (prior.RootId != snapshot.RootId || prior.TargetRootPath != snapshot.RootPath || prior.Length != snapshot.Length)
                throw new IOException("The legacy path has a different adoption record.");
            files.VerifyOwnedFileIdentity(EfManagedFileOwnershipStore.Map(prior)!, token);
            return false;
        }
        files.ValidateLegacySnapshot(snapshot);
        var prepared = await files.PrepareLegacyAdoptionAsync(snapshot, clock.UtcNow, token);
        Guid? recordingId = null;
        if (snapshot.ProviderId != null && snapshot.ExternalId != null)
        {
            var actor = new ProviderActorContext(ProviderActorKind.SystemJob, null, durableJobId: claim.JobId, actingForUserId: claim.OwnerUserId);
            var context = new ProviderExecutionContext(actor, snapshot.ProviderId, null,
                new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, false), ProviderExplicitContentPolicy.Allow, true, true, true),
                "legacy-media-adoption", claim.CorrelationId, clock.UtcNow.AddMinutes(2), token);
            recordingId = await identities.RememberSourceAsync(context,
                new(snapshot.ProviderId, ProviderResourceKind.Track, snapshot.ExternalId),
                $"ext-{snapshot.ProviderId}-song-{snapshot.ExternalId}", ProviderIdentityScope.Catalog, cancellationToken: token);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await RequireCurrentAsync(db, claim, importId, token);
        files.ValidateLegacySnapshot(snapshot);
        var fileRecord = await files.AdoptLegacyFileAsync(prepared, snapshot, $"legacy-original:{prepared.Id:N}", token);
        if (!await db.Set<LegacyMediaAdoptionRecord>().AnyAsync(item => item.ManagedFileId == fileRecord.Id, token))
        {
            db.Add(new LegacyMediaAdoptionRecord
            {
                Id = Guid.CreateVersion7(),
                ImportId = importId,
                ManagedFileId = fileRecord.Id,
                CanonicalRecordingId = recordingId,
                ProviderId = snapshot.ProviderId,
                ExternalId = snapshot.ExternalId,
                Kept = snapshot.Kept,
                MetadataJson = JsonSerializer.Serialize(snapshot.Metadata),
                CreatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync(token);
        }
        await RequireCurrentAsync(db, claim, importId, token);
        files.ValidateLegacySnapshot(snapshot);
        await transaction.CommitAsync(token);
        return true;
    }

    private static async Task RequireCurrentAsync(AllstarrDbContext db, DurableJobClaim claim, Guid importId, CancellationToken token)
    {
        var key = Key(importId);
        var valid = await (from job in db.Jobs.AsNoTracking()
                           join user in db.Users.AsNoTracking() on job.OwnerUserId equals (Guid?)user.Id
                           join receipt in db.LegacyEnvImports.AsNoTracking() on (Guid?)user.Id equals receipt.ActorUserId
                           where job.Id == claim.JobId && job.Type == JobType &&
                                 (job.IdempotencyKey == key || job.IdempotencyKey.StartsWith(key + ":")) &&
                                 job.State == DurableJobState.Running && job.AttemptCount == claim.AttemptNumber &&
                                 job.CancellationRequestedAt == null && job.OwnerUserId == claim.OwnerUserId &&
                                 job.ProviderAccountId == null && job.ProviderCapability == null &&
                                 receipt.Id == importId && user.Enabled && user.IsAdmin
                           select job.Id).AnyAsync(token);
        if (!valid) throw new ExecutionNotCurrentException();
    }

    private static string Key(Guid importId) => $"legacy-media:{importId:N}";
}

public sealed class LegacyMediaImportJobHandler(LegacyMediaImport import) : IDurableJobHandler
{
    public string JobType => LegacyMediaImport.JobType;
    public Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken) =>
        import.ExecuteAsync(context, cancellationToken);
}
