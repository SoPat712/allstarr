using allstarr.Core.Operations;
using allstarr.Core.Playback;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Storage;
using allstarr.Core.Protocols;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Providers;

public sealed class ProviderCtsDiagnosticRunner(
    IProviderRegistry providers,
    IProviderRouteAccountResolver accounts,
    ProviderCtsTrackSelector trackSelector,
    IProviderOutcomeObserver health,
    IDbContextFactory<AllstarrDbContext>? contextFactory = null,
    ProtocolExecutionOptions? executionOptions = null,
    TimeProvider? timeProvider = null,
    IProviderCheckSessions? sessions = null,
    ProviderStatusManager? statusManager = null,
    allstarr.Core.Matching.ITrackIdentityService? identities = null)
{
    private readonly ProviderDiagnosticSamples _diagnosticSamples = new();
    private ProviderCtsTrackSelector TrackSelector => trackSelector;
    private IProviderOutcomeObserver Health => health;
    private allstarr.Core.Matching.ITrackIdentityService? Identities => identities;
    internal bool RecordsRuntimeStatus => statusManager != null;

    private const int SampleLimitBytes = 64 * 1024;
    private const int MaximumTrackAttempts = 64;
    private static readonly BoundedOperationGate Concurrency = new(2);

    public async Task<ProviderCtsDiagnosticResult> MeasureAsync(
        ProviderActorContext actor,
        string providerId,
        Guid? providerAccountId,
        ProviderAudioQuality quality,
        string correlationId,
        string? trackId = null,
        CancellationToken cancellationToken = default,
        bool householdCheck = false)
    {
        providerId = ProviderContractValidation.ProviderId(providerId, nameof(providerId));
        var clock = timeProvider ?? TimeProvider.System;
        var startedAt = clock.GetTimestamp();
        var downloadBacked = providers.TryGetCapability<IProviderStreamingCapability>(
            providerId, ProviderCapabilityKind.Streaming, out var streaming) &&
            streaming is IProviderDownloadStreamingCapability;
        var timeout = downloadBacked
            ? (executionOptions ?? new ProtocolExecutionOptions()).GetDownloadDiagnosticTimeout()
            : TimeSpan.FromSeconds(30);
        using var timer = new CancellationTokenSource(timeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var progress = new MeasurementProgress();
        ProviderCtsDiagnosticResult result;
        try
        {
            result = await MeasureCoreAsync(
                actor, providerId, providerAccountId, quality, correlationId, trackId,
                deadline.Token, clock.GetUtcNow().Add(timeout), progress).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            result.Limit = new ProviderCtsDiagnosticLimit { TimeoutSeconds = (int)timeout.TotalSeconds };
            if (contextFactory != null)
            {
                progress.Stage = "recording";
                await RecordResultAsync(result, actor, correlationId, householdCheck, deadline.Token).WaitAsync(deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
            }
            var revision = progress.Execution?.Account?.Revision ?? progress.AccountRevision;
            var measured = statusManager?.RecordStreamingMeasurement(result, revision);
            var verified = statusManager?.RecordDownloadVerification(result, progress.Execution?.Account?.Revision);
            if (contextFactory != null)
                foreach (var check in new[] { measured, verified }.OfType<ProviderCheckResult>())
                    await new ProviderCheckHistory(contextFactory, clock).RecordAsync(
                        check with { CurrentHealth = statusManager?.GetCurrentCheckHealth(check) }, correlationId, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (LocalCapacityException)
        {
            return ProviderCtsDiagnosticResult.Failure(503, providerId, providerAccountId, "admission",
                LocalCapacityException.Code, retryAfterSeconds: 5);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timer.IsCancellationRequested)
        {
            var unavailable = string.IsNullOrWhiteSpace(trackId) &&
                progress.Stage is "track-selection" or "resolve" or "lease-validation" or "first-byte" or "response-range" &&
                progress.SelectionFailureCount + progress.SourceFailureCount < ProviderDiagnosticSamples.SourceFailureThreshold;
            if (!unavailable && progress.Execution != null)
                RecordFailure(progress.Execution, "timeout", clock.GetElapsedTime(startedAt).TotalMilliseconds);
            result = ProviderCtsDiagnosticResult.Failure(
                unavailable ? StatusCodes.Status409Conflict : StatusCodes.Status504GatewayTimeout,
                providerId, providerAccountId, progress.Stage, unavailable ? "sample-unavailable" : "timeout");
            statusManager?.RecordStreamingMeasurement(result, progress.Execution?.Account?.Revision);
        }
        result.Limit = new ProviderCtsDiagnosticLimit { TimeoutSeconds = (int)timeout.TotalSeconds };
        return result;
    }

    private async Task RecordResultAsync(ProviderCtsDiagnosticResult result, ProviderActorContext actor,
        string correlationId, bool householdCheck, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory!.CreateDbContextAsync(cancellationToken);
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = householdCheck ? null : actor.EffectiveUserId,
            Category = "provider-cts",
            Action = householdCheck ? "scheduled.measure" : "cold-connect.measure",
            Outcome = householdCheck ? "recorded" : result.Succeeded ? "succeeded" :
                ProviderRuntimeStatus.IsNeutralReason(result.ReasonCode) ? "sample-unavailable" : "failed",
            CorrelationId = correlationId,
            DetailsJson = JsonSerializer.Serialize(result),
            CreatedAt = result.MeasuredAt
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<ProviderCtsDiagnosticResult> MeasureCoreAsync(
        ProviderActorContext actor,
        string providerId,
        Guid? providerAccountId,
        ProviderAudioQuality quality,
        string correlationId,
        string? trackId,
        CancellationToken cancellationToken,
        DateTimeOffset expiresAt,
        MeasurementProgress progress)
    {
        if (!providers.TryGetCapability<IProviderStreamingCapability>(
                providerId, ProviderCapabilityKind.Streaming, out var streaming) || streaming == null)
        {
            return ProviderCtsDiagnosticResult.Failure(
                StatusCodes.Status400BadRequest,
                providerId,
                providerAccountId,
                "capability",
                "The selected provider does not expose streaming diagnostics.");
        }
        using var probeLease = await Concurrency.TryEnterAsync(cancellationToken);
        if (probeLease == null)
            return ProviderCtsDiagnosticResult.Failure(429, providerId, providerAccountId,
                "concurrency", "busy", retryAfterSeconds: 5);
        var total = Stopwatch.StartNew();
        progress.Stage = "account-resolution";
        var prepared = await new ProviderDiagnosticExecutionFactory(providers, accounts, sessions).CreateAsync(
            actor, providerId, ProviderCapabilityKind.Streaming, providerAccountId, correlationId, expiresAt, cancellationToken);
        progress.AccountRevision = prepared.AccountRevision;
        if (prepared.Context == null)
            return ProviderCtsDiagnosticResult.Failure(prepared.StatusCode, providerId, providerAccountId,
                "account-resolution", prepared.ReasonCode!);
        progress.Execution = prepared.Context;
        await using var measurement = new Measurement(this, streaming, prepared.Context, quality, trackId, progress, total, cancellationToken);
        return await measurement.RunAsync();
    }

    /// <summary>One measurement. Without a requested song it tries songs until one plays or enough of them have failed.</summary>
    private sealed class Measurement(
        ProviderCtsDiagnosticRunner runner,
        IProviderStreamingCapability streaming,
        ProviderExecutionContext execution,
        ProviderAudioQuality quality,
        string? requestedTrackId,
        MeasurementProgress progress,
        Stopwatch total,
        CancellationToken cancellationToken) : IAsyncDisposable
    {
        private readonly string providerId = execution.ProviderId;
        private readonly Guid? providerAccountId = execution.Account?.AccountId;
        private readonly double routeMilliseconds = total.Elapsed.TotalMilliseconds;
        private readonly bool automatic = string.IsNullOrWhiteSpace(requestedTrackId);
        private readonly HashSet<string> triedTracks = new(StringComparer.Ordinal);
        private readonly IAsyncEnumerator<string> searched =
            runner.SearchSampleTracksAsync(execution.ProviderId, execution, progress, cancellationToken).GetAsyncEnumerator(cancellationToken);
        private IReadOnlyList<ProviderCtsTrackSelection> stored = [];
        private int storedIndex;
        private IReadOnlyList<ProviderRecordingAvailabilityRequest>? recordings;
        private int recordingIndex;
        private string trackId = requestedTrackId?.Trim() ?? "";
        private string selectionMode = "manual";
        private int? corpusSize;
        private string? cachedTrack;
        private ProviderError? lastSourceError;

        public ValueTask DisposeAsync() => searched.DisposeAsync();

        private string SampleKey => $"{providerId}:{providerAccountId}:cts";

        private bool TooFewFailures =>
            progress.SourceFailureCount + progress.SelectionFailureCount < ProviderDiagnosticSamples.SourceFailureThreshold;

        public async Task<ProviderCtsDiagnosticResult> RunAsync()
        {
            progress.Stage = "track-selection";
            if (automatic)
            {
                cachedTrack = runner._diagnosticSamples.LastWorking(SampleKey)?.TrackId;
                stored = await runner.TrackSelector.SelectCandidatesAsync(providerId, providerAccountId, cancellationToken);
                if (!await NextSampleAsync())
                    return ProviderCtsDiagnosticResult.Failure(StatusCodes.Status409Conflict, providerId, providerAccountId, "track-selection",
                        progress.SelectionFailureCount >= ProviderDiagnosticSamples.SourceFailureThreshold
                            ? progress.SelectionError!.Code : "sample-unavailable");
            }

            while (true)
            {
                try
                {
                    if (await MeasureTrackAsync() is { } result) return result;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    if (!await AdvanceSampleAsync())
                        return SampleFailure(progress.Stage, "timeout", total.Elapsed.TotalMilliseconds);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
                {
                    if (!await AdvanceSampleAsync())
                        return SampleFailure(progress.Stage, "endpoint-unreachable", total.Elapsed.TotalMilliseconds);
                }
            }
        }

        /// <summary>Moves to the next song to try: the last one that worked, the catalog, a search, then recordings the service may have.</summary>
        private async Task<bool> NextSampleAsync()
        {
            progress.Stage = "track-selection";
            if (triedTracks.Count >= MaximumTrackAttempts) return false;
            if (cachedTrack != null && !triedTracks.Contains(cachedTrack))
                return Use(cachedTrack, "last-working-sample", corpusSize);
            while (storedIndex < stored.Count)
            {
                var candidate = stored[storedIndex++];
                if (!triedTracks.Contains(candidate.TrackId))
                    return Use(candidate.TrackId, "rotating-corpus", candidate.CorpusSize);
            }
            while (await searched.MoveNextAsync())
                if (!triedTracks.Contains(searched.Current))
                    return Use(searched.Current, "search", null);
            if (streaming is not IProviderRecordingStreamingCapability { SupportsRecordingAvailability: true } availability)
                return false;
            recordings ??= (await runner.TrackSelector.SelectRecordingSamplesAsync(cancellationToken,
                execution.Actor.Kind == ProviderActorKind.Administrator ? execution.Actor.UserId : null))
                .Concat(ProviderDiagnosticSamples.Recordings(providerId).Select(sample => new ProviderRecordingAvailabilityRequest(
                    sample.Query, sample.Title, [sample.Artist], sample.Isrc, sample.DurationSeconds * 1000, new Dictionary<string, string>())))
                .Take(ProviderDiagnosticSamples.MaximumAttempts).ToArray();
            while (recordingIndex < recordings.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = await availability.ResolveRecordingAsync(execution, recordings[recordingIndex++], quality);
                cancellationToken.ThrowIfCancellationRequested();
                if (!found.IsSuccess)
                {
                    if (!ProviderDiagnosticSamples.FromError(found.Error!).SampleUnavailable)
                    {
                        progress.SelectionError = found.Error;
                        progress.SelectionFailureCount += ProviderDiagnosticSamples.FailureWeight(found.Error!.Code);
                        if (progress.SelectionFailureCount >= ProviderDiagnosticSamples.SourceFailureThreshold) return false;
                    }
                    continue;
                }
                if (found.RequireValue().TrackId is { } id && id.ProviderId == providerId && !triedTracks.Contains(id.Value))
                    return Use(id.Value, "availability-corpus", recordings.Count);
            }
            return false;
        }

        private bool Use(string track, string mode, int? size)
        {
            trackId = track;
            selectionMode = mode;
            corpusSize = size;
            return true;
        }

        /// <summary>Counts a failure of the source and moves on, unless there were too many or one song was asked for.</summary>
        private async Task<bool> AdvanceSampleAsync() =>
            automatic && ++progress.SourceFailureCount < ProviderDiagnosticSamples.SourceFailureThreshold && await NextSampleAsync();

        private ProviderCtsDiagnosticResult SampleFailure(string stage, string reason, double latency, double? headers = null)
        {
            var neutral = automatic && TooFewFailures;
            if (!neutral) runner.RecordFailure(execution, reason, latency);
            return ProviderCtsDiagnosticResult.Failure(neutral ? StatusCodes.Status409Conflict : StatusCodes.Status422UnprocessableEntity,
                providerId, providerAccountId, stage, neutral ? "sample-unavailable" : reason, latency, headers);
        }

        /// <summary>Measures the current song; null when another one should be tried.</summary>
        private async Task<ProviderCtsDiagnosticResult?> MeasureTrackAsync()
        {
            var resolveStartedAt = total.Elapsed;
            var leaseOutcome = await ResolveLeaseAsync();
            var resolveMilliseconds = (total.Elapsed - resolveStartedAt).TotalMilliseconds;
            if (!leaseOutcome.IsSuccess) return ResolveFailure(leaseOutcome.Error!, resolveMilliseconds);

            progress.Stage = "lease-validation";
            var lease = leaseOutcome.RequireValue();
            if (lease.ExpiresAt <= DateTimeOffset.UtcNow)
                return await AdvanceSampleAsync() ? null : SampleFailure("lease-validation", "expired-lease", resolveMilliseconds);
            if (!OutboundRequestGuard.TryCreateSafeHttpUri(
                    lease.ProtectedSourceUri.AbsoluteUri, out var safeUri, out var unsafeReason))
                return await AdvanceSampleAsync() ? null : SampleFailure("lease-validation", unsafeReason, resolveMilliseconds);

            using var sampleClient = CreateSampleClient();
            using var sampleRequest = CreateSampleRequest(safeUri!, lease.SupportsByteRanges);
            progress.Stage = "first-byte";
            var upstreamHeadersStartedAt = total.Elapsed;
            using var response = lease.ProtectedResponseFactory != null
                ? await lease.ProtectedResponseFactory(sampleRequest, cancellationToken)
                : await sampleClient.SendAsync(
                    sampleRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var headersMilliseconds = total.Elapsed.TotalMilliseconds;
            var upstreamHeadersMilliseconds = (total.Elapsed - upstreamHeadersStartedAt).TotalMilliseconds;
            if (!response.IsSuccessStatusCode) return await ResponseFailureAsync(response, resolveMilliseconds, headersMilliseconds);
            if (!StreamByteRanges.Matches(response, sampleRequest.Headers.Range))
                return await AdvanceSampleAsync() ? null
                    : SampleFailure("response-range", "range-response-mismatch", resolveMilliseconds, headersMilliseconds);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var sample = await ReadSampleAsync(stream);
            if (sample.FirstByteMilliseconds is not { } firstByteMilliseconds)
                return await AdvanceSampleAsync() ? null
                    : SampleFailure("first-byte", "empty-media-response", total.Elapsed.TotalMilliseconds, headersMilliseconds);

            var totalMilliseconds = total.Elapsed.TotalMilliseconds;
            var media = await RememberStartAsync(lease, response, sample.Prefix, firstByteMilliseconds);
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            var bars = ConnectivityQuality.Bars(firstByteMilliseconds, true, ConnectivityMetric.ClickToStream);
            var measuredAt = DateTimeOffset.UtcNow;
            if (automatic) runner._diagnosticSamples.Remember(SampleKey, new("Last working recording", "Source", null, 200, trackId));
            return new ProviderCtsDiagnosticResult
            {
                StatusCode = StatusCodes.Status200OK,
                Succeeded = true,
                ProviderId = providerId,
                ProviderAccountId = providerAccountId,
                SelectedTrackId = trackId,
                SelectionMode = selectionMode,
                CorpusSize = corpusSize,
                RequestedQuality = quality.ToString().ToLowerInvariant(),
                RouteMilliseconds = Round(routeMilliseconds),
                PreparationMilliseconds = Round(resolveMilliseconds),
                ResolveMilliseconds = Round(resolveMilliseconds),
                HeadersMilliseconds = Round(headersMilliseconds),
                UpstreamHeadersMilliseconds = Round(upstreamHeadersMilliseconds),
                FirstByteMilliseconds = Round(firstByteMilliseconds),
                ClickToStreamMilliseconds = Round(firstByteMilliseconds),
                TotalMilliseconds = Round(totalMilliseconds),
                SampleBytes = sample.Bytes,
                ThroughputKbps = Round(sample.Bytes * 8d / 1000d / sample.TransferSeconds),
                UpstreamStatusCode = (int)response.StatusCode,
                ContentType = response.Content.Headers.ContentType?.MediaType,
                ContentLength = response.Content.Headers.ContentLength,
                ContentRange = partial ? response.Content.Headers.ContentRange?.ToString() : null,
                RequestedRange = sampleRequest.Headers.Range?.ToString(),
                AcceptsByteRanges = partial &&
                    response.Headers.AcceptRanges.Any(value => value.Equals("bytes", StringComparison.OrdinalIgnoreCase)),
                CacheState = CacheState(response),
                SampleSha256 = sample.Sha256,
                LeaseSupportsByteRanges = lease.SupportsByteRanges,
                LeaseSupportsSeeking = lease.SupportsSeeking,
                Media = media,
                QualityDowngradeReason = lease.QualityDowngradeReason,
                Bars = bars,
                Quality = ConnectivityQuality.Label(bars),
                MeasuredAt = measuredAt,
                // The recorded result keeps the start the memory learned, so a restart can learn it back.
                PlaybackStart = new(execution.ProviderId, execution.Account?.AccountId, execution.Account?.Revision,
                    quality, measuredAt, firstByteMilliseconds, media),
                DownloadVerified = streaming is IProviderDownloadStreamingCapability || lease.ProvesDownload
            };
        }

        /// <summary>Asks for the current song's stream and, when the song can't be had, for that of the next ones.</summary>
        private async Task<ProviderOutcome<ProviderStreamLease>> ResolveLeaseAsync()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                triedTracks.Add(trackId);
                progress.Stage = "resolve";
                var outcome = await streaming.GetStreamLeaseAsync(execution,
                    new ProviderStreamLeaseRequest(new(providerId, ProviderResourceKind.Track, trackId), quality, 0));
                cancellationToken.ThrowIfCancellationRequested();
                if (outcome.Error?.Code == LocalCapacityException.Code) throw new LocalCapacityException();
                if (outcome.IsSuccess || !automatic) return outcome;
                if (!ProviderDiagnosticSamples.FromError(outcome.Error!).SampleUnavailable)
                {
                    lastSourceError = outcome.Error;
                    progress.SourceFailureCount += ProviderDiagnosticSamples.FailureWeight(outcome.Error!.Code);
                    if (progress.SourceFailureCount >= ProviderDiagnosticSamples.SourceFailureThreshold) return outcome;
                }
                if (!await NextSampleAsync()) return outcome;
            }
        }

        private ProviderCtsDiagnosticResult ResolveFailure(ProviderError leaseError, double resolveMilliseconds)
        {
            var failure = lastSourceError ?? progress.SelectionError ?? leaseError;
            var unavailable = automatic && TooFewFailures;
            var error = unavailable ? "sample-unavailable" : streaming is IProviderDownloadStreamingCapability ||
                failure.Code == "service_unavailable" || failure.IsSourceContractProblem ? failure.Code : failure.Kind.ToString();
            if (!unavailable) runner.Health.Observe(execution, ProviderCapabilityKind.Streaming, failure,
                TimeSpan.FromMilliseconds(resolveMilliseconds));
            return ProviderCtsDiagnosticResult.Failure(
                unavailable ? StatusCodes.Status409Conflict : StatusCodes.Status422UnprocessableEntity, providerId, providerAccountId,
                "resolve", error, resolveMilliseconds);
        }

        private async Task<ProviderCtsDiagnosticResult?> ResponseFailureAsync(HttpResponseMessage response,
            double resolveMilliseconds, double headersMilliseconds)
        {
            var error = IsRedirect(response.StatusCode) ? "redirect-rejected"
                : response.Headers.TryGetValues("X-Allstarr-Failure-Code", out var codes) &&
                  codes.SequenceEqual(["account_mismatch"], StringComparer.Ordinal) ? "account_mismatch"
                : $"http-{(int)response.StatusCode}";
            if (automatic && error != "account_mismatch")
            {
                var missing = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
                if (!missing)
                    progress.SourceFailureCount += response.StatusCode == HttpStatusCode.TooManyRequests
                        ? ProviderDiagnosticSamples.SourceFailureThreshold : 1;
                if (missing || progress.SourceFailureCount < ProviderDiagnosticSamples.SourceFailureThreshold)
                    return await NextSampleAsync() ? null
                        : ProviderCtsDiagnosticResult.Failure(StatusCodes.Status409Conflict, providerId, providerAccountId,
                            "track-selection", "sample-unavailable");
            }
            runner.RecordFailure(execution, error, headersMilliseconds);
            return ProviderCtsDiagnosticResult.Failure(StatusCodes.Status422UnprocessableEntity, providerId, providerAccountId,
                "first-byte", error, resolveMilliseconds, headersMilliseconds);
        }

        private async Task<(byte[] Prefix, int Bytes, double? FirstByteMilliseconds, double TransferSeconds, string Sha256)> ReadSampleAsync(
            Stream stream)
        {
            var buffer = new byte[32 * 1024];
            var prefix = new byte[4096];
            var prefixLength = 0;
            var bytesRead = 0;
            double? firstByteMilliseconds = null;
            var startedAt = total.Elapsed;
            using var sampleHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (bytesRead < SampleLimitBytes)
            {
                var count = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, SampleLimitBytes - bytesRead)), cancellationToken);
                if (count == 0) break;
                var retained = Math.Min(count, prefix.Length - prefixLength);
                buffer.AsSpan(0, retained).CopyTo(prefix.AsSpan(prefixLength));
                prefixLength += retained;
                bytesRead += count;
                sampleHash.AppendData(buffer, 0, count);
                firstByteMilliseconds ??= total.Elapsed.TotalMilliseconds;
            }
            var transferSeconds = Math.Max((total.Elapsed - startedAt).TotalSeconds, 0.001);
            return (prefix[..prefixLength], bytesRead, firstByteMilliseconds, transferSeconds, Convert.ToHexStringLower(sampleHash.GetHashAndReset()));
        }

        /// <summary>Tells the health and playback memories about the start, and returns the format the audio itself shows.</summary>
        private async Task<ProviderMediaFormat> RememberStartAsync(ProviderStreamLease lease, HttpResponseMessage response,
            byte[] prefix, double firstByteMilliseconds)
        {
            var firstByte = TimeSpan.FromMilliseconds(firstByteMilliseconds);
            runner.Health.Observe(execution, ProviderCapabilityKind.Streaming, null, firstByte);
            var facts = AudioMediaFacts.ReadPrefix(prefix,
                response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength);
            var media = facts?.Media ?? lease.Media;
            runner.Health.ObservePlaybackStart(execution, quality, firstByte, media);
            if (facts != null && runner.Identities is allstarr.Core.Matching.ITrackMediaFactsStore store)
                await store.RememberMediaFactsAsync(execution, new(providerId, ProviderResourceKind.Track, trackId), facts, cancellationToken);
            return media;
        }

        private static double Round(double milliseconds) => Math.Round(milliseconds, 1);
    }

    private void RecordFailure(ProviderExecutionContext context, string failureCode, double latencyMilliseconds)
    {
        if (statusManager != null || ProviderRuntimeStatus.IsNeutralReason(failureCode)) return;
        var kind = Enum.TryParse<ProviderErrorKind>(failureCode, out var parsed) ? parsed : ProviderErrorKind.TransientFailure;
        health.Observe(context, ProviderCapabilityKind.Streaming,
            new ProviderError(kind, kind == ProviderErrorKind.RateLimited ? TimeSpan.FromMinutes(1) : null),
            TimeSpan.FromMilliseconds(latencyMilliseconds));
    }

    private async IAsyncEnumerable<string> SearchSampleTracksAsync(
        string providerId, ProviderExecutionContext execution, MeasurementProgress progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        providers.TryGetCapability<IProviderMetadataCapability>(providerId, ProviderCapabilityKind.Metadata, out var metadata);
        providers.TryGetCapability<IProviderStreamingCapability>(providerId, ProviderCapabilityKind.Streaming, out var streaming);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var curated = _diagnosticSamples.Rotate($"{providerId}:{execution.Account?.AccountId}:cts",
            ProviderDiagnosticSamples.Recordings(providerId));
        var queries = curated.Concat(ProviderDiagnosticSamples.DiscoveryQueries(providerId)
            .Select(query => new ProviderDiagnosticSample(query, "", null, 200))).Take(ProviderDiagnosticSamples.MaximumAttempts);
        foreach (var sample in queries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sample.TrackId != null)
            {
                if (seen.Add(sample.TrackId)) yield return sample.TrackId;
                continue;
            }
            if (metadata == null)
            {
                if (providerId != "monochrome") yield break;
                if (streaming is not IProviderRecordingStreamingCapability { SupportsRecordingAvailability: true } recording) yield break;
                var match = sample.Isrc != null ? await recording.ResolveRecordingAsync(execution,
                    new(sample.Query, sample.Title, [sample.Artist], sample.Isrc, sample.DurationSeconds * 1000, new Dictionary<string, string>()), ProviderAudioQuality.Lossless)
                    : streaming is IProviderDiagnosticSampleSearch search ? await search.DiscoverSampleAsync(execution, sample.Title, ProviderAudioQuality.Lossless)
                    : ProviderOutcome<ProviderRecordingAvailability>.Success(new(null));
                if (!match.IsSuccess)
                {
                    if (SelectionFailed(match.Error!)) yield break;
                    continue;
                }
                if (match.RequireValue().TrackId is { } id && id.ProviderId == providerId && seen.Add(id.Value)) yield return id.Value;
                continue;
            }
            ProviderOutcome<ProviderPage<ProviderTrackMetadata>> outcome;
            try { outcome = await metadata.SearchTracksAsync(execution, new(sample.Query.Trim(), new(3))).WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { outcome = ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.TransientFailure)); }
            if (!outcome.IsSuccess)
            {
                if (SelectionFailed(outcome.Error!)) yield break;
                continue;
            }
            foreach (var item in outcome.RequireValue().Items.Take(3))
                if (item.Id.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase) && seen.Add(item.Id.Value)) yield return item.Id.Value;
        }
        if (providerId == "artistgrid" && metadata != null)
            await foreach (var track in allstarr.Providers.ArtistGrid.ArtistGridDiagnosticSamples.TracksAsync(metadata, execution))
                if (seen.Add(track.Id.Value)) yield return track.Id.Value;

        bool SelectionFailed(ProviderError error)
        {
            if (ProviderDiagnosticSamples.FromError(error).SampleUnavailable)
            {
                return false;
            }
            if (error.Kind == ProviderErrorKind.NotSupported) return false;
            progress.SelectionError = error;
            progress.SelectionFailureCount += ProviderDiagnosticSamples.FailureWeight(error.Code);
            return progress.SelectionFailureCount >= ProviderDiagnosticSamples.SourceFailureThreshold;
        }
    }

    private sealed class MeasurementProgress
    {
        public ProviderError? SelectionError { get; set; }
        public int SelectionFailureCount { get; set; }
        public int SourceFailureCount { get; set; }
        public string Stage { get; set; } = "capability";
        public ProviderExecutionContext? Execution { get; set; }
        public long? AccountRevision { get; set; }
    }

    private static HttpRequestMessage CreateSampleRequest(Uri source, bool ranged)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, source);
        if (ranged) request.Headers.Range = new RangeHeaderValue(0, SampleLimitBytes - 1);
        request.Headers.CacheControl = new CacheControlHeaderValue
        {
            NoCache = true,
            NoStore = true,
            MaxAge = TimeSpan.Zero
        };
        request.Headers.Pragma.ParseAdd("no-cache");
        return request;
    }

    private static HttpClient CreateSampleClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            PooledConnectionIdleTimeout = TimeSpan.Zero,
            MaxConnectionsPerServer = 1,
            UseCookies = false
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Allstarr-Provider-Diagnostic/1.0");
        return client;
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or
            HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static string CacheState(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Cache", out var values)) return "unknown";
        var value = string.Join(", ", values);
        if (value.Contains("hit", StringComparison.OrdinalIgnoreCase)) return "hit";
        if (value.Contains("miss", StringComparison.OrdinalIgnoreCase)) return "miss";
        if (value.Contains("bypass", StringComparison.OrdinalIgnoreCase)) return "bypass";
        return "reported";
    }
}

