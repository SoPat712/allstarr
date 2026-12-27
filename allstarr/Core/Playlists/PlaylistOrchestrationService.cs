using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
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

public interface IProviderPlaylistSourceGateway
{
    Task<CollectedPlaylistSourceSnapshot> CollectArtworkSummaryAsync(ProtocolExecutionContext context,
        PlaylistLinkRecord link, CancellationToken cancellationToken) => CollectAsync(context, link, cancellationToken);
    Task<CollectedPlaylistSourceSnapshot> CollectAsync(
        ProtocolExecutionContext context,
        PlaylistLinkRecord link,
        CancellationToken cancellationToken);

    Task<ProviderOutcome<ProviderPlaylistArtwork>> ResolveArtworkAsync(
        ProtocolExecutionContext context,
        PlaylistLinkRecord link,
        ProviderPlaylistArtworkRequest request,
        CancellationToken cancellationToken) => Task.FromResult(
            ProviderOutcome<ProviderPlaylistArtwork>.Failure(
                new ProviderError(ProviderErrorKind.CapabilityUnavailable)));
}

public sealed class ProviderPlaylistSourceGateway(
    IProviderRegistry registry,
    ProviderPlaylistSnapshotCollector collector,
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IPlatformClock clock,
    ITrackIdentityService? identities = null) : IProviderPlaylistSourceGateway
{
    public async Task<CollectedPlaylistSourceSnapshot> CollectArtworkSummaryAsync(ProtocolExecutionContext context,
        PlaylistLinkRecord link, CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        RequireLinkExecutionContext(context, actor, link);
        var sourceContext = await SourceContextAsync(context, actor, link, "playlist-artwork-summary", cancellationToken)
            ?? throw new PlaylistSourceUnavailableException("source_unavailable");
        var capability = registry.GetRequiredCapability<IProviderPlaylistCapability>(link.SourceProviderId, ProviderCapabilityKind.Playlist);
        var resource = new ProviderExternalResourceId(link.SourceProviderId, ProviderResourceKind.Playlist, link.SourcePlaylistId);
        var outcome = await capability.GetPlaylistTracksAsync(sourceContext, new(resource, new ProviderPageRequest(1)));
        if (!outcome.IsSuccess) throw new PlaylistSourceUnavailableException("source_unavailable", outcome.Error, link.SourceProviderId);
        var summary = outcome.RequireValue().Playlist;
        if (summary.Id != resource) throw new UnauthorizedAccessException("The artwork summary is outside the playlist scope.");
        return new(link.SourceProviderId, link.ProviderAccountId, ProviderPlaylistSnapshotCollector.HashResource(resource),
            summary.SourceRevision, summary.SourceETag, summary.Name, summary.Description,
            ProviderPlaylistSnapshotCollector.StableArtworkReference(summary.Artwork), [])
        { SourceOwnerId = summary.Owner.ProviderUserId };
    }

    public async Task<CollectedPlaylistSourceSnapshot> CollectAsync(
        ProtocolExecutionContext context,
        PlaylistLinkRecord link,
        CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        RequireLinkExecutionContext(context, actor, link);
        var providerContext = await SourceContextAsync(context, actor, link, "playlist-snapshot", cancellationToken);
        if (providerContext == null)
        {
            if (link.SourceProviderId == "lastfm")
                throw new PlaylistSourceUnavailableException("source_unavailable", ProviderError.LastFmNotConnected(), link.SourceProviderId);
            throw new UnauthorizedAccessException("The selected playlist account is unavailable.");
        }
        var capability = registry.GetRequiredCapability<IProviderPlaylistCapability>(link.SourceProviderId, ProviderCapabilityKind.Playlist);
        var result = await collector.CollectAsync(
            capability, providerContext,
            new ProviderPlaylistSnapshotRequest(new ProviderExternalResourceId(
                link.SourceProviderId, ProviderResourceKind.Playlist, link.SourcePlaylistId)));
        if (!result.IsSuccess || result.Snapshot == null)
            throw new PlaylistSourceUnavailableException("source_unavailable", result.Error, link.SourceProviderId);
        var collected = result.Snapshot with
        {
            SourceKind = await SourceKindAsync(capability, providerContext, link, result.Snapshot.SourceOwnerId)
        };
        if (identities == null) return collected;
        // Remembering each song is bookkeeping with its own time, not the source read's: a playlist of a thousand songs
        // can take longer than the read allows. Songs it doesn't reach stay unresolved for this run, as a playlist
        // file's songs are, and the next sync picks up where this one stopped, since remembered songs are kept.
        var identityDeadline = clock.UtcNow.Add(IdentityBudget);
        var identityContext = new ProviderExecutionContext(
            actor, providerContext.ProviderId, link.ProviderAccountId.HasValue ? providerContext.Account : null,
            providerContext.Policy, link.ProviderAccountId.HasValue ? providerContext.OperationId : "playlist-source-identity",
            providerContext.CorrelationId, identityDeadline, cancellationToken);
        // A playlist's songs are mostly the ones of the last sync, so those are read and linked together. One at a time
        // they took a write lock and a look through the library each, minutes for a thousand songs that hadn't changed.
        var remembered = new Dictionary<ProviderExternalResourceId, Guid?>();
        if (link.SourceProviderId != PlaylistFiles.ProviderId)
        {
            var songs = collected.Entries.Where(entry => entry.TrackId != null).Select(entry => (entry.TrackId!, entry.Isrc)).ToArray();
            var known = await identities.GetRememberedSourcesAsync(identityContext, songs, cancellationToken);
            if (known is { Count: > 0 } && (await identities.LinkLibraryRecordingsAsync(actor, providerContext.CorrelationId,
                    known.Values.ToArray(), cancellationToken)) is { Linked: > 0 })
                known = await identities.GetRememberedSourcesAsync(identityContext, songs, cancellationToken);
            foreach (var (track, recording) in known ?? new Dictionary<ProviderExternalResourceId, Guid>()) remembered[track] = recording;
        }
        var entries = new List<CollectedPlaylistSourceEntry>(collected.Entries.Count);
        foreach (var entry in collected.Entries)
        {
            // A playlist file's songs are words only; they have no song of their own to remember.
            if (entry.TrackId is not { } track || link.SourceProviderId == PlaylistFiles.ProviderId)
            {
                entries.Add(entry);
                continue;
            }
            if (!remembered.TryGetValue(track, out var recordingId))
            {
                if (identityDeadline - clock.UtcNow < IdentityReserve)
                {
                    entries.Add(entry);
                    continue;
                }
                try
                {
                    recordingId = await identities.RememberSourceAsync(identityContext, track,
                        $"ext-{track.ProviderId}-song-{track.Value}",
                        link.ProviderAccountId.HasValue ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog,
                        entry.Isrc, cancellationToken);
                }
                catch (RecordingMergeConflictException)
                {
                    // Ambiguous identity leaves this entry unresolved, not the entire snapshot.
                    recordingId = null;
                }
                catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
                {
                    entries.Add(entry);
                    continue;
                }
                remembered.Add(track, recordingId);
            }
            entries.Add(entry with { CanonicalRecordingId = recordingId });
        }
        return collected with { Entries = entries };
    }

    internal static readonly TimeSpan IdentityBudget = TimeSpan.FromMinutes(4);
    internal static readonly TimeSpan IdentityReserve = TimeSpan.FromSeconds(15);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Account, long Revision), string> SourceUsers = new();

    // Who owns the playlist compared with whose account reads it. The account's user is looked up once per account version;
    // not knowing it never stops a sync, the playlist just stays unclassified until a later one.
    private static async Task<string?> SourceKindAsync(IProviderPlaylistCapability capability, ProviderExecutionContext context,
        PlaylistLinkRecord link, string? ownerId)
    {
        var kind = PlaylistSourceKinds.Classify(link.SourceProviderId, link.SourcePlaylistId, ownerId, null);
        if (kind != null || context.Account is not { } account || string.IsNullOrWhiteSpace(ownerId)) return kind;
        if (!SourceUsers.TryGetValue((account.AccountId, account.Revision), out var user))
        {
            ProviderOutcome<string>? outcome;
            try { outcome = await capability.GetSourceUserAsync(context); }
            catch (Exception exception) when (exception is not OperationCanceledException) { return null; }
            if (outcome is not { IsSuccess: true }) return null;
            user = outcome.RequireValue();
            SourceUsers[(account.AccountId, account.Revision)] = user;
        }
        return PlaylistSourceKinds.Classify(link.SourceProviderId, link.SourcePlaylistId, ownerId, user);
    }

    public async Task<ProviderOutcome<ProviderPlaylistArtwork>> ResolveArtworkAsync(
        ProtocolExecutionContext context, PlaylistLinkRecord link,
        ProviderPlaylistArtworkRequest request, CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        RequireLinkExecutionContext(context, actor, link);
        ProviderExecutionContext? providerContext;
        try { providerContext = await SourceContextAsync(context, actor, link, "playlist-artwork", cancellationToken); }
        catch (UnauthorizedAccessException) { return ProviderOutcome<ProviderPlaylistArtwork>.Failure(new(ProviderErrorKind.Forbidden)); }
        if (providerContext == null) return ProviderOutcome<ProviderPlaylistArtwork>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration));
        var capability = registry.GetRequiredCapability<IProviderPlaylistCapability>(link.SourceProviderId, ProviderCapabilityKind.Playlist);
        return await capability.ResolveArtworkAsync(providerContext, request);
    }

    private async Task<ProviderExecutionContext?> SourceContextAsync(ProtocolExecutionContext context,
        ProviderActorContext actor, PlaylistLinkRecord link, string operation, CancellationToken cancellationToken)
    {
        ProviderAccountContext? accountContext = null;
        if (link.ProviderAccountId.HasValue)
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == link.ProviderAccountId && item.ProviderId == link.SourceProviderId && item.Enabled,
                cancellationToken);
            if (account == null) return null;
            if (account.Scope == ProviderAccountScope.Personal &&
                (account.OwnerUserId != link.OwnerUserId || account.OwnerUserId != actor.EffectiveUserId))
                throw new UnauthorizedAccessException("The playlist account is outside the link scope.");
            accountContext = new(account.Id, account.ProviderId, account.Scope, account.Revision, account.Enabled,
                account.OwnerUserId, operation, account.SecretReferenceId);
        }
        else
        {
            PersistenceGuard.RequirePublicPlaylistSource(registry, link.SourceProviderId);
            actor = new ProviderActorContext(ProviderActorKind.PublicRead, null);
        }
        return new(actor, link.SourceProviderId, accountContext,
            new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, false, accountContext?.Scope == ProviderAccountScope.Shared, false, [link.SourceProviderId]),
            operation, context.CorrelationId, clock.UtcNow.AddMinutes(5), cancellationToken);
    }

    private static void RequireLinkExecutionContext(
        ProtocolExecutionContext context,
        ProviderActorContext actor,
        PlaylistLinkRecord link)
    {
        var expectedProtocol = link.TargetProtocol.Equals("jellyfin", StringComparison.OrdinalIgnoreCase)
            ? ProtocolKind.Jellyfin
            : ProtocolKind.Subsonic;
        if (actor.EffectiveUserId != link.OwnerUserId ||
            context.BackendInstanceId != link.TargetBackendInstanceId ||
            context.Protocol != expectedProtocol)
            throw new UnauthorizedAccessException("Playlist execution requires the playlist owner's context.");
    }
}

