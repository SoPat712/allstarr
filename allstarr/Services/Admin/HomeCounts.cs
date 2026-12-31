using System.Text.Json.Serialization;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Services.Admin;

// The numbers on Home: work, listening, scrobbles and saved songs.
internal static class HomeCounts
{
    public sealed record JobSummary(int Active, (int WaitingJobs, int CompletedJobsToday, int FailedJobsToday) Counts);
    // The dashboard reads these exact JSON names.
    public sealed record TopArtistRow([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("listens")] int Listens);
    public sealed record ListeningSummary(int Completed, int CurrentWeek, int PreviousWeek,
        (int LastDay, int Today) Scrobbles, TopArtistRow? TopArtist);

    public static async Task<JobSummary> ReadJobSummaryAsync(IDbContextFactory<AllstarrDbContext> factory,
        Guid? owner, DateTimeOffset dayStart, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var jobs = db.Jobs.AsNoTracking();
        if (owner.HasValue) jobs = jobs.Where(item => item.OwnerUserId == owner.Value);
        var active = await jobs.CountAsync(item => item.State == DurableJobState.Pending ||
            item.State == DurableJobState.Running || item.State == DurableJobState.RetryScheduled, cancellationToken);
        return new(active, await ReadJobCountsAsync(jobs, dayStart, DateTimeOffset.UtcNow, cancellationToken));
    }

    public static async Task<ListeningSummary> ReadListeningSummaryAsync(IDbContextFactory<AllstarrDbContext> factory,
        Guid? owner, DateTimeOffset dayStart, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var listens = db.ListeningEvents.AsNoTracking();
        var deliveries = db.PlaybackDeliveryCheckpoints.AsNoTracking();
        if (owner.HasValue)
        {
            listens = listens.Where(item => item.OwnerUserId == owner.Value);
            deliveries = deliveries.Where(item => item.OwnerUserId == owner.Value);
        }
        var now = DateTimeOffset.UtcNow;
        var lastDay = now.AddDays(-1);
        var currentWeekStart = now.AddDays(-7);
        var previousWeekStart = now.AddDays(-14);
        var lastMonth = now.AddDays(-30);
        var counts = await listens.Where(item => item.State == ListeningEventState.Completed && item.ListenedAt >= previousWeekStart)
            .GroupBy(item => 1).Select(group => new
            {
                Completed = group.Count(item => item.ListenedAt >= lastDay),
                CurrentWeek = group.Count(item => item.ListenedAt >= currentWeekStart),
                PreviousWeek = group.Count(item => item.ListenedAt < currentWeekStart)
            }).SingleOrDefaultAsync(cancellationToken);
        var artist = await listens.Where(item => item.State == ListeningEventState.Completed && item.ListenedAt >= lastMonth && item.Artist != null)
            .GroupBy(item => item.Artist).Select(group => new { Name = group.Key, Listens = group.Count() })
            .OrderByDescending(item => item.Listens).ThenBy(item => item.Name).FirstOrDefaultAsync(cancellationToken);
        return new(counts?.Completed ?? 0, counts?.CurrentWeek ?? 0, counts?.PreviousWeek ?? 0,
            await ReadScrobbleCountsAsync(deliveries, dayStart, now, cancellationToken),
            artist == null ? null : new(artist.Name, artist.Listens));
    }

    /// <summary>When the viewer's day began. Without a time zone the server knows, that is midnight UTC.</summary>
    public static DateTimeOffset DayStart(DateTimeOffset now, string? timeZoneId)
    {
        var zone = PersonalMixService.Zone(timeZoneId);
        return ListeningStatsService.Boundary(TimeZoneInfo.ConvertTime(now, zone).Date, zone);
    }

