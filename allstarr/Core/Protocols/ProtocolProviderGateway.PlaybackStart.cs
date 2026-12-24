using allstarr.Core.Providers;
using allstarr.Core.Playback;
using System.Net.Http.Headers;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Health;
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
    /// What is known about each source's start and the order a start tries them in: sources in good health first, each
    /// group in the listener's start preference, with sources that keep failing real plays behind those that don't. A
    /// real start and the service a row forecasts both read this, so the forecast names the source a tap begins with. A
    /// request for the rest of a song asks the source that served its start first, whatever its health.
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

    // A play starts at most this many sources, and at most this many at once: the rest are asked only if these fail.
    private const int MaximumPlaybackStarts = 6;
    private const int MaximumPlaybackStartsInFlight = 3;
    // A source that has started before is raced once it is slower than three in four of its remembered starts, plus a
    // margin, within these bounds; one never timed waits the start preference's usual delay.
    private static readonly TimeSpan HedgeMargin = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ShortestHedge = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestHedge = TimeSpan.FromSeconds(3);
    // A source holds its place in the race for four times its usual start, at least this long (also when it was never
    // timed) and at most the configured source start time. Then the next source may start, but the slow one goes on: on a slow line every source is slow,
    // and giving each up in turn would leave none.
    private static readonly TimeSpan ShortestSourceStart = TimeSpan.FromSeconds(6);

    private async Task<ProtocolProviderStream?> OpenWithStartPreferenceAsync(ProtocolExecutionContext protocol,
        ProviderRoutePlan<IProviderStreamingCapability> plan, ProviderExternalResourceId requestedTrack,
        ProviderAudioQuality quality, EffectiveProviderPolicySnapshot policy,
        DateTimeOffset startDeadline, DateTimeOffset transferDeadline, RangeHeaderValue? requestedRange, CancellationToken startDeadlineCancellation,
        CancellationToken streamCancellation,
        Func<ProtocolProviderStream, ProviderExecutionContext?, ProviderExternalResourceId?, Task<ProtocolProviderStream>> opened,
        Func<Task<ProviderRoutePlan<IProviderStreamingCapability>?>> resolveAvailability,
        Func<CancellationToken, Task<ProviderRoutePlan<IProviderStreamingCapability>?>>? laterSources = null,
        bool resuming = false, PlaybackStreamSource? served = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var mode = policy.Preferences.PlaybackStart ?? "Balanced";
        var qualityMode = mode == "FastStart" && (protocol.IsPreparation || protocol.IsOriginalDownload) ? "Balanced" : mode;
        var startReason = mode switch
        {
            "FastStart" => "playback-start-fast",
            "BestQuality" => "playback-start-quality",
            _ => "playback-start-balanced"
        };
        // Asking several sources at once is for someone waiting to hear the song, not for downloads or preparation.
        var startsTogether = outcomes != null && !resuming && !protocol.IsOriginalDownload && !protocol.IsPreparation;
        // The sources in the order the race starts them, with what is known about each start.
        var queueGate = new object();
        var queued = new List<ProviderRouteCandidate<IProviderStreamingCapability>>();
        var queuedFacts = new List<PlaybackStartCandidate>();
        var queuedMedia = new List<ProviderMediaFormat?>();
        var queuedKeys = new HashSet<(string Provider, Guid? Account, string Track)>();
        var failures = new List<ProviderError>();
        ProviderError? cooldownFailure = null;
        string? failedProvider = null;
        string? fallbackReason = null;
        LocalCapacityException? capacityFailure = null;
        // Completes once the source that served the start of the song has failed.
        var servedFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = clock.GetUtcNow();
        var firstAsked = resuming || protocol.IsOriginalDownload || protocol.IsPreparation || protocol.IsReadOnly ? asked
            : playbackActivity?.FirstAsked(protocol, protocol.RequestedItemId ?? ProtocolItemId(requestedTrack), quality, asked) ?? asked;
        var race = new PlaybackStartRace<PlaybackStartResult>(clock,
            protocol.IsOriginalDownload ? 2 : MaximumPlaybackStartsInFlight, MaximumPlaybackStarts, Ready, item => item.Dispose(), LookFurtherAfter, queueGate);
        var passedAhead = false;
        var (eligible, facts) = await EnqueueAsync(plan.Candidates);
        // Sources that have all been slow to start, or of which none is known to deliver what the listener asked for, are
        // raced at once by another source that has the song, instead of after the usual hedge delay.
        var knownCount = Queued();
        var knownAreSlow = laterSources != null && knownCount > 0 && Enumerable.Range(0, knownCount).All(index =>
            QueuedFact(index).MedianStart > PlaybackStartPolicy.HedgeDelay(mode) || startsTogether && !Satisfies(index));
        using var laterCancellation = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken);
        var laterUnderway = false;
        // When another source is found while the known ones are still starting, it races them the way one more known source
        // would.
        var later = laterSources != null && knownCount > 0
            ? LaterSourceAsync(knownAreSlow ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode), laterCancellation.Token) : null;
        (PlaybackStartResult? Winner, int Index) outcome;
        try
        {
            outcome = await race.RunAsync(Failed, Faulted, RefillAsync,
                idle => later is not { IsCompleted: false } || idle && !Volatile.Read(ref laterUnderway) ? null : later,
                protocol.CancellationToken);
        }
        catch (OperationCanceledException) when (protocol.CancellationToken.IsCancellationRequested)
        {
            // A source that used its full time was slow however the wait ended: listeners skip long before a start runs out.
            foreach (var index in race.Overdue) Slow(index);
            if (streamCancellation.IsCancellationRequested) throw;
            // The start ran out of time: the sources still starting are named as timed out before the play ends.
            foreach (var index in race.Abandoned)
                NoteAttempt(protocol, QueuedCandidate(index).Provider.Id, new(ProviderErrorKind.TransientFailure), timedOut: true,
                    elapsed: race.Elapsed);
            lock (queueGate) failures.Add(new(ProviderErrorKind.TransientFailure));
            throw Failure();
        }
        finally { laterCancellation.Cancel(); }
        if (outcome.Winner == null) throw Failure();
        using var result = outcome.Winner;
        if (result.Error != null) ThrowRouteFailure(result.Error);
        // A source that had its full time while another won is named as too slow for this play. That is no failure of
        // the source: it was stopped before it could answer, so nothing pauses it, but it counts when sources are ordered.
        foreach (var index in race.Overdue)
        {
            NoteAttempt(protocol, QueuedCandidate(index).Provider.Id, new(ProviderErrorKind.TransientFailure), timedOut: true, elapsed: race.Elapsed);
            Slow(index);
        }
        // So does one that lost after the wait a better copy gets, and later than it usually answers. The winner often
        // ends that wait before the source's full time, and with nothing remembered every play would wait for it again.
        foreach (var index in race.Abandoned.Except(race.Overdue))
            if (race.RanFor(index) is var ran && ran >= (outcomes?.OnlyFails(QueuedCandidate(index).Context) == true
                    ? PlaybackStartPolicy.HedgeDelay(mode) : PlaybackStartPolicy.ShortestPatience) &&
                !(outcomes?.GetPlaybackStart(QueuedCandidate(index).Context, quality)?.UpperStart >= ran)) Slow(index);
        var stream = result.TakeStream();
        var movedFrom = failedProvider ?? (outcome.Index > 0 ? QueuedCandidate(0).Provider.Id : null);
        if (movedFrom != null && movedFrom != stream.ServingProviderId)
            logger?.LogInformation("Playback moved from {FromProvider} to {ToProvider} ({Reason})", movedFrom,
                stream.ServingProviderId, failedProvider == null ? "slow-start" : failures.FirstOrDefault()?.Code ?? cooldownFailure?.Code ?? "unavailable");
        try
        {
            var selected = await opened(stream, result.Execution, result.Track);
            if (!resuming) ScheduleCacheUpgrade(protocol, eligible, facts, requestedTrack, quality);
            return selected;
        }
        catch { stream.Response.Dispose(); throw; }

        // A saved file, or a source that delivers what the listener asked for.
        bool Satisfies(int index) => QueuedFact(index).IsCached ||
            TrustOf(QueuedCandidate(index).Context) == PlaybackTrust.Proven && (knownCount == 1 || !IsBelow(quality, QueuedMedia(index)));

        static bool Ready(PlaybackStartResult item) => item.Stream != null || item.EndsPlay;

        // A play refused only for lack of capacity says which resource is short.
        Exception Failure() => PlaybackStartFailure(failures, cooldownFailure) is var failure && failure is LocalCapacityException &&
            capacityFailure != null ? capacityFailure : failure;

        void Slow(int index)
        {
            var slow = QueuedCandidate(index);
            outcomes?.ObserveSlowPlayback(slow.Context, slow.TrackId ?? requestedTrack, quality, race.RanFor(index));
        }

        int Queued() { lock (queueGate) return queued.Count; }
        ProviderRouteCandidate<IProviderStreamingCapability> QueuedCandidate(int index) { lock (queueGate) return queued[index]; }
        PlaybackStartCandidate QueuedFact(int index) { lock (queueGate) return queuedFacts[index]; }
        ProviderMediaFormat? QueuedMedia(int index) { lock (queueGate) return queuedMedia[index]; }
        (string, Guid?, string) KeyOf(ProviderRouteCandidate<IProviderStreamingCapability> candidate) =>
            (candidate.Provider.Id, candidate.Context.Account?.AccountId, (candidate.TrackId ?? requestedTrack).Value);

        // Orders offered sources the way a start tries them (OrderStartAsync) and adds them behind those already queued.
        // A source paused for this song is noted and left out.
        async Task<(ProviderRouteCandidate<IProviderStreamingCapability>[] Eligible, List<PlaybackStartCandidate> Facts)> EnqueueAsync(
            IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> offered)
        {
            HashSet<(string, Guid?, string)> known;
            lock (queueGate) known = [.. queuedKeys];
            var offeredNow = offered.Where(candidate => IsAutomaticProvider(candidate.Provider.Id, policy))
                .Where(candidate => !known.Contains(KeyOf(candidate)))
                .DistinctBy(KeyOf).Take(32).ToArray();
            var (offeredFacts, order) = await OrderStartAsync(protocol, offeredNow, requestedTrack, quality, qualityMode, served: served);
            // After a restart nobody knows who served the start. A source that has been delivering most likely did, and the
            // rest of a song has no time to wait for one that may not answer.
            if (resuming && served == null)
                order = [.. order.OrderByDescending(index => TrustOf(offeredNow[index].Context) == PlaybackTrust.Proven)];
            for (var index = 0; index < offeredNow.Length; index++)
            {
                if (offeredFacts.Any(fact => fact.Index == index)) continue;
                var candidate = offeredNow[index];
                var track = candidate.TrackId ?? requestedTrack;
                NoteCooldown(protocol, candidate.Context, track, quality);
                if (outcomes?.GetPlaybackCooldownFailure(candidate.Context, track, quality) is { } paused)
                {
                    cooldownFailure ??= paused;
                    failedProvider ??= candidate.Provider.Id;
                }
            }
            foreach (var index in order)
                Enqueue(offeredNow[index], offeredFacts.First(fact => fact.Index == index), TimeSpan.Zero, found: false);
            return (offeredNow, offeredFacts);
        }

        ProviderMediaFormat? MediaOf(PlaybackStartCandidate fact) =>
            qualityMode != "FastStart" && PlaybackStartPolicy.CompareQuality(fact.AvailableMedia, fact.Media) > 0
                ? fact.AvailableMedia : fact.Media;

        void Enqueue(ProviderRouteCandidate<IProviderStreamingCapability> candidate, PlaybackStartCandidate fact, TimeSpan notBefore, bool found)
        {
            int position;
            var media = MediaOf(fact);
            // The race numbers its sources as they are added, so a source joins both under one lock.
            lock (queueGate)
            {
                // Two lookups may find the same source at once.
                if (!queuedKeys.Add(KeyOf(candidate))) return;
                position = queued.Count;
                queued.Add(candidate);
                queuedFacts.Add(fact);
                queuedMedia.Add(media);
                // A source found while the play starts is counted from the start of the play only (its patience was
                // decided when it was found); a known source waits its hedge delay after the source before it.
                var hedge = position == 0 || found ? TimeSpan.Zero : HedgeAfter(position);
                var patience = position == 0 || found ? notBefore : QualityPatience(position);
                // The known sources were slow enough to look for this one, so one that delivers doesn't queue behind them.
                // Nor does the first known one that delivers once its wait for a better copy is over, or when nobody can vouch
                // for the sources before it: those can hang, and hold every place in the race while they do.
                var ahead = (fact.IsCached || TrustOf(candidate.Context) == PlaybackTrust.Proven) &&
                    (found || startsTogether && !passedAhead && position > 0 && (patience > TimeSpan.Zero || NoneProven(position)));
                passedAhead |= ahead && !found;
                race.Add((token, abandonment) => StartAsync(position, token, abandonment), hedge, patience, SourceLimit(position), ahead);
                // A lower quality that waits anyway doesn't start a moment before a better copy found meanwhile is ready.
                if (found && ahead && !IsBelow(quality, media) && media != null && UsuallyReadyBy(candidate.Context, patience) is { } ready)
                    race.HoldBackFor(position, ready, index => IsBelow(quality, QueuedMedia(index)));
            }
        }

        // When a source that starts now is usually ready, but no later than its copy is worth waiting for.
        TimeSpan? UsuallyReadyBy(ProviderExecutionContext context, TimeSpan notBefore)
        {
            if (resuming || mode == "FastStart" || outcomes?.GetPlaybackStart(context, quality) is not { UpperStart: { } usual } start) return null;
            var ready = (race.Elapsed > notBefore ? race.Elapsed : notBefore) + usual;
            var longest = PlaybackStartPolicy.PatienceFor(mode, start) - (asked - firstAsked);
            return ready < longest ? ready : longest;
        }

        // How long the source before this one is given to answer before this one starts beside it.
        TimeSpan HedgeAfter(int position)
        {
            // The first source is the one that has, or most likely has, the file the listener started. Another source's
            // answer can rarely be used, so it is asked only once the first has failed or used half of what a seek may take.
            if (resuming) return position == 1 ? ProgressiveCachingStream.SeekWaitTimeout / 2 : ShortestHedge;
            if (StartsBeside(position)) return TimeSpan.Zero;
            var delay = PlaybackStartPolicy.HedgeDelay(mode);
            if (outcomes?.GetPlaybackStart(QueuedCandidate(position - 1).Context, quality)?.UpperStart is { } upper)
            {
                var longest = mode == "BestQuality" ? delay : LongestHedge;
                delay = upper + HedgeMargin;
                if (delay < ShortestHedge) delay = ShortestHedge;
                if (delay > longest) delay = longest;
            }
            return delay;
        }

        // Sources start together up to and including the first one that has proven itself, so a play never rests on a
        // source nobody can vouch for. Best quality keeps a lower-quality source from winning that way.
        bool StartsBeside(int position) => startsTogether && NoneProven(position) &&
            (mode != "BestQuality" || PlaybackStartPolicy.CompareQuality(QueuedMedia(position), QueuedMedia(position - 1)) >= 0);

        bool NoneProven(int count) => Enumerable.Range(0, count).All(index => !QueuedFact(index).IsCached &&
            TrustOf(QueuedCandidate(index).Context) != PlaybackTrust.Proven);

        // A source below the quality of the one it races waits, from the start of the play, until a better copy has
        // had a fair chance; one of the same quality or better does not.
        TimeSpan QualityPatience(int position)
        {
            if (resuming) return TimeSpan.Zero;
            // Better copies that usually fail get the usual delay to surprise, not the long patience of one that works, and
            // none at all when they never worked.
            if (UsuallyFail(position))
                return PlaybackStartPolicy.IsLossless(QueuedMedia(position)) || QueuedMedia(position) == null || NeverDeliver(position)
                    ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode);
            var before = QueuedMedia(position - 1);
            if (PlaybackStartPolicy.ShouldHedge(mode, before, QueuedFact(position)) &&
                PlaybackStartPolicy.HedgeDelay(mode, quality, QueuedMedia(position), before) <= PlaybackStartPolicy.HedgeDelay(mode))
                return TimeSpan.Zero;
            // An app that gave up and asked again has already waited: its earlier attempts count.
            var left = BetterCopyPatience(position, QueuedMedia(position)) - (asked - firstAsked);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        bool UsuallyFail(int count) => startsTogether && mode != "BestQuality" && Enumerable.Range(0, count).All(index =>
            !QueuedFact(index).IsCached && TrustOf(QueuedCandidate(index).Context) == PlaybackTrust.Weak);

        bool NeverDeliver(int count) => Enumerable.Range(0, count).All(index => outcomes?.NeverDelivers(QueuedCandidate(index).Context) == true);

        // The longest that one of the better copies among the first sources is worth waiting for.
        TimeSpan BetterCopyPatience(int count, ProviderMediaFormat? media) => Enumerable.Range(0, count)
            .Where(index => QueuedMedia(index) == null || PlaybackStartPolicy.CompareQuality(QueuedMedia(index), media) > 0)
            .Where(index => TrustOf(QueuedCandidate(index).Context) != PlaybackTrust.Weak)
            .Select(WorthWaiting).DefaultIfEmpty(mode == "BestQuality" ? PlaybackStartPolicy.LowerQualityPatience : PlaybackStartPolicy.HedgeDelay(mode)).Max();

        // A source that only failed lately is given the usual delay to surprise. Its failures count for less by the hour, and
        // without this each evening began with the long wait again.
        TimeSpan WorthWaiting(int index)
        {
            var context = QueuedCandidate(index).Context;
            return mode != "BestQuality" && outcomes?.OnlyFails(context) == true
                ? PlaybackStartPolicy.HedgeDelay(mode) : PlaybackStartPolicy.PatienceFor(mode, outcomes?.GetPlaybackStart(context, quality));
        }

        // How long a source may keep its place in the race. It goes on starting after that, beside the next one, so one
        // never timed is given the shortest limit: a few hanging sources must not keep a working one waiting.
        TimeSpan SourceLimit(int index)
        {
            var limit = TrustOf(QueuedCandidate(index).Context) != PlaybackTrust.Weak &&
                outcomes?.GetPlaybackStart(QueuedCandidate(index).Context, quality)?.UpperStart is { } upper &&
                upper * 4 > ShortestSourceStart ? upper * 4 : ShortestSourceStart;
            var cap = GetSourceStartTimeout();
            return limit < cap ? limit : cap;
        }

        void Failed(int index, PlaybackStartResult item)
        {
            var error = item.Error ?? new(ProviderErrorKind.TransientFailure);
            lock (queueGate) failures.Add(error);
            if (index == ServedPosition()) servedFailed.TrySetResult();
            failedProvider ??= QueuedCandidate(index).Provider.Id;
            fallbackReason = $"fallback-{error.Code}";
        }

        bool Faulted(int index, Exception error)
        {
            if (protocol.CancellationToken.IsCancellationRequested) return false;
            if (error is LocalCapacityException busy) capacityFailure ??= busy;
            var failure = error is LocalCapacityException ? ProviderError.LocalCapacity() : new ProviderError(ProviderErrorKind.TransientFailure);
            lock (queueGate) failures.Add(failure);
            if (index == ServedPosition()) servedFailed.TrySetResult();
            var provider = QueuedCandidate(index).Provider.Id;
            failedProvider ??= provider;
            fallbackReason = $"fallback-{failure.Code}";
            if (error is OperationCanceledException) NoteAttempt(protocol, provider, failure, timedOut: true, elapsed: race.Elapsed);
            else logger?.LogInformation("Playback source {Provider} could not start ({ErrorType})", provider, error.GetType().Name);
            return true;
        }

        // Once a source has failed, one found in its place is waited for only if it is known to deliver: the search for
        // others goes on beside one nobody can vouch for, so the listener doesn't sit through two failures in a row.
        TimeSpan LookFurtherAfter(int index) => startsTogether && !QueuedFact(index).IsCached &&
            TrustOf(QueuedCandidate(index).Context) != PlaybackTrust.Proven ? TimeSpan.Zero : LongestHedge;

        // The place of the source that served the start of the song, or -1 when it is not among those asked.
        int ServedPosition()
        {
            lock (queueGate) return served == null ? -1 : queued.FindIndex(candidate => ServedBy(served, candidate, candidate.TrackId ?? requestedTrack));
        }

        // Another source's file may carry on only once the one the listener has part of is out of reach: its source
        // failed, or used the time a source gets.
        async Task ServedSourceGoneAsync(int position, CancellationToken cancellation)
        {
            if (ServedPosition() is not (>= 0 and var first) || first == position) return;
            var left = SourceLimit(first) - race.Elapsed;
            if (left <= TimeSpan.Zero) return;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            await Task.WhenAny(servedFailed.Task, Task.Delay(left, clock, timer.Token));
            timer.Cancel();
            cancellation.ThrowIfCancellationRequested();
        }

        // The known sources failed or hang: the listener's other sources are looked for, again each time what was found
        // fails too.
        async Task<bool> RefillAsync()
        {
            // A search may name a source that joined the race while it ran; the next one goes on from there.
            for (var search = 0; search < MaximumPlaybackStarts; search++)
            {
                if (!race.HasRoom || await resolveAvailability() is not { } refreshed) return false;
                var before = race.Count;
                await EnqueueAsync(refreshed.Candidates);
                if (race.Count > before) return true;
            }
            return false;
        }

        async Task LaterSourceAsync(TimeSpan due, CancellationToken cancellation)
        {
            if (due > TimeSpan.Zero) await Task.Delay(due, clock, cancellation);
            Volatile.Write(ref laterUnderway, true);
            // One nobody can vouch for may hang like the ones before it, so it joins and the search goes on beside it.
            for (var search = 0; search < MaximumPlaybackStarts && !cancellation.IsCancellationRequested; search++)
            {
                ProviderRoutePlan<IProviderStreamingCapability>? found;
                try { found = await laterSources!(cancellation); }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    logger?.LogDebug("Other playback sources are unavailable ({ErrorType})", error.GetType().Name);
                    return;
                }
                if (found == null) return;
                await JoinAsync(found, cancellation);
                if (!NoneProven(Queued())) return;
            }
        }

        // The sources found that aren't in the race yet join it up to and including the first that delivers: one lookup may
        // name several, and those nobody can vouch for can all hang.
        async Task JoinAsync(ProviderRoutePlan<IProviderStreamingCapability> found, CancellationToken cancellation)
        {
            HashSet<(string, Guid?, string)> known;
            lock (queueGate) known = [.. queuedKeys];
            // A source known before but paused for this song is in the plan too, and must not hide the one just found.
            foreach (var candidate in found.Candidates.Where(candidate => IsAutomaticProvider(candidate.Provider.Id, policy) &&
                !known.Contains(KeyOf(candidate))).OrderByDescending(candidate => TrustOf(candidate.Context) == PlaybackTrust.Proven))
            {
                if (cancellation.IsCancellationRequested) return;
                PlaybackStartCandidate? fact = null;
                try { fact = await ReadPlaybackStartCandidateAsync(protocol, candidate, requestedTrack, quality, Queued()); }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    // The search is only an extra chance; the source already starting decides the play.
                    logger?.LogDebug("The other playback source could not be read ({ErrorType})", error.GetType().Name);
                }
                if (fact == null) continue;
                // A lossy source still waits out the patience a lossless start is given, counted from the start of the play,
                // so a slow search does not add to it.
                var patience = PlaybackStartPolicy.HedgeDelay(mode, quality, fact.Media, QueuedMedia(0));
                // It waits no longer than a known source of its quality would.
                var fair = !UsuallyFail(knownCount) ? BetterCopyPatience(knownCount, MediaOf(fact))
                    : NeverDeliver(knownCount) ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode);
                if (fair < patience) patience = fair;
                if (knownAreSlow && patience <= PlaybackStartPolicy.HedgeDelay(mode)) patience = TimeSpan.Zero;
                Enqueue(candidate, fact, patience, found: true);
                if (!NoneProven(Queued())) return;
            }
        }

        async Task<PlaybackStartResult> StartAsync(int index, CancellationToken cancellation, CancellationToken abandonment)
        {
            var candidate = QueuedCandidate(index);
            var track = candidate.TrackId ?? requestedTrack;
            var servedStart = ServedBy(served, candidate, track);
            var sourceQuality = servedStart ? served!.SourceQuality : quality;
            var scope = managedTrackCache?.ScopeFor(protocol, candidate.Context.Account?.AccountId, sourceQuality,
                candidate.Context.Account?.Revision) ?? new DownloadedSongMappingScope(candidate.Context.Account?.AccountId, sourceQuality);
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
                    var cached = await OpenAvailableCacheAsync(protocol, candidate.Context, track, sourceQuality,
                        requestedRange?.Ranges.Single().From, false, requestedRange != null, cancellation, resuming ? served : null);
                    if (cached != null)
                    {
                        if (resuming ? !ContinuesServedFile(served, cached) :
                            qualityMode != "FastStart" && PlaybackStartPolicy.CompareQuality(cached.Lease.Media, QueuedMedia(index)) < 0)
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
                if (candidateCooldownFailure != null && !(servedStart && MayResumePaused(candidateCooldownFailure)))
                {
                    NoteCooldown(protocol, candidate.Context, track, quality, candidateCooldownFailure);
                    return new(index, null, candidate.Context, track, candidateCooldownFailure, null);
                }
                if (startsTogether) managedTrackCache?.MakeRoom(candidate.Context.ProviderId);
                var deadline = startDeadline;
                var remaining = deadline - clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) throw new OperationCanceledException(cancellation);
                using var timeout = new CancellationTokenSource(remaining, clock);
                using var sourceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
                abandoning = CancellationTokenSource.CreateLinkedTokenSource(abandonment, timeout.Token, startDeadlineCancellation);
                var execution = new ProviderExecutionContext(candidate.Context.Actor, candidate.Context.ProviderId,
                    candidate.Context.Account, candidate.Context.Policy, candidate.Context.OperationId,
                    candidate.Context.CorrelationId, deadline, sourceCancellation.Token, candidate.Context.IdempotencyKey)
                {
                    PlaybackAbandonment = abandoning.Token,
                    PlaybackTransferDeadline = candidate.Implementation is IProviderDownloadStreamingCapability ? transferDeadline : null
                };
                var leaseFailed = false;
                async Task<ProviderOutcome<ProviderStreamLease>> ResolveAsync()
                {
                    var resolved = await candidate.Implementation.GetStreamLeaseAsync(execution, new(track, sourceQuality, requestedRange?.Ranges.Single().From));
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
                            var refreshed = await candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(execution, token, opening: true), new(track, sourceQuality, offset));
                            if (!refreshed.IsSuccess) ThrowRouteFailure(refreshed.Error!);
                            return await OpenAtAsync(refreshed.RequireValue(), new(offset, end), null, token);
                        }, candidate.Provider.Id);
                }
                catch (LocalCapacityException error)
                {
                    capacityFailure ??= error;
                    outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(ProviderError.LocalCapacity());
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(new(ProviderErrorKind.TransientFailure)); }
                if (timeout.IsCancellationRequested && outcome.Error?.Kind == ProviderErrorKind.Canceled)
                    outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(new(ProviderErrorKind.TransientFailure));
                if (outcome.IsSuccess) response = outcome.RequireValue().Response;
                // Another source won while this one was starting. Being stopped says nothing about it, so nothing is
                // recorded: it may be needed again if the winner breaks.
                abandonment.ThrowIfCancellationRequested();
                cancellation.ThrowIfCancellationRequested();
                if (outcome.Error?.Code == "stream-range-unavailable")
                {
                    // From another source than the listener's it means a shorter file, which the others may not have, and
                    // it says nothing about the source's health.
                    var ended = EndsAtRange(served, servedStart, track, requestedTrack, requestedRange);
                    return new(index, null, execution, track, ended || served == null ? outcome.Error
                        : ProviderError.StreamFileChanged(TransientRetryAfter), null)
                    { EndsPlay = ended };
                }
                if (outcome.Error?.Code != "audio-profile-unavailable") outcomes?.ObservePlayback(execution, track, quality, outcome.Error, clock.GetElapsedTime(started),
                    outcome.IsSuccess ? outcome.RequireValue().Lease.Media : null);
                if (!leaseFailed && outcome.Error?.Code != "audio-profile-unavailable") outcomes?.Observe(execution, ProviderCapabilityKind.Streaming, outcome.Error, clock.GetElapsedTime(started));
                if (!outcome.IsSuccess)
                {
                    NoteAttempt(protocol, candidate.Provider.Id, outcome.Error, timedOut: timeout.IsCancellationRequested,
                        elapsed: clock.GetElapsedTime(started));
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
                    var renewed = await candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(execution, token), new(track, sourceQuality, offset));
                    if (!renewed.IsSuccess) ThrowRouteFailure(renewed.Error!);
                    return await OpenAtAsync(renewed.RequireValue(), new(offset, end), tag, token);
                }
                await ProviderPlaybackStream.AttachAsync(response, lease.SupportsByteRanges, ResumeAsync, Failed, clock, streamCancellation);
                sourceFacts.ExpectedDurationSeconds = await ExpectedPlaybackDurationAsync(execution, track, requestedTrack);
                sourceFacts.SourceFailed = Failed;
                async Task<HttpResponseMessage> FullAsync(CancellationToken token)
                {
                    var full = await OpenCandidateAsync(
                        () => candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(execution, token), new(track, sourceQuality)),
                        selected => OpenAtAsync(selected, null, null, token), false, null, token,
                        sourceFacts.ExpectedDurationSeconds, timingProvider: candidate.Provider.Id);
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
                    execution.Account?.AccountId, EffectiveQuality: sourceQuality, SelectionReason: reason,
                    ServingAccountRevision: execution.Account?.Revision)
                { FileFacts = sourceFacts, OpenOriginalResponseAsync = FullAsync };
                if (resuming && !ContinuesServedFile(served, stream))
                {
                    if (!MayJoinLost(served, stream))
                    {
                        abandoning.Cancel();
                        return new(index, null, execution, track, ProviderError.StreamFileChanged(TransientRetryAfter), null);
                    }
                    await ServedSourceGoneAsync(index, cancellation);
                }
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
        bool timedOut = false, bool paused = false, TimeSpan? wait = null, TimeSpan? elapsed = null)
    {
        if (protocol.IsReadOnly || protocol.IsPreparation || PlaybackStartTimings.Current is not { Enabled: true } timing) return;
        if (paused) timing.Attempt(provider, PlaybackAttemptOutcome.Paused, PlaybackAttemptOutcome.Seconds(wait));
        else if (error != null && PlaybackAttemptOutcome.Of(error, timedOut) is { } outcome)
            timing.Attempt(provider, outcome, PlaybackAttemptOutcome.RetryAfterSeconds(error), elapsed);
    }

    /// <summary>
    /// The answer for a play no source could start. A song no source has, an app that can't take any source's format
    /// and a listener refused by every source keep their own answers. When those are mixed, the answer is the one someone
    /// can act on: another format, then a sign-in, and "not found" only when nothing else was said. Anything else may
    /// clear by itself, so it is a 503 with the soonest wait a source asked for, or a short one.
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
    /// Notes a source skipped because this song failed there moments ago. A source that lacks the song stays "not found";
    /// any other failure pauses the song there until the wait it asked for has passed.
    /// </summary>
    private void NoteCooldown(ProtocolExecutionContext protocol, ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality, ProviderError? failure = null)
    {
        if (outcomes == null || (failure ?? outcomes.GetPlaybackCooldownFailure(context, track, quality)) is not { } error) return;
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
        /// <summary>The failure is the play's answer, whatever the other sources say.</summary>
        public bool EndsPlay { get; init; }
        public ProtocolProviderStream TakeStream()
        {
            var result = Stream!;
            Stream = null;
            return result;
        }
        public void Dispose() { Stream?.Response.Dispose(); gate?.Dispose(); abandonment?.Dispose(); }
    }
}
