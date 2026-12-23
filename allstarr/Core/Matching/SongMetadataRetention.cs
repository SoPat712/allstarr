using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

// Descriptions of a song used to be stored again whenever two callers knew it a little differently, for some songs
// more than a thousand times. A description that was stored again later, word for word and for the same source, says
// nothing new, so only the latest of each stays. Whatever another record points at stays too.
internal static class SongMetadataRetention
{
    private const int Batch = 500;
    // Between batches others get their turn to write: a first run can have hundreds of thousands of rows to remove.
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    public static async Task<int> PruneRepeatsAsync(AllstarrDbContext db, CancellationToken token)
    {
        var descriptions = db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ResourceKind == "playback-metadata");
        var songs = await descriptions.GroupBy(item => new { item.OwnerUserId, item.ProviderAccountId, item.ExternalIdHash })
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArrayAsync(token);
        var repeats = new List<Guid>(Batch);
        var deleted = 0;
        foreach (var song in songs)
        {
            var versions = await descriptions.Where(item => item.OwnerUserId == song.OwnerUserId &&
                    item.ProviderAccountId == song.ProviderAccountId && item.ExternalIdHash == song.ExternalIdHash)
                .OrderByDescending(item => item.SnapshotVersion)
                .Select(item => new { item.Id, item.ProviderId, item.ProviderTrackIdentityId, item.PayloadSha256 }).ToArrayAsync(token);
            var latest = new HashSet<(string, Guid?, string)>();
            foreach (var version in versions)
            {
                if (latest.Add((version.ProviderId, version.ProviderTrackIdentityId, version.PayloadSha256))) continue;
                repeats.Add(version.Id);
                if (repeats.Count < Batch) continue;
                deleted += await DeleteAsync(db, repeats, token);
                repeats.Clear();
                await Task.Delay(Pause, token);
            }
        }
        return repeats.Count == 0 ? deleted : deleted + await DeleteAsync(db, repeats, token);
    }

    private static Task<int> DeleteAsync(AllstarrDbContext db, List<Guid> ids, CancellationToken token) =>
        db.ExternalMetadataSnapshots.Where(item => EF.Parameter(ids).Contains(item.Id) &&
            !db.TrackMatches.Any(match => match.ExternalSnapshotId == item.Id) &&
            !db.ManualTrackOverrides.Any(choice => choice.ExternalSnapshotId == item.Id) &&
            !db.PlaylistSourceEntries.Any(entry => entry.ExternalMetadataSnapshotId == item.Id) &&
            !db.WantedSongs.Any(wanted => wanted.ExternalSnapshotId == item.Id)).ExecuteDeleteAsync(token);
}