public sealed class PlaylistSourceUnavailableException(string code, ProviderError? error = null, string? providerId = null)
    : Exception(error?.SafeMessage ?? "The playlist source is unavailable.")
{
    public string Code { get; } = error?.Code ?? code;
    public ProviderError? Error { get; } = error;
    public string? ProviderId { get; } = providerId;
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
        RequireLinkExecutionContext(execution, actor, link);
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
        if (link.ProviderAccountId.HasValue)
        {
            var account = await initial.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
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
        var sourceSnapshotId = frozenSnapshotId ?? request.SourceSnapshotId;
        var snapshot = sourceSnapshotId.HasValue
            ? await LoadSnapshotAsync(initial, link, sourceSnapshotId.Value, cancellationToken)
            : await CollectWithRetentionLogAsync(execution, link, request.JobId, cancellationToken);
        var (source, decisions, decisionIds) = await MatchAndLoadAsync(
            execution, link, snapshot, request.Progress, cancellationToken);
        await PublishGenerationAsync(link, snapshot, decisionIds, cancellationToken);
        await LogReconciliationAsync(link, cancellationToken);
        var mode = link.Mode == PlaylistLinkMode.Virtual
            ? PlaylistPlanMode.Virtual
            : link.ImportMode != PlaylistImportMode.OneTime && link.MaterializationMode == PlaylistMaterializationMode.Recreate
                ? PlaylistPlanMode.Recreate
                : PlaylistPlanMode.Reconcile;
        var ownedEntries = await initial.PlaylistTargetMemberships.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id && (item.Active || item.RemovalConfirmedAt == null))
            .Select(item => new PlaylistOwnedEntry(item.TargetEntryId, item.LibraryTrackId)).ToListAsync(cancellationToken);
        var owned = ownedEntries.Select(item => item.TargetEntryId).ToList();
        var rules = new PlaylistPlanningRules(
            link.RuleVersion, request.Generation, link.PreserveManualEntries, link.MirrorStaleEntries,
            owned, PlaylistDestinationChange.TakesName(link), PlaylistDestinationChange.TakesDescription(link), link.SyncArtwork);
        var planningTarget = new PlaylistPlanningTarget(
            link.TargetProtocol, link.TargetBackendInstanceId, link.TargetPlaylistId);
        var latestPublishedSnapshotId = await initial.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.OwnerUserId == link.OwnerUserId &&
                           item.PlaylistLinkId == link.Id &&
                           item.PublishedAt.HasValue)
            .OrderByDescending(item => item.SnapshotVersion)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var plan = _planner.Plan(
            mode,
            source,
            decisions,
            planningTarget,
            rules,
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
            await using var writeLock = await _locks.AcquireAsync($"playlist-apps:{link.Id:N}", cancellationToken);
            await using var currentDb = await _factory.CreateDbContextAsync(cancellationToken);
            var currentLink = await currentDb.PlaylistLinks.AsNoTracking().SingleAsync(item => item.Id == link.Id, cancellationToken);
            if (!currentLink.Enabled || currentLink.Revision != link.Revision)
                return await RecordFailureAsync(runId, link, plan, PlaylistSyncState.Cancelled,
                    "playlist_changed", null, backendWriteAttempted: false, cancellationToken);
            var target = _targets.Resolve(link.TargetProtocol);
            ProviderPlaylistArtwork? resolvedArtwork = null;
            string? artworkIssue = null;
            // Saved songs have no cover at the service; their playlist gets Allstarr's own, where the media server takes one.
            var savedSongs = SavedSongsCover.Applies(link);
            if (link.SyncArtwork && snapshot.ArtworkReferenceKey != null && !reusingOneTimeImport && !savedSongs)
            {
                if (!target.Capabilities.CanWriteArtwork)
                {
                    artworkIssue = "artwork_target_unsupported";
                }
                else
                {
                    var artwork = await _source.ResolveArtworkAsync(execution, link,
                        new ProviderPlaylistArtworkRequest(new ProviderArtworkReference(
                            new ProviderExternalResourceId(link.SourceProviderId, ProviderResourceKind.Playlist,
                                link.SourcePlaylistId), revision: snapshot.ProviderRevision)), cancellationToken);
                    if (artwork.IsSuccess) resolvedArtwork = artwork.RequireValue();
                    else artworkIssue = $"artwork_{artwork.Error!.Kind.ToString().ToLowerInvariant()}";
                }
            }
            var targetContext = new BackendPlaylistTargetContext(
                link.TargetBackendInstanceId,
                execution.VerifiedBackendPrincipalId,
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
            var savedSongsCover = savedSongs && link.SyncArtwork && !reusingOneTimeImport && target.Capabilities.CanWriteArtwork &&
                await NeedsSavedSongsCoverAsync(link, before, plan.Mode == PlaylistPlanMode.Recreate, cancellationToken);
            if (savedSongsCover) resolvedArtwork = new(SavedSongsCover.Bytes, SavedSongsCover.ContentType);

            var claims = PlaylistTargetClaims.None;
            var claimedPlan = plan;
            if (before is { Members.Count: > 0 } && plan.Mode == PlaylistPlanMode.Reconcile && link.ImportMode != PlaylistImportMode.OneTime)
                (plan, claims) = await FindTargetClaimsAsync(currentDb, link, plan, decisions, before, ownedEntries, cancellationToken);
            // The run's rows were stored before the playlist was read, and a retried run still has its earlier attempt's.
            if (!ReferenceEquals(plan, claimedPlan) || claim.Reclaimed)
                await UpdateRunEntriesAsync(currentDb, runId, plan, decisionIds, cancellationToken);
            var mirrorStale = link.MirrorStaleEntries && link.ImportMode != PlaylistImportMode.OneTime;
            // What this write may take out: another copy of a source song always, and when the link mirrors removals, the
            // songs it owns that the source no longer lists and library copies of songs that now stream.
            var removable = (mirrorStale ? owned.Concat(claims.Replaced).Concat(claims.Streamed) : claims.Replaced)
                .ToHashSet(StringComparer.Ordinal);

            var write = await target.WriteAsync(targetContext, new BackendPlaylistWriteRequest(
                plan.Mode == PlaylistPlanMode.Recreate ? BackendPlaylistWriteMode.Recreate : BackendPlaylistWriteMode.Reconcile,
                new BackendPlaylistMetadata(plan.Metadata.Name ?? before?.Name ?? snapshot.Name,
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
                await RecordSavedSongsCoverAsync(execution, link, receipt.Snapshot, cancellationToken);

            return await PersistSuccessAsync(
                runId, link, plan, before, receipt,
                verificationError, removable, cancellationToken);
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
        RequireLinkExecutionContext(execution, actor, link);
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
            Hash(link.Id.ToString("N"))[..12],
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

    private async Task<PlaylistSourceSnapshotRecord> CollectWithRetentionLogAsync(
        ProtocolExecutionContext execution,
        PlaylistLinkRecord link,
        Guid? jobId,
        CancellationToken cancellationToken)
    {
        await using var readLock = await _locks.AcquireAsync($"playlist-source-read:{link.Id:N}", cancellationToken);
        try
        {
            return await CollectAndPersistAsync(
                execution, link, jobId, cancellationToken);
        }
        catch (PlaylistSourceUnavailableException exception)
        {
            await ResetEmptySourceReadAsync(execution, link, cancellationToken);
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var retained = await db.PlaylistSourceSnapshots.AsNoTracking()
                .Where(item => item.OwnerUserId == link.OwnerUserId &&
                               item.PlaylistLinkId == link.Id &&
                               item.PublishedAt.HasValue)
                .OrderByDescending(item => item.SnapshotVersion)
                .FirstOrDefaultAsync(cancellationToken);
            var persistedCount = retained == null
                ? 0
                : await db.PlaylistSourceEntries.AsNoTracking().CountAsync(
                    item => item.PlaylistSourceSnapshotId == retained.Id,
                    cancellationToken);
            // Keeping the last good copy is the designed answer to a source that could not be read; the failure itself
            // is rethrown and reported by the sync job, so this decision is information.
            _logger?.LogInformation(
                "Provider playlist snapshot decision. Account: {Account}. PlaylistLink: {PlaylistLink}. ProviderRevision: {ProviderRevision}. ContentFingerprint: {ContentFingerprint}. SnapshotVersion: {SnapshotVersion}. MappedCount: {MappedCount}. PersistedCount: {PersistedCount}. Decision: {Decision}. ReasonCode: {ReasonCode}",
                Hash(link.ProviderAccountId?.ToString("N") ?? $"public:{link.OwnerUserId:N}:{link.SourceProviderId}")[..12],
                Hash(link.Id.ToString("N"))[..12],
                retained == null ? "none" : Hash(retained.ProviderRevision)[..12],
                retained?.PayloadSha256[..Math.Min(12, retained.PayloadSha256.Length)] ?? "none",
                retained?.SnapshotVersion,
                0,
                persistedCount,
                "retained-last-good",
                exception.Code);
            throw;
        }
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

    private async Task<PlaylistSourceSnapshotRecord> CollectAndPersistAsync(
        ProtocolExecutionContext execution, PlaylistLinkRecord link, Guid? jobId, CancellationToken cancellationToken)
    {
        var collected = await _source.CollectAsync(execution, link, cancellationToken);
        if (collected.ProviderId != link.SourceProviderId || collected.ProviderAccountId != link.ProviderAccountId)
            throw new UnauthorizedAccessException("The collected playlist is outside the selected source scope.");
        await GuardEmptySourceAsync(execution, link, collected.Entries.Count, cancellationToken);
        await using var accountLock = await _locks.AcquireAsync(
            link.ProviderAccountId.HasValue ? $"playlist-account:{link.ProviderAccountId:N}" : $"playlist-public:{link.OwnerUserId:N}:{link.SourceProviderId}", cancellationToken);
        if (!await CheckSpotifyArtworkSyncAsync(execution, link, collected, cancellationToken))
            throw new PlaylistLinkRemovedException();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = _clock.UtcNow;
        var payloads = collected.Entries.ToDictionary(
            entry => entry.SourceEntryIdHash,
            entry =>
            {
                var payload = JsonSerializer.Serialize(new
                {
                    entry.ProviderTrackIdHash,
                    entry.Title,
                    entry.Artists,
                    entry.Album,
                    entry.DurationMilliseconds,
                    durationProvenance = entry.DurationMilliseconds.HasValue ? link.SourceProviderId : null,
                    entry.Isrc,
                    entry.IsExplicit,
                    entry.ArtworkUrl,
                    entry.CanonicalRecordingId,
                    entry.AlbumId,
                    entry.ArtistIds,
                    entry.AlbumArtists,
                    entry.Year,
                    entry.Genre,
                    entry.Genres,
                    entry.MusicBrainzRecordingId
                });
                return (Payload: payload, PayloadHash: Hash(payload));
            },
            StringComparer.Ordinal);
        var playlistPayload = JsonSerializer.Serialize(new
        {
            collected.Name,
            collected.Description,
            collected.ArtworkReferenceKey,
            // When an entry was added is part of this playlist's content, so a playlist first read with those times
            // publishes once to store them. Entries without one keep their earlier shape, and with it their fingerprint.
            entries = collected.Entries.Select(item => item.SourceAddedAt is { } addedAt
                ? (object)new
                {
                    item.SourcePosition,
                    item.SourceEntryIdHash,
                    item.ProviderTrackIdHash,
                    metadataSha256 = payloads[item.SourceEntryIdHash].PayloadHash,
                    sourceAddedAt = addedAt.UtcTicks
                }
                : new
                {
                    item.SourcePosition,
                    item.SourceEntryIdHash,
                    item.ProviderTrackIdHash,
                    metadataSha256 = payloads[item.SourceEntryIdHash].PayloadHash
                })
        });
        var playlistPayloadHash = Hash(playlistPayload);
        var existing = await db.PlaylistSourceSnapshots.AsNoTracking().Where(item =>
                item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id &&
                item.PayloadSha256 == playlistPayloadHash &&
                !db.PlaylistSourceSnapshots.Any(newer => newer.PlaylistLinkId == link.Id && newer.SnapshotVersion > item.SnapshotVersion))
            .OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(cancellationToken);
        if (existing != null && await db.PlaylistSourceEntries.AsNoTracking()
                .Where(item => item.PlaylistSourceSnapshotId == existing.Id)
                .AllAsync(item => db.ExternalMetadataSnapshots.Any(external =>
                    external.Id == item.ExternalMetadataSnapshotId &&
                    external.OwnerUserId == link.OwnerUserId &&
                    external.ProviderAccountId == link.ProviderAccountId &&
                    external.BackendInstanceId == link.TargetBackendInstanceId &&
                    external.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                    external.Protocol == link.TargetProtocol), cancellationToken))
        {
            _logger?.LogInformation(
                "Provider playlist snapshot decision. Account: {Account}. PlaylistLink: {PlaylistLink}. ProviderRevision: {ProviderRevision}. ContentFingerprint: {ContentFingerprint}. SnapshotVersion: {SnapshotVersion}. MappedCount: {MappedCount}. PersistedCount: {PersistedCount}. Decision: {Decision}",
                Hash(link.ProviderAccountId?.ToString("N") ?? $"public:{link.OwnerUserId:N}:{link.SourceProviderId}")[..12],
                Hash(link.Id.ToString("N"))[..12],
                Hash(collected.SourceRevision)[..12],
                playlistPayloadHash[..12],
                existing.SnapshotVersion,
                collected.Entries.Count,
                collected.Entries.Count,
                "reused");
            if (collected.SourceKind != null &&
                (existing.SourceKind != collected.SourceKind || existing.SourceOwnerId != collected.SourceOwnerId))
            {
                await db.PlaylistSourceSnapshots.Where(item => item.Id == existing.Id).ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.SourceOwnerId, collected.SourceOwnerId)
                    .SetProperty(item => item.SourceKind, collected.SourceKind), cancellationToken);
                db.InvalidateFeedReads(link.OwnerUserId);
                await transaction.CommitAsync(cancellationToken);
                existing.SourceOwnerId = collected.SourceOwnerId;
                existing.SourceKind = collected.SourceKind;
            }
            WarmArtwork(execution, collected);
            return existing;
        }
        var version = (await db.PlaylistSourceSnapshots.Where(item =>
                item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id)
            .MaxAsync(item => (int?)item.SnapshotVersion, cancellationToken) ?? 0) + 1;
        var externalBySourceEntry = new Dictionary<string, ExternalMetadataSnapshotRecord>(StringComparer.Ordinal);
        var storedExternals = new List<ExternalMetadataSnapshotRecord>();
        var providerTrackHashes = collected.Entries
            .Select(item => item.ProviderTrackIdHash)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var hashes in providerTrackHashes.Chunk(500))
        {
            storedExternals.AddRange(await db.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => item.OwnerUserId == link.OwnerUserId &&
                               item.ProviderAccountId == link.ProviderAccountId && item.ProviderId == link.SourceProviderId &&
                               item.ResourceKind == "track" &&
                               hashes.Contains(item.ExternalIdHash))
                .ToListAsync(cancellationToken));
        }
        var exactExternals = storedExternals
            .Where(item => item.OwnerUserId == link.OwnerUserId &&
                           item.BackendInstanceId == link.TargetBackendInstanceId &&
                           item.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                           item.Protocol == link.TargetProtocol &&
                           item.PayloadSha256 != null)
            .GroupBy(item => (item.ExternalIdHash, item.PayloadSha256))
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.SnapshotVersion).First());
        var latestVersions = storedExternals
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(item => item.SnapshotVersion), StringComparer.Ordinal);
        var providerIdentities = await db.ProviderTrackIdentities.AsNoTracking()
            .Where(item =>
                item.ProviderId == link.SourceProviderId &&
                item.ResourceKind == ProviderResourceKind.Track &&
                providerTrackHashes.Contains(item.ExternalIdHash) &&
                (item.ProviderAccountId == link.ProviderAccountId ||
                 item.Scope == ProviderIdentityScope.Catalog && !item.ProviderAccountId.HasValue) &&
                (item.Verification == ProviderIdentityVerification.Verified ||
                 item.Verification == ProviderIdentityVerification.Pinned))
            .ToListAsync(cancellationToken);
        var providerIdentityByHash = providerIdentities
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(item => item.Verification == ProviderIdentityVerification.Pinned)
                    .ThenByDescending(item => item.VerifiedAt)
                    .First(),
                StringComparer.Ordinal);
        var newExternals = new Dictionary<(string Track, string Payload), ExternalMetadataSnapshotRecord>();
        foreach (var entry in collected.Entries.OrderBy(item => item.SourcePosition))
        {
            var (payload, payloadHash) = payloads[entry.SourceEntryIdHash];
            var contentKey = (entry.ProviderTrackIdHash, payloadHash);
            exactExternals.TryGetValue(contentKey, out var external);
            external ??= newExternals.GetValueOrDefault(contentKey);
            if (external == null)
            {
                var externalVersion = latestVersions.GetValueOrDefault(entry.ProviderTrackIdHash) + 1;
                external = new ExternalMetadataSnapshotRecord
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = link.OwnerUserId,
                    ProviderAccountId = link.ProviderAccountId,
                    ProviderTrackIdentityId = providerIdentityByHash
                        .GetValueOrDefault(entry.ProviderTrackIdHash)?.Id,
                    SourceJobId = jobId,
                    BackendInstanceId = link.TargetBackendInstanceId,
                    BackendPrincipalId = execution.VerifiedBackendPrincipalId,
                    Protocol = link.TargetProtocol,
                    ProviderId = link.SourceProviderId,
                    ResourceKind = "track",
                    ExternalIdHash = entry.ProviderTrackIdHash,
                    SnapshotVersion = externalVersion,
                    ProviderRevision = collected.SourceRevision,
                    PayloadJson = payload,
                    PayloadSha256 = payloadHash,
                    CorrelationId = execution.CorrelationId,
                    RetrievedAt = now
                };
                db.ExternalMetadataSnapshots.Add(external);
                newExternals[contentKey] = external;
                latestVersions[entry.ProviderTrackIdHash] = externalVersion;
            }
            externalBySourceEntry[entry.SourceEntryIdHash] = external;
        }
        var snapshot = new PlaylistSourceSnapshotRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = link.OwnerUserId,
            PlaylistLinkId = link.Id,
            ProviderAccountId = link.ProviderAccountId,
            SourceJobId = jobId,
            SnapshotVersion = version,
            ProviderRevision = collected.SourceRevision,
            ETag = collected.SourceETag,
            Name = collected.Name,
            Description = collected.Description,
            ArtworkReferenceKey = collected.ArtworkReferenceKey,
            PayloadSha256 = playlistPayloadHash,
            SourceOwnerId = collected.SourceOwnerId,
            SourceKind = collected.SourceKind ?? (await PlaylistSourceKinds.LatestAsync(db, [link.Id], cancellationToken)).GetValueOrDefault(link.Id),
            CorrelationId = execution.CorrelationId,
            RetrievedAt = now
        };
        db.PlaylistSourceSnapshots.Add(snapshot);
        db.PlaylistSourceEntries.AddRange(collected.Entries.OrderBy(item => item.SourcePosition).Select(entry =>
            new PlaylistSourceEntryRecord
            {
                Id = Guid.CreateVersion7(),
                PlaylistSourceSnapshotId = snapshot.Id,
                ExternalMetadataSnapshotId = externalBySourceEntry[entry.SourceEntryIdHash].Id,
                SourcePosition = entry.SourcePosition,
                SourceEntryIdHash = entry.SourceEntryIdHash,
                SourceAddedAt = entry.SourceAddedAt
            }));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (_trackIdentities != null)
        {
            var recordingIds = newExternals.Values.Select(external =>
                    providerIdentityByHash.GetValueOrDefault(external.ExternalIdHash)?.CanonicalRecordingId)
                .OfType<Guid>().Distinct();
            foreach (var recordingId in recordingIds)
                await _trackIdentities.LinkLibraryRecordingsAsync(execution.RequireActor(), execution.CorrelationId,
                    recordingId, cancellationToken: cancellationToken);
        }
        _logger?.LogInformation(
            "Provider playlist snapshot decision. Account: {Account}. PlaylistLink: {PlaylistLink}. ProviderRevision: {ProviderRevision}. ContentFingerprint: {ContentFingerprint}. SnapshotVersion: {SnapshotVersion}. MappedCount: {MappedCount}. PersistedCount: {PersistedCount}. Decision: {Decision}",
            Hash(link.ProviderAccountId?.ToString("N") ?? $"public:{link.OwnerUserId:N}:{link.SourceProviderId}")[..12],
            Hash(link.Id.ToString("N"))[..12],
            Hash(collected.SourceRevision)[..12],
            playlistPayloadHash[..12],
            snapshot.SnapshotVersion,
            collected.Entries.Count,
            collected.Entries.Count,
            "created");
        WarmArtwork(execution, collected);
        return snapshot;
    }

    // Apps load song covers without signing in, so each synced song is read once while the listener is known.
    private void WarmArtwork(ProtocolExecutionContext execution, CollectedPlaylistSourceSnapshot collected) =>
        _ = _artwork?.Warm(execution, collected.Entries.SelectMany(entry => new[]
        {
            entry.CanonicalRecordingId is { } recording ? new allstarr.Models.Domain.Song { ExternalProvider = "allstarr", ExternalId = recording.ToString("D") } : null,
            entry.TrackId is { } track ? new allstarr.Models.Domain.Song { ExternalProvider = track.ProviderId, ExternalId = track.Value } : null
        }).OfType<allstarr.Models.Domain.Song>());

    private static async Task<PlaylistSourceSnapshotRecord> LoadSnapshotAsync(
        AllstarrDbContext db, PlaylistLinkRecord link, Guid id, CancellationToken cancellationToken) =>
        await db.PlaylistSourceSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == id && item.PlaylistLinkId == link.Id &&
            item.OwnerUserId == link.OwnerUserId && item.ProviderAccountId == link.ProviderAccountId,
            cancellationToken) ?? throw new UnauthorizedAccessException("The source snapshot is outside the playlist link.");

    private async Task<(ImmutablePlaylistSourceSnapshot Source, IReadOnlyList<PersistedPlaylistMatchDecision> Decisions, IReadOnlyDictionary<Guid, Guid?> DecisionIds)> MatchAndLoadAsync(
        ProtocolExecutionContext execution,
        PlaylistLinkRecord link,
        PlaylistSourceSnapshotRecord snapshot,
        Func<int, int, string, CancellationToken, Task>? progress,
        CancellationToken cancellationToken)
    {
        var effectiveMatcher = _effectivePolicies == null
            ? _matcher
            : _matcher.WithLocalPriorityWindow(
                (await _effectivePolicies.ResolveForUserAsync(link.OwnerUserId, cancellationToken)).LocalPreferenceWindow);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var entries = await db.PlaylistSourceEntries.AsNoTracking().Where(item =>
            item.PlaylistSourceSnapshotId == snapshot.Id)
            .OrderBy(item => item.SourcePosition).ToListAsync(cancellationToken);
        var externalIds = entries.Select(entry => entry.ExternalMetadataSnapshotId).ToList();

        var externals = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            externalIds.Contains(item.Id) &&
            item.OwnerUserId == link.OwnerUserId &&
            item.ProviderAccountId == link.ProviderAccountId &&
            item.BackendInstanceId == link.TargetBackendInstanceId &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var providerIdentityIds = externals.Values
            .Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value)
            .Distinct()
            .ToArray();
        var providerIdentities = await db.ProviderTrackIdentities.AsNoTracking()
            .Where(item => providerIdentityIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);

        var access = await _libraryAccess.ResolveAsync(execution, cancellationToken);
        var candidates = await LibraryTrackAccess.Query(db, execution, access)
            .Where(item => item.BackendInstanceId == link.TargetBackendInstanceId)
            .Select(item => new LibraryTrackRecord
            {
                Id = item.Id,
                OwnerUserId = item.OwnerUserId,
                CanonicalRecordingId = item.CanonicalRecordingId,
                BackendLibraryId = item.BackendLibraryId,
                Protocol = item.Protocol,
                BackendInstanceId = item.BackendInstanceId,
                BackendItemId = item.BackendItemId,
                FilePath = item.FilePath,
                SourceModifiedAt = item.SourceModifiedAt,
                Title = item.Title,
                Artist = item.Artist,
                Album = item.Album,
                AlbumArtist = item.AlbumArtist,
                DurationMilliseconds = item.DurationMilliseconds,
                Isrc = item.Isrc,
                MusicBrainzRecordingId = item.MusicBrainzRecordingId,
                ProviderIdsJson = item.ProviderIdsJson
            })
            .ToListAsync(cancellationToken);
        var candidateIds = candidates.Select(item => item.Id).ToHashSet();
        var candidateDecisions = db.TrackMatches.AsNoTracking()
            .Where(item =>
                item.OwnerUserId == link.OwnerUserId &&
                item.CanonicalRecordingId.HasValue &&
                item.LibraryTrackId.HasValue &&
                candidateIds.Contains(item.LibraryTrackId.Value));
        var latestCandidateVersions = candidateDecisions
            .GroupBy(item => item.ExternalSnapshotId)
            .Select(group => new
            {
                ExternalSnapshotId = group.Key,
                DecisionVersion = group.Max(item => item.DecisionVersion)
            });
        var latestCandidateDecisions =
            from decision in candidateDecisions
            join version in latestCandidateVersions
                on new { decision.ExternalSnapshotId, decision.DecisionVersion }
                equals new { version.ExternalSnapshotId, version.DecisionVersion }
            select new { decision.State, decision.DecidedAt, decision.LibraryTrackId, decision.CanonicalRecordingId };
        var priorAccepted = (await latestCandidateDecisions.ToListAsync(cancellationToken))
            .Where(item => item.State is TrackMatchState.Accepted or TrackMatchState.Pinned)
            .OrderByDescending(item => item.DecidedAt)
            .GroupBy(item => item.LibraryTrackId!.Value)
            .ToDictionary(group => group.Key, group => group.First().CanonicalRecordingId!.Value);
        var identityCanonicalByProviderTrack = providerIdentities.Values
            .SelectMany(identity => new[]
            {
                new { Key = $"{identity.ProviderId}:{identity.ExternalId}", identity.CanonicalRecordingId },
                new { Key = $"{identity.ProviderId}:{identity.ExternalIdHash}", identity.CanonicalRecordingId }
            })
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.First().CanonicalRecordingId,
                StringComparer.OrdinalIgnoreCase);

        var mappedCandidates = candidates.Select(ToCandidate)
            .Select(candidate =>
            {
                var canonicalRecordingId = candidate.ProviderTrackIds?
                    .Select(item => identityCanonicalByProviderTrack.TryGetValue(
                        $"{item.Key}:{item.Value}", out var identityCanonical)
                            ? (Guid?)identityCanonical
                            : null)
                    .FirstOrDefault(item => item.HasValue);
                if (!canonicalRecordingId.HasValue &&
                    priorAccepted.TryGetValue(candidate.LibraryTrackId, out var acceptedCanonical))
                    canonicalRecordingId = acceptedCanonical;
                return !candidate.CanonicalRecordingId.HasValue && canonicalRecordingId.HasValue
                    ? candidate with { CanonicalRecordingId = canonicalRecordingId }
                    : candidate;
            })
            .ToArray();
        var candidateSet = _matcher.PrepareCandidates(mappedCandidates);
        var libraryIndexRevision = TrackMatchDecisionEngine.LibraryIndexRevision(candidates.Select(ToCandidate));
        var candidateById = candidates.ToDictionary(item => item.Id);

        var actor = execution.RequireActor();
        var resolution = await _trackMatches.GetResolutionDataAsync(
            new TrackMatchActor(
                actor.EffectiveUserId ?? link.OwnerUserId,
                actor.Kind == ProviderActorKind.Administrator),
            link.OwnerUserId,
            externalIds,
            cancellationToken);
        var storedByExternalId = resolution.LatestDecisions
            .ToDictionary(item => item.ExternalSnapshotId);
        var viewerUserId = actor.EffectiveUserId ?? link.OwnerUserId;
        var allManualOverrides = ManualTrackOverrides.Index(
            externals.Values, resolution.ActiveOverrides, viewerUserId);
        IReadOnlyList<string> providerOrder = await PlayableProviderOrderAsync();
        var providerPolicy = _effectivePolicies == null ? null :
            await _effectivePolicies.ResolveForUserAsync(viewerUserId, cancellationToken);

        async Task<IReadOnlyList<string>> PlayableProviderOrderAsync() => _providerGateway == null
            ? new[] { link.SourceProviderId }
                .Concat(resolution.ProviderIdentities.Select(item => item.ProviderId))
                .Concat(allManualOverrides.Values.Select(item => item.Effective?.TargetProviderId)
                    .OfType<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : await _providerGateway.GetPlayableProviderOrderAsync(actor, cancellationToken);

        var pendingDecisions = new Dictionary<Guid, MatchDecisionInput>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var external = externals[entry.ExternalMetadataSnapshotId];
            if (pendingDecisions.ContainsKey(external.Id))
                continue;
            var manual = allManualOverrides.GetValueOrDefault(external.Id)?.Effective;
            storedByExternalId.TryGetValue(external.Id, out var stored);
            var automaticSource = providerPolicy?.IsAutomatic(external.ProviderId) != false;
            var sourceCandidates = automaticSource ? candidateSet : _matcher.PrepareCandidates([]);
            var sourceIndexRevision = automaticSource ? libraryIndexRevision : sourceCandidates.Revision;
            if (stored != null &&
                stored.SourceSnapshotVersion == external.SnapshotVersion &&
                stored.LibraryIndexRevision == sourceIndexRevision &&
                stored.MatcherVersion == TrackMatchDecisionEngine.AlgorithmVersion &&
                stored.PolicyVersion == link.PolicyVersion)
                continue;

            using var payload = JsonDocument.Parse(external.PayloadJson);
            var root = payload.RootElement;
            var artists = root.GetProperty("Artists").EnumerateArray().Select(item => item.GetString()).Where(item => item != null).ToArray();
            var canonicalRecordingId = external.ProviderTrackIdentityId.HasValue &&
                                       providerIdentities.TryGetValue(
                                           external.ProviderTrackIdentityId.Value, out var providerIdentity)
                ? providerIdentity.CanonicalRecordingId
                : root.TryGetProperty("CanonicalRecordingId", out var canonical) &&
                  canonical.ValueKind == JsonValueKind.String &&
                  canonical.TryGetGuid(out var parsedCanonical)
                    ? parsedCanonical
                    : (Guid?)null;
            var source = new ExternalTrackMatchSnapshot(external.Id.ToString("N"), link.SourceProviderId,
                external.ExternalIdHash, root.TryGetProperty("Title", out var title) ? title.GetString() ?? "Unknown" : "Unknown",
                artists.Length > 0 ? string.Join(", ", artists) : "Unknown",
                root.TryGetProperty("Album", out var album) ? album.GetString() : null, null,
                ReadDurationMilliseconds(root),
                root.TryGetProperty("Isrc", out var isrc) ? isrc.GetString() : null, TrackSnapshotMetadata.MusicBrainzRecordingId(root),
                root.TryGetProperty("IsExplicit", out var explicitValue) && explicitValue.ValueKind is JsonValueKind.True or JsonValueKind.False ? explicitValue.GetBoolean() : null,
                canonicalRecordingId);

            var rejectedOverride =
                manual?.Decision == ManualOverrideDecision.Reject &&
                manual.LibraryTrackId.HasValue &&
                manual.MatcherVersion == TrackMatchDecisionEngine.AlgorithmVersion
                    ? new ScopedTrackMatchOverride(
                        link.OwnerUserId,
                        source.ProviderId,
                        source.ExternalId,
                        null,
                        new HashSet<Guid> { manual.LibraryTrackId.Value })
                    : null;

            var match = effectiveMatcher.Decide(
                new TrackMatchScope(link.OwnerUserId, link.TargetBackendInstanceId, link.ProviderAccountId, 1, snapshot.SnapshotVersion, access.LibraryIds.ToHashSet(StringComparer.Ordinal)),
                source,
                sourceCandidates,
                rejectedOverride);
            var matchedCanonicalRecordingId = match.SelectedLibraryTrackId.HasValue &&
                                              candidateById.TryGetValue(match.SelectedLibraryTrackId.Value, out var matchedCandidate)
                ? canonicalRecordingId ?? matchedCandidate.CanonicalRecordingId
                : null;
            pendingDecisions[external.Id] = MatchDecisionInput.FromDecision(
                external.Id,
                matchedCanonicalRecordingId,
                match,
                (stored?.DecisionVersion ?? 0) + 1,
                external.SnapshotVersion,
                sourceIndexRevision,
                link.PolicyVersion);
        }

        if (pendingDecisions.Count > 0)
        {
            var storedDecisions = await _trackMatches.RecordDecisionsAsync(
                execution, pendingDecisions.Values, cancellationToken);
            foreach (var stored in storedDecisions)
                storedByExternalId[stored.ExternalSnapshotId] = stored;
        }

        var decisions = new List<PersistedPlaylistMatchDecision>(entries.Count);
        var decisionIds = new Dictionary<Guid, Guid?>(entries.Count);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var external = externals[entry.ExternalMetadataSnapshotId];
            var manual = allManualOverrides.GetValueOrDefault(external.Id)?.Effective;
            var stored = storedByExternalId[external.Id];
            var sourceIdentity = resolution.ProviderIdentities.FirstOrDefault(item =>
                external.ProviderTrackIdentityId.HasValue &&
                item.Id == external.ProviderTrackIdentityId.Value) ??
                resolution.ProviderIdentities.FirstOrDefault(item =>
                    item.ProviderId.Equals(external.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                    item.ExternalIdHash == external.ExternalIdHash &&
                    item.ResourceKind == ProviderResourceKind.Track);
            var canonicalId = stored.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId;
            var routeIdentities = canonicalId.HasValue
                ? resolution.ProviderIdentities.Where(item =>
                    item.CanonicalRecordingId == canonicalId.Value &&
                    item.ResourceKind == ProviderResourceKind.Track)
                : [];

            var classification = TrackClassifier.Classify(
                manual,
                stored,
                sourceIdentity,
                routeIdentities,
                providerOrder,
                playableLibraryTrackIds: candidateIds, providerPolicy: providerPolicy, sourceProviderId: external.ProviderId);
            var effectiveLibraryTrackId = classification.LibraryTrackId;
            var effectiveState = ToReviewState(classification.State);

            // O(1) lookup dictionary instead of O(candidates) linear scan
            var library = effectiveLibraryTrackId.HasValue && candidateById.TryGetValue(effectiveLibraryTrackId.Value, out var libCand)
                ? libCand
                : null;

            var route = classification.RouteKind switch
            {
                TrackRouteKind.Local => new PlaylistResolvedRoute(
                    TrackRouteKind.Local,
                    effectiveLibraryTrackId,
                    library?.BackendItemId,
                    library?.BackendInstanceId,
                    library?.Protocol,
                    library?.BackendLibraryId,
                    CanonicalRecordingId: canonicalId),
                TrackRouteKind.External when classification.PrimaryProviderRoute is { } selected =>
                    new PlaylistResolvedRoute(
                        TrackRouteKind.External,
                        ProviderId: selected.ProviderId,
                        ExternalId: selected.ExternalId,
                        CanonicalRecordingId: canonicalId),
                _ => new PlaylistResolvedRoute(
                    TrackRouteKind.Unresolved,
                    CanonicalRecordingId: canonicalId)
            };
            // What the matcher would have picked: its suggestion, or the best copy it held back only over the artists.
            var proposedId = effectiveState switch
            {
                TrackMatchReviewState.Suggested => effectiveLibraryTrackId,
                TrackMatchReviewState.Unresolved when manual == null &&
                    DeserializeStrings(stored.WarningsJson).Contains(TrackMatchDecisionEngine.WeakArtistEvidence) =>
                    TrackMatchOverridePolicy.TopCandidateLibraryTrackId(stored.CandidateResultsJson),
                _ => null
            };
            decisions.Add(new PersistedPlaylistMatchDecision(entry.Id, external.Id, effectiveState,
                effectiveLibraryTrackId, library?.BackendItemId, library?.BackendInstanceId, stored.Confidence,
                stored.Threshold, stored.DecisionVersion, DeserializeStrings(stored.ReasonsJson), DeserializeStrings(stored.WarningsJson),
                Route: route)
            {
                ProposedBackendItemId = proposedId is { } id && candidateById.TryGetValue(id, out var proposed) ? proposed.BackendItemId : null
            });
            if (progress != null)
            {
                using var payload = JsonDocument.Parse(external.PayloadJson);
                var title = payload.RootElement.TryGetProperty("Title", out var value)
                    ? value.GetString() ?? "Unknown track"
                    : "Unknown track";
                await progress(decisions.Count, entries.Count, title, cancellationToken);
            }
        }

        // Populate decision IDs after repository persistence so every ID is durable.
        foreach (var entry in entries)
        {
            var external = externals[entry.ExternalMetadataSnapshotId];
            if (storedByExternalId.TryGetValue(external.Id, out var stored))
            {
                decisionIds[entry.Id] = stored.Id;
            }
        }

        return (new ImmutablePlaylistSourceSnapshot(snapshot.Id, link.Id, snapshot.ProviderRevision, snapshot.Name,
            entries.Select(entry =>
            {
                var external = externals[entry.ExternalMetadataSnapshotId];
                var identity = external.ProviderTrackIdentityId is { } identityId
                    ? providerIdentities.GetValueOrDefault(identityId)
                    : null;
                return new ImmutablePlaylistSourceEntry(
                    entry.Id,
                    entry.SourcePosition,
                    entry.ExternalMetadataSnapshotId,
                    external.ExternalIdHash,
                    new PlaylistSourceIdentity(
                        external.ProviderId,
                        external.ProviderAccountId,
                        external.ExternalIdHash,
                        external.ProviderRevision,
                        external.SnapshotVersion,
                        identity?.ExternalId),
                    PlaylistPersistenceService.ReadSourceMetadata(external.PayloadJson));
            }),
            snapshot.Description, snapshot.ArtworkReferenceKey), decisions, decisionIds);
    }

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

    private static LocalTrackMatchCandidate ToCandidate(LibraryTrackRecord item) =>
        LocalCopyPreference.ToCandidate(item);

    private static TrackMatchReviewState ToReviewState(TrackMatchState state) => state switch
    {
        TrackMatchState.Accepted => TrackMatchReviewState.Accepted,
        TrackMatchState.Pinned => TrackMatchReviewState.Pinned,
        TrackMatchState.Suggested => TrackMatchReviewState.Suggested,
        TrackMatchState.Rejected => TrackMatchReviewState.Rejected,
        TrackMatchState.Ambiguous => TrackMatchReviewState.Ambiguous,
        _ => TrackMatchReviewState.Unresolved
    };
    private static void RequireLinkExecutionContext(
        ProtocolExecutionContext execution,
        ProviderActorContext actor,
        PlaylistLinkRecord link)
    {
        var expectedProtocol = link.TargetProtocol.Equals("jellyfin", StringComparison.OrdinalIgnoreCase)
            ? ProtocolKind.Jellyfin
            : ProtocolKind.Subsonic;
        if (actor.EffectiveUserId != link.OwnerUserId ||
            execution.BackendInstanceId != link.TargetBackendInstanceId ||
            execution.Protocol != expectedProtocol)
            throw new UnauthorizedAccessException("Playlist execution requires the playlist owner's context.");
    }
    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json) ?? [];
    private static long? ReadDurationMilliseconds(JsonElement root)
    {
        if ((root.TryGetProperty("DurationMilliseconds", out var value) ||
             root.TryGetProperty("durationMilliseconds", out value)) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var milliseconds))
            return milliseconds;
        return root.TryGetProperty("durationSeconds", out value) && value.TryGetDouble(out var seconds)
            ? checked((long)Math.Round(seconds * 1000d))
            : null;
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

