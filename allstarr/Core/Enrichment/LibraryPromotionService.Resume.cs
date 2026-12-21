using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed partial class LibraryPromotionService
{
    // Picks an addition up where it stopped, as the same addition: songs already in the library folder are neither
    // fetched nor written again. It applies to an addition that failed or was cancelled, that holds songs the library
    // folder would not take or that no source had, or whose songs the library did not confirm. The wanted list tries
    // held songs again through here.
    public async Task<PromotionRunRecord> ResumeAsync(ProtocolExecutionContext context, Guid id, CancellationToken token = default)
    {
        using (await ChangeAsync(context, id, token))
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var run = await OwnedAsync(db, context, id, token);
            var album = ReadAlbum(run) ?? throw new PromotionException(PromotionFailure.NotResumable);
            // ReplayGain is optional work after the files are in: a resume follows the owner's setting as it is now, so
            // an album that stopped on ReplayGain can be finished by turning it off.
            if (run.OwnerUserId == (await PromotionProfiles.RequireUserAsync(db, context, token)).Id)
            {
                var replayGain = (await (profiles ?? new PromotionProfiles(factory)).GetMineAsync(context, token)).Values.ReplayGain;
                if (album.Profile.ReplayGain != replayGain)
                    album = album with { Profile = album.Profile with { ReplayGain = replayGain } };
            }
            var request = JsonSerializer.Deserialize<PromoteSongRequest>(run.RequestJson)!;
            var job = await db.Jobs.AsNoTracking().SingleAsync(item => item.Id == run.JobId, token);
            var stopped = run.Outcome is "Failed" or "Cancelled" ||
                run.Outcome is "Queued" or "Running" && job.State is DurableJobState.Failed or DurableJobState.Cancelled;
            HydrateTracks(run);
            await ProjectHandoverAsync(db, run, token);
            var unconfirmed = run.Tracks.Where(track => track.Steps.Any(step => step.Name is "Refresh" or "Handover" &&
                step.Outcome is nameof(DurableJobState.Failed) or nameof(DurableJobState.Cancelled))).Select(track => track.RecordingId).ToHashSet();
            var held = album.Tracks.Where(track => track.Outcome == "Needs review" &&
                (track.Step == "Placement" || run.Outcome == "Needs review" && Unsourced(track))).ToArray();
            if (!stopped && held.Length == 0 && unconfirmed.Count == 0) throw new PromotionException(PromotionFailure.NotResumable);

            CarryAlbumRefresh(album);
            var resumed = stopped ? album.Tracks.Where(track => track.Outcome is not ("Placed" or "Skipped")).ToArray() : held;
            foreach (var track in resumed) await ResumeTrackAsync(db, run, track, token);
            // Songs the library did not confirm are handed over again, by the same file or library item as before.
            var retry = album.Tracks.Where(track => unconfirmed.Contains(track.RecordingId)).ToArray();
            BackendLibraryRefreshJobPayload? handover = null;
            if (retry.Length > 0)
            {
                var owner = await libraryAccess.ResolveUserAsync(run.OwnerUserId, token);
                if (owner.Context == null || !owner.Access.Allows(request.BackendLibraryId))
                    throw new UnauthorizedAccessException("The owner's backend library access is unavailable.");
                handover = HandoverPayload(run, album, request, owner.Context, retry);
            }
            var reopened = new List<PromotionRequestRecord>();
            var superseded = run.JobId;
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            if (handover != null)
            {
                var refresh = await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<BackendLibraryRefreshJobPayload>(
                    "library.refresh", $"promotion:{id:N}:resume:{run.Revision}", handover, run.OwnerUserId), token);
                album.RefreshJobId = refresh.JobId;
                foreach (var track in retry) track.RefreshJobId = refresh.JobId;
            }
            if (stopped || held.Length > 0)
            {
                var queued = await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<Guid>(JobType,
                    $"promotion:{id:N}:resume:{run.Revision}", id, run.OwnerUserId, MaxAttempts: 3, MaxDeferrals: 10000), token);
                run.JobId = queued.JobId;
                run.Outcome = "Queued";
                run.Reason = "Resumed; continuing with the songs not yet in the library.";
                // A listener's request this addition failed waits on it again, and ends as added or failed with it.
                foreach (var linked in await db.PromotionRequests.Where(item => item.RunId == id && item.State == "failed").ToArrayAsync(token))
                {
                    linked.State = "approved";
                    linked.Revision++;
                    reopened.Add(linked);
                }
            }
            else run.Reason = "Asking the library again to confirm the added songs.";
            run.PlanJson = JsonSerializer.Serialize(album);
            run.Revision++;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            await StopSupersededPassAsync(superseded, run.JobId, run.OwnerUserId, token);
            await PublishRunAsync(run, token);
            foreach (var linked in reopened) await PublishRequestAsync(linked, token);
            HydrateTracks(run);
            return run;
        }
    }

    // A song is held here when every download source was tried and none had it, or had it good enough. A service may
    // have it by now. Sources turned down for this song, such as one with another version of it, stay turned down.
    private static bool Unsourced(PromotionTrack track) =>
        track is { Outcome: "Needs review", Step: "Acquire", ArtifactId: null, ManagedFileId: null };

    // A song left mid-way is set to go on from its last finished step. A song already in the library folder only has
    // its finishing left; one whose private copy is gone is fetched again, from the same download when that finished.
    private async Task ResumeTrackAsync(AllstarrDbContext db, PromotionRunRecord run, PromotionTrack track, CancellationToken token)
    {
        var unsourced = Unsourced(track);
        track.Steps.RemoveAll(step => step.Outcome == "Cancelled" ||
            step.Name is "Placement" or "Acquire" && step.Outcome == "Needs review");
        track.Reason = "Resumed; waiting for its next step.";
        if (track.ManagedFileId != null)
        {
            track.Outcome = "Ready";
            return;
        }
        if (track.ArtifactId != null && !File.Exists(TrackPath(run.Id, track)))
        {
            track.ArtifactId = null;
            track.Provider = null;
            track.ContentSha256 = null;
            track.Extension = null;
            track.WorkingFileName = null;
            track.QualityCheck = null;
            track.PendingTags = null;
            track.PendingMetadataStep = null;
            track.ApprovedByUserId = null;
            track.ApprovalReason = null;
            track.Steps.Clear();
        }
        if (track.ArtifactId == null && track.AcquisitionJobId is { } download && await db.Jobs.AsNoTracking().AnyAsync(item =>
                item.Id == download && (item.State == DurableJobState.Failed || item.State == DurableJobState.Cancelled ||
                    item.CancellationRequestedAt != null || unsourced && item.State == DurableJobState.Succeeded), token))
        {
            // A download that was stopped, is being stopped, or finished without a copy that could be used is started
            // again under a new attempt.
            track.AcquisitionJobId = null;
            track.SourceAttempt++;
        }
        track.Outcome = track.Outcome == "Ready" && track.ArtifactId != null ? "Ready" : "Queued";
        if (track.ArtifactId == null) track.Step = "Acquire";
    }
}
