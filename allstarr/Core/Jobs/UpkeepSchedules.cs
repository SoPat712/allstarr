using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Jobs;

/// <summary>
/// One piece of household housekeeping that runs on a durable schedule: no listener owns it, it uses no service
/// account, and each run is a job, so a failed run shows in Activity with its reason and the other schedules keep going.
/// </summary>
public interface IUpkeepTask
{
    string JobType { get; }

    Task RunAsync(CancellationToken cancellationToken);
}

public sealed record UpkeepSchedule(Guid ScheduleId, string JobType, string CronExpression, string Name, string Detail);

/// <summary>The built-in housekeeping schedules and their rows in the schedule table.</summary>
public sealed class UpkeepSchedules(
    IEnumerable<IUpkeepTask> tasks,
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IPlatformClock clock)
{
    public const string RecordingDiscoveryJobType = "recording.musicbrainz.discover";
    public const string WantedSongsJobType = "wanted.keep-queued";
    public const string BetterCopiesJobType = "library.better-copies.weekly";
    public const string NewVersionJobType = "app.new-version.check";
    public const string ExtensionUpdatesJobType = "extension.update.check";
    internal const string TimeZoneId = "UTC";
    internal const string FailureCode = "upkeep_failed";

    // Hourly, as the loops these replace were; the minutes differ so the runs don't start together. The database only
    // accepts a schedule without a listener for the job types its guard names, so a new entry needs a migration that
    // adds its type there (see HouseholdUpkeepSchedules).
    public static readonly IReadOnlyList<UpkeepSchedule> All =
    [
        new(Guid.Parse("b0a5c1c2-6f0e-4a55-9d0b-3a1f1f6f7c01"), RecordingDiscoveryJobType, "0 * * * *",
            "Recording identity backfill", "Queues a MusicBrainz lookup for songs known only by their ISRC."),
        new(Guid.Parse("b0a5c1c2-6f0e-4a55-9d0b-3a1f1f6f7c02"), WantedSongsJobType, "30 * * * *",
            "Wanted song retries", "Keeps one retry queued for every listener's wanted songs."),
        // Weekly, early on Sunday (UTC): the scan reads every library song, so it stays clear of the busy hours.
        new(Guid.Parse("b0a5c1c2-6f0e-4a55-9d0b-3a1f1f6f7c03"), BetterCopiesJobType, "15 6 * * 0",
            "Better copies scan", "Looks for better copies of library songs. It only proposes them; nothing changes without approval."),
        // Daily: one small request, and nothing is asked while the setting is off.
        new(Guid.Parse("b0a5c1c2-6f0e-4a55-9d0b-3a1f1f6f7c04"), NewVersionJobType, "20 5 * * *",
            "Check for a new version", "Asks GitHub whether a newer version of Allstarr is out. It never updates anything."),
        new(Guid.Parse("b0a5c1c2-6f0e-4a55-9d0b-3a1f1f6f7c05"), ExtensionUpdatesJobType, "40 5 * * *",
            "Extension updates", "Looks for newer versions of the extensions that update themselves.")
    ];

    public static readonly string[] JobTypes = All.Select(item => item.JobType).ToArray();

    private readonly UpkeepSchedule[] _registered = All
        .Where(item => tasks.Any(task => task.JobType == item.JobType)).ToArray();

    public static bool IsUpkeep(string? jobType) => jobType != null && Array.IndexOf(JobTypes, jobType) >= 0;

    public static UpkeepSchedule? Describe(string jobType) => All.FirstOrDefault(item => item.JobType == jobType);

    /// <summary>Whether this row is the schedule of a housekeeping task this deployment runs.</summary>
    public bool Owns(JobScheduleRecord schedule) => schedule.OwnerUserId == null &&
        _registered.Any(item => item.ScheduleId == schedule.Id && item.JobType == schedule.JobType);

    public async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        var ids = All.Select(item => item.ScheduleId).ToArray();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.JobSchedules.Where(item => ids.Contains(item.Id)).ToDictionaryAsync(item => item.Id, cancellationToken);
        var now = clock.UtcNow;
        var changed = false;
        // A built-in schedule whose task this deployment no longer runs (a frozen feature) is paused rather than left to
        // fail every time it comes due; it comes back on when the task is registered again.
        foreach (var retired in All.Except(_registered))
        {
            if (!rows.TryGetValue(retired.ScheduleId, out var row) || !row.Enabled ||
                row.JobType != retired.JobType || row.OwnerUserId != null)
                continue;
            row.Enabled = false;
            row.UpdatedAt = now;
            row.Revision++;
            changed = true;
        }
        foreach (var definition in _registered)
        {
            if (!rows.TryGetValue(definition.ScheduleId, out var row))
            {
                // The first run is due at once, as the loop it replaces ran at startup; later runs follow the clock.
                db.JobSchedules.Add(new JobScheduleRecord
                {
                    Id = definition.ScheduleId,
                    JobType = definition.JobType,
                    OwnerUserId = null,
                    CronExpression = definition.CronExpression,
                    TimeZoneId = TimeZoneId,
                    OverlapPolicy = ScheduleOverlapPolicy.Skip,
                    MisfirePolicy = ScheduleMisfirePolicy.RunOnce,
                    RetryPolicyJson = "{}",
                    PayloadTemplateJson = "{}",
                    NextRunAt = now,
                    Enabled = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Revision = 1
                });
                changed = true;
                continue;
            }
            if (row.JobType != definition.JobType || row.OwnerUserId != null)
                throw new InvalidOperationException("A housekeeping schedule is unavailable.");
            if (row.Enabled && row.CronExpression == definition.CronExpression && row.TimeZoneId == TimeZoneId &&
                row.OverlapPolicy == ScheduleOverlapPolicy.Skip && row.MisfirePolicy == ScheduleMisfirePolicy.RunOnce &&
                row.RetryPolicyJson == "{}" && row.PayloadTemplateJson == "{}" && row.NextRunAt != null)
                continue;
            if (!row.Enabled || row.CronExpression != definition.CronExpression || row.TimeZoneId != TimeZoneId || row.NextRunAt == null)
                row.NextRunAt = DurableScheduleEngine.GetNextOccurrence(definition.CronExpression, TimeZoneId, now)
                    ?? throw new InvalidOperationException("A housekeeping schedule has no future occurrence.");
            row.Enabled = true;
            row.CronExpression = definition.CronExpression;
            row.TimeZoneId = TimeZoneId;
            row.OverlapPolicy = ScheduleOverlapPolicy.Skip;
            row.MisfirePolicy = ScheduleMisfirePolicy.RunOnce;
            row.RetryPolicyJson = "{}";
            row.PayloadTemplateJson = "{}";
            row.UpdatedAt = now;
            row.Revision++;
            changed = true;
        }
        if (changed) await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Runs one housekeeping task as a job. A run that fails is recorded on the job; the next occurrence tries again.</summary>
public sealed class UpkeepJobHandler(IUpkeepTask task, ILogger<UpkeepJobHandler> logger) : IDurableJobHandler
{
    public string JobType => task.JobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        try
        {
            await task.RunAsync(cancellationToken);
            return DurableJobCompletion.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            var name = UpkeepSchedules.Describe(task.JobType)?.Name ?? "Housekeeping";
            logger.LogWarning("{Task} failed this run ({ErrorType}); it runs again at its next scheduled time", name, error.GetType().Name);
            return DurableJobCompletion.Failure(UpkeepSchedules.FailureCode,
                $"{name} could not run ({error.GetType().Name}). It runs again at its next scheduled time.");
        }
    }
}

public static class UpkeepRegistration
{
    public static IServiceCollection AddUpkeepTask<TTask>(this IServiceCollection services) where TTask : class, IUpkeepTask
    {
        services.AddSingleton<TTask>();
        services.AddSingleton<IUpkeepTask>(provider => provider.GetRequiredService<TTask>());
        services.AddSingleton<IDurableJobHandler>(provider => new UpkeepJobHandler(provider.GetRequiredService<TTask>(),
            provider.GetRequiredService<ILogger<UpkeepJobHandler>>()));
        return services;
    }
}
