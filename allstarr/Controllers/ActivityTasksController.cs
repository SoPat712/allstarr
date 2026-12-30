using System.Text.Json;
using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/activity/tasks")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class ActivityTasksController(IDbContextFactory<AllstarrDbContext> factory,
    BackgroundTaskActivity? backgroundTasks = null,
    LyricsRefreshSchedule? lyricsRefresh = null, TimeProvider? time = null) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken = default, [FromQuery] string scope = "mine")
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session)
            return Unauthorized(new { error = "Authentication required" });
        if (session.AllstarrUserId == null) return Forbid();
        if (scope is not ("mine" or "everyone")) return BadRequest(new { error = "Unknown activity scope" });
        if (scope == "everyone" && !session.IsAdministrator) return Forbid();
        var everyone = session.IsAdministrator && scope == "everyone";
        var now = (time ?? TimeProvider.System).GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var items = new List<object>();
        var hasMore = await AddPlaylistTasksAsync(items, db, session, everyone, now, cancellationToken);
        if (session.IsAdministrator) await AddServiceTasksAsync(items, db, session, everyone, now, cancellationToken);
        if (everyone) await AddMaintenanceTasksAsync(items, db, now, cancellationToken);
        return Ok(new { items, hasMore });
    }

    // A run that is due but not started yet is due now; a "next" time already past would read as missed.
    private static DateTimeOffset? Upcoming(DateTimeOffset? at, DateTimeOffset now) => at < now ? now : at;

    /// <summary>Returns whether there are more scheduled playlists than the list shows.</summary>
    private static async Task<bool> AddPlaylistTasksAsync(List<object> items, AllstarrDbContext db, AdminAuthSession session,
        bool everyone, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var scheduled = await (from schedule in db.JobSchedules.AsNoTracking()
                               join link in db.PlaylistLinks.AsNoTracking() on schedule.Id equals link.ScheduleId
                               where schedule.JobType == DurableScheduleEngine.PlaylistSyncJobType &&
                                   link.OwnerUserId == schedule.OwnerUserId &&
                                   (everyone || schedule.OwnerUserId == session.AllstarrUserId)
                               orderby schedule.NextRunAt, schedule.Id
                               select new { Schedule = schedule, Link = link }).Take(501).ToArrayAsync(cancellationToken);
        var hasMore = scheduled.Length > 500;
        scheduled = scheduled.Take(500).ToArray();
        var ids = scheduled.Select(x => x.Link.Id).ToArray();
        var owners = scheduled.Select(x => x.Schedule.OwnerUserId).Distinct().ToArray();
        var names = await db.Users.AsNoTracking().Where(x => owners.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.DisplayName, cancellationToken);
        var titles = await db.PlaylistSourceSnapshots.AsNoTracking().Where(x => ids.Contains(x.PlaylistLinkId) && x.PublishedAt != null && db.PlaylistLinks.Any(link => link.Id == x.PlaylistLinkId && link.OwnerUserId == x.OwnerUserId))
            .GroupBy(x => new { x.OwnerUserId, x.PlaylistLinkId }).Select(group => group.OrderByDescending(x => x.SnapshotVersion).First())
            .ToDictionaryAsync(x => (x.OwnerUserId, x.PlaylistLinkId), x => x.Name, cancellationToken);
        var runs = await db.PlaylistSyncRuns.AsNoTracking().Where(x => ids.Contains(x.PlaylistLinkId) && db.PlaylistLinks.Any(link => link.Id == x.PlaylistLinkId && link.OwnerUserId == x.OwnerUserId))
            .GroupBy(x => new { x.OwnerUserId, x.PlaylistLinkId }).Select(group => group.OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id).First())
            .ToDictionaryAsync(x => (x.OwnerUserId, x.PlaylistLinkId), cancellationToken);
        var schedulePrefixes = scheduled.Select(entry => $"schedule:{entry.Schedule.Id:N}:").ToArray();
        var scheduledRuns = await db.Jobs.AsNoTracking()
            .Where(job => job.Type == DurableScheduleEngine.PlaylistSyncJobType && owners.Contains(job.OwnerUserId) &&
                (job.LastAttemptStartedAt != null || job.StartedAt != null) &&
                schedulePrefixes.Contains(job.IdempotencyKey.Substring(0, 42)))
            .GroupBy(job => new { job.OwnerUserId, Prefix = job.IdempotencyKey.Substring(0, 42) })
            .Select(group => group.OrderByDescending(job => job.LastAttemptStartedAt ?? job.StartedAt).ThenByDescending(job => job.Id).First())
            .ToDictionaryAsync(job => (job.OwnerUserId, job.IdempotencyKey[..42]), cancellationToken);
        foreach (var entry in scheduled)
        {
            var schedule = entry.Schedule;
            var link = entry.Link;
            runs.TryGetValue((link.OwnerUserId, link.Id), out var run);
            scheduledRuns.TryGetValue((schedule.OwnerUserId, $"schedule:{schedule.Id:N}:"), out var scheduledRun);
            var scheduledStartedAt = scheduledRun?.LastAttemptStartedAt ?? scheduledRun?.StartedAt;
            var useScheduledRun = scheduledStartedAt.HasValue && (run == null || scheduledStartedAt >= run.StartedAt);
            var lastRunAt = useScheduledRun
                ? scheduledRun!.CompletedAt ?? scheduledRun.LastAttemptCompletedAt ?? scheduledStartedAt
                : run?.CompletedAt ?? run?.StartedAt;
            var enabled = schedule.Enabled && link.Enabled && link.ImportMode == PlaylistImportMode.Linked;
            var running = useScheduledRun ? scheduledRun!.State == DurableJobState.Running : run != null && run.CompletedAt == null;
            var problem = ScheduleProblem(schedule);
            items.Add(new
            {
                id = schedule.Id.ToString("D"),
                kind = "playlist",
                name = "Sync " + (SafeOperationalText.Sanitize(titles.GetValueOrDefault((link.OwnerUserId, link.Id)), 200) ?? "playlist"),
                ownerName = ActivityPresentation.UserName(names.GetValueOrDefault(link.OwnerUserId)),
                enabled,
                state = !enabled ? "Paused" : running ? "Running" : problem?.State ?? "Scheduled",
                cadence = CronCadence(schedule.CronExpression, schedule.TimeZoneId),
                lastRunAt,
                nextRunAt = enabled ? Upcoming(schedule.NextRunAt, now) : null,
                runPlaylistLinkId = link.Enabled && link.ImportMode == PlaylistImportMode.Linked ? (Guid?)link.Id : null,
                detail = problem?.Detail ?? "Uses this playlist's saved update rules."
            });
        }
        return hasMore;
    }

    private static async Task AddServiceTasksAsync(List<object> items, AllstarrDbContext db, AdminAuthSession session,
        bool everyone, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var serviceSchedules = await db.JobSchedules.AsNoTracking()
            .Where(item => item.JobType == HealthSmokeService.JobType && (everyone || item.OwnerUserId == session.AllstarrUserId) ||
                everyone && item.JobType == DurableBackupService.JobType && item.Id == DurableBackupService.ScheduleId && item.OwnerUserId == null ||
                everyone && item.JobType == LyricsRefreshService.Type && item.Id == LyricsRefreshSchedule.ScheduleId && item.OwnerUserId == null ||
                // A paused housekeeping schedule belongs to a task this deployment doesn't run (a frozen feature).
                everyone && UpkeepSchedules.JobTypes.Contains(item.JobType) && item.OwnerUserId == null && item.Enabled)
            .OrderBy(item => item.NextRunAt).ThenBy(item => item.Id).Take(10 + UpkeepSchedules.JobTypes.Length).ToArrayAsync(cancellationToken);
        var serviceTypes = serviceSchedules.Select(item => item.JobType).Distinct().ToArray();
        var serviceOwners = serviceSchedules.Select(item => item.OwnerUserId).Distinct().ToArray();
        var recent = serviceTypes.Length == 0 ? [] : await db.Jobs.AsNoTracking()
            .Where(item => serviceTypes.Contains(item.Type) && serviceOwners.Contains(item.OwnerUserId))
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id).Take(250).ToArrayAsync(cancellationToken);
        var serviceNames = await db.Users.AsNoTracking().Where(item => serviceOwners.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.DisplayName, cancellationToken);
        var latest = serviceSchedules.Select(schedule => new
        {
            Schedule = schedule,
            Job = recent.FirstOrDefault(job => job.OwnerUserId == schedule.OwnerUserId && job.Type == schedule.JobType &&
                (schedule.JobType is DurableBackupService.JobType or LyricsRefreshService.Type || UpkeepSchedules.IsUpkeep(schedule.JobType) ||
                 BelongsToSchedule(job.PayloadJson, schedule.Id)))
        }).ToArray();
        var displays = await ActivityJobPresentation.ResolveAsync(db,
            latest.Where(item => item.Job != null).Select(item => item.Job!).ToArray(), cancellationToken, administrator: true);
        foreach (var entry in latest)
        {
            var schedule = entry.Schedule;
            var health = schedule.JobType == HealthSmokeService.JobType;
            var lyrics = schedule.JobType == LyricsRefreshService.Type;
            var upkeep = UpkeepSchedules.Describe(schedule.JobType);
            var configuration = health ? HealthSmokeService.Parse<HealthSmokeSchedule>(schedule.PayloadTemplateJson) : null;
            var display = entry.Job == null ? null : displays.GetValueOrDefault(entry.Job.Id);
            var problem = ScheduleProblem(schedule);
            var state = !schedule.Enabled ? "Paused" : entry.Job?.State switch
            {
                DurableJobState.Running => "Running",
                DurableJobState.Pending => "Waiting",
                DurableJobState.RetryScheduled => "Retrying",
                _ when problem != null => problem.Value.State,
                DurableJobState.Failed => "Needs attention",
                _ => display?.ActivityState == "not_checked" ? "Not checked" : "Scheduled"
            };
            items.Add(new
            {
                id = schedule.Id.ToString("D"),
                kind = health ? "health" : lyrics ? "lyrics" : upkeep != null ? "maintenance" : "backup",
                name = health ? "Health checks" : lyrics ? "Look for better lyrics" : upkeep?.Name ?? "Database and keyring backups",
                ownerName = schedule.OwnerUserId.HasValue ? ActivityPresentation.UserName(serviceNames.GetValueOrDefault(schedule.OwnerUserId.Value)) : "Household",
                enabled = schedule.Enabled,
                state,
                cadence = health && configuration is { IntervalMinutes: >= 1 and <= 1440 }
                    ? Interval(configuration.IntervalMinutes) : CronCadence(schedule.CronExpression, schedule.TimeZoneId),
                lastRunAt = entry.Job?.CompletedAt ?? entry.Job?.StartedAt,
                nextRunAt = schedule.Enabled ? Upcoming(schedule.NextRunAt, now) : null,
                // A housekeeping task says what it does; its last run's own words show only when that run failed.
                detail = problem?.Detail ?? (upkeep != null && entry.Job?.State != DurableJobState.Failed ? upkeep.Detail : null) ??
                    display?.Summary ?? (lyrics ? "Looks for better lyrics and keeps pinned choices." : "No recorded runs yet."),
                actionHref = health ? "#/settings/health" : lyrics || upkeep != null ? "#/activity?view=history" : "#/settings/backups",
                actionLabel = health ? "Open Health" : lyrics || upkeep != null ? "View history" : "Open Backups",
                runEndpoint = lyrics ? "/api/admin/activity/tasks/lyrics/run" : null
            });
        }
    }

    private async Task AddMaintenanceTasksAsync(List<object> items, AllstarrDbContext db, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (backgroundTasks != null)
            foreach (var task in await backgroundTasks.ReadAsync(cancellationToken))
                items.Add(new
                {
                    id = task.Id,
                    kind = "maintenance",
                    name = task.Name,
                    enabled = true,
                    state = task.State,
                    cadence = task.CadenceSeconds >= 3600 ? $"Every {task.CadenceSeconds / 3600:g} hours" : $"Every {task.CadenceSeconds / 60:g} minutes",
                    lastRunAt = task.LastRunAt,
                    nextRunAt = Upcoming(task.NextRunAt, now),
                    detail = "Runs automatically. The next check is approximate."
                });
        var cleanup = db.Jobs.AsNoTracking().Where(x => x.Type == "recording.kept-cleanup");
        if (await cleanup.AnyAsync(cancellationToken))
            items.Add(new
            {
                id = "kept-cleanup",
                kind = "maintenance",
                name = "Unused kept copy cleanup",
                enabled = true,
                state = "Automatic",
                cadence = "After the 24-hour grace period",
                lastRunAt = await cleanup.MaxAsync(x => x.CompletedAt, cancellationToken),
                nextRunAt = Upcoming(await cleanup.Where(x => x.State == DurableJobState.Pending || x.State == DurableJobState.RetryScheduled)
                    .MinAsync(x => (DateTimeOffset?)x.AvailableAt, cancellationToken), now),
                detail = "Only unreferenced, verified owned files are eligible. Individual cleanups appear in Queue."
            });
    }

    [HttpPost("lyrics/run")]
    public async Task<IActionResult> RunLyrics(CancellationToken cancellationToken = default)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session)
            return Unauthorized(new { error = "Authentication required" });
        if (!session.IsAdministrator || session.AllstarrUserId == null) return Forbid();
        if (lyricsRefresh == null) return StatusCode(StatusCodes.Status503ServiceUnavailable,
            new { error = "Lyrics refresh is unavailable." });
        var result = await lyricsRefresh.RunAsync(cancellationToken);
        return Accepted(new { jobId = result.JobId, created = result.Created });
    }

    // Why the schedule's last occurrence didn't start, as the task list shows it. Cleared when a run starts again.
    private static (string State, string Detail)? ScheduleProblem(JobScheduleRecord schedule) => schedule.LastFailureCode switch
    {
        null => null,
        ScheduleFailureCodes.AccountDisabled =>
            ("Skipped", "Skipped: the service account it uses is turned off or removed. It runs again once the account is back."),
        ScheduleFailureCodes.OwnerDisabled =>
            ("Skipped", "Skipped: this listener is turned off. It runs again once they're turned back on."),
        ScheduleFailureCodes.AccountUnavailable =>
            ("Skipped", "Skipped: the service account it uses can't be used for this right now. Check the account in Integrations."),
        ScheduleFailureCodes.Invalid =>
            ("Needs attention", "The last run couldn't start because its saved settings are invalid. It tries again later; edit or remove it."),
        _ => ("Needs attention", "The last run couldn't start. It tries again later.")
    };

    private static bool BelongsToSchedule(string json, Guid scheduleId)
    {
        if (json.Length > 32768) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("scheduleId", out var value) && value.ValueKind == JsonValueKind.String &&
                Guid.TryParse(value.GetString(), out var id) && id == scheduleId;
        }
        catch (JsonException) { return false; }
    }

    private static string Interval(int minutes) => minutes switch
    {
        60 => "Hourly",
        1440 => "Daily",
        _ when minutes % 60 == 0 => $"Every {minutes / 60} hours",
        _ => $"Every {minutes} minutes"
    };

    private static string CronCadence(string expression, string zone)
    {
        var fields = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var timeZone = SafeOperationalText.Sanitize(zone, 100) ?? "server time";
        if (fields is [var minute, var hour, "*", "*", "*"] &&
            int.TryParse(minute, out var m) && m is >= 0 and < 60 && int.TryParse(hour, out var h) && h is >= 0 and < 24)
            return $"Daily at {h:00}:{m:00} · {timeZone}";
        if (fields is [var each, "*", "*", "*", "*"] && int.TryParse(each, out var past) && past is >= 0 and < 60) return "Hourly";
        return $"Custom schedule · {timeZone}";
    }
}