public sealed class ProviderCtsDiagnosticResult
{
    public Guid MeasurementId { get; init; } = Guid.CreateVersion7();
    [JsonInclude]
    public bool DownloadVerified { get; internal set; }

    [JsonIgnore]
    public int StatusCode { get; init; }

    [JsonIgnore]
    public string? SelectedTrackId { get; internal set; }

    public bool Succeeded { get; init; }
    public string ProviderId { get; init; } = string.Empty;
    public Guid? ProviderAccountId { get; init; }
    public string? Stage { get; init; }
    public string? Error { get; init; }
    public string? ReasonCode => Succeeded ? null :
        Error is { } error && !error.Contains(' ') ? error : Stage;
    public string? SelectionMode { get; init; }
    public int? CorpusSize { get; init; }
    public string? RequestedQuality { get; init; }
    public double? RouteMilliseconds { get; init; }
    public double? PreparationMilliseconds { get; init; }
    public double? ResolveMilliseconds { get; init; }
    public double? HeadersMilliseconds { get; init; }
    public double? UpstreamHeadersMilliseconds { get; init; }
    public double? FirstByteMilliseconds { get; init; }
    public double? ClickToStreamMilliseconds { get; init; }
    public double? TotalMilliseconds { get; init; }
    public int SampleBytes { get; init; }
    public double? ThroughputKbps { get; init; }
    public int? UpstreamStatusCode { get; init; }
    public string? ContentType { get; init; }
    public long? ContentLength { get; init; }
    public string? ContentRange { get; init; }
    public string? RequestedRange { get; init; }
    public bool AcceptsByteRanges { get; init; }
    public string? CacheState { get; init; }
    public string? SampleSha256 { get; init; }
    public bool LeaseSupportsByteRanges { get; init; }
    public bool LeaseSupportsSeeking { get; init; }
    public string SeekRung => !Succeeded ? "unavailable" :
        LeaseSupportsByteRanges && UpstreamStatusCode == 206 &&
        ContentRangeHeaderValue.TryParse(ContentRange, out var range) && range.HasLength &&
        RangeHeaderValue.TryParse(RequestedRange, out var requested) &&
        StreamByteRanges.MatchesContentRange(range, ContentLength, requested)
            ? "byte-range" : RequestedRange == null && LeaseSupportsSeeking ? "provider-seek" : "sequential";
    public ProviderMediaFormat? Media { get; init; }
    public PlaybackSourceStart? PlaybackStart { get; internal set; }
    public string? QualityDowngradeReason { get; init; }
    public string ProbeMode { get; init; } = "cold-connect";
    public int Bars { get; init; }
    public string? Quality { get; init; }
    public DateTimeOffset MeasuredAt { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public ProviderCtsDiagnosticLimit Limit { get; internal set; } = new();

    public static ProviderCtsDiagnosticResult Failure(
        int statusCode,
        string providerId,
        Guid? providerAccountId,
        string stage,
        string error,
        double? resolveMilliseconds = null,
        double? headersMilliseconds = null,
        int? retryAfterSeconds = null) => new()
        {
            StatusCode = statusCode,
            ProviderId = providerId,
            ProviderAccountId = providerAccountId,
            Stage = stage,
            Error = error,
            ResolveMilliseconds = Round(resolveMilliseconds),
            HeadersMilliseconds = Round(headersMilliseconds),
            MeasuredAt = DateTimeOffset.UtcNow,
            RetryAfterSeconds = retryAfterSeconds
        };

    private static double? Round(double? value) => value.HasValue ? Math.Round(value.Value, 1) : null;
}

public sealed class ProviderCtsDiagnosticLimit
{
    public int TimeoutSeconds { get; init; } = 30;
    public int SampleBytes { get; init; } = 64 * 1024;
}
