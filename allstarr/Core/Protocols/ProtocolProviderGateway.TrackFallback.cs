using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private async Task<bool> TryMatchPlaybackAlternativeAsync(ProtocolExecutionContext protocol,
        ProviderExternalResourceId source, IReadOnlyList<string> order,
        EffectiveProviderPolicySnapshot? policy, ProviderAudioQuality quality, IReadOnlySet<string>? known = null)
    {
        if (identities == null || protocol.IsReadOnly || protocol.IsPreparation || protocol.IsOriginalDownload) return false;
        var clock = timeProvider ?? TimeProvider.System;
        var deadline = clock.GetUtcNow().Add(SearchSettings.SearchBudget);
        if (protocol.Deadline < deadline) deadline = protocol.Deadline;
        var remaining = deadline - clock.GetUtcNow();
        // What each provider answered, by provider id and outcome only, so a play that could not move on says why.
        var answers = new List<string>();
        if (remaining <= TimeSpan.Zero) return NoneFound("out-of-time");
        using var timeout = new CancellationTokenSource(remaining, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken, timeout.Token);
        var matcher = (playbackMatcher ?? new TrackMatchDecisionEngine()).WithLocalPriorityWindow(
            policy?.LocalPreferenceWindow ?? 0.07, policy?.Preferences.ExplicitFilter == "CleanOnly"
                ? ProviderExplicitContentPolicy.CleanOnly : ProviderExplicitContentPolicy.Allow);
        var rememberTried = false;
        var asked = order.Where(provider => provider != source.ProviderId && IsAutomaticProvider(provider, policy));
        if (known != null)
        {
            // The listener is waiting on sources that are slow or fail: those that deliver are asked first, in their order.
            var proven = outcomes?.ProvenPlaybackProviders();
            asked = asked.Where(provider => !known.Contains(provider)).OrderBy(provider => proven?.Contains(provider) != true);
        }
        foreach (var provider in asked)
        {
            protocol.CancellationToken.ThrowIfCancellationRequested();
            if (bounded.IsCancellationRequested) { answers.Add($"{provider}=out-of-time"); break; }
            try
            {
                var streaming = await router.PlanAsync<IProviderStreamingCapability>(Request(protocol.RequireActor(),
                    ProviderCapabilityKind.Streaming, "playback-alternative", [provider], null, quality,
                    allowManagedDownloads: true, correlationId: protocol.CorrelationId, deadline: deadline, cancellationToken: bounded.Token));
                var authorized = streaming.Candidates.FirstOrDefault();
                if (authorized == null) { answers.Add($"{provider}=not-routable"); continue; }
                var evidence = await identities.GetRecordingAvailabilityAsync(authorized.Context, ProtocolItemId(source), bounded.Token);
                if (evidence == null && !rememberTried)
                {
                    rememberTried = true;
                    if (await RememberFailedSourceAsync(protocol, source, bounded.Token))
                        evidence = await identities.GetRecordingAvailabilityAsync(authorized.Context, ProtocolItemId(source), bounded.Token);
                }
                if (evidence == null || !Guid.TryParse(evidence.SampleId, out var recordingId)) { answers.Add($"{provider}=no-recording"); continue; }
                if (evidence.ProviderIds.ContainsKey(provider)) { answers.Add($"{provider}=already-linked"); continue; }
                if (policy?.Includes(evidence.ExplicitContentLyrics) == false) { answers.Add($"{provider}=filtered"); continue; }
                var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(protocol.RequireActor(),
                    ProviderCapabilityKind.Metadata, "playback-alternative-match", [provider], null,
                    correlationId: protocol.CorrelationId, deadline: deadline, cancellationToken: bounded.Token));
                var metadata = plan.Candidates.FirstOrDefault();
                if (metadata == null)
                {
                    answers.Add($"{provider}=no-metadata");
                    if (plan.Decision.Candidates.FirstOrDefault(item => item.ReasonCode == "circuit-open") is { } paused)
                        NoteAttempt(protocol, provider, null, paused: true, wait: outcomes?.GetPauseRemaining(
                            paused.ProviderId, paused.ProviderAccountId, ProviderCapabilityKind.Metadata));
                    continue;
                }
                var sourceSnapshot = new ExternalTrackMatchSnapshot(evidence.SampleId, source.ProviderId, source.Value,
                    evidence.Title, string.Join(", ", evidence.ArtistNames), null, null, evidence.DurationMilliseconds,
                    evidence.Isrc, null, evidence.ExplicitContentLyrics switch { 1 => true, 0 or 3 => false, _ => null }, recordingId);
                var scope = new TrackMatchScope(protocol.RequireActor().EffectiveUserId!.Value,
                    protocol.BackendInstanceId, authorized.Context.Account?.AccountId, 1, 1, new HashSet<string>());
                var tracks = new List<ProviderTrackMetadata>();
                if (!string.IsNullOrWhiteSpace(evidence.Isrc))
                {
                    var exact = await metadata.Implementation.LookupByIsrcAsync(metadata.Context, new(evidence.Isrc)).WaitAsync(bounded.Token);
                    if (exact.IsSuccess) tracks.Add(exact.RequireValue());
                    if (await AcceptAsync()) return Found("isrc");
                }
                if (string.IsNullOrWhiteSpace(evidence.Title) || evidence.ArtistNames.Count == 0) { answers.Add($"{provider}=no-match"); continue; }
                var query = $"{evidence.Title} {string.Join(' ', evidence.ArtistNames)}";
                if (query.Length > 500) query = query[..500];
                var search = await metadata.Implementation.SearchTracksAsync(metadata.Context, new(query, new(15))).WaitAsync(bounded.Token);
                if (search.IsSuccess) tracks.AddRange(search.RequireValue().Items);
                if (await AcceptAsync()) return Found("search");
                answers.Add($"{provider}={(search.IsSuccess ? "no-match" : search.Error!.Code)}");
                // A source whose search found nothing that is this song does not have it, as far as playback can tell.
                NoteAttempt(protocol, provider, search.IsSuccess ? new(ProviderErrorKind.NotFound) : search.Error);

                bool Found(string method)
                {
                    logger?.LogInformation("Found a {SourceProvider} song at {Provider} by {Method} for playback",
                        source.ProviderId, provider, method);
                    return true;
                }

                async Task<bool> AcceptAsync()
                {
                    var songs = tracks.Where(track => track.Id.ProviderId == provider).DistinctBy(track => track.Id)
                        .Select(Map).Where(song => policy?.Includes(song) != false &&
                            !(sourceSnapshot.IsExplicit == false && song.ExplicitContentLyrics == 1)).ToArray();
                    var candidates = songs.Select(song => TrackMatchPlayableSearch.ToCandidate(song, scope)).ToArray();
                    var decision = matcher.Decide(scope, sourceSnapshot, candidates, providerPriority: order);
                    // One release can carry another code at each service, and then no copy has the code looked for. The song
                    // itself, on the same album and with the same length, still plays; the matcher keeps its other vetoes.
                    var release = sourceSnapshot with { Album = evidence.Album };
                    if (decision.State != TrackMatchReviewState.Accepted &&
                        candidates.FirstOrDefault(candidate => TrackMatchSignals.SameReleaseUnderAnotherCode(release, candidate)) is { } copy)
                        decision = matcher.Decide(scope, release with { Isrc = null }, [copy], providerPriority: order);
                    if (decision.State != TrackMatchReviewState.Accepted || decision.RequiresReview || decision.SelectedLibraryTrackId == null) return false;
                    var selected = songs.First(song => TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId!) == decision.SelectedLibraryTrackId);
                    var track = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, selected.ExternalId!);
                    var linked = await identities.LinkAsync(authorized.Context, new(recordingId, track,
                        authorized.Context.Account == null ? ProviderIdentityScope.Catalog : ProviderIdentityScope.Account,
                        ProviderIdentityVerification.Verified, "availability", 1), bounded.Token);
                    if (linked.Status is not (TrackIdentityLinkStatus.Created or TrackIdentityLinkStatus.AlreadyLinked)) return false;
                    await identities.RememberPlaybackMetadataAsync(authorized.Context, track, selected, bounded.Token);
                    return true;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException || !protocol.CancellationToken.IsCancellationRequested)
            {
                answers.Add(bounded.IsCancellationRequested ? $"{provider}=out-of-time" : $"{provider}=error:{error.GetType().Name}");
                logger?.LogDebug("Playback match is unavailable for {Provider} ({ErrorType})", provider, error.GetType().Name);
            }
        }
        protocol.CancellationToken.ThrowIfCancellationRequested();
        return NoneFound(answers.Count == 0 ? "no-other-source" : string.Join(", ", answers));

        bool NoneFound(string why)
        {
            logger?.LogInformation("No other source found for a {SourceProvider} song ({Outcomes})", source.ProviderId, why);
            return false;
        }
    }

    // A song is remembered, with the metadata it plays by, once its stream opens. One only ever listed at the source
    // that now fails never opened, so nothing names it yet and the search for another source has nothing to search
    // with. It is remembered here from what is known about it: what its listing showed, or the source's own page when
    // that still answers.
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
