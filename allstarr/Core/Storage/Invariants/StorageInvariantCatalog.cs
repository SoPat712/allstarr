using allstarr.Core.ListeningHistory;
using System.Linq.Expressions;
using System.Text.Json;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage.Invariants;

internal static class StorageInvariantCatalog
{
    // Running jobs are put back in the queue when Allstarr starts, so one attempt older than this outlived a worker.
    internal static readonly TimeSpan RunningAttemptLimit = TimeSpan.FromDays(1);
    // A running job sees a cancel request at its next checkpoint; an hour without stopping means it never will.
    internal static readonly TimeSpan CancellationGrace = TimeSpan.FromHours(1);
    // The library's own songs and mixes use this name; it is not a registered service.
    internal const string LibraryProviderId = "allstarr";

    private static readonly Expression<Func<DurableJobRecord, bool>> Finished = job =>
        job.State == DurableJobState.Succeeded || job.State == DurableJobState.Failed || job.State == DurableJobState.Cancelled;

    private static readonly string[] EndedPromotionOutcomes = ["Placed", "Cancelled", "Failed", "Needs review"];
    private static readonly string[] ActiveSongOutcomes = ["Queued", "Ready"];
    private static readonly string[] ActiveStepOutcomes = ["Running", "Queued", "Pending"];

    public static readonly IReadOnlyList<StorageInvariant> All =
    [
        new("jobs.running-too-long",
            "A durable job has been running one attempt for more than a day. Allstarr puts running jobs back in the queue when it starts, so the worker that ran it stopped without ending it.",
            RunningTooLongAsync),
        new("jobs.cancellation-ignored",
            "A durable job was asked to cancel more than an hour ago and still says it is running.",
            CancellationIgnoredAsync),
        new("jobs.completion-mismatch",
            "A finished durable job has no completion time, or a queued or running one has a completion time.",
            CompletionMismatchAsync),
        new("download-pacing.slot-without-live-job",
            "A download pacing turn belongs to a durable job that is gone, or a turn that never started belongs to a job that already ended. Such turns hold up newer downloads on the same account.",
            PacingSlotWithoutLiveJobAsync),
        new("promotions.run-active-after-job-ended",
            "A library addition still says it is queued or running although its durable job ended.",
            PromotionRunActiveAfterJobEndedAsync),
        new("promotions.song-active-after-run-ended",
            "A song in a finished library addition still says it is queued, ready or has a step in progress.",
            PromotionSongActiveAfterRunEndedAsync),
        new("promotions.song-job-missing",
            "A library addition names a download or library refresh job that does not exist.",
            PromotionSongJobMissingAsync),
        new("playlist-sync.run-active-after-job-ended",
            "A playlist sync run still says it is pending or running although its durable job ended.",
            PlaylistSyncActiveAfterJobEndedAsync),
        new("listening-history.import-active-after-job-ended",
            "A listening history import still says it is pending or running although its durable job ended or is gone.",
            ListeningImportActiveAfterJobEndedAsync),
        new("providers.unregistered-id",
            "A saved song identity, snapshot, listen, account, playlist link, override or download names a service id that no registered service, alias or installed extension uses.",
            UnregisteredProviderIdAsync),
        new("providers.download-account-mismatch",
            "A download record names a service account that is missing or is registered under a different service id, so pacing, guards and reuse never find it.",
            DownloadAccountMismatchAsync),
        new("recordings.merge-chain",
            "A merged recording points at itself or at a recording that was merged again; merges always repoint earlier merges to the survivor.",
            MergeChainAsync),
        new("recordings.reference-to-merged",
            "A song identity, library track, match, identifier, listen or lyrics choice still points at a merged recording instead of the survivor.",
            ReferenceToMergedAsync),
        new("orphans.loose-reference",
            "A reference that no foreign key enforces points at a row that does not exist: a download's job, a wanted song's addition or playlist, a quarantined file, the storage check job or an addition's approver.",
            LooseReferenceAsync)
    ];

