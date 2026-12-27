using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Core.Protocols;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed record LibraryRecordingLinkPayload(Guid UserId)
{
    public Guid[]? RecordingIds { get; init; }
    public string? BackendLibraryId { get; init; }
    public bool RemoveKeptCopy { get; init; }
    public DateTimeOffset? ConfirmBy { get; init; }
    /// <summary>Where each recording's new file was put, as a path inside the library's folder.</summary>
    public Dictionary<Guid, string>? Placed { get; init; }
    /// <summary>The library item each recording was found to be already, by the media server's id.</summary>
    public Dictionary<Guid, string>? Known { get; init; }
    public allstarr.Core.Enrichment.ReplacedSongFile? Replaced { get; init; }
}

public sealed class LibraryRecordingLinkQueue(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs,
    IBackendLibraryAccessResolver? libraryAccess = null)
{
    public const string JobType = "recording.library-link";
    // Songs known before their album counted as evidence are compared once more, so this pass has a name of its own.
    internal const string CompletionAction = "library-recording-link.albums.complete";
    internal const string LegacyCompletionAction = "library-recording-link.complete";

    public async Task<int> EnqueuePendingAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var users = await db.Users.AsNoTracking().Where(user => user.Enabled &&
            (libraryAccess != null || db.LibraryTracks.Any(track => track.OwnerUserId == user.Id)) &&
            !db.AuditEvents.Any(item => item.ActorUserId == user.Id && item.Action == CompletionAction))
            .Select(user => user.Id).ToArrayAsync(cancellationToken);
        var queued = 0;
        foreach (var user in users)
        {
            if (libraryAccess != null && !await LibraryTrackAccess.Query(db,
                    await libraryAccess.ResolveUserAsync(user, cancellationToken)).AnyAsync(cancellationToken)) continue;
            var receipt = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<LibraryRecordingLinkPayload>(
                JobType, "existing-library-albums", new(user), user, Priority: -100,
                CorrelationId: "library-recording-link"), cancellationToken);
            if (receipt.Created) queued++;
        }
        return queued;
    }
}

