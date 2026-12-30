using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Providers.Extensions;
using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Providers.Spotify;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Services.Admin;

internal sealed record DashboardActivityRequest(Guid UserId, bool IsAdministrator, bool Everyone, int Limit,
    DateTimeOffset? Before, Guid? BeforeId, bool Home);

// Reads one page of the event log, or the current activity on Home. Each kind of event is read newest first and turned
// into rows; the rows are then merged by time. One reader answers one request.
internal sealed class DashboardActivityReader(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    ITrackMatchRepository trackMatches,
    IEffectiveProviderPolicyResolver? effectivePolicies,
    IProtocolProviderGateway? providerGateway,
    DashboardActivityRequest request,
    CancellationToken cancellationToken)
{
    private readonly int _scanLimit = request.Home ? request.Limit + 1 : Math.Min(500, request.Limit * 5);
    private readonly List<(string Step, long At)> _timings = [("start", Stopwatch.GetTimestamp())];
    private readonly List<AdminUiActivityItem> _rows = [];
    private Dictionary<Guid, ProviderAccountRecord> _accounts = [];
    private Dictionary<Guid, DurableJobRecord> _jobs = [];
    private IReadOnlyDictionary<Guid, ActivityJobDisplay> _jobDisplays = new Dictionary<Guid, ActivityJobDisplay>();

    public string Timing => string.Join(", ",
        _timings.Skip(1).Select((item, index) => $"{item.Step} {(int)Stopwatch.GetElapsedTime(_timings[index].At, item.At).TotalMilliseconds} ms"));

    public async Task<AdminUiActivityPage> ReadAsync()
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        _accounts = await context.ProviderAccounts.AsNoTracking()
            .Where(item => request.IsAdministrator || item.OwnerUserId == request.UserId || item.OwnerUserId == null)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        Mark("accounts");
        var jobs = await ReadJobsAsync(context);
        Mark("jobs");
        var playlists = await ReadPlaylistRunsAsync(context);
        Mark("playlists");
        var matches = await trackMatches.GetActivityDataAsync(
            new TrackMatchActor(request.UserId, request.Everyone),
            request.Before,
            request.BeforeId,
            _scanLimit,
            cancellationToken);
        Mark("matches");
        var audits = await ReadAuditsAsync(context);
        Mark("audits");
        var extensionLogs = await ReadExtensionLogsAsync(context);
        Mark("extension logs");
        var downloadArtifacts = await context.ProviderDownloadArtifacts.AsNoTracking()
            .Where(item => (request.Everyone || item.OwnerUserId == request.UserId) &&
                (!request.Before.HasValue || item.VerifiedAt < request.Before.Value ||
                (item.VerifiedAt == request.Before.Value && request.BeforeId.HasValue && item.Id.CompareTo(request.BeforeId.Value) < 0)))
            .OrderByDescending(item => item.VerifiedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit)
            .ToListAsync(cancellationToken);
        Mark("downloads");
        await ReadRelatedJobsAsync(context, jobs, playlists.Runs, audits, downloadArtifacts);
        var downloadNames = await ReadDownloadNamesAsync(context, downloadArtifacts);
        Mark("download names");

        _rows.AddRange(jobs.Select(JobRow));
        Mark("job rows");
        _rows.AddRange(playlists.Runs.Select(item => PlaylistRow(item, playlists)));
        Mark("playlist rows");
        await AddMatchRowsAsync(matches);
        _rows.AddRange(audits.Where(ShowAudit).Select(AuditRow));
        Mark("audit rows");
        _rows.AddRange(extensionLogs.Select(ExtensionRow));
        Mark("extension rows");
        _rows.AddRange(downloadArtifacts.Select(item => DownloadRow(item, downloadNames.GetValueOrDefault(item.Id))));
        Mark("download rows");

        var ordered = CurrentRows().OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id).Take(request.Limit + 1).ToArray();
        var items = await NameActorsAsync(context, ordered);
        Mark("assembly");
        return new AdminUiActivityPage(
            items,
            ordered.Length > request.Limit || jobs.Count == _scanLimit ||
                playlists.Runs.Count == _scanLimit || matches.Decisions.Count == _scanLimit || audits.Count == _scanLimit ||
                extensionLogs.Count == _scanLimit || downloadArtifacts.Count == _scanLimit,
            items.LastOrDefault()?.OccurredAt,
            items.LastOrDefault()?.Id);
    }

    private void Mark(string step) => _timings.Add((step, Stopwatch.GetTimestamp()));

    private async Task<List<DurableJobRecord>> ReadJobsAsync(AllstarrDbContext context)
    {
        // The owner is compared through a default so SQLite walks the newest-first index and stops at the limit,
        // instead of reading every row of a listener with a long history and sorting them all.
        var jobSource = request.Home
            ? context.Jobs.FromSqlRaw(HomeActivityPolicy.JobQuery).AsNoTracking()
            : ActivityJobPresentation.HistoryJobs(context.Jobs.AsNoTracking());
        jobSource = request.Home ? jobSource.Where(item => item.OwnerUserId == request.UserId)
            : jobSource.Where(item => request.Everyone || (item.OwnerUserId ?? Guid.Empty) == request.UserId);
        if (request.Home)
            jobSource = jobSource.Where(item => (item.Type != TrackRematchJobHandler.Type ||
                item.State != DurableJobState.RetryScheduled || item.LastAttemptOutcome != "deferred" ||
                item.LastErrorCode != null && item.LastErrorCode != "track_rematch_batch_pending") &&
                // Work waiting for a busy MusicBrainz or Last.fm is not news; a long outage turns into retries that are.
                (item.State != DurableJobState.RetryScheduled || item.LastAttemptOutcome != "deferred" ||
                 item.LastErrorCode != BusySourceWait.Code));
        return await jobSource
            .Where(item => !request.Before.HasValue || item.UpdatedAt < request.Before.Value ||
                (item.UpdatedAt == request.Before.Value && request.BeforeId.HasValue && item.Id.CompareTo(request.BeforeId.Value) < 0))
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit)
            .ToListAsync(cancellationToken);
    }

    private sealed record PlaylistRuns(
        List<PlaylistSyncRunRecord> Runs,
        Dictionary<Guid, PlaylistLinkRecord> Links,
        Dictionary<(Guid OwnerUserId, Guid PlaylistLinkId), PlaylistSourceSnapshotRecord> Snapshots);

    private async Task<PlaylistRuns> ReadPlaylistRunsAsync(AllstarrDbContext context)
    {
        var runs = await context.PlaylistSyncRuns.AsNoTracking()
            .Where(item => !request.Home || item.State != PlaylistSyncState.Pending)
            .Where(item => (request.Everyone || item.OwnerUserId == request.UserId) &&
                (!request.Before.HasValue || (item.CompletedAt ?? item.StartedAt) < request.Before.Value ||
                ((item.CompletedAt ?? item.StartedAt) == request.Before.Value && request.BeforeId.HasValue && item.Id.CompareTo(request.BeforeId.Value) < 0)))
            .OrderByDescending(item => item.CompletedAt ?? item.StartedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit)
            .ToListAsync(cancellationToken);
        if (runs.Count == 0) return new(runs, [], []);
        var linkIds = runs.Select(item => item.PlaylistLinkId).Distinct().ToArray();
        var links = await context.PlaylistLinks.AsNoTracking()
            .Where(item => linkIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var snapshots = (await context.PlaylistSourceSnapshots.AsNoTracking()
            .Where(item =>
                linkIds.Contains(item.PlaylistLinkId) &&
                item.PublishedAt.HasValue && context.PlaylistLinks.Any(link => link.Id == item.PlaylistLinkId && link.OwnerUserId == item.OwnerUserId))
            .GroupBy(item => new { item.OwnerUserId, item.PlaylistLinkId })
            .Select(group => group.OrderByDescending(item => item.SnapshotVersion)
                .ThenByDescending(item => item.RetrievedAt).First())
            .ToListAsync(cancellationToken))
            .ToDictionary(item => (item.OwnerUserId, item.PlaylistLinkId));
        return new(runs, links, snapshots);
    }

    private async Task<List<AuditEventRecord>> ReadAuditsAsync(AllstarrDbContext context)
    {
        var auditSource = request.Home
            ? context.AuditEvents.FromSqlRaw(HomeActivityPolicy.AuditQuery).AsNoTracking()
            : ActivityJobPresentation.HistoryAudits(context);
        auditSource = request.Home ? auditSource.Where(item => item.ActorUserId == request.UserId)
            : auditSource.Where(item => request.Everyone || (item.ActorUserId ?? Guid.Empty) == request.UserId);
        var audits = await auditSource
            .Where(item => item.Category != PlaybackStartTimingStore.Category)
            // Earlier versions wrote one event per indexed song, which would fill every page.
            .Where(item => !(item.Category == "library-index" && (item.Action == "track.create" || item.Action == "track.update")) &&
                !(item.Category == "track-identity" &&
                  (item.Action == "canonical-recording.create" || item.Action == "canonical-recording.enrich")))
            .Where(item => !request.Before.HasValue || item.CreatedAt < request.Before.Value ||
                (item.CreatedAt == request.Before.Value && request.BeforeId.HasValue && item.Id.CompareTo(request.BeforeId.Value) < 0))
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit)
            .ToListAsync(cancellationToken);
        if (!request.IsAdministrator || request.Everyone) return audits;

        // An import made by itself on a Subsonic server has no administrator to belong to, and neither has an update an
        // extension made by itself; every administrator sees them.
        var householdEvents = await context.AuditEvents.AsNoTracking()
            .Where(item => item.ActorUserId == null &&
                (item.Category == "configuration-migration" && item.Action == "legacy-env.apply" ||
                 item.Category == ExtensionControlPlaneService.UpdateActivityCategory) &&
                (!request.Before.HasValue || item.CreatedAt < request.Before.Value ||
                 (item.CreatedAt == request.Before.Value && request.BeforeId.HasValue && item.Id.CompareTo(request.BeforeId.Value) < 0)))
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit)
            .ToListAsync(cancellationToken);
        if (householdEvents.Count == 0) return audits;
        return audits.Concat(householdEvents).OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit).ToList();
    }

    // Only the index by extension keeps these in time order, so the newest are read per extension and merged; reading all
    // extensions at once walks the whole table.
    private async Task<List<ExtensionLogRecord>> ReadExtensionLogsAsync(AllstarrDbContext context)
    {
        if (!request.Everyone) return [];
        var newest = new List<ExtensionLogRecord>();
        foreach (var extensionId in await context.ExtensionPackages.Select(item => item.ExtensionId).Distinct().ToArrayAsync(cancellationToken))
            newest.AddRange(await context.ExtensionLogs.AsNoTracking()
                .Where(item => item.ExtensionId == extensionId && (!request.Before.HasValue || item.CreatedAt < request.Before.Value ||
                    (item.CreatedAt == request.Before.Value && request.BeforeId.HasValue && item.Id.CompareTo(request.BeforeId.Value) < 0)))
                .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
                .Take(_scanLimit)
                .ToListAsync(cancellationToken));
        return newest.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).Take(_scanLimit).ToList();
    }

    // The jobs that audit events, downloads and playlist runs belong to, so their rows can be named after them.
    private async Task ReadRelatedJobsAsync(AllstarrDbContext context, List<DurableJobRecord> jobs, List<PlaylistSyncRunRecord> playlistRuns,
        List<AuditEventRecord> audits, List<ProviderDownloadArtifactEntity> downloadArtifacts)
    {
        var auditJobIds = audits.Select(ActivityRows.JobReference).OfType<Guid>();
        var knownJobIds = jobs.Select(item => item.Id).ToHashSet();
        var relatedIds = auditJobIds.Concat(downloadArtifacts.Select(item => item.DurableJobId)).Concat(playlistRuns.Select(item => item.JobId).OfType<Guid>())
            .Where(id => !knownJobIds.Contains(id)).Distinct().ToArray();
        var relatedJobs = relatedIds.Length == 0 ? [] : await context.Jobs.AsNoTracking()
            .Where(item => relatedIds.Contains(item.Id) && (request.Everyone || item.OwnerUserId == request.UserId))
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id)
            .Take(_scanLimit * 3).ToArrayAsync(cancellationToken);
        _jobs = jobs.Concat(relatedJobs).ToDictionary(item => item.Id);
        Mark("related jobs");
        _jobDisplays = await ActivityJobPresentation.ResolveAsync(context, _jobs.Values.ToArray(), cancellationToken, request.IsAdministrator);
        Mark("job names");
    }

    private async Task<Dictionary<Guid, (string? Title, string? Artist)>> ReadDownloadNamesAsync(
        AllstarrDbContext context, List<ProviderDownloadArtifactEntity> downloadArtifacts)
    {
        var artifactAccountIds = downloadArtifacts.Select(item => item.ProviderAccountId).OfType<Guid>().Distinct().ToArray();
        var artifactProviderIds = downloadArtifacts.Select(item => item.ProviderId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var artifactExternalIds = downloadArtifacts.Select(item => item.SourceExternalTrackId).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var downloadMappings = artifactAccountIds.Length == 0 || artifactExternalIds.Length == 0
            ? []
            : await context.DownloadedSongMappings.AsNoTracking()
                .Where(item => item.ProviderAccountId.HasValue && artifactAccountIds.Contains(item.ProviderAccountId.Value) &&
                    artifactProviderIds.Contains(item.ProviderId) && artifactExternalIds.Contains(item.ExternalId))
                .ToArrayAsync(cancellationToken);
        Mark("download mappings");
        var names = new Dictionary<Guid, (string? Title, string? Artist)>();
        foreach (var artifact in downloadArtifacts)
        {
            if (artifact.ProviderAccountId is not { } accountId || artifact.SourceExternalTrackId is not { } externalId ||
                !_accounts.TryGetValue(accountId, out var account) ||
                account.OwnerUserId is { } accountOwner && accountOwner != artifact.OwnerUserId ||
                artifact.SourceAccountRevision is { } sourceRevision && sourceRevision != account.Revision) continue;
            var mapping = downloadMappings.FirstOrDefault(item => item.ProviderAccountId == accountId &&
                item.ProviderId.Equals(artifact.ProviderId, StringComparison.OrdinalIgnoreCase) && item.ExternalId == externalId);
            if (mapping != null)
                names[artifact.Id] = (ActivityPresentation.SafeText(mapping.Title, 500), ActivityPresentation.SafeText(mapping.Artist, 500));
        }
        return names;
    }

    private AdminUiActivityItem JobRow(DurableJobRecord item)
    {
        var display = _jobDisplays[item.Id];
        var providerAccount = item.ProviderAccountId.HasValue && _accounts.TryGetValue(item.ProviderAccountId.Value, out var account) &&
            (account.OwnerUserId == null || account.OwnerUserId == item.OwnerUserId) ? account : null;
        return new AdminUiActivityItem(
            item.Id.ToString("N"),
            "job",
            ActivityPresentation.SafeText(providerAccount?.DisplayName) ?? ActivityPresentation.JobSource(item.Type, null),
            display.DisplayName,
            display.ActivityState,
            display.Summary,
            item.UpdatedAt,
            item.CorrelationId,
            display.Severity,
            ProviderId: providerAccount?.ProviderId,
            TargetTitle: display.TargetName,
            ActorUserId: item.OwnerUserId?.ToString("N"),
            JobId: item.Id.ToString("N"),
            Action: item.Type,
            Recovery: display.Recovery,
            ActionHref: display.ActionHref,
            ActionLabel: display.ActionLabel,
            TechnicalDetails: display.TechnicalDetails);
    }

    private AdminUiActivityItem PlaylistRow(PlaylistSyncRunRecord item, PlaylistRuns playlists)
    {
        playlists.Links.TryGetValue(item.PlaylistLinkId, out var link);
        if (link?.OwnerUserId != item.OwnerUserId) link = null;
        playlists.Snapshots.TryGetValue((item.OwnerUserId, item.PlaylistLinkId), out var snapshot);
        var job = item.JobId.HasValue ? _jobs.GetValueOrDefault(item.JobId.Value) : null;
        if (job?.OwnerUserId != item.OwnerUserId) job = null;
        return new AdminUiActivityItem(
            item.Id.ToString("N"),
            "playlist",
            "playlists",
            "Playlist sync",
            item.State.ToString().ToLowerInvariant(),
            item.State switch
            {
                PlaylistSyncState.Succeeded => "Playlist update completed.",
                PlaylistSyncState.PartiallySucceeded => "Some songs could not be updated. Review this sync before trying again.",
                PlaylistSyncState.Conflicted => "The playlist changed during this sync. Review the current playlist before trying again.",
                PlaylistSyncState.Failed => "Playlist update failed. Review the related work for its reason.",
                PlaylistSyncState.Cancelled => "Playlist update cancelled.",
                PlaylistSyncState.Running => "Playlist update is running.",
                _ => "Playlist update is queued."
            },
            item.CompletedAt ?? item.StartedAt,
            Severity: ActivityRows.Severity(item.State.ToString()),
            ActorUserId: item.OwnerUserId.ToString("N"),
            PlaylistLinkId: item.PlaylistLinkId.ToString("N"),
            PlaylistName: link == null ? "Playlist" : ActivityPresentation.SafeText(snapshot?.Name, 500) ?? "Playlist",
            JobId: job?.Id.ToString("N"),
            ActionHref: job == null ? null : $"#/activity?view=jobs&job={job.Id:N}",
            ActionLabel: job == null ? null : "View task",
            TechnicalDetails: new Dictionary<string, string> { ["generation"] = item.Generation.ToString(CultureInfo.InvariantCulture), ["conflictCode"] = ActivityPresentation.SafeText(item.ConflictCode) ?? "none" },
            ArtworkUrl: snapshot?.ArtworkReferenceKey == null || link == null
                ? null
                : PlaylistArtworkUrl(link));
    }

    private static string PlaylistArtworkUrl(PlaylistLinkRecord link) => link.ProviderAccountId.HasValue
        ? $"/api/admin/playlist-sources/{link.ProviderAccountId}/playlists/{Uri.EscapeDataString(link.SourcePlaylistId)}/artwork"
        : $"/api/admin/playlist-sources/public/{Uri.EscapeDataString(link.SourceProviderId)}/playlists/{Uri.EscapeDataString(link.SourcePlaylistId)}/artwork";

    private async Task AddMatchRowsAsync(TrackMatchActivityData matches)
    {
        var snapshots = matches.Snapshots.ToDictionary(item => item.Id);
        var identitiesById = matches.ProviderIdentities.ToDictionary(item => item.Id);
        var identitiesByHash = matches.ProviderIdentities
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var identitiesByRecording = matches.ProviderIdentities
            .GroupBy(item => item.CanonicalRecordingId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var effectivePolicy = effectivePolicies == null
            ? null
            : await effectivePolicies.ResolveAsync(cancellationToken);
        Mark("policy");
        var routeProviderPriority = providerGateway == null
            ? null
            : ProviderOrder(ProviderCapabilityKind.Streaming)
                .Concat(ProviderOrder(ProviderCapabilityKind.Download))
                .Select(ExternalTrackPlaybackPolicy.Normalize)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        Mark("provider priority");

        IReadOnlyList<string> ProviderOrder(ProviderCapabilityKind capability)
        {
            var available = providerGateway.GetProviderOrder(capability);
            Mark($"{capability.ToString().ToLowerInvariant()} order");
            return effectivePolicy?.ApplyProviderAvailability(capability, available) ?? available;
        }

        var library = new TrackRouteLibrary(matches.LibraryTracks);
        Mark("library projection");
        _rows.AddRange(matches.Decisions.Select(item =>
        {
            snapshots.TryGetValue(item.ExternalSnapshotId, out var snapshot);
            var identity = snapshot?.ProviderTrackIdentityId is { } identityId
                ? identitiesById.GetValueOrDefault(identityId)
                : null;
            identity ??= snapshot == null
                ? null
                : identitiesByHash.GetValueOrDefault(snapshot.ExternalIdHash)?
                    .FirstOrDefault(candidate => IsSourceIdentity(snapshot, candidate));
            var routeCanonicalId = item.CanonicalRecordingId ?? identity?.CanonicalRecordingId;
            var routeIdentities = routeCanonicalId.HasValue &&
                                  identitiesByRecording.TryGetValue(
                                      routeCanonicalId.Value,
                                      out var canonicalIdentities)
                ? canonicalIdentities
                : [];
            return ActivityRows.FromMatch(item, snapshot, identity, routeIdentities, library, routeProviderPriority);
        }));
        Mark("match rows");
    }

    private static bool IsSourceIdentity(
        ExternalMetadataSnapshotRecord snapshot,
        ProviderTrackIdentityRecord identity) =>
        identity.ProviderId.Equals(snapshot.ProviderId, StringComparison.OrdinalIgnoreCase) &&
        (identity.ProviderAccountId == snapshot.ProviderAccountId ||
         identity.Scope == ProviderIdentityScope.Catalog && !identity.ProviderAccountId.HasValue) &&
        identity.ResourceKind == ProviderResourceKind.Track &&
        identity.ExternalIdHash == snapshot.ExternalIdHash;

    private bool ShowAudit(AuditEventRecord item) =>
        ActivityRows.JobReference(item) is not { } jobId || !_jobs.TryGetValue(jobId, out var boundJob) ||
        boundJob.OwnerUserId != item.ActorUserId || ActivityJobPresentation.ShowAuditInHistory(item, boundJob);

    private AdminUiActivityItem AuditRow(AuditEventRecord item)
    {
        var row = ActivityRows.FromAudit(item);
        if (row.JobId is not { } jobText || !Guid.TryParse(jobText, out var jobId) ||
            !_jobs.TryGetValue(jobId, out var boundJob) || boundJob.OwnerUserId != item.ActorUserId ||
            !_jobDisplays.TryGetValue(jobId, out var display))
        {
            var opensHealthSettings = item.Category == "health-check" && item.Action == "configured" && request.IsAdministrator;
            return row with
            {
                JobId = null,
                ActionHref = opensHealthSettings ? "#/settings/health" : row.ActionHref,
                ActionLabel = opensHealthSettings ? "Open Health" : row.ActionLabel
            };
        }
        if (item.Category == "job-attempt") return AttemptRow(item, row, boundJob, display);

        var health = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase);
        var healthResult = health && item.Action == "completed";
        return row with
        {
            Kind = health ? "health" : row.Kind,
            Action = item.Category == "job-progress" && boundJob.Type is TrackRematchJobHandler.Type or LibraryRecordingLinkQueue.JobType
                ? boundJob.Type : row.Action,
            Source = health ? "Health" : row.Source,
            Label = health ? display.DisplayName : row.Label,
            State = healthResult ? display.ActivityState : row.State,
            Detail = healthResult ? display.Summary : row.Detail,
            Severity = healthResult ? display.Severity : row.Severity,
            TargetTitle = health ? display.TargetName : row.TargetTitle,
            Recovery = display.Recovery,
            ActionHref = display.ActionHref,
            ActionLabel = display.ActionLabel,
            TechnicalDetails = display.TechnicalDetails
        };
    }

    private static AdminUiActivityItem AttemptRow(AuditEventRecord item, AdminUiActivityItem row, DurableJobRecord boundJob, ActivityJobDisplay display)
    {
        var attempt = DurableJobHistory.Read(item, boundJob.Id);
        var currentHealth = boundJob.Type == HealthSmokeService.JobType && attempt != null &&
            attempt.AttemptNumber == boundJob.AttemptCount && attempt.Outcome == boundJob.LastAttemptOutcome;
        return row with
        {
            Kind = "job",
            Source = ActivityPresentation.JobSource(boundJob.Type, null),
            Label = display.DisplayName,
            State = currentHealth ? display.ActivityState : row.State,
            Severity = currentHealth ? display.Severity : row.Severity,
            Detail = currentHealth ? display.Summary : AttemptDetail(attempt, display),
            TargetTitle = display.TargetName,
            Action = boundJob.Type,
            Recovery = "Open related work for the current result and retained attempt history.",
            ActionHref = display.ActionHref,
            ActionLabel = display.ActionLabel,
            DurationMilliseconds = attempt?.CompletedAt is { } end && end > attempt.StartedAt
                ? (long)(end - attempt.StartedAt).TotalMilliseconds : null
        };
    }

    private static string AttemptDetail(DurableJobAttemptHistory? attempt, ActivityJobDisplay display)
    {
        var outcome = (attempt?.Outcome is { } state ? ActivityPresentation.NormalizeState(state) : null) switch
        {
            "succeeded" or "success" => "completed",
            "failed" => "failed",
            "cancelled" => "cancelled",
            "deferred" => "waiting for a retry",
            "retry_scheduled" => "retry scheduled",
            "interrupted" => "interrupted",
            _ => "finished"
        };
        var target = display.TargetName ?? display.DisplayName;
        var reason = ActivityPresentation.SafeText(attempt?.ErrorMessage) is { } text ? $" {text}" : string.Empty;
        // A first try that worked needs no attempt number; retries and failures keep it.
        if (attempt?.AttemptNumber == 1 && outcome == "completed") return $"{target}: completed.{reason}";
        var number = attempt == null ? "Attempt" : $"Attempt {attempt.AttemptNumber}";
        return $"{target}: {number.ToLowerInvariant()} {outcome}.{reason}";
    }

    private static AdminUiActivityItem ExtensionRow(ExtensionLogRecord item) =>
        new(
            item.Id.ToString("N"),
            "extension",
            item.ExtensionId,
            ActivityRows.Humanize(item.EventCode),
            item.Level,
            ExtensionControlPlaneService.SanitizeExtensionDiagnostic(item.Message),
            item.CreatedAt,
            item.CorrelationId,
            ActivityRows.Severity(item.Level),
            ProviderId: item.ExtensionId,
            Action: item.EventCode,
            TechnicalDetails: new Dictionary<string, string>
            {
                ["extensionPackageId"] = item.ExtensionPackageId.ToString("N"),
                ["eventCode"] = item.EventCode
            });

    private AdminUiActivityItem DownloadRow(ProviderDownloadArtifactEntity item, (string? Title, string? Artist) name) =>
        new(
            item.Id.ToString("N"),
            "caching",
            item.ProviderId,
            item.State == ProviderDownloadArtifactState.Placed
                ? "Download placed"
                : "Track cached",
            item.State.ToString().ToLowerInvariant(),
            $"{FormatBytes(item.Length)} verified",
            item.PlacedAt ?? item.VerifiedAt,
            item.DurableJobId.ToString("N"),
            ActivityRows.Severity(item.State.ToString()),
            ProviderId: item.ProviderId,
            ActorUserId: item.OwnerUserId?.ToString("N"),
            JobId: _jobs.TryGetValue(item.DurableJobId, out var sourceJob) && sourceJob.OwnerUserId == item.OwnerUserId ? item.DurableJobId.ToString("N") : null,
            SourceTitle: name.Title,
            SourceArtist: name.Artist,
            SourceProviderTrackId: item.ProviderArtifactId,
            BackendItemId: item.ManagedFileId?.ToString("N"),
            Action: item.State == ProviderDownloadArtifactState.Placed
                ? "download-artifact.placed"
                : "download-artifact.verified",
            TechnicalDetails: new Dictionary<string, string>
            {
                ["artifactId"] = item.Id.ToString("N"),
                ["providerArtifactId"] = item.ProviderArtifactId,
                ["durableJobId"] = item.DurableJobId.ToString("N"),
                ["sizeBytes"] = item.Length.ToString(CultureInfo.InvariantCulture),
                ["sha256"] = item.ContentSha256,
                ["mimeType"] = item.MimeType ?? "unknown",
                ["container"] = item.Container ?? "unknown",
                ["codec"] = item.Codec ?? "unknown",
                ["bitrate"] = item.Bitrate?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                ["sampleRate"] = item.SampleRate?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                ["bitDepth"] = item.BitDepth?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                ["channels"] = item.Channels?.ToString(CultureInfo.InvariantCulture) ?? "unknown"
            });

    private static string FormatBytes(long length)
    {
        if (length >= 1024L * 1024L * 1024L) return $"{length / (1024d * 1024d * 1024d):0.##} GiB";
        if (length >= 1024L * 1024L) return $"{length / (1024d * 1024d):0.##} MiB";
        if (length >= 1024L) return $"{length / 1024d:0.##} KiB";
        return $"{length} B";
    }

    private List<AdminUiActivityItem> CurrentRows()
    {
        var rows = _rows.Select(item => item with { State = ActivityPresentation.NormalizeState(item.State) }).ToList();
        var currentRematchStates = rows.Where(item => item.Kind == "job" && item.Action == TrackRematchJobHandler.Type && item.Id == item.JobId)
            .Select(item => (item.Id, item.State, item.OccurredAt)).ToHashSet();
        rows.RemoveAll(item => item.Kind == "job" && item.Action == TrackRematchJobHandler.Type &&
            item.JobId != null && item.Id != item.JobId &&
            currentRematchStates.Contains((item.JobId, item.State, item.OccurredAt)));
        if (!request.Home) return rows;

        var healthResults = new HashSet<string>(StringComparer.Ordinal);
        rows = rows.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id)
            .Where(item => !item.IsRoutine &&
                (!(item.Action == "health.smoke" || item.Label.Equals("Health check", StringComparison.OrdinalIgnoreCase)) ||
                 healthResults.Add(JsonSerializer.Serialize(new[] { item.ActorUserId, item.ProviderId, item.Source, item.Label, item.State, item.Detail }))))
            .ToList();
        // Once a scan has completed, an earlier "waiting for Subsonic access" row is past: Home is for what is current.
        var lastScan = rows.Where(item => item.Action == "scan.completed").Select(item => (DateTimeOffset?)item.OccurredAt).Max();
        if (lastScan is { } scanned)
            rows.RemoveAll(item => item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction &&
                item.OccurredAt < scanned);
        return rows;
    }

    private async Task<AdminUiActivityItem[]> NameActorsAsync(AllstarrDbContext context, AdminUiActivityItem[] ordered)
    {
        var actorIds = ordered.Select(item => Guid.TryParse(item.ActorUserId, out var id) ? id : (Guid?)null)
            .OfType<Guid>().Distinct().ToArray();
        Mark("ordering");
        var actors = await context.Users.AsNoTracking().Where(item => actorIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        Mark("actors");
        return ordered.Take(request.Limit).Select(item =>
        {
            var actor = Guid.TryParse(item.ActorUserId, out var actorId) ? actors.GetValueOrDefault(actorId) : null;
            var library = item.Label == "library.index" || item.Action == "library.index" || item.Kind == "library";
            var jobType = item.Kind == "job" ? item.Action ?? item.Label : item.Label;
            // Library refreshes and health checks run for the whole household, so they are Allstarr's work, not the job owner's.
            var maintenance = library || jobType == HealthSmokeService.JobType;
            return item with
            {
                ActorDisplayName = item.ActorUserId == null ? "Household" : maintenance ? "Allstarr" : ActivityPresentation.UserName(actor?.DisplayName),
                Source = library ? ActivityPresentation.LibraryName(actor?.BackendType) : item.Kind == "job" && item.ProviderId == null
                    ? ActivityPresentation.JobSource(jobType, actor?.BackendType) : item.Source,
                ProviderId = library ? "library" : item.ProviderId
            };
        }).ToArray();
    }
}
