using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Downloads;

/// <summary>Of the workspaces asked about: those with a record, and those whose files nothing needs any more.</summary>
public sealed record ProviderDownloadWorkspaceRelease(IReadOnlySet<string> Recorded, IReadOnlySet<string> Released);

public readonly record struct ProviderDownloadCleanup(int Removed, long Bytes, int Failed, Exception? Error);

public sealed partial class ProviderDownloadArtifactResolver
{
    // A week outlasts what still reads a finished download without saying so: a stopped addition somebody picks up a
    // few days later, and the day a removed kept song can still come back. After that the song is downloaded again.
    internal static readonly TimeSpan FinishedWorkspaceAge = TimeSpan.FromDays(7);

    // A folder exists a moment before its record does. Under this gate the cleanup never takes one in between.
    private readonly SemaphoreSlim workspaceGate = new(1, 1);

    /// <summary>
    /// Deletes the files of downloads that ended over a week ago and that nothing unfinished needs, and old folders no
    /// record names. The records stay: kept songs, their checks and measured quality refer to them.
    /// </summary>
    public async Task<ProviderDownloadCleanup> DeleteFinishedWorkspacesAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var endedBefore = now - FinishedWorkspaceAge;
        var folders = new DirectoryInfo(WorkspaceRoot()).EnumerateDirectories()
            .Where(folder => folder.Name.Length == 64 && folder.Name.All(char.IsAsciiHexDigit) && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .ToArray();
        if (folders.Length == 0) return default;
        var release = await store.ReleaseFinishedWorkspacesAsync([.. folders.Select(folder => folder.Name)], endedBefore, now, cancellationToken);
        var result = new ProviderDownloadCleanup();
        foreach (var folder in folders)
        {
            var released = release.Released.Contains(folder.Name);
            if (!released && (release.Recorded.Contains(folder.Name) || folder.LastWriteTimeUtc >= endedBefore)) continue;
            await workspaceGate.WaitAsync(cancellationToken);
            try
            {
                if (!released && await store.GetWorkspaceAsync(folder.Name, cancellationToken) != null) continue;
                var bytes = folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Sum(file => file.Length);
                DeleteWorkspaceDirectory(folder.Name);
                result = result with { Removed = result.Removed + 1, Bytes = result.Bytes + bytes };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                result = result with { Failed = result.Failed + 1, Error = error };
            }
            finally { workspaceGate.Release(); }
        }
        return result;
    }
}

public sealed partial class EfProviderDownloadArtifactStore
{
    public async Task<ProviderDownloadWorkspaceRelease> ReleaseFinishedWorkspacesAsync(IReadOnlyCollection<string> workspaceIds,
        DateTimeOffset endedBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        // The check and the mark are one write: an addition resumed meanwhile either keeps its download or finds it let go.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var ids = workspaceIds.ToArray();
        var workspaces = await db.ProviderDownloadWorkspaces.Where(item => ids.Contains(item.WorkspaceId)).ToArrayAsync(cancellationToken);
        var jobIds = workspaces.Select(item => item.DurableJobId).Distinct().ToArray();
        var ended = (await db.Jobs.Where(item => jobIds.Contains(item.Id) && item.CompletedAt < endedBefore &&
                (item.State == DurableJobState.Succeeded || item.State == DurableJobState.Failed || item.State == DurableJobState.Cancelled))
            .Select(item => item.Id).ToArrayAsync(cancellationToken)).ToHashSet();
        if (ended.Count > 0) ended.ExceptWith(await NeededDownloadsAsync(db, cancellationToken));
        var released = workspaces.Where(item => ended.Contains(item.DurableJobId)).ToArray();
        foreach (var workspace in released.Where(item => item.CompletedAt == null))
        {
            workspace.CompletedAt = now;
            workspace.Revision++;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(workspaces.Select(item => item.WorkspaceId).ToHashSet(StringComparer.Ordinal),
            released.Select(item => item.WorkspaceId).ToHashSet(StringComparer.Ordinal));
    }

    // The jobs whose download unfinished work still reads. A published kept song isn't among it: it is a file of its own.
    private static async Task<HashSet<Guid>> NeededDownloadsAsync(AllstarrDbContext db, CancellationToken cancellationToken)
    {
        var (jobs, artifacts) = await LibraryPromotionService.WaitingDownloadsAsync(db, cancellationToken);
        var checks = await db.Jobs.Where(item => item.Type == AudioQualityCheckJobHandler.Type && (item.State == DurableJobState.Pending ||
                item.State == DurableJobState.RetryScheduled || item.State == DurableJobState.Running))
            .Select(item => item.PayloadJson).ToArrayAsync(cancellationToken);
        foreach (var payload in checks)
            if (JsonSerializer.Deserialize<AudioQualityCheckPayload>(payload) is { } check) artifacts.Add(check.ArtifactId);
        jobs.UnionWith(await db.ProviderDownloadArtifacts.Where(item => artifacts.Contains(item.Id))
            .Select(item => item.DurableJobId).ToArrayAsync(cancellationToken));
        // A kept song still being published holds a reservation named after its download job.
        var reservations = await db.ManagedFileReferences.Where(item => item.ReleasedAt == null && item.ReferenceKey.StartsWith("pending:kept:"))
            .Select(item => item.ReferenceKey).ToArrayAsync(cancellationToken);
        foreach (var key in reservations)
            if (key.Split(':') is [_, _, var job, ..] && Guid.TryParse(job, out var id)) jobs.Add(id);
        return jobs;
    }
}
