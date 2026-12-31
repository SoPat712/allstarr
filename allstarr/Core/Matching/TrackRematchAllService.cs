using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed record TrackRematchAllPreview(
    string ConfirmationId,
    string AlgorithmVersion,
    DateTimeOffset SnapshotCutoff,
    string SnapshotFingerprint,
    Guid? ScopeOwnerUserId,
    int TotalTracks,
    int ResolvedTracks,
    int ReviewTracks,
    int UnresolvedTracks,
    int ProtectedManualTracks,
    int AutomaticDecisionsToReplace,
    int TracksToRematch)
{
    public bool CanApply => TracksToRematch > 0;
}

public sealed record TrackRematchAllJobPayload(
    Guid OperationId,
    string TargetAlgorithmVersion,
    DateTimeOffset SnapshotCutoff,
    string SnapshotFingerprint,
    Guid? ScopeOwnerUserId,
    int ApprovedCount,
    bool Force,
    string Scope = TrackRematchScopes.All);

public sealed class TrackRematchAllService(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    DurableJobQueue jobs,
    IPlatformClock clock, IProviderRegistry? registry = null)
{
    internal const string ForcePolicyVersion = "bulk-rematch-v1";
    internal const string RolloutPolicyVersion = "algorithm-rollout-v1";
    internal const string RolloutFallbackPolicyVersion = "algorithm-rollout-final-v1";
    // A song some music service never answered for, not even on a run's last try. It keeps its match and waits a day:
    // starting over at once would search every service for it again, all day long.
    internal const string UnansweredOutcome = "skipped_unanswered";
    private static readonly TimeSpan UnansweredWait = TimeSpan.FromDays(1);

    public async Task<TrackRematchAllPreview> PreviewAsync(
        TrackMatchActor actor,
        Guid? scopeOwnerUserId,
        CancellationToken cancellationToken = default)
    {
        RequireScopeAuthority(actor, scopeOwnerUserId);
        var cutoff = clock.UtcNow;
        var scope = await ReadScopeAsync(scopeOwnerUserId, cutoff, cancellationToken);
        var eligible = scope.Groups.Where(item => !item.ProtectedManual).ToArray();
        return new(
            scope.ConfirmationId,
            TrackMatchDecisionEngine.AlgorithmVersion,
            scope.SnapshotCutoff,
            scope.SnapshotFingerprint,
            scopeOwnerUserId,
            scope.Groups.Count,
            scope.Groups.Count(item => item.Decision?.State is TrackMatchState.Accepted or TrackMatchState.Pinned),
            scope.Groups.Count(item => item.Decision?.State is TrackMatchState.Suggested or TrackMatchState.Ambiguous),
            scope.Groups.Count(item => item.Decision == null || item.Decision.State is
                TrackMatchState.Unresolved or TrackMatchState.Rejected),
            scope.Groups.Count(item => item.ProtectedManual),
            eligible.Count(item => item.Decision != null),
            eligible.Length);
    }

    public Task<DurableJobEnqueueResult> QueueForceAsync(
        TrackMatchActor actor,
        TrackRematchAllPreview preview,
        CancellationToken cancellationToken = default)
    {
        RequireScopeAuthority(actor, preview.ScopeOwnerUserId);
        return EnqueueAsync(
            actor.UserId,
            $"manual:{preview.ConfirmationId}",
            preview.SnapshotCutoff,
            preview.SnapshotFingerprint,
            preview.ScopeOwnerUserId,
            preview.TracksToRematch,
            true,
            cancellationToken);
    }

    public async Task<int> QueueAlgorithmUpgradesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Reading every listener's matches takes seconds and nearly always finds nothing, so it looks before it holds up
        // everybody else's writes. What it finds is read again under the lock.
        if (await FindRolloutAsync(db, cancellationToken) == null) return 0;
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        if (await FindRolloutAsync(db, cancellationToken) is not var (ownerUserId, scope, outdated)) return 0;
        var result = await EnqueueAsync(
            ownerUserId,
            $"algorithm:{TrackMatchDecisionEngine.AlgorithmVersion}:{Guid.CreateVersion7():N}",
            scope.SnapshotCutoff,
            scope.SnapshotFingerprint,
            ownerUserId,
            outdated,
            false,
            cancellationToken,
            db);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result.Created ? 1 : 0;
    }

    // The first listener with songs an earlier version matched, unless work for some is already waiting.
    private async Task<(Guid OwnerUserId, TrackRematchScope Scope, int Outdated)?> FindRolloutAsync(AllstarrDbContext db, CancellationToken cancellationToken)
    {
        var cutoff = clock.UtcNow;
        if (await HasRolloutJobAsync(db, cancellationToken)) return null;
        var owners = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => item.ResourceKind == "track")
            .Select(item => item.OwnerUserId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        foreach (var ownerUserId in owners)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scope = await ReadScopeAsync(
                ownerUserId, cutoff, cancellationToken, algorithmRollout: true);
            var targets = scope.Groups.Where(item =>
                    !item.ProtectedManual &&
                    item.Decision != null &&
                    item.Decision.MatcherVersion != TrackMatchDecisionEngine.AlgorithmVersion)
                .ToArray();
            // A song this version could not decide, because that takes a person, is not tried again every ten minutes.
            if (targets.Length > 0 && await ReadSettledRowsAsync(db, ownerUserId, cutoff - UnansweredWait, cancellationToken) is { Count: > 0 } settled)
                targets = targets.Where(item => !settled.Contains(RowHash(item.Snapshot.Id))).ToArray();
            if (targets.Length > 0) return (ownerUserId, scope, targets.Length);
        }
        return null;
    }

    internal async Task<bool> IsRollingOutAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await HasRolloutJobAsync(db, cancellationToken);
    }

    private static Task<bool> HasRolloutJobAsync(AllstarrDbContext db, CancellationToken cancellationToken) =>
        db.Jobs.AsNoTracking().AnyAsync(item =>
            item.Type == TrackRematchJobHandler.Type &&
            item.IdempotencyKey.StartsWith("track-rematch-all:algorithm:") &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.Running ||
             item.State == DurableJobState.RetryScheduled), cancellationToken);

    internal async Task<TrackRematchWork> ReadWorkAsync(
        TrackRematchAllJobPayload payload,
        CancellationToken cancellationToken)
    {
        var algorithmRollout = !payload.Force && payload.Scope == TrackRematchScopes.Algorithm;
        var scope = await ReadScopeAsync(
            payload.ScopeOwnerUserId, algorithmRollout ? clock.UtcNow : payload.SnapshotCutoff,
            cancellationToken, algorithmRollout);
        var operationCorrelation = OperationCorrelation(payload.OperationId);
        if (!algorithmRollout && !scope.SnapshotFingerprint.Equals(payload.SnapshotFingerprint, StringComparison.Ordinal))
            return new([], operationCorrelation, true);
        var skippedHashes = await ReadPermanentSkipsAsync(
            operationCorrelation, cancellationToken);
        var targets = scope.Groups
            .Where(item => !item.ProtectedManual)
            .Where(item => payload.Force
                ? item.Decision?.CorrelationId != operationCorrelation ||
                  item.Decision.MatcherVersion != payload.TargetAlgorithmVersion
                : item.Decision != null &&
                  item.Decision.MatcherVersion != payload.TargetAlgorithmVersion)
            .Select(item => new TrackRematchWorkItem(
                item.Snapshot,
                RowHash(item.Snapshot.Id)))
            .Where(item => !skippedHashes.Contains(item.RowHash))
            .OrderBy(item => item.Snapshot.Id)
            .ToArray();
        return new(targets, operationCorrelation, false);
    }

    internal async Task<HashSet<Guid>> ReadProtectedOverrideIdsAsync(
        IReadOnlyCollection<Guid> snapshotIds,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ManualTrackOverrides.ProtectedSnapshotIdsAsync(db, snapshotIds, cancellationToken);
    }

    private Task<DurableJobEnqueueResult> EnqueueAsync(
        Guid ownerUserId,
        string requestKey,
        DateTimeOffset snapshotCutoff,
        string snapshotFingerprint,
        Guid? scopeOwnerUserId,
        int approvedCount,
        bool force,
        CancellationToken cancellationToken,
        AllstarrDbContext? db = null)
    {
        var operationId = OperationId($"{ownerUserId:N}:{requestKey}");
        var request = new DurableJobEnqueueRequest<TrackRematchAllJobPayload>(
            TrackRematchJobHandler.Type,
            $"track-rematch-all:{requestKey}",
            new(
                operationId,
                TrackMatchDecisionEngine.AlgorithmVersion,
                snapshotCutoff,
                snapshotFingerprint,
                scopeOwnerUserId,
                approvedCount,
                force,
                force ? TrackRematchScopes.All : TrackRematchScopes.Algorithm),
            OwnerUserId: ownerUserId,
            Priority: force ? 0 : -100,
            MaxAttempts: 25,
            MaxDeferrals: 10_000,
            CorrelationId: OperationCorrelation(operationId));
        return db == null
            ? jobs.EnqueueAsync(request, cancellationToken)
            : jobs.EnqueueInExistingTransactionAsync(db, request, cancellationToken);
    }

    private async Task<TrackRematchScope> ReadScopeAsync(
        Guid? ownerUserId,
        DateTimeOffset snapshotCutoff,
        CancellationToken cancellationToken,
        bool algorithmRollout = false)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var publicProviders = registry?.Providers.Where(item => Core.Playlists.PersistenceGuard.IsPublicPlaylistSource(registry, item.Id))
            .Select(item => item.Id).ToArray() ?? [];
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => (!ownerUserId.HasValue || item.OwnerUserId == ownerUserId.Value) &&
                           item.ResourceKind == "track" &&
                           item.RetrievedAt <= snapshotCutoff &&
                           db.Users.Any(user => user.Id == item.OwnerUserId && user.Enabled &&
                               user.BackendType == (item.Protocol == "opensubsonic" ? "subsonic" : item.Protocol) &&
                               user.BackendInstanceId == item.BackendInstanceId &&
                               user.BackendPrincipalId == item.BackendPrincipalId) &&
                           (item.ProviderAccountId == null && publicProviders.Contains(item.ProviderId) ||
                            item.ProviderAccountId != null && db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                               account.Enabled && account.ProviderId == item.ProviderId &&
                               (account.OwnerUserId == null || account.OwnerUserId == item.OwnerUserId))))
            .Select(item => new TrackRematchSnapshot(
                item.Id,
                item.OwnerUserId,
                item.ProviderTrackIdentityId,
                item.ProviderAccountId,
                item.ProviderId,
                item.ExternalIdHash,
                item.Protocol,
                item.BackendInstanceId,
                item.BackendPrincipalId,
                item.SnapshotVersion,
                item.RetrievedAt))
            .ToArrayAsync(cancellationToken);
        if (snapshots.Length == 0)
            return new(CanonicalCatalogKeys.Hash(string.Empty), DateTimeOffset.UnixEpoch, CanonicalCatalogKeys.Hash(string.Empty), []);

        var snapshotGroups = snapshots
            .GroupBy(item => new TrackRematchSourceKey(
                item.OwnerUserId,
                item.Protocol,
                item.BackendInstanceId,
                item.BackendPrincipalId,
                $"{item.ProviderId.ToLowerInvariant()}:{item.ExternalIdHash}"))
            .Select(group => new
            {
                Snapshots = group.ToArray(),
                Current = group.OrderByDescending(item => item.SnapshotVersion)
                    .ThenByDescending(item => item.RetrievedAt)
                    .ThenByDescending(item => item.Id)
                    .First()
            })
            .ToArray();
        var snapshotIds = snapshots.Select(item => item.Id).ToArray();
        var decisionQuery = db.TrackMatches.AsNoTracking()
            .Where(item => snapshotIds.Contains(item.ExternalSnapshotId));
        var versions = decisionQuery.GroupBy(item => item.ExternalSnapshotId)
            .Select(group => new
            {
                ExternalSnapshotId = group.Key,
                DecisionVersion = group.Max(item => item.DecisionVersion)
            });
        var decisions = await Core.Playlists.PlaylistMatchReads.WithoutCandidates(decisionQuery.Join(
                versions,
                item => new { item.ExternalSnapshotId, item.DecisionVersion },
                version => new { version.ExternalSnapshotId, version.DecisionVersion },
                (item, _) => item))
            .ToArrayAsync(cancellationToken);
        var decisionsBySnapshot = decisions.ToDictionary(item => item.ExternalSnapshotId);
        var protectedSnapshots = await ManualTrackOverrides.ProtectedSnapshotIdsAsync(db, snapshotIds, cancellationToken);
        var groups = snapshotGroups.Select(group => new TrackRematchGroup(
                group.Current,
                group.Snapshots.Select(item => decisionsBySnapshot.GetValueOrDefault(item.Id))
                    .Where(item => item != null).OrderByDescending(item => item!.DecidedAt)
                    .ThenByDescending(item => item!.DecisionVersion).FirstOrDefault(),
                group.Snapshots.Any(item => protectedSnapshots.Contains(item.Id) ||
                    algorithmRollout && decisionsBySnapshot.GetValueOrDefault(item.Id)?.State == TrackMatchState.Pinned)))
            .ToArray();
        var snapshotFingerprint = CanonicalCatalogKeys.Hash(string.Join('\n', groups
            .OrderBy(item => item.Snapshot.Id)
            .Select(item => $"{item.Snapshot.Id:N}:{item.Snapshot.SnapshotVersion}")));
        var confirmationId = CanonicalCatalogKeys.Hash(string.Join('\n', groups
            .OrderBy(item => item.Snapshot.Id)
            .Select(item =>
                $"{item.Snapshot.Id:N}:{item.Snapshot.SnapshotVersion}:" +
                $"{item.Decision?.Id.ToString("N") ?? "none"}:" +
                $"{item.Decision?.DecisionVersion ?? 0}:{item.Decision?.Revision ?? 0}:" +
                item.ProtectedManual)));
        return new(confirmationId, snapshots.Max(item => item.RetrievedAt), snapshotFingerprint, groups);
    }

    private async Task<HashSet<string>> ReadPermanentSkipsAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var details = await db.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "track-rematch" &&
                           item.CorrelationId == correlationId &&
                           item.Outcome.StartsWith("skipped_"))
            .Select(item => item.DetailsJson)
            .ToArrayAsync(cancellationToken);
        return RowHashes(details, _ => true);
    }

    private static async Task<HashSet<string>> ReadSettledRowsAsync(AllstarrDbContext db, Guid ownerUserId, DateTimeOffset unansweredSince,
        CancellationToken cancellationToken)
    {
        var details = await db.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "track-rematch" && item.ActorUserId == ownerUserId && item.Outcome.StartsWith("skipped_") &&
                (item.Outcome != UnansweredOutcome || item.CreatedAt >= unansweredSince) &&
                item.DetailsJson.Contains(TrackMatchDecisionEngine.AlgorithmVersion))
            .Select(item => item.DetailsJson)
            .ToArrayAsync(cancellationToken);
        return RowHashes(details, root => root.TryGetProperty("version", out var version) &&
            version.ValueKind == JsonValueKind.String && version.GetString() == TrackMatchDecisionEngine.AlgorithmVersion);
    }

    private static HashSet<string> RowHashes(IEnumerable<string> details, Func<JsonElement, bool> counts)
    {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var json in details)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                if (counts(document.RootElement) && document.RootElement.TryGetProperty("row", out var row) &&
                    row.GetString() is { Length: 24 } hash)
                    hashes.Add(hash);
            }
            catch (JsonException)
            {
            }
        }
        return hashes;
    }

    internal static string OperationCorrelation(Guid operationId) =>
        $"track-rematch:{operationId:N}";

    internal static string RowHash(Guid snapshotId) =>
        Convert.ToHexString(SHA256.HashData(snapshotId.ToByteArray()).AsSpan(0, 12)).ToLowerInvariant();

    internal static bool IsManagedPolicy(string policyVersion) =>
        policyVersion is ForcePolicyVersion or RolloutPolicyVersion or RolloutFallbackPolicyVersion;

    internal static bool RequiresAuthorityGuard(string policyVersion) =>
        IsManagedPolicy(policyVersion);

    private static void RequireScopeAuthority(TrackMatchActor actor, Guid? scopeOwnerUserId)
    {
        if (actor.UserId == Guid.Empty ||
            (scopeOwnerUserId != actor.UserId && !actor.IsAdministrator))
            throw new UnauthorizedAccessException("Only an administrator can rematch another user's tracks or all tracks.");
    }

    internal static AuditEventRecord SuccessAudit(
        Guid ownerUserId,
        Guid snapshotId,
        string correlationId,
        int decisionVersion,
        DateTimeOffset createdAt,
        bool libraryPrimary = false) => new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = ownerUserId,
            Category = "track-rematch",
            Action = "automatic.review",
            Outcome = "rematched",
            CorrelationId = correlationId,
            DetailsJson = JsonSerializer.Serialize(new
            {
                row = RowHash(snapshotId),
                decisionVersion,
                libraryPrimary
            }),
            CreatedAt = createdAt
        };

    private static Guid OperationId(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(hash.AsSpan(0, 16));
    }

    private sealed record TrackRematchSourceKey(
        Guid OwnerUserId,
        string Protocol,
        string BackendInstanceId,
        string BackendPrincipalId,
        string SourceIdentity);

    private sealed record TrackRematchGroup(
        TrackRematchSnapshot Snapshot,
        TrackMatchRecord? Decision,
        bool ProtectedManual);

    private sealed record TrackRematchScope(
        string ConfirmationId,
        DateTimeOffset SnapshotCutoff,
        string SnapshotFingerprint,
        IReadOnlyList<TrackRematchGroup> Groups);
}

