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
    /// <summary>
    /// One source asked for a song's audio, and asked again for the rest when the connection breaks or for the whole file
    /// when it is to be saved.
    /// </summary>
    private sealed class SourceAudio(ProtocolProviderGateway gateway, ProviderRouteCandidate<IProviderStreamingCapability> candidate,
        ProviderExecutionContext execution, ProviderExternalResourceId track, ProviderAudioQuality requestedQuality,
        ProviderAudioQuality quality)
    {
        private int failureReported;

        public bool HeadOnly { get; init; }
        public long Started { get; init; } = gateway.clock.GetTimestamp();
        public TimeSpan Elapsed => gateway.clock.GetElapsedTime(Started);
        public PlaybackFileFacts Facts { get; } = new();
        /// <summary>The source refused before it was asked for any audio.</summary>
        public bool LeaseFailed { get; private set; }

        public Task<SourceOutcome> OpenAsync(RangeHeaderValue? range, double? expectedDuration,
            ProviderAudioDeliveryRequest? delivery, CancellationToken token) =>
            gateway.OpenCandidateAsync(async () =>
                {
                    var lease = await candidate.Implementation.GetStreamLeaseAsync(execution, new(track, quality, range?.Ranges.Single().From));
                    LeaseFailed = !lease.IsSuccess;
                    return lease;
                },
                lease => RequestAsync(lease, range, null, token), HeadOnly, range, token, expectedDuration, delivery,
                async (offset, end, verifying) =>
                {
                    var lease = await RenewAsync(offset, verifying, opening: true);
                    return await RequestAsync(lease, new(offset, end), null, verifying);
                }, candidate.Provider.Id);

        /// <summary>Lets the response carry on from the source when its connection breaks.</summary>
        public Task ContinueWhenBrokenAsync(HttpResponseMessage response, ProviderStreamLease lease, CancellationToken token) =>
            ProviderPlaybackStream.AttachAsync(response, lease.SupportsByteRanges, ResumeAsync, Failed, gateway.clock, token);

        public ProtocolProviderStream ToStream(HttpResponseMessage response, ProviderStreamLease lease, string reason, bool canReopen = true)
        {
            Facts.SourceFailed = Failed;
            return new(response, lease, candidate.Provider.Id, track.Value, execution.Account?.AccountId, EffectiveQuality: quality,
                SelectionReason: reason, ServingAccountRevision: execution.Account?.Revision)
            { FileFacts = Facts, OpenOriginalResponseAsync = canReopen ? OpenWholeAsync : null };
        }

        private async Task<HttpResponseMessage> RequestAsync(ProviderStreamLease lease, RangeHeaderValue? range,
            EntityTagHeaderValue? tag, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HeadOnly ? HttpMethod.Head : HttpMethod.Get, lease.ProtectedSourceUri);
            if (range != null && lease.SupportsByteRanges) request.Headers.Range = range;
            if (tag != null) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
            var pending = lease.ProtectedResponseFactory != null ? lease.ProtectedResponseFactory(request, token) :
                gateway.httpClientFactory.CreateClient(StreamingClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            try { return await pending.WaitAsync(token); }
            catch
            {
                // An answer that still arrives is closed, since nobody reads it.
                _ = pending.ContinueWith(completed =>
                {
                    if (completed.IsCompletedSuccessfully) completed.Result.Dispose();
                    else _ = completed.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }

        private async Task<HttpResponseMessage> ResumeAsync(long offset, long? end, EntityTagHeaderValue tag, CancellationToken token) =>
            await RequestAsync(await RenewAsync(offset, token), new(offset, end), tag, token);

        private async Task<HttpResponseMessage> OpenWholeAsync(CancellationToken token)
        {
            var outcome = await gateway.OpenCandidateAsync(
                () => candidate.Implementation.GetStreamLeaseAsync(Renewed(token), new(track, quality)),
                selected => RequestAsync(selected, null, null, token), false, null, token,
                Facts.ExpectedDurationSeconds, timingProvider: candidate.Provider.Id);
            if (!outcome.IsSuccess) ThrowRouteFailure(outcome.Error!);
            var (response, lease) = outcome.RequireValue();
            Facts.Measured = PrefetchedStream.Facts(response.Content);
            Facts.Media = Facts.Measured?.Media ?? lease.Media;
            try
            {
                await ContinueWhenBrokenAsync(response, lease, token);
                return response;
            }
            catch { response.Dispose(); throw; }
        }

        private async Task<ProviderStreamLease> RenewAsync(long offset, CancellationToken token, bool opening = false)
        {
            var renewed = await candidate.Implementation.GetStreamLeaseAsync(Renewed(token, opening), new(track, quality, offset));
            if (!renewed.IsSuccess) ThrowRouteFailure(renewed.Error!);
            return renewed.RequireValue();
        }

        // The play that opened the source may be long over when it is asked again, so that has a time limit of its own.
        private ProviderExecutionContext Renewed(CancellationToken token, bool opening = false)
        {
            var deadline = gateway.clock.GetUtcNow().Add(ProgressiveCachingStream.SeekWaitTimeout);
            if (opening && execution.Deadline < deadline) deadline = execution.Deadline;
            return Until(execution, deadline, token) with
            {
                PlaybackAbandonment = opening ? execution.PlaybackAbandonment : CancellationToken.None,
                PlaybackTransferDeadline = execution.PlaybackTransferDeadline
            };
        }

        private void Failed()
        {
            if (Interlocked.Exchange(ref failureReported, 1) != 0) return;
            Facts.Failed = true;
            var error = new ProviderError(ProviderErrorKind.TransientFailure);
            gateway.outcomes?.ObservePlayback(execution, track, requestedQuality, error, Elapsed);
            gateway.outcomes?.Observe(execution, ProviderCapabilityKind.Streaming, error, Elapsed);
            gateway.logger?.LogInformation("Playback source {Provider} stopped after opening ({FailureCode})", candidate.Provider.Id, error.Code);
        }
    }

    /// <summary>The same caller, account and policy with another time limit.</summary>
    private static ProviderExecutionContext Until(ProviderExecutionContext context, DateTimeOffset deadline, CancellationToken token) =>
        new(context.Actor, context.ProviderId, context.Account, context.Policy, context.OperationId, context.CorrelationId,
            deadline, token, context.IdempotencyKey);

    private static ProviderStreamLease WithMedia(ProviderStreamLease lease, ProviderMediaFormat media) =>
        new(lease.LeaseId, lease.ProtectedSourceUri, lease.ExpiresAt, lease.SupportsByteRanges, lease.SupportsSeeking, media,
            lease.RetryBehavior, lease.ProtectedResponseFactory, lease.QualityDowngradeReason);

    private async Task<SourceOutcome> OpenCandidateAsync(
        Func<Task<ProviderOutcome<ProviderStreamLease>>> resolve, Func<ProviderStreamLease, Task<HttpResponseMessage>> open,
        bool headOnly, RangeHeaderValue? requestedRange, CancellationToken cancellationToken,
        double? expectedDuration = null, ProviderAudioDeliveryRequest? delivery = null,
        Func<long, long?, CancellationToken, Task<HttpResponseMessage>>? openVerificationRange = null, string? timingProvider = null)
    {
        var started = clock.GetTimestamp();
        var outcome = "failed";
        try
        {
            var result = await OpenCandidateCoreAsync(resolve, open, headOnly, requestedRange, cancellationToken,
                expectedDuration, delivery, openVerificationRange, timingProvider);
            outcome = result.Error?.Code ?? "ready";
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            var error = new ProviderError(ProviderErrorKind.Unauthorized);
            outcome = error.Code;
            return SourceOutcome.Failure(error);
        }
        catch (OperationCanceledException) { outcome = "canceled"; throw; }
        finally
        {
            if (!headOnly) logger?.LogInformation("Playback start attempt {Provider}: {Outcome} in {ElapsedMs} ms",
                timingProvider ?? "unknown", outcome, Math.Round(clock.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private async Task<SourceOutcome> OpenCandidateCoreAsync(
        Func<Task<ProviderOutcome<ProviderStreamLease>>> resolve, Func<ProviderStreamLease, Task<HttpResponseMessage>> open,
        bool headOnly, RangeHeaderValue? requestedRange, CancellationToken cancellationToken,
        double? expectedDuration = null, ProviderAudioDeliveryRequest? delivery = null,
        Func<long, long?, CancellationToken, Task<HttpResponseMessage>>? openVerificationRange = null, string? timingProvider = null)
    {
        ProviderStreamLease? lease = null;
        ProviderError error = new(ProviderErrorKind.TransientFailure);
        PlaybackStartTimings.Current?.Selected();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var retryTiming = attempt > 0 ? PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Retry, timingProvider) : null;
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage? response = null;
            var transferred = false;
            try
            {
                if (lease == null || lease.RetryBehavior == ProviderStreamRetryBehavior.RefreshLease)
                {
                    using var leaseTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Lease, timingProvider);
                    var result = await resolve().WaitAsync(cancellationToken);
                    if (!result.IsSuccess) return SourceOutcome.Failure(result.Error!);
                    lease = result.RequireValue();
                }
                using (PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Source, timingProvider))
                    response = await open(lease);
                if (response.IsSuccessStatusCode)
                {
                    if (!headOnly && !StreamByteRanges.Matches(response, requestedRange))
                    {
                        error = new(ProviderErrorKind.IncompatibleMedia);
                        break;
                    }
                    if (response.StatusCode == HttpStatusCode.OK && (!lease.SupportsByteRanges || requestedRange != null))
                    {
                        response.Headers.AcceptRanges.Clear();
                        response.Content.Headers.ContentRange = null;
                    }
                    response.Content.Headers.ContentType ??= new MediaTypeHeaderValue(lease.Media.MimeType);
                    var expectedMedia = lease.Media;
                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if ((mediaType == null || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                        mediaType is "application/octet-stream" or "video/mp4") &&
                        (headOnly || await PrefetchedStream.PrepareAsync(response, cancellationToken).WaitAsync(cancellationToken)))
                    {
                        using var verificationTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Verify, timingProvider);
                        var measured = PrefetchedStream.Facts(response.Content);
                        if (!headOnly)
                        {
                            var verified = await streamVerifier.VerifyPrefixAsync(response, expectedMedia, expectedDuration,
                                cancellationToken, openVerificationRange);
                            if (!verified.IsSuccess) { error = verified.Error!; break; }
                            measured = verified.RequireValue();
                        }
                        if (measured != null)
                        {
                            var media = measured.Media;
                            if (media.Codec == "unknown" && ProviderAudioDeliveryRequest.Container(media.Container) == ProviderAudioDeliveryRequest.Container(lease.Media.Container))
                                media = new(media.MimeType, media.Container, lease.Media.Codec, lease.Media.Bitrate,
                                    lease.Media.SampleRate, lease.Media.BitDepth, lease.Media.Channels);
                            lease = WithMedia(lease, media);
                        }
                        if (!headOnly && delivery?.Evaluate(lease.Media) is { Supported: false } &&
                            ProviderAudioTranscoder.Plan(delivery, lease.Media) == null)
                        {
                            error = ProviderError.AudioProfileUnavailable();
                            break;
                        }
                        transferred = true;
                        return SourceOutcome.Success((response, lease));
                    }
                    error = new(ProviderErrorKind.IncompatibleMedia);
                    break;
                }
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    var range = response.Content.Headers.ContentRange;
                    error = requestedRange != null && range is { HasRange: false, Length: { } length } &&
                        range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
                        !StreamByteRanges.TryResolve(requestedRange, length, out _, out _)
                            ? ProviderError.StreamRangeUnavailable() : new(ProviderErrorKind.IncompatibleMedia);
                    break;
                }
                var retryAfter = response.Headers.RetryAfter;
                error = response.StatusCode == HttpStatusCode.TooManyRequests ? new(ProviderErrorKind.RateLimited,
                    retryAfter?.Delta ?? (retryAfter?.Date is { } retryDate
                        ? TimeSpan.FromSeconds(Math.Max(0, (retryDate - DateTimeOffset.UtcNow).TotalSeconds)) : TimeSpan.FromSeconds(30))) :
                    StreamError(response.StatusCode);
                if (!ShouldRetry(lease, response.StatusCode)) break;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                error = exception is HttpRequestException { StatusCode: { } status }
                    ? StreamError(status) : new(ProviderErrorKind.TransientFailure);
                if (lease?.RetryBehavior is null or ProviderStreamRetryBehavior.DoNotRetry ||
                    exception is HttpRequestException { StatusCode: { } failedStatus } && !ShouldRetry(lease, failedStatus)) break;
            }
            finally
            {
                if (!transferred) response?.Dispose();
            }
        }
        return SourceOutcome.Failure(error);
    }

    private static ProviderError StreamError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.Gone => ProviderError.TrackUnavailable(),
        HttpStatusCode.Unauthorized => new(ProviderErrorKind.Unauthorized),
        HttpStatusCode.Forbidden => ProviderError.TrackUnavailable(ProviderErrorKind.Forbidden),
        HttpStatusCode.TooManyRequests => new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(30)),
        HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => new(ProviderErrorKind.TransientFailure),
        _ => new(ProviderErrorKind.PermanentFailure)
    };

    private static bool ShouldRetry(ProviderStreamLease lease, HttpStatusCode statusCode) =>
        lease.RetryBehavior != ProviderStreamRetryBehavior.DoNotRetry &&
        (statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
         statusCode >= HttpStatusCode.InternalServerError ||
         lease.RetryBehavior == ProviderStreamRetryBehavior.RefreshLease &&
         statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
}
