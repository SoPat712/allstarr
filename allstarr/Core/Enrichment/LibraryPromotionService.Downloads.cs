using System.Text.Json;
using allstarr.Core.Downloads;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed partial class LibraryPromotionService
{
    // The downloads that additions still under way or held for review can read, by download job and by artifact. A song
    // already in the library has its own file there, and an addition that ended downloads again when it is resumed.
    internal static async Task<(HashSet<Guid> Jobs, HashSet<Guid> Artifacts)> WaitingDownloadsAsync(AllstarrDbContext db, CancellationToken token)
    {
        var runs = await (from run in db.Set<PromotionRunRecord>().AsNoTracking()
                          join job in db.Jobs on run.JobId equals job.Id
                          where run.Outcome == "Needs review" || run.Outcome != "Placed" && run.Outcome != "Failed" && run.Outcome != "Cancelled" &&
                              job.State != DurableJobState.Failed && job.State != DurableJobState.Cancelled
                          select run).ToArrayAsync(token);
        var jobs = new HashSet<Guid>();
        var artifacts = new HashSet<Guid>();
        foreach (var run in runs)
        {
            if (ReadAlbum(run) is not { } album)
            {
                if (JsonSerializer.Deserialize<PromoteSongRequest>(run.RequestJson) is { } request) artifacts.Add(request.ArtifactId);
                continue;
            }
            foreach (var track in album.Tracks.Where(track => track.Outcome is not ("Placed" or "Skipped")))
            {
                if (track.AcquisitionJobId is { } job) jobs.Add(job);
                if (track.ArtifactId is { } artifact) artifacts.Add(artifact);
            }
        }
        return (jobs, artifacts);
    }

    /// <summary>
    /// Deletes the private copies of additions that ended before <paramref name="endedBefore"/>. A placed or cancelled one
    /// removes its own; a failed one keeps them, so that resuming it soon needs no new download.
    /// </summary>
    public async Task<ProviderDownloadCleanup> DeleteEndedCopiesAsync(DateTimeOffset endedBefore, CancellationToken token = default)
    {
        var root = new DirectoryInfo(Path.Combine(Path.GetFullPath(workspaces.RootPath), "promotions"));
        var result = new ProviderDownloadCleanup();
        if (!root.Exists) return result;
        PromotionRoots.RejectLinks(root.FullName);
        foreach (var folder in root.EnumerateDirectories())
        {
            if (!Guid.TryParseExact(folder.Name, "N", out var id)) continue;
            // Held as a resume holds it: the addition is either resumed before this looks, or finds its copies gone.
            await changes.WaitAsync(token);
            try
            {
                if (passing?.Run == id) continue;
                await using var db = await factory.CreateDbContextAsync(token);
                var ended = await (from run in db.Set<PromotionRunRecord>()
                                   join job in db.Jobs on run.JobId equals job.Id
                                   where run.Id == id && run.Outcome != "Needs review" && job.CompletedAt < endedBefore &&
                                       (run.Outcome == "Placed" || run.Outcome == "Failed" || run.Outcome == "Cancelled" ||
                                        job.State == DurableJobState.Failed || job.State == DurableJobState.Cancelled)
                                   select run.Id).AnyAsync(token);
                if (!ended) continue;
                var bytes = folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Sum(file => file.Length);
                Cleanup(id);
                result = result with { Removed = result.Removed + 1, Bytes = result.Bytes + bytes };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                result = result with { Failed = result.Failed + 1, Error = error };
            }
            finally { changes.Release(); }
        }
        return result;
    }
}