internal sealed record TrackRematchSnapshot(
    Guid Id,
    Guid OwnerUserId,
    Guid? ProviderTrackIdentityId,
    Guid? ProviderAccountId,
    string ProviderId,
    string ExternalIdHash,
    string Protocol,
    string BackendInstanceId,
    string BackendPrincipalId,
    int SnapshotVersion,
    DateTimeOffset RetrievedAt);

internal sealed record TrackRematchWorkItem(
    TrackRematchSnapshot Snapshot,
    string RowHash);

internal sealed record TrackRematchWork(
    IReadOnlyList<TrackRematchWorkItem> Pending,
    string OperationCorrelation,
    bool ScopeChanged);

public sealed class TrackRematchAllJobHandler(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    TrackRematchAllService rematches,
    ITrackMatchRepository trackMatches,
    IPlatformClock clock,
    PlaylistMatchPublication? publications = null,
    ILogger<TrackRematchAllJobHandler>? logger = null)
{
    private const int BatchSize = 25;

    public async Task<DurableJobCompletion> ExecuteAsync(
        DurableJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var payload = ReadPayload(context);
        if (payload == null || !context.Claim.OwnerUserId.HasValue)
            return DurableJobCompletion.Failure(
                "track_rematch_payload_invalid",
                "The rematch request is invalid or targets a retired matching algorithm.");

        if (!await ValidateInitiatorAsync(context.Claim.OwnerUserId.Value, payload.ScopeOwnerUserId, cancellationToken))
            return DurableJobCompletion.Failure(
                "track_rematch_forbidden", "The rematch initiator is disabled or no longer authorized for this scope.");
        var work = await rematches.ReadWorkAsync(payload, cancellationToken);
        if (work.ScopeChanged)
            return DurableJobCompletion.Failure(
                "track_rematch_scope_changed",
                "The confirmed snapshot scope changed before the rematch finished; queue a new preview.");
        if (work.Pending.Count == 0)
        {
            if (publications != null) await publications.QueueAsync(cancellationToken);
            var promoted = await LibraryPrimaryCountAsync(work.OperationCorrelation, cancellationToken);
            await SaveRolloutActivityAsync(context, payload, payload.ApprovedCount, payload.ApprovedCount, promoted, cancellationToken);
            if (promoted > 0)
                await context.ReportProgressAsync(new("track.rematch", $"Now plays from your library: {promoted} songs"), cancellationToken);
            return DurableJobCompletion.Success();
        }

        var lastTry = await IsLastTryAsync(context, payload, cancellationToken);
        var batch = work.Pending.Take(BatchSize).ToArray();
        var runtimes = await LoadRuntimesAsync(
            batch.Select(item => item.Snapshot.OwnerUserId).Distinct().ToArray(),
            cancellationToken);
        var protectedIds = await rematches.ReadProtectedOverrideIdsAsync(
            batch.Select(item => item.Snapshot.Id).ToArray(), cancellationToken);
        var completed = Math.Max(0, payload.ApprovedCount - work.Pending.Count);
        var total = Math.Max(payload.ApprovedCount, completed + work.Pending.Count);
        var started = Stopwatch.GetTimestamp();
        var transientFailures = 0;
        var errors = new List<Exception>();
        var audits = new List<AuditEventRecord>(batch.Length);
        await SaveRolloutActivityAsync(context, payload, completed, total,
            await LibraryPrimaryCountAsync(work.OperationCorrelation, cancellationToken), cancellationToken);

        foreach (var item in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RowOutcome outcome;
            if (protectedIds.Contains(item.Snapshot.Id)) outcome = new(true, "skipped_manual");
            else if (runtimes.TryGetValue(item.Snapshot.OwnerUserId, out var runtime) &&
                CreateExecution(context, runtime, item.Snapshot, cancellationToken) is { } execution)
                outcome = await RematchAsync(execution, item.Snapshot.Id, work.OperationCorrelation, payload.Force, lastTry, cancellationToken);
            else outcome = new(false, "retry_identity_unavailable");

            if (outcome.Audit != null) audits.Add(Audit(context, item, outcome.Audit, null));
            if (outcome.Error != null) errors.Add(outcome.Error);
            if (outcome.Done) completed++;
            else transientFailures++;
        }
        // One line a run, without the message: it can hold a song's name.
        if (errors.Count > 0)
            logger?.LogWarning("{Count} songs could not be matched again and are tried later; the first failed with {ErrorType} in {Where}",
                errors.Count, errors[0].GetType().Name, $"{errors[0].TargetSite?.DeclaringType?.Name}.{errors[0].TargetSite?.Name}");

        await SaveAuditsAsync(audits, cancellationToken);
        if (publications != null) await publications.QueueAsync(cancellationToken);
        var remaining = Math.Max(0, total - completed);
        var libraryPrimaryCount = await LibraryPrimaryCountAsync(work.OperationCorrelation, cancellationToken);
        await SaveRolloutActivityAsync(context, payload, completed, total, libraryPrimaryCount, cancellationToken);
        await context.ReportProgressAsync(new(
            "track.rematch",
            remaining == 0 && libraryPrimaryCount > 0
                ? $"Now plays from your library: {libraryPrimaryCount} songs"
                : remaining == 0
                ? "Finished replacing automatic match decisions."
                : $"Reprocessed {completed} of {total} automatic match decisions.",
            completed,
            total,
            ThroughputPerSecond: batch.Length /
                Math.Max(Stopwatch.GetElapsedTime(started).TotalSeconds, .001)), cancellationToken);

        if (transientFailures > 0)
            return DurableJobCompletion.Retry(
                "track_rematch_rows_failed",
                $"{transientFailures} track decisions could not be rematched and will be retried.",
                TimeSpan.FromMinutes(1));
        return remaining == 0
            ? DurableJobCompletion.Success()
            : DurableJobCompletion.Defer(
                "track_rematch_batch_pending",
                "The next bounded rematch batch is scheduled.",
                TimeSpan.FromSeconds(2));
    }

    private static TrackRematchAllJobPayload? ReadPayload(DurableJobExecutionContext context)
    {
        TrackRematchAllJobPayload? payload;
        try { payload = context.Claim.Payload.Deserialize<TrackRematchAllJobPayload>(); }
        catch (JsonException) { return null; }
        return payload == null ||
            payload.OperationId == Guid.Empty ||
            payload.SnapshotCutoff == default ||
            payload.SnapshotFingerprint is not { Length: 64 } ||
            payload.ApprovedCount < 1 ||
            payload.TargetAlgorithmVersion != TrackMatchDecisionEngine.AlgorithmVersion ? null : payload;
    }

    // On its last try a rollout settles songs whose services don't answer, instead of failing the whole run.
    private async Task<bool> IsLastTryAsync(DurableJobExecutionContext context, TrackRematchAllJobPayload payload,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var budget = await db.Jobs.AsNoTracking().Where(item => item.Id == context.Claim.JobId)
            .Select(item => new { item.FailureCount, item.MaxAttempts, item.DeferralCount, item.MaxDeferrals })
            .SingleOrDefaultAsync(cancellationToken);
        return !payload.Force && budget != null &&
            (budget.FailureCount + 1 >= budget.MaxAttempts || budget.DeferralCount >= budget.MaxDeferrals);
    }

    // Done: this song needs no other try. Audit is what the activity list records; a plain success records nothing here.
    private readonly record struct RowOutcome(bool Done, string? Audit, Exception? Error = null);

    private async Task<RowOutcome> RematchAsync(ProtocolExecutionContext execution, Guid snapshotId, string operation,
        bool force, bool lastTry, CancellationToken cancellationToken)
    {
        try
        {
            var result = await trackMatches.RematchSnapshotAsync(execution, snapshotId, operation,
                force ? TrackRematchAllService.ForcePolicyVersion
                    : lastTry ? TrackRematchAllService.RolloutFallbackPolicyVersion
                    : TrackRematchAllService.RolloutPolicyVersion, cancellationToken);
            if (result.Succeeded) return new(true, null);
            // A lasting conflict waits for a person, so retrying it every minute only fails the whole run.
            if (result.Failure is TrackMatchCommandFailure.Invalid or TrackMatchCommandFailure.NotFound or
                    TrackMatchCommandFailure.Forbidden || result.Lasting)
                return new(true, $"skipped_{result.Failure.ToString().ToLowerInvariant()}");
            return result.Failure switch
            {
                TrackMatchCommandFailure.ServicesUnavailable when lastTry => new(true, TrackRematchAllService.UnansweredOutcome),
                TrackMatchCommandFailure.ServicesUnavailable => new(false, "retry_services_unavailable"),
                TrackMatchCommandFailure.LocalLibraryUnavailable => new(false, "retry_local_library_unavailable"),
                _ => new(false, "retry_conflict")
            };
        }
        catch (ProtocolProviderUnavailableException) when (!cancellationToken.IsCancellationRequested)
        {
            return lastTry ? new(true, TrackRematchAllService.UnansweredOutcome) : new(false, "retry_services_unavailable");
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "retry_exception", error.GetBaseException());
        }
    }

    private async Task SaveRolloutActivityAsync(DurableJobExecutionContext context, TrackRematchAllJobPayload payload,
        int completed, int total, int libraryPrimaryCount, CancellationToken cancellationToken)
    {
        if (payload.Force || payload.Scope != TrackRematchScopes.Algorithm) return;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var subject = context.Claim.JobId.ToString("D");
        var activity = await db.AuditEvents.SingleOrDefaultAsync(item => item.SubjectType == "job" &&
            item.SubjectId == subject && item.ActorUserId == context.Claim.OwnerUserId &&
            item.Category == "matching-rollout" && item.Action == "checking-matches", cancellationToken);
        if (activity == null)
        {
            activity = new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = context.Claim.OwnerUserId,
                Category = "matching-rollout",
                Action = "checking-matches",
                SubjectType = "job",
                SubjectId = subject,
                CorrelationId = context.Claim.CorrelationId
            };
            db.AuditEvents.Add(activity);
        }
        activity.Outcome = completed >= total ? "succeeded" : "running";
        activity.DetailsJson = JsonSerializer.Serialize(new
        {
            message = $"{completed} of {total} · Now plays from your library: {libraryPrimaryCount} songs",
            completed,
            total,
            libraryPrimaryCount
        });
        activity.CreatedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<int> LibraryPrimaryCountAsync(string correlationId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var changes = await db.AuditEvents.AsNoTracking().Where(item => item.CorrelationId == correlationId &&
                item.Category == "track-rematch" && item.Action == "automatic.review" && item.Outcome == "rematched")
            .Select(item => item.DetailsJson).ToArrayAsync(cancellationToken);
        var rows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var json in changes)
        {
            using var details = JsonDocument.Parse(json);
            if (details.RootElement.TryGetProperty("libraryPrimary", out var promoted) && promoted.ValueKind == JsonValueKind.True &&
                details.RootElement.TryGetProperty("row", out var row) && row.GetString() is { } hash)
                rows.Add(hash);
        }
        return rows.Count;
    }

    private async Task<IReadOnlyDictionary<Guid, OwnerAccount>> LoadRuntimesAsync(
        IReadOnlyCollection<Guid> ownerUserIds,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await OwnerAccount.LoadAsync(db, ownerUserIds, cancellationToken);
    }

    private async Task<bool> ValidateInitiatorAsync(
        Guid initiatorUserId,
        Guid? scopeOwnerUserId,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Users.AsNoTracking().AnyAsync(user =>
            user.Id == initiatorUserId && user.Enabled &&
            (scopeOwnerUserId == initiatorUserId || user.IsAdmin), cancellationToken);
    }

    private ProtocolExecutionContext? CreateExecution(
        DurableJobExecutionContext context,
        OwnerAccount runtime,
        TrackRematchSnapshot snapshot,
        CancellationToken cancellationToken) =>
        runtime.Execution(snapshot.OwnerUserId, snapshot.Protocol, snapshot.BackendInstanceId, snapshot.BackendPrincipalId,
            context.Claim.CorrelationId, clock.UtcNow.AddMinutes(2), cancellationToken);

    private AuditEventRecord Audit(
        DurableJobExecutionContext context,
        TrackRematchWorkItem item,
        string outcome,
        int? decisionVersion) => new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = context.Claim.OwnerUserId,
            Category = "track-rematch",
            Action = "automatic.review",
            Outcome = outcome,
            CorrelationId = context.Claim.CorrelationId,
            DetailsJson = JsonSerializer.Serialize(new
            {
                row = item.RowHash,
                decisionVersion,
                version = TrackMatchDecisionEngine.AlgorithmVersion
            }),
            CreatedAt = clock.UtcNow
        };

    private async Task SaveAuditsAsync(
        IReadOnlyCollection<AuditEventRecord> audits,
        CancellationToken cancellationToken)
    {
        if (audits.Count == 0) return;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        db.AuditEvents.AddRange(audits);
        await db.SaveChangesAsync(cancellationToken);
    }
}

