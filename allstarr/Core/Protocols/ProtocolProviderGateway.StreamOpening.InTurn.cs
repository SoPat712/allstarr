using System.Net;
using System.Net.Http.Headers;
using allstarr.Core.Capabilities;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Routing;
using SourceOutcome = allstarr.Core.Capabilities.ProviderOutcome<(System.Net.Http.HttpResponseMessage Response,
    allstarr.Core.Capabilities.ProviderStreamLease Lease)>;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    // The sources asked one after another, each once the one before it has failed: for a song that is saved, prepared or only
    // looked at, and for an app without a device.
    private sealed partial class StreamOpening
    {
        private static readonly ProviderMediaFormat UnknownMedia = new("application/octet-stream", "unknown", "unknown");
        private const int MaximumSourceAttempts = 4;

        private readonly HashSet<(string Provider, Guid? Account, string Track)> attemptedRoutes = [];
        private int position;
        private int sourceAttempts;
        private string? fallbackReason;
        private ProviderError? originalFailure;
        private ProviderError? lastFailure;
        private ProviderError? rangeFailure;
        private ProviderError? cooldownFailure;
        private LocalCapacityException? capacityFailure;

        /// <summary>The request's answer; without a stream it ends with none.</summary>
        private sealed record Answer(ProtocolProviderStream? Stream);

        private bool IsLastSource => position + 1 == plan.Candidates.Count;

        private async Task<ProtocolProviderStream?> AskInTurnAsync(bool boundedDownload)
        {
            if (starts)
                plan = plan with { Candidates = plan.Candidates.OrderBy(candidate => gateway.HasFailingPlaybackHealth(Protocol, candidate)).ToArray() };
            for (; position < plan.Candidates.Count; position++)
            {
                Protocol.CancellationToken.ThrowIfCancellationRequested();
                if (await TrySourceAsync(plan.Candidates[position], boundedDownload) is { } answer) return answer.Stream;
            }
            return NothingOpened();
        }

        private ProtocolProviderStream? NothingOpened()
        {
            if (Protocol.IsReadOnly || Protocol.IsPreparation) return null;
            if (capacityFailure != null) throw capacityFailure;
            if ((originalFailure ?? lastFailure ?? rangeFailure ?? cooldownFailure) is { } failure) ThrowRouteFailure(failure);
            throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
        }

        // Null goes on with the next source.
        private async Task<Answer?> TrySourceAsync(ProviderRouteCandidate<IProviderStreamingCapability> candidate, bool boundedDownload)
        {
            var (providerId, account) = (candidate.Provider.Id, candidate.Context.Account);
            if (providerId != Track.ProviderId && (!IsAutomatic(providerId) || !MayUseOthers)) return null;
            if (Protocol.IsPreparation && !ProviderStreamOpener.PreparationProviders.Contains(providerId)) return new(null);
            var track = candidate.TrackId ?? Track;
            if (!await gateway.AllowsCleanPlaybackAsync(Protocol, track, candidate.Context)) return null;
            var servedStart = Resuming && ServedBy(Previous, candidate, track);
            var sourceQuality = servedStart && Previous!.AccountId == account?.AccountId && Previous.AccountRevision == account?.Revision
                ? Previous.SourceQuality : Quality;
            if (!attemptedRoutes.Add((providerId, account?.AccountId, track.Value))) return null;
            var reason = $"{fallbackReason ?? "provider-priority"}:{account?.ResolutionReason ?? "account-free"}";
            var cache = Protocol.IsReadOnly || headOnly ? null : gateway.managedTrackCache;
            using var place = cache != null ? await cache.BeginOpenAsync(track, cache.ScopeFor(Protocol, account?.AccountId, sourceQuality, account?.Revision),
                account?.Revision, Protocol.IsPreparation, Protocol.CancellationToken, originalDownload: Protocol.IsOriginalDownload) : null;
            if (cache != null && place == null) return new(null);
            if (await OpenSavedCopyAsync(candidate.Context, track, sourceQuality) is { } saved)
            {
                if (!CanDeliverCached(Protocol, saved))
                {
                    saved.Response.Dispose();
                    lastFailure = ProviderError.AudioProfileUnavailable();
                    return null;
                }
                if (Protocol.IsPreparation) { saved.Response.Dispose(); return new(null); }
                return new(await AcceptAsync(saved with { SelectionReason = $"{reason}:managed-cache" }, candidate.Context, track));
            }
            if (!Protocol.IsReadOnly && outcomes?.GetPlaybackCooldownFailure(candidate.Context, track, Quality) is { } paused &&
                !(servedStart && MayResumePaused(paused)))
            {
                gateway.NoteCooldown(Protocol, candidate.Context, track, Quality, paused);
                cooldownFailure ??= paused;
                fallbackReason = "fallback-source-cooldown";
                if (IsLastSource && await FindMoreSourcesAsync()) StartOver();
                return null;
            }
            return sourceAttempts++ >= MaximumSourceAttempts ? new(NothingOpened())
                : await AskSourceAsync(candidate, track, sourceQuality, servedStart, reason, boundedDownload);
        }

        // The sources found since are asked from the first one on; those that already failed are passed over.
        private void StartOver() => position = -1;

        private async Task<ProtocolProviderStream?> OpenSavedCopyAsync(ProviderExecutionContext context, ProviderExternalResourceId track,
            ProviderAudioQuality quality)
        {
            var saved = Protocol.IsReadOnly ? null : await gateway.OpenAvailableCacheAsync(Protocol, context, track, quality, rangeStart, false,
                Range != null, Protocol.CancellationToken, Resuming ? Previous : null);
            if (saved == null || !Resuming || ContinuesServedFile(Previous, saved)) return saved;
            saved.Response.Dispose();
            return null;
        }

        private async Task<Answer?> AskSourceAsync(ProviderRouteCandidate<IProviderStreamingCapability> candidate, ProviderExternalResourceId track,
            ProviderAudioQuality sourceQuality, bool servedStart, string reason, bool boundedDownload)
        {
            var downloads = candidate.Implementation is IProviderDownloadStreamingCapability;
            var deadline = protocolDeadline;
            if (boundedDownload) deadline = StartDeadline;
            else if (!Resuming && downloads)
            {
                Protocol.CancellationToken.ThrowIfCancellationRequested();
                deadline = startedAt.Add(gateway.Timeouts.GetDownloadStreamTimeout());
            }
            var remaining = deadline - clock.GetUtcNow();
            if (remaining > TimeSpan.Zero) timeout.CancelAfter(remaining);
            else timeout.Cancel();
            Protocol.CancellationToken.ThrowIfCancellationRequested();
            using var sourceTimeout = new CancellationTokenSource(IsLastSource || Protocol.IsOriginalDownload || Protocol.IsReadOnly
                ? Timeout.InfiniteTimeSpan : Resuming ? remaining / 2 : gateway.Timeouts.GetSourceStartTimeout(), clock);
            using var abandonment = CancellationTokenSource.CreateLinkedTokenSource(sourceTimeout.Token, timeout.Token);
            using var starting = CancellationTokenSource.CreateLinkedTokenSource(Protocol.CancellationToken, sourceTimeout.Token);
            var execution = Until(candidate.Context, deadline, starting.Token) with
            {
                IsReadOnly = Protocol.IsReadOnly,
                PlaybackAbandonment = abandonment.Token,
                PlaybackTransferDeadline = !Protocol.IsReadOnly && !Protocol.IsPreparation && downloads ? TransferDeadline : null
            };
            if (Protocol.IsReadOnly && Protocol.AudioDelivery != null &&
                await gateway.AvailableCachedMediaAsync(Protocol, candidate.Context, track, Quality, Protocol.CancellationToken) is { } cachedMedia)
                return new(Inspected(candidate, track, cachedMedia, cached: true));
            if (Protocol.IsReadOnly && downloads)
            {
                // Inspect known media without preparing a download workspace. A service that learns a song's format
                // only by fetching it still has the song: it answers with an unknown format, judged when the song opens.
                var probe = await candidate.Implementation.ProbeStreamAsync(execution, new(track, sourceQuality, rangeStart));
                return probe.IsSuccess && probe.RequireValue().Available
                    ? new(Inspected(candidate, track, probe.RequireValue().Media ?? UnknownMedia, cached: false)) : null;
            }

            var audio = new SourceAudio(gateway, candidate, execution, track, Quality, sourceQuality) { HeadOnly = headOnly };
            var outcome = await OpenAudioAsync(audio, execution, track, starting.Token);
            Protocol.CancellationToken.ThrowIfCancellationRequested();
            if (outcome.Error?.Code == LocalCapacityException.Code)
            {
                // Says nothing about the source; another may need no conversion place, or find one free by then.
                capacityFailure ??= new();
                if (IsLastSource) throw capacityFailure;
                return null;
            }
            Observe(candidate.Context, execution, track, audio, outcome);
            if (outcome.IsSuccess) return await AcceptAudioAsync(audio, outcome, execution, track, reason);
            NoteAttempt(Protocol, candidate.Provider.Id, outcome.Error,
                timedOut: sourceTimeout.IsCancellationRequested || timeout.IsCancellationRequested);
            await PassOverAsync(candidate, outcome.Error!, track, servedStart);
            return null;
        }

        // What a source would send, for a request that only asks about the song.
        private ProtocolProviderStream Inspected(ProviderRouteCandidate<IProviderStreamingCapability> candidate, ProviderExternalResourceId track,
            ProviderMediaFormat media, bool cached)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(media.MimeType);
            var lease = new ProviderStreamLease("inspection", new Uri("https://inspection.invalid/audio"), Protocol.Deadline, false, false, media,
                ProviderStreamRetryBehavior.DoNotRetry);
            return new(response, lease, candidate.Provider.Id, track.Value, IsCached: cached);
        }

        private Task<double?> ExpectedDurationAsync(ProviderExecutionContext execution, ProviderExternalResourceId track) =>
            gateway.ExpectedPlaybackDurationAsync(execution, track,
                headOnly || Protocol.IsReadOnly || Protocol.IsOriginalDownload || Protocol.IsPreparation ? null : Track);

        private async Task<SourceOutcome> OpenAudioAsync(SourceAudio audio, ProviderExecutionContext execution, ProviderExternalResourceId track,
            CancellationToken token)
        {
            try { return await audio.OpenAsync(Range, await ExpectedDurationAsync(execution, track), Protocol.AudioDelivery, token); }
            catch (OperationCanceledException) when (!Protocol.CancellationToken.IsCancellationRequested)
            { return SourceOutcome.Failure(new(ProviderErrorKind.TransientFailure)); }
            catch (LocalCapacityException error)
            {
                capacityFailure ??= error;
                return SourceOutcome.Failure(ProviderError.LocalCapacity());
            }
        }

        private void Observe(ProviderExecutionContext context, ProviderExecutionContext execution, ProviderExternalResourceId track,
            SourceAudio audio, SourceOutcome outcome)
        {
            // An offset past this source's file, or a format the app can't play, says nothing about its health.
            var saysNothing = outcome.Error?.Code is "stream-range-unavailable" or "audio-profile-unavailable";
            if (!Protocol.IsReadOnly && !headOnly && !saysNothing)
                outcomes?.ObservePlayback(execution, track, Quality, outcome.Error, audio.Elapsed,
                    outcome.IsSuccess ? outcome.RequireValue().Lease.Media : null);
            if (!Protocol.IsReadOnly && !audio.LeaseFailed && !saysNothing && (!headOnly || !outcome.IsSuccess))
                outcomes?.Observe(context, ProviderCapabilityKind.Streaming, outcome.Error, audio.Elapsed);
            // The service itself said this song has no full stream, so search stops offering it.
            if (audio.LeaseFailed && outcome.Error?.Kind == ProviderErrorKind.IncompatibleMedia)
                gateway.unplayableSongs?.Record(track.ProviderId, track.Value);
        }

        private async Task<Answer?> AcceptAudioAsync(SourceAudio audio, SourceOutcome outcome, ProviderExecutionContext execution,
            ProviderExternalResourceId track, string reason)
        {
            var (response, lease) = outcome.RequireValue();
            var reads = !headOnly && !Protocol.IsReadOnly;
            audio.Facts.ExpectedDurationSeconds = await ExpectedDurationAsync(execution, track);
            if (reads) await audio.ContinueWhenBrokenAsync(response, lease, Leaving);
            var stream = audio.ToStream(response, lease, $"{reason}:remote", canReopen: reads);
            if (!Resuming || ContinuesServedFile(Previous, stream)) return new(await AcceptAsync(stream, execution, track));
            stream.Response.Dispose();
            lastFailure = ProviderError.StreamFileChanged(TransientRetryAfter);
            fallbackReason = $"fallback-{lastFailure.Code}";
            return null;
        }

        // Notes why a source is passed over for the next one, or ends the request with its failure when none may follow.
        private async Task PassOverAsync(ProviderRouteCandidate<IProviderStreamingCapability> candidate, ProviderError error,
            ProviderExternalResourceId track, bool servedStart)
        {
            if (error.Code == "stream-range-unavailable")
            {
                if (pinnedDownload != null || EndsAtRange(Previous, servedStart, track, Track, Range) ||
                    Previous == null && IsLastSource && lastFailure == null) ThrowRouteFailure(error);
                if (Previous == null) rangeFailure ??= error;
                else lastFailure = ProviderError.StreamFileChanged(TransientRetryAfter);
                fallbackReason = $"fallback-{error.Code}";
                return;
            }
            lastFailure = error;
            originalFailure ??= error;
            if (pinnedDownload != null) ThrowRouteFailure(error);
            var fallback = gateway.router.EvaluateFallback(plan, position, error);
            if (fallback?.Disposition == ProviderFallbackDisposition.Advance)
            {
                if (!Protocol.IsPreparation)
                    gateway.logger?.LogInformation("Playback advanced from {Provider} after {FailureCode}", candidate.Provider.Id, error.Code);
                fallbackReason = fallback.ReasonCode.StartsWith("fallback-", StringComparison.Ordinal)
                    ? fallback.ReasonCode : $"fallback-{fallback.ReasonCode}";
                return;
            }
            if (fallback?.Disposition != ProviderFallbackDisposition.Exhausted || !await FindMoreSourcesAsync()) ThrowRouteFailure(originalFailure);
            StartOver();
            fallbackReason = $"fallback-{error.Code}";
        }
    }
}