public sealed partial class LibraryRecordingLinkJobHandler(ITrackIdentityService identities,
    IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock, RecordingKeptFiles? kept = null,
    IBackendLibraryAccessResolver? libraryAccess = null, BackendLibraryCatalogScannerResolver? scanners = null,
    allstarr.Core.Playlists.IBackendPlaylistTargetResolver? targets = null,
    allstarr.Core.Enrichment.LibraryPromotionService? promotions = null, ILibraryIndexService? index = null,
    allstarr.Core.Music.AddedSongLyrics? lyrics = null, ILogger<LibraryRecordingLinkJobHandler>? logger = null,
    allstarr.Core.Enrichment.ISongPlaylists? playlists = null) : IDurableJobHandler
{
    public string JobType => LibraryRecordingLinkQueue.JobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken cancellationToken)
    {
        LibraryRecordingLinkPayload? payload;
        try { payload = execution.Claim.Payload.Deserialize<LibraryRecordingLinkPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload?.UserId is not { } user || user == Guid.Empty || execution.Claim.OwnerUserId != user)
            return DurableJobCompletion.Failure("library_recording_link_invalid", "The saved library linking request is invalid.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (payload.RecordingIds is { Length: > 0 } recordings)
        {
            if (recordings.Length > 256 || string.IsNullOrWhiteSpace(payload.BackendLibraryId))
                return DurableJobCompletion.Failure("library_recording_link_invalid", "The release linking request is invalid.");
            // The replaced song's old file is back, or yet another one took its place: that swap brought its own request.
            if (payload.Replaced is { } gone && !File.Exists(gone.Path)) return DurableJobCompletion.Success();
            var promotionActor = new ProviderActorContext(ProviderActorKind.SystemJob, null,
                durableJobId: execution.Claim.JobId, actingForUserId: user);
            var listener = await db.Users.AsNoTracking().SingleAsync(item => item.Id == user && item.Enabled, cancellationToken);
            var confirmBy = payload.ConfirmBy ?? (await db.Jobs.AsNoTracking().SingleAsync(
                item => item.Id == execution.Claim.JobId, cancellationToken)).CreatedAt.AddMinutes(10);
            var placedPaths = payload.Placed;
            // Why each song still waits, for the log: the job's own message only says that something does.
            var waiting = new Dictionary<Guid, string>();
            void Wait(Guid id, string reason)
            {
                waiting[id] = reason;
                logger?.LogInformation("Library add {JobId} is still waiting for recording {RecordingId}: {Reason}; placed file {PlacedPath}",
                    execution.Claim.JobId, id, reason, placedPaths?.GetValueOrDefault(id));
            }
            DurableJobCompletion Pending(string reason)
            {
                if (clock.UtcNow < confirmBy) return DurableJobCompletion.Defer("library_recording_scan_pending", reason, TimeSpan.FromSeconds(30));
                logger?.LogWarning("Library add {JobId} was not confirmed after ten minutes: {Reason} Still waiting: {Waiting}",
                    execution.Claim.JobId, reason, waiting.Count == 0 ? "nothing else" : string.Join("; ", waiting.Select(item =>
                        $"recording {item.Key:D}: {item.Value}" + (placedPaths?.GetValueOrDefault(item.Key) is { } path ? $" (placed file {path})" : ""))));
                return DurableJobCompletion.Failure("library_recording_confirmation_expired",
                    "The library song or its listener handover was not confirmed after ten minutes. Check the music folder, library scan and heart access in Jellyfin, then retry.");
            }
            DurableJobCompletion Unavailable()
            {
                logger?.LogInformation("Library add {JobId} is waiting for Jellyfin's refreshed music library", execution.Claim.JobId);
                return Pending("Waiting for Jellyfin's refreshed music library to become available.");
            }
            ProtocolExecutionContext? viewer = null;
            DateTimeOffset? scanned = null;
            if (scanners != null)
            {
                try
                {
                    var started = clock.UtcNow;
                    viewer = LibraryIndexExecution.Create(listener, null, execution.Claim.CorrelationId, clock, cancellationToken);
                    await scanners.Resolve(ProtocolKind.Jellyfin).ScanAsync(viewer, new(payload.BackendLibraryId), cancellationToken);
                    scanned = started;
                }
                catch (HttpRequestException) { return Unavailable(); }
            }
            var readable = libraryAccess == null ? null : await libraryAccess.ResolveUserAsync(user, cancellationToken);
            var accessible = readable == null ? db.LibraryTracks.Where(item => item.OwnerUserId == user) : LibraryTrackAccess.Query(db, readable);
            // The copies the media server no longer has are what an add hands over to the copy it placed.
            var known = readable == null ? accessible : LibraryTrackAccess.Query(db, readable, includeGone: true);
            var favorites = new Dictionary<Guid, Dictionary<string, Guid?>>();
            foreach (var recordingId in recordings.Distinct())
            {
                var recording = await identities.ResolveRecordingAsync(promotionActor, recordingId.ToString("D"), cancellationToken);
                if (recording == null) return DurableJobCompletion.Failure("library_recording_missing", "A promoted recording is no longer available.");
                var placed = placedPaths?.GetValueOrDefault(recordingId);
                var found = payload.Known?.GetValueOrDefault(recordingId);
                if (scanned is { } at && viewer != null)
                {
                    try
                    {
                        if (!await ReplaceGoneCopiesAsync(known, viewer, payload.BackendLibraryId, recording.Id,
                                placed, at, execution.Claim.CorrelationId, cancellationToken))
                        {
                            Wait(recordingId, placed == null ? "the deleted copy is not replaced yet" : "no library row at the placed path yet");
                            continue;
                        }
                    }
                    catch (HttpRequestException) { return Unavailable(); }
                }
                var conflicted = (await identities.LinkLibraryRecordingsAsync(promotionActor, execution.Claim.CorrelationId,
                    recording.Id, cancellationToken: cancellationToken))?.Conflicts > 0;
                recording = await identities.ResolveRecordingAsync(promotionActor, recordingId.ToString("D"), cancellationToken) ?? recording;
                LibraryFileClaim? claim = null;
                if (scanned is { } seen && (placed is not null || found is not null))
                {
                    claim = await ClaimLibraryFileAsync(accessible, viewer!, payload.BackendLibraryId, placed,
                        found, seen, recording, promotionActor, execution.Claim.CorrelationId, cancellationToken);
                    recording = claim.Recording;
                }
                var linked = await accessible.AsNoTracking().Where(item =>
                    item.BackendInstanceId == listener.BackendInstanceId && item.BackendLibraryId == payload.BackendLibraryId &&
                    item.CanonicalRecordingId == recording.Id).OrderBy(item => item.BackendItemId).Select(item => item.Id).FirstOrDefaultAsync(cancellationToken);
                if (linked == Guid.Empty)
                {
                    var reason = claim?.Reason ?? (conflicted ? "link conflict" : claim?.Row != null ? "library row unpaired" : "no library row is paired with the recording yet");
                    if (found == null || claim?.Row is not { } copy) { Wait(recordingId, reason); continue; }
                    // The copy the library held already is the song that was added. It stays as it is, for someone to look
                    // at, and the add does not wait on that.
                    logger?.LogInformation("Library add {JobId} confirmed recording {RecordingId} by the library item it already held, which stays apart: {Reason}",
                        execution.Claim.JobId, recordingId, reason);
                    linked = copy;
                }
                var details = JsonSerializer.Serialize(new { RecordingId = recordingId, CanonicalRecordingId = recording.Id });
                if (!await db.AuditEvents.AnyAsync(item => item.ActorUserId == user && item.Action == "promotion.library-linked" &&
                        item.CorrelationId == execution.Claim.CorrelationId && item.DetailsJson == details, cancellationToken))
                {
                    db.AuditEvents.Add(new()
                    {
                        Id = Guid.CreateVersion7(),
                        ActorUserId = user,
                        Category = "library-promotion",
                        Action = "promotion.library-linked",
                        Outcome = "succeeded",
                        DetailsJson = details,
                        SubjectType = "library-track",
                        SubjectId = linked.ToString("N"),
                        CorrelationId = execution.Claim.CorrelationId,
                        CreatedAt = clock.UtcNow
                    });
                    await db.SaveChangesAsync(cancellationToken);
                    if (lyrics != null && await accessible.AsNoTracking().Where(item => item.Id == linked)
                            .Select(item => new { item.BackendItemId, item.FilePath }).SingleOrDefaultAsync(cancellationToken) is { } song)
                        await lyrics.HandOverAsync(song.BackendItemId, song.FilePath, cancellationToken);
                    if (promotions != null) await promotions.PublishLinkedAdditionsAsync(user, recordingId, cancellationToken);
                }
                if (payload.Replaced is { } replaced && !await TakeOverAsync(db, replaced, claim?.Row ?? linked, cancellationToken))
                {
                    Wait(recordingId, "the playlists it was in are not updated yet");
                    continue;
                }
                var hearts = await HandoverAsync(recording.Id, listener, payload.BackendLibraryId, execution, payload.RemoveKeptCopy, favorites, cancellationToken);
                if (hearts > 0) { Wait(recordingId, $"hearts pending for {hearts} {(hearts == 1 ? "listener" : "listeners")}"); continue; }
                if (!await db.AuditEvents.AnyAsync(item => item.ActorUserId == user && item.Action == "promotion.handover-confirmed" &&
                        item.CorrelationId == execution.Claim.CorrelationId && item.DetailsJson == details, cancellationToken))
                {
                    db.AuditEvents.Add(new()
                    {
                        Id = Guid.CreateVersion7(),
                        ActorUserId = user,
                        Category = "library-promotion",
                        Action = "promotion.handover-confirmed",
                        Outcome = "succeeded",
                        DetailsJson = details,
                        SubjectType = "library-track",
                        SubjectId = linked.ToString("N"),
                        CorrelationId = execution.Claim.CorrelationId,
                        CreatedAt = clock.UtcNow
                    });
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            return waiting.Count > 0 ? Pending("Waiting for Jellyfin to confirm the library song and accept its listener handover.") : DurableJobCompletion.Success();
        }
        if (await db.AuditEvents.AnyAsync(item => item.ActorUserId == user &&
                item.Action == LibraryRecordingLinkQueue.CompletionAction, cancellationToken))
            return DurableJobCompletion.Success();
        var actor = new ProviderActorContext(ProviderActorKind.SystemJob, null,
            durableJobId: execution.Claim.JobId, actingForUserId: user);
        var result = await identities.LinkLibraryRecordingsAsync(actor, execution.Claim.CorrelationId,
            cancellationToken: cancellationToken);
        await execution.ReportProgressAsync(new("completed",
            $"{result.Scanned} scanned, {result.Linked} linked, {result.Conflicts} conflicts.",
            result.Scanned, result.Scanned), cancellationToken);
        db.AuditEvents.Add(new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = user,
            Category = "library-recording-link",
            Action = LibraryRecordingLinkQueue.CompletionAction,
            Outcome = "completed",
            CorrelationId = execution.Claim.CorrelationId,
            DetailsJson = JsonSerializer.Serialize(result),
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
        return DurableJobCompletion.Success();
    }
}

public sealed class LibraryRecordingLinkDiscoveryService(LibraryRecordingLinkQueue queue, DurableStorageState storage,
    ILogger<LibraryRecordingLinkDiscoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (storage.GetSnapshot().Readiness != DurableStorageReadiness.Ready)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                continue;
            }
            try
            {
                await queue.EnqueuePendingAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning("Library recording linking discovery will retry ({ErrorType})", error.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }
}
