using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ManagedFiles;

/// <summary>Which service the household's kept copy of a recording was downloaded from.</summary>
public interface IKeptRecordingSources
{
    /// <summary>
    /// The service each recording's kept copy came from, for the recordings that have a kept copy from a service that
    /// delivers audio. A kept song plays from that copy, so this is the service a listener is told it plays from.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> FindAsync(IReadOnlyCollection<Guid> recordingIds, CancellationToken cancellationToken);
}

public sealed class KeptRecordingSources(IDbContextFactory<AllstarrDbContext> factory, IProviderRegistry registry) : IKeptRecordingSources
{
    public async Task<IReadOnlyDictionary<Guid, string>> FindAsync(IReadOnlyCollection<Guid> recordingIds, CancellationToken cancellationToken)
    {
        var ids = recordingIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, string>();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        // A merged recording's kept copy counts for the recording it was merged into, after that recording's own, the
        // order playback picks them in.
        var rows = await (from route in db.Set<RecordingKeptRouteEntity>().AsNoTracking()
                          join recording in db.CanonicalRecordings.AsNoTracking() on route.CanonicalRecordingId equals recording.Id
                          join file in db.ManagedFiles.AsNoTracking() on route.ManagedFileId equals file.Id
                          join artifact in db.ProviderDownloadArtifacts.AsNoTracking() on route.SourceArtifactId equals artifact.Id
                          where (ids.Contains(recording.Id) || recording.MergedIntoId.HasValue && ids.Contains(recording.MergedIntoId.Value)) &&
                              file.IsManaged && file.RemovedAt == null && file.OwnerUserId == null && file.SourceJobId == null
                          select new { recording.Id, recording.MergedIntoId, route.CreatedAt, route.ManagedFileId, artifact.ProviderId })
            .ToArrayAsync(cancellationToken);
        return rows.OrderBy(row => row.MergedIntoId.HasValue).ThenBy(row => row.CreatedAt).ThenBy(row => row.ManagedFileId)
            .Select(row => (Recording: ids.Contains(row.Id) ? row.Id : row.MergedIntoId!.Value, Provider: registry.ResolveProviderId(row.ProviderId)))
            .Where(row => registry.DeliversAudio(row.Provider))
            .GroupBy(row => row.Recording).ToDictionary(group => group.Key, group => group.First().Provider);
    }
}
