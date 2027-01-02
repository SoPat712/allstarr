using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed record PromotionAcquisitionResult(VerifiedProviderDownloadArtifact? Artifact, bool Pending, string Reason)
{
    /// <summary>When a pending download waits its turn, or waits for a paused service: when it starts again.</summary>
    public DateTimeOffset? WaitingUntil { get; init; }
}
public interface IPromotionAcquisition
{
    Task<PromotionAcquisitionResult> AcquireAsync(Guid owner, Guid runId, PromotionTrack track, PromotionProfile profile, CancellationToken token);
}
// A recording source names a service only; the download router finds the recording's own song on it, as playback does.
internal sealed record PromotionDownloadSource(string ProviderId, string ExternalId, string? Codec, int? BitDepth, int? SampleRate, int? Bitrate,
    bool Recording = false)
{
    public Song ToSong() => new() { Codec = Codec, BitDepth = BitDepth, SampleRate = SampleRate, Bitrate = Bitrate };
}
internal sealed record PromotionDownloadPayload(Guid RunId, Guid RecordingId, PromotionDownloadSource[] Sources, PromotionProfile Profile);

public sealed class PromotionAcquisition(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs,
    ITrackIdentityService identities, ProviderDownloadArtifactResolver artifacts, RecordingKeptFiles? kept = null,
    IProviderRegistry? registry = null, IEffectiveProviderPolicyResolver? policies = null) : IPromotionAcquisition
{
    public const string JobType = "library.promote.acquire";
    public async Task<PromotionAcquisitionResult> AcquireAsync(Guid owner, Guid runId, PromotionTrack track, PromotionProfile profile, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        if (track.AcquisitionJobId == null)
        {
            var actor = new ProviderActorContext(ProviderActorKind.SystemJob, null, durableJobId: (await db.Set<PromotionRunRecord>()
                .SingleAsync(item => item.Id == runId, token)).JobId, actingForUserId: owner);
            if (track.SourceAttempt == 0 && kept != null &&
                await kept.FindPromotionSourceAsync(actor, track.RecordingId, profile, token) is { } local)
                return new(local, false, "Reused the verified kept copy meeting the saved quality floor.");
            var songs = await identities.GetStoredSongsAsync(actor, track.RecordingId.ToString("D"), token);
            var available = registry?.FindByCapability(ProviderCapabilityKind.Download, includeNonOperational: true)
                .Select(item => item.Id).ToArray() ?? [];
            var policy = policies == null ? null : await policies.ResolveForUserAsync(owner, token);
            var order = policy?.ApplyProviderAvailability(ProviderCapabilityKind.Download, available) ?? available;
            var rated = policy?.Preferences.ExplicitFilter == "CleanOnly"
                ? registry?.FindByCapability(ProviderCapabilityKind.Metadata, includeNonOperational: true).Select(item => item.Id).ToHashSet() ?? []
                : null;
            var sources = Sources(profile, track, songs, order, rated, registry == null ? null : registry.ResolveProviderId);
            if (sources.Length == 0) return new(null, false, "None of your download services has a copy of this song that fits.");
            var queued = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<PromotionDownloadPayload>(JobType,
                $"promotion:{runId:N}:{track.RecordingId:N}:{track.SourceAttempt}", new(runId, track.RecordingId, sources, profile), owner,
                MaxAttempts: 3), token);
            track.AcquisitionJobId = queued.JobId;
            return new(null, true, "Waiting for the managed download.");
        }
        var job = await db.Jobs.AsNoTracking().SingleAsync(item => item.Id == track.AcquisitionJobId, token);
        if (job.State is DurableJobState.Failed or DurableJobState.Cancelled)
            return new(null, false, job.LastErrorMessage ?? "The download stopped before it finished.");
        if (job.State == DurableJobState.RetryScheduled && job.LastAttemptOutcome == "deferred" &&
            ManagedTrackDownloadService.IsWaitCode(job.LastErrorCode) && job.LastErrorMessage is { } waiting)
            return new(null, true, waiting) { WaitingUntil = job.AvailableAt };
        if (job.State != DurableJobState.Succeeded) return new(null, true, "The managed download is running.");
        if (await db.ProviderDownloadWorkspaces.AnyAsync(item => item.DurableJobId == job.Id && item.CompletedAt != null, token))
        {
            // The file this download left was cleaned up before the addition was resumed, so the song is downloaded again.
            track.AcquisitionJobId = null;
            track.SourceAttempt++;
            return await AcquireAsync(owner, runId, track, profile, token);
        }
        var candidates = await db.Set<ProviderDownloadArtifactEntity>().AsNoTracking().Where(item => item.DurableJobId == job.Id &&
            item.OwnerUserId == owner && item.State == ProviderDownloadArtifactState.Verified && item.SupersededAt == null).ToArrayAsync(token);
        foreach (var candidate in candidates.OrderByDescending(item => PromotionQuality.IsLossless(item.Codec)).ThenByDescending(item => Math.Min(item.BitDepth ?? 0, profile.HiResCeiling.MaxBitDepth))
                     .ThenByDescending(item => Math.Min(item.SampleRate ?? 0, profile.HiResCeiling.MaxSampleRate)).ThenByDescending(item => item.Bitrate))
        {
            if (!PromotionQuality.Accepts(profile, candidate.Codec, candidate.BitDepth, candidate.SampleRate)) continue;
            var resolved = await artifacts.FindByJobAsync(job.Id, candidate.ProviderId, token);
            if (resolved?.Id == candidate.Id) return new(resolved, false, "A complete source meeting the quality floor was acquired.");
        }
        return new(null, false, "No measured download meets the quality floor.");
    }

    // Every download service the listener uses is tried, not only the copies whose song is stored: those said to meet the
    // floor first, then those that say nothing of their quality, then those said to fall short. For a clean-only listener
    // (ratedServices is set) a service is asked only when it can rate the song before download.
    internal static PromotionDownloadSource[] Sources(PromotionProfile profile, PromotionTrack track, IEnumerable<Song> stored,
        IReadOnlyList<string> downloadOrder, IReadOnlySet<string>? ratedServices = null, Func<string, string>? serviceId = null)
    {
        serviceId ??= id => id;
        var copies = PromotionQuality.Order(profile, stored.Append(track.Song)
                .Where(song => !song.IsLocal && !string.IsNullOrWhiteSpace(song.ExternalProvider) && !string.IsNullOrWhiteSpace(song.ExternalId))
                .Select(song => (Song: song, Provider: serviceId(song.ExternalProvider!)))
                .Where(item => !track.RejectedProviders.Contains(item.Provider) && !track.RejectedProviders.Contains(item.Song.ExternalProvider!))
                .DistinctBy(item => (item.Provider, item.Song.ExternalId)).Select(item => item.Song))
            .Select(song => new PromotionDownloadSource(serviceId(song.ExternalProvider!), song.ExternalId!, song.Codec, song.BitDepth, song.SampleRate, song.Bitrate))
            .ToArray();
        var ranks = downloadOrder.Select((provider, index) => (provider, index)).DistinctBy(item => item.provider)
            .ToDictionary(item => item.provider, item => item.index);
        var routes = downloadOrder.Distinct().Where(provider => provider != "allstarr" && !track.RejectedProviders.Contains(provider) &&
                copies.All(copy => copy.ProviderId != provider) && ratedServices?.Contains(provider) != false)
            .Select(provider => new PromotionDownloadSource(provider, track.RecordingId.ToString("D"), null, null, null, null, Recording: true));
        bool Known(PromotionDownloadSource copy) => !string.IsNullOrWhiteSpace(copy.Codec);
        bool Meets(PromotionDownloadSource copy) => PromotionQuality.Accepts(profile, copy.Codec, copy.BitDepth, copy.SampleRate);
        return [.. copies.Where(copy => Known(copy) && Meets(copy)),
            .. copies.Where(copy => !Known(copy)).Concat(routes).OrderBy(copy => ranks.GetValueOrDefault(copy.ProviderId, int.MaxValue)),
            .. copies.Where(copy => Known(copy) && !Meets(copy))];
    }
}