    private static Task<StorageInvariantFinding> RunningTooLongAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var cutoff = scope.Now - RunningAttemptLimit;
        return StorageInvariants.FindAsync(scope.Db.Jobs.AsNoTracking()
            .Where(job => job.State == DurableJobState.Running &&
                (job.LastAttemptStartedAt < cutoff || job.LastAttemptStartedAt == null && job.UpdatedAt < cutoff))
            .Select(job => job.Id), token);
    }

    private static Task<StorageInvariantFinding> CancellationIgnoredAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var cutoff = scope.Now - CancellationGrace;
        return StorageInvariants.FindAsync(scope.Db.Jobs.AsNoTracking()
            .Where(job => job.State == DurableJobState.Running && job.CancellationRequestedAt < cutoff)
            .Select(job => job.Id), token);
    }

    private static Task<StorageInvariantFinding> CompletionMismatchAsync(StorageInvariantScope scope, CancellationToken token) =>
        StorageInvariants.FindAsync(scope.Db.Jobs.AsNoTracking()
            .Where(job => (job.State == DurableJobState.Succeeded || job.State == DurableJobState.Failed ||
                           job.State == DurableJobState.Cancelled) && job.CompletedAt == null ||
                          (job.State == DurableJobState.Pending || job.State == DurableJobState.RetryScheduled ||
                           job.State == DurableJobState.Running) && job.CompletedAt != null)
            .Select(job => job.Id), token);

    private static Task<StorageInvariantFinding> PacingSlotWithoutLiveJobAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var jobs = scope.Db.Jobs;
        var finished = scope.Db.Jobs.Where(Finished);
        return StorageInvariants.FindAsync(scope.Db.Set<DownloadPacingSlotRecord>().AsNoTracking()
            .Where(slot => !jobs.Any(job => job.Id == slot.DurableJobId) ||
                slot.StartedAt == null && finished.Any(job => job.Id == slot.DurableJobId))
            .Select(slot => slot.Id), token);
    }

    private static Task<StorageInvariantFinding> PromotionRunActiveAfterJobEndedAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var finished = scope.Db.Jobs.Where(Finished);
        return StorageInvariants.FindAsync(scope.Db.Set<PromotionRunRecord>().AsNoTracking()
            .Where(run => (run.Outcome == "Queued" || run.Outcome == "Running") && finished.Any(job => job.Id == run.JobId))
            .Select(run => run.Id), token);
    }

    private static async Task<StorageInvariantFinding> PromotionSongActiveAfterRunEndedAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var count = 0;
        var examples = new List<string>();
        foreach (var (run, album) in await AlbumsAsync(scope, token))
        {
            if (!EndedPromotionOutcomes.Contains(run.Outcome, StringComparer.Ordinal)) continue;
            var active = album.Tracks.Count(track => ActiveSongOutcomes.Contains(track.Outcome, StringComparer.Ordinal) ||
                track.Steps.Any(step => ActiveStepOutcomes.Contains(step.Outcome, StringComparer.Ordinal)));
            if (active == 0) continue;
            count += active;
            if (examples.Count < StorageInvariants.ExampleLimit) examples.Add(run.Id.ToString("D"));
        }
        return new(count, examples);
    }

    private static async Task<StorageInvariantFinding> PromotionSongJobMissingAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var references = new List<(Guid Run, Guid Job)>();
        foreach (var (run, album) in await AlbumsAsync(scope, token))
        {
            if (album.RefreshJobId is { } albumRefresh) references.Add((run.Id, albumRefresh));
            foreach (var track in album.Tracks)
            {
                if (track.AcquisitionJobId is { } acquisition) references.Add((run.Id, acquisition));
                if (track.RefreshJobId is { } refresh) references.Add((run.Id, refresh));
            }
        }
        var missing = new HashSet<Guid>();
        foreach (var job in references.Select(item => item.Job).Distinct())
            if (!await scope.Db.Jobs.AsNoTracking().AnyAsync(item => item.Id == job, token)) missing.Add(job);
        var broken = references.Where(item => missing.Contains(item.Job)).ToArray();
        return new(broken.Length, broken.Select(item => item.Run).Distinct().Take(StorageInvariants.ExampleLimit)
            .Select(id => id.ToString("D")).ToArray());
    }

    // Album additions keep their songs in the plan; single-song additions have none and are covered by the run checks.
    private static async Task<IReadOnlyList<(PromotionRunRecord Run, PromotionAlbumPlan Album)>> AlbumsAsync(
        StorageInvariantScope scope, CancellationToken token)
    {
        var runs = await scope.Db.Set<PromotionRunRecord>().AsNoTracking().OrderBy(run => run.Id).ToListAsync(token);
        var albums = new List<(PromotionRunRecord, PromotionAlbumPlan)>();
        foreach (var run in runs)
        {
            try
            {
                if (LibraryPromotionService.ReadAlbum(run) is { } album) albums.Add((run, album));
            }
            catch (JsonException) { }
        }
        return albums;
    }

    private static Task<StorageInvariantFinding> PlaylistSyncActiveAfterJobEndedAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var finished = scope.Db.Jobs.Where(Finished);
        return StorageInvariants.FindAsync(scope.Db.PlaylistSyncRuns.AsNoTracking()
            .Where(run => (run.State == PlaylistSyncState.Pending || run.State == PlaylistSyncState.Running) &&
                run.JobId != null && finished.Any(job => job.Id == run.JobId))
            .Select(run => run.Id), token);
    }

    private static Task<StorageInvariantFinding> ListeningImportActiveAfterJobEndedAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var jobs = scope.Db.Jobs;
        var finished = scope.Db.Jobs.Where(Finished);
        return StorageInvariants.FindAsync(scope.Db.ListeningHistoryImports.AsNoTracking()
            .Where(import => (import.State == ListeningHistoryImportState.Pending || import.State == ListeningHistoryImportState.Running) &&
                import.JobId != null &&
                (!jobs.Any(job => job.Id == import.JobId) || finished.Any(job => job.Id == import.JobId)))
            .Select(import => import.Id), token);
    }

    private static async Task<StorageInvariantFinding> UnregisteredProviderIdAsync(StorageInvariantScope scope, CancellationToken token)
    {
        if (scope.IsRegisteredProvider is not { } registered)
            return new(0, [], "No provider registry was given, so service ids could not be resolved.");
        var db = scope.Db;
        var extensions = (await db.ExtensionPackages.AsNoTracking().Select(item => item.ExtensionId).Distinct().ToListAsync(token))
            .ToHashSet(StringComparer.Ordinal);
        var columns = new (string Label, IQueryable<string?> Values)[]
        {
            ("provider_track_identities.ProviderId", db.ProviderTrackIdentities.Select(item => (string?)item.ProviderId)),
            ("external_metadata_snapshots.ProviderId", db.ExternalMetadataSnapshots.Select(item => (string?)item.ProviderId)),
            ("listening_events.ProviderId", db.ListeningEvents.Select(item => item.ProviderId)),
            ("provider_accounts.ProviderId", db.ProviderAccounts.Select(item => (string?)item.ProviderId)),
            ("playlist_links.SourceProviderId", db.PlaylistLinks.Select(item => (string?)item.SourceProviderId)),
            ("manual_track_overrides.SourceProviderId", db.ManualTrackOverrides.Select(item => (string?)item.SourceProviderId)),
            ("manual_track_overrides.TargetProviderId", db.ManualTrackOverrides.Select(item => item.TargetProviderId)),
            ("provider_download_workspaces.ProviderId", db.ProviderDownloadWorkspaces.Select(item => (string?)item.ProviderId)),
            ("provider_download_artifacts.ProviderId", db.ProviderDownloadArtifacts.Select(item => (string?)item.ProviderId)),
            ("downloaded_song_mappings.ProviderId", db.DownloadedSongMappings.Select(item => (string?)item.ProviderId)),
            ("download_pacing_slots.ProviderId", db.Set<DownloadPacingSlotRecord>().Select(item => (string?)item.ProviderId)),
            ("provider_download_guards.ProviderId", db.Set<ProviderDownloadGuardRecord>().Select(item => (string?)item.ProviderId))
        };
        var count = 0;
        var examples = new List<string>();
        foreach (var (label, values) in columns)
        {
            var used = await values.Where(value => value != null && value != "")
                .GroupBy(value => value!).Select(group => new { Id = group.Key, Rows = group.Count() })
                .ToListAsync(token);
            foreach (var item in used.OrderBy(item => item.Id, StringComparer.Ordinal))
            {
                if (item.Id == LibraryProviderId || extensions.Contains(item.Id) || registered(item.Id)) continue;
                count += item.Rows;
                if (examples.Count < StorageInvariants.ExampleLimit) examples.Add($"{label}={item.Id} ({item.Rows})");
            }
        }
        return new(count, examples);
    }

    private static async Task<StorageInvariantFinding> DownloadAccountMismatchAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var db = scope.Db;
        var accounts = db.ProviderAccounts;
        var guards = await db.Set<ProviderDownloadGuardRecord>().AsNoTracking()
            .Where(guard => guard.ProviderAccountId != null &&
                !accounts.Any(account => account.Id == guard.ProviderAccountId && account.ProviderId == guard.ProviderId))
            .Select(guard => guard.ProviderId).ToListAsync(token);
        return StorageInvariants.Combine(
            await StorageInvariants.FindAsync(db.Set<DownloadPacingSlotRecord>().AsNoTracking()
                .Where(slot => slot.ProviderAccountId != null &&
                    !accounts.Any(account => account.Id == slot.ProviderAccountId && account.ProviderId == slot.ProviderId))
                .Select(slot => slot.Id), token, "download_pacing_slots"),
            await StorageInvariants.FindAsync(db.ProviderDownloadArtifacts.AsNoTracking()
                .Where(artifact => artifact.ProviderAccountId != null &&
                    !accounts.Any(account => account.Id == artifact.ProviderAccountId && account.ProviderId == artifact.ProviderId))
                .Select(artifact => artifact.Id), token, "provider_download_artifacts"),
            await StorageInvariants.FindAsync(db.DownloadedSongMappings.AsNoTracking()
                .Where(mapping => mapping.ProviderAccountId != null &&
                    !accounts.Any(account => account.Id == mapping.ProviderAccountId && account.ProviderId == mapping.ProviderId))
                .Select(mapping => mapping.Id), token, "downloaded_song_mappings"),
            new(guards.Count, guards.Take(StorageInvariants.ExampleLimit).Select(provider => $"provider_download_guards:{provider}").ToArray()));
    }

    private static Task<StorageInvariantFinding> MergeChainAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var recordings = scope.Db.CanonicalRecordings;
        return StorageInvariants.FindAsync(scope.Db.CanonicalRecordings.AsNoTracking()
            .Where(recording => recording.MergedIntoId != null && (recording.MergedIntoId == recording.Id ||
                recordings.Any(winner => winner.Id == recording.MergedIntoId && winner.MergedIntoId != null)))
            .Select(recording => recording.Id), token);
    }

    private static async Task<StorageInvariantFinding> ReferenceToMergedAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var db = scope.Db;
        var merged = db.CanonicalRecordings.Where(recording => recording.MergedIntoId != null).Select(recording => recording.Id);
        return StorageInvariants.Combine(
            await StorageInvariants.FindAsync(db.ProviderTrackIdentities.AsNoTracking()
                .Where(item => merged.Contains(item.CanonicalRecordingId)).Select(item => item.Id), token, "provider_track_identities"),
            await StorageInvariants.FindAsync(db.LibraryTracks.AsNoTracking()
                .Where(item => item.CanonicalRecordingId != null && merged.Contains(item.CanonicalRecordingId.Value))
                .Select(item => item.Id), token, "library_tracks"),
            await StorageInvariants.FindAsync(db.TrackMatches.AsNoTracking()
                .Where(item => item.CanonicalRecordingId != null && merged.Contains(item.CanonicalRecordingId.Value))
                .Select(item => item.Id), token, "track_matches"),
            await StorageInvariants.FindAsync(db.RecordingIdentifiers.AsNoTracking()
                .Where(item => merged.Contains(item.RecordingId)).Select(item => item.Id), token, "recording_identifiers"),
            await StorageInvariants.FindAsync(db.ListeningEvents.AsNoTracking()
                .Where(item => item.CanonicalRecordingId != null && merged.Contains(item.CanonicalRecordingId.Value))
                .Select(item => item.Id), token, "listening_events"),
            await StorageInvariants.FindAsync(db.RecordingLyricsChoices.AsNoTracking()
                .Where(item => item.RevokedAt == null && merged.Contains(item.CanonicalRecordingId))
                .Select(item => item.Id), token, "recording_lyrics_choices"));
    }

    private static async Task<StorageInvariantFinding> LooseReferenceAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var db = scope.Db;
        var jobs = db.Jobs;
        var runs = db.Set<PromotionRunRecord>();
        var links = db.PlaylistLinks;
        var files = db.ManagedFiles;
        var users = db.Users;
        var identity = await db.Set<ManagedStorageIdentityRecord>().AsNoTracking()
            .CountAsync(item => item.VerificationJobId != null && !jobs.Any(job => job.Id == item.VerificationJobId), token);
        return StorageInvariants.Combine(
            await StorageInvariants.FindAsync(db.ProviderDownloadArtifacts.AsNoTracking()
                .Where(item => !jobs.Any(job => job.Id == item.DurableJobId)).Select(item => item.Id), token, "provider_download_artifacts"),
            await StorageInvariants.FindAsync(db.WantedSongs.AsNoTracking()
                .Where(item => item.PromotionRunId != null && !runs.Any(run => run.Id == item.PromotionRunId) ||
                    item.PlaylistLinkId != null && !links.Any(link => link.Id == item.PlaylistLinkId))
                .Select(item => item.Id), token, "wanted_songs"),
            await StorageInvariants.FindAsync(db.LibraryQuarantine.AsNoTracking()
                .Where(item => !files.Any(file => file.Id == item.ManagedFileId)).Select(item => item.Id), token, "library_quarantine"),
            new(identity, identity == 0 ? [] : ["managed_storage_identity"]),
            await StorageInvariants.FindAsync(db.Set<PromotionRunRecord>().AsNoTracking()
                .Where(item => item.ApprovedByUserId != null && !users.Any(user => user.Id == item.ApprovedByUserId))
                .Select(item => item.Id), token, "promotion_runs"));
    }
}
