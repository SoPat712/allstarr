using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>A file's sound as its header or a full decode says.</summary>
/// <param name="Format">The file's extension without the dot.</param>
public sealed record LibraryBetterCopyFacts(string Format, string? Codec, int? BitDepth, int? SampleRate, int? Bitrate,
    double? DurationSeconds);

/// <summary>A downloaded copy after a full decode, with the upsampling check's verdict.</summary>
public sealed record LibraryBetterCopyCheck(LibraryBetterCopyFacts Facts, string Verdict);

/// <summary>Reads and checks audio files for better copies. Never writes to a library file.</summary>
public interface ILibraryBetterCopyAudio
{
    Task<LibraryBetterCopyFacts?> ReadAsync(string path, CancellationToken token);
    /// <summary>Decodes the whole file and checks it for upsampling; throws <see cref="IOException"/> when it does not decode.</summary>
    Task<LibraryBetterCopyCheck> VerifyAsync(string path, CancellationToken token);
    /// <summary>Copies the tags and cover of <paramref name="from"/> (read only) onto <paramref name="to"/>.</summary>
    Task CopyTagsAsync(string from, string to, CancellationToken token);
}

public sealed record LibraryBetterCopyDownloadRequest(Guid ProposalId, Guid OwnerUserId, Guid JobId, string CorrelationId, int Attempt,
    string ProviderId, string ExternalId)
{
    /// <summary>Whether a lossy file will do. A better copy is lossless; a version somebody picked may not exist lossless.</summary>
    public bool AnyQuality { get; init; }
    /// <summary>What the download is for, as its route and saved request name it.</summary>
    public string Purpose { get; init; } = "better-copy";
}

/// <summary>A finished download (<see cref="Path"/>), a wait to come back after, or why it did not happen.</summary>
public sealed record LibraryBetterCopyDownload(string? Path, DurableJobCompletion? Wait = null, bool Retryable = false, string? Error = null);

public interface ILibraryBetterCopyDownloads
{
    Task<LibraryBetterCopyDownload> DownloadAsync(LibraryBetterCopyDownloadRequest request, CancellationToken token);
}

public sealed class LibraryBetterCopyAudio(IProviderAudioVerifier verifier, AudioQualityAnalyzer analyzer) : ILibraryBetterCopyAudio
{
    public async Task<LibraryBetterCopyFacts?> ReadAsync(string path, CancellationToken token) =>
        await AudioMediaFacts.ReadFileAsync(path, token) is { } facts ? Facts(path, facts) : null;

    public async Task<LibraryBetterCopyCheck> VerifyAsync(string path, CancellationToken token)
    {
        var header = await AudioMediaFacts.ReadFileAsync(path, token) ?? throw new IOException("The file is not readable audio.");
        var decoded = await verifier.VerifyFileAsync(path, header.Media, null, token);
        var check = await analyzer.AnalyzeAsync(path, token);
        return new(Facts(path, decoded), check.Verdict);
    }

    public Task CopyTagsAsync(string from, string to, CancellationToken token) => Task.Run(() =>
    {
        try
        {
            using var source = TagLib.File.Create(from);
            using var target = TagLib.File.Create(to);
            source.Tag.CopyTo(target.Tag, true);
            target.Tag.Pictures = source.Tag.Pictures;
            target.Save();
        }
        catch (Exception error) when (error is TagLib.UnsupportedFormatException or TagLib.CorruptFileException)
        {
            throw new IOException("The tags could not be copied.", error);
        }
    }, token);

    private static LibraryBetterCopyFacts Facts(string path, TrackMediaFacts facts) => new(
        Path.GetExtension(path).TrimStart('.').ToLowerInvariant(), facts.Media.Codec, facts.Media.BitDepth, facts.Media.SampleRate,
        facts.Media.Bitrate, facts.DurationSeconds);
}

/// <summary>Downloads the proposed song through the managed download owner, as the approving listener.</summary>
public sealed class LibraryBetterCopyDownloads(ManagedTrackDownloadService downloads) : ILibraryBetterCopyDownloads
{
    public async Task<LibraryBetterCopyDownload> DownloadAsync(LibraryBetterCopyDownloadRequest request, CancellationToken token)
    {
        var result = await downloads.ExecuteAsync(new ManagedTrackDownloadCommand(request.OwnerUserId, request.JobId, request.ProviderId,
            request.ExternalId, request.CorrelationId, $"{request.Purpose}:{request.ProposalId:N}", request.Attempt, $"library-{request.Purpose}")
        {
            RequestedQuality = ProviderAudioQuality.HighResolution,
            ProviderPriority = [request.ProviderId],
            AcceptArtifact = request.AnyQuality ? null : artifact => PromotionQuality.IsLossless(artifact.Codec)
        }, token);
        if (result.WaitCompletion(result.ErrorCode ?? ManagedTrackDownloadService.WaitingTurnCode) is { } wait)
            return new(null, wait, true, result.SafeMessage);
        if (result.Succeeded && result.Artifact is { } artifact) return new(artifact.SourcePath);
        return new(null, null, result.Retryable, result.SafeMessage ?? "The service did not supply the song.");
    }
}

