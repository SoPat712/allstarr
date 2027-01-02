using allstarr.Core.Playback;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Music;
using allstarr.Core.Settings;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private void ScheduleCacheUpgrade(ProtocolExecutionContext protocol,
        IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> candidates,
        IReadOnlyList<PlaybackStartCandidate> facts, ProviderExternalResourceId requestedTrack, ProviderAudioQuality quality)
    {
        if (managedTrackCache == null || protocol.IsOriginalDownload) return;
        ProviderMediaFormat? BestMedia(PlaybackStartCandidate fact) => PlaybackStartPolicy.CompareQuality(fact.AvailableMedia, fact.Media) > 0
            ? fact.AvailableMedia : fact.Media;
        var cached = facts.FirstOrDefault(fact => fact.IsCached && facts.Any(other =>
            PlaybackStartPolicy.CompareQuality(BestMedia(other), fact.Media) > 0));
        if (cached == null) return;
        var target = candidates[cached.Index];
        var track = target.TrackId ?? requestedTrack;
        var scope = managedTrackCache.ScopeFor(protocol, target.Context.Account?.AccountId, quality, target.Context.Account?.Revision);
        var better = facts.Where(fact => PlaybackStartPolicy.CompareQuality(BestMedia(fact), cached.Media) > 0)
            .OrderByDescending(BestMedia, Comparer<ProviderMediaFormat?>.Create(PlaybackStartPolicy.CompareQuality))
            .Take(4).Select(fact => candidates[fact.Index]).ToArray();
        _ = managedTrackCache.ScheduleUpgrade(protocol, track, scope, target.Context.Account?.Revision, async token =>
        {
            var background = ManagedTrackCacheService.UpgradeContext(protocol, token);
            foreach (var candidate in better)
            {
                var source = candidate.TrackId ?? requestedTrack;
                var execution = Until(candidate.Context, background.Deadline, token);
                if (!await AllowsCleanPlaybackAsync(background, source, execution)) continue;
                var available = await OpenAvailableCacheAsync(background, execution, source, quality, null, false, false, token);
                if (available != null)
                {
                    if (PlaybackStartPolicy.CompareQuality(available.FileFacts.Media ?? available.Lease.Media, cached.Media) > 0) return available;
                    available.Response.Dispose();
                }
                if (outcomes?.IsPlaybackCoolingDown(execution, source, quality) == true) continue;
                var outcome = await OpenCandidateAsync(
                    () => candidate.Implementation.GetStreamLeaseAsync(execution, new(source, quality)), async lease =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
                        return lease.ProtectedResponseFactory != null ? await lease.ProtectedResponseFactory(request, token)
                            : await httpClientFactory.CreateClient(StreamingClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    }, false, null, token, await ExpectedPlaybackDurationAsync(execution, source, requestedTrack),
                    timingProvider: candidate.Provider.Id);
                if (!outcome.IsSuccess) continue;
                var opened = outcome.RequireValue();
                if (PlaybackStartPolicy.CompareQuality(opened.Lease.Media, cached.Media) <= 0)
                {
                    opened.Response.Dispose();
                    continue;
                }
                return new(opened.Response, opened.Lease, candidate.Provider.Id, source.Value, execution.Account?.AccountId,
                    EffectiveQuality: quality, ServingAccountRevision: execution.Account?.Revision)
                { FileFacts = new() { Measured = PrefetchedStream.Facts(opened.Response.Content), Media = opened.Lease.Media } };
            }
            return null;
        }, (stream, token) => GetSongAsync(ManagedTrackCacheService.UpgradeContext(protocol, token), stream.ServingProviderId, stream.ServingExternalId!));
    }

    /// <summary>A copy somebody chose goes on loading after its start took too long, so the song's next play has it.</summary>
    private void SaveChosenCopy(ProtocolExecutionContext protocol, ProviderExternalResourceId copy, ProviderAudioQuality quality,
        EffectiveProviderPolicySnapshot? policy)
    {
        if (managedTrackCache == null || protocol.Actor is not { } actor) return;
        if (policy != null) quality = AudioQualityPolicy.ForPlay(quality, policy.AudioQuality);
        _ = managedTrackCache.SaveForNextPlay(protocol, async background =>
        {
            var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(background, actor, ProviderCapabilityKind.Streaming,
                "protocol-stream-open", [copy.ProviderId], copy, quality, allowFallback: true, allowManagedDownloads: true));
            if (plan.Candidates.FirstOrDefault() is not { } candidate) return null;
            var track = candidate.TrackId ?? copy;
            var execution = Until(candidate.Context, background.Deadline, background.CancellationToken) with { NobodyWaits = true };
            if (!await AllowsCleanPlaybackAsync(background, track, execution)) return null;
            var audio = new SourceAudio(this, candidate, execution, track, quality, quality);
            var opened = await audio.OpenAsync(null, await ExpectedPlaybackDurationAsync(execution, track), null, background.CancellationToken);
            if (!opened.IsSuccess) ThrowRouteFailure(opened.Error!);
            var (response, lease) = opened.RequireValue();
            return audio.ToStream(response, lease, "chosen-copy");
        }, (stream, token) => GetSongAsync(ManagedTrackCacheService.UpgradeContext(protocol, token), stream.ServingProviderId, stream.ServingExternalId!));
    }

    private IEnumerable<ProviderAudioQuality> CachedQualities(ProtocolExecutionContext protocol, string providerId,
        ProviderAudioQuality quality, bool range)
    {
        yield return quality;
        if (protocol.IsOriginalDownload)
        {
            if (quality == ProviderAudioQuality.Any && SendsItsBestToPlays(providerId)) yield return ProviderAudioQuality.HighResolution;
            yield break;
        }
        var delivery = protocol.AudioDelivery;
        if (!range && (delivery == null || delivery.Profiles == null && delivery.Formats == null &&
            delivery.TranscodingProfiles == null && delivery.MaxBitrate == null && delivery.MaxSampleRate == null &&
            delivery.SampleRate == null && delivery.MaxChannels == null && delivery.Channels == null && delivery.MaxBitDepth == null &&
            delivery.EnableDirectPlay && delivery.EnableDirectStream)) yield break;
        foreach (var other in new[] { ProviderAudioQuality.HighResolution, ProviderAudioQuality.Lossless,
                     ProviderAudioQuality.Lossy, ProviderAudioQuality.DataSaver, ProviderAudioQuality.Any })
            if (other != quality && (range || other == ProviderAudioQuality.Any || other >= quality)) yield return other;
    }

    // Without a quality limit a play asks for high resolution and a download for anything. Most services send the same file
    // for both, but Apple Music's can be 24-bit/96 kHz for the play and 24-bit/192 kHz for the download.
    private bool SendsItsBestToPlays(string providerId) =>
        registry.TryGetCapability<IProviderStreamingCapability>(providerId, ProviderCapabilityKind.Streaming, out var streaming) &&
        streaming is IProviderAudioFormatSource source && source.PreferredFormat(ProviderAudioQuality.Any) is { } best &&
        best == source.PreferredFormat(ProviderAudioQuality.HighResolution);

    // A download is saved under the listener's quality limit, or under Any without one.
    private static IEnumerable<ProviderAudioQuality> DownloadedQualities(ProviderAudioQuality quality) =>
        new[] { ProviderAudioQuality.Any, quality }.Distinct();

    private async Task<ProtocolProviderStream?> OpenAvailableCacheAsync(ProtocolExecutionContext protocol,
        ProviderExecutionContext execution, ProviderExternalResourceId track, ProviderAudioQuality quality,
        long? offset, bool completeOnly, bool range, CancellationToken token, PlaybackStreamSource? resumes = null)
    {
        if (managedTrackCache == null || !await AllowsCleanPlaybackAsync(protocol, track, execution)) return null;
        if (resumes is { SeekRung: not "transcoded" } && resumes.ProviderId == track.ProviderId && resumes.ExternalId == track.Value &&
            resumes.AccountId == execution.Account?.AccountId && resumes.AccountRevision == execution.Account?.Revision &&
            managedTrackCache.OpenStreamed(resumes) is { } streamed)
        {
            if (CanDeliverCached(protocol, streamed)) return streamed;
            streamed.Response.Dispose();
        }
        foreach (var variant in CachedQualities(protocol, track.ProviderId, quality, range))
        {
            var scope = managedTrackCache.ScopeFor(protocol, execution.Account?.AccountId, variant, execution.Account?.Revision);
            var opened = await managedTrackCache.TryOpenAsync(track, scope, token, execution.Account?.Revision,
                protocol.IsPreparation, offset, protocol.IsOriginalDownload, protocol.RetainOriginalMedia, completeOnly);
            if (opened != null)
            {
                if (CanDeliverCached(protocol, opened)) return opened;
                opened.Response.Dispose();
            }
        }
        if (protocol.IsOriginalDownload || protocol.IsPreparation) return null;
        foreach (var variant in DownloadedQualities(quality))
        {
            var original = await managedTrackCache.TryOpenAsync(track, new(execution.Account?.AccountId, variant),
                token, execution.Account?.Revision, requestedOffset: offset, originalDownload: true,
                retainOriginalMedia: true, completeOnly: true);
            if (original == null) continue;
            if (PlaysSavedOriginal(protocol, original.Lease.Media) && CanDeliverCached(protocol, original)) return original;
            original.Response.Dispose();
        }
        return null;
    }

    private async Task<ProviderMediaFormat?> AvailableCachedMediaAsync(ProtocolExecutionContext protocol,
        ProviderExecutionContext execution, ProviderExternalResourceId track, ProviderAudioQuality quality, CancellationToken token)
    {
        if (managedTrackCache == null) return null;
        if (protocol.IsOriginalDownload && !managedTrackCache.CanRetainOriginal(protocol)) return null;
        foreach (var variant in CachedQualities(protocol, track.ProviderId, quality, false))
        {
            var media = await managedTrackCache.ReadCachedMediaAsync(track,
                managedTrackCache.ScopeFor(protocol, execution.Account?.AccountId, variant, execution.Account?.Revision),
                token, execution.Account?.Revision);
            if (media != null) return media;
        }
        if (protocol.IsOriginalDownload) return null;
        foreach (var variant in DownloadedQualities(quality))
        {
            var original = await managedTrackCache.ReadCachedMediaAsync(track,
                new(execution.Account?.AccountId, variant, DownloadedSongRepresentation.Original, execution.Account?.Revision),
                token, execution.Account?.Revision);
            if (original != null && PlaysSavedOriginal(protocol, original)) return original;
        }
        return null;
    }

    // A download is saved as its service keeps it, which for Apple Music can be Apple Lossless. Browsers and the apps built
    // on them can't play that, so a play that doesn't name its formats gets the song fetched in one that every app plays.
    private static bool PlaysSavedOriginal(ProtocolExecutionContext protocol, ProviderMediaFormat media) =>
        media.Codec != "alac" || protocol.AudioDelivery is { } delivery && (delivery.Formats ?? delivery.Profiles) != null;
}