public sealed class TrackMatchAlgorithmRolloutService(
    TrackRematchAllService rematches,
    DurableStorageState storageState,
    ILogger<TrackMatchAlgorithmRolloutService> logger,
    PlaylistMatchPublication? publications = null,
    TimeProvider? timeProvider = null) : BackgroundService
{
    // Only an update leaves older matches behind, and a look reads every match there is: about 1 GB for 50,000 songs.
    // The later looks are for the few that come back, such as those of an account that was switched off.
    private static readonly TimeSpan WhileRollingOut = TimeSpan.FromMinutes(10), OnceCurrent = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var publishOnStartup = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (storageState.GetSnapshot().Readiness != DurableStorageReadiness.Ready)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                continue;
            }
            var wait = WhileRollingOut;
            try
            {
                var rollingOut = await rematches.IsRollingOutAsync(stoppingToken);
                var queued = await rematches.QueueAlgorithmUpgradesAsync(stoppingToken);
                if (!rollingOut && queued == 0) wait = OnceCurrent;
                if (publishOnStartup && publications != null) await publications.QueueAsync(stoppingToken);
                publishOnStartup = false;
                if (queued > 0)
                    logger.LogInformation(
                        "Queued {Count} matching algorithm rollout jobs for {AlgorithmVersion}",
                        queued,
                        TrackMatchDecisionEngine.AlgorithmVersion);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    "Matching algorithm rollout scan failed ({FailureKind})",
                    exception.GetType().Name);
            }
            await Task.Delay(wait, timeProvider ?? TimeProvider.System, stoppingToken);
        }
    }
}
