using System.Collections.Concurrent;
using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private const int MaxAlternativeCodes = 3;
    private const int MaxNamingSources = 3;

    /// <summary>
    /// What the listener's other services answered about one play's song. Each is asked once per play: a search made
    /// after the source it found failed too goes on with those still answering and those not asked yet.
    /// </summary>
    private sealed class AlternativeAnswers
    {
        private readonly HashSet<string> taken = new(StringComparer.Ordinal);
        private Lazy<Task<bool>>? named;

        internal ConcurrentDictionary<string, Task<AlternativeAnswer>> Asked { get; } = new(StringComparer.Ordinal);

        /// <summary>Names a song nothing is known about yet, once for all the services asked about it.</summary>
        internal Task<bool> NameAsync(Func<Task<bool>> name) =>
            LazyInitializer.EnsureInitialized(ref named, () => new Lazy<Task<bool>>(name)).Value;

        /// <summary>Whether the service has a copy the play was not offered yet, or may still turn out to.</summary>
        internal bool MayOffer(string provider)
        {
            lock (taken) return !taken.Contains(provider) && (!Asked.TryGetValue(provider, out var answer) || !answer.IsCompleted || Found(answer));
        }

        internal bool HasFound(string provider)
        {
            lock (taken) return !taken.Contains(provider) && Asked.TryGetValue(provider, out var answer) && Found(answer);
        }

        /// <summary>
        /// Whether copies were found since the last call. Their songs are linked, so a plan made after this offers them all.
        /// </summary>
        internal bool TakeFound()
        {
            lock (taken) return Asked.Where(item => Found(item.Value)).Count(item => taken.Add(item.Key)) > 0;
        }

        /// <summary>Whether one of these services has the song, or all of them said that they don't.</summary>
        internal bool Settled(IEnumerable<string> services) => Asked.Values.Any(Found) || services.All(provider =>
            Asked.TryGetValue(provider, out var answer) && answer is { IsCompletedSuccessfully: true, Result.Outcome: "no-match" or "filtered" or "already-linked" });

        private static bool Found(Task<AlternativeAnswer> answer) => answer is { IsCompletedSuccessfully: true, Result.Found: true };
    }

    private sealed record AlternativeAnswer(bool Found, string Outcome);

    /// <summary>The song at each source that is linked to it, those of sources that deliver first: any can say what the song is.</summary>
    private ProviderExternalResourceId[] LinksOf(IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> sources) =>
        sources.Where(source => source.TrackId != null).OrderBy(source => outcomes?.GetPlaybackTrust(source.Context) != PlaybackTrust.Proven)
            .Select(source => source.TrackId!).ToArray();

    private TrackMatchDecisionEngine PlaybackMatcher(EffectiveProviderPolicySnapshot? policy) =>
        (playbackMatcher ?? new TrackMatchDecisionEngine()).WithLocalPriorityWindow(
            policy?.LocalPreferenceWindow ?? 0.07, policy?.Preferences.ExplicitFilter == "CleanOnly"
                ? ProviderExplicitContentPolicy.CleanOnly : ProviderExplicitContentPolicy.Allow);

    /// <param name="waiting">The listener hears nothing meanwhile, so the services that deliver are asked first.</param>
    private async Task<bool> TryMatchPlaybackAlternativeAsync(ProtocolExecutionContext protocol,
        ProviderExternalResourceId source, IReadOnlyList<string> order, EffectiveProviderPolicySnapshot? policy,
        ProviderAudioQuality quality, AlternativeAnswers answers, IReadOnlyList<ProviderExternalResourceId> linked,
        IReadOnlySet<string>? known = null, bool waiting = false)
    {
        if (identities is not { } recordings || protocol.IsReadOnly || protocol.IsPreparation) return false;
        var started = clock.GetTimestamp();
        var deadline = clock.GetUtcNow().Add(SearchSettings.SearchBudget);
        if (protocol.Deadline < deadline) deadline = protocol.Deadline;
        var remaining = deadline - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            NoneFound("out-of-time");
            return false;
        }
        var timeout = new CancellationTokenSource(remaining, clock);
        var bounded = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken, timeout.Token);
        var lookup = new AlternativeLookup(this, recordings, protocol, source, order, policy, quality, answers, linked,
            started, deadline, bounded.Token);
        var asked = order.Where(provider => provider != source.ProviderId && IsAutomaticProvider(provider, policy) &&
            known?.Contains(provider) != true);
        if (waiting)
        {
            var proven = outcomes?.ProvenPlaybackProviders();
            asked = asked.OrderBy(provider => proven?.Contains(provider) != true);
        }
        var services = asked.ToArray();
        var open = services.Where(answers.MayOffer).ToArray();
        try
        {
            var found = open.Any(answers.HasFound) || await PlaybackStartRace.FirstFoundAsync(open.Select(provider => (Func<Task<bool>>)(async () =>
                (await answers.Asked.GetOrAdd(provider, lookup.AskAsync)).Found)).ToArray(), SourceLookupsAtOnce, SourceLookupHeadStart, clock, bounded.Token);
            if (found) return true;
        }
        catch (OperationCanceledException) when (!protocol.CancellationToken.IsCancellationRequested) { }
        finally
        {
            // The services still answering go on until the search's own time is up.
            _ = Task.WhenAll(answers.Asked.Values).ContinueWith(_ => { bounded.Dispose(); timeout.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        protocol.CancellationToken.ThrowIfCancellationRequested();
        // What each service answered, by its id and outcome only, so a play that could not move on says why.
        NoneFound(services.Length == 0 ? "no-other-source" : string.Join(", ", services.Select(provider =>
            $"{provider}={(!answers.Asked.TryGetValue(provider, out var answer) ? "not-asked" :
                !answer.IsCompletedSuccessfully ? "out-of-time" : answer.Result.Found ? "already-tried" : answer.Result.Outcome)}")));
        return false;

        void NoneFound(string why) =>
            logger?.LogInformation("No other source found for a {SourceProvider} song ({Outcomes})", source.ProviderId, why);
    }

    /// <summary>Looks for one song at the other services, each asked once, and links the copies that are proven to be it.</summary>
    private sealed class AlternativeLookup(ProtocolProviderGateway gateway, ITrackIdentityService recordings,
        ProtocolExecutionContext protocol, ProviderExternalResourceId source, IReadOnlyList<string> order,
        EffectiveProviderPolicySnapshot? policy, ProviderAudioQuality quality, AlternativeAnswers answers,
        IReadOnlyList<ProviderExternalResourceId> linked, long started, DateTimeOffset deadline, CancellationToken token)
    {
        private readonly TrackMatchDecisionEngine _matcher = gateway.PlaybackMatcher(policy);

        public async Task<AlternativeAnswer> AskAsync(string provider)
        {
            try { return await LookUpAsync(provider); }
            catch (Exception error) when (error is not OperationCanceledException || !protocol.CancellationToken.IsCancellationRequested)
            {
                gateway.logger?.LogDebug("Playback match is unavailable for {Provider} ({ErrorType})", provider, error.GetType().Name);
                return new(false, token.IsCancellationRequested ? "out-of-time" : $"error:{error.GetType().Name}");
            }
        }

        private async Task<AlternativeAnswer> LookUpAsync(string provider)
        {
            var authorized = (await PlanStreamingAsync([provider], null)).Candidates.FirstOrDefault();
            if (authorized == null) return new(false, "not-routable");
            var context = authorized.Context;
            var evidence = await recordings.GetRecordingAvailabilityAsync(context, ProtocolItemId(source), token);
            if (evidence == null && await answers.NameAsync(NameAsync))
                evidence = await recordings.GetRecordingAvailabilityAsync(context, ProtocolItemId(source), token);
            if (evidence == null || !Guid.TryParse(evidence.SampleId, out var recordingId)) return new(false, "no-recording");
            if (evidence.ProviderIds.ContainsKey(provider))
            {
                // Another play of the song can have found this copy after this play chose its sources, or the song was
                // already known under another id. This play was never offered the copy then, so it counts as found.
                if (linked.Any(track => track.ProviderId == provider)) return new(false, "already-linked");
                // The router reads a song's links through the song's own source, so that source is named as well.
                string[] both = source.ProviderId == "allstarr" ? [provider] : [provider, source.ProviderId];
                return (await PlanStreamingAsync(both, source)).Candidates.Any(candidate => candidate.Provider.Id == provider)
                    ? Found(provider, "its link") : new(false, "already-linked");
            }
            if (policy?.Includes(evidence.ExplicitContentLyrics) == false) return new(false, "filtered");
            var plan = await gateway.router.PlanAsync<IProviderMetadataCapability>(Request(protocol.RequireActor(),
                ProviderCapabilityKind.Metadata, "playback-alternative-match", [provider], null,
                correlationId: protocol.CorrelationId, deadline: deadline, cancellationToken: token));
            if (plan.Candidates.FirstOrDefault() is not { } metadata)
            {
                if (plan.Decision.Candidates.FirstOrDefault(item => item.ReasonCode == "circuit-open") is { } paused)
                    NoteAttempt(protocol, provider, null, paused: true, wait: gateway.outcomes?.GetPauseRemaining(
                        paused.ProviderId, paused.ProviderAccountId, ProviderCapabilityKind.Metadata));
                return new(false, "no-metadata");
            }
            var tracks = new List<ProviderTrackMetadata>();
            // A recording can be known by several codes, and a source has it under any one of them.
            var codes = evidence.Isrcs.Take(MaxAlternativeCodes).ToArray();
            if (codes.Length > 0)
            {
                foreach (var exact in await Task.WhenAll(codes.Select(code =>
                    metadata.Implementation.LookupByIsrcAsync(metadata.Context, new(code)))).WaitAsync(token))
                    if (exact.IsSuccess) tracks.Add(exact.RequireValue());
                if (await AcceptAsync(provider, context, evidence, recordingId, tracks)) return Found(provider, "isrc");
            }
            if (string.IsNullOrWhiteSpace(evidence.Title) || evidence.ArtistNames.Count == 0) return new(false, "no-match");
            var query = $"{evidence.Title} {string.Join(' ', evidence.ArtistNames)}";
            if (query.Length > 500) query = query[..500];
            var search = await metadata.Implementation.SearchTracksAsync(metadata.Context, new(query, new(15))).WaitAsync(token);
            if (search.IsSuccess) tracks.AddRange(search.RequireValue().Items);
            if (await AcceptAsync(provider, context, evidence, recordingId, tracks)) return Found(provider, "search");
            // A source whose search found nothing that is this song does not have it, as far as playback can tell.
            NoteAttempt(protocol, provider, search.IsSuccess ? new(ProviderErrorKind.NotFound) : search.Error);
            return new(false, search.IsSuccess ? "no-match" : search.Error!.Code);
        }

        private Task<ProviderRoutePlan<IProviderStreamingCapability>> PlanStreamingAsync(string[] providers, ProviderExternalResourceId? track) =>
            gateway.router.PlanAsync<IProviderStreamingCapability>(Request(protocol.RequireActor(),
                ProviderCapabilityKind.Streaming, "playback-alternative", providers, track, quality,
                allowManagedDownloads: true, correlationId: protocol.CorrelationId, deadline: deadline, cancellationToken: token));

        private AlternativeAnswer Found(string provider, string method)
        {
            gateway.logger?.LogInformation("Found a {SourceProvider} song at {Provider} by {Method} for playback after {ElapsedMs} ms",
                source.ProviderId, provider, method, (long)gateway.clock.GetElapsedTime(started).TotalMilliseconds);
            return new(true, method);
        }

        private async Task<bool> AcceptAsync(string provider, ProviderExecutionContext context, ProviderRecordingAvailabilityRequest evidence,
            Guid recordingId, List<ProviderTrackMetadata> tracks)
        {
            var wanted = new ExternalTrackMatchSnapshot(evidence.SampleId, source.ProviderId, source.Value,
                evidence.Title, string.Join(", ", evidence.ArtistNames), null, null, evidence.DurationMilliseconds,
                evidence.Isrc, null, evidence.ExplicitContentLyrics switch { 1 => true, 0 or 3 => false, _ => null }, recordingId);
            var scope = new TrackMatchScope(protocol.RequireActor().EffectiveUserId!.Value,
                protocol.BackendInstanceId, context.Account?.AccountId, 1, 1, new HashSet<string>());
            var songs = tracks.Where(track => track.Id.ProviderId == provider).DistinctBy(track => track.Id)
                .Select(Map).Where(song => policy?.Includes(song) != false &&
                    !(wanted.IsExplicit == false && song.ExplicitContentLyrics == 1)).ToArray();
            var candidates = songs.Select(song => TrackMatchPlayableSearch.ToCandidate(song, scope)).ToArray();
            var decisions = evidence.Isrcs.Select(code => wanted with { Isrc = code }).DefaultIfEmpty(wanted)
                .Select(known => _matcher.Decide(scope, known, candidates, providerPriority: order)).ToArray();
            var decision = decisions.FirstOrDefault(item => item.State == TrackMatchReviewState.Accepted && !item.RequiresReview) ?? decisions[0];
            // One release can carry another code at each service, and then no copy has the code looked for. The song
            // itself, on the same album and with the same length, still plays; the matcher keeps its other vetoes.
            var release = wanted with { Album = evidence.Album };
            if (decision.State != TrackMatchReviewState.Accepted &&
                candidates.FirstOrDefault(candidate => TrackMatchSignals.SameReleaseUnderAnotherCode(release, candidate)) is { } copy)
                decision = _matcher.Decide(scope, release with { Isrc = null }, [copy], providerPriority: order);
            if (decision.State != TrackMatchReviewState.Accepted || decision.RequiresReview || decision.SelectedLibraryTrackId == null) return false;
            var selected = songs.First(song => TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId!) == decision.SelectedLibraryTrackId);
            var track = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, selected.ExternalId!);
            var link = await recordings.LinkAsync(context, new(recordingId, track,
                context.Account == null ? ProviderIdentityScope.Catalog : ProviderIdentityScope.Account,
                ProviderIdentityVerification.Verified, "availability", 1), token);
            if (link.Status is not (TrackIdentityLinkStatus.Created or TrackIdentityLinkStatus.AlreadyLinked)) return false;
            await recordings.RememberPlaybackMetadataAsync(context, track, selected, token);
            return true;
        }

        // Allstarr's own id names no service to ask. A song that came with a mix or a playlist may never have been opened
        // anywhere, and then only the services it is linked to can say what it is. The first answer will do.
        private Task<bool> NameAsync() => source.ProviderId != "allstarr" ? gateway.RememberFailedSourceAsync(protocol, source, token)
            : PlaybackStartRace.FirstFoundAsync(linked.Take(MaxNamingSources).Select(track => (Func<Task<bool>>)(() =>
                gateway.RememberFailedSourceAsync(protocol, track, token))).ToArray(), SourceLookupsAtOnce, SourceLookupHeadStart, gateway.clock, token);
    }

    // A song is remembered once its stream opens. One whose source fails never opened, so it is remembered here from its
    // listing, or from the source's own page when that still answers; otherwise there is nothing to search with.
    private async Task<bool> RememberFailedSourceAsync(ProtocolExecutionContext protocol, ProviderExternalResourceId source,
        CancellationToken cancellationToken, bool askSource = true)
    {
        if (identities == null) return false;
        try
        {
            var route = await SourceAsync<IProviderMetadataCapability>(ProviderCapabilityKind.Metadata);
            // Its pages can be paused or failing too, and a service that only lists songs may have none. What its listing
            // showed still names the song: that is read through the source's own account, asking the source nothing.
            var owner = Owner(route) ?? Owner(await SourceAsync<IProviderStreamingCapability>(ProviderCapabilityKind.Streaming, true)) ??
                Owner(await SourceAsync<IProviderMetadataCapability>(ProviderCapabilityKind.Metadata, true)) ??
                Owner(await SourceAsync<IProviderPlaylistCapability>(ProviderCapabilityKind.Playlist, true));
            if (owner is not { } known) return false;
            var (context, track) = known;
            var song = Same(await ReadPlaybackMetadataAsync(context, track)) ??
                Same(await GetStoredSongAsync(protocol, source.ProviderId, source.Value));
            // A listing often lacks the ISRC, which finds the song elsewhere when its title doesn't; the source's own page has it.
            if (song?.Isrc == null && route != null && askSource)
            {
                var reading = route.Implementation.GetTrackAsync(context, new(track));
                try
                {
                    var outcome = await (song == null ? reading.WaitAsync(cancellationToken)
                        : WithinAsync(reading, KnownSongPageWait, cancellationToken));
                    if (outcome.IsSuccess) song = Same(Map(outcome.RequireValue())) ?? song;
                }
                catch (Exception error) when (song != null && !cancellationToken.IsCancellationRequested)
                { logger?.LogDebug("The page of a song a source could not play is unavailable ({ErrorType})", error.GetType().Name); }
            }
            if (string.IsNullOrWhiteSpace(song?.Title) || string.IsNullOrWhiteSpace(song.Artist) && song.Isrc == null) return false;
            if ((await ResolveEffectivePolicyAsync(protocol))?.Includes(song) == false) return false;
            var scope = context.Account != null && !IsPublicMetadataProvider(track.ProviderId)
                ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog;
            var isrc = NormalizeIsrc(song.Isrc);
            try { await identities.RememberSourceAsync(context, track, ProtocolItemId(source), scope, isrc, cancellationToken); }
            catch (Exception error) when (isrc != null && error is RecordingMergeConflictException or ArgumentException)
            {
                await identities.RememberSourceAsync(context, track, ProtocolItemId(source), scope,
                    cancellationToken: cancellationToken);
            }
            await identities.RememberPlaybackMetadataAsync(context, track, song, cancellationToken);
            return true;

            Song? Same(Song? found) => found != null && !found.IsLocal && NormalizeProvider(found.ExternalProvider) == track.ProviderId &&
                found.ExternalId == track.Value ? found : null;

            async Task<ProviderRouteCandidate<TCapability>?> SourceAsync<TCapability>(ProviderCapabilityKind capability, bool accountOnly = false)
                where TCapability : class, IProviderCapability =>
                (await router.PlanAsync<TCapability>(Request(protocol, protocol.RequireActor(), capability, "remember-track",
                    [source.ProviderId], source) with
                { AccountOnly = accountOnly })).Candidates.FirstOrDefault(item => item.Provider.Id == source.ProviderId);

            (ProviderExecutionContext Context, ProviderExternalResourceId Track)? Owner<TCapability>(ProviderRouteCandidate<TCapability>? candidate)
                where TCapability : class, IProviderCapability => candidate == null ? null : (candidate.Context, candidate.TrackId ?? source);
        }
        catch (Exception error) when (error is not OperationCanceledException || !protocol.CancellationToken.IsCancellationRequested)
        {
            logger?.LogInformation("Could not name a {SourceProvider} song for another source ({ErrorType})",
                source.ProviderId, error.GetType().Name);
            return false;
        }
    }
}