    public static async Task<(int LastDay, int Today)> ReadScrobbleCountsAsync(
        IQueryable<PlaybackDeliveryCheckpointEntity> deliveries, DateTimeOffset dayStart, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var lastDay = now.AddHours(-24);
        var counts = await deliveries.Where(item => item.Kind == PlaybackScrobbleDeliveryKind.Completed &&
            item.UpdatedAt >= lastDay && item.UpdatedAt <= now &&
            (item.State == ScopedPlaybackScrobbleOutcome.Delivered ||
             item.State == ScopedPlaybackScrobbleOutcome.Ignored &&
             item.ProviderCode != "listen-incomplete" && item.ProviderCode != "listen-not-completed" && item.ProviderCode != "dismissed"))
            .GroupBy(item => 1)
            .Select(group => new { LastDay = group.Count(), Today = group.Count(item => item.UpdatedAt >= dayStart) })
            .SingleOrDefaultAsync(cancellationToken);
        return (counts?.LastDay ?? 0, counts?.Today ?? 0);
    }

    public static async Task<(int WaitingJobs, int CompletedJobsToday, int FailedJobsToday)> ReadJobCountsAsync(
        IQueryable<DurableJobRecord> jobs, DateTimeOffset dayStart, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var waiting = await jobs.CountAsync(item => item.State == DurableJobState.Pending ||
            item.State == DurableJobState.RetryScheduled, cancellationToken);
        var completed = await jobs.CountAsync(item => item.State == DurableJobState.Succeeded &&
            item.CompletedAt >= dayStart && item.CompletedAt <= now, cancellationToken);
        var failed = await jobs.CountAsync(item => item.State == DurableJobState.Failed &&
            item.CompletedAt >= dayStart && item.CompletedAt <= now, cancellationToken);
        return (waiting, completed, failed);
    }

    public static async Task<(int CacheTracks, int KeptTracks)> ReadStorageCountsAsync(
        AllstarrDbContext context, string downloadRoot, string keptRoot, string? cacheRoot = null,
        CancellationToken cancellationToken = default)
    {
        var paths = await context.DownloadedSongMappings.AsNoTracking().Select(item => item.LocalPath).ToArrayAsync(cancellationToken);
        var managed = await context.ManagedFiles.AsNoTracking().Where(item => item.RemovedAt == null)
            .Select(item => item.CanonicalPath).ToArrayAsync(cancellationToken);
        // Songs version 2 kept or downloaded stay where they were, outside these folders; the Kept page lists them, so
        // they count as kept here too.
        var imported = await (from adoption in context.Set<LegacyMediaAdoptionRecord>().AsNoTracking()
                              join file in context.ManagedFiles.AsNoTracking() on adoption.ManagedFileId equals file.Id
                              where file.RemovedAt == null
                              select file.CanonicalPath).ToArrayAsync(cancellationToken);
        return CountStoredTracks(paths.Concat(managed), downloadRoot, keptRoot, cacheRoot, imported);
    }

    public static (int CacheTracks, int KeptTracks) CountStoredTracks(
        IEnumerable<string> paths,
        string downloadRoot,
        string? keptRoot = null,
        string? cacheRoot = null,
        IEnumerable<string>? imported = null)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var cacheTracks = 0;
        var keptTracks = 0;
        var importedPaths = new HashSet<string>(seen.Comparer);
        foreach (var path in imported ?? [])
            try { importedPaths.Add(Path.GetFullPath(path)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        foreach (var path in paths)
        {
            if (importedPaths.Contains(Path.GetFullPath(path)))
            {
                if (File.Exists(path) && seen.Add(Path.GetFullPath(path))) keptTracks++;
                continue;
            }
            if (!File.Exists(path) || !seen.Add(Path.GetFullPath(path))) continue;
            if (IsStoredUnder(path, cacheRoot ?? Path.Combine(downloadRoot, "cache")) ||
                IsStoredUnder(path, Path.Combine(downloadRoot, "transcoded")))
            {
                cacheTracks++;
            }
            else if (IsStoredUnder(path, Path.Combine(downloadRoot, "permanent")) ||
                     IsStoredUnder(path, Path.Combine(downloadRoot, "kept")) ||
                     keptRoot != null && IsStoredUnder(path, keptRoot))
            {
                keptTracks++;
            }
        }
        return (cacheTracks, keptTracks);
    }

    private static bool IsStoredUnder(string path, string root)
    {
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
            return relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                   !Path.IsPathRooted(relative);
        }
        catch
        {
            return false;
        }
    }
}