// The link was removed while its work was running.
public sealed class PlaylistLinkRemovedException() : InvalidOperationException("The playlist link was removed.");

public sealed record PlaylistMaterializationJobPayload(Guid PlaylistLinkId, long Generation, Guid? SourceSnapshotId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ArtworkOnly = false);

public sealed class PlaylistMaterializationJobHandler(
    IDbContextFactory<AllstarrDbContext> factory,
    IPlaylistOrchestrationService orchestration,
    IPlatformClock clock,
    IPlaylistTrackRetentionQueue? retention = null,
    allstarr.Core.Music.PersonalMixService? mixes = null) : IDurableJobHandler
{
    public string JobType => "playlist.materialize";

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        PlaylistMaterializationJobPayload? payload;
        try { payload = context.Claim.Payload.Deserialize<PlaylistMaterializationJobPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload == null || payload.Generation <= 0)
        {
            PlaylistSyncScheduledPayload? scheduled;
            try { scheduled = context.Claim.Payload.Deserialize<PlaylistSyncScheduledPayload>(); }
            catch (JsonException) { scheduled = null; }
            if (scheduled != null)
                payload = new PlaylistMaterializationJobPayload(
                    scheduled.PlaylistLinkId,
                    scheduled.ScheduledFor.UtcTicks);
        }
        if (payload == null || payload.PlaylistLinkId == Guid.Empty || payload.Generation <= 0 ||
            !context.Claim.OwnerUserId.HasValue)
            return DurableJobCompletion.Failure("playlist_payload_invalid", "The playlist materialization payload is invalid.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == payload.PlaylistLinkId &&
            item.OwnerUserId == context.Claim.OwnerUserId, cancellationToken);
        // Work for a link that was removed ends quietly: there is nothing left to match or write.
        if (link == null) return DurableJobCompletion.Cancelled();
        if (context.Claim.ProviderAccountId.HasValue && link.ProviderAccountId != context.Claim.ProviderAccountId)
            return DurableJobCompletion.Failure("playlist_link_unavailable", "The playlist link is unavailable.");
        if (link.ProviderAccountId.HasValue && !context.Claim.ProviderAccountId.HasValue &&
            (link.ImportMode != PlaylistImportMode.OneTime ||
             !await db.PlaylistSourceSnapshots.AnyAsync(item => item.PlaylistLinkId == link.Id &&
                 item.OwnerUserId == link.OwnerUserId && item.PublishedAt.HasValue, cancellationToken)))
            return DurableJobCompletion.Failure("playlist_payload_invalid", "A source account is required before the playlist snapshot is imported.");
        if (!link.Enabled) return DurableJobCompletion.Success();
        var playlistName = await db.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item => item.PlaylistLinkId == link.Id)
            .OrderByDescending(item => item.SnapshotVersion)
            .Select(item => item.Name)
            .FirstOrDefaultAsync(cancellationToken) ?? link.SourcePlaylistId;
        var started = Stopwatch.GetTimestamp();
        await context.ReportProgressAsync(
            new("playlist.prepare", "Preparing playlist synchronization.",
                Provider: link.SourceProviderId, Playlist: playlistName), cancellationToken);
        var protocol = link.TargetProtocol == "jellyfin" ? ProtocolKind.Jellyfin : ProtocolKind.Subsonic;
        var backendType = protocol.ToString().ToLowerInvariant();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == link.OwnerUserId &&
            item.Enabled && item.BackendType == backendType &&
            item.BackendInstanceId == link.TargetBackendInstanceId, cancellationToken);
        if (user == null) return DurableJobCompletion.Failure("playlist_backend_identity_unavailable", "The target backend identity is unavailable.");
        var execution = new ProtocolExecutionContext(protocol, link.TargetBackendInstanceId, user.BackendPrincipalId,
            new AllstarrPrincipal(link.OwnerUserId, user.BackendType,
                user.BackendInstanceId, user.BackendPrincipalId, user.DisplayName, user.IsAdmin),
            context.Claim.CorrelationId, clock.UtcNow.AddMinutes(10), cancellationToken);
        try
        {
            if (payload.ArtworkOnly)
                return await orchestration.RepairSpotifyArtworkAsync(execution, link.Id, cancellationToken);
            await context.ReportProgressAsync(
                new("playlist.match", "Matching and materializing playlist tracks.",
                    Provider: link.SourceProviderId, Playlist: playlistName), cancellationToken);
            var result = await orchestration.RunAsync(execution,
                new PlaylistOrchestrationRequest(link.Id, payload.Generation, payload.SourceSnapshotId,
                    context.Claim.JobId, link.ScheduleId,
                    async (completed, total, track, token) =>
                    {
                        await context.ReportProgressAsync(
                            new("playlist.match", $"Matched {track}.", completed, total,
                                link.SourceProviderId, playlistName, track,
                                ThroughputPerSecond: completed / Math.Max(
                                    Stopwatch.GetElapsedTime(started).TotalSeconds, .001)),
                            token);
                    }), cancellationToken);
            var completed = result.Plan?.Entries.Count;
            var retry = result.State is PlaylistSyncState.Failed or PlaylistSyncState.Conflicted;
            // The sync doesn't wait for pictures.
            if (!retry && mixes != null && allstarr.Core.Music.PersonalMixService.IsExternalLink(link))
                _ = mixes.WarmFeedCoverAsync(link.OwnerUserId, link.Id);
            if (!retry && result.Plan != null && retention != null)
            {
                var queued = await retention.EnqueueAsync(
                    link, result.Plan, context.Claim.CorrelationId, cancellationToken);
                if (queued > 0)
                    await context.ReportProgressAsync(new(
                        "playlist.retain",
                        $"Queued {queued} downloadable playlist tracks for permanent storage.",
                        Completed: 0,
                        Total: queued,
                        Provider: link.SourceProviderId,
                        Playlist: playlistName), cancellationToken);
            }
            await context.ReportProgressAsync(
                new(retry ? "playlist.retry" : "playlist.complete",
                    retry ? "Playlist synchronization requires retry." : "Playlist synchronization completed.",
                    completed, completed, link.TargetProtocol, playlistName,
                    ThroughputPerSecond: completed / Math.Max(
                        Stopwatch.GetElapsedTime(started).TotalSeconds, .001)), cancellationToken);
            return retry
                ? DurableJobCompletion.Retry(result.ErrorCode ?? "playlist_materialization_failed", result.ErrorCode == allstarr.Core.Configuration.BackendAccessMissingException.Code ? allstarr.Core.Configuration.BackendAccessMissingException.MessageText : "Playlist materialization did not complete.")
                : DurableJobCompletion.Success();
        }
        catch (PlaylistLinkRemovedException)
        {
            return DurableJobCompletion.Cancelled();
        }
        catch (PlaylistSourceEmptyException exception)
        {
            return DurableJobCompletion.Failure(PlaylistSourceEmptyException.Code, exception.Message);
        }
        catch (PlaylistSourceUnavailableException exception)
        {
            if (payload.ArtworkOnly)
                return DurableJobCompletion.Retry(exception.Code, exception.Message, exception.Error?.RetryAfter ?? TimeSpan.FromMinutes(2));
            if (exception.Error is { Code: ProviderError.LastFmProRequiredCode } refused)
                return DurableJobCompletion.Failure(refused.Code, refused.SafeMessage);
            if (link.SourceProviderId == "listenbrainz" && exception.Error is { } error)
                return error.Kind is ProviderErrorKind.AccountNeedsReauthentication or ProviderErrorKind.AccountNeedsConfiguration or ProviderErrorKind.Forbidden
                    ? DurableJobCompletion.Failure(error.Code, error.SafeMessage)
                    : DurableJobCompletion.Retry(error.Code, error.SafeMessage, error.RetryAfter);
            return DurableJobCompletion.Retry(exception.Code, exception.Message, exception.Error?.RetryAfter);
        }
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
        services.AddSingleton<allstarr.Core.Protocols.Subsonic.ISubsonicPlaylistMutationResolver,
            allstarr.Core.Protocols.Subsonic.SubsonicPlaylistMutationResolver>();
        services.AddSingleton<allstarr.Core.Protocols.Jellyfin.IJellyfinPlaylistMutationResolver,
            allstarr.Core.Protocols.Jellyfin.JellyfinPlaylistMutationResolver>();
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
