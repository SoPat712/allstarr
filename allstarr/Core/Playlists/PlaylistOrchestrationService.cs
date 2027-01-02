using System.Threading.RateLimiting;
using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed record PlaylistOrchestrationRequest(
    Guid PlaylistLinkId,
    long Generation,
    Guid? SourceSnapshotId = null,
    Guid? JobId = null,
    Guid? ScheduleId = null,
    Func<int, int, string, CancellationToken, Task>? Progress = null);

public sealed record PlaylistOrchestrationResult(
    PlaylistMaterializationPlan Plan,
    Guid? RunId,
    PlaylistSyncState? State,
    bool BackendWriteAttempted,
    bool ReusedRun,
    string? ErrorCode = null);

public sealed record PlaylistRefreshResult(Guid SnapshotId, int SnapshotVersion, string SourceRevision, Guid? JobId = null);

public interface IPlaylistOrchestrationService
{
    Task<PlaylistAppRestoreResult> RestoreToAppsAsync(ProtocolExecutionContext execution, Guid playlistLinkId,
        long expectedRevision, CancellationToken cancellationToken = default, bool enqueueMaterialization = true) =>
        throw new NotSupportedException();
    Task<DurableJobCompletion> RepairSpotifyArtworkAsync(ProtocolExecutionContext execution, Guid playlistLinkId,
        CancellationToken cancellationToken = default) => Task.FromResult(
            DurableJobCompletion.Failure("playlist_artwork_unsupported", "Playlist cover repair is unavailable."));
    Task<PlaylistOrchestrationResult> RunAsync(ProtocolExecutionContext execution,
        PlaylistOrchestrationRequest request, CancellationToken cancellationToken = default);
    Task<PlaylistRefreshResult> RefreshAsync(ProtocolExecutionContext execution, Guid playlistLinkId,
        Guid? jobId = null, CancellationToken cancellationToken = default);
}

public interface IBackendPlaylistTargetResolver
{
    IBackendPlaylistTarget Resolve(string targetProtocol);
}

public sealed class BackendPlaylistTargetResolver(IEnumerable<IBackendPlaylistTarget> targets) : IBackendPlaylistTargetResolver
{
    private readonly IReadOnlyDictionary<BackendPlaylistFamily, IBackendPlaylistTarget> _targets = targets
        .ToDictionary(item => item.Family);

    public IBackendPlaylistTarget Resolve(string targetProtocol)
    {
        var family = targetProtocol.Trim().ToLowerInvariant() switch
        {
            "jellyfin" => BackendPlaylistFamily.Jellyfin,
            "subsonic" or "opensubsonic" or "navidrome" => BackendPlaylistFamily.Subsonic,
            _ => throw new NotSupportedException("The playlist target protocol is unsupported.")
        };
        return _targets.TryGetValue(family, out var target)
            ? target
            : throw new InvalidOperationException("The playlist target is not registered.");
    }
}

public sealed partial class PlaylistOrchestrationService : IPlaylistOrchestrationService
{
    private readonly IDbContextFactory<AllstarrDbContext> _factory;
    private readonly IProviderPlaylistSourceGateway _source;
    private readonly IBackendPlaylistTargetResolver _targets;
    private readonly PlaylistMaterializationPlanner _planner;
    private readonly TrackMatchDecisionEngine _matcher;
    private readonly ITrackMatchRepository _trackMatches;
    private readonly IPlatformClock _clock;
    private readonly KeyedAsyncLock _locks;
    private readonly IBackendLibraryAccessResolver _libraryAccess;
    private readonly IProtocolProviderGateway? _providerGateway;
    private readonly IProviderRegistry? _registry;
    private readonly ILogger<PlaylistOrchestrationService>? _logger;
    private readonly PartitionedRateLimiter<Guid> _updatesByHand = PartitionedRateLimiter.Create<Guid, Guid>(playlist =>
        RateLimitPartition.GetFixedWindowLimiter(playlist, _ => new() { PermitLimit = 1, Window = TimeSpan.FromMinutes(2) }));
    private readonly allstarr.Core.ManagedFiles.RecordingKeptFiles? _kept;
    private readonly DurableJobQueue _jobs;
    private readonly ITrackIdentityService? _trackIdentities;

