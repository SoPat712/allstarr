using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using SourceOutcome = allstarr.Core.Capabilities.ProviderOutcome<(System.Net.Http.HttpResponseMessage Response,
    allstarr.Core.Capabilities.ProviderStreamLease Lease)>;
using SourcePlan = allstarr.Core.Routing.ProviderRoutePlan<allstarr.Core.Capabilities.IProviderStreamingCapability>;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    /// <summary>
    /// The start of a song somebody is waiting to hear. Its sources start one after another in the listener's order, the
    /// next one beside a slow one, and the first that is ready plays. Others are looked for when the known ones fail or are slow.
    /// </summary>
    private sealed class RacedStart
    {
        // A play starts at most this many sources, and at most this many at once: the rest are asked only if these fail.
        private const int MaximumStarts = 6;
        private const int MaximumStartsInFlight = 3;
        // A source that has started before is raced once it is slower than three in four of its remembered starts, plus a
        // margin, within these bounds; one never timed waits the start preference's usual delay.
        private static readonly TimeSpan HedgeMargin = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan ShortestHedge = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan LongestHedge = TimeSpan.FromSeconds(3);
        // A source holds its place in the race for four times its usual start, at least this long and at most the configured
        // source start time. It goes on starting after that: on a slow line every source is slow.
        private static readonly TimeSpan ShortestSourceStart = TimeSpan.FromSeconds(6);

        private readonly ProtocolProviderGateway gateway;
        private readonly StreamOpening opening;
        private readonly IProviderOutcomeObserver? outcomes;
        private readonly TimeProvider clock;
        private readonly ProtocolExecutionContext protocol;
        private readonly ProviderExternalResourceId requestedTrack;
        private readonly ProviderAudioQuality quality;
        private readonly EffectiveProviderPolicySnapshot policy;
        private readonly bool resuming;
        private readonly PlaybackStreamSource? served;
        private readonly string mode;
        private readonly string qualityMode;
        private readonly string startReason;
        private readonly bool startsTogether;
        private readonly DateTimeOffset asked;
        private readonly DateTimeOffset firstAsked;
        private readonly PlaybackStartRace<PlaybackStartResult> race;

        private readonly object gate = new();
        // The sources in the order the race starts them.
        private readonly List<QueuedSource> queued = [];
        private readonly HashSet<(string Provider, Guid? Account, string Track)> queuedKeys = [];
        private readonly List<ProviderError> failures = [];
        private ProviderError? cooldownFailure;
        private LocalCapacityException? capacityFailure;
        private string? failedProvider;
        private string? fallbackReason;
        // Completes once the source that served the start of the song has failed.
        private readonly TaskCompletionSource servedFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool passedAhead;
        private int knownCount;
        private bool knownAreSlow;
        private bool searchUnderway;

        private sealed record QueuedSource(int Position, ProviderRouteCandidate<IProviderStreamingCapability> Candidate,
            ProviderExternalResourceId Track, bool ServedStart, PlaybackStartCandidate Fact, ProviderMediaFormat? Media)
        {
            public ProviderExecutionContext Context => Candidate.Context;
        }

        public RacedStart(ProtocolProviderGateway gateway, StreamOpening opening, EffectiveProviderPolicySnapshot policy)
        {
            this.gateway = gateway;
            this.opening = opening;
            this.policy = policy;
            outcomes = gateway.outcomes;
            clock = gateway.clock;
            protocol = opening.Protocol;
            requestedTrack = opening.Track;
            quality = opening.Quality;
            resuming = opening.Resuming;
            served = resuming ? opening.Previous : null;
            mode = policy.Preferences.PlaybackStart ?? "Balanced";
            qualityMode = mode == "FastStart" && (protocol.IsPreparation || protocol.IsOriginalDownload) ? "Balanced" : mode;
            startReason = mode switch
            {
                "FastStart" => "playback-start-fast",
                "BestQuality" => "playback-start-quality",
                _ => "playback-start-balanced"
            };
            // Asking several sources at once is for someone waiting to hear the song, not for downloads or preparation.
            startsTogether = outcomes != null && !resuming && !protocol.IsOriginalDownload && !protocol.IsPreparation;
            asked = clock.GetUtcNow();
            firstAsked = resuming || protocol.IsOriginalDownload || protocol.IsPreparation || protocol.IsReadOnly ? asked
                : gateway.playbackActivity?.FirstAsked(protocol, protocol.RequestedItemId ?? ProtocolItemId(requestedTrack), quality, asked) ?? asked;
            race = new(clock, protocol.IsOriginalDownload ? 2 : MaximumStartsInFlight, MaximumStarts,
                item => item.Stream != null || item.EndsPlay, item => item.Dispose(), LookFurtherAfter, gate);
        }

        public async Task<ProtocolProviderStream> RunAsync(SourcePlan plan)
        {
            var (eligible, facts) = await EnqueueAsync(plan.Candidates);
            // Sources that have all been slow to start, or of which none is known to deliver what the listener asked for, are
            // raced at once by another source that has the song, instead of after the usual hedge delay.
            knownCount = race.Count;
            knownAreSlow = opening.LaterSources != null && knownCount > 0 && First(knownCount).All(source =>
                source.Fact.MedianStart > PlaybackStartPolicy.HedgeDelay(mode) || startsTogether && !Satisfies(source));
            var (winner, position) = await RaceAsync();
            using var result = winner;
            if (result.Error != null) ThrowRouteFailure(result.Error);
            RememberSlowSources();
            var stream = result.TakeStream();
            var movedFrom = failedProvider ?? (position > 0 ? Source(0).Candidate.Provider.Id : null);
            if (movedFrom != null && movedFrom != stream.ServingProviderId)
                gateway.logger?.LogInformation("Playback moved from {FromProvider} to {ToProvider} ({Reason})", movedFrom,
                    stream.ServingProviderId, failedProvider == null ? "slow-start" : failures.FirstOrDefault()?.Code ?? cooldownFailure?.Code ?? "unavailable");
            try
            {
                var accepted = await opening.AcceptAsync(stream, result.Execution, result.Track);
                if (!resuming) gateway.ScheduleCacheUpgrade(protocol, eligible, facts, requestedTrack, quality);
                return accepted;
            }
            catch { stream.Response.Dispose(); throw; }
        }

        private async Task<(PlaybackStartResult Winner, int Position)> RaceAsync()
        {
            using var searching = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken);
            // When another source is found while the known ones are still starting, it races them the way one more known source
            // would.
            var later = opening.LaterSources != null && knownCount > 0
                ? AddLaterSourcesAsync(knownAreSlow ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode), searching.Token) : null;
            (PlaybackStartResult? Winner, int Index) outcome;
            try
            {
                outcome = await race.RunAsync(Failed, Faulted, RefillAsync,
                    idle => later is not { IsCompleted: false } || idle && !Volatile.Read(ref searchUnderway) ? null : later,
                    protocol.CancellationToken);
            }
            catch (OperationCanceledException) when (protocol.CancellationToken.IsCancellationRequested)
            {
                // A source that used its full time was slow however the wait ended: listeners skip long before a start runs out.
                foreach (var index in race.Overdue) RememberSlow(Source(index));
                if (opening.Leaving.IsCancellationRequested) throw;
                // The start ran out of time: the sources still starting are named as timed out before the play ends.
                foreach (var index in race.Abandoned) NoteTimedOut(Source(index));
                lock (gate) failures.Add(new(ProviderErrorKind.TransientFailure));
                throw Failure();
            }
            finally { searching.Cancel(); }
            return outcome.Winner != null ? (outcome.Winner, outcome.Index) : throw Failure();
        }

        // A source that had its full time while another won is named as too slow for this play. It was stopped before it could
        // answer, so nothing pauses it, but it counts when sources are ordered. So does one that lost after the wait a better
        // copy gets, and later than it usually answers: with nothing remembered, every play would wait for it again.
        private void RememberSlowSources()
        {
            foreach (var index in race.Overdue)
            {
                NoteTimedOut(Source(index));
                RememberSlow(Source(index));
            }
            foreach (var index in race.Abandoned.Except(race.Overdue))
            {
                var source = Source(index);
                var ran = race.RanFor(index);
                var patience = outcomes?.OnlyFails(source.Context) == true ? PlaybackStartPolicy.HedgeDelay(mode) : PlaybackStartPolicy.ShortestPatience;
                if (ran >= patience && !(outcomes?.GetPlaybackStart(source.Context, quality)?.UpperStart >= ran)) RememberSlow(source);
            }
        }

        private void RememberSlow(QueuedSource source) =>
            outcomes?.ObserveSlowPlayback(source.Context, source.Track, quality, race.RanFor(source.Position));

        private void NoteTimedOut(QueuedSource source) => NoteAttempt(protocol, source.Candidate.Provider.Id,
            new(ProviderErrorKind.TransientFailure), timedOut: true, elapsed: race.Elapsed);

        // A play refused only for lack of capacity says which resource is short.
        private Exception Failure() => PlaybackStartFailure(failures, cooldownFailure) is var failure &&
            failure is LocalCapacityException && capacityFailure != null ? capacityFailure : failure;

        private QueuedSource Source(int index) { lock (gate) return queued[index]; }

        private QueuedSource[] First(int count) { lock (gate) return queued.Take(count).ToArray(); }

        private (string, Guid?, string) KeyOf(ProviderRouteCandidate<IProviderStreamingCapability> candidate) =>
            (candidate.Provider.Id, candidate.Context.Account?.AccountId, (candidate.TrackId ?? requestedTrack).Value);

        private PlaybackTrust Trust(QueuedSource source) => gateway.TrustOf(source.Context);

        // A saved file, or a source that delivers what the listener asked for.
        private bool Satisfies(QueuedSource source) => source.Fact.IsCached ||
            Trust(source) == PlaybackTrust.Proven && (knownCount == 1 || !IsBelow(quality, source.Media));

        // The sources offered that aren't in the race yet and may play without being picked by hand.
        private ProviderRouteCandidate<IProviderStreamingCapability>[] NotQueued(
            IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> offered)
        {
            HashSet<(string, Guid?, string)> known;
            lock (gate) known = [.. queuedKeys];
            return offered.Where(candidate => gateway.IsAutomaticProvider(candidate.Provider.Id, policy) && !known.Contains(KeyOf(candidate))).ToArray();
        }

        // Orders offered sources the way a start tries them (OrderStartAsync) and adds them behind those already queued.
        // A source paused for this song is noted and left out.
        private async Task<(ProviderRouteCandidate<IProviderStreamingCapability>[] Eligible, List<PlaybackStartCandidate> Facts)> EnqueueAsync(
            IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> offered)
        {
            var eligible = NotQueued(offered).DistinctBy(KeyOf).Take(32).ToArray();
            var (facts, order) = await gateway.OrderStartAsync(protocol, eligible, requestedTrack, quality, qualityMode, served: served);
            // After a restart nobody knows who served the start. A source that has been delivering most likely did, and the
            // rest of a song has no time to wait for one that may not answer.
            if (resuming && served == null)
                order = [.. order.OrderByDescending(index => gateway.TrustOf(eligible[index].Context) == PlaybackTrust.Proven)];
            for (var index = 0; index < eligible.Length; index++)
            {
                if (facts.Any(fact => fact.Index == index)) continue;
                var candidate = eligible[index];
                var track = candidate.TrackId ?? requestedTrack;
                gateway.NoteCooldown(protocol, candidate.Context, track, quality);
                if (outcomes?.GetPlaybackCooldownFailure(candidate.Context, track, quality) is { } paused)
                {
                    cooldownFailure ??= paused;
                    failedProvider ??= candidate.Provider.Id;
                }
            }
            foreach (var index in order)
                Enqueue(eligible[index], facts.First(fact => fact.Index == index), TimeSpan.Zero, found: false);
            return (eligible, facts);
        }

        /// <param name="found">Found while the play starts, rather than known when it began.</param>
        private void Enqueue(ProviderRouteCandidate<IProviderStreamingCapability> candidate, PlaybackStartCandidate fact, TimeSpan notBefore, bool found)
        {
            var track = candidate.TrackId ?? requestedTrack;
            var servedStart = ServedBy(served, candidate, track);
            var media = MediaOf(fact);
            // The race numbers its sources as they are added, so a source joins both under one lock.
            lock (gate)
            {
                // Two lookups may find the same source at once.
                if (!queuedKeys.Add(KeyOf(candidate))) return;
                var position = queued.Count;
                queued.Add(new(position, candidate, track, servedStart, fact, media));
                // A source found while the play starts is counted from the start of the play only (its patience was
                // decided when it was found); a known source waits its hedge delay after the source before it.
                var hedge = position == 0 || found ? TimeSpan.Zero : HedgeAfter(position);
                var patience = position == 0 || found ? notBefore : QualityPatience(position);
                // The known sources were slow enough to look for this one, so one that delivers doesn't queue behind them.
                // Nor does the first known one that delivers once its wait for a better copy is over, or when nobody can vouch
                // for the sources before it: those can hang, and hold every place in the race while they do.
                var ahead = (fact.IsCached || gateway.TrustOf(candidate.Context) == PlaybackTrust.Proven) &&
                    (found || startsTogether && !passedAhead && position > 0 && (patience > TimeSpan.Zero || NoneProven(position)));
                passedAhead |= ahead && !found;
                race.Add((token, abandonment) => StartAsync(Source(position), token, abandonment), hedge, patience, SourceLimit(position), ahead);
                // A lower quality that waits anyway doesn't start a moment before a better copy found meanwhile is ready.
                if (found && ahead && !IsBelow(quality, media) && media != null && UsuallyReadyBy(candidate.Context, patience) is { } ready)
                    race.HoldBackFor(position, ready, index => IsBelow(quality, Source(index).Media));
            }
        }

        private ProviderMediaFormat? MediaOf(PlaybackStartCandidate fact) =>
            qualityMode != "FastStart" && PlaybackStartPolicy.CompareQuality(fact.AvailableMedia, fact.Media) > 0
                ? fact.AvailableMedia : fact.Media;

        // When a source that starts now is usually ready, but no later than its copy is worth waiting for.
        private TimeSpan? UsuallyReadyBy(ProviderExecutionContext context, TimeSpan notBefore)
        {
            if (resuming || mode == "FastStart" || outcomes?.GetPlaybackStart(context, quality) is not { UpperStart: { } usual } start) return null;
            var ready = (race.Elapsed > notBefore ? race.Elapsed : notBefore) + usual;
            var longest = PlaybackStartPolicy.PatienceFor(mode, start) - (asked - firstAsked);
            return ready < longest ? ready : longest;
        }

        // How long the source before this one is given to answer before this one starts beside it.
        private TimeSpan HedgeAfter(int position)
        {
            // The first source is the one that has, or most likely has, the file the listener started. Another source's
            // answer can rarely be used, so it is asked only once the first has failed or used half of what a seek may take.
            if (resuming) return position == 1 ? ProgressiveCachingStream.SeekWaitTimeout / 2 : ShortestHedge;
            if (StartsBeside(position)) return TimeSpan.Zero;
            var delay = PlaybackStartPolicy.HedgeDelay(mode);
            if (outcomes?.GetPlaybackStart(Source(position - 1).Context, quality)?.UpperStart is { } upper)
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
        private bool StartsBeside(int position) => startsTogether && NoneProven(position) &&
            (mode != "BestQuality" || PlaybackStartPolicy.CompareQuality(Source(position).Media, Source(position - 1).Media) >= 0);

        private bool NoneProven(int count) => First(count).All(source => !source.Fact.IsCached && Trust(source) != PlaybackTrust.Proven);

        // A source below the quality of the one it races waits, from the start of the play, until a better copy has
        // had a fair chance; one of the same quality or better does not.
        private TimeSpan QualityPatience(int position)
        {
            if (resuming) return TimeSpan.Zero;
            var (source, before) = (Source(position), Source(position - 1).Media);
            // Better copies that usually fail get the usual delay to surprise, not the long patience of one that works, and
            // none at all when they never worked.
            if (UsuallyFail(position))
                return PlaybackStartPolicy.IsLossless(source.Media) || source.Media == null || NeverDeliver(position)
                    ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode);
            if (PlaybackStartPolicy.ShouldHedge(mode, before, source.Fact) &&
                PlaybackStartPolicy.HedgeDelay(mode, quality, source.Media, before) <= PlaybackStartPolicy.HedgeDelay(mode))
                return TimeSpan.Zero;
            // An app that gave up and asked again has already waited: its earlier attempts count.
            var left = BetterCopyPatience(position, source.Media) - (asked - firstAsked);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        private bool UsuallyFail(int count) => startsTogether && mode != "BestQuality" &&
            First(count).All(source => !source.Fact.IsCached && Trust(source) == PlaybackTrust.Weak);

        private bool NeverDeliver(int count) => First(count).All(source => outcomes?.NeverDelivers(source.Context) == true);

        // The longest that one of the better copies among the first sources is worth waiting for.
        private TimeSpan BetterCopyPatience(int count, ProviderMediaFormat? media) => First(count)
            .Where(source => source.Media == null || PlaybackStartPolicy.CompareQuality(source.Media, media) > 0)
            .Where(source => Trust(source) != PlaybackTrust.Weak)
            .Select(source => WorthWaiting(source.Context))
            .DefaultIfEmpty(mode == "BestQuality" ? PlaybackStartPolicy.LowerQualityPatience : PlaybackStartPolicy.HedgeDelay(mode)).Max();

        // A source that only failed lately is given the usual delay to surprise. Its failures count for less by the hour, and
        // without this each evening began with the long wait again.
        private TimeSpan WorthWaiting(ProviderExecutionContext context) => mode != "BestQuality" && outcomes?.OnlyFails(context) == true
            ? PlaybackStartPolicy.HedgeDelay(mode) : PlaybackStartPolicy.PatienceFor(mode, outcomes?.GetPlaybackStart(context, quality));

        // How long a source may keep its place in the race. It goes on starting after that, beside the next one, so one
        // never timed is given the shortest limit: a few hanging sources must not keep a working one waiting.
        private TimeSpan SourceLimit(int index)
        {
            var source = Source(index);
            var limit = Trust(source) != PlaybackTrust.Weak &&
                outcomes?.GetPlaybackStart(source.Context, quality)?.UpperStart is { } upper &&
                upper * 4 > ShortestSourceStart ? upper * 4 : ShortestSourceStart;
            var cap = gateway.Timeouts.GetSourceStartTimeout();
            return limit < cap ? limit : cap;
        }

        private void Failed(int index, PlaybackStartResult item) => NoteFailure(index, item.Error ?? new(ProviderErrorKind.TransientFailure));

        private bool Faulted(int index, Exception error)
        {
            if (protocol.CancellationToken.IsCancellationRequested) return false;
            if (error is LocalCapacityException busy) capacityFailure ??= busy;
            var failure = error is LocalCapacityException ? ProviderError.LocalCapacity() : new ProviderError(ProviderErrorKind.TransientFailure);
            NoteFailure(index, failure);
            var provider = Source(index).Candidate.Provider.Id;
            if (error is OperationCanceledException) NoteAttempt(protocol, provider, failure, timedOut: true, elapsed: race.Elapsed);
            else gateway.logger?.LogInformation("Playback source {Provider} could not start ({ErrorType})", provider, error.GetType().Name);
            return true;
        }

        private void NoteFailure(int index, ProviderError error)
        {
            lock (gate) failures.Add(error);
            if (index == ServedPosition()) servedFailed.TrySetResult();
            failedProvider ??= Source(index).Candidate.Provider.Id;
            fallbackReason = $"fallback-{error.Code}";
        }

        // Once a source has failed, one found in its place is waited for only if it is known to deliver: the search for
        // others goes on beside one nobody can vouch for, so the listener doesn't sit through two failures in a row.
        private TimeSpan LookFurtherAfter(int index) => startsTogether && Source(index) is var source && !source.Fact.IsCached &&
            Trust(source) != PlaybackTrust.Proven ? TimeSpan.Zero : LongestHedge;

        // The place of the source that served the start of the song, or -1 when it is not among those asked.
        private int ServedPosition() { lock (gate) return queued.FindIndex(source => source.ServedStart); }

        // Another source's file may carry on only once the one the listener has part of is out of reach: its source
        // failed, or used the time a source gets.
        private async Task ServedSourceGoneAsync(int position, CancellationToken cancellation)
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
        private async Task<bool> RefillAsync()
        {
            // A search may name a source that joined the race while it ran; the next one goes on from there.
            for (var search = 0; search < MaximumStarts; search++)
            {
                if (!race.HasRoom || await opening.FindMoreForRaceAsync() is not { } refreshed) return false;
                var before = race.Count;
                await EnqueueAsync(refreshed.Candidates);
                if (race.Count > before) return true;
            }
            return false;
        }

        private async Task AddLaterSourcesAsync(TimeSpan due, CancellationToken cancellation)
        {
            if (due > TimeSpan.Zero) await Task.Delay(due, clock, cancellation);
            Volatile.Write(ref searchUnderway, true);
            // One nobody can vouch for may hang like the ones before it, so it joins and the search goes on beside it.
            for (var search = 0; search < MaximumStarts && !cancellation.IsCancellationRequested; search++)
            {
                SourcePlan? found;
                try { found = await opening.LaterSources!(cancellation); }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    gateway.logger?.LogDebug("Other playback sources are unavailable ({ErrorType})", error.GetType().Name);
                    return;
                }
                if (found == null) return;
                await JoinAsync(found, cancellation);
                if (!NoneProven(race.Count)) return;
            }
        }

        // The sources found that aren't in the race yet join it up to and including the first that delivers: one lookup may
        // name several, and those nobody can vouch for can all hang.
        private async Task JoinAsync(SourcePlan found, CancellationToken cancellation)
        {
            // A source known before but paused for this song is in the plan too, and must not hide the one just found.
            foreach (var candidate in NotQueued(found.Candidates).OrderByDescending(candidate => gateway.TrustOf(candidate.Context) == PlaybackTrust.Proven))
            {
                if (cancellation.IsCancellationRequested) return;
                PlaybackStartCandidate? fact = null;
                try { fact = await gateway.ReadPlaybackStartCandidateAsync(protocol, candidate, requestedTrack, quality, race.Count); }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    // The search is only an extra chance; the source already starting decides the play.
                    gateway.logger?.LogDebug("The other playback source could not be read ({ErrorType})", error.GetType().Name);
                }
                if (fact == null) continue;
                // A lossy source still waits out the patience a lossless start is given, counted from the start of the play,
                // so a slow search does not add to it.
                var patience = PlaybackStartPolicy.HedgeDelay(mode, quality, fact.Media, Source(0).Media);
                // It waits no longer than a known source of its quality would.
                var fair = !UsuallyFail(knownCount) ? BetterCopyPatience(knownCount, MediaOf(fact))
                    : NeverDeliver(knownCount) ? TimeSpan.Zero : PlaybackStartPolicy.HedgeDelay(mode);
                if (fair < patience) patience = fair;
                if (knownAreSlow && patience <= PlaybackStartPolicy.HedgeDelay(mode)) patience = TimeSpan.Zero;
                Enqueue(candidate, fact, patience, found: true);
                if (!NoneProven(race.Count)) return;
            }
        }

        private ProviderAudioQuality QualityFrom(QueuedSource source) => source.ServedStart ? served!.SourceQuality : quality;

        // One source's start: its saved file when there is one, and the source itself otherwise.
        private async Task<PlaybackStartResult> StartAsync(QueuedSource source, CancellationToken cancellation, CancellationToken abandonment)
        {
            var (context, track, cache) = (source.Context, source.Track, gateway.managedTrackCache);
            var started = clock.GetTimestamp();
            IDisposable? place = null;
            var transferred = false;
            try
            {
                if (cache != null)
                {
                    var scope = cache.ScopeFor(protocol, context.Account?.AccountId, QualityFrom(source), context.Account?.Revision);
                    place = await cache.BeginOpenAsync(track, scope, context.Account?.Revision, false, cancellation,
                        originalDownload: protocol.IsOriginalDownload);
                    if (await OpenSavedAsync(source, cancellation) is { } saved)
                    {
                        if (!CanDeliverCached(protocol, saved))
                        {
                            saved.Response.Dispose();
                            return new(null, context, track, ProviderError.AudioProfileUnavailable(), null);
                        }
                        transferred = true;
                        return new(saved with { SelectionReason = $"{startReason}:managed-cache" }, context, track, null, place);
                    }
                }
                if (outcomes?.GetPlaybackCooldownFailure(context, track, quality) is { } paused &&
                    !(source.ServedStart && MayResumePaused(paused)))
                {
                    gateway.NoteCooldown(protocol, context, track, quality, paused);
                    return new(null, context, track, paused, null);
                }
                if (startsTogether) cache?.MakeRoom(context.ProviderId);
                var result = await AskAsync(source, started, place, cancellation, abandonment);
                transferred = result.Stream != null;
                return result;
            }
            finally { if (!transferred) place?.Dispose(); }
        }

        // The saved file, unless it is another file than the one being continued or a worse one than the source would send.
        private async Task<ProtocolProviderStream?> OpenSavedAsync(QueuedSource source, CancellationToken cancellation)
        {
            var saved = await gateway.OpenAvailableCacheAsync(protocol, source.Context, source.Track, QualityFrom(source),
                opening.Range?.Ranges.Single().From, false, opening.Range != null, cancellation, resuming ? served : null);
            if (saved == null || !(resuming ? !ContinuesServedFile(served, saved)
                : qualityMode != "FastStart" && PlaybackStartPolicy.CompareQuality(saved.Lease.Media, source.Media) < 0)) return saved;
            saved.Response.Dispose();
            return null;
        }

        private async Task<PlaybackStartResult> AskAsync(QueuedSource source, long started, IDisposable? place,
            CancellationToken cancellation, CancellationToken abandonment)
        {
            var (candidate, track) = (source.Candidate, source.Track);
            CancellationTokenSource? abandoning = null;
            HttpResponseMessage? response = null;
            var transferred = false;
            try
            {
                var remaining = opening.StartDeadline - clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) throw new OperationCanceledException(cancellation);
                using var timeout = new CancellationTokenSource(remaining, clock);
                using var starting = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
                abandoning = CancellationTokenSource.CreateLinkedTokenSource(abandonment, timeout.Token, opening.OutOfTime);
                var execution = Until(candidate.Context, opening.StartDeadline, starting.Token) with
                {
                    PlaybackAbandonment = abandoning.Token,
                    PlaybackTransferDeadline = candidate.Implementation is IProviderDownloadStreamingCapability ? opening.TransferDeadline : null
                };
                var audio = new SourceAudio(gateway, candidate, execution, track, quality, QualityFrom(source)) { Started = started };
                SourceOutcome outcome;
                try
                {
                    outcome = await audio.OpenAsync(opening.Range, await gateway.ExpectedPlaybackDurationAsync(execution, track, requestedTrack),
                        protocol.AudioDelivery, starting.Token);
                }
                catch (LocalCapacityException error)
                {
                    capacityFailure ??= error;
                    outcome = SourceOutcome.Failure(ProviderError.LocalCapacity());
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { outcome = SourceOutcome.Failure(new(ProviderErrorKind.TransientFailure)); }
                if (timeout.IsCancellationRequested && outcome.Error?.Kind == ProviderErrorKind.Canceled)
                    outcome = SourceOutcome.Failure(new(ProviderErrorKind.TransientFailure));
                if (outcome.IsSuccess) response = outcome.RequireValue().Response;
                // Another source won while this one was starting. Being stopped says nothing about it, so nothing is
                // recorded: it may be needed again if the winner breaks.
                abandonment.ThrowIfCancellationRequested();
                cancellation.ThrowIfCancellationRequested();
                if (outcome.Error?.Code == "stream-range-unavailable")
                {
                    // From another source than the listener's it means a shorter file, which the others may not have, and
                    // it says nothing about the source's health.
                    var ended = EndsAtRange(served, source.ServedStart, track, requestedTrack, opening.Range);
                    return new(null, execution, track, ended || served == null ? outcome.Error
                        : ProviderError.StreamFileChanged(TransientRetryAfter), null)
                    { EndsPlay = ended };
                }
                if (outcome.Error?.Code != "audio-profile-unavailable")
                {
                    outcomes?.ObservePlayback(execution, track, quality, outcome.Error, audio.Elapsed,
                        outcome.IsSuccess ? outcome.RequireValue().Lease.Media : null);
                    if (!audio.LeaseFailed) outcomes?.Observe(execution, ProviderCapabilityKind.Streaming, outcome.Error, audio.Elapsed);
                }
                if (!outcome.IsSuccess)
                {
                    NoteAttempt(protocol, candidate.Provider.Id, outcome.Error, timedOut: timeout.IsCancellationRequested, elapsed: audio.Elapsed);
                    return new(null, execution, track, outcome.Error, null);
                }
                var lease = outcome.RequireValue().Lease;
                await audio.ContinueWhenBrokenAsync(outcome.RequireValue().Response, lease, opening.Leaving);
                audio.Facts.ExpectedDurationSeconds = await gateway.ExpectedPlaybackDurationAsync(execution, track, requestedTrack);
                var stream = audio.ToStream(outcome.RequireValue().Response, lease,
                    $"{fallbackReason ?? startReason}:{execution.Account?.ResolutionReason ?? "account-free"}:remote");
                if (resuming && !ContinuesServedFile(served, stream))
                {
                    if (!MayJoinLost(served, stream))
                    {
                        abandoning.Cancel();
                        return new(null, execution, track, ProviderError.StreamFileChanged(TransientRetryAfter), null);
                    }
                    await ServedSourceGoneAsync(source.Position, cancellation);
                }
                transferred = true;
                return new(stream, execution, track, null, place, abandoning);
            }
            finally
            {
                if (!transferred)
                {
                    if (clock.GetUtcNow() >= opening.StartDeadline && !opening.Leaving.IsCancellationRequested) abandoning?.Cancel();
                    response?.Dispose();
                    abandoning?.Dispose();
                }
            }
        }
    }

    /// <summary>What one source's start came to. It holds the stream, and what the stream needs, until the play takes it.</summary>
    private sealed class PlaybackStartResult(ProtocolProviderStream? stream, ProviderExecutionContext execution,
        ProviderExternalResourceId track, ProviderError? error, IDisposable? place, CancellationTokenSource? abandonment = null) : IDisposable
    {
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
        public void Dispose() { Stream?.Response.Dispose(); place?.Dispose(); abandonment?.Dispose(); }
    }
}
