using allstarr.Core.Playback;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Services.Local;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Core.Music;

/// <summary>
/// Opens a provider song for a protocol stream request: the routed source is opened once,
/// complete responses may be kept in the managed cache, and the response keeps the client's
/// range and HEAD semantics. Failures propagate so each protocol can describe them its own way.
/// </summary>
public sealed class ProviderStreamOpener(
    IProtocolProviderGateway providers,
    ProtocolStreamingResponseAdapter responses,
    ManagedTrackCacheService? cache = null,
    PlaybackDeliveryActivityStore? activity = null,
    ILogger<ProviderStreamOpener>? logger = null,
    ProviderStreamAdmission? admission = null,
    MediaConversionGate? conversions = null,
    PlaybackStartTimingStore? timings = null,
    PlayTraceService? traces = null)
{
    internal static readonly IReadOnlySet<string> PreparationProviders = new HashSet<string>(StringComparer.Ordinal)
    { ProviderIds.AppleMusicKit, ProviderIds.AppleDownload };

    public async Task PrepareAsync(ProtocolExecutionContext context, string itemId)
    {
        if (!context.IsPreparation || cache?.CanPrepare(context) != true) return;
        using var capacity = admission?.TryEnter(context);
        if (admission != null && capacity == null) return;
        var (external, provider, kind, id) = LocalLibraryService.ParseExternalResource(itemId);
        if (!external || kind != "song" || provider == null || id == null) return;
        if (!await cache.HasPreparationSpaceAsync(context.CancellationToken)) return;
        var started = Stopwatch.GetTimestamp();
        var outcome = "skipped";
        long bytes = 0;
        var selected = PreparationProviders.Contains(provider) ? provider : "unknown";
        try
        {
            if (context.AudioDelivery?.RequestError is { } invalid) throw new ProviderAudioProfileException(invalid);
            var quality = context.AudioDelivery?.Quality is { } requested && requested != ProviderAudioQuality.Any
                ? requested : context.PreparationQuality;
            var routed = await providers.OpenStreamAsync(context, provider, id, quality, null);
            if (routed == null) return;
            using var response = routed.Response;
            selected = routed.ServingProviderId;
            if (context.AudioDelivery?.Decide(routed.FileFacts.Media ?? routed.Lease.Media) is { Supported: false } rejected)
                throw new ProviderAudioProfileException(rejected.Error!);
            if (routed.IsCached || !PreparationProviders.Contains(selected) || !response.IsSuccessStatusCode) return;
            var servingId = routed.ServingExternalId ?? id;
            Task<allstarr.Models.Domain.Song?>? metadata = null;
            Task<allstarr.Models.Domain.Song?> Metadata() => metadata ??= providers.GetSongAsync(context, selected, servingId);
            StreamDurationGuidance.Attach(routed, Metadata);
            await cache.WrapAsync(routed, context, selected, servingId, false, Metadata, context.CancellationToken);
            if (ManagedTrackCacheService.SeekRung(response.Content) == null) return;
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken,
                ManagedTrackCacheService.PlaybackStarted(response.Content));
            var stream = await response.Content.ReadAsStreamAsync(reading.Token);
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, reading.Token)) != 0) bytes += read;
            outcome = "completed";
        }
        catch (OperationCanceledException) { outcome = "cancelled"; }
        catch { outcome = context.CancellationToken.IsCancellationRequested ? "cancelled" : "failed"; }
        finally
        {
            logger?.LogInformation("Upcoming song preparation {Provider} {Outcome} in {ElapsedMilliseconds} ms ({Bytes} bytes)",
                selected, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds, bytes);
        }
    }

    /// <summary>
    /// What an app that asks before it plays is told. A song whose own source can't be asked right now counts as
    /// playable: another source may have it, which only a play finds out, and an app that is told no never starts one.
    /// </summary>
    public async Task<ProviderAudioDeliveryDecision> InspectAsync(
        ProtocolExecutionContext context,
        string providerId,
        string externalId,
        ProviderAudioDeliveryRequest request)
    {
        ProtocolProviderStream? routed = null;
        try { routed = await InspectSourceAsync(context, providerId, externalId, request.Quality); }
        catch (Exception error) when (!context.CancellationToken.IsCancellationRequested)
        {
            logger?.LogInformation("A {Provider} song's format isn't known before it plays ({ErrorType})", providerId, error.GetType().Name);
        }
        using var response = routed?.Response;
        return response is { IsSuccessStatusCode: true }
            ? request.Decide(routed!.FileFacts.Media ?? routed.Lease.Media, response.Content.Headers.ContentLength)
            : request.DecideUnknown();
    }

    /// <summary>
    /// What a start would be served from, without starting it. A service that fetches a song before it can say what
    /// the song is answers with what it knows beforehand; <paramref name="held"/> asks first for the copy the server
    /// holds, whose file says its real format.
    /// </summary>
    internal Task<ProtocolProviderStream?> InspectSourceAsync(ProtocolExecutionContext context, string providerId,
        string externalId, ProviderAudioQuality quality, bool held = false) => providers.OpenStreamAsync(
            context with { IsReadOnly = true, AudioDelivery = held ? new() : null }, providerId, externalId, quality, null, true);

    public async Task<IActionResult> OpenAsync(
        HttpContext http,
        ProtocolExecutionContext context,
        string providerId,
        string externalId,
        ProviderAudioQuality quality,
        ProviderAudioDeliveryRequest? delivery = null,
        bool preserveSourceBytes = false,
        Action<ProviderMediaFormat, string>? serving = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(context);
        var itemId = context.RequestedItemId ?? $"ext-{providerId}-song-{externalId}";
        var wanted = context.IsOriginalDownload ? null : delivery ?? context.AudioDelivery;
        var play = new Play(http, context with { AudioDelivery = wanted }, itemId, providerId, externalId,
            context.IsOriginalDownload ? ProviderAudioQuality.Any : quality, wanted, preserveSourceBytes);
        using var place = new StreamPlace(admission?.TryEnter(context));
        if (admission != null && place.Lease == null)
        {
            Interrupted(play);
            LocalCapacityException.MarkResponse(http.Response);
            throw new LocalCapacityException("provider-stream");
        }
        try { return await OpenAdmittedAsync(play, context, place, serving); }
        catch (Exception error) when (error is ProviderAudioProfileException or ProviderAudioOffsetException)
        {
            Refused(play.Context, itemId, wanted, error);
            throw;
        }
        catch (LocalCapacityException)
        {
            PlaybackStartTimings.Current?.Refuse(LocalCapacityException.Code);
            Interrupted(play);
            LocalCapacityException.MarkResponse(http.Response);
            throw;
        }
        catch (Exception error)
        {
            if (LocalCapacityException.IsLocal(error)) PlaybackStartTimings.Current?.Refuse(LocalCapacityException.Code);
            Interrupted(play);
            throw;
        }
    }

    // What an app asked to hear, and how it wants it delivered.
    private sealed record Play(HttpContext Http, ProtocolExecutionContext Context, string ItemId, string ProviderId, string ExternalId,
        ProviderAudioQuality Quality, ProviderAudioDeliveryRequest? Delivery, bool PreserveSourceBytes)
    {
        public bool HeadOnly => HttpMethods.IsHead(Http.Request.Method);
        public bool TimeSeek => Delivery?.StartTimeTicks > 0;
    }

    // The play's place among the running streams. Once there is an answer, the answer gives it back when it ends.
    private sealed class StreamPlace(IDisposable? lease) : IDisposable
    {
        public IDisposable? Lease { get; private set; } = lease;
        public void HandOver() => Lease = null;
        public void Dispose() => Lease?.Dispose();
    }

    private void Interrupted(Play play, ProtocolProviderStream? stream = null)
    {
        if (play.HeadOnly || play.Http.RequestAborted.IsCancellationRequested) return;
        activity?.StreamInterrupted(play.Context, play.ItemId, stream);
        // A source that stopped part way through the song is named in the play's record.
        if (stream != null)
            PlaybackStartTimings.Current?.Attempt(stream.ServingProviderId, PlaybackAttemptOutcome.Interrupted, null);
    }

    private async Task<IActionResult> OpenAdmittedAsync(Play play, ProtocolExecutionContext asked, StreamPlace place,
        Action<ProviderMediaFormat, string>? serving)
    {
        var (http, context, delivery) = (play.Http, play.Context, play.Delivery);
        var timing = PlaybackStartTimings.Current;
        var timed = timing != null && timings != null && !play.HeadOnly;
        if (timed)
        {
            timing!.Enable();
            timing.FromStart(PlaybackStartPhase.Request);
            timing.Asked(http.Request.Headers.Range.ToString());
        }
        using var openingTiming = timed ? timing!.Measure(PlaybackStartPhase.Opening) : null;
        if (timed) await BeginPlayAsync(timing!, http, asked, play.ItemId, play.ProviderId, play.ExternalId);
        if (delivery?.InvalidTimeOffset == true || delivery?.StartTimeTicks < 0)
            throw new ProviderAudioOffsetException("Invalid audio time offset.", HttpStatusCode.BadRequest);
        if (delivery?.RequestError is { } invalid) throw new ProviderAudioProfileException(invalid);
        openingTiming?.Dispose();
        var routed = await providers.OpenStreamAsync(
            context,
            play.ProviderId,
            play.ExternalId,
            play.Quality,
            !play.TimeSeek && http.Request.Headers.Range.ToString() is { Length: > 0 } range ? range : null,
            play.HeadOnly && !play.TimeSeek);
        timing?.Recovered();
        if (routed == null)
        {
            Interrupted(play);
            return await NoSourceAsync(http, context, play.ProviderId, play.ExternalId);
        }
        if (!routed.Response.IsSuccessStatusCode)
        {
            Interrupted(play);
            var status = (int)routed.Response.StatusCode;
            routed.Response.Dispose();
            return new StatusCodeResult(status);
        }

        if (traces != null && timing?.Enabled == true) await TraceRouteAsync(timing, context, play.ProviderId, play.ExternalId, routed);
        using var deliveryTiming = timing?.Measure(PlaybackStartPhase.Delivery);
        var sourceMedia = routed.FileFacts.Media ?? routed.Lease.Media;
        if (delivery != null && ProviderAudioTranscoder.Plan(delivery, sourceMedia) != null &&
            routed.Response.StatusCode == HttpStatusCode.PartialContent && !play.HeadOnly)
        {
            routed = await ReopenWholeAsync(play, routed);
            if (routed == null) return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            sourceMedia = PrefetchedStream.Facts(routed.Response.Content)?.Media ?? routed.FileFacts.Media ?? routed.Lease.Media;
        }
        if (delivery?.Decide(sourceMedia) is { Supported: false } rejected)
        {
            routed.Response.Dispose();
            throw new ProviderAudioProfileException(rejected.Error!);
        }
        try { return await DeliverAsync(play, routed, sourceMedia, timing, deliveryTiming, place, serving); }
        catch
        {
            routed.Response.Dispose();
            throw;
        }
    }

    // A conversion needs the song from its start, not the part the app asked for. Null when it can't be opened again.
    private async Task<ProtocolProviderStream?> ReopenWholeAsync(Play play, ProtocolProviderStream part)
    {
        ProtocolProviderStream? whole;
        try
        {
            whole = cache == null && part.OpenOriginalResponseAsync != null
                ? part with { Response = await part.OpenOriginalResponseAsync(play.Http.RequestAborted) }
                : await providers.OpenStreamAsync(play.Context, play.ProviderId, play.ExternalId, play.Quality, null, false);
        }
        finally { part.Response.Dispose(); }
        if (whole?.Response.IsSuccessStatusCode == true) return whole;
        Interrupted(play);
        whole?.Response.Dispose();
        return null;
    }

    private async Task<IActionResult> DeliverAsync(Play play, ProtocolProviderStream routed, ProviderMediaFormat sourceMedia,
        PlaybackStartTimings? timing, IDisposable? deliveryTiming, StreamPlace place, Action<ProviderMediaFormat, string>? serving)
    {
        var (http, context, delivery) = (play.Http, play.Context, play.Delivery);
        var (headOnly, timeSeek) = (play.HeadOnly, play.TimeSeek);
        var conversion = delivery == null ? null : ProviderAudioTranscoder.Plan(delivery, sourceMedia);
        var servingId = routed.ServingExternalId ?? play.ExternalId;
        Task<allstarr.Models.Domain.Song?>? metadataTask = null;
        Task<allstarr.Models.Domain.Song?> Metadata() => metadataTask ??= providers.GetSongAsync(
            context.IsOriginalDownload ? context with { IsReadOnly = true } : context, routed.ServingProviderId, servingId);
        void Selected(string rung) => activity?.SeekRungSelected(context, play.ItemId, routed.EffectiveQuality, routed, rung);
        if (!headOnly || timeSeek)
            StreamDurationGuidance.Attach(routed, Metadata, Selected, keepsSourceBytes: context.IsOriginalDownload || play.PreserveSourceBytes);
        if (cache != null)
            await cache.WrapAsync(routed, context, routed.ServingProviderId, servingId, headOnly && !timeSeek, Metadata, http.RequestAborted);
        if (!headOnly && (conversion != null || timeSeek))
        {
            await ManagedTrackCacheService.PrepareForConversionAsync(routed.Response.Content, http.RequestAborted, useDownloadCompletion: false);
            sourceMedia = routed.FileFacts.Media ?? PrefetchedStream.Facts(routed.Response.Content)?.Media ?? routed.Lease.Media;
            conversion = ProviderAudioTranscoder.Plan(delivery!, sourceMedia);
            if (delivery!.Decide(sourceMedia) is { Supported: false } incompatible)
                throw new ProviderAudioProfileException(incompatible.Error!);
        }
        var cacheRung = ManagedTrackCacheService.SeekRung(routed.Response.Content);
        if (!context.IsOriginalDownload && !headOnly && cacheRung != null) Selected(cacheRung);
        timing?.ObserveMedia(() => routed.FileFacts.Measured);
        timing?.Receive(routed.FileFacts.Measured ?? new(sourceMedia));
        timing?.Deliver(delivery, conversion);
        if (conversion != null)
        {
            var duration = Duration(routed);
            if (headOnly) ProviderAudioTranscoder.ApplyHead(routed.Response, http.Response, conversion, delivery!.StartTimeTicks, duration);
            else await ProviderAudioTranscoder.ApplyAsync(routed.Response, http.Response, conversion, conversions, http.RequestAborted, delivery!.StartTimeTicks, duration);
            Selected("transcoded");
        }
        else if (timeSeek)
        {
            await ProviderAudioTimeSeek.ApplyAsync(routed.Response, http.Response, delivery!.StartTimeTicks, conversions, http.RequestAborted,
                routed.FileFacts.Media ?? routed.Lease.Media, routed.FileFacts.Measured?.DurationSeconds);
            Selected("time-seek");
        }
        var result = await responses.CreateAsync(http, routed.Response, http.RequestAborted,
            enableRangeProcessing: conversion == null && (timeSeek || routed.IsCached || cacheRung != null), providerStream: true, responseLease: place.Lease,
            interrupted: () => Interrupted(play, routed));
        place.HandOver();
        deliveryTiming?.Dispose();
        timing?.Sending();
        if (!headOnly) serving?.Invoke(conversion?.Media ?? sourceMedia, routed.ServingProviderId);
        return result;
    }

    private async Task BeginPlayAsync(PlaybackStartTimings timing, HttpContext http, ProtocolExecutionContext context,
        string itemId, string providerId, string externalId)
    {
        timing.BeginPlay(context, itemId);
        if (traces != null && !context.IsReadOnly && !context.IsPreparation)
        {
            try
            {
                await traces.CaptureAsync(timing, context, providerId, externalId);
                if (!context.IsOriginalDownload && providers is ProtocolProviderGateway gateway &&
                    await gateway.GetStoredSongAsync(context, providerId, externalId) is { } presented)
                    timing.Present(presented);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { logger?.LogDebug("Playback trace context is unavailable ({ErrorType})", error.GetType().Name); }
        }
        http.Response.Headers["X-Allstarr-Playback-Request"] = timing.Id.ToString("N");
        // Choosing a source must not wait for this record; the final record waits for it instead.
        timing.Recording(timings!.RecordInBackground(timing.Snapshot(PlaybackStartTimingStore.OpeningOutcome)));
    }

    private async Task<IActionResult> NoSourceAsync(HttpContext http, ProtocolExecutionContext context, string providerId, string externalId)
    {
        // A song nothing is stored for can never open, so apps should move on; a known song may only be waiting
        // for a source that failed just now, so apps retry it shortly.
        if (providers is ProtocolProviderGateway stored && await stored.GetStoredSongAsync(context, providerId, externalId) == null)
            return new NotFoundObjectResult(new { error = "This song has no playable source.", code = "not_playable" });
        // The wait is the soonest any source tried asked for, when every one said; otherwise a short retry.
        http.Response.Headers.RetryAfter = "30";
        return new ObjectResult(allstarr.Core.ClientApiV2.V2PlaybackAttempts.ErrorBody(http,
            StatusCodes.Status503ServiceUnavailable, "No verified playback source is available.", fallbackRetryAfter: 30))
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable
        };
    }

    private async Task TraceRouteAsync(PlaybackStartTimings timing, ProtocolExecutionContext context,
        string providerId, string externalId, ProtocolProviderStream routed)
    {
        using var resolutionTiming = timing.Measure(PlaybackStartPhase.Resolution);
        try
        {
            await traces!.CaptureAsync(timing, context, providerId, externalId, resolutionOnly: true);
            timing.Route(routed.ServingProviderId, routed.IsCached, routed.SelectionReason, routed.EffectiveQuality.ToString(), routed.ServingAccountId.HasValue ? "Selected" : null, routed.ServingExternalId);
            if (routed.ServingAccountId is { } accountId)
                timing.AccountLabel(await traces.AccountLabelAsync(accountId, context.CancellationToken));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { logger?.LogDebug("Playback resolution is unavailable ({ErrorType})", error.GetType().Name); }
    }

    private static double? Duration(ProtocolProviderStream routed)
    {
        if (routed.FileFacts.Measured?.DurationSeconds is { } measured) return measured;
        return routed.Response.Headers.TryGetValues("X-Allstarr-Duration-Seconds", out var durations) && durations.ToArray() is [var value] &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds > 0
            ? seconds : null;
    }

    private void Refused(ProtocolExecutionContext context, string itemId, ProviderAudioDeliveryRequest? delivery, Exception error)
    {
        if (error is ProviderAudioProfileException) PlaybackStartTimings.Current?.Refuse(ProviderError.AudioProfileUnavailable().Code);
        var reason = ProblemReportText.Clean(error.Message);
        Activity.Current?.SetTag("audio.rejection_reason", reason);
        activity?.StreamRejected(context, itemId, reason);
        logger?.LogWarning("Provider stream rejected: {Reason}; client={Client}; device={Device}; containers={Containers}; codecs={Codecs}; maxBitrate={MaxBitrate}; maxSampleRate={MaxSampleRate}; sampleRate={SampleRate}; maxChannels={MaxChannels}; channels={Channels}; maxBitDepth={MaxBitDepth}; startTimeTicks={StartTimeTicks}",
            reason, ProblemReportText.Clean(context.Client.ClientId, 200), ProblemReportText.Clean(context.Client.DeviceName, 200),
            ProblemReportText.Clean(string.Join(",", (delivery?.Formats ?? delivery?.Profiles ?? []).SelectMany(profile => profile.Containers))),
            ProblemReportText.Clean(string.Join(",", (delivery?.Formats ?? delivery?.Profiles ?? []).SelectMany(profile => profile.Codecs))),
            delivery?.MaxBitrate, delivery?.MaxSampleRate, delivery?.SampleRate, delivery?.MaxChannels, delivery?.Channels, delivery?.MaxBitDepth, delivery?.StartTimeTicks);
    }
}