    public PlaylistOrchestrationService(
        IDbContextFactory<AllstarrDbContext> factory,
        IProviderPlaylistSourceGateway source,
        IBackendPlaylistTargetResolver targets,
        PlaylistMaterializationPlanner planner,
        TrackMatchDecisionEngine matcher,
        ITrackMatchRepository trackMatches,
        IPlatformClock clock,
        KeyedAsyncLock locks,
        IBackendLibraryAccessResolver libraryAccess,
        ILogger<PlaylistOrchestrationService>? logger = null,
        IEffectiveProviderPolicyResolver? effectivePolicies = null,
        IProtocolProviderGateway? providerGateway = null, IProviderRegistry? registry = null,
        allstarr.Core.ManagedFiles.RecordingKeptFiles? kept = null, DurableJobQueue? jobs = null,
        allstarr.Core.Music.PublicArtworkWarmer? artwork = null, ITrackIdentityService? trackIdentities = null,
        allstarr.Core.Notifications.IListenerNotifications? notifications = null)
    {
        _notifications = notifications;
        (_factory, _source, _targets, _planner, _matcher, _trackMatches, _clock, _logger) =
            (factory, source, targets, planner, matcher, trackMatches, clock, logger);
        _artwork = artwork;
        _trackIdentities = trackIdentities;
        _effectivePolicies = effectivePolicies;
        _locks = locks;
        _libraryAccess = libraryAccess;
        _providerGateway = providerGateway;
        _registry = registry;
        _kept = kept;
        var jobOptions = new DurableJobOptions();
        _jobs = jobs ?? new DurableJobQueue(factory, jobOptions, new JobPayloadPolicy(jobOptions), clock);
    }

    private readonly IEffectiveProviderPolicyResolver? _effectivePolicies;
    private readonly allstarr.Core.Notifications.IListenerNotifications? _notifications;
    private readonly allstarr.Core.Music.PublicArtworkWarmer? _artwork;

