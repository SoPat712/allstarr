using System.Text.Json;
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
}
