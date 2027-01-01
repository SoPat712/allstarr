using System.Net.Http.Headers;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Settings;
using SourcePlan = allstarr.Providers.Contracts.ProviderRoutePlan<allstarr.Providers.Contracts.IProviderStreamingCapability>;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    /// <param name="standsIn">The song plays in place of the one asked for, which keeps an identity of its own.</param>
    /// <param name="chosen">A person picked this copy, so nothing another service sent of the same recording plays for it.</param>
    private async Task<ProtocolProviderStream?> OpenSourceAsync(ProtocolExecutionContext protocol, string providerId, string externalId,
        ProviderAudioQuality quality, string? rangeHeader, bool headOnly, bool standsIn = false, bool chosen = false)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (protocol.Actor is null) return null;
        protocol.CancellationToken.ThrowIfCancellationRequested();
        return await new StreamOpening(this, protocol, providerId, externalId, quality, rangeHeader, headOnly, standsIn, chosen).OpenAsync();
    }

    /// <summary>
    /// One request for a song's audio: which song it is, a copy that is already here, the sources that have it, others when
    /// those fail, and what is noted about the stream before the app gets it.
    /// </summary>
    private sealed partial class StreamOpening
    {
        // How long a play waits at most for what is only read to help it.
        private static readonly TimeSpan QuickAvailabilityWait = TimeSpan.FromMilliseconds(200);
        // How long the song's own page and links may take before it is also looked for by name at the other sources.
        private static readonly TimeSpan LinkedSourcePatience = TimeSpan.FromSeconds(2);
        // Beside a source nobody can vouch for, only as long as it takes to note down the song both searches go by.
        private static readonly TimeSpan LinkedSourceHeadStart = TimeSpan.FromMilliseconds(300);

        private readonly ProtocolProviderGateway gateway;
        private readonly ITrackIdentityService? identities;
        private readonly IProviderOutcomeObserver? outcomes;
        private readonly PlaybackDeliveryActivityStore? playbackActivity;
        private readonly TimeProvider clock;

        private readonly ProtocolExecutionContext asked;
        private readonly (string Provider, string Song, ProviderAudioQuality Quality) askedFor;
        private readonly string? rangeHeader;
        private readonly long? rangeStart;
        private readonly bool headOnly;
        private readonly bool standsIn;
        // The request begins a song, for someone to hear (startsPlay) or to save, instead of continuing or checking one.
        private bool starts;
        private bool startsPlay;
        private readonly DateTimeOffset startedAt;
        private readonly DateTimeOffset protocolDeadline;

        private bool chosen;
        private CancellationTokenSource timeout = null!;
        private EffectiveProviderPolicySnapshot? policy;
        private string itemId = "";
        private string knownAs = "";
        private PlaybackStreamSource? pinnedDownload;
        private bool hasPlaybackIdentity;
        private string missKey = "";
        private IReadOnlyList<string> availabilityOrder = [];
        private ProviderRouteRequest streamRequest = null!;
        private SourcePlan plan = null!;

        // Where else the song was looked for.
        private readonly AlternativeAnswers alternatives = new();
        private readonly object alternativeGate = new();
        private Task<bool>? alternativeMatch;
        private bool alternativeTried;
        private Task<bool>? laterLookup;
        private bool availabilityAttempted;
        private bool linkedSourcesTried;
        // The latest moment this request may still use. A download source's start is given longer than the request's own
        // deadline, so a search for another source after it gets the rest of that window instead of none.
        private DateTimeOffset fallbackLimit;
        // Set once the song's sources are known; a copy the household keeps isn't replaced.
        private Action<ProtocolProviderStream>? lookForBetterCopy;

        public ProtocolExecutionContext Protocol { get; private set; }
        /// <summary>Ends when the app leaves; the stream goes on being read under it.</summary>
        public CancellationToken Leaving => asked.CancellationToken;
        /// <summary>Ends when the time to open the song is up.</summary>
        public CancellationToken OutOfTime => timeout.Token;
        public ProviderExternalResourceId Track { get; private set; } = null!;
        public ProviderAudioQuality Quality { get; private set; }
        public RangeHeaderValue? Range { get; }
        /// <summary>The request is for the rest of a song that already began, or for all of it once the app knows its size.</summary>
        public bool Resuming { get; private set; }
        /// <summary>What this app was last sent of the song.</summary>
        public PlaybackStreamSource? Previous { get; private set; }
        public DateTimeOffset StartDeadline { get; private set; }
        public DateTimeOffset TransferDeadline
        {
            get
            {
                var deadline = startedAt.Add(gateway.Timeouts.GetDownloadStreamTimeout());
                return deadline > protocolDeadline ? deadline : protocolDeadline;
            }
        }
        /// <summary>Looks for other sources while the known ones are starting; null when that isn't worth it.</summary>
        public Func<CancellationToken, Task<SourcePlan?>>? LaterSources { get; private set; }

        public StreamOpening(ProtocolProviderGateway gateway, ProtocolExecutionContext asked, string providerId, string externalId,
            ProviderAudioQuality quality, string? rangeHeader, bool headOnly, bool standsIn, bool chosen)
        {
            this.gateway = gateway;
            identities = gateway.identities;
            outcomes = gateway.outcomes;
            playbackActivity = gateway.playbackActivity;
            clock = gateway.clock;
            this.asked = Protocol = asked;
            askedFor = (providerId, externalId, quality);
            this.rangeHeader = rangeHeader;
            this.headOnly = headOnly;
            this.standsIn = standsIn;
            this.chosen = chosen;
            Range = headOnly ? null : StreamByteRanges.Parse(rangeHeader);
            rangeStart = Range?.Ranges.Single().From;
            Resuming = Range != null && rangeStart != 0;
            starts = !Resuming && !headOnly && !asked.IsReadOnly && !asked.IsPreparation;
            startsPlay = starts && !asked.IsOriginalDownload;
            startedAt = clock.GetUtcNow();
            protocolDeadline = asked.Deadline;
            if (Resuming && startedAt.Add(ProgressiveCachingStream.SeekWaitTimeout) < protocolDeadline)
                protocolDeadline = startedAt.Add(ProgressiveCachingStream.SeekWaitTimeout);
            StartDeadline = fallbackLimit = protocolDeadline;
        }

        private bool MayUseOthers => Track.ProviderId == "allstarr" || IsAutomatic(Track.ProviderId);

        private bool IsAutomatic(string providerId) => gateway.IsAutomaticProvider(providerId, policy);

        public async Task<ProtocolProviderStream?> OpenAsync()
        {
            using var routeTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Route);
            if (protocolDeadline <= startedAt) throw new OperationCanceledException(asked.CancellationToken);
            using var openingTimeout = timeout = new CancellationTokenSource(protocolDeadline - startedAt, clock);
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(asked.CancellationToken, openingTimeout.Token);
            Protocol = asked.Within(protocolDeadline, opening.Token) with { AudioDelivery = asked.IsOriginalDownload ? null : asked.AudioDelivery };
            if (!await ChooseSongAsync()) return null;
            if (Protocol.IsPreparation && playbackActivity?.WasStreamOpened(itemId) == true) return null;
            var underway = Resuming && !Protocol.IsReadOnly ? playbackActivity?.StartUnderway(Protocol, itemId, Quality) : null;
            Previous = playbackActivity?.StreamFor(Protocol, itemId, Quality);
            if (Previous?.IsAskedWhole(Range) == true) (Resuming, starts, startsPlay) = (true, false, false);
            if (underway != null)
            {
                // The song is just starting for this app, and its rest has to come from the source that start gets, not from
                // the one an earlier play had.
                var patience = asked.Deadline - clock.GetUtcNow();
                if (patience <= TimeSpan.Zero) throw new OperationCanceledException(Protocol.CancellationToken);
                if (patience > ProgressiveCachingStream.LongestSeekWait) patience = ProgressiveCachingStream.LongestSeekWait;
                await underway.WaitAsync(patience, clock, asked.CancellationToken);
                return await gateway.OpenSourceAsync(asked, askedFor.Provider, askedFor.Song, askedFor.Quality, rangeHeader, headOnly, standsIn, chosen);
            }
            // Picked while the song plays, the copy waits for its next start: the rest of a file comes from where it began.
            if (chosen && Resuming && Previous != null && (Previous.ProviderId != Track.ProviderId || Previous.ExternalId != Track.Value)) return null;
            using var starting = starts ? playbackActivity?.Starting(Protocol, itemId, Quality) : null;
            var canonicalDownload = Protocol.IsOriginalDownload && Track.ProviderId == "allstarr";
            // The rest of a file being saved comes from the source its beginning came from, also when that was another
            // source than its own.
            pinnedDownload = Range != null && (canonicalDownload || Protocol.IsOriginalDownload && Resuming &&
                Previous != null && Previous.ProviderId != Track.ProviderId) ? Previous : null;
            hasPlaybackIdentity = !chosen && (canonicalDownload || !Protocol.IsOriginalDownload &&
                (!string.IsNullOrWhiteSpace(Protocol.Client.DeviceId) ||
                 Protocol.Protocol == ProtocolKind.Subsonic && !string.IsNullOrWhiteSpace(Protocol.Client.ClientId)));
            if (await OpenKeptAsync() is { } kept)
            {
                if (!Protocol.IsPreparation) return await AcceptAsync(kept, null, null);
                kept.Response.Dispose();
                return null;
            }
            if (await gateway.PickedSongAsync(Protocol, Track.ProviderId, Track.Value, policy) is { } picked) Track = picked;
            missKey = CacheKeyBuilder.BuildPlaybackRouteNegativeKey(Protocol.RequireActor().EffectiveUserId, Track.ProviderId, Track.Value,
                Quality.ToString());
            // Seeks and conversions of a song that is stored whole read that copy, whatever its sources are up to.
            var cacheReplay = gateway.managedTrackCache != null && !headOnly && !Protocol.IsReadOnly && !Protocol.IsPreparation &&
                !Protocol.IsOriginalDownload && (Range != null || Protocol.AudioDelivery?.StartTimeTicks is > 0);
            if (!cacheReplay && await MissedLatelyAsync() || !await PlanSourcesAsync()) return null;
            routeTiming?.Dispose();
            using var selectionTiming = PlaybackStartTimings.Current?.Selecting();
            await WidenPlanAsync();
            if (cacheReplay && await OpenCompleteCopyAsync() is { } replayed) return replayed;
            await LookUpSourcesBesideThePlayAsync();
            await NotePausedSourcesAsync();
            if (plan.Candidates.Count == 0)
            {
                await FindMoreSourcesAsync();
                await NotePausedSourcesAsync();
            }
            if (plan.Candidates.Count == 0)
            {
                if (await gateway.PickedSongAsync(Protocol, Track.ProviderId, Track.Value, policy, byHouseholdRule: true) is { } handPicked)
                    return await gateway.OpenSourceAsync(asked, handPicked.ProviderId, handPicked.Value, askedFor.Quality, rangeHeader, headOnly, standsIn);
                await RefuseAsync();
                return null;
            }
            return await AskSourcesAsync(canonicalDownload);
        }

        // Which song is meant, in which quality, and whether this listener may play it.
        private async Task<bool> ChooseSongAsync()
        {
            var (providerId, externalId, quality) = (NormalizeProvider(askedFor.Provider), askedFor.Song, askedFor.Quality);
            if (Protocol.IsOriginalDownload) quality = ProviderAudioQuality.Any;
            if (await gateway.ResolveRecordingOnlySongAsync(Protocol, providerId, externalId) is { } named)
                // A song of a service that can't play any is chosen as its recording, wherever that plays from.
                (providerId, externalId, chosen) = ("allstarr", named.Id.ToString("D"), false);
            policy = await gateway.ResolveEffectivePolicyAsync(Protocol);
            if (providerId != "allstarr" && policy?.IsEnabled(providerId) == false)
                throw new UnauthorizedAccessException("That source is disabled for this listener.");
            // The configured quality is a ceiling for every route, including original file requests.
            if (policy != null) quality = Protocol.IsOriginalDownload ? AudioQualityPolicy.Limit(quality, policy.AudioQuality)
                : AudioQualityPolicy.ForPlay(quality, policy.AudioQuality);
            Quality = quality;
            if (Protocol.IsPreparation && (gateway.managedTrackCache?.CanPrepare(Protocol) != true ||
                quality == ProviderAudioQuality.DataSaver || policy?.AudioQuality == "DataSaver")) return false;
            Track = new(providerId, ProviderResourceKind.Track, externalId);
            if (!await gateway.AllowsCleanPlaybackAsync(Protocol, Track))
                throw new UnauthorizedAccessException(CleanOnlyProtocolContent.UnavailableMessage);
            itemId = Protocol.RequestedItemId ?? ProtocolItemId(Track);
            knownAs = standsIn ? ProtocolItemId(Track) : itemId;
            return true;
        }

        // The copy the household keeps of the song. An app without a device keeps its direct route to the source instead.
        private async Task<ProtocolProviderStream?> OpenKeptAsync()
        {
            if (!(chosen || hasPlaybackIdentity || Track.ProviderId == "allstarr" || Protocol.IsOriginalDownload) ||
                pinnedDownload is { ManagedFileId: null } || !MayUseOthers) return null;
            ProtocolProviderStream? kept;
            using (PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Kept))
                kept = await gateway.OpenHouseholdKeptAsync(Protocol, Track, Quality, headOnly, onlyFromItsService: chosen);
            if (kept == null) return null;
            if (pinnedDownload != null && kept.ServingManagedFileId != pinnedDownload.ManagedFileId)
            {
                kept.Response.Dispose();
                throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
            }
            // A copy kept since the song started may be another file; the rest of this one comes from its own source.
            if (Protocol.IsPreparation || !Resuming || ContinuesServedFile(Previous, kept)) return kept;
            kept.Response.Dispose();
            return null;
        }

        private async Task<bool> MissedLatelyAsync()
        {
            if (identities != null && gateway.registry.FindByCapability(ProviderCapabilityKind.Streaming).Count > 0 ||
                gateway.applicationCache?.IsEnabled != true || !await gateway.applicationCache.ExistsAsync(missKey)) return false;
            gateway.logger?.LogDebug("Skipping repeated playback translation miss for chosen provider {ChosenProvider}", Track.ProviderId);
            return true;
        }

        private Task<SourcePlan> PlanAsync() => gateway.router.PlanAsync<IProviderStreamingCapability>(streamRequest);

        private ProviderRouteRequest RequestFor(ProtocolExecutionContext context, IReadOnlyList<string> order, ProviderExternalResourceId? source) =>
            Request(context, context.RequireActor(), ProviderCapabilityKind.Streaming, "protocol-stream-open", order, source, Quality,
                allowFallback: true, allowManagedDownloads: true);

        // Every streaming source in the listener's order, and the one the song is from.
        private string[] EverySource() => gateway.ResolveProviderOrder(ProviderCapabilityKind.Streaming, policy)
            .Append(Track.ProviderId).Distinct(StringComparer.Ordinal).ToArray();

        // Plans the sources to ask. False when the song's own service only lists it and no other may play it.
        private async Task<bool> PlanSourcesAsync()
        {
            availabilityOrder = gateway.StoredStreamingOrder(policy);
            var order = policy?.IsEnabled(Track.ProviderId) != false ? EverySource()
                : gateway.ResolveProviderOrder(ProviderCapabilityKind.Streaming, policy);
            if (!hasPlaybackIdentity && Track.ProviderId != "allstarr" && pinnedDownload == null)
            {
                // A song whose own service only lists it is saved from one that has the audio.
                if (!Protocol.IsOriginalDownload && !order.Contains(Track.ProviderId, StringComparer.Ordinal)) return false;
                order = [Track.ProviderId];
            }
            if (pinnedDownload?.ManagedFileId != null) throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
            var continued = Resuming || pinnedDownload != null ? Previous : null;
            // Prefer the prior encoding when it still exists, but a lost session must not block playback.
            if (continued != null && order.Contains(continued.ProviderId, StringComparer.Ordinal))
                order = order.Prepend(continued.ProviderId).Distinct(StringComparer.Ordinal).ToArray();
            streamRequest = RequestFor(Protocol, order, continued is { ManagedFileId: null }
                ? new(continued.ProviderId, ProviderResourceKind.Track, continued.ExternalId) : Track);
            if (startsPlay && hasPlaybackIdentity && MayUseOthers)
            {
                var joining = FailQuietly(gateway.JoinSearchCopiesAsync(Protocol, knownAs, ProtocolItemId(Track), policy, Quality));
                // A database that is slow to answer costs the start no more than this; the copies then help the next play.
                if (!joining.IsCompleted) await Task.WhenAny(joining, Task.Delay(QuickAvailabilityWait, clock, Protocol.CancellationToken));
                Protocol.CancellationToken.ThrowIfCancellationRequested();
            }
            plan = await PlanAsync();
            if (!chosen && startsPlay && policy is { } listener)
                lookForBetterCopy = played => gateway.LookForBetterCopyBesideTheAudio(Protocol, Track, played, plan.Candidates, availabilityOrder,
                    listener, Quality, alternatives);
            return true;
        }

        // Narrows the plan to the file being saved, or widens it when the sources planned first can't be relied on.
        private async Task WidenPlanAsync()
        {
            if (pinnedDownload != null)
            {
                plan = plan with
                {
                    Candidates = plan.Candidates.Where(candidate => candidate.Provider.Id == pinnedDownload.ProviderId &&
                        (candidate.TrackId ?? Track).Value == pinnedDownload.ExternalId &&
                        candidate.Context.Account?.AccountId == pinnedDownload.AccountId &&
                        candidate.Context.Account?.Revision == pinnedDownload.AccountRevision).ToArray()
                };
                if (plan.Candidates.Count == 0) throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
            }
            if (plan.Candidates.Count == 0 && streamRequest.SourceTrackId != Track)
            {
                streamRequest = RequestFor(Protocol, streamRequest.ProviderPriority, Track);
                plan = await PlanAsync();
            }
            if (!chosen && startsPlay && !hasPlaybackIdentity && IsAutomatic(Track.ProviderId) &&
                plan.Candidates.Any(candidate => gateway.HasFailingPlaybackHealth(Protocol, candidate)))
            {
                streamRequest = RequestFor(Protocol, EverySource(), Track);
                plan = await PlanAsync();
            }
        }

        // The complete saved copy of the song, unless a source would start it in a better quality.
        private async Task<ProtocolProviderStream?> OpenCompleteCopyAsync()
        {
            var candidates = policy != null && hasPlaybackIdentity && !Resuming && rangeStart == 0
                ? plan.Candidates.Where(candidate => IsAutomatic(candidate.Provider.Id)).ToArray() : [];
            var facts = new List<PlaybackStartCandidate>();
            for (var index = 0; index < candidates.Length; index++)
                if (await gateway.ReadPlaybackStartCandidateAsync(Protocol, candidates[index], Track, Quality, index) is { } fact)
                    facts.Add(fact);
            var tried = new HashSet<(string Provider, Guid? Account, long? Revision, string Track)>();
            if (await OpenFromAsync(plan) is { } opened) return opened;
            // A complete file needs nothing from its source, so one that is paused or unwell doesn't keep it from playing.
            return plan.Decision.Candidates.Any(candidate => candidate.Status == ProviderRouteDecisionStatus.Rejected)
                ? await OpenFromAsync(await gateway.router.PlanAsync<IProviderStreamingCapability>(streamRequest with { CacheOnly = true })) : null;

            async Task<ProtocolProviderStream?> OpenFromAsync(SourcePlan stored)
            {
                foreach (var candidate in stored.Candidates)
                {
                    if (candidate.Provider.Id != Track.ProviderId && (!IsAutomatic(candidate.Provider.Id) || !MayUseOthers)) continue;
                    var (track, account) = (candidate.TrackId ?? Track, candidate.Context.Account);
                    if (!tried.Add((track.ProviderId, account?.AccountId, account?.Revision, track.Value))) continue;
                    var saved = await gateway.OpenAvailableCacheAsync(Protocol, candidate.Context, track, Quality, rangeStart, true, true,
                        Protocol.CancellationToken, Resuming ? Previous : null);
                    if (saved == null) continue;
                    if (Resuming && !ContinuesServedFile(Previous, saved) ||
                        policy?.Preferences.PlaybackStart != "FastStart" && facts.Any(fact =>
                            PlaybackStartPolicy.CompareQuality(fact.Media, saved.Lease.Media) > 0 ||
                            PlaybackStartPolicy.CompareQuality(fact.AvailableMedia, saved.Lease.Media) > 0))
                    {
                        saved.Response.Dispose();
                        continue;
                    }
                    var accepted = await AcceptAsync(saved with { SelectionReason = "replay:managed-cache" }, candidate.Context, track);
                    gateway.ScheduleCacheUpgrade(Protocol, candidates, facts, Track, Quality);
                    return accepted;
                }
                return null;
            }
        }

        // Other sources for a song known at only one are looked for alongside the play, not before it, so the first play
        // isn't held up: a source found at once joins the start, one found later can still race a slow start, and either helps
        // later plays. That starts with the song's own page, which a slow service can take seconds to answer.
        private async Task LookUpSourcesBesideThePlayAsync()
        {
            if (!startsPlay || plan.Candidates.Count != 1 || !hasPlaybackIdentity || identities == null ||
                gateway.applicationCache?.IsEnabled != true || !MayUseOthers) return;
            var candidate = plan.Candidates[0];
            var source = candidate.TrackId ?? Track;
            if (await gateway.AvailableCachedMediaAsync(Protocol, candidate.Context, source, Quality, Protocol.CancellationToken) != null) return;
            try
            {
                if (await gateway.ReadPlaybackMetadataAsync(candidate.Context, source) is not { } song) return;
                var known = plan;
                // A source that delivers, and lossless, has nothing to gain from a moment's wait for another.
                var enough = outcomes?.GetPlaybackTrust(candidate.Context) == PlaybackTrust.Proven &&
                    PlaybackStartPolicy.IsLossless(outcomes.GetPlaybackStart(candidate.Context, Quality)?.Media);
                // It begins with database writes, which are over before their task is returned, so only a thread of its
                // own keeps the wait below to its limit.
                var lookup = FailQuietly(Task.Run(async () =>
                {
                    await gateway.RememberPlayedTrackAsync(candidate.Context, source, knownAs);
                    await identities.RememberPlaybackMetadataAsync(candidate.Context, source, song, Protocol.CancellationToken);
                    return await gateway.TryResolvePlaybackAvailabilityAsync(known, availabilityOrder, Track, missKey, policy, Quality);
                }, Protocol.CancellationToken));
                if (!lookup.IsCompleted && (enough ||
                    await Task.WhenAny(lookup, Task.Delay(QuickAvailabilityWait, clock, Protocol.CancellationToken)) != lookup))
                    laterLookup = lookup;
                else if (lookup.IsCompletedSuccessfully && lookup.Result)
                    plan = await PlanAsync();
            }
            catch (Exception error) when (error is not OperationCanceledException || !Protocol.CancellationToken.IsCancellationRequested)
            { gateway.logger?.LogDebug("Playback alternatives are unavailable ({ErrorType})", error.GetType().Name); }
        }

        // Sources the plan left out because they are paused never get a turn; the listener's status still names them.
        private async Task NotePausedSourcesAsync()
        {
            if (outcomes == null || Protocol.IsReadOnly || Protocol.IsPreparation || PlaybackStartTimings.Current is not { Enabled: true }) return;
            // Sources skipped before any request: paused, rate limited, unwell or waiting for their helper.
            var paused = plan.Decision.Candidates.Where(item => item.Status == ProviderRouteDecisionStatus.Rejected &&
                item.ReasonCode is "circuit-open" or "rate-limit-budget-exhausted" or "health-unavailable" or "health-unauthorized" or
                    "sidecar-not-ready" && IsAutomatic(item.ProviderId)).ToArray();
            if (paused.Length == 0) return;
            // Only a source that would otherwise have been asked counts: one without the song was never a choice.
            var reachable = await gateway.router.PlanAsync<IProviderStreamingCapability>(plan.Request with { CacheOnly = true });
            foreach (var item in paused.Where(item => reachable.Candidates.Any(candidate => candidate.Provider.Id == item.ProviderId &&
                candidate.Context.Account?.AccountId == item.ProviderAccountId)))
            {
                var wait = outcomes.GetPauseRemaining(item.ProviderId, item.ProviderAccountId, plan.Request.Capability);
                switch (item.ReasonCode)
                {
                    case "circuit-open": NoteAttempt(Protocol, item.ProviderId, null, paused: true, wait: wait); break;
                    case "rate-limit-budget-exhausted":
                        NoteAttempt(Protocol, item.ProviderId, new(ProviderErrorKind.RateLimited, wait ?? TransientRetryAfter)); break;
                    case "health-unauthorized": NoteAttempt(Protocol, item.ProviderId, new(ProviderErrorKind.Unauthorized)); break;
                    default: NoteAttempt(Protocol, item.ProviderId, new(ProviderErrorKind.CapabilityUnavailable)); break;
                }
            }
        }

        // No source can play the song. Says why when the song's own source was refused, and remembers it when nobody has it.
        private async Task RefuseAsync()
        {
            var rejected = plan.Decision.Candidates;
            if (rejected.Any(item => item.ProviderId.Equals(Track.ProviderId, StringComparison.Ordinal) &&
                    item.ReasonCode is not ("capability-unavailable" or "verified-identity-required")))
                gateway.ThrowRejectedRoute(rejected.First(item => item.ProviderId == Track.ProviderId), Protocol.IsPreparation, playback: true);
            var isTranslationMiss = rejected.Any(item => item.ReasonCode == "verified-identity-required") &&
                rejected.All(item => item.ReasonCode is "capability-unavailable" or "verified-identity-required");
            if (isTranslationMiss && identities == null && gateway.applicationCache?.IsEnabled == true)
                await gateway.applicationCache.SetStringAsync(missKey, "1", ExactRouteMissTtl);
        }

        // Someone waiting to hear the song gets a race; everything else asks one source after another.
        private Task<ProtocolProviderStream?> AskSourcesAsync(bool canonicalDownload)
        {
            var boundedDownload = Protocol.IsOriginalDownload && starts;
            if (boundedDownload)
                StartWithin(canonicalDownload ? gateway.Timeouts.GetSourceStartTimeout() : gateway.Timeouts.GetOperationTimeout());
            if (policy == null || !hasPlaybackIdentity || pinnedDownload != null || headOnly || Protocol.IsReadOnly || Protocol.IsPreparation ||
                Protocol.IsOriginalDownload && (!canonicalDownload || Resuming) || !MayUseOthers) return AskInTurnAsync(boundedDownload);
            // A play with several sources keeps the whole protocol deadline, since each gets a bounded share of it. A
            // download's start keeps its own bound.
            if (boundedDownload) StartWithin(gateway.Timeouts.GetSourceStartTimeout());
            else if (!Resuming && plan.Candidates.Count(candidate => IsAutomatic(candidate.Provider.Id)) <= 1 &&
                plan.Candidates.Any(candidate => candidate.Implementation is IProviderDownloadStreamingCapability))
                StartDeadline = startedAt.Add(gateway.Timeouts.GetDownloadStreamTimeout());
            var remaining = StartDeadline - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new OperationCanceledException(Protocol.CancellationToken);
            timeout.CancelAfter(remaining);
            if (StartDeadline > fallbackLimit) fallbackLimit = StartDeadline;
            LaterSources = SearchForLaterSources(policy);
            return RaceAsync(policy);

            void StartWithin(TimeSpan budget)
            {
                if (startedAt.Add(budget) < StartDeadline) StartDeadline = startedAt.Add(budget);
            }
        }

        private async Task<ProtocolProviderStream?> RaceAsync(EffectiveProviderPolicySnapshot listener) =>
            await new RacedStart(gateway, this, listener).RunAsync(plan);

        // A song known at only one source, or only at sources that don't both deliver and start quickly, is looked for
        // elsewhere once its start is slow, so sources that keep the listener waiting and then fail have already been
        // raced by another that has the song.
        private Func<CancellationToken, Task<SourcePlan?>>? SearchForLaterSources(EffectiveProviderPolicySnapshot listener)
        {
            var soleSource = plan.Candidates.Count == 1 && identities != null && !Resuming;
            var noneQuick = identities != null && outcomes != null && !Resuming && !Protocol.IsOriginalDownload &&
                plan.Candidates.Count > 1 && !plan.Candidates.Any(Quick);
            // Quick, but only with a lower quality than asked for: a service that delivers may have a better copy, and it can
            // still join while the play waits for the known ones that might.
            var better = laterLookup != null || soleSource || noneQuick || Resuming || Protocol.IsOriginalDownload ||
                plan.Candidates.Any(candidate => Quick(candidate) && !IsBelow(Quality, outcomes?.GetPlaybackStart(candidate.Context, Quality)?.Media))
                ? [] : gateway.BetterServices(plan.Candidates, availabilityOrder, Quality);
            if (laterLookup == null && !soleSource && !noneQuick && better.Length == 0) return null;
            var lookedFurther = false;
            if (!soleSource || Quick(plan.Candidates[0])) return SearchAsync;
            // A sole source not known to deliver, and to start quickly, is looked for elsewhere as the play begins rather
            // than once its start turns out slow, so a source that has the song can race it.
            var early = FailQuietly(SearchAsync(Protocol.CancellationToken));
            var first = true;
            return token =>
            {
                if (!first) return SearchAsync(token);
                first = false;
                return early.WaitAsync(token);
            };

            // A source paused for this song starts nothing, however quick it usually is.
            bool Quick(ProviderRouteCandidate<IProviderStreamingCapability> candidate) =>
                outcomes?.GetPlaybackTrust(candidate.Context) == PlaybackTrust.Proven &&
                !outcomes.IsPlaybackCoolingDown(candidate.Context, candidate.TrackId ?? Track, Quality) &&
                outcomes.GetPlaybackStart(candidate.Context, Quality)?.MedianStart <=
                PlaybackStartPolicy.HedgeDelay(listener.Preferences.PlaybackStart ?? "Balanced");

            async Task<SourcePlan?> SearchAsync(CancellationToken token)
            {
                // Asked again when what it found first is a source nobody can vouch for.
                var further = lookedFurther;
                lookedFurther = true;
                var found = further ? await MatchAlternativeAsync(further: true).WaitAsync(token)
                    : better.Length > 0 ? await FailQuietly(gateway.FindBetterCopyAsync(SearchContext(), Track, better, LinksOf(), listener, Quality,
                        alternatives)).WaitAsync(token)
                    : laterLookup == null ? await MatchAlternativeAsync().WaitAsync(token)
                    : !soleSource ? await laterLookup.WaitAsync(token)
                    : await PlaybackStartRace.FirstFoundAsync([() => laterLookup, () => MatchAlternativeAsync()], 2,
                        NobodyVouched() ? LinkedSourceHeadStart : LinkedSourcePatience, clock, token);
                if (!(alternatives.TakeFound() || found)) return null;
                return await gateway.router.PlanAsync<IProviderStreamingCapability>(StreamRequestFor(SearchContext()));
            }
        }

        private ProviderExternalResourceId[] LinksOf() => gateway.LinksOf(plan.Candidates);

        private bool NobodyVouched() => outcomes != null &&
            !plan.Candidates.Any(candidate => outcomes.GetPlaybackTrust(candidate.Context) == PlaybackTrust.Proven);

        // A search that would start with too little of the request left uses the rest of the start's window instead.
        private ProtocolExecutionContext SearchContext() =>
            Protocol.Deadline - clock.GetUtcNow() >= gateway.SearchSettings.SearchBudget || fallbackLimit <= Protocol.Deadline
                ? Protocol : Protocol.Within(fallbackLimit, Protocol.CancellationToken);

        private ProviderRouteRequest StreamRequestFor(ProtocolExecutionContext context) => ReferenceEquals(context, Protocol)
            ? streamRequest : RequestFor(context, streamRequest.ProviderPriority, streamRequest.SourceTrackId);

        // The song is looked for at the listener's other sources once per request: a slow start and a failed one share it.
        // When the source it found failed too, or nobody can vouch for it (further), the search goes on; it leaves out the
        // sources already linked.
        private Task<bool> MatchAlternativeAsync(bool afterFailure = false, bool further = false)
        {
            lock (alternativeGate)
            {
                alternativeTried |= further;
                if (alternativeMatch != null && !(alternativeTried && alternativeMatch is { IsCompletedSuccessfully: true, Result: true }))
                {
                    alternativeTried |= afterFailure;
                    return alternativeMatch;
                }
                alternativeTried = afterFailure;
                // Beside several known sources only one that isn't among them helps, and one that delivers helps most.
                var racing = plan.Candidates.Count > 1
                    ? plan.Candidates.Select(candidate => candidate.Provider.Id).ToHashSet(StringComparer.Ordinal) : null;
                return alternativeMatch = FailQuietly(gateway.TryMatchPlaybackAlternativeAsync(SearchContext(), Track, availabilityOrder, policy,
                    Quality, alternatives, LinksOf(), racing, waiting: afterFailure || further || racing != null || NobodyVouched()));
            }
        }

        // Another service's copy found now is all but never the file the listener already has part of.
        public async Task<SourcePlan?> FindMoreForRaceAsync() =>
            (!Resuming || Previous == null) && await FindMoreSourcesAsync(again: true) ? plan : null;

        /// <summary>
        /// Looks for other sources once the known ones have failed, and plans them. A race asks again after each find, since it
        /// counts its starts; sources asked in turn start over after the one search there is.
        /// </summary>
        private async Task<bool> FindMoreSourcesAsync(bool again = false)
        {
            // A song is saved from its own source, and from another only when that one gave nothing.
            if (chosen || Protocol.IsPreparation || availabilityAttempted && !again ||
                Protocol.IsOriginalDownload && (Resuming || pinnedDownload != null) || !MayUseOthers) return false;
            var searching = SearchContext();
            var extended = !ReferenceEquals(searching, Protocol);
            if (extended) streamRequest = StreamRequestFor(searching);
            // Sources the song is linked to already go first; when those fail too, it is looked for.
            if (!hasPlaybackIdentity && Track.ProviderId != "allstarr" && !linkedSourcesTried)
            {
                linkedSourcesTried = true;
                streamRequest = RequestFor(searching, EverySource(), Track);
                plan = await PlanAsync();
                if (plan.Candidates.Any(candidate => candidate.Provider.Id != Track.ProviderId)) return true;
            }
            availabilityAttempted = true;
            if (Protocol.IsReadOnly) return false;
            try
            {
                // The plan in hand carries the request's own deadline, which has passed.
                if (extended && plan.Request.Deadline < searching.Deadline) plan = await PlanAsync();
                var resolving = gateway.TryResolvePlaybackAvailabilityAsync(plan, availabilityOrder, Track, missKey, policy, Quality,
                    name: Track.ProviderId != "allstarr" ? () => alternatives.NameAsync(NameAsync) : null);
                // With nothing playing, both ways of looking for the song start at once.
                var linked = await PlaybackStartRace.FirstFoundAsync([() => resolving, () => MatchAlternativeAsync(afterFailure: true)], 2,
                    TimeSpan.Zero, clock, searching.CancellationToken);
                // A copy the other search found after this one had already answered counts too.
                linked |= alternatives.TakeFound();
                if (linked) plan = await PlanAsync();
                return linked;
            }
            catch (OperationCanceledException) when (!Leaving.IsCancellationRequested) { return false; }

            // The search of the listener's other services names such a song too, but only when one of them can be asked; with
            // none, this is the only place it gets its name. The source's own page gets no longer than a search would.
            async Task<bool> NameAsync()
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(searching.CancellationToken);
                limit.CancelAfter(gateway.SearchSettings.SearchBudget);
                return await gateway.RememberFailedSourceAsync(searching, Track, limit.Token);
            }
        }
    }

    /// <summary>Work that goes on without anyone waiting for its end; its failure is not reported as unobserved.</summary>
    private static T FailQuietly<T>(T work) where T : Task
    {
        _ = work.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return work;
    }
}
