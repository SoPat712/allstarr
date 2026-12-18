using allstarr.Core.Providers;
using allstarr.Core.Playback;
using System.Net.Http.Headers;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Music;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private bool HasFailingPlaybackHealth(ProtocolExecutionContext protocol,
        ProviderRouteCandidate<IProviderStreamingCapability> candidate) =>
        providerStatuses?.GetLatestCapabilityHealth(candidate.Context,
            protocol.IsOriginalDownload ? ProviderCapabilityKind.Download : ProviderCapabilityKind.Streaming) == ProviderHealthState.Degraded;

    private async Task<PlaybackStartCandidate?> ReadPlaybackStartCandidateAsync(ProtocolExecutionContext protocol,
        ProviderRouteCandidate<IProviderStreamingCapability> candidate, ProviderExternalResourceId requestedTrack,
        ProviderAudioQuality quality, int index)
    {
        var track = candidate.TrackId ?? requestedTrack;
        if (!await AllowsCleanPlaybackAsync(protocol, track, candidate.Context, storedOnly: protocol.IsReadOnly)) return null;
        var measurement = outcomes?.GetPlaybackStart(candidate.Context, quality);
        var media = measurement?.Media;
        var cached = await AvailableCachedMediaAsync(protocol, candidate.Context, track, quality, protocol.CancellationToken);
        if (media == null && MediaFacts is { } mediaStore)
        {
            var song = new Song { ExternalProvider = track.ProviderId, ExternalId = track.Value };
            try { await mediaStore.ApplyStoredMediaFactsAsync(protocol.RequireActor(), [song], protocol.CancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            { logger?.LogDebug("Stored playback format is unavailable ({ErrorType})", error.GetType().Name); }
            if (song.Codec != null)
                media = new(AudioMediaFacts.Mime(song.Container ?? "unknown"), song.Container ?? "unknown", song.Codec,
                    song.Bitrate, song.SampleRate, song.BitDepth, song.Channels);
        }
        media ??= cached ?? (candidate.Implementation as IProviderAudioFormatSource)?.PreferredFormat(quality);
        if (cached != null && HasFailingPlaybackHealth(protocol, candidate)) media = cached;
        return cached != null || outcomes?.IsPlaybackCoolingDown(candidate.Context, track, quality) != true
            ? new PlaybackStartCandidate(index, cached ?? media, measurement?.MedianStart, cached != null, media) : null;
    }

    /// <summary>
    /// What is known about each source's start and the order a start tries them in: sources in good health first, each
    /// group in the listener's start preference. A real start and the service a row forecasts both read this, so the
    /// forecast names the source a tap begins with.
    /// </summary>
    private async Task<(List<PlaybackStartCandidate> Facts, int[] Order)> OrderStartAsync(ProtocolExecutionContext protocol,
        IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> eligible, ProviderExternalResourceId requestedTrack,
        ProviderAudioQuality quality, string mode, int sideBySide = 8)
    {
        // Each source's checks read stored facts. One after another they cost most of a second before the first request,
        // so they run side by side, a few at a time.
        using var checks = new SemaphoreSlim(sideBySide);
        var gathered = await Task.WhenAll(eligible.Select(async (candidate, index) =>
        {
            await checks.WaitAsync(protocol.CancellationToken);
            try { return await ReadPlaybackStartCandidateAsync(protocol, candidate, requestedTrack, quality, index); }
            finally { checks.Release(); }
        }));
        var facts = gathered.OfType<PlaybackStartCandidate>().ToList();
        var failing = eligible.Select(candidate => HasFailingPlaybackHealth(protocol, candidate)).ToArray();
        var order = PlaybackStartPolicy.Order(mode, facts.Where(fact => fact.IsCached || !failing[fact.Index]).ToArray())
            .Concat(PlaybackStartPolicy.Order(mode, facts.Where(fact => !fact.IsCached && failing[fact.Index]).ToArray())).ToArray();
        return (facts, order);
    }

    private async Task<ProtocolProviderStream?> OpenWithStartPreferenceAsync(ProtocolExecutionContext protocol,
        ProviderRoutePlan<IProviderStreamingCapability> plan, ProviderExternalResourceId requestedTrack,
        ProviderAudioQuality quality, EffectiveProviderPolicySnapshot policy,
        DateTimeOffset startDeadline, DateTimeOffset transferDeadline, RangeHeaderValue? requestedRange, CancellationToken startDeadlineCancellation,
        CancellationToken streamCancellation,
        Func<ProtocolProviderStream, ProviderExecutionContext?, ProviderExternalResourceId?, Task<ProtocolProviderStream>> opened,
        Func<Task<ProviderRoutePlan<IProviderStreamingCapability>?>> resolveAvailability,
        HashSet<(string Provider, Guid? Account, string Track)>? attempted = null,
        Func<CancellationToken, Task<ProviderRoutePlan<IProviderStreamingCapability>?>>? laterSources = null,
        ProviderError? originalFailure = null, string? failedProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        attempted ??= [];
        var eligible = plan.Candidates.Where(candidate => IsAutomaticProvider(candidate.Provider.Id, policy))
            .Where(candidate => !attempted.Contains((candidate.Provider.Id, candidate.Context.Account?.AccountId,
                (candidate.TrackId ?? requestedTrack).Value)))
            .DistinctBy(candidate => (candidate.Provider.Id, candidate.Context.Account?.AccountId,
                (candidate.TrackId ?? requestedTrack).Value)).Take(32).ToArray();
        var mode = policy.Preferences.PlaybackStart ?? "Balanced";
        var qualityMode = mode == "FastStart" && (protocol.IsPreparation || protocol.IsOriginalDownload) ? "Balanced" : mode;
        var (facts, order) = await OrderStartAsync(protocol, eligible, requestedTrack, quality, qualityMode);
        for (var index = 0; index < eligible.Length; index++)
            if (facts.All(fact => fact.Index != index))
                NoteCooldown(protocol, eligible[index].Context, eligible[index].TrackId ?? requestedTrack, quality);
        var cooldownFailure = facts.Count == 0
            ? eligible.Select(candidate => outcomes?.GetPlaybackCooldownFailure(candidate.Context, candidate.TrackId ?? requestedTrack, quality))
                .FirstOrDefault(error => error != null)
            : null;
        if (cooldownFailure != null)
            failedProvider ??= eligible.FirstOrDefault(candidate =>
                outcomes?.GetPlaybackCooldownFailure(candidate.Context, candidate.TrackId ?? requestedTrack, quality) != null)?.Provider.Id;
        if (facts.Count == 0 && await resolveAvailability() is { } refreshedSources)
            return await OpenWithStartPreferenceAsync(protocol, refreshedSources, requestedTrack, quality, policy,
                startDeadline, transferDeadline, requestedRange, startDeadlineCancellation, streamCancellation,
                opened, resolveAvailability, attempted, originalFailure: originalFailure ?? cooldownFailure, failedProvider: failedProvider);
        var startReason = mode switch
        {
            "FastStart" => "playback-start-fast",
            "BestQuality" => "playback-start-quality",
            _ => "playback-start-balanced"
        };
        plan = plan with { Candidates = order.Select(index => eligible[index]).ToArray() };
        var orderedMedia = order.Select(index =>
        {
            var fact = facts.First(fact => fact.Index == index);
            return qualityMode != "FastStart" && PlaybackStartPolicy.CompareQuality(fact.AvailableMedia, fact.Media) > 0 ? fact.AvailableMedia : fact.Media;
        }).ToList();
        var localCapacity = 0;
        var laterSourceStarted = false;
        ProviderError? lastFailure = null;
        string? fallbackReason = null;
        var count = Math.Min(4 - attempted.Count, plan.Candidates.Count);
        var raceStarted = clock.GetTimestamp();
        // A sole source that has been slow to start is raced at once by another source that has the song in the same
        // quality, instead of after the usual hedge delay.
        var soleStart = count == 1 && laterSources != null && order.Length > 0 ? facts.First(fact => fact.Index == order[0]).MedianStart : null;
        var soleIsSlow = soleStart > PlaybackStartPolicy.HedgeDelay(mode);
        for (var index = 0; index < count; index++)
        {
            protocol.CancellationToken.ThrowIfCancellationRequested();
            var current = index;
            var hedged = false;
            var next = index + 1 < count ? facts.First(fact => fact.Index == order[index + 1]) : null;
            using var result = next != null && PlaybackStartPolicy.ShouldHedge(mode, orderedMedia[current], next)
                ? await PlaybackStartHedge.FirstReadyAsync(
                    (token, abandonment) => StartAsync(current, token, abandonment),
                    (token, abandonment) =>
                    {
                        hedged = true;
                        return StartAsync(current + 1, token, abandonment);
                    },
                    Ready, item => item.Dispose(), PlaybackStartPolicy.HedgeDelay(mode, quality, orderedMedia[current + 1], orderedMedia[current]), clock, protocol.CancellationToken)
                : index == 0 && count == 1 && laterSources != null
                    ? await PlaybackStartHedge.FirstReadyAsync(
                        (token, abandonment) => StartAsync(current, token, abandonment), StartLaterSourceAsync,
                        Ready, item => item.Dispose(), soleIsSlow ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode), clock, protocol.CancellationToken)
                    : await StartAsync(current, protocol.CancellationToken, CancellationToken.None);
            if (result.Stream != null)
            {
                var stream = result.TakeStream();
                var movedFrom = failedProvider ?? (laterSourceStarted && result.Index > 0 ? plan.Candidates[0].Provider.Id : null);
                if (movedFrom != null && movedFrom != stream.ServingProviderId)
                    logger?.LogInformation("Playback moved from {FromProvider} to {ToProvider} ({Reason})", movedFrom,
                        stream.ServingProviderId, failedProvider == null ? "slow-start" : originalFailure?.Code ?? cooldownFailure?.Code ?? "unavailable");
                try
                {
                    var selected = await opened(stream, result.Execution, result.Track);
                    ScheduleCacheUpgrade(protocol, eligible, facts, requestedTrack, quality);
                    return selected;
                }
                catch { stream.Response.Dispose(); throw; }
            }
            if (result.Error?.Code == LocalCapacityException.Code) throw new LocalCapacityException();
            lastFailure = result.Error ?? new(ProviderErrorKind.TransientFailure);
            originalFailure ??= lastFailure;
            failedProvider ??= plan.Candidates[result.Index].Provider.Id;
            var fallback = router.EvaluateFallback(plan, result.Index, lastFailure);
            if (fallback.Disposition == ProviderFallbackDisposition.Exhausted && attempted.Count < 4 &&
                await resolveAvailability() is { } refreshed)
                return await OpenWithStartPreferenceAsync(protocol, refreshed, requestedTrack, quality, policy,
                    startDeadline, transferDeadline, requestedRange, startDeadlineCancellation, streamCancellation, opened, resolveAvailability, attempted,
                    originalFailure: originalFailure, failedProvider: failedProvider);
            if (fallback.Disposition != ProviderFallbackDisposition.Advance) ThrowRouteFailure(originalFailure);
            fallbackReason = $"fallback-{lastFailure.Code}";
            if (hedged) index++;
        }
        ThrowRouteFailure(originalFailure ?? lastFailure ?? cooldownFailure ?? new(ProviderErrorKind.TransientFailure));
        return null;

        static bool Ready(PlaybackStartResult item) =>
            item.Stream != null || item.Error?.Code == LocalCapacityException.Code;

        // A song known at only one source waits for that source alone. When another source is found while it is still
        // starting, that source races it the way a second known source would.
        async Task<PlaybackStartResult> StartLaterSourceAsync(CancellationToken cancellation, CancellationToken abandonment)
        {
            var only = plan.Candidates[0];
            var none = new PlaybackStartResult(0, null, only.Context, only.TrackId ?? requestedTrack,
                new(ProviderErrorKind.TransientFailure), null);
            ProviderRoutePlan<IProviderStreamingCapability>? found;
            try { found = await laterSources!(cancellation); }
            catch (Exception error) when (!cancellation.IsCancellationRequested)
            {
                logger?.LogDebug("Other playback sources are unavailable ({ErrorType})", error.GetType().Name);
                return none;
            }
            var added = found?.Candidates.FirstOrDefault(candidate => IsAutomaticProvider(candidate.Provider.Id, policy) &&
                !attempted.Contains((candidate.Provider.Id, candidate.Context.Account?.AccountId, (candidate.TrackId ?? requestedTrack).Value)));
            if (added == null || await ReadPlaybackStartCandidateAsync(protocol, added, requestedTrack, quality, plan.Candidates.Count) is not { } fact) return none;
            // A lossy source still waits out the patience a lossless start is given, counted from the start of the play,
            // so a slow search does not add to it.
            var due = PlaybackStartPolicy.HedgeDelay(mode, quality, fact.Media, orderedMedia[0]);
            if (soleIsSlow && due <= PlaybackStartPolicy.HedgeDelay(mode)) due = TimeSpan.Zero;
            var patience = due - clock.GetElapsedTime(raceStarted);
            if (patience > TimeSpan.Zero) await Task.Delay(patience, clock, cancellation);
            plan = plan with { Candidates = [.. plan.Candidates, added] };
            orderedMedia.Add(fact.Media);
            laterSourceStarted = true;
            return await StartAsync(plan.Candidates.Count - 1, cancellation, abandonment);
        }

        async Task<PlaybackStartResult> StartAsync(int index, CancellationToken cancellation, CancellationToken abandonment)
        {
            var candidate = plan.Candidates[index];
            var track = candidate.TrackId ?? requestedTrack;
            attempted.Add((candidate.Provider.Id, candidate.Context.Account?.AccountId, track.Value));
            var scope = managedTrackCache?.ScopeFor(protocol, candidate.Context.Account?.AccountId, quality,
                candidate.Context.Account?.Revision) ?? new DownloadedSongMappingScope(candidate.Context.Account?.AccountId, quality);
            IDisposable? gate = null;
            CancellationTokenSource? abandoning = null;
            HttpResponseMessage? response = null;
            var transferred = false;
            var started = clock.GetTimestamp();
            try
            {
                if (managedTrackCache != null)
                {
                    gate = await managedTrackCache.BeginOpenAsync(track, scope, candidate.Context.Account?.Revision, false, cancellation,
                        originalDownload: protocol.IsOriginalDownload);
                    var cached = await OpenAvailableCacheAsync(protocol, candidate.Context, track, quality,
                        requestedRange?.Ranges.Single().From, false, requestedRange != null, cancellation);
                    if (cached != null)
                    {
                        if (qualityMode != "FastStart" && PlaybackStartPolicy.CompareQuality(cached.Lease.Media, orderedMedia[index]) < 0)
                        {
                            cached.Response.Dispose();
                        }
                        else
                        {
                            if (!CanDeliverCached(protocol, cached))
                            {
                                cached.Response.Dispose();
                                return new(index, null, candidate.Context, track, ProviderError.AudioProfileUnavailable(), null);
                            }
                            transferred = true;
                            return new(index, cached with { SelectionReason = $"{startReason}:managed-cache" },
                                candidate.Context, track, null, gate);
                        }
                    }
                }
                var candidateCooldownFailure = outcomes?.GetPlaybackCooldownFailure(candidate.Context, track, quality);
                if (candidateCooldownFailure != null)
                {
                    NoteCooldown(protocol, candidate.Context, track, quality, candidateCooldownFailure);
                    return new(index, null, candidate.Context, track, candidateCooldownFailure, null);
                }
                var deadline = startDeadline;
                var remaining = deadline - clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) throw new OperationCanceledException(cancellation);
                var budget = index + 1 < count && remaining > GetSourceStartTimeout() ? GetSourceStartTimeout() : remaining;
                using var timeout = new CancellationTokenSource(budget, clock);
                using var sourceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
                abandoning = CancellationTokenSource.CreateLinkedTokenSource(abandonment, timeout.Token, startDeadlineCancellation);
                var execution = new ProviderExecutionContext(candidate.Context.Actor, candidate.Context.ProviderId,
                    candidate.Context.Account, candidate.Context.Policy, candidate.Context.OperationId,
                    candidate.Context.CorrelationId, clock.GetUtcNow().Add(budget), sourceCancellation.Token, candidate.Context.IdempotencyKey)
                {
                    PlaybackAbandonment = abandoning.Token,
                    PlaybackTransferDeadline = candidate.Implementation is IProviderDownloadStreamingCapability ? transferDeadline : null
                };
                var leaseFailed = false;
                async Task<ProviderOutcome<ProviderStreamLease>> ResolveAsync()
                {
                    var resolved = await candidate.Implementation.GetStreamLeaseAsync(execution, new(track, quality, requestedRange?.Ranges.Single().From) { PreferOriginalContainer = protocol.IsOriginalDownload });
                    leaseFailed = !resolved.IsSuccess;
                    return resolved;
                }
                async Task<HttpResponseMessage> OpenAtAsync(ProviderStreamLease lease, RangeHeaderValue? range,
                    EntityTagHeaderValue? tag, CancellationToken token)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
                    if (range != null && lease.SupportsByteRanges) request.Headers.Range = range;
                    if (tag != null) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
                    var pending = lease.ProtectedResponseFactory != null ? lease.ProtectedResponseFactory(request, token) :
                        httpClientFactory.CreateClient(StreamingClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    try { return await pending.WaitAsync(token); }
                    catch
                    {
                        _ = pending.ContinueWith(completed =>
                        {
                            if (completed.IsCompletedSuccessfully) completed.Result.Dispose();
                            else _ = completed.Exception;
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        throw;
                    }
                }
                ProviderOutcome<(HttpResponseMessage Response, ProviderStreamLease Lease)> outcome;
                try
                {
                    outcome = await OpenCandidateAsync(ResolveAsync,
                        lease => OpenAtAsync(lease, requestedRange, null, sourceCancellation.Token), false, requestedRange, sourceCancellation.Token,
                        await ExpectedPlaybackDurationAsync(execution, track, requestedTrack), protocol.AudioDelivery,
                        async (_, offset, end, token) =>
                        {
                            var refreshed = await candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(execution, token, opening: true), new(track, quality, offset) { PreferOriginalContainer = protocol.IsOriginalDownload });
                            if (!refreshed.IsSuccess) ThrowRouteFailure(refreshed.Error!);
                            return await OpenAtAsync(refreshed.RequireValue(), new(offset, end), null, token);
                        }, candidate.Provider.Id);
                }
                catch (OperationCanceledException) when (abandonment.IsCancellationRequested && !protocol.CancellationToken.IsCancellationRequested)
                {
                    if (Volatile.Read(ref localCapacity) == 0)
                        outcomes?.ObservePlayback(execution, track, quality, new(ProviderErrorKind.TransientFailure), clock.GetElapsedTime(started));
                    throw;
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(new(ProviderErrorKind.TransientFailure)); }
                if (timeout.IsCancellationRequested && outcome.Error?.Kind == ProviderErrorKind.Canceled)
                    outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(new(ProviderErrorKind.TransientFailure));
                if (outcome.IsSuccess) response = outcome.RequireValue().Response;
                if (abandonment.IsCancellationRequested)
                {
                    if (!outcome.IsSuccess)
                        outcomes?.ObservePlayback(execution, track, quality, new(ProviderErrorKind.TransientFailure), clock.GetElapsedTime(started));
                    abandonment.ThrowIfCancellationRequested();
                }
                cancellation.ThrowIfCancellationRequested();
                if (outcome.Error?.Code == LocalCapacityException.Code) Interlocked.Exchange(ref localCapacity, 1);
                if (outcome.Error?.Code != "audio-profile-unavailable") outcomes?.ObservePlayback(execution, track, quality, outcome.Error, clock.GetElapsedTime(started),
                    outcome.IsSuccess ? outcome.RequireValue().Lease.Media : null);
                if (!leaseFailed && outcome.Error?.Code != "audio-profile-unavailable") outcomes?.Observe(execution, ProviderCapabilityKind.Streaming, outcome.Error, clock.GetElapsedTime(started));
                if (!outcome.IsSuccess)
                {
                    NoteAttempt(protocol, candidate.Provider.Id, outcome.Error, timedOut: timeout.IsCancellationRequested);
                    return new(index, null, execution, track, outcome.Error, null);
                }
                var lease = outcome.RequireValue().Lease;
                response = outcome.RequireValue().Response;
                var failureReported = 0;
                var sourceFacts = new PlaybackFileFacts();
                void Failed()
                {
                    if (Interlocked.Exchange(ref failureReported, 1) != 0) return;
                    sourceFacts.Failed = true;
                    var failure = new ProviderError(ProviderErrorKind.TransientFailure);
                    outcomes?.ObservePlayback(execution, track, quality, failure, clock.GetElapsedTime(started));
                    outcomes?.Observe(execution, ProviderCapabilityKind.Streaming, failure, clock.GetElapsedTime(started));
                    logger?.LogInformation("Playback source {Provider} stopped after opening ({FailureCode})", candidate.Provider.Id, failure.Code);
                }
                async Task<HttpResponseMessage> ResumeAsync(long offset, long? end, EntityTagHeaderValue tag, CancellationToken token)
                {
                    var renewed = await candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(execution, token), new(track, quality, offset) { PreferOriginalContainer = protocol.IsOriginalDownload });
                    if (!renewed.IsSuccess) ThrowRouteFailure(renewed.Error!);
                    return await OpenAtAsync(renewed.RequireValue(), new(offset, end), tag, token);
                }
                await ProviderPlaybackStream.AttachAsync(response, lease.SupportsByteRanges, ResumeAsync, Failed, clock, streamCancellation);
                sourceFacts.ExpectedDurationSeconds = await ExpectedPlaybackDurationAsync(execution, track, requestedTrack);
                sourceFacts.SourceFailed = Failed;
                async Task<HttpResponseMessage> FullAsync(CancellationToken token)
                {
                    var full = await OpenCandidateAsync(
                        () => candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(execution, token), new(track, quality) { PreferOriginalContainer = protocol.IsOriginalDownload }),
                        selected => OpenAtAsync(selected, null, null, token), false, null, token, sourceFacts.ExpectedDurationSeconds);
                    if (!full.IsSuccess) ThrowRouteFailure(full.Error!);
                    var complete = full.RequireValue();
                    sourceFacts.Measured = PrefetchedStream.Facts(complete.Response.Content);
                    sourceFacts.Media = sourceFacts.Measured?.Media ?? complete.Lease.Media;
                    await ProviderPlaybackStream.AttachAsync(complete.Response, complete.Lease.SupportsByteRanges, ResumeAsync, Failed, clock, token);
                    return complete.Response;
                }
                var reason = string.Join(':', fallbackReason ?? startReason,
                    execution.Account?.ResolutionReason ?? "account-free", "remote");
                var stream = new ProtocolProviderStream(response, lease, candidate.Provider.Id, track.Value,
                    execution.Account?.AccountId, EffectiveQuality: quality, SelectionReason: reason,
                    ServingAccountRevision: execution.Account?.Revision)
                { FileFacts = sourceFacts, OpenOriginalResponseAsync = FullAsync };
                transferred = true;
                return new(index, stream, execution, track, null, gate, abandoning);
            }
            finally
            {
                if (!transferred)
                {
                    if (clock.GetUtcNow() >= startDeadline && !streamCancellation.IsCancellationRequested)
                        abandoning?.Cancel();
                    response?.Dispose();
                    gate?.Dispose();
                    abandoning?.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Notes, for the listener's playback status, a source that did not serve this play: why it could not, or that it
    /// was skipped while paused and for how long. Reads, previews and preparation are not plays.
    /// </summary>
    private static void NoteAttempt(ProtocolExecutionContext protocol, string provider, ProviderError? error,
        bool timedOut = false, bool paused = false, TimeSpan? wait = null)
    {
        if (protocol.IsReadOnly || protocol.IsPreparation || PlaybackStartTimings.Current is not { Enabled: true } timing) return;
        if (paused) timing.Attempt(provider, PlaybackAttemptOutcome.Paused, PlaybackAttemptOutcome.Seconds(wait));
        else if (error != null && PlaybackAttemptOutcome.Of(error, timedOut) is { } outcome)
            timing.Attempt(provider, outcome, PlaybackAttemptOutcome.RetryAfterSeconds(error));
    }

    /// <summary>
    /// Notes a source skipped because this song failed there moments ago. A source that lacks the song stays "not found";
    /// any other failure pauses the song there until the wait it asked for has passed.
    /// </summary>
    private void NoteCooldown(ProtocolExecutionContext protocol, ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality, ProviderError? failure = null)
    {
        if (outcomes == null || (failure ??= outcomes.GetPlaybackCooldownFailure(context, track, quality)) is not { } error) return;
        if (error.Kind == ProviderErrorKind.NotFound) NoteAttempt(protocol, context.ProviderId, error);
        else NoteAttempt(protocol, context.ProviderId, error, paused: true,
            wait: outcomes.GetPlaybackCooldownRemaining(context, track, quality) ?? error.RetryAfter);
    }

    private sealed class PlaybackStartResult(int index, ProtocolProviderStream? stream,
        ProviderExecutionContext execution, ProviderExternalResourceId track, ProviderError? error, IDisposable? gate,
        CancellationTokenSource? abandonment = null) : IDisposable
    {
        public int Index { get; } = index;
        public ProtocolProviderStream? Stream { get; private set; } = stream;
        public ProviderExecutionContext Execution { get; } = execution;
        public ProviderExternalResourceId Track { get; } = track;
        public ProviderError? Error { get; } = error;
        public ProtocolProviderStream TakeStream()
        {
            var result = Stream!;
            Stream = null;
            return result;
        }
        public void Dispose() { Stream?.Response.Dispose(); gate?.Dispose(); abandonment?.Dispose(); }
    }
}
