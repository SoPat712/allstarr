using System.Runtime.ExceptionServices;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Music;

namespace allstarr.Core.Protocols;

/// <summary>
/// A source set to Manual only plays what someone picks from it and is never used by itself. When it can't play the song
/// that was picked, the same recording at one of the automatic sources plays in its place. Nothing is linked for that: the
/// pick keeps an identity of its own, and its next play asks its own source first.
/// </summary>
public sealed partial class ProtocolProviderGateway
{
    public async Task<ProtocolProviderStream?> OpenStreamAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderAudioQuality quality,
        string? rangeHeader,
        bool headOnly = false)
    {
        if (await OpenChosenCopyAsync(protocol, providerId, externalId, quality, rangeHeader, headOnly) is { } chosen) return chosen;
        ExceptionDispatchInfo? refusal = null;
        try
        {
            if (await OpenSourceAsync(protocol, providerId, externalId, quality, rangeHeader, headOnly) is { } opened) return opened;
        }
        catch (Exception error) when (CouldNotPlay(error)) { refusal = ExceptionDispatchInfo.Capture(error); }
        if (await FindStandInAsync(protocol, providerId, externalId) is { } standIn)
        {
            logger?.LogInformation("A song picked at {SourceProvider}, which could not play it, plays from {Provider}", providerId, standIn.ProviderId);
            try
            {
                if (await OpenSourceAsync(protocol with { RequestedItemId = PickedItemId(protocol, providerId, externalId) },
                    standIn.ProviderId, standIn.Value, quality, rangeHeader, headOnly, standsIn: true) is { } playing) return playing;
            }
            // The answer is about the song that was picked, so its own source says why it doesn't play.
            catch (Exception error) when (refusal != null && CouldNotPlay(error)) { }
        }
        refusal?.Throw();
        return null;
    }

    // The copy the listener chose for this song under "Wrong song?" plays in its place, from the service it was chosen at,
    // also when another service of the same recording is quicker or already stored. When it can't, and it is another song
    // than the one asked for, another service of the chosen one plays, since the song asked for is the wrong one. Only then
    // the song's own source plays. The first has a source's share of the time to start and the second at most half of what
    // is left, so sources that hang leave the song's own one a part of the request.
    private async Task<ProtocolProviderStream?> OpenChosenCopyAsync(ProtocolExecutionContext protocol, string providerId, string externalId,
        ProviderAudioQuality quality, string? rangeHeader, bool headOnly)
    {
        if (identities is not IChosenCopies choices || protocol.Actor?.EffectiveUserId == null) return null;
        var asked = new ProviderExternalResourceId(NormalizeProvider(providerId), ProviderResourceKind.Track, externalId);
        return await WhenItPlaysAsync(async () =>
        {
            var policy = await ResolveEffectivePolicyAsync(protocol);
            // A song of a source that is off for this listener stays refused.
            if (asked.ProviderId != "allstarr" && policy?.IsEnabled(asked.ProviderId) == false) return null;
            if (await choices.FindChosenCopyAsync(protocol.Actor, asked, protocol.CancellationToken) is not { } copy ||
                !registry.TryGet(NormalizeProvider(copy.ProviderId), out _) || policy?.IsEnabled(copy.ProviderId) == false) return null;
            return await WhenItPlaysAsync(() => OpenAsync(copy, itsServiceOnly: true)) ??
                (await IsSameRecordingAsync(copy) ? null : await OpenAsync(copy, itsServiceOnly: false));
        });

        async Task<ProtocolProviderStream?> OpenAsync(ProviderExternalResourceId copy, bool itsServiceOnly)
        {
            // The stream goes on reading under this token, so it is neither ended nor disposed once the copy plays.
            var clock = timeProvider ?? TimeProvider.System;
            var share = GetSourceStartTimeout();
            if (!itsServiceOnly && (protocol.Deadline - clock.GetUtcNow()) / 2 is var half && half < share) share = half;
            if (share <= TimeSpan.Zero) return null;
            var start = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken);
            using var limit = new CancellationTokenSource(share, clock);
            using var overdue = limit.Token.Register(start.Cancel);
            ProtocolProviderStream? opened;
            try
            {
                opened = await OpenSourceAsync(protocol.Within(start.Token) with { RequestedItemId = PickedItemId(protocol, providerId, externalId) },
                    copy.ProviderId, copy.Value, quality, rangeHeader, headOnly, standsIn: true, chosen: itsServiceOnly);
            }
            catch (OperationCanceledException) when (!protocol.CancellationToken.IsCancellationRequested)
            {
                TooSlow();
                throw;
            }
            overdue.Dispose();
            // The time ran out in the moment it opened: this stream would break off at once.
            if (opened == null || !start.IsCancellationRequested) return opened;
            opened.Response.Dispose();
            protocol.CancellationToken.ThrowIfCancellationRequested();
            TooSlow();
            return null;

            // The listener asked for this source by name, so the play says why another one is heard.
            void TooSlow()
            {
                if (itsServiceOnly) NoteAttempt(protocol, NormalizeProvider(copy.ProviderId), new(ProviderErrorKind.TransientFailure), timedOut: true, elapsed: share);
            }
        }

        async Task<bool> IsSameRecordingAsync(ProviderExternalResourceId copy) =>
            await identities.ResolveRecordingAsync(protocol.Actor, ProtocolItemId(copy), protocol.CancellationToken) is { } chosen &&
            await identities.ResolveRecordingAsync(protocol.Actor, ProtocolItemId(asked), protocol.CancellationToken) is { } own &&
            chosen.Id == own.Id;

        async Task<ProtocolProviderStream?> WhenItPlaysAsync(Func<Task<ProtocolProviderStream?>> open)
        {
            try { return await open(); }
            catch (Exception error) when (CouldNotPlay(error) || error is UnauthorizedAccessException ||
                error is OperationCanceledException && !protocol.CancellationToken.IsCancellationRequested)
            {
                logger?.LogInformation("The copy chosen for a {Provider} song could not play ({ErrorType})", providerId, error.GetType().Name);
                return null;
            }
        }
    }

    private static bool CouldNotPlay(Exception error) => error is ProtocolProviderUnavailableException or FileNotFoundException or
        NotSupportedException or HttpRequestException { StatusCode: not System.Net.HttpStatusCode.RequestedRangeNotSatisfiable };

    private static string PickedItemId(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        protocol.RequestedItemId ?? ProtocolItemId(new(NormalizeProvider(providerId), ProviderResourceKind.Track, externalId));

    private async Task<ProviderExternalResourceId?> FindStandInAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        providerId = NormalizeProvider(providerId);
        if (protocol.Actor?.EffectiveUserId is not { } listener || protocol.IsReadOnly || protocol.IsPreparation || protocol.IsOriginalDownload ||
            providerId == "allstarr") return null;
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if (IsAutomaticProvider(providerId, policy)) return null;
        // The rest of a song comes from the source that played its start.
        if (playbackActivity?.StreamFor(listener, protocol.Client.DeviceId ?? protocol.Client.ClientId,
                PickedItemId(protocol, providerId, externalId)) is { } playing &&
            playing.ProviderId != providerId && IsAutomaticProvider(playing.ProviderId, policy))
            return new(playing.ProviderId, ProviderResourceKind.Track, playing.ExternalId);
        ProviderExternalResourceId? found = null;
        try
        {
            var song = await GetStoredSongAsync(protocol, providerId, externalId) ?? await GetSongAsync(protocol, providerId, externalId);
            // Without its length a song can't be told from another version of it.
            if (string.IsNullOrWhiteSpace(song?.Title) || string.IsNullOrWhiteSpace(song.Artist) || song.Duration is not > 0) return null;
            var order = StoredStreamingOrder(policy);
            var proven = outcomes?.ProvenPlaybackProviders();
            var matcher = PlaybackMatcher(policy);
            var scope = new TrackMatchScope(listener, protocol.BackendInstanceId, null, 1, 1, new HashSet<string>());
            var picked = new ExternalTrackMatchSnapshot($"{providerId}:{externalId}", providerId, externalId, song.Title, song.Artist, song.Album,
                song.AlbumArtist, (long)(song.PreciseDuration?.TotalMilliseconds ?? song.Duration.Value * 1000d), song.Isrc, null,
                song.ExplicitContentLyrics switch { 1 => true, 0 or 3 => false, _ => null });
            var query = $"{song.Title} {song.Artist}";
            if (query.Length > 500) query = query[..500];
            await PlaybackStartRace.FirstFoundAsync(order.Where(provider => IsAutomaticProvider(provider, policy))
                    .OrderBy(provider => proven?.Contains(provider) != true)
                    .Select(provider => (Func<Task<bool>>)(() => HasItAsync(provider))).ToArray(),
                SourceLookupsAtOnce, SourceLookupHeadStart, timeProvider ?? TimeProvider.System, protocol.CancellationToken);

            async Task<bool> HasItAsync(string provider)
            {
                var answer = await SearchAutomaticProviderSongsAsync(protocol, provider, query, 15);
                if (!answer.IsSuccess) return false;
                var songs = answer.RequireValue().Where(item => !string.IsNullOrWhiteSpace(item.ExternalId) &&
                    !(picked.IsExplicit == false && item.ExplicitContentLyrics == 1)).ToArray();
                var decision = matcher.Decide(scope, picked, songs.Select(item => TrackMatchPlayableSearch.ToCandidate(item, scope)).ToArray(),
                    providerPriority: order);
                if (decision.State != TrackMatchReviewState.Accepted || decision.RequiresReview || decision.SelectedLibraryTrackId == null) return false;
                var same = songs.First(item => TrackMatchPlayableSearch.CandidateId(item.ExternalProvider!, item.ExternalId!) == decision.SelectedLibraryTrackId);
                Interlocked.CompareExchange(ref found, new(provider, ProviderResourceKind.Track, same.ExternalId!), null);
                return true;
            }
        }
        catch (Exception error) when (!protocol.CancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        { logger?.LogDebug("No source could stand in for a song picked at {SourceProvider} ({ErrorType})", providerId, error.GetType().Name); }
        return found;
    }
}
