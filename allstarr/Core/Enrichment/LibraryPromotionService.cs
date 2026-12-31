using allstarr.Core.Playback;
using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Downloads;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed record PromoteSongRequest(Guid RecordingId, Guid ArtifactId, Guid RootId, string BackendLibraryId,
    string RequestKey, Guid? CredentialReferenceId = null)
{
    public string? Unit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? NamingYear { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestedItemId { get; init; }
}
public sealed record PromotionPreview(string DestinationPath, string[] Steps, long Size)
{
    public bool CanAddDirectly { get; init; }
    public bool RequiresDestinationChoice { get; init; }
    public int? NamingYear { get; init; }
    public PromotionDestinationYearChoice[] DestinationChoices { get; init; } = [];
    public PromotionAlbumSummary? Album { get; init; }
    public int AlreadyInLibrary { get; init; }
    public IReadOnlyList<PromotionCopyPreview> BestCopies { get; init; } = [];
    public IReadOnlyList<PromotionProfileStep> ProfileSteps { get; init; } = [];
    public string? BackendLibraryId { get; init; }
    public Guid? RootId { get; init; }
}

/// <summary>What a run from before albums saved as its plan: one song. Such runs are only shown now.</summary>
internal sealed record SingleSongPlan(ManagedTrackPathValues Track, string Provider);

public sealed partial class LibraryPromotionService(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs,
    PromotionRoots roots, ProviderDownloadWorkspaceOptions workspaces,
    IServiceScopeFactory scopes, IManagedMetadataWriter writer, AudioQualityAnalyzer analyzer,
    IBackendLibraryAccessResolver libraryAccess, IPromotionCatalog promotionCatalog, IPromotionAcquisition promotionAcquisition,
    ITrackIdentityService? identities = null, IPlaybackMetadataResolver? artwork = null, PromotionProfiles? profiles = null,
    IProtocolLyricsResolver? lyrics = null, PromotionReplayGain? replayGain = null, MediaConversionGate? conversions = null,
    allstarr.Core.ClientEvents.IClientEventPublisher? events = null,
    BackendLibraryCatalogScannerResolver? scanners = null, TimeProvider? time = null,
    IProtocolProviderGateway? providers = null, allstarr.Core.Notifications.IListenerNotifications? notifications = null,
    ILogger<LibraryPromotionService>? logger = null, IDownloadPacing? pacing = null) : IDurableJobHandler
{
    public const string JobType = "library.promote";
    // One addition's pass at a time.
    private readonly SemaphoreSlim gate = new(1, 1);
    // Held briefly while a review or resume saves its change, and by a pass as it starts and ends.
    private readonly SemaphoreSlim changes = new(1, 1);
    string IDurableJobHandler.JobType => JobType;

    public async Task<PromotionPreview> PreviewAsync(ProtocolExecutionContext context, PromoteSongRequest request,
        CancellationToken token = default)
    {
        var canAddDirectly = await CanAddDirectlyAsync(context, token);
        return (await PreviewAlbumAsync(context, request, token)) with { CanAddDirectly = canAddDirectly };
    }

    public async Task<PromotionRunRecord> GetAsync(ProtocolExecutionContext context, Guid id, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var run = await OwnedAsync(db, context, id, token);
        var job = await db.Jobs.AsNoTracking().SingleAsync(item => item.Id == run.JobId, token);
        if (run.Outcome is "Queued" or "Running" && job.State is DurableJobState.Failed or DurableJobState.Cancelled)
        {
            run.Outcome = job.State == DurableJobState.Failed ? "Failed" : "Cancelled";
            run.Reason = job.LastErrorMessage ?? "The durable job stopped before placement completed.";
        }
        HydrateTracks(run);
        await ProjectHandoverAsync(db, run, token);
        return run;
    }

    public async Task<PromotionRunRecord> ApproveAsync(ProtocolExecutionContext context, Guid id, string reason,
        CancellationToken token = default)
    {
        var run = await GetAsync(context, id, token);
        if (run.Tracks.Count != 1) throw new PromotionException(PromotionFailure.InvalidRequest);
        return await ReviewAsync(context, id, run.Tracks[0].RecordingId, "add-anyway", reason, token);
    }

    public async Task<PromotionRunRecord> CancelAsync(ProtocolExecutionContext context, Guid id, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var run = await OwnedAsync(db, context, id, token);
        await jobs.RequestCancellationAsync(run.JobId, run.OwnerUserId, token);
        // The job is already told to stop. A pass of another addition can hold the gate for a whole album, so the
        // cancel waits only a short while and then records itself without it; the revision check keeps a pass of
        // this addition from writing over it.
        var entered = await gate.WaitAsync(CancelWait, token);
        try
        {
            // Songs the host stopped moving into place are kept, as the placed songs are; no pass of this addition is left
            // to take them over.
            Dictionary<Guid, ManagedFileRecord> cutShort = entered || passing?.Run != run.Id ? await AdoptCutShortAsync(run, token) : [];
            for (var attempt = 0; ; attempt++)
            {
                await db.Entry(run).ReloadAsync(token);
                if (ReadAlbum(run) is { } album)
                {
                    foreach (var track in album.Tracks)
                    {
                        if (track.ManagedFileId == null && cutShort.TryGetValue(track.RecordingId, out var kept))
                        {
                            track.ManagedFileId = kept.Id;
                            track.DestinationPath = kept.CanonicalPath;
                            run.ManagedFileId ??= kept.Id;
                        }
                        if (track.AcquisitionJobId is { } downloadJob) await jobs.RequestCancellationAsync(downloadJob, run.OwnerUserId, token);
                        if (track.Outcome is "Placed" or "Skipped") continue;
                        track.Outcome = "Cancelled";
                        track.Reason = track.ManagedFileId == null ? "Cancelled before this song was added." : "Cancelled; the placed library file is retained.";
                        track.Steps = track.Steps.Select(step => step.Outcome is "Running" or "Queued" or "Pending" or "Needs review"
                            ? step with { Outcome = "Cancelled", Reason = "Cancelled before this step finished." } : step).ToList();
                    }
                    run.PlanJson = JsonSerializer.Serialize(album);
                    run.Tracks = album.Tracks;
                }
                // A pass of this addition still holding the gate removes the private files itself once it stops.
                if (entered || passing?.Run != run.Id) Cleanup(run.Id);
                if (run.Outcome == "Placed") return run;
                run.Outcome = "Cancelled";
                run.Reason = run.ManagedFileId == null ? "Cancelled; private working files removed." : "Cancelled; the placed library file is retained.";
                run.Revision++;
                try
                {
                    await db.SaveChangesAsync(token);
                    break;
                }
                catch (DbUpdateConcurrencyException) when (!entered && attempt < 3) { }
            }
            await SynchronizeRequestsForRunAsync(run.Id, token);
            await PublishRunAsync(run, token);
            await GiveTurnsBackAsync(run.Id, token);
            return run;
        }
        finally { if (entered) gate.Release(); }
    }

    // The cancelled songs may have held turns on a paced account for hours ahead; the downloads behind them move up.
    // The addition is already cancelled, so a busy database here only leaves the turns to the next download that asks.
    private async Task GiveTurnsBackAsync(Guid runId, CancellationToken token)
    {
        if (pacing == null) return;
        try { await pacing.MoveUpAsync(token); }
        catch (Exception error) when (error is DbUpdateException or System.Data.Common.DbException)
        {
            logger?.LogWarning("The download turns of cancelled addition {RunId} could not be given back yet ({Kind})",
                runId, error.GetType().Name);
        }
    }

    // The library files of this addition's songs whose move into place the host cut short, taken over now, by song. A file
    // that cannot be taken over is left to a resume, which tries again; it never stops the cancel.
    private async Task<Dictionary<Guid, ManagedFileRecord>> AdoptCutShortAsync(PromotionRunRecord run, CancellationToken token)
    {
        if (ReadAlbum(run) is not { } album) return [];
        var request = JsonSerializer.Deserialize<PromoteSongRequest>(run.RequestJson)!;
        var rootId = request.RootId == Guid.Empty ? album.Profile.LibraryRootId ?? Guid.Empty : request.RootId;
        var prefix = $"promotion:{run.Id:N}:";
        try
        {
            using var scope = scopes.CreateScope();
            var adopted = await scope.ServiceProvider.GetRequiredService<FilePlacementService>()
                .AdoptCutShortPlacementsAsync(new(rootId, run.RootPath, run.OwnerUserId), prefix, token);
            var songs = new Dictionary<Guid, ManagedFileRecord>();
            foreach (var (key, file) in adopted)
                if (Guid.TryParseExact(key[prefix.Length..], "N", out var recording)) songs[recording] = file;
            return songs;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger?.LogWarning("Addition {RunId} left a song it was moving into the library that could not be taken over ({Kind})",
                run.Id, error.GetType().Name);
            return [];
        }
    }

    internal TimeSpan CancelWait { get; set; } = TimeSpan.FromSeconds(10);
    // The pass holding the gate, if any: the addition it works on, the way to stop it at its current step, and its end.
    private sealed record Pass(Guid Run, CancellationTokenSource Interrupt)
    {
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private volatile Pass? passing;

    // A review or resume waits for no other addition's pass. A pass of this same addition is stopped at its current
    // step and carries on afterwards from its last saved one: a pass over a long album runs for many minutes, longer
    // than a proxy in front of the server waits for an answer. No pass starts until the returned lease is released.
    private async Task<IDisposable> ChangeAsync(ProtocolExecutionContext context, Guid runId, CancellationToken token)
    {
        await using (var db = await factory.CreateDbContextAsync(token)) await OwnedAsync(db, context, runId, token);
        while (true)
        {
            await changes.WaitAsync(token);
            if (passing is not { } pass || pass.Run != runId) return new Lease(changes);
            pass.Interrupt.Cancel();
            changes.Release();
            await pass.Ended.Task.WaitAsync(token);
        }
    }

    private sealed class Lease(SemaphoreSlim held) : IDisposable
    {
        public void Dispose() => held.Release();
    }

    // A cancel that could not wait for this addition's own pass leaves its private files to the pass, which removes
    // them as it stops.
    private async Task CleanupCancelledAsync(Guid id)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            if (await db.Set<PromotionRunRecord>().AnyAsync(item => item.Id == id && item.Outcome == "Cancelled")) Cleanup(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Data.Common.DbException) { }
    }

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        var id = execution.Claim.Payload.Deserialize<Guid>();
        await gate.WaitAsync(token);
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pass = new Pass(id, interrupt);
        try
        {
            // A change to an addition that is being saved is finished first, so the pass reads it.
            await changes.WaitAsync(token);
            passing = pass;
            changes.Release();
            await using var db = await factory.CreateDbContextAsync(token);
            var run = await db.Set<PromotionRunRecord>().SingleOrDefaultAsync(item => item.Id == id &&
                item.OwnerUserId == execution.Claim.OwnerUserId && item.JobId == execution.Claim.JobId, token);
            if (run == null || run.Outcome == "Cancelled") return DurableJobCompletion.Cancelled();
            if (run.Outcome == "Placed") { Cleanup(id); return DurableJobCompletion.Success(); }
            var album = ReadAlbum(run) ?? throw new PromotionException(PromotionFailure.InvalidRequest);
            return await ExecuteAlbumAsync(db, run, album, execution, interrupt.Token);
        }
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // A review or resume of this addition stopped the pass. When it queued a pass of its own this job ends at
            // its next run; otherwise the addition goes on from its last saved step.
            return DurableJobCompletion.Continue(TimeSpan.FromSeconds(2));
        }
        catch (LocalCapacityException)
        {
            return DurableJobCompletion.Retry("local-capacity-unavailable", "Audio checking capacity is full; this promotion will retry.", TimeSpan.FromSeconds(5));
        }
        catch (BackendLibraryAccessException error) when (error.Retryable)
        {
            return DurableJobCompletion.WaitUntil("media-server-unavailable", error.Message, (time ?? TimeProvider.System).GetUtcNow().AddMinutes(1));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var run = await db.Set<PromotionRunRecord>().SingleOrDefaultAsync(item => item.Id == id, token);
            // A run cancelled while this pass was stopping stays cancelled.
            if (run != null && run.Outcome != "Cancelled")
            {
                var placed = run.Outcome == "Placed";
                if (!placed) run.Outcome = "Failed";
                run.Reason = placed ? "Placed and refresh queued; private workspace cleanup will retry." :
                    SafeOperationalText.Sanitize(error.Message, 500) ?? "Promotion stopped; review the source and destination.";
                run.Revision++;
                await db.SaveChangesAsync(token);
                await PublishRunAsync(run, token);
                if (placed) return DurableJobCompletion.Retry("promotion_cleanup_pending", run.Reason);
            }
            return DurableJobCompletion.Failure("promotion_stopped", run?.Reason);
        }
        finally
        {
            try
            {
                if (!token.IsCancellationRequested) await SynchronizeRequestsForRunAsync(id, token);
                await CleanupCancelledAsync(id);
            }
            finally
            {
                await changes.WaitAsync(CancellationToken.None);
                if (passing == pass) passing = null;
                changes.Release();
                pass.Ended.TrySetResult();
                gate.Release();
            }
        }
    }

    private string Workspace(Guid id)
    {
        var path = Path.Combine(Path.GetFullPath(workspaces.RootPath), "promotions", id.ToString("N"));
        PromotionRoots.RejectLinks(path);
        return path;
    }

    private void Cleanup(Guid id)
    {
        var path = Workspace(id);
        if (!Directory.Exists(path)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            PromotionRoots.RejectLinks(entry);
            if (Directory.Exists(entry))
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(entry))
                {
                    PromotionRoots.RejectLinks(child);
                    if (Directory.Exists(child)) throw new IOException("Unexpected directory in the private workspace.");
                }
            }
        }
        Directory.Delete(path, true);
    }

    private static async Task VerifyAsync(string path, string hash, long length, CancellationToken token)
    {
        PromotionRoots.RejectLinks(path);
        try
        {
            await using var stream = File.OpenRead(path);
            if (stream.Length != length || Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)) != hash)
                throw new PromotionException(PromotionFailure.SourceChanged);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { throw new PromotionException(PromotionFailure.SourceChanged); }
    }

    private static async Task AuthorizeAsync(AllstarrDbContext db, ProtocolExecutionContext context, CancellationToken token)
    {
        if (context.Principal == null || !await db.Users.AnyAsync(item => item.Id == context.Principal.UserId && item.Enabled &&
            item.BackendInstanceId == context.BackendInstanceId && item.BackendPrincipalId == context.VerifiedBackendPrincipalId, token))
            throw new UnauthorizedAccessException("An active linked backend user is required.");
    }

    private static async Task<PromotionRunRecord> OwnedAsync(AllstarrDbContext db, ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await AuthorizeAsync(db, context, token);
        var run = await db.Set<PromotionRunRecord>().SingleOrDefaultAsync(item => item.Id == id, token) ?? throw new KeyNotFoundException();
        var actor = context.Principal!.UserId;
        if (run.OwnerUserId != actor && !await db.Users.AnyAsync(item => item.Id == actor && item.IsAdmin, token))
            throw new UnauthorizedAccessException("Only the owner or an administrator can review this promotion.");
        return run;
    }
}
