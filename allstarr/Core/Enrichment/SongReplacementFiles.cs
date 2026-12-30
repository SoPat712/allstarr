using allstarr.Core.Downloads;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;

namespace allstarr.Core.Enrichment;

/// <summary>A downloaded version after a full decode, with the sound check's verdict.</summary>
public sealed record SongReplacementCheck(TrackMediaFacts Facts, string Verdict);

public interface ISongReplacementAudio
{
    /// <summary>What the file's header says, or null when it isn't readable audio.</summary>
    Task<TrackMediaFacts?> ReadAsync(string path, CancellationToken token);

    /// <summary>Decodes the whole file and checks its sound. Throws <see cref="IOException"/> when it doesn't play to its end.</summary>
    Task<SongReplacementCheck> VerifyAsync(string path, CancellationToken token);
}

/// <summary>A finished download (<see cref="Path"/>), a wait to come back after, or why it did not happen.</summary>
public sealed record SongReplacementDownload(string? Path, DurableJobCompletion? Wait = null, bool Retryable = false, string? Error = null);

public interface ISongReplacementDownloads
{
    Task<SongReplacementDownload> DownloadAsync(SongReplacementRecord replacement, Guid user, DurableJobClaim claim, CancellationToken token);
}

public sealed class SongReplacementAudio(IProviderAudioVerifier verifier, AudioQualityAnalyzer analyzer) : ISongReplacementAudio
{
    public Task<TrackMediaFacts?> ReadAsync(string path, CancellationToken token) => AudioMediaFacts.ReadFileAsync(path, token);

    public async Task<SongReplacementCheck> VerifyAsync(string path, CancellationToken token)
    {
        var header = await ReadAsync(path, token) ?? throw new IOException("The file is not readable audio.");
        var decoded = await verifier.VerifyFileAsync(path, header.Media, null, token);
        return new(decoded, (await analyzer.AnalyzeAsync(path, token)).Verdict);
    }
}

public sealed class SongReplacementDownloads(ManagedTrackDownloadService downloads) : ISongReplacementDownloads
{
    public async Task<SongReplacementDownload> DownloadAsync(SongReplacementRecord replacement, Guid user, DurableJobClaim claim,
        CancellationToken token)
    {
        var result = await downloads.ExecuteAsync(new ManagedTrackDownloadCommand(user, claim.JobId, replacement.ProviderId,
            replacement.ExternalId, claim.CorrelationId, $"replacement:{replacement.Id:N}", claim.AttemptNumber, "library-replacement")
        {
            RequestedQuality = ProviderAudioQuality.HighResolution,
            ProviderPriority = [replacement.ProviderId]
        }, token);
        if (result.WaitCompletion(result.ErrorCode ?? ManagedTrackDownloadService.WaitingTurnCode) is { } wait)
            return new(null, wait, true, result.SafeMessage);
        if (result.Succeeded && result.Artifact is { } artifact) return new(artifact.SourcePath);
        return new(null, null, result.Retryable, result.SafeMessage ?? "The service did not supply the song.");
    }
}
