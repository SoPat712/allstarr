using allstarr.Core.ListeningHistory;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Favorites;

public sealed record FavoriteMutationRequest(
    ProtocolExecutionContext ExecutionContext,
    string ItemId,
    FavoriteOperation Operation,
    string SourceRevision);

public sealed record FavoriteEventReceipt(Guid EventId, Guid JobId, bool Created, FavoriteEventState State);

public sealed record FavoriteActionStatus(
    string ActionType,
    FavoriteActionState State,
    int AttemptCount,
    string? ErrorCode,
    string? SafeMessage);

public sealed record FavoriteEventStatus(
    Guid EventId,
    Guid JobId,
    FavoriteOperation Operation,
    FavoriteEventState State,
    string Protocol,
    string BackendInstanceId,
    string ItemId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    string? ErrorCode,
    string? SafeMessage,
    IReadOnlyList<FavoriteActionStatus> Actions);

public interface IFavoriteActionPipeline
{
    Task<FavoriteEventReceipt> RecordAsync(FavoriteMutationRequest request, CancellationToken cancellationToken = default);
    Task<FavoriteEventStatus?> GetStatusAsync(Guid userId, Guid eventId, CancellationToken cancellationToken = default);
}

public sealed partial class FavoriteActionPipeline(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    DurableJobQueue jobs,
    IPlatformClock clock,
    RecordingKeptFiles? keptFiles = null,
    IProtocolProviderGateway? metadata = null,
    allstarr.Core.ClientEvents.IClientEventChanges? events = null) : IFavoriteActionPipeline
{
    public const string JobType = "favorite.process";
    public const string VirtualLikedAction = "virtual-liked";
    public async Task<FavoriteEventReceipt> RecordAsync(
        FavoriteMutationRequest request,
        CancellationToken cancellationToken = default) =>
        (await RecordCoreAsync(request, false, cancellationToken)).Receipt!;

    internal async Task<bool> ImportSpotifyLikeAsync(ProtocolExecutionContext execution, string itemId,
        string sourceRevision, CancellationToken cancellationToken = default) =>
        (await RecordCoreAsync(new(execution, itemId, FavoriteOperation.Favorite, sourceRevision), true, cancellationToken)).Imported;

    public async Task<IReadOnlyList<bool>> ImportMigrationLikesAsync(ProtocolExecutionContext execution,
        IReadOnlyList<(string ItemId, string SourceRevision)> items, DateTimeOffset startedAt, CancellationToken cancellationToken = default)
    {
        if (items.Count > 100) throw new ArgumentException("Import at most 100 hearts at a time.");
        var imported = new List<bool>(items.Count);
        foreach (var item in items)
            imported.Add((await RecordCoreAsync(new(execution, item.ItemId, FavoriteOperation.Favorite, item.SourceRevision), true, cancellationToken, startedAt)).Imported);
        return imported;
    }

    private async Task<(FavoriteEventReceipt? Receipt, bool Imported)> RecordCoreAsync(
        FavoriteMutationRequest request, bool spotifyImport, CancellationToken cancellationToken, DateTimeOffset? importedAfter = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var execution = request.ExecutionContext;
        var actor = execution.RequireActor();
        var userId = actor.EffectiveUserId ?? throw new UnauthorizedAccessException("A canonical user is required.");
        var itemId = Required(request.ItemId, nameof(request.ItemId), 500);
        var sourceRevision = Required(request.SourceRevision, nameof(request.SourceRevision), 300);
        var display = await CaptureDisplayAsync(request, itemId, userId, cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            try { return await RecordOnceAsync(request, itemId, sourceRevision, display, spotifyImport, cancellationToken, importedAfter); }
            catch (Exception error) when (FavoriteLinkService.Retryable(error) && attempt < 3) { }
        }
    }

    private async Task<(FavoriteEventReceipt? Receipt, bool Imported)> RecordOnceAsync(FavoriteMutationRequest request, string itemId,
        string sourceRevision, string? display, bool spotifyImport, CancellationToken cancellationToken, DateTimeOffset? importedAfter)
    {
        var execution = request.ExecutionContext;
        var userId = execution.RequireActor().EffectiveUserId!.Value;
        var protocol = execution.Protocol.ToString().ToLowerInvariant();
        var backend = execution.BackendInstanceId;
        var now = clock.UtcNow;

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var user = await context.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId && item.Enabled &&
                item.BackendType == protocol && item.BackendInstanceId == backend &&
                item.BackendPrincipalId == execution.VerifiedBackendPrincipalId, cancellationToken)
            ?? throw new UnauthorizedAccessException("The favorite principal is no longer authorized.");
        var synthetic = await SyntheticActivityPolicy.IsExcludedAsync(context, new IntelligenceScope(userId, protocol, backend), itemId, cancellationToken);
        if (await context.Users.Where(item => item.Id == userId && item.Enabled && item.BackendType == protocol &&
                item.BackendInstanceId == backend && item.BackendPrincipalId == execution.VerifiedBackendPrincipalId && item.IsSynthetic == user.IsSynthetic)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), cancellationToken) != 1)
            throw new DbUpdateConcurrencyException("The favorite principal changed.");
        var key = FavoriteLinkScope.Key(itemId);
        var real = key != null && !synthetic;
        var member = real ? await FavoriteLinkScope.MemberAsync(context, user, cancellationToken) : null;
        if (spotifyImport && await ImportedBeforeAsync(context, execution, member, itemId, sourceRevision, importedAfter, cancellationToken) is { } known)
            return known;
        LinkedProviderFavoriteStateRecord? shared = null;
        var changed = false;
        if (member != null)
            (shared, changed) = await UpdateSharedStateAsync(context, member.LinkId, key!, request.Operation == FavoriteOperation.Favorite, now, cancellationToken);
        var scopedRevision = member != null ? $"{sourceRevision}:link:{member.LinkId:N}:{shared!.LifecycleVersion}" :
            key != null ? $"{sourceRevision}:{(synthetic ? "synthetic" : "private")}:{FavoriteLinkScope.Fingerprint(user)}" : sourceRevision;
        var eventKey = HashKey(userId, protocol, backend, itemId, request.Operation, scopedRevision);
        var currentState = await context.Set<FavoriteStateRecord>().SingleOrDefaultAsync(item =>
            item.OwnerUserId == userId && item.Protocol == protocol && item.BackendInstanceId == backend &&
            item.ItemId == itemId, cancellationToken);
        var acceptedEvents = context.Set<FavoriteEventRecord>().AsNoTracking().Where(item =>
            item.OwnerUserId == userId && item.Protocol == protocol && item.BackendInstanceId == backend &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId && item.ItemId == itemId);
        if (currentState != null) acceptedEvents = acceptedEvents.Where(item => item.Id == currentState.LastEventId);
        var latest = await acceptedEvents.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var sameScope = latest != null && latest.IsRealProviderIntent == real && (member == null ? latest.SharedLinkId == null :
            latest.SharedLinkId == member.LinkId && latest.SharedLifecycleVersion == shared!.LifecycleVersion);
        if (latest != null && latest.Operation == request.Operation &&
            latest.SourceRevision.Equals(sourceRevision, StringComparison.Ordinal) && sameScope)
            return await AlreadyRecordedAsync(latest);
        // A changed intent or provider scope starts a new own-profile lifecycle even
        // when the backend revision is unchanged. The current pointer also fences
        // a replacement principal without reading its private metadata.
        if (latest != null && latest.Operation != request.Operation ||
            key != null && currentState != null && (latest == null || !sameScope))
        {
            eventKey = HashKey(userId, protocol, backend, itemId, request.Operation,
                $"{scopedRevision}:after:{currentState?.LastEventId ?? latest!.Id:N}");
        }
        var existing = await context.Set<FavoriteEventRecord>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.EventKey == eventKey, cancellationToken);
        if (existing != null) return await AlreadyRecordedAsync(existing);

        var eventId = Guid.CreateVersion7();
        IReadOnlyList<FavoriteStateRecord> linkedTargets = [];
        if (member != null && (changed || request.Operation == FavoriteOperation.Unfavorite))
        {
            linkedTargets = await FavoriteLinkScope.TargetStatesAsync(context, member.LinkId, key!, cancellationToken);
            await CancelLinkedWorkAsync(context, member.LinkId, linkedTargets, now, cancellationToken);
        }
        await CancelSupersededWorkAsync(context, userId, protocol, backend, itemId, now, cancellationToken, synthetic);
        var heartAction = await HeartActionAsync(context, userId, cancellationToken);
        IReadOnlyList<string> actionTypes = synthetic || spotifyImport ? [VirtualLikedAction] :
            BuildActions(request.Operation, itemId, heartAction);
        var job = await jobs.EnqueueInExistingTransactionAsync(
            context,
            new DurableJobEnqueueRequest<FavoriteJobPayload>(
                JobType,
                eventKey,
                new FavoriteJobPayload(eventId),
                userId,
                CorrelationId: execution.CorrelationId),
            cancellationToken);
        var record = new FavoriteEventRecord
        {
            Id = eventId,
            OwnerUserId = userId,
            Protocol = protocol,
            BackendInstanceId = backend,
            BackendPrincipalId = execution.VerifiedBackendPrincipalId,
            ItemId = itemId,
            Operation = request.Operation,
            IsRealProviderIntent = real,
            SharedLinkId = member?.LinkId,
            SharedLifecycleVersion = shared?.LifecycleVersion,
            SourceRevision = sourceRevision,
            EventKey = eventKey,
            CorrelationId = execution.CorrelationId,
            PolicySnapshotJson = JsonSerializer.Serialize(new
            {
                actions = actionTypes,
                policySource = spotifyImport ? "spotify-likes-import" : heartAction == "keep" ? "download-only" : "heart-preference"
            }),
            JobId = job.JobId,
            State = FavoriteEventState.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        context.Set<FavoriteEventRecord>().Add(record);
        if (shared != null && (changed || context.Entry(shared).State == EntityState.Added)) shared.LastIntentEventId = eventId;
        if (currentState == null)
        {
            currentState = new FavoriteStateRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = userId,
                Protocol = protocol,
                BackendInstanceId = backend,
                ItemId = itemId
            };
            context.Add(currentState);
        }
        currentState.IsFavorite = request.Operation == FavoriteOperation.Favorite;
        if (display != null || key != null && latest == null) currentState.DisplayMetadataJson = display;
        currentState.LastEventId = eventId;
        currentState.UpdatedAt = now;
        currentState.Revision++;
        AddActions(context, record, actionTypes);
        try
        {
            if (keptFiles != null && !synthetic && !spotifyImport &&
                (request.Operation == FavoriteOperation.Unfavorite || heartAction == "keep"))
            {
                if (member != null && request.Operation == FavoriteOperation.Unfavorite)
                    await keptFiles.StageLinkedFavoriteReleaseAsync(context, linkedTargets, record, cancellationToken);
                else await keptFiles.StageFavoriteInterestAsync(context, currentState, record, cancellationToken);
            }
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (events != null)
            {
                await events.KeepAsync(userId, itemId);
                foreach (var linked in linkedTargets) await events.KeepAsync(linked.OwnerUserId, linked.ItemId);
            }
            return (new(eventId, job.JobId, true, FavoriteEventState.Pending), spotifyImport);
        }
        catch { await transaction.RollbackAsync(cancellationToken); throw; }

        async Task<(FavoriteEventReceipt? Receipt, bool Imported)> AlreadyRecordedAsync(FavoriteEventRecord known)
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (new(known.Id, known.JobId, false, known.State), false);
        }
    }

    // The heart that linked listeners share for one song; a change to it starts a new lifecycle.
    private static async Task<(LinkedProviderFavoriteStateRecord Shared, bool Changed)> UpdateSharedStateAsync(AllstarrDbContext context,
        Guid linkId, FavoriteResourceKey key, bool favorite, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var shared = await FavoriteLinkScope.StateQuery(context, linkId, key).SingleOrDefaultAsync(cancellationToken);
        if (shared == null)
        {
            shared = FavoriteLinkScope.NewState(linkId, key, favorite, now);
            context.Add(shared);
            return (shared, false);
        }
        if (shared.IsFavorite == favorite) return (shared, false);
        shared.IsFavorite = favorite;
        shared.LifecycleVersion++;
        shared.Revision++;
        shared.EffectiveAt = now;
        return (shared, true);
    }

    // What a heart does for this listener: their own choice, or else the household's.
    private static async Task<string> HeartActionAsync(AllstarrDbContext context, Guid userId, CancellationToken cancellationToken)
    {
        var saved = await context.RuntimeSettings.AsNoTracking().Where(item =>
            item.Key == ListeningPreferenceKeys.HeartAction && (item.OwnerUserId == userId || item.OwnerUserId == null))
            .OrderByDescending(item => item.OwnerUserId != null).Select(item => item.ValueJson).FirstOrDefaultAsync(cancellationToken);
        return saved == null ? "keep" : JsonSerializer.Deserialize<string>(saved)!;
    }

    private static void AddActions(AllstarrDbContext context, FavoriteEventRecord heart, IEnumerable<string> actionTypes) =>
        context.Set<FavoriteActionRecord>().AddRange(actionTypes.Select(actionType => new FavoriteActionRecord
        {
            Id = Guid.CreateVersion7(),
            EventId = heart.Id,
            OwnerUserId = heart.OwnerUserId,
            ActionType = actionType,
            IdempotencyKey = $"{heart.EventKey}:{actionType}",
            Reversible = actionType == VirtualLikedAction,
            State = FavoriteActionState.Pending,
            CreatedAt = heart.CreatedAt,
            UpdatedAt = heart.CreatedAt
        }));

    // The answer when an imported like changes nothing: it was imported before, taken back since, or is already a heart.
    private static async Task<(FavoriteEventReceipt? Receipt, bool Imported)?> ImportedBeforeAsync(
        AllstarrDbContext context, ProtocolExecutionContext execution, ProviderFavoriteLinkMemberRecord? member,
        string itemId, string sourceRevision, DateTimeOffset? importedAfter, CancellationToken cancellationToken)
    {
        var userId = execution.RequireActor().EffectiveUserId!.Value;
        var protocol = execution.Protocol.ToString().ToLowerInvariant();
        var backend = execution.BackendInstanceId;
        if (importedAfter.HasValue && await context.FavoriteEvents.AnyAsync(item => item.OwnerUserId == userId &&
            item.Protocol == protocol && item.BackendInstanceId == backend && item.ItemId == itemId &&
            item.Operation == FavoriteOperation.Unfavorite && item.CreatedAt >= importedAfter.Value, cancellationToken))
            return (null, false);
        var prior = await context.FavoriteEvents.AsNoTracking().FirstOrDefaultAsync(item =>
            item.OwnerUserId == userId && item.Protocol == protocol && item.BackendInstanceId == backend &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId && item.SourceRevision == sourceRevision,
            cancellationToken);
        if (prior != null)
            return (new(prior.Id, prior.JobId, false, prior.State), prior.CorrelationId == execution.CorrelationId);

        var own = await (from state in context.FavoriteStates
                         join accepted in context.FavoriteEvents on state.LastEventId equals accepted.Id
                         where state.OwnerUserId == userId && state.Protocol == protocol &&
                             state.BackendInstanceId == backend && state.ItemId == itemId && state.IsFavorite &&
                             accepted.BackendPrincipalId == execution.VerifiedBackendPrincipalId
                         select state.Id).AnyAsync(cancellationToken);
        if (member == null && own) return (null, false);
        if (member != null)
        {
            var key = FavoriteLinkScope.Key(itemId)!;
            var linked = await FavoriteLinkScope.StateQuery(context, member.LinkId, key).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (linked?.IsFavorite == true || linked == null &&
                (await FavoriteLinkScope.BaselineAsync(context, member.LinkId, cancellationToken)).Any(item => FavoriteLinkScope.Key(item.ItemId) == key))
                return (null, false);
        }
        return null;
    }

    public async Task<FavoriteEventStatus?> GetStatusAsync(
        Guid userId,
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var item = await context.Set<FavoriteEventRecord>().AsNoTracking().SingleOrDefaultAsync(
            candidate => candidate.Id == eventId && candidate.OwnerUserId == userId,
            cancellationToken);
        if (item == null) return null;
        var actions = await context.Set<FavoriteActionRecord>().AsNoTracking()
            .Where(action => action.EventId == eventId)
            .OrderBy(action => action.CreatedAt)
            .Select(action => new FavoriteActionStatus(action.ActionType, action.State, action.AttemptCount,
                action.LastErrorCode, action.LastErrorMessage))
            .ToListAsync(cancellationToken);
        return new FavoriteEventStatus(item.Id, item.JobId, item.Operation, item.State, item.Protocol,
            item.BackendInstanceId, item.ItemId, item.CreatedAt, item.CompletedAt,
            item.LastErrorCode, item.LastErrorMessage, actions);
    }

    private static IReadOnlyList<string> BuildActions(FavoriteOperation operation, string itemId, string heartAction) =>
        operation != FavoriteOperation.Favorite ? [VirtualLikedAction] : heartAction switch
        {
            "addToLibrary" => [VirtualLikedAction, "add-to-library"],
            "keep" when FavoriteDownloadActionExecutor.ParseExternalTrack(itemId) != null => [VirtualLikedAction, "download"],
            _ => [VirtualLikedAction]
        };

    private async Task CancelSupersededWorkAsync(AllstarrDbContext context, Guid userId,
        string protocol, string backend, string itemId, DateTimeOffset now, CancellationToken cancellationToken, bool syntheticOnly = false)
    {
        var priorEvents = await context.Set<FavoriteEventRecord>()
            .Where(item => item.OwnerUserId == userId && item.Protocol == protocol &&
                           item.BackendInstanceId == backend && item.ItemId == itemId &&
                           (item.State == FavoriteEventState.Pending || item.State == FavoriteEventState.Running ||
                            item.State == FavoriteEventState.Failed))
            .ToListAsync(cancellationToken);
        if (syntheticOnly) priorEvents = priorEvents.Where(item => !item.IsRealProviderIntent && item.SharedLinkId == null).ToList();
        await CancelEventsAsync(context, priorEvents, now, cancellationToken);
    }

    private static async Task CancelLinkedWorkAsync(AllstarrDbContext context, Guid linkId,
        IReadOnlyList<FavoriteStateRecord> targets, DateTimeOffset now, CancellationToken token)
    {
        var members = await context.Set<ProviderFavoriteLinkMemberRecord>().AsNoTracking().Where(item => item.LinkId == linkId).ToArrayAsync(token);
        var events = new List<FavoriteEventRecord>();
        foreach (var target in targets)
        {
            var member = members.Single(item => item.UserId == target.OwnerUserId);
            var pending = await context.FavoriteEvents.Where(item => item.OwnerUserId == member.UserId && item.Protocol == member.Protocol &&
                item.BackendInstanceId == member.BackendInstanceId && item.BackendPrincipalId == member.BackendPrincipalId && item.ItemId == target.ItemId &&
                item.IsRealProviderIntent && (item.State == FavoriteEventState.Pending || item.State == FavoriteEventState.Running || item.State == FavoriteEventState.Failed)).ToArrayAsync(token);
            events.AddRange(pending.Where(item => item.SharedLinkId == linkId || item.SharedLinkId == null && FavoriteLinkScope.WithinBound(item, member)));
        }
        await CancelEventsAsync(context, events, now, token);
    }

    private static async Task CancelEventsAsync(AllstarrDbContext context, IReadOnlyList<FavoriteEventRecord> priorEvents,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (priorEvents.Count == 0) return;
        var eventIds = priorEvents.Select(item => item.Id).ToArray();
        var jobIds = priorEvents.Select(item => item.JobId).ToArray();
        var pendingJobs = await context.Jobs.Where(item => jobIds.Contains(item.Id) &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled ||
             item.State == DurableJobState.Running)).ToListAsync(cancellationToken);
        foreach (var job in pendingJobs)
        {
            job.CancellationRequestedAt ??= now;
            if (job.State != DurableJobState.Running)
            {
                job.State = DurableJobState.Cancelled;
                job.CompletedAt = now;
            }
            job.UpdatedAt = now;
            job.Revision++;
        }
        var cancelledJobIds = pendingJobs.Select(item => item.Id).ToHashSet();
        foreach (var prior in priorEvents.Where(item => cancelledJobIds.Contains(item.JobId)))
        {
            prior.State = FavoriteEventState.Cancelled;
            prior.CompletedAt = now;
            prior.UpdatedAt = now;
            prior.Revision++;
        }
        var actions = await context.Set<FavoriteActionRecord>()
            .Where(item => eventIds.Contains(item.EventId) && item.State != FavoriteActionState.Succeeded &&
                           item.State != FavoriteActionState.Cancelled).ToListAsync(cancellationToken);
        foreach (var action in actions.Where(item => priorEvents.Any(e => e.Id == item.EventId && cancelledJobIds.Contains(e.JobId))))
        {
            action.State = FavoriteActionState.Cancelled;
            action.CompletedAt = now;
            action.UpdatedAt = now;
            action.Revision++;
        }
    }

    private static string HashKey(Guid user, string protocol, string backend, string item,
        FavoriteOperation operation, string revision)
    {
        var value = string.Join('\n', user.ToString("N"), protocol, backend, item,
            operation.ToString(), revision);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static string Required(string? value, string name, int maxLength)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Contains('\r') || value.Contains('\n'))
            throw new ArgumentException($"{name} is required and must be at most {maxLength} characters.", name);
        return value;
    }

}

public sealed record FavoriteJobPayload(Guid EventId);

public sealed record FavoriteActionExecutionResult(bool Succeeded, bool Retryable = false,
    string? ErrorCode = null, string? SafeMessage = null)
{
    public static FavoriteActionExecutionResult Success() => new(true);
    public static FavoriteActionExecutionResult Retry(string code, string message) => new(false, true, code, message);
    public static FavoriteActionExecutionResult Failure(string code, string message) => new(false, false, code, message);
    public static FavoriteActionExecutionResult Waiting(string code, string message, DateTimeOffset until, bool planned) =>
        new(false, true, code, message) { WaitUntil = until, PlannedWait = planned };

    /// <summary>When the action has not started yet and runs again by itself, such as a download waiting its turn.</summary>
    public DateTimeOffset? WaitUntil { get; init; }
    public bool PlannedWait { get; init; }
}

public interface IFavoriteActionExecutor
{
    string ActionType { get; }
    Task<FavoriteActionExecutionResult> ExecuteAsync(FavoriteEventRecord favoriteEvent,
        FavoriteActionRecord action, int executionAttempt, CancellationToken cancellationToken);
}
