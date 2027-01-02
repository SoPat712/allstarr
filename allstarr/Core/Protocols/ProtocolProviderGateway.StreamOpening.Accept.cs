using System.Globalization;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    // What happens to a stream between its source and the app: it is measured, saved while it plays, and remembered.
    private sealed partial class StreamOpening
    {
        /// <summary>Makes a source's stream the request's answer. Null for both when it is the household's kept copy.</summary>
        public async Task<ProtocolProviderStream> AcceptAsync(ProtocolProviderStream stream, ProviderExecutionContext? execution,
            ProviderExternalResourceId? servingTrack)
        {
            // Nobody else knows this stream yet: when the app leaves at this moment, it is closed here, and with it the
            // saved file or the connection behind it.
            try { return await PrepareAsync(stream, execution, servingTrack); }
            catch { stream.Response.Dispose(); throw; }
        }

        private async Task<ProtocolProviderStream> PrepareAsync(ProtocolProviderStream stream, ProviderExecutionContext? execution,
            ProviderExternalResourceId? servingTrack)
        {
            using var acceptanceTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Acceptance, stream.ServingProviderId);
            stream.FileFacts.DeliveredSize ??= FileLength(stream);
            var selectedTrack = servingTrack ?? new ProviderExternalResourceId(stream.ServingProviderId,
                ProviderResourceKind.Track, stream.ServingExternalId ?? Track.Value);
            if (!await gateway.AllowsCleanPlaybackAsync(Protocol, selectedTrack, execution))
                throw new UnauthorizedAccessException(CleanOnlyProtocolContent.UnavailableMessage);
            await TraceAsync(stream, execution, servingTrack);
            var plays = !Protocol.IsOriginalDownload && !Protocol.IsReadOnly;
            if (plays && execution != null && servingTrack != null && gateway.MediaFacts is { } store)
                stream.FileFacts.RecordAsync ??= (facts, token) => RecordFactsAsync(store, execution, servingTrack, facts, token);
            (stream, var isMeasuredCopy) = await MeasureAsync(stream, execution, servingTrack);
            PlaybackStartTimings.Current?.Receive(stream.FileFacts.Measured ?? new(stream.Lease.Media));
            PlaybackStartTimings.Current?.ObserveMedia(() => stream.FileFacts.Measured);
            if (plays && Protocol.AudioDelivery is { } delivery && delivery.Evaluate(stream.Lease.Media) is { Supported: false } rejected &&
                ProviderAudioTranscoder.Plan(delivery, stream.Lease.Media) == null)
                throw new ProviderAudioProfileException(rejected.Error!);
            if (!Protocol.IsReadOnly && !headOnly && gateway.managedTrackCache != null && !stream.IsCached) await SaveWhilePlayingAsync(gateway.managedTrackCache, stream);
            if (!(isMeasuredCopy && Track.ProviderId == "allstarr") && plays && !headOnly && !Protocol.IsPreparation && execution != null && servingTrack != null)
                gateway.RememberPlayedTrackBesideTheAudio(execution, servingTrack, knownAs);
            lookForBetterCopy?.Invoke(stream);
            if (plays && !headOnly && stream.ServingProviderId == "monochrome" && !stream.Lease.SupportsByteRanges && execution != null)
                await AddStoredDurationAsync(stream, execution);
            stream.Response.Headers.Remove("X-Allstarr-Provider");
            stream.Response.Headers.Add("X-Allstarr-Provider", stream.ServingProviderId);
            stream.Response.Headers.Remove("X-Allstarr-Route-Reason");
            stream.Response.Headers.Add("X-Allstarr-Route-Reason", stream.SelectionReason);
            if (!Protocol.IsReadOnly && !headOnly && !Protocol.IsPreparation) playbackActivity?.StreamOpened(Protocol, itemId, Quality, stream);
            if (!Protocol.IsPreparation)
                gateway.logger?.LogInformation("Opened external playback from {Provider} (cached: {Cached})", stream.ServingProviderId, stream.IsCached);
            return stream;
        }

        private async Task TraceAsync(ProtocolProviderStream stream, ProviderExecutionContext? execution, ProviderExternalResourceId? servingTrack)
        {
            if (PlaybackStartTimings.Current is not { } trace) return;
            var accountScope = execution?.Account?.Scope.ToString();
            trace.Select(stream.ServingProviderId, stream.IsCached, accountScope);
            trace.Catalog(stream.FileFacts.Catalog);
            trace.Route(stream.ServingProviderId, stream.IsCached, stream.SelectionReason, stream.EffectiveQuality.ToString(), accountScope,
                stream.ServingExternalId);
            if (execution == null || servingTrack == null) return;
            try { trace.Catalog(await gateway.ReadPlaybackMetadataAsync(execution, servingTrack)); }
            catch (Exception error) when (error is not OperationCanceledException)
            { gateway.logger?.LogDebug("Playback catalog label is unavailable ({ErrorType})", error.GetType().Name); }
        }

        // What the whole file turns out to be is stored once it has played, which can be long after the request.
        private async Task RecordFactsAsync(ITrackMediaFactsStore store, ProviderExecutionContext execution, ProviderExternalResourceId track,
            TrackMediaFacts facts, CancellationToken token)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
            using var writing = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
            await store.RememberMediaFactsAsync(Until(execution, clock.GetUtcNow().AddSeconds(30), writing.Token), track, facts, writing.Token);
            var changed = new List<string>(2);
            if (facts.ReplayGain?.TrackGain is not null) changed.Add("loudness");
            if (facts.Transitions is not null) changed.Add("transitions");
            if (changed.Count > 0 && execution.Actor.EffectiveUserId is { } listener)
                gateway.clientEvents?.Publish(listener, ClientEvents.ClientEvent.Loudness(itemId, changed));
        }

        // Joins what was measured of this file with what is stored about it. The flag says that it is a saved copy whose
        // format was measured, so nothing new is learned from it.
        private async Task<(ProtocolProviderStream Stream, bool IsMeasuredCopy)> MeasureAsync(ProtocolProviderStream stream,
            ProviderExecutionContext? execution, ProviderExternalResourceId? servingTrack)
        {
            var measured = stream.FileFacts.Measured ?? PrefetchedStream.Facts(stream.Response.Content);
            var isMeasuredCopy = stream.IsCached && measured is { Media: { SampleRate: > 0, Channels: > 0 } } && measured.Media.Codec != "unknown";
            if (!isMeasuredCopy && servingTrack != null && await ReadStoredFactsAsync(servingTrack) is { } stored)
                measured = measured?.WithFallback(stored) ?? stored;
            measured ??= stream.IsCached ? new TrackMediaFacts(stream.Lease.Media, stream.Response.Content.Headers.ContentLength) : null;
            if (measured == null) return (stream, isMeasuredCopy);
            measured = measured.WithFallback(new(stream.Lease.Media));
            if (measured.Media != stream.Lease.Media) stream = stream with { Lease = WithMedia(stream.Lease, measured.Media) };
            stream.FileFacts.Media = measured.Media;
            stream.FileFacts.Size = measured.Size;
            stream.FileFacts.Measured = measured;
            if (!isMeasuredCopy && !Protocol.IsOriginalDownload && !Protocol.IsReadOnly && !headOnly && execution != null && servingTrack != null &&
                gateway.MediaFacts is { } store)
            {
                try { await store.RememberMediaFactsAsync(execution, servingTrack, measured, Leaving); }
                catch (Exception error) when (error is not OperationCanceledException)
                { gateway.logger?.LogDebug("Could not retain measured media facts ({ErrorType})", error.GetType().Name); }
            }
            return (stream, isMeasuredCopy);
        }

        private async Task<TrackMediaFacts?> ReadStoredFactsAsync(ProviderExternalResourceId track)
        {
            if (Protocol.Actor == null || gateway.MediaFacts is not { } store) return null;
            var song = new Song { ExternalProvider = track.ProviderId, ExternalId = track.Value };
            try
            {
                await store.ApplyStoredMediaFactsAsync(Protocol.Actor, [song], Leaving);
                if (song.Container == null && song.Codec == null && song.Size is not > 0 && song.SampleRate is not > 0) return null;
                return new(new(AudioMediaFacts.Mime(song.Container ?? "unknown"), song.Container ?? "unknown",
                        song.Codec ?? "unknown", song.Bitrate, song.SampleRate, song.BitDepth, song.Channels),
                    song.Size, song.PreciseDuration?.TotalSeconds, song.ReplayGain)
                { Transitions = song.Transitions };
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                gateway.logger?.LogDebug("Stored media facts are unavailable ({ErrorType})", error.GetType().Name);
                return null;
            }
        }

        private async Task SaveWhilePlayingAsync(ManagedTrackCacheService cache, ProtocolProviderStream stream)
        {
            Task<Song?>? reading = null;
            Task<Song?> Metadata() => reading ??= gateway.GetSongAsync(Protocol.IsOriginalDownload ? Protocol with { IsReadOnly = true } : Protocol,
                stream.ServingProviderId, stream.ServingExternalId!);
            StreamDurationGuidance.Attach(stream, Metadata, keepsSourceBytes: Protocol.IsOriginalDownload);
            await cache.WrapAsync(stream, Protocol, stream.ServingProviderId, stream.ServingExternalId!, false, Metadata, Leaving);
        }

        // A stream that can't be asked for a part says how long it is, so an app can still show and seek it.
        private async Task AddStoredDurationAsync(ProtocolProviderStream stream, ProviderExecutionContext execution)
        {
            if (identities == null) return;
            try
            {
                var known = await identities.GetRecordingAvailabilityAsync(execution, knownAs, execution.CancellationToken);
                if (known?.DurationMilliseconds is not (> 0 and < 86400000)) return;
                stream.Response.Headers.Remove("X-Allstarr-Duration-Seconds");
                stream.Response.Headers.Add("X-Allstarr-Duration-Seconds",
                    (known.DurationMilliseconds.Value / 1000d).ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { gateway.logger?.LogDebug("Stored playback duration is unavailable ({ErrorType})", error.GetType().Name); }
        }
    }
}