/// <summary>Looks for better copies across the household's library.</summary>
public sealed class LibraryBetterCopyScanJobHandler(LibraryBetterCopies copies) : IDurableJobHandler
{
    public string JobType => LibraryBetterCopies.ScanJobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.Claim.OwnerUserId is not { } owner)
            return DurableJobCompletion.Failure("better_copy_scan_owner_missing", "The better-copy scan has no administrator.");
        await copies.ScanAsync(owner, context.Claim.JobId, cancellationToken, (done, total) =>
            context.ReportProgressAsync(new("Scan", $"Checked {done} of {total} library songs.", done, total), cancellationToken));
        return DurableJobCompletion.Success();
    }
}

/// <summary>Downloads, checks and swaps in one approved better copy.</summary>
public sealed class LibraryBetterCopyReplaceJobHandler(LibraryBetterCopies copies) : IDurableJobHandler
{
    public string JobType => LibraryBetterCopies.ReplaceJobType;

    public Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken) =>
        copies.ReplaceAsync(context, cancellationToken);
}

public sealed partial class LibraryBetterCopies
{
    /// <summary>Queues a scan now, or returns the one already queued or running. Administrators only.</summary>
    public async Task<Guid> ScanNowAsync(LibraryBetterCopyViewer viewer, CancellationToken token)
    {
        if (!viewer.IsAdministrator) throw new UnauthorizedAccessException("Only an administrator can scan the library for better copies.");
        if (await ActiveScanAsync(token) is { } active) return active.Id;
        return (await jobs.EnqueueAsync(new DurableJobEnqueueRequest<object>(ScanJobType, $"better-copies:now:{clock.UtcNow.UtcTicks}",
            new { }, viewer.UserId, Priority: -100, MaxAttempts: 3, CorrelationId: Category), token)).JobId;
    }

    /// <summary>
    /// Queues the weekly scan for the longest-standing administrator, whose services count for the media server's own
    /// songs. Null when a scan is already queued or running, or no administrator is enabled.
    /// </summary>
    public async Task<Guid?> QueueWeeklyScanAsync(CancellationToken token)
    {
        if (await ActiveScanAsync(token) != null) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var admin = await db.Users.AsNoTracking().Where(item => item.Enabled && item.IsAdmin && !item.IsSynthetic)
            .OrderBy(item => item.CreatedAt).Select(item => (Guid?)item.Id).FirstOrDefaultAsync(token);
        if (admin is not { } owner) return null;
        return (await jobs.EnqueueAsync(new DurableJobEnqueueRequest<object>(ScanJobType, $"better-copies:weekly:{clock.UtcNow:yyyyMMddHHmm}",
            new { }, owner, Priority: -200, MaxAttempts: 3, CorrelationId: Category), token)).JobId;
    }

    public async Task<LibraryBetterCopyScanStatus> ScanStatusAsync(CancellationToken token)
    {
        var active = await ActiveScanAsync(token);
        await using var db = await factory.CreateDbContextAsync(token);
        var last = await db.Jobs.AsNoTracking().Where(item => item.Type == ScanJobType && item.CompletedAt != null)
            .OrderByDescending(item => item.CompletedAt).Select(item => new { item.CompletedAt, item.State }).FirstOrDefaultAsync(token);
        var schedule = UpkeepSchedules.Describe(UpkeepSchedules.BetterCopiesJobType)!.ScheduleId;
        var next = await db.JobSchedules.AsNoTracking().Where(item => item.Id == schedule && item.Enabled)
            .Select(item => item.NextRunAt).FirstOrDefaultAsync(token);
        return new(last?.CompletedAt, last?.State.ToString().ToLowerInvariant(), active != null, next, active?.Id);
    }

    private async Task<DurableJobRecord?> ActiveScanAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await db.Jobs.AsNoTracking().Where(item => item.Type == ScanJobType && item.CancellationRequestedAt == null &&
                (item.State == DurableJobState.Pending || item.State == DurableJobState.Running || item.State == DurableJobState.RetryScheduled))
            .OrderBy(item => item.CreatedAt).FirstOrDefaultAsync(token);
    }
}

/// <summary>The weekly household schedule that queues the better-copy scan. The scan only looks and proposes.</summary>
public sealed class LibraryBetterCopyScanUpkeep(LibraryBetterCopies copies) : IUpkeepTask
{
    public string JobType => UpkeepSchedules.BetterCopiesJobType;

    public Task RunAsync(CancellationToken cancellationToken) => copies.QueueWeeklyScanAsync(cancellationToken);
}
