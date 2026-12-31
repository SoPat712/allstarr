using allstarr.Core.Providers;
using allstarr.Core.Playback;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Music;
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
        ProviderAudioQuality quality, int index, bool servedStart = false)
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
        media ??= cached;
        // What a source says it delivers counts until it has been heard, but lossless from one that only fails is no
        // reason to put it before a source that works.
        if (media == null && (candidate.Implementation as IProviderAudioFormatSource)?.PreferredFormat(quality) is { } declared &&
            !(PlaybackStartPolicy.IsLossless(declared) && outcomes?.OnlyFails(candidate.Context) == true)) media = declared;
        if (cached != null && HasFailingPlaybackHealth(protocol, candidate)) media = cached;
        var paused = cached == null && outcomes?.IsPlaybackCoolingDown(candidate.Context, track, quality) == true;
        if (paused && servedStart)
            paused = outcomes!.GetPlaybackCooldownFailure(candidate.Context, track, quality) is { } pause && !MayResumePaused(pause);
        return !paused
            ? new PlaybackStartCandidate(index, cached ?? media, measurement?.MedianStart, cached != null, media) : null;
    }

    /// <summary>
    /// The order a start tries the sources in: the one that served the song's start, then those in good health, each group in
    /// the listener's start preference. The service a row forecasts reads this too, so it names the source a tap begins with.
    /// </summary>
    private async Task<(List<PlaybackStartCandidate> Facts, int[] Order)> OrderStartAsync(ProtocolExecutionContext protocol,
        IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> eligible, ProviderExternalResourceId requestedTrack,
        ProviderAudioQuality quality, string mode, int sideBySide = 8, PlaybackStreamSource? served = null)
    {
        // Each source's checks read stored facts. One after another they cost most of a second before the first request,
        // so they run side by side, a few at a time.
        using var checks = new SemaphoreSlim(sideBySide);
        var gathered = await Task.WhenAll(eligible.Select(async (candidate, index) =>
        {
            await checks.WaitAsync(protocol.CancellationToken);
            try
            {
                return await ReadPlaybackStartCandidateAsync(protocol, candidate, requestedTrack, quality, index,
                    ServedBy(served, candidate, candidate.TrackId ?? requestedTrack));
            }
            finally { checks.Release(); }
        }));
        var facts = gathered.OfType<PlaybackStartCandidate>().ToList();
        var failing = eligible.Select(candidate => HasFailingPlaybackHealth(protocol, candidate)).ToArray();
        var known = facts.ToDictionary(fact => fact.Index);
        IReadOnlyList<int> Ordered(IEnumerable<PlaybackStartCandidate> group) => PlaybackStartPolicy.ByTrust(mode,
            PlaybackStartPolicy.Order(mode, group.ToArray()), index => known[index], index => TrustOf(eligible[index].Context));
        var order = Ordered(facts.Where(fact => fact.IsCached || !failing[fact.Index]))
            .Concat(Ordered(facts.Where(fact => !fact.IsCached && failing[fact.Index])))
            .OrderByDescending(index => ServedBy(served, eligible[index], eligible[index].TrackId ?? requestedTrack)).ToArray();
        return (facts, order);
    }

    private PlaybackTrust TrustOf(ProviderExecutionContext context) => outcomes?.GetPlaybackTrust(context) ?? PlaybackTrust.Unproven;

    /// <summary>
    /// Notes, for the listener's playback status, a source that did not serve this play: why it could not, or that it
    /// was skipped while paused and for how long. Reads, previews and preparation are not plays.
    /// </summary>
    private static void NoteAttempt(ProtocolExecutionContext protocol, string provider, ProviderError? error,
        bool timedOut = false, bool paused = false, TimeSpan? wait = null, TimeSpan? elapsed = null)
    {
        if (protocol.IsReadOnly || protocol.IsPreparation || PlaybackStartTimings.Current is not { Enabled: true } timing) return;
        if (paused) timing.Attempt(provider, PlaybackAttemptOutcome.Paused, PlaybackAttemptOutcome.Seconds(wait));
        else if (error != null && PlaybackAttemptOutcome.Of(error, timedOut) is { } outcome)
            timing.Attempt(provider, outcome, PlaybackAttemptOutcome.RetryAfterSeconds(error), elapsed);
    }

    /// <summary>
    /// The answer for a play no source could start: a 503 with the soonest wait when a failure may clear by itself, otherwise
    /// the one somebody can act on, and "not found" only when nothing else was said.
    /// </summary>
    private static Exception PlaybackStartFailure(IReadOnlyList<ProviderError> failures, ProviderError? cooldown)
    {
        var all = failures.Concat(cooldown is { } paused ? [paused] : Array.Empty<ProviderError>()).ToList();
        if (all.Count == 0) all.Add(new(ProviderErrorKind.TransientFailure));
        static bool Account(ProviderError error) => error.Kind is ProviderErrorKind.Unauthorized or ProviderErrorKind.Forbidden or
            ProviderErrorKind.AccountNeedsConfiguration or ProviderErrorKind.AccountNeedsReauthentication;
        // Every source rate limited keeps the rate-limit answer, with the soonest wait any of them asked for.
        if (all.All(error => error.Kind == ProviderErrorKind.RateLimited))
        {
            var soonest = all.MinBy(error => error.RetryAfter ?? TimeSpan.MaxValue)!;
            PlaybackStartTimings.Current?.Refuse(soonest.Code);
            return RouteFailure(soonest);
        }
        var clearing = all.Where(error => error.Kind != ProviderErrorKind.NotFound && error.Code != "audio-profile-unavailable" &&
            error.Code != "stream-range-unavailable" && !Account(error)).ToArray();
        var lasting = all.FirstOrDefault(error => error.Code == LocalCapacityException.Code);
        if (lasting == null && clearing.Length == 0)
            lasting = all.FirstOrDefault(error => error.Code == "stream-range-unavailable") ??
                all.FirstOrDefault(error => error.Code == "audio-profile-unavailable") ?? all.FirstOrDefault(Account) ?? all[0];
        if (lasting != null)
        {
            PlaybackStartTimings.Current?.Refuse(lasting.Code);
            return RouteFailure(lasting);
        }
        var wait = clearing.Min(error => error.RetryAfter is { } retry && retry > TimeSpan.Zero ? retry : TransientRetryAfter);
        var answer = clearing[0].RetryingAfter(wait);
        PlaybackStartTimings.Current?.Refuse(answer.Code);
        return new ProtocolProviderUnavailableException(answer);
    }

    /// <summary>
    /// Notes a source skipped because this song failed there moments ago. A source that lacks the song stays "not found",
    /// and one whose file can't be played, such as a preview, stays "unplayable", since waiting helps with neither. Any
    /// other failure pauses the song there until the wait it asked for has passed.
    /// </summary>
    private void NoteCooldown(ProtocolExecutionContext protocol, ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality, ProviderError? failure = null)
    {
        if (outcomes == null || (failure ?? outcomes.GetPlaybackCooldownFailure(context, track, quality)) is not { } error) return;
        if (error.Kind is ProviderErrorKind.NotFound or ProviderErrorKind.IncompatibleMedia) NoteAttempt(protocol, context.ProviderId, error);
        else NoteAttempt(protocol, context.ProviderId, error, paused: true,
            wait: outcomes.GetPlaybackCooldownRemaining(context, track, quality) ?? error.RetryAfter);
    }

    public async Task<string?> GetStreamingProviderAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        if (protocol.Actor == null) return null;
        protocol = protocol with { IsReadOnly = true };
        var policy = await ResolveEffectivePolicyAsync(protocol);
        providerId = NormalizeProvider(providerId);
        if (providerId != "allstarr" && policy?.IsEnabled(providerId) == false) return null;
        var track = new ProviderExternalResourceId(providerId, ProviderResourceKind.Track, externalId);
        if (!await AllowsCleanPlaybackAsync(protocol, track, storedOnly: true)) return null;
        var quality = policy == null ? ProviderAudioQuality.Any : AudioQualityPolicy.RequestedQuality(policy.AudioQuality);
        var order = ResolveProviderOrder(ProviderCapabilityKind.Streaming, policy);
        if (providerId != "allstarr") order = order.Append(providerId).Distinct(StringComparer.Ordinal).ToArray();
        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(protocol, protocol.RequireActor(),
            ProviderCapabilityKind.Streaming, "protocol-stream-open", order, track, quality,
            allowFallback: true, allowManagedDownloads: true) with
        { Batch = protocol.RouteBatch });
        var candidates = plan.Candidates.Where(candidate => IsAutomaticProvider(candidate.Provider.Id, policy))
            .DistinctBy(candidate => (candidate.Provider.Id, candidate.Context.Account?.AccountId, (candidate.TrackId ?? track).Value)).Take(32).ToArray();
        // A list asks this for every row at once, so each row reads its sources a couple at a time.
        var (_, tried) = await OrderStartAsync(protocol, candidates, track, quality, policy?.Preferences.PlaybackStart ?? "Balanced", sideBySide: 2);
        return tried.Length == 0 ? null : candidates[tried[0]].Provider.Id;
    }
}