public sealed class PromotionDownloadJobHandler(IDbContextFactory<AllstarrDbContext> factory,
    ManagedTrackDownloadService downloads, ITrackIdentityService? identities = null, ICrossProviderLinkResolver? links = null,
    IEffectiveProviderPolicyResolver? policies = null, IProviderRegistry? registry = null, DurableJobQueue? jobs = null)
    : IDurableJobHandler, IDurableJobRecoveryHandler
{
    // With a good lossless file in hand, this many services that don't say what they have are still asked for a better one.
    private const int FurtherTries = 2;

    public string JobType => PromotionAcquisition.JobType;
    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        var payload = execution.Claim.Payload.Deserialize<PromotionDownloadPayload>();
        if (payload == null || execution.Claim.OwnerUserId is not { } owner || payload.Sources.Length == 0)
            return DurableJobCompletion.Failure("promotion_download_invalid", "The saved download request is invalid.");
        await using var db = await factory.CreateDbContextAsync(token);
        var run = await db.Set<PromotionRunRecord>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == payload.RunId && item.OwnerUserId == owner && item.Outcome != "Cancelled", token);
        if (run == null) return DurableJobCompletion.Cancelled();
        var song = LibraryPromotionService.ReadAlbum(run)?.Tracks.FirstOrDefault(item => item.RecordingId == payload.RecordingId)?.Song;
        PromotionDownloadSource[]? found = null;
        return await RunAsync(payload, async source =>
        {
            // Looking the song up everywhere takes longer than most downloads, so it waits until a service without a copy is up.
            if (source.Recording && song != null)
            {
                found ??= await WithFoundCopiesAsync(payload, song, new ProviderActorContext(ProviderActorKind.SystemJob, null,
                    durableJobId: execution.Claim.JobId, actingForUserId: owner), execution.Claim.CorrelationId, token);
                source = found.First(item => item.ProviderId == source.ProviderId);
            }
            return await downloads.ExecuteAsync(Command(payload, source, owner, execution.Claim.JobId,
                execution.Claim.CorrelationId, execution.Claim.AttemptNumber), token);
        }, registry == null ? null : registry.HasOnlyLossy);
    }

    public Task RecoverAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Lets the addition go on as soon as its download ends, instead of at its next look.</summary>
    public async Task RecoverCompletedAsync(DurableJobClaim claim, CancellationToken cancellationToken)
    {
        if (jobs == null || claim.Type != JobType || claim.Payload.Deserialize<PromotionDownloadPayload>() is not { } payload) return;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var addition = await db.Set<PromotionRunRecord>().Where(item => item.Id == payload.RunId).Select(item => (Guid?)item.JobId)
            .SingleOrDefaultAsync(cancellationToken);
        if (addition is { } job) await jobs.RunDeferredNowAsync(job, LibraryPromotionService.DownloadPendingCode, cancellationToken);
    }

    // The router only knows the services a song is linked to, and a song added with its album was often never played, so it
    // is linked to none: the add then depended on the one service the album was opened on. The song is looked up on the
    // services without a link, by its ISRC and the matching rules, and a sure copy is downloaded directly.
    internal async Task<PromotionDownloadSource[]> WithFoundCopiesAsync(PromotionDownloadPayload payload, Song song, ProviderActorContext actor,
        string correlationId, CancellationToken token)
    {
        if (identities == null || links == null || actor.EffectiveUserId is not { } owner || payload.Sources.All(source => !source.Recording))
            return payload.Sources;
        try
        {
            // A copy found here has no stored rating, so a clean-only listener keeps to the services the router knows.
            if (policies != null && (await policies.ResolveForUserAsync(owner, token)).Preferences.ExplicitFilter == "CleanOnly") return payload.Sources;
            // Any link, even one that was replaced or released, was decided already and stays the router's to judge.
            if (!(await identities.FindLinkedProvidersAsync([payload.RecordingId], token)).TryGetValue(payload.RecordingId, out var linked))
                return payload.Sources;
            string Service(string id) => registry?.ResolveProviderId(id) ?? id;
            var decided = linked.Select(Service).ToHashSet(StringComparer.Ordinal);
            if (payload.Sources.All(source => !source.Recording || decided.Contains(source.ProviderId))) return payload.Sources;
            var known = payload.Sources.Where(source => !source.Recording)
                .Select(source => new ProviderExternalResourceId(source.ProviderId, ProviderResourceKind.Track, source.ExternalId)).ToArray();
            var found = await links.ResolveAsync(new(payload.RecordingId.ToString("N"), song.ExternalProvider is { Length: > 0 } from ? from : "allstarr",
                    song.ExternalId is { Length: > 0 } id ? id : payload.RecordingId.ToString("D"), song.Title, song.Artist, song.Album, song.AlbumArtist,
                    song.Duration * 1000L, song.Isrc, song.ProviderIds.GetValueOrDefault("musicbrainz_recordingid"), null),
                known, actor, correlationId, token);
            var copies = found.Where(item => item.Verified).GroupBy(item => Service(item.ProviderId))
                .ToDictionary(group => group.Key, group => group.MaxBy(item => item.Confidence)!.ExternalId, StringComparer.Ordinal);
            return payload.Sources.Select(source => source.Recording && !decided.Contains(source.ProviderId) &&
                copies.TryGetValue(source.ProviderId, out var copy) ? source with { ExternalId = copy, Recording = false } : source).ToArray();
        }
        // The lookup only adds sources: when it fails, the add goes on with those it had.
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return payload.Sources; }
    }

    // A recording source asks the router for the recording's song on that one service, the way playback finds it.
    internal static ManagedTrackDownloadCommand Command(PromotionDownloadPayload payload, PromotionDownloadSource source, Guid owner,
        Guid jobId, string correlationId, int attempt) =>
        new(owner, jobId, source.Recording ? "allstarr" : source.ProviderId, source.ExternalId, correlationId, $"promotion:{jobId:N}",
            attempt, "library-promotion")
        {
            RequestedQuality = ProviderAudioQuality.HighResolution,
            ProviderPriority = [source.ProviderId],
            AcceptArtifact = artifact => PromotionQuality.Accepts(payload.Profile, artifact.Codec, artifact.BitDepth, artifact.SampleRate)
        };

    // Each source is tried in turn: one whose file falls below the floor, or that fails, passes the add to the next, and
    // the add gives up only once every source was tried. A source that may answer later makes the job wait and try again.
    // A service that only has lossy audio comes last, and isn't asked at all once a lossless file is in hand. Few services
    // say what they have before the download, so a lossless file of full bit depth is taken without fetching the song
    // from all the others, and one of less ends the search after a few more.
    internal static async Task<DurableJobCompletion> RunAsync(PromotionDownloadPayload payload,
        Func<PromotionDownloadSource, Task<ManagedTrackDownloadResult>> download, Func<string, bool>? onlyLossy = null)
    {
        ManagedTrackDownloadResult? temporaryFailure = null;
        ManagedTrackDownloadResult? held = null;
        VerifiedProviderDownloadArtifact? best = null;
        var further = 0;
        foreach (var (source, lossy) in payload.Sources.Select(item => (item, lossy: onlyLossy?.Invoke(item.ProviderId) == true)).OrderBy(item => item.lossy))
        {
            if (lossy && PromotionQuality.IsLossless(best?.Codec)) continue;
            if (best != null && !PromotionQuality.CanImprove(payload.Profile, source.ToSong(), best.Codec, best.BitDepth, best.SampleRate, best.Bitrate)) continue;
            if (PromotionQuality.IsLossless(best?.Codec) && string.IsNullOrWhiteSpace(source.Codec) &&
                (best!.BitDepth >= payload.Profile.HiResCeiling.MaxBitDepth || ++further > FurtherTries)) continue;
            var result = await download(source);
            if (result.WaitUntil is { } until)
            {
                // Sources come best first, so a source waiting its turn holds the add instead of handing it to a
                // worse one; a file already in hand is kept rather than waited past.
                if (result.PlannedWait)
                {
                    if (best == null) return result.WaitCompletion(result.ErrorCode ?? ManagedTrackDownloadService.WaitingTurnCode)!;
                    break;
                }
                // A stopped account passes the add on now and is asked again later only if no other source had it.
                if (held?.WaitUntil is not { } earlier || until < earlier) held = result;
                continue;
            }
            if (result.Succeeded && result.Artifact is { } candidate &&
                PromotionQuality.Accepts(payload.Profile, candidate.Codec, candidate.BitDepth, candidate.SampleRate) && (best == null || PromotionQuality.CanImprove(payload.Profile,
                    new Song { Codec = candidate.Codec, BitDepth = candidate.BitDepth, SampleRate = candidate.SampleRate, Bitrate = candidate.Bitrate },
                    best.Codec, best.BitDepth, best.SampleRate, best.Bitrate))) best = candidate;
            if (result.Retryable) temporaryFailure = result;
        }
        if (best != null) return DurableJobCompletion.Success();
        if (held != null) return held.WaitCompletion(held.ErrorCode ?? ManagedTrackDownloadService.AccountStoppedCode)!;
        if (temporaryFailure != null) return DurableJobCompletion.Retry("promotion_download_temporary", "Your download services aren't answering right now.");
        return DurableJobCompletion.Failure("promotion_sources_exhausted", "None of your download services gave a copy that meets your quality setting.");
    }
}
