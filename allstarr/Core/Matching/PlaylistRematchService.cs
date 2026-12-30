using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed record PlaylistRematchTarget(
    Guid ExternalSnapshotId,
    int SnapshotVersion,
    int DecisionVersion,
    bool RequiresDecision,
    Guid PlaylistLinkId,
    long PlaylistLinkRevision,
    Guid PlaylistSourceSnapshotId,
    string PolicyVersion,
    string BackendInstanceId,
    string TargetProtocol);

public sealed record PlaylistRematchPreview(
    string ConfirmationId,
    string ScopeFingerprint,
    int PlaylistCount,
    int LibraryCount,
    int TotalRows,
    int LocalRows,
    int ExactProviderRows,
    int GenericExternalRows,
    int UnresolvedRows,
    int ConfirmedManualRows,
    int StaleRevisionRows,
    int ConflictingRows,
    int RowsToRematch,
    int UniqueTracksToRematch,
    IReadOnlyList<PlaylistRematchTarget> Targets)
{
    public bool CanApply => Targets.Count > 0;
}

public sealed class PlaylistRematchService(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    DurablePlaylistProjectionReader projections,
    TrackMatchDecisionEngine decisionEngine,
    allstarr.Core.Protocols.IBackendLibraryAccessResolver libraryAccess)
{
    private static readonly HashSet<string> GenericProviders =
        new(StringComparer.OrdinalIgnoreCase) { "ext", "external", "unknown", "legacy" };

    public async Task<PlaylistRematchPreview> PreviewAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken = default,
        Guid? playlistLinkId = null,
        bool includePending = false)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var links = await db.PlaylistLinks.AsNoTracking()
            .Where(item => item.OwnerUserId == ownerUserId &&
                           (playlistLinkId == null || item.Id == playlistLinkId))
            .OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var byLink = await projections.ReadByLinkIdsAsync(
            ownerUserId, links.Select(item => item.Id).ToArray(), cancellationToken);
        links = links.Where(item => byLink.ContainsKey(item.Id)).ToList();
        if (links.Count == 0)
            return Empty();

        var rows = links.SelectMany(link => byLink[link.Id].Entries.Select(entry =>
            new PreviewRow(link, entry))).ToArray();
        var externalIds = rows.Select(item => item.Entry.ExternalSnapshotId).Distinct().ToArray();
        var stored = await ReadStoredAsync(db, ownerUserId, externalIds, byLink, cancellationToken);
        var (latest, overrides) = (stored.Latest, stored.Overrides);
        var access = await libraryAccess.ResolveUserAsync(ownerUserId, cancellationToken);
        var libraryTracks = await LibraryTrackAccess.Query(db, access)
            .ToListAsync(cancellationToken);
        // Preparing the library is most of the work, and playlists of one media server all compare with the same one.
        var serverRevisions = links.Select(item => item.TargetBackendInstanceId).Distinct().ToDictionary(
            server => server,
            server => decisionEngine.PrepareCandidates(libraryTracks
                .Where(track => track.BackendInstanceId == server)
                .Select(LocalCopyPreference.ToCandidate)).Revision);
        var libraryRevisions = links.ToDictionary(item => item.Id, item => serverRevisions[item.TargetBackendInstanceId]);
        var chosen = Choose(rows, stored, byLink, libraryRevisions, includePending, cancellationToken);
        var targetIds = chosen.Targets.Select(item => item.ExternalSnapshotId).ToHashSet();

        var scopeFingerprint = CanonicalCatalogKeys.Hash(string.Join('\n', links.Select(link =>
                $"link:{link.Id:N}:{link.Revision}:{byLink[link.Id].SnapshotId:N}:{byLink[link.Id].SnapshotVersion}")
            .Concat(links.Select(link => $"library:{link.Id:N}:{libraryRevisions[link.Id]}"))));
        var publishedBySong = stored.PublishedByLink.ToLookup(item => item.Key.ExternalSnapshotId);
        var confirmationId = CanonicalCatalogKeys.Hash(string.Join('\n', new[] { scopeFingerprint }
            .Concat(externalIds.Order().Select(id =>
                $"row:{id:N}:{latest.GetValueOrDefault(id)?.DecisionVersion ?? 0}:" +
                $"{latest.GetValueOrDefault(id)?.Revision ?? 0}:" +
                $"{overrides.GetValueOrDefault(id)?.Revision ?? 0}:{targetIds.Contains(id)}:" +
                string.Join(',', publishedBySong[id]
                    .OrderBy(item => item.Key.LinkId)
                    .SelectMany(item => item.Value.OrderBy(value => value)))))));
        var conflictingIds = chosen.ContextConflicts
            .Concat(latest.Where(item => item.Value.State == TrackMatchState.Ambiguous).Select(item => item.Key))
            .ToHashSet();

        return new(
            confirmationId,
            scopeFingerprint,
            links.Count,
            libraryTracks.Select(item => new { item.BackendInstanceId, item.BackendLibraryId })
                .Distinct().Count(),
            rows.Length,
            rows.Count(item => item.Entry.RouteKind == "local"),
            rows.Count(item => item.Entry.RouteKind == "external" && IsExactProvider(item.Entry.RouteProviderId)),
            rows.Count(item => item.Entry.RouteKind == "external" && !IsExactProvider(item.Entry.RouteProviderId)),
            rows.Count(item => item.Entry.RouteKind == "unmatched"),
            rows.Count(item => overrides.ContainsKey(item.Entry.ExternalSnapshotId)),
            rows.Count(item => chosen.Stale.Contains(item.Entry.ExternalSnapshotId)),
            rows.Count(item => conflictingIds.Contains(item.Entry.ExternalSnapshotId)),
            rows.Count(item => targetIds.Contains(item.Entry.ExternalSnapshotId)),
            chosen.Targets.Count,
            chosen.Targets);
    }

    // What is saved about the playlists' songs: their latest match, a person's choice, and the match each playlist shows.
    private static async Task<StoredRows> ReadStoredAsync(AllstarrDbContext db, Guid ownerUserId, Guid[] externalIds,
        IReadOnlyDictionary<Guid, DurablePlaylistProjection> byLink, CancellationToken cancellationToken)
    {
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => externalIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var latest = await PlaylistMatchReads.WithoutCandidates(LatestDecisions(db.TrackMatches.AsNoTracking()
                .Where(item => externalIds.Contains(item.ExternalSnapshotId))))
            .ToDictionaryAsync(item => item.ExternalSnapshotId, cancellationToken);
        var overrideRecords = await ManualTrackOverrides.LoadAsync(
            db, ownerUserId, snapshots.Values.ToArray(), cancellationToken);
        var overrides = ManualTrackOverrides.Index(snapshots.Values, overrideRecords, ownerUserId)
            .Where(item => item.Value.Effective != null).ToDictionary(item => item.Key, item => item.Value.Effective!);
        var snapshotLinks = byLink.ToDictionary(item => item.Value.SnapshotId, item => item.Key);
        var publishedRows = await db.PlaylistSourceEntries.AsNoTracking()
            .Where(item => snapshotLinks.Keys.Contains(item.PlaylistSourceSnapshotId))
            .Select(item => new
            {
                item.PlaylistSourceSnapshotId,
                item.ExternalMetadataSnapshotId,
                item.PublishedTrackMatchId
            })
            .ToListAsync(cancellationToken);
        var publishedByLink = publishedRows.GroupBy(item => (
                LinkId: snapshotLinks[item.PlaylistSourceSnapshotId],
                item.ExternalMetadataSnapshotId))
            .ToDictionary(group => group.Key, group => group
                .Select(item => item.PublishedTrackMatchId)
                .ToHashSet());
        return new(snapshots, latest, overrides, publishedByLink);
    }

    // The songs whose match was made for something that changed since, or isn't what their playlist shows. A person's choice
    // stands, and a song two playlists ask different things of can't be matched for both.
    private static ChosenRows Choose(PreviewRow[] rows, StoredRows stored, IReadOnlyDictionary<Guid, DurablePlaylistProjection> byLink,
        Dictionary<Guid, long> libraryRevisions, bool includePending, CancellationToken cancellationToken)
    {
        var contextConflicts = rows
            .GroupBy(item => item.Entry.ExternalSnapshotId)
            .Where(group => group.Select(item => new
            {
                item.Link.Id,
                item.Link.PolicyVersion,
                item.Link.TargetBackendInstanceId
            }).Distinct().Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();
        var staleIds = new HashSet<Guid>();
        var targets = new List<PlaylistRematchTarget>();
        foreach (var group in rows.GroupBy(item => item.Entry.ExternalSnapshotId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = group.First();
            if (!stored.Snapshots.TryGetValue(group.Key, out var snapshot))
                continue;
            stored.Latest.TryGetValue(group.Key, out var decision);
            var stale = decision != null &&
                (decision.SourceSnapshotVersion != snapshot.SnapshotVersion ||
                 decision.LibraryIndexRevision != libraryRevisions[row.Link.Id] ||
                 decision.MatcherVersion != TrackMatchDecisionEngine.AlgorithmVersion ||
                 decision.PolicyVersion != row.Link.PolicyVersion);
            if (stale) staleIds.Add(group.Key);
            var genericProviderIdentity = !includePending && group.Any(item =>
                item.Entry.RouteKind == "external" && !IsExactProvider(item.Entry.RouteProviderId));
            var publicationOutdated = decision != null && group.Any(item =>
                !stored.PublishedByLink.TryGetValue((item.Link.Id, group.Key), out var published) ||
                published.Any(id => id != decision.Id));
            var pending = decision?.State is TrackMatchState.Unresolved or TrackMatchState.Suggested or TrackMatchState.Ambiguous;
            if (stored.Overrides.ContainsKey(group.Key) || contextConflicts.Contains(group.Key) ||
                decision != null && !stale && !genericProviderIdentity && !publicationOutdated && !(includePending && pending))
                continue;
            targets.Add(new(
                group.Key,
                snapshot.SnapshotVersion,
                decision?.DecisionVersion ?? 0,
                decision == null || stale || genericProviderIdentity || includePending && pending,
                row.Link.Id,
                row.Link.Revision,
                byLink[row.Link.Id].SnapshotId,
                row.Link.PolicyVersion,
                row.Link.TargetBackendInstanceId,
                row.Link.TargetProtocol));
        }
        return new(targets, staleIds, contextConflicts);
    }

    private static PlaylistRematchPreview Empty()
    {
        var fingerprint = CanonicalCatalogKeys.Hash("no-linked-playlists");
        return new(fingerprint, fingerprint, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);
    }

    private static bool IsExactProvider(string? providerId) =>
        !string.IsNullOrWhiteSpace(providerId) && !GenericProviders.Contains(providerId);

    private static IQueryable<TrackMatchRecord> LatestDecisions(IQueryable<TrackMatchRecord> decisions)
    {
        var versions = decisions.GroupBy(item => item.ExternalSnapshotId).Select(group => new
        {
            ExternalSnapshotId = group.Key,
            DecisionVersion = group.Max(item => item.DecisionVersion)
        });
        return from decision in decisions
               join version in versions
                   on new { decision.ExternalSnapshotId, decision.DecisionVersion }
                   equals new { version.ExternalSnapshotId, version.DecisionVersion }
               select decision;
    }

    private sealed record PreviewRow(
        PlaylistLinkRecord Link,
        DurablePlaylistEntryProjection Entry);

    private sealed record StoredRows(
        Dictionary<Guid, ExternalMetadataSnapshotRecord> Snapshots,
        Dictionary<Guid, TrackMatchRecord> Latest,
        Dictionary<Guid, ManualTrackOverrideRecord> Overrides,
        Dictionary<(Guid LinkId, Guid ExternalSnapshotId), HashSet<Guid?>> PublishedByLink);

    private sealed record ChosenRows(List<PlaylistRematchTarget> Targets, HashSet<Guid> Stale, HashSet<Guid> ContextConflicts);
}

public sealed record PlaylistRematchJobPayload(
    string ConfirmationId,
    string ScopeFingerprint,
    IReadOnlyList<PlaylistRematchTarget>? ApprovedTargets = null,
    Guid? PlaylistLinkId = null,
    string Scope = TrackRematchScopes.Playlist,
    bool RefreshPending = false,
    Guid? RequestedSnapshotId = null);

public sealed class PlaylistRematchJobHandler(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    PlaylistRematchService rematches,
    ITrackMatchRepository trackMatches,
    PlaylistOrchestrationService orchestration,
    IPlatformClock clock)
{
    public async Task<DurableJobCompletion> ExecuteAsync(
        DurableJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        PlaylistRematchJobPayload? payload;
        try { payload = context.Claim.Payload.Deserialize<PlaylistRematchJobPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload == null || !context.Claim.OwnerUserId.HasValue ||
            (payload.RefreshPending
                ? !payload.PlaylistLinkId.HasValue || payload.PlaylistLinkId == Guid.Empty
                : payload.ConfirmationId is not { Length: 64 } ||
                  payload.ScopeFingerprint is not { Length: 64 } ||
                  !IsHex(payload.ConfirmationId) || !IsHex(payload.ScopeFingerprint)))
            return DurableJobCompletion.Failure("playlist_rematch_payload_invalid", "The rematch payload is invalid.");

        var preview = await rematches.PreviewAsync(
            context.Claim.OwnerUserId.Value, cancellationToken, payload.PlaylistLinkId, payload.RefreshPending);
        if (!payload.RefreshPending && !preview.ScopeFingerprint.Equals(payload.ScopeFingerprint, StringComparison.Ordinal))
            return DurableJobCompletion.Failure(
                "playlist_rematch_scope_changed", "A playlist or library changed. Review the rematch preview again.");
        if (!payload.RefreshPending && context.Claim.AttemptNumber == 1 &&
            !preview.ConfirmationId.Equals(payload.ConfirmationId, StringComparison.Ordinal))
            return DurableJobCompletion.Failure(
                "playlist_rematch_preview_changed", "The match state changed. Review the rematch preview again.");
        var approvedTargets = payload.RefreshPending ? preview.Targets : payload.ApprovedTargets ?? preview.Targets;

        var runtime = await LoadRuntimeAsync(context, cancellationToken);
        var started = Stopwatch.GetTimestamp();
        var completed = 0;
        var failures = 0;
        var localLibraryFailures = 0;
        foreach (var chunk in preview.Targets.Chunk(50))
        {
            var eligible = await EligibleTargetsAsync(
                context.Claim.OwnerUserId.Value, chunk, cancellationToken);
            var audits = new System.Collections.Concurrent.ConcurrentBag<AuditEventRecord>();
            await Parallel.ForEachAsync(chunk, new ParallelOptions
            {
                MaxDegreeOfParallelism = 3,
                CancellationToken = cancellationToken
            }, async (target, token) =>
            {
                if (!eligible.Contains(target.ExternalSnapshotId))
                {
                    audits.Add(Audit(context, target.ExternalSnapshotId, "skipped_revision_conflict", null));
                    Interlocked.Increment(ref completed);
                    return;
                }
                if (!target.RequiresDecision)
                {
                    audits.Add(Audit(context, target.ExternalSnapshotId, "republished", target.DecisionVersion));
                    Interlocked.Increment(ref completed);
                    return;
                }
                var execution = CreateExecution(context, runtime, target.TargetProtocol, target.BackendInstanceId, token);
                var result = await trackMatches.RematchSnapshotAsync(execution, target.ExternalSnapshotId,
                    context.Claim.CorrelationId, target.PolicyVersion, token);
                audits.Add(Audit(context, target.ExternalSnapshotId,
                    result.Succeeded ? "rematched"
                        : result.Failure == TrackMatchCommandFailure.LocalLibraryUnavailable
                            ? "retry_local_library_unavailable"
                            : $"skipped_{result.Failure.ToString().ToLowerInvariant()}",
                    result.Succeeded ? result.DecisionVersion : null));
                if (!result.Succeeded) Interlocked.Increment(ref failures);
                if (result.Failure == TrackMatchCommandFailure.LocalLibraryUnavailable)
                    Interlocked.Increment(ref localLibraryFailures);
                Interlocked.Increment(ref completed);
            });
            await SaveAuditsAsync(audits.ToArray(), cancellationToken);
            await context.ReportProgressAsync(new(
                TrackRematchJobHandler.Type,
                $"Reviewed {completed} of {preview.Targets.Count} stale tracks.",
                completed,
                preview.Targets.Count,
                ThroughputPerSecond: completed / Math.Max(Stopwatch.GetElapsedTime(started).TotalSeconds, .001)),
                cancellationToken);
        }
        if (localLibraryFailures > 0)
            return DurableJobCompletion.Retry(
                "playlist_rematch_local_library_unavailable",
                $"{localLibraryFailures} local matches were kept while the library is unavailable and will be retried.",
                TimeSpan.FromMinutes(1));
        var current = await rematches.PreviewAsync(
            context.Claim.OwnerUserId.Value, cancellationToken, payload.PlaylistLinkId, payload.RefreshPending);
        if (payload.RefreshPending && !current.ScopeFingerprint.Equals(preview.ScopeFingerprint, StringComparison.Ordinal))
            return DurableJobCompletion.Retry("playlist_refresh_changed", "The refreshed playlist changed and will be reviewed again.", TimeSpan.Zero);
        if (!payload.RefreshPending && !current.ScopeFingerprint.Equals(payload.ScopeFingerprint, StringComparison.Ordinal))
            return DurableJobCompletion.Failure(
                "playlist_rematch_scope_changed", "A playlist or library changed. Review the rematch preview again.");
        foreach (var publication in approvedTargets.GroupBy(item => new
        {
            item.PlaylistLinkId,
            item.PlaylistLinkRevision,
            item.PlaylistSourceSnapshotId,
            item.BackendInstanceId,
            item.TargetProtocol
        }))
        {
            var execution = CreateExecution(
                context, runtime, publication.Key.TargetProtocol, publication.Key.BackendInstanceId,
                cancellationToken);
            await orchestration.PublishExistingDecisionsAsync(
                execution,
                publication.Key.PlaylistLinkId,
                publication.Key.PlaylistLinkRevision,
                publication.Key.PlaylistSourceSnapshotId,
                publication.Select(item => item.ExternalSnapshotId).Distinct().ToArray(),
                cancellationToken);
        }
        return failures == 0
            ? DurableJobCompletion.Success()
            : DurableJobCompletion.Failure(
                "playlist_rematch_rows_failed",
                $"{failures} track decisions could not be rematched. Review the operation details before retrying.");
    }

    private async Task<HashSet<Guid>> EligibleTargetsAsync(
        Guid ownerUserId,
        IReadOnlyCollection<PlaylistRematchTarget> targets,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linkIds = targets.Select(item => item.PlaylistLinkId).Distinct().ToArray();
        var snapshotIds = targets.Select(item => item.ExternalSnapshotId).ToArray();
        var links = await db.PlaylistLinks.AsNoTracking()
            .Where(item => linkIds.Contains(item.Id) && item.OwnerUserId == ownerUserId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => snapshotIds.Contains(item.Id) && item.OwnerUserId == ownerUserId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var protectedIds = await ManualTrackOverrides.ProtectedSnapshotIdsAsync(
            db, snapshotIds, cancellationToken);
        var versions = await db.TrackMatches.AsNoTracking()
            .Where(item => snapshotIds.Contains(item.ExternalSnapshotId))
            .GroupBy(item => item.ExternalSnapshotId)
            .ToDictionaryAsync(group => group.Key, group => group.Max(item => item.DecisionVersion), cancellationToken);
        return targets.Where(target =>
                links.GetValueOrDefault(target.PlaylistLinkId)?.Revision == target.PlaylistLinkRevision &&
                snapshots.GetValueOrDefault(target.ExternalSnapshotId)?.SnapshotVersion == target.SnapshotVersion &&
                !protectedIds.Contains(target.ExternalSnapshotId) &&
                versions.GetValueOrDefault(target.ExternalSnapshotId) == target.DecisionVersion)
            .Select(item => item.ExternalSnapshotId)
            .ToHashSet();
    }

    private async Task<RuntimeIdentity> LoadRuntimeAsync(
        DurableJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var ownerUserId = context.Claim.OwnerUserId!.Value;
        var user = await db.Users.AsNoTracking().SingleAsync(item =>
            item.Id == ownerUserId && item.Enabled, cancellationToken);
        return new(user.BackendType, user.BackendInstanceId, user.BackendPrincipalId,
            user.DisplayName, user.IsAdmin);
    }

    private ProtocolExecutionContext CreateExecution(
        DurableJobExecutionContext context,
        RuntimeIdentity runtime,
        string targetProtocol,
        string backendInstanceId,
        CancellationToken cancellationToken)
    {
        var ownerUserId = context.Claim.OwnerUserId!.Value;
        var protocol = targetProtocol == "jellyfin" ? ProtocolKind.Jellyfin : ProtocolKind.Subsonic;
        var backendType = protocol.ToString().ToLowerInvariant();
        if (runtime.BackendType != backendType || runtime.BackendInstanceId != backendInstanceId)
            throw new UnauthorizedAccessException("The target backend identity is unavailable.");
        return new(
            protocol,
            backendInstanceId,
            runtime.BackendPrincipalId,
            new AllstarrPrincipal(ownerUserId, backendType, backendInstanceId,
                runtime.BackendPrincipalId, runtime.DisplayName, runtime.IsAdministrator),
            context.Claim.CorrelationId,
            clock.UtcNow.AddMinutes(2),
            cancellationToken);
    }

    private AuditEventRecord Audit(
        DurableJobExecutionContext context,
        Guid snapshotId,
        string outcome,
        int? decisionVersion) => new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = context.Claim.OwnerUserId,
            Category = "playlist-rematch",
            Action = "track.review",
            Outcome = outcome,
            CorrelationId = context.Claim.CorrelationId,
            DetailsJson = JsonSerializer.Serialize(new
            {
                row = Convert.ToHexString(SHA256.HashData(snapshotId.ToByteArray()).AsSpan(0, 12)).ToLowerInvariant(),
                decisionVersion
            }),
            CreatedAt = clock.UtcNow
        };

    private static bool IsHex(string value) =>
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task SaveAuditsAsync(
        IReadOnlyCollection<AuditEventRecord> audits,
        CancellationToken cancellationToken)
    {
        if (audits.Count == 0) return;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        db.AuditEvents.AddRange(audits);
        await db.SaveChangesAsync(cancellationToken);
    }

    private sealed record RuntimeIdentity(
        string BackendType,
        string BackendInstanceId,
        string BackendPrincipalId,
        string DisplayName,
        bool IsAdministrator);
}