    public async Task<PlaylistOrchestrationResult> RunAsync(
        ProtocolExecutionContext execution,
        PlaylistOrchestrationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Generation <= 0) throw new ArgumentOutOfRangeException(nameof(request));
        var actor = execution.RequireActor();
        await using var initial = await _factory.CreateDbContextAsync(cancellationToken);
        var link = await initial.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == request.PlaylistLinkId,
            cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, link.OwnerUserId);
        PersistenceGuard.RequireLinkContext(execution, actor, link);
        if (!link.Enabled) throw new InvalidOperationException("The playlist is paused. Resume it before synchronizing.");
        var frozenSnapshotId = link.ImportMode == PlaylistImportMode.OneTime
            ? await initial.PlaylistSourceSnapshots.AsNoTracking()
                .Where(item => item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id && item.PublishedAt.HasValue)
                .OrderBy(item => item.PublishedAt)
                .ThenBy(item => item.SnapshotVersion)
                .Select(item => (Guid?)item.Id)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        if (frozenSnapshotId.HasValue && request.SourceSnapshotId.HasValue &&
            request.SourceSnapshotId != frozenSnapshotId)
            throw new InvalidOperationException("A one-time import is frozen to its first published snapshot.");
        var reusingOneTimeImport = frozenSnapshotId.HasValue;
        await RequireSourceAccountAsync(initial, actor, link, reusingOneTimeImport, cancellationToken);
        var sourceSnapshotId = frozenSnapshotId ?? request.SourceSnapshotId;
        var snapshot = sourceSnapshotId.HasValue
            ? await LoadSnapshotAsync(initial, link, sourceSnapshotId.Value, cancellationToken)
            : await CollectWithRetentionLogAsync(execution, link, request.JobId, cancellationToken);
        var (source, decisions, decisionIds) = await MatchAndLoadAsync(
            execution, link, snapshot, request.Progress, cancellationToken);
        await PublishGenerationAsync(link, snapshot, decisionIds, cancellationToken);
        await LogReconciliationAsync(link, cancellationToken);
        var owned = await initial.PlaylistTargetMemberships.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id && (item.Active || item.RemovalConfirmedAt == null))
            .Select(item => new PlaylistOwnedEntry(item.TargetEntryId, item.LibraryTrackId)).ToListAsync(cancellationToken);
        var latestPublishedSnapshotId = await initial.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.OwnerUserId == link.OwnerUserId &&
                           item.PlaylistLinkId == link.Id &&
                           item.PublishedAt.HasValue)
            .OrderByDescending(item => item.SnapshotVersion)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var plan = _planner.Plan(
            PlanMode(link),
            source,
            decisions,
            new PlaylistPlanningTarget(link.TargetProtocol, link.TargetBackendInstanceId, link.TargetPlaylistId),
            new PlaylistPlanningRules(
                link.RuleVersion, request.Generation, link.PreserveManualEntries, link.MirrorStaleEntries,
                owned.Select(item => item.TargetEntryId).ToList(), PlaylistDestinationChange.TakesName(link),
                PlaylistDestinationChange.TakesDescription(link), link.SyncArtwork),
            link.ImportMode == PlaylistImportMode.OneTime ? snapshot.Id : latestPublishedSnapshotId);
        if (!plan.RequiresBackendWrite)
            return new(plan, null, null, false, false);

        var claim = await ClaimRunAsync(
            request, link, snapshot, plan, decisionIds, cancellationToken);
        if (!claim.Claimed)
            return new(
                plan, claim.Run.Id, claim.Run.State, false, true, claim.Run.ConflictCode);
        var runId = claim.Run.Id;

        try
        {
            return await WritePlaylistAsync(new PlaylistWrite(execution, link, snapshot, plan, decisions, decisionIds, owned,
                runId, claim.Reclaimed, reusingOneTimeImport), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await MarkClaimAsync(runId, PlaylistSyncState.Cancelled, "cancelled");
            throw;
        }
        catch (Exception exception)
        {
            var code = exception.GetType().Name.ToLowerInvariant();
            await MarkClaimAsync(
                runId,
                PlaylistSyncState.Failed,
                code[..Math.Min(100, code.Length)]);
            throw;
        }
    }

    private static PlaylistPlanMode PlanMode(PlaylistLinkRecord link) => link.Mode == PlaylistLinkMode.Virtual
        ? PlaylistPlanMode.Virtual
        : link.ImportMode != PlaylistImportMode.OneTime && link.MaterializationMode == PlaylistMaterializationMode.Recreate
            ? PlaylistPlanMode.Recreate
            : PlaylistPlanMode.Reconcile;

    private async Task RequireSourceAccountAsync(AllstarrDbContext db, ProviderActorContext actor, PlaylistLinkRecord link,
        bool reusingOneTimeImport, CancellationToken cancellationToken)
    {
        if (link.ProviderAccountId.HasValue)
        {
            var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == link.ProviderAccountId && item.ProviderId == link.SourceProviderId && (item.Enabled || reusingOneTimeImport),
                cancellationToken);
            if (account == null)
            {
                if (link.SourceProviderId == "lastfm")
                    throw new PlaylistSourceUnavailableException("source_unavailable", ProviderError.LastFmNotConnected(), link.SourceProviderId);
                throw new UnauthorizedAccessException("The selected playlist account is unavailable.");
            }
            if (account.Scope == ProviderAccountScope.Personal &&
                (account.OwnerUserId != link.OwnerUserId || account.OwnerUserId != actor.EffectiveUserId))
                throw new UnauthorizedAccessException("The playlist account is outside the execution owner.");
        }
        else if (!reusingOneTimeImport)
            PersistenceGuard.RequirePublicPlaylistSource(_registry, link.SourceProviderId);
    }

    private sealed record PlaylistWrite(
        ProtocolExecutionContext Execution,
        PlaylistLinkRecord Link,
        PlaylistSourceSnapshotRecord Snapshot,
        PlaylistMaterializationPlan Plan,
        IReadOnlyList<PersistedPlaylistMatchDecision> Decisions,
        IReadOnlyDictionary<Guid, Guid?> DecisionIds,
        List<PlaylistOwnedEntry> Owned,
        Guid RunId,
        bool Reclaimed,
        bool ReusingOneTimeImport);

    private async Task<PlaylistOrchestrationResult> WritePlaylistAsync(PlaylistWrite run, CancellationToken cancellationToken)
    {
        var (link, plan, runId) = (run.Link, run.Plan, run.RunId);
        await using var writeLock = await _locks.AcquireAsync($"playlist-apps:{link.Id:N}", cancellationToken);
        await using var currentDb = await _factory.CreateDbContextAsync(cancellationToken);
        var currentLink = await currentDb.PlaylistLinks.AsNoTracking().SingleAsync(item => item.Id == link.Id, cancellationToken);
        if (!currentLink.Enabled || currentLink.Revision != link.Revision)
            return await RecordFailureAsync(runId, link, plan, PlaylistSyncState.Cancelled,
                "playlist_changed", null, backendWriteAttempted: false, cancellationToken);
        var target = _targets.Resolve(link.TargetProtocol);
        // Saved songs have no cover at the service; their playlist gets Allstarr's own, where the media server takes one.
        var savedSongs = SavedSongsCover.Applies(link);
        var (resolvedArtwork, artworkIssue) = link.SyncArtwork && run.Snapshot.ArtworkReferenceKey != null && !run.ReusingOneTimeImport && !savedSongs
            ? await SourceArtworkAsync(run, target, cancellationToken)
            : (null, null);
        var targetContext = new BackendPlaylistTargetContext(
            link.TargetBackendInstanceId,
            run.Execution.VerifiedBackendPrincipalId,
            link.TargetCredentialReferenceId?.ToString());
        BackendPlaylistSnapshot? before = null;
        if (link.TargetPlaylistId != null)
        {
            var read = await target.ReadAsync(targetContext, link.TargetPlaylistId, cancellationToken);
            if (read.IsSuccess) before = read.Value;
            else if (read.Status is not BackendPlaylistTargetStatus.NotFound)
                return await RecordFailureAsync(runId, link, plan,
                    read.Status == BackendPlaylistTargetStatus.Conflict ? PlaylistSyncState.Conflicted : PlaylistSyncState.Failed,
                    read.ErrorCode ?? read.Status.ToString(), before, backendWriteAttempted: false,
                    cancellationToken);
        }
        var savedSongsCover = savedSongs && link.SyncArtwork && !run.ReusingOneTimeImport && target.Capabilities.CanWriteArtwork &&
            await NeedsSavedSongsCoverAsync(link, before, plan.Mode == PlaylistPlanMode.Recreate, cancellationToken);
        if (savedSongsCover) resolvedArtwork = new(SavedSongsCover.Bytes, SavedSongsCover.ContentType);

        var claims = PlaylistTargetClaims.None;
        if (before is { Members.Count: > 0 } && plan.Mode == PlaylistPlanMode.Reconcile && link.ImportMode != PlaylistImportMode.OneTime)
            (plan, claims) = await FindTargetClaimsAsync(currentDb, link, plan, run.Decisions, before, run.Owned, cancellationToken);
        // The run's rows were stored before the playlist was read, and a retried run still has its earlier attempt's.
        if (!ReferenceEquals(plan, run.Plan) || run.Reclaimed)
            await UpdateRunEntriesAsync(currentDb, runId, plan, run.DecisionIds, cancellationToken);
        var mirrorStale = link.MirrorStaleEntries && link.ImportMode != PlaylistImportMode.OneTime;
        // What this write may take out: another copy of a source song always, and when the link mirrors removals, the
        // songs it owns that the source no longer lists and library copies of songs that now stream.
        var removable = (mirrorStale ? run.Owned.Select(item => item.TargetEntryId).Concat(claims.Replaced).Concat(claims.Streamed) : claims.Replaced)
            .ToHashSet(StringComparer.Ordinal);

        var write = await target.WriteAsync(targetContext, new BackendPlaylistWriteRequest(
            plan.Mode == PlaylistPlanMode.Recreate ? BackendPlaylistWriteMode.Recreate : BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata(plan.Metadata.Name ?? before?.Name ?? run.Snapshot.Name,
                PlaylistDestinationChange.TakesDescription(link) ? plan.Metadata.Description : before?.Description,
                resolvedArtwork?.Bytes, resolvedArtwork?.ContentType),
            link.ImportMode == PlaylistImportMode.OneTime && before != null
                ? before.Members.Select(item => item.BackendItemId).Concat(plan.OrderedBackendItemIds)
                : plan.OrderedBackendItemIds, plan.IdempotencyKey,
            before?.BackendPlaylistId ?? link.TargetPlaylistId,
            before?.NativeRevision, before?.Fingerprint,
            removable, removable.Count > 0)
        { PreserveExistingOrder = link.ImportMode == PlaylistImportMode.OneTime }, cancellationToken);
        if (!write.IsSuccess || write.Value == null)
        {
            var recoveryId = plan.Mode == PlaylistPlanMode.Reconcile &&
                             (link.TargetPlaylistId == null || link.TargetPlaylistId == write.RecoveryPlaylistId)
                ? write.RecoveryPlaylistId
                : null;
            BackendPlaylistSnapshot? recovered = null;
            if (recoveryId != null)
            {
                var recoveryRead = await target.ReadAsync(targetContext, recoveryId, cancellationToken);
                if (recoveryRead.IsSuccess && recoveryRead.Value?.BackendPlaylistId == recoveryId)
                    recovered = recoveryRead.Value;
            }
            return await RecordFailureAsync(runId, link, plan,
                write.Status == BackendPlaylistTargetStatus.Conflict ? PlaylistSyncState.Conflicted : PlaylistSyncState.Failed,
                write.ErrorCode ?? write.Status.ToString(), before, backendWriteAttempted: true,
                cancellationToken, recoveryId, recovered, removable);
        }

        var receipt = artworkIssue == null
            ? write.Value
            : write.Value with
            {
                UnsupportedMetadataFields = write.Value.UnsupportedMetadataFields
                    .Concat([artworkIssue]).Distinct(StringComparer.Ordinal).ToArray()
            };
        var verificationRead = await target.ReadAsync(
            targetContext, receipt.Snapshot.BackendPlaylistId, cancellationToken);
        var verificationError = verificationRead.IsSuccess && verificationRead.Value != null
            ? null
            : verificationRead.ErrorCode ?? verificationRead.Status.ToString().ToLowerInvariant();
        if (verificationRead.IsSuccess && verificationRead.Value != null)
            receipt = receipt with { Snapshot = verificationRead.Value };
        if (savedSongsCover && verificationError == null)
            await RecordSavedSongsCoverAsync(run.Execution, link, receipt.Snapshot, cancellationToken);

        return await PersistSuccessAsync(
            runId, link, plan, before, receipt,
            verificationError, removable, cancellationToken);
    }

    private async Task<(ProviderPlaylistArtwork? Artwork, string? Issue)> SourceArtworkAsync(
        PlaylistWrite run, IBackendPlaylistTarget target, CancellationToken cancellationToken)
    {
        if (!target.Capabilities.CanWriteArtwork) return (null, "artwork_target_unsupported");
        var artwork = await _source.ResolveArtworkAsync(run.Execution, run.Link,
            new ProviderPlaylistArtworkRequest(new ProviderArtworkReference(
                new ProviderExternalResourceId(run.Link.SourceProviderId, ProviderResourceKind.Playlist,
                    run.Link.SourcePlaylistId), revision: run.Snapshot.ProviderRevision)), cancellationToken);
        return artwork.IsSuccess
            ? (artwork.RequireValue(), null)
            : (null, $"artwork_{artwork.Error!.Kind.ToString().ToLowerInvariant()}");
    }

    /// <summary>Whether somebody may update this playlist by hand now: once in two minutes.</summary>
    public bool MayUpdateByHand(Guid playlistLinkId) => _updatesByHand.AttemptAcquire(playlistLinkId).IsAcquired;

    public async Task<PlaylistRefreshResult> RefreshAsync(
        ProtocolExecutionContext execution,
        Guid playlistLinkId,
        Guid? jobId = null,
        CancellationToken cancellationToken = default)
    {
        var actor = execution.RequireActor();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == playlistLinkId, cancellationToken)
            ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, link.OwnerUserId);
        PersistenceGuard.RequireLinkContext(execution, actor, link);
        if (!link.Enabled) throw new InvalidOperationException("The playlist is paused. Resume it before refreshing.");
        if (link.ImportMode == PlaylistImportMode.OneTime)
            throw new InvalidOperationException("A one-time import keeps its original snapshot and cannot refresh from the source.");
        var snapshot = await CollectWithRetentionLogAsync(
            execution, link, jobId, cancellationToken);
        var (_, _, decisionIds) = await MatchAndLoadAsync(execution, link, snapshot, null, cancellationToken);
        var rematchJobId = await PublishGenerationAsync(link, snapshot, decisionIds, cancellationToken);
        await LogReconciliationAsync(link, cancellationToken);
        return new PlaylistRefreshResult(snapshot.Id, snapshot.SnapshotVersion, snapshot.ProviderRevision, rematchJobId);
    }

    public async Task PublishExistingDecisionsAsync(
        ProtocolExecutionContext execution,
        Guid playlistLinkId,
        long expectedLinkRevision,
        Guid sourceSnapshotId,
        IReadOnlyCollection<Guid> externalSnapshotIds,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<Guid, Guid>? expectedAcceptedDecisions = null)
    {
        var actor = execution.RequireActor();
        var access = _kept == null ? BackendLibraryAccessContext.Unavailable :
            await _libraryAccess.ResolveUserAsync(actor.EffectiveUserId!.Value, cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var preparation = _kept == null ? null : await _kept.PreparePlaylistInterestsAsync(db,
            playlistLinkId, expectedLinkRevision, actor.EffectiveUserId!.Value, access, cancellationToken,
            new(sourceSnapshotId, RematchedExternalIds: externalSnapshotIds));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var link = await db.PlaylistLinks.SingleOrDefaultAsync(item =>
            item.Id == playlistLinkId,
            cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, link.OwnerUserId);
        if (link.Revision != expectedLinkRevision)
            throw new DbUpdateConcurrencyException("The playlist changed before rematch publication.");
        var snapshot = await LoadSnapshotAsync(db, link, sourceSnapshotId, cancellationToken);
        var currentId = await db.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.OwnerUserId == link.OwnerUserId &&
                           item.PlaylistLinkId == link.Id &&
                           item.PublishedAt.HasValue)
            .OrderByDescending(item => item.SnapshotVersion)
            .ThenByDescending(item => item.RetrievedAt)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (currentId != snapshot.Id)
            throw new DbUpdateConcurrencyException("The published playlist changed before rematch publication.");
        var externalIds = externalSnapshotIds.Distinct().ToArray();
        var entries = await db.PlaylistSourceEntries
            .Where(item => item.PlaylistSourceSnapshotId == snapshot.Id &&
                           externalIds.Contains(item.ExternalMetadataSnapshotId))
            .ToListAsync(cancellationToken);
        if (entries.Select(item => item.ExternalMetadataSnapshotId).Distinct().Count() != externalIds.Length)
            throw new DbUpdateConcurrencyException("The rematched playlist rows changed before publication.");
        var latest = await DurablePlaylistProjectionReader.LoadLatestRematchDecisionsAsync(db,
            link.OwnerUserId, externalIds, cancellationToken);
        if (latest.Count != externalIds.Length)
            throw new InvalidOperationException("A rematched playlist cannot publish without one decision per source entry.");
        if (expectedAcceptedDecisions != null)
        {
            var protectedIds = await ManualTrackOverrides.ProtectedSnapshotIdsAsync(db, externalIds, cancellationToken);
            var sources = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => externalIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, cancellationToken);
            var ownerCurrent = await db.Users.AsNoTracking().AnyAsync(item => item.Id == link.OwnerUserId && item.Enabled &&
                item.BackendType == execution.Principal!.BackendType && item.BackendInstanceId == execution.BackendInstanceId &&
                item.BackendPrincipalId == execution.VerifiedBackendPrincipalId, cancellationToken);
            if (!ownerCurrent || protectedIds.Count > 0 || externalIds.Any(id => !expectedAcceptedDecisions.TryGetValue(id, out var expected) ||
                latest[id].Id != expected || latest[id].State != TrackMatchState.Accepted ||
                latest[id].MatcherVersion != TrackMatchDecisionEngine.AlgorithmVersion ||
                !sources.TryGetValue(id, out var source) || latest[id].SourceSnapshotVersion != source.SnapshotVersion ||
                source.OwnerUserId != link.OwnerUserId || source.ProviderAccountId != link.ProviderAccountId ||
                (source.Protocol == "opensubsonic" ? "subsonic" : source.Protocol) != execution.Principal!.BackendType ||
                source.BackendInstanceId != execution.BackendInstanceId || source.BackendPrincipalId != execution.VerifiedBackendPrincipalId))
                throw new DbUpdateConcurrencyException("The accepted playlist selection changed before publication.");
        }
        foreach (var entry in entries)
            entry.PublishedTrackMatchId = latest[entry.ExternalMetadataSnapshotId].Id;
        await db.SaveChangesAsync(cancellationToken);
        if (_kept != null)
        {
            await _kept.StagePlaylistInterestsAsync(db, link, access, execution.CorrelationId, cancellationToken,
                preparation: preparation);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task LogReconciliationAsync(
        PlaylistLinkRecord link,
        CancellationToken cancellationToken)
    {
        if (_logger == null && _notifications == null) return;
        var projection = await new DurablePlaylistProjectionReader(_factory, _libraryAccess)
            .ReadByLinkIdAsync(
                link.OwnerUserId,
                link.Id,
                cancellationToken);
        var value = projection?.Reconciliation;
        if (projection == null || value == null) return;
        // A first sync adds every song, which is not news; neither is a sync that changed nothing.
        if (_notifications != null && (value.AddedPositions.Count > 0 || value.RemovedPositions.Count > 0) &&
            !(value.RemovedPositions.Count == 0 && value.AddedPositions.Count >= value.PublishedRows))
            await _notifications.RaiseAsync(new(allstarr.Core.Notifications.ListenerNotificationKind.PlaylistChanged, link.OwnerUserId,
                projection.Name, Count: value.AddedPositions.Count, Removed: value.RemovedPositions.Count,
                Key: $"playlist:{link.Id:N}:{projection.SnapshotId:N}"), cancellationToken);
        if (_logger == null) return;
        _logger.LogInformation(
            "Playlist reconciliation completed. PlaylistLink: {PlaylistLink}. SnapshotVersion: {SnapshotVersion}. ProviderRows: {ProviderRows}. RawRows: {RawRows}. MappedRows: {MappedRows}. PersistedRows: {PersistedRows}. PublishedRows: {PublishedRows}. Accepted: {Accepted}. Tentative: {Tentative}. Rejected: {Rejected}. Unresolved: {Unresolved}. PlayableRoutes: {PlayableRoutes}. MaterializedRows: {MaterializedRows}. ProtocolVisibleRows: {ProtocolVisibleRows}. AddedPositions: {AddedPositions}. RemovedPositions: {RemovedPositions}. MovedPositions: {MovedPositions}. DuplicatedPositions: {DuplicatedPositions}. ChangedPositions: {ChangedPositions}",
            CanonicalCatalogKeys.Hash(link.Id.ToString("N"))[..12],
            projection.SnapshotVersion,
            value.ProviderAdvertisedRows,
            value.RawRows,
            value.MappedRows,
            value.PersistedSourceRows,
            value.PublishedRows,
            value.Accepted,
            value.Tentative,
            value.Rejected,
            value.Unresolved,
            value.PlayableRoutes,
            value.MaterializedTargetRows,
            value.ProtocolVisibleRows,
            string.Join(',', value.AddedPositions),
            string.Join(',', value.RemovedPositions),
            string.Join(',', value.MovedPositions),
            string.Join(',', value.DuplicatedPositions),
            string.Join(',', value.ChangedPositions));
    }

    internal async Task<Guid?> PublishGenerationAsync(
        PlaylistLinkRecord link,
        PlaylistSourceSnapshotRecord snapshot,
        IReadOnlyDictionary<Guid, Guid?> decisionIds,
        CancellationToken cancellationToken)
    {
        await using var publicationLock = await _locks.AcquireAsync($"playlist-publication:{link.Id:N}", cancellationToken);
        var access = _kept == null ? BackendLibraryAccessContext.Unavailable :
            await _libraryAccess.ResolveUserAsync(link.OwnerUserId, cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        // Choose delivery before the first publication. Stored playlists keep their destination and refresh behavior.
        if (link.Mode != PlaylistLinkMode.Virtual && link.TargetPlaylistId == null && snapshot.SourceKind == PlaylistSourceKinds.Feed &&
            !await db.PlaylistSourceSnapshots.AnyAsync(item => item.PlaylistLinkId == link.Id && item.PublishedAt != null, cancellationToken) &&
            !await db.PlaylistSyncRuns.AnyAsync(item => item.PlaylistLinkId == link.Id, cancellationToken))
        {
            db.PlaylistLinks.Attach(link);
            link.Mode = PlaylistLinkMode.Virtual;
            link.ProjectionMode = PlaylistProjectionMode.Resolved;
            link.TargetCredentialReferenceId = null;
            link.DestinationMode = PlaylistDestinationMode.New;
            link.UpdatedAt = _clock.UtcNow;
            link.Revision++;
            await db.SaveChangesAsync(cancellationToken);
        }
        var preparation = _kept == null ? null : await _kept.PreparePlaylistInterestsAsync(db,
            link.Id, link.Revision, link.OwnerUserId, access, cancellationToken, new(snapshot.Id, decisionIds));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var published = await db.PlaylistSourceSnapshots.SingleAsync(item =>
            item.Id == snapshot.Id &&
            item.OwnerUserId == link.OwnerUserId &&
            item.PlaylistLinkId == link.Id,
            cancellationToken);
        var entries = await db.PlaylistSourceEntries
            .Where(item => item.PlaylistSourceSnapshotId == snapshot.Id)
            .ToListAsync(cancellationToken);
        if (entries.Count != decisionIds.Count ||
            entries.Any(item => !decisionIds.TryGetValue(item.Id, out var decisionId) ||
                                !decisionId.HasValue))
            throw new InvalidOperationException("A playlist generation cannot publish without one durable decision per source entry.");
        var matchIds = decisionIds.Values.Select(item => item!.Value).Distinct().ToArray();
        var matches = await db.TrackMatches.AsNoTracking()
            .Where(item => item.OwnerUserId == link.OwnerUserId && matchIds.Contains(item.Id))
            .Select(item => new { item.Id, item.ExternalSnapshotId, item.State })
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        if (matches.Count != matchIds.Length ||
            entries.Any(item =>
                !matches.TryGetValue(decisionIds[item.Id]!.Value, out var match) ||
                match.ExternalSnapshotId != item.ExternalMetadataSnapshotId))
            throw new InvalidOperationException("A playlist generation references an unavailable match decision.");
        foreach (var entry in entries)
            entry.PublishedTrackMatchId = decisionIds[entry.Id];
        published.PublishedAt = _clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        if (_kept != null)
        {
            var currentLink = await db.PlaylistLinks.AsNoTracking().SingleAsync(item => item.Id == link.Id, cancellationToken);
            await _kept.StagePlaylistInterestsAsync(db, currentLink, access, published.CorrelationId, cancellationToken,
                preparation: preparation);
            await db.SaveChangesAsync(cancellationToken);
        }
        Guid? rematchJobId = null;
        if (_trackMatches is { SupportsExternalMatching: true } && matches.Values.Any(item =>
                item.State is TrackMatchState.Unresolved or TrackMatchState.Suggested or TrackMatchState.Ambiguous))
        {
            var queued = await _jobs.EnqueuePlaylistRematchInExistingTransactionAsync(db,
                new DurableJobEnqueueRequest<PlaylistRematchJobPayload>(
                    TrackRematchJobHandler.Type,
                    $"playlist-refresh-rematch:{link.Id:N}:",
                    new("", "", PlaylistLinkId: link.Id, RefreshPending: true, RequestedSnapshotId: snapshot.Id),
                    link.OwnerUserId, CorrelationId: published.CorrelationId), cancellationToken);
            rematchJobId = queued.JobId;
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        try
        {
            await using var cleanup = await _factory.CreateDbContextAsync(cancellationToken);
            await PlaylistSnapshotRetention.PruneSourcesAsync(cleanup, link.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Playlist snapshot cleanup failed; retention will retry.");
        }
        return rematchJobId;
    }
}

public static class PlaylistOrchestrationRegistration
{
    public static IServiceCollection AddPlaylistOrchestration(this IServiceCollection services)
    {
        services.AddHttpClient(SubsonicPlaylistTarget.HttpClientName);
        services.AddSingleton<IBackendPlaylistAuthenticationResolver, EncryptedSubsonicPlaylistAuthenticationResolver>();
        services.AddSingleton<IBackendPlaylistTarget, JellyfinPlaylistTarget>();
        services.AddSingleton<IBackendPlaylistTarget, SubsonicPlaylistTarget>();
        services.AddSingleton<ProviderPlaylistSnapshotCollector>();
        services.AddSingleton<IProviderPlaylistSourceGateway, ProviderPlaylistSourceGateway>();
        services.AddSingleton<PlaylistMaterializationPlanner>();
        services.AddSingleton<TrackMatchDecisionEngine>();
        services.AddSingleton<IPlaylistVirtualizationService, PlaylistVirtualizationService>();
        services.AddSingleton<allstarr.Core.Protocols.IPlaylistMutationResolver, allstarr.Core.Protocols.PlaylistMutationResolver>();
        services.AddSingleton<allstarr.Core.Protocols.Jellyfin.JellyfinVirtualPlaylistProtocolAdapter>();
        services.AddSingleton<allstarr.Core.Protocols.Subsonic.SubsonicVirtualPlaylistProtocolAdapter>();
        services.AddSingleton<IBackendPlaylistTargetResolver, BackendPlaylistTargetResolver>();
        services.AddSingleton<KeyedAsyncLock>();
        services.AddSingleton<PlaylistOrchestrationService>();
        services.AddSingleton<ProviderPlaylistUpdateService>();
        services.AddSingleton<DurablePlaylistProjectionReader>();
        services.AddSingleton<IPlaylistOrchestrationService>(provider => provider.GetRequiredService<PlaylistOrchestrationService>());
        services.AddSingleton<IPlaylistTrackRetentionQueue, PlaylistTrackRetentionQueue>();
        services.AddSingleton<IDurableJobHandler, PlaylistMaterializationJobHandler>();
        services.AddSingleton<IDurableJobHandler, PlaylistTrackRetentionJobHandler>();
        services.AddSingleton<IDurableJobHandler, ProviderPlaylistUpdateJobHandler>();
        return services;
    }
}
