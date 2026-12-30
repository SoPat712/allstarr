using System.Text.Json;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

// The record of each write to a media server's playlist: what was planned, what was found there afterwards, what failed.
public sealed partial class PlaylistOrchestrationService
{
    private async Task<(PlaylistSyncRunRecord Run, bool Claimed, bool Reclaimed)> ClaimRunAsync(
        PlaylistOrchestrationRequest request,
        PlaylistLinkRecord link,
        PlaylistSourceSnapshotRecord snapshot,
        PlaylistMaterializationPlan plan,
        IReadOnlyDictionary<Guid, Guid?> decisionIds,
        CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var existing = await db.PlaylistSyncRuns.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OwnerUserId == link.OwnerUserId &&
            item.PlaylistLinkId == link.Id &&
            item.IdempotencyKey == plan.IdempotencyKey,
            cancellationToken);
        if (existing != null)
            return await ReclaimRunAsync(db, existing, request, snapshot, plan, cancellationToken);

        var run = NewRun(
            request, link, snapshot, plan, PlaylistSyncState.Running, null, null);
        db.PlaylistSyncRuns.Add(run);
        db.PlaylistSyncEntryResults.AddRange(
            ToRunEntries(run.Id, plan, decisionIds));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return (run, true, false);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var winner = await db.PlaylistSyncRuns.AsNoTracking().SingleAsync(item =>
                item.OwnerUserId == link.OwnerUserId &&
                item.PlaylistLinkId == link.Id &&
                item.IdempotencyKey == plan.IdempotencyKey,
                cancellationToken);
            return await ReclaimRunAsync(
                db, winner, request, snapshot, plan, cancellationToken);
        }
    }

    private async Task<(PlaylistSyncRunRecord Run, bool Claimed, bool Reclaimed)> ReclaimRunAsync(
        AllstarrDbContext db,
        PlaylistSyncRunRecord run,
        PlaylistOrchestrationRequest request,
        PlaylistSourceSnapshotRecord snapshot,
        PlaylistMaterializationPlan plan,
        CancellationToken cancellationToken)
    {
        if (run.PlaylistSourceSnapshotId != snapshot.Id ||
            run.Generation != request.Generation ||
            run.RuleVersion != plan.Rules.RuleVersion ||
            run.MaterializationMode != (plan.Mode == PlaylistPlanMode.Recreate
                ? PlaylistMaterializationMode.Recreate
                : PlaylistMaterializationMode.Reconcile))
            throw new InvalidOperationException(
                "The sync-run idempotency key already belongs to different inputs.");
        if (run.State is not (PlaylistSyncState.Failed or PlaylistSyncState.Conflicted or
            PlaylistSyncState.Cancelled))
            return (run, false, false);

        var claimed = await db.PlaylistSyncRuns
            .Where(item => item.Id == run.Id &&
                           (item.State == PlaylistSyncState.Failed ||
                            item.State == PlaylistSyncState.Conflicted ||
                            item.State == PlaylistSyncState.Cancelled))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, PlaylistSyncState.Running)
                .SetProperty(item => item.JobId, request.JobId)
                .SetProperty(item => item.ScheduleId, request.ScheduleId)
                .SetProperty(item => item.ConflictCode, (string?)null)
                .SetProperty(item => item.CompletedAt, (DateTimeOffset?)null)
                .SetProperty(item => item.StartedAt, _clock.UtcNow)
                .SetProperty(item => item.Revision, item => item.Revision + 1),
                cancellationToken);
        var current = await db.PlaylistSyncRuns.AsNoTracking()
            .SingleAsync(item => item.Id == run.Id, cancellationToken);
        if (claimed == 1) db.InvalidateFeedReads(current.OwnerUserId);
        return (current, claimed == 1, claimed == 1);
    }

    private async Task<PlaylistOrchestrationResult> PersistSuccessAsync(
        Guid runId, PlaylistLinkRecord link, PlaylistMaterializationPlan plan,
        BackendPlaylistSnapshot? before,
        BackendPlaylistWriteReceipt receipt, string? verificationError, IReadOnlySet<string> removable,
        CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var run = await db.PlaylistSyncRuns.SingleAsync(item =>
            item.Id == runId && item.OwnerUserId == link.OwnerUserId &&
            item.PlaylistLinkId == link.Id && item.State == PlaylistSyncState.Running,
            cancellationToken);
        var trackedLink = await db.PlaylistLinks.SingleAsync(item => item.Id == link.Id && item.OwnerUserId == link.OwnerUserId, cancellationToken);
        if (trackedLink.Revision != link.Revision)
        {
            run.State = PlaylistSyncState.Conflicted;
            run.ConflictCode = "playlist_link_changed";
            run.TargetRevisionBefore = before?.Fingerprint;
            run.TargetRevisionAfter = receipt.Snapshot.Fingerprint;
            run.CompletedAt = _clock.UtcNow;
            run.Revision++;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(plan, run.Id, run.State, true, false, run.ConflictCode);
        }
        var memberships = await db.PlaylistTargetMemberships
            .Where(item => item.PlaylistLinkId == link.Id)
            .ToListAsync(cancellationToken);
        var verification = await VerifyMaterializationAsync(
            db, link, plan, before, receipt.Snapshot, removable, verificationError,
            cancellationToken);
        var state = plan.HasSkips ||
                    receipt.UnsupportedMetadataFields.Count > 0 ||
                    verification.Code != "verified"
            ? PlaylistSyncState.PartiallySucceeded
            : PlaylistSyncState.Succeeded;
        var metadataIssue = receipt.UnsupportedMetadataFields.Count == 0
            ? null
            : string.Join(',', receipt.UnsupportedMetadataFields.Order(StringComparer.Ordinal));
        run.State = state;
        run.TargetRevisionBefore = before?.Fingerprint;
        run.TargetRevisionAfter = receipt.Snapshot.Fingerprint;
        run.ConflictCode = metadataIssue;
        run.PlannedTargetTrackCount = verification.PlannedTrackCount;
        run.PlannedTargetDurationMilliseconds = verification.PlannedDurationMilliseconds;
        run.VerifiedTargetTrackCount = verification.VerifiedTrackCount;
        run.VerifiedTargetDurationMilliseconds = verification.VerifiedDurationMilliseconds;
        run.VerificationCode = verification.Code;
        run.VerifiedAt = _clock.UtcNow;
        run.CompletedAt = _clock.UtcNow;
        run.Revision++;
        PersistMembershipEvidence(db, run.Id, link, plan, before, receipt.Snapshot, memberships, removable,
            verificationError == null, requireObservedAdditions: false);
        trackedLink.TargetPlaylistId = receipt.Snapshot.BackendPlaylistId; trackedLink.UpdatedAt = _clock.UtcNow; trackedLink.Revision++;
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return new(plan, run.Id, state, true, false,
            receipt.UnsupportedMetadataFields.Contains("credential_expired", StringComparer.Ordinal)
                ? "credential_expired"
                : verification.Code == "verified" ? metadataIssue : verification.Code);
    }

    private void PersistMembershipEvidence(
        AllstarrDbContext db, Guid runId, PlaylistLinkRecord link, PlaylistMaterializationPlan plan,
        BackendPlaylistSnapshot? before, BackendPlaylistSnapshot after,
        IReadOnlyCollection<PlaylistTargetMembershipRecord> memberships, IReadOnlySet<string> removable,
        bool removalVerified, bool requireObservedAdditions)
    {
        var afterCounts = EntryCounts(after.Members);
        var beforeCounts = before?.BackendPlaylistId == after.BackendPlaylistId
            ? EntryCounts(before.Members)
            : new Dictionary<string, int>(StringComparer.Ordinal);
        var included = plan.Entries.Where(item => item.Status == PlaylistPreviewEntryStatus.Included && item.LibraryTrackId.HasValue).ToArray();
        // One membership per media-server item; a library merge can leave two pointing at one library song.
        var membershipByEntry = memberships.GroupBy(item => item.TargetEntryId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Active)
                .ThenBy(item => item.RemovalConfirmedAt.HasValue).ThenByDescending(item => item.UpdatedAt).First(), StringComparer.Ordinal);
        var includedEntryIds = included.Select(item => item.BackendItemId!).ToHashSet(StringComparer.Ordinal);
        var includedLibraryTrackIds = included.Select(item => item.LibraryTrackId!.Value).ToHashSet();
        foreach (var entry in included.Where(item => !item.AddedByListener &&
                     (!requireObservedAdditions || afterCounts.ContainsKey(item.BackendItemId!))))
        {
            membershipByEntry.TryGetValue(entry.BackendItemId!, out var membership);
            // A linked playlist's order is the sync's: a song already in it that is a source entry's library copy is
            // claimed like one the sync added. A one-time import only adds, so what was there stays the listener's.
            if (link.ImportMode == PlaylistImportMode.OneTime && beforeCounts.ContainsKey(entry.BackendItemId!) &&
                (membership == null || (!membership.Active && membership.RemovalConfirmedAt.HasValue))) continue;
            if (membership == null)
            {
                membership = new PlaylistTargetMembershipRecord
                {
                    Id = Guid.CreateVersion7(),
                    PlaylistLinkId = link.Id,
                    LibraryTrackId = entry.LibraryTrackId!.Value,
                    CreatedBySyncRunId = runId,
                    TargetEntryId = entry.BackendItemId!,
                    CreatedAt = _clock.UtcNow
                };
                db.PlaylistTargetMemberships.Add(membership);
                membershipByEntry.Add(membership.TargetEntryId, membership);
            }
            membership.LibraryTrackId = entry.LibraryTrackId!.Value;
            membership.LastKnownPosition = entry.TargetPosition!.Value; membership.Active = true;
            membership.RemovalConfirmedAt = null;
            membership.UpdatedAt = _clock.UtcNow; membership.Revision++;
        }
        // An owned entry the plan no longer writes is stale when the link mirrors removals, when this write was asked to
        // take it out, or when its library song is now written as another item.
        foreach (var stale in memberships.Where(item =>
                     (item.Active || item.RemovalConfirmedAt == null) && !includedEntryIds.Contains(item.TargetEntryId) &&
                     (link.MirrorStaleEntries || removable.Contains(item.TargetEntryId) ||
                      includedLibraryTrackIds.Contains(item.LibraryTrackId))))
        {
            // The listener may have their own copy of the same song, which stays: one entry fewer is the removal.
            var left = afterCounts.GetValueOrDefault(stale.TargetEntryId);
            var removed = removalVerified &&
                          (left == 0 || left < beforeCounts.GetValueOrDefault(stale.TargetEntryId));
            stale.Active = !removed;
            stale.RemovalConfirmedAt = removed ? _clock.UtcNow : null;
            stale.UpdatedAt = _clock.UtcNow;
            stale.Revision++;
        }
    }

    private static Dictionary<string, int> EntryCounts(IEnumerable<BackendPlaylistMember> members) =>
        members.GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    private static async Task<(PlaylistMaterializationPlan Plan, PlaylistTargetClaims Claims)> FindTargetClaimsAsync(
        AllstarrDbContext db, PlaylistLinkRecord link, PlaylistMaterializationPlan plan,
        IReadOnlyList<PersistedPlaylistMatchDecision> decisions, BackendPlaylistSnapshot before,
        IReadOnlyCollection<PlaylistOwnedEntry> owned, CancellationToken cancellationToken)
    {
        var targetIds = before.Members.Select(item => item.BackendItemId).ToArray();
        var itemIds = targetIds.Concat(plan.Entries.Select(item => item.BackendItemId).OfType<string>())
            .Distinct(StringComparer.Ordinal).ToArray();
        // Songs the media server has since lost still say which recording they were.
        var tracks = await db.LibraryTracks.AsNoTracking()
            .Where(item => item.BackendInstanceId == link.TargetBackendInstanceId && itemIds.Contains(item.BackendItemId))
            .ToListAsync(cancellationToken);
        var tracksByItem = tracks.GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(item => LibraryTrackRecord.IsGone(item.IndexedAt))
                .ThenByDescending(item => item.CanonicalRecordingId.HasValue)
                .ThenByDescending(item => item.OwnerUserId == link.OwnerUserId).ThenBy(item => item.Id).First(), StringComparer.Ordinal);
        IReadOnlySet<string> superseded = new HashSet<string>(StringComparer.Ordinal);
        if (link.PreserveManualEntries)
            (plan, superseded) = PlaylistListenerCopies.Take(plan, decisions, targetIds, tracksByItem, owned);
        var claims = PlaylistTargetClaim.Find(plan.Entries, targetIds, tracksByItem, owned);
        return (plan, claims with { Replaced = claims.Replaced.Concat(superseded).ToHashSet(StringComparer.Ordinal) });
    }

    private static async Task UpdateRunEntriesAsync(AllstarrDbContext db, Guid runId, PlaylistMaterializationPlan plan,
        IReadOnlyDictionary<Guid, Guid?> decisionIds, CancellationToken cancellationToken)
    {
        var stored = await db.PlaylistSyncEntryResults.Where(item => item.PlaylistSyncRunId == runId)
            .ToDictionaryAsync(item => item.PlaylistSourceEntryId, cancellationToken);
        foreach (var current in ToRunEntries(runId, plan, decisionIds))
        {
            if (!stored.TryGetValue(current.PlaylistSourceEntryId, out var row)) continue;
            (row.LibraryTrackId, row.TargetPosition, row.Outcome, row.OutcomeCode, row.DetailsJson) =
                (current.LibraryTrackId, current.TargetPosition, current.Outcome, current.OutcomeCode, current.DetailsJson);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<MaterializationVerification> VerifyMaterializationAsync(
        AllstarrDbContext db,
        PlaylistLinkRecord link,
        PlaylistMaterializationPlan plan,
        BackendPlaylistSnapshot? before,
        BackendPlaylistSnapshot after,
        IReadOnlySet<string> removable,
        string? verificationError,
        CancellationToken cancellationToken)
    {
        // The planned songs, then every other entry that was there, the listener's extra copies of a song included; a
        // song the write was asked to take out is one entry fewer.
        var consumed = plan.OrderedBackendItemIds.Concat(removable).ToHashSet(StringComparer.Ordinal);
        var expectedIds = plan.OrderedBackendItemIds
            .Concat((before?.Members ?? [])
                .Select(item => item.BackendItemId)
                .Where(item => !consumed.Remove(item)))
            .ToArray();
        var durations = await db.LibraryTracks.AsNoTracking()
            .Where(item =>
                item.OwnerUserId == link.OwnerUserId &&
                item.Protocol == link.TargetProtocol &&
                item.BackendInstanceId == link.TargetBackendInstanceId &&
                expectedIds.Contains(item.BackendItemId))
            .Select(item => new { item.BackendItemId, item.DurationMilliseconds })
            .ToListAsync(cancellationToken);
        var indexedDurations = durations
            .GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().DurationMilliseconds,
                StringComparer.Ordinal);
        var priorDurations = (before?.Members ?? [])
            .Where(item => item.DurationMilliseconds.HasValue)
            .GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().DurationMilliseconds,
                StringComparer.Ordinal);
        var expectedDurationParts = expectedIds.Select(item =>
            indexedDurations.GetValueOrDefault(item) ??
            priorDurations.GetValueOrDefault(item)).ToArray();
        var plannedDuration = expectedIds.Length == 0
            ? 0
            : expectedDurationParts.All(item => item.HasValue)
                ? expectedDurationParts.Sum(item => item!.Value)
                : (long?)null;
        var verifiedCount = after.ReportedTrackCount is >= 0
            ? after.ReportedTrackCount.Value
            : after.Members.Count;
        var verifiedDuration = after.DurationMilliseconds is >= 0
            ? after.DurationMilliseconds
            : after.Members.Count == 0
                ? 0
                : after.Members.All(item => item.DurationMilliseconds.HasValue)
                    ? after.Members.Sum(item => item.DurationMilliseconds!.Value)
                    : null;
        if (verificationError != null)
        {
            var readErrorCode = $"verification_read_{verificationError}";
            return new(expectedIds.Length, plannedDuration, null, null,
                readErrorCode[..Math.Min(100, readErrorCode.Length)]);
        }
        var countMismatch = expectedIds.Length != verifiedCount;
        var durationUnavailable = !plannedDuration.HasValue || !verifiedDuration.HasValue;
        var durationMismatch = !durationUnavailable &&
                               Math.Abs(plannedDuration!.Value - verifiedDuration!.Value) >
                               Math.Max(1000L, expectedIds.LongLength * 1000L);
        var code = (countMismatch, durationUnavailable, durationMismatch) switch
        {
            (false, false, false) => "verified",
            (true, true, _) => "count_mismatch_duration_unavailable",
            (false, true, _) => "duration_unavailable",
            (true, false, true) => "count_and_duration_mismatch",
            (true, false, false) => "count_mismatch",
            _ => "duration_mismatch"
        };
        return new(expectedIds.Length, plannedDuration, verifiedCount, verifiedDuration, code);
    }

    private sealed record MaterializationVerification(
        int PlannedTrackCount,
        long? PlannedDurationMilliseconds,
        int? VerifiedTrackCount,
        long? VerifiedDurationMilliseconds,
        string Code);

    private async Task<PlaylistOrchestrationResult> RecordFailureAsync(
        Guid runId, PlaylistLinkRecord link, PlaylistMaterializationPlan plan, PlaylistSyncState state, string code,
        BackendPlaylistSnapshot? before, bool backendWriteAttempted, CancellationToken cancellationToken,
        string? recoveryPlaylistId = null, BackendPlaylistSnapshot? recovered = null,
        IReadOnlySet<string>? removable = null)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var run = await db.PlaylistSyncRuns.SingleAsync(item =>
            item.Id == runId && item.OwnerUserId == link.OwnerUserId &&
            item.PlaylistLinkId == link.Id && item.State == PlaylistSyncState.Running,
            cancellationToken);
        var trackedLink = await db.PlaylistLinks.SingleAsync(item =>
            item.Id == link.Id && item.OwnerUserId == link.OwnerUserId, cancellationToken);
        if (trackedLink.Revision != link.Revision)
        {
            state = PlaylistSyncState.Conflicted;
            code = "playlist_link_changed";
        }
        else if (recoveryPlaylistId != null)
        {
            if (recovered != null)
            {
                var memberships = await db.PlaylistTargetMemberships
                    .Where(item => item.PlaylistLinkId == link.Id).ToListAsync(cancellationToken);
                PersistMembershipEvidence(db, run.Id, link, plan, before, recovered, memberships,
                    removable ?? new HashSet<string>(StringComparer.Ordinal),
                    removalVerified: true, requireObservedAdditions: true);
            }
            trackedLink.TargetPlaylistId = recoveryPlaylistId;
            trackedLink.UpdatedAt = _clock.UtcNow;
            trackedLink.Revision++;
        }
        run.State = state;
        run.TargetRevisionBefore = before?.Fingerprint;
        run.TargetRevisionAfter = recovered?.Fingerprint;
        run.ConflictCode = code;
        run.CompletedAt = _clock.UtcNow;
        run.Revision++;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(plan, runId, state, backendWriteAttempted, false, code);
    }

    private async Task MarkClaimAsync(
        Guid runId,
        PlaylistSyncState state,
        string code)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var updated = await db.PlaylistSyncRuns
            .Where(item => item.Id == runId && item.State == PlaylistSyncState.Running)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, state)
                .SetProperty(item => item.ConflictCode, code)
                .SetProperty(item => item.CompletedAt, _clock.UtcNow)
                .SetProperty(item => item.Revision, item => item.Revision + 1));
        if (updated > 0)
            db.InvalidateFeedReads(await db.PlaylistSyncRuns.Where(item => item.Id == runId)
                .Select(item => item.OwnerUserId).SingleAsync());
    }

    private PlaylistSyncRunRecord NewRun(PlaylistOrchestrationRequest request, PlaylistLinkRecord link,
        PlaylistSourceSnapshotRecord snapshot, PlaylistMaterializationPlan plan, PlaylistSyncState state,
        string? before, string? after, string? conflict = null) => new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = link.OwnerUserId,
            PlaylistLinkId = link.Id,
            PlaylistSourceSnapshotId = snapshot.Id,
            ScheduleId = request.ScheduleId,
            JobId = request.JobId,
            Generation = request.Generation,
            IdempotencyKey = plan.IdempotencyKey,
            RuleVersion = link.RuleVersion,
            MaterializationMode = link.MaterializationMode,
            State = state,
            TargetRevisionBefore = before,
            TargetRevisionAfter = after,
            ConflictCode = conflict,
            StartedAt = _clock.UtcNow,
            CompletedAt = state is PlaylistSyncState.Pending or PlaylistSyncState.Running
                ? null
                : _clock.UtcNow
        };

    private static IEnumerable<PlaylistSyncEntryResultRecord> ToRunEntries(Guid runId,
        PlaylistMaterializationPlan plan, IReadOnlyDictionary<Guid, Guid?> decisionIds) => plan.Entries.Select(entry => new PlaylistSyncEntryResultRecord
        {
            Id = Guid.CreateVersion7(),
            PlaylistSyncRunId = runId,
            PlaylistSourceEntryId = entry.SourceEntryId,
            TrackMatchId = decisionIds[entry.SourceEntryId],
            LibraryTrackId = entry.LibraryTrackId,
            SourcePosition = entry.SourcePosition,
            TargetPosition = entry.TargetPosition,
            Outcome = entry.Status switch
            {
                PlaylistPreviewEntryStatus.Included => PlaylistEntryOutcome.Added,
                PlaylistPreviewEntryStatus.Duplicate => PlaylistEntryOutcome.Skipped,
                PlaylistPreviewEntryStatus.Rejected => PlaylistEntryOutcome.Rejected,
                _ => PlaylistEntryOutcome.Skipped
            },
            OutcomeCode = entry.Status.ToString().ToLowerInvariant(),
            DetailsJson = JsonSerializer.Serialize(new { entry.Reasons, entry.Warnings })
        });
}
