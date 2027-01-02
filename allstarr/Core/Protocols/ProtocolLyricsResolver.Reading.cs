using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Providers.Lyrics;
using allstarr.Providers.Spotify;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Services.Local;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolLyricsResolver
{
    /// <summary>One look for a song's lyrics: what is asked for, and the sources it may use in their order.</summary>
    private sealed class LyricsRequest
    {
        // A lookup that goes on after the answer puts its own context here, with a time limit of its own.
        public required ProtocolExecutionContext Protocol { get; set; }
        public required Song Song { get; init; }
        public required string ResourceKey { get; init; }
        public string? SourceProvider { get; init; }
        public string? SourceExternalId { get; init; }
        public string? SpotifyTrackId { get; init; }
        public required ProtocolLyricsSources Sources { get; init; }
        /// <summary>The version somebody chose for the song.</summary>
        public string? PreferredSourceId { get; init; }
        public Guid? RecordingId { get; init; }
        public long? RecordingDurationMs { get; init; }
        /// <summary>Asks for the lyrics to show rather than for every version there is.</summary>
        public bool BestOnly { get; init; }
        public DateTimeOffset ResponseDeadline { get; init; }
        public DateTimeOffset? FirstLyricsDeadline { get; init; }

        public LyricsPickShares Picks { get; set; } = LyricsPickShares.None;
        public Dictionary<string, Func<CancellationToken, Task<LyricsInfo?>>> Local { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<string> Order { get; set; } = [];
        public IReadOnlyList<string> EnabledOrder { get; set; } = [];
        public IReadOnlyList<string> AutomaticOrder { get; set; } = [];
        public string? MissKey { get; set; }
        public LyricsExecutionSnapshot Snapshot { get; } = new();
        public IReadOnlyList<CrossProviderLinkCandidate> Links { get; set; } = [];

        public string? PreferredProvider => PreferredSourceId == null ? null : LyricsVersions.ProviderId(PreferredSourceId);
        public IReadOnlyList<string> Artists => Song.Artists.Count > 0 ? Song.Artists : [Song.Artist];
        public bool IsAutomatic(string providerId) => AutomaticOrder.Contains(providerId, StringComparer.Ordinal);
    }

    private async IAsyncEnumerable<ProtocolLyricsCandidate> ReadCandidatesAsync(LyricsRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ResourceKey);
        request.Protocol.CancellationToken.ThrowIfCancellationRequested();
        request.Picks = await PicksAsync(request.Protocol.CancellationToken);
        AddLocalSources(request);
        if (!await OrderSourcesAsync(request)) yield break;
        if (request.Sources is { OnlySourceId: null, ForPermanentSidecar: false } && request.Protocol.Actor != null &&
            providers is IProtocolLyricsExecutionGateway gateway)
        {
            foreach (var candidate in await ReadTogetherAsync(request, gateway)) yield return candidate;
        }
        else if (request.BestOnly)
        {
            if (await ReadBestAsync(request) is { } best) yield return best;
        }
        else
        {
            await foreach (var candidate in ReadEveryVersionAsync(request)) yield return candidate;
        }
    }

    private void AddLocalSources(LyricsRequest request)
    {
        var (sources, householdOnly) = (request.Sources, request.Sources.HouseholdOnly);
        if (!householdOnly && sources.Backend != null) request.Local.Add("backend", sources.Backend);
        if (!householdOnly && sources.Kept != null) request.Local.Add("kept", sources.Kept);
        else if (keptLyrics != null)
            request.Local.Add("kept", async token =>
            {
                var tracks = await KeptIdentitiesAsync(request, token);
                return tracks.Count == 0 ? null : householdOnly
                    ? await keptLyrics.ReadHouseholdAsync(request.Protocol, request.Song, tracks)
                    : await keptLyrics.ReadAsync(request.Protocol, request.Song, tracks);
            });
    }

    // The ids a kept copy of the song may be filed under.
    private async Task<List<KeptLyricsIdentity>> KeptIdentitiesAsync(LyricsRequest request, CancellationToken token)
    {
        var song = request.Song;
        if (song.IsLocal)
        {
            var native = libraryIndex == null || string.IsNullOrWhiteSpace(song.Id) ? null
                : await libraryIndex.FindByBackendItemAsync(request.Protocol, song.Id, token);
            return native == null ? [] : native.ProviderTrackIds.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new KeptLyricsIdentity(pair.Key, pair.Value)).ToList();
        }
        var provider = request.SourceProvider ?? song.ExternalProvider;
        var externalId = request.SourceExternalId ?? song.ExternalId;
        if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(externalId)) return [new(provider, externalId)];
        var parsed = LocalLibraryService.ParseExternalResource(song.Id);
        return parsed.isExternal && parsed.type == "song" && parsed.provider != "allstarr" ? [new(parsed.provider!, parsed.externalId!)] : [];
    }

    // Which sources may be asked, and in which order. False when this listener may not see the song's lyrics at all.
    private async Task<bool> OrderSourcesAsync(LyricsRequest request)
    {
        var (protocol, sources, preferred) = (request.Protocol, request.Sources, request.PreferredProvider);
        var configured = providers.GetProviderOrder(ProviderCapabilityKind.Lyrics);
        IReadOnlyList<string> order = new[] { "backend", "kept" }
            .Where(id => request.Local.ContainsKey(id) && !configured.Contains(id, StringComparer.Ordinal))
            .Concat(configured).Distinct(StringComparer.Ordinal).ToArray();
        var (enabled, automatic) = (order, order);
        var cleanOnly = protocol.Policy?.Preferences.ExplicitFilter == "CleanOnly";
        if (effectivePolicies != null)
        {
            var policy = sources.HouseholdOnly || protocol.Actor?.EffectiveUserId is not { } listener
                ? await effectivePolicies.ResolveAsync(protocol.CancellationToken)
                : await effectivePolicies.ResolveForUserAsync(listener, protocol.CancellationToken);
            cleanOnly |= policy.Preferences.ExplicitFilter == "CleanOnly";
            enabled = policy.ApplyProviderAvailability(ProviderCapabilityKind.Lyrics, order);
            automatic = policy.ApplyAutomaticProviderAvailability(ProviderCapabilityKind.Lyrics, order);
            order = request.BestOnly && sources.OnlySourceId == null ? automatic : enabled;
            if (request.BestOnly && preferred != null && enabled.Contains(preferred, StringComparer.Ordinal)) order = First(preferred, order);
        }
        if (cleanOnly)
        {
            if (!CleanRecordingPolicy.IsVerifiedClean(request.Song)) return false;
            order = enabled = order.Where(id => id is "backend" or "kept").ToArray();
        }
        // The same song for the same listener and sources whichever way it is asked for, so a look the listener asks
        // for clears what an automatic read remembered.
        request.MissKey = protocol.Actor == null ? null : "lyrics:miss:v1:" + HashOf(new
        {
            Owner = protocol.Actor.EffectiveUserId,
            resourceKey = request.ResourceKey,
            householdOnly = sources.HouseholdOnly,
            cleanOnly,
            automaticOrder = automatic,
            preferredSourceId = request.PreferredSourceId
        });
        if (request.BestOnly && preferred != null && order.Contains(preferred, StringComparer.Ordinal)) order = First(preferred, order);
        if (sources.OnlySourceId is { } only)
            order = order.Where(id => string.Equals(id, LyricsVersions.ProviderId(only), StringComparison.Ordinal)).ToArray();
        if (sources.ForPermanentSidecar)
        {
            order = order.Where(id => id != "spicylyrics").ToArray();
            enabled = enabled.Where(id => id != "spicylyrics").ToArray();
        }
        (request.Order, request.EnabledOrder, request.AutomaticOrder) = (order, enabled, automatic);
        return true;

        static string[] First(string id, IReadOnlyList<string> ids) => ids.Prepend(id).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string HashOf<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));

    // Asks every source at once. Requests for the same song share one lookup, which goes on after the first answer.
    private async Task<IReadOnlyList<ProtocolLyricsCandidate>> ReadTogetherAsync(LyricsRequest request, IProtocolLyricsExecutionGateway gateway)
    {
        var (protocol, song, sources) = (request.Protocol, request.Song, request.Sources);
        // A song every source recently had nothing for is read from what is stored only; a look the listener asks
        // for, a refresh or a chosen source always asks the sources again.
        var asksSources = request.BestOnly && !sources.CacheOnly && !protocol.RefreshLyrics;
        var remembered = asksSources && request.MissKey != null &&
            applicationCache?.IsEnabled == true && await applicationCache.ExistsAsync(request.MissKey);
        var key = HashOf(new
        {
            Remembered = remembered,
            protocol.BackendInstanceId,
            protocol.VerifiedBackendPrincipalId,
            Owner = protocol.Actor!.EffectiveUserId,
            request.ResourceKey,
            song.Title,
            song.Artists,
            song.Artist,
            song.Album,
            song.Duration,
            song.PreciseDuration,
            request.RecordingDurationMs,
            song.Isrc,
            request.SourceProvider,
            request.SourceExternalId,
            request.SpotifyTrackId,
            request.Order,
            request.PreferredSourceId,
            sources.HouseholdOnly,
            protocol.IsReadOnly,
            protocol.IsPreparation,
            protocol.RequestedItemId,
            Permanent = sources.ForPermanentSidecar,
            sources.CacheOnly,
            Local = request.Local.Keys.ToArray()
        });
        var lookup = EnterAutomatic(key, protocol, song, sources.HouseholdOnly, request.PreferredSourceId, request.RecordingDurationMs,
            (owned, deadline) =>
            {
                request.Protocol = owned;
                return request.Order.Where(id => request.Local.ContainsKey(id) || id is not ("backend" or "kept") && !remembered)
                    .Select(id => request.Local.TryGetValue(id, out var local)
                        ? new AutomaticSource(id, null, local, request.IsAutomatic(id))
                        : new AutomaticSource(id, (self, token) => PrepareReadAsync(request, gateway, self, deadline, token), null, request.IsAutomatic(id)))
                    .ToArray();
            }, sources.CacheOnly, request.MissKey, asksSources && !remembered, request.Picks);
        if (lookup == null) return [];
        var candidates = await WaitAutomaticAsync(lookup, !request.BestOnly, protocol.CancellationToken, request.ResponseDeadline,
            sources.UntilChosen, request.FirstLyricsDeadline);
        return candidates.Select(candidate => candidate with
        { AutomaticEligible = request.IsAutomatic(LyricsVersions.ProviderId(candidate.SourceId)) }).ToArray();
    }

    private async Task<PreparedLyricsRead?> PrepareReadAsync(LyricsRequest request, IProtocolLyricsExecutionGateway gateway,
        AutomaticSource source, DateTimeOffset deadline, CancellationToken token)
    {
        var known = await PrepareSpecAsync(request, source.Id, deadline, false, token);
        if (known != null && await gateway.PrepareAsync(known, token) is { } read) return read;
        if (request.Sources.CacheOnly) return null;
        var spec = await PrepareSpecAsync(request, source.Id, deadline, true, token);
        // Nothing to look the song up by is this source's answer; a route that is not open is not.
        if (spec == null) { source.Answered = known == null; return null; }
        return await gateway.PrepareAsync(spec, token);
    }

    // Asks one source after another for as long as the next one may still have something better.
    private async Task<ProtocolLyricsCandidate?> ReadBestAsync(LyricsRequest request)
    {
        var (song, durationMs, picks, order) = (request.Song, request.RecordingDurationMs, request.Picks, request.Order);
        var localResults = new Dictionary<string, LyricsInfo?>(StringComparer.Ordinal);
        ProtocolLyricsCandidate? best = null;
        var bestRank = int.MaxValue;
        if (request.Sources.OnlySourceId == null)
        {
            if (request.PreferredProvider is { } preferred && request.EnabledOrder.Contains(preferred, StringComparer.Ordinal))
            {
                if (await ReadOneAsync(request, preferred) is { } pinned)
                {
                    var versions = LyricsVersions.Candidates(preferred, pinned);
                    var selected = versions.FirstOrDefault(version => version.Source == request.PreferredSourceId) ??
                        (RichLyricsMapper.Map(pinned) == null ? versions.FirstOrDefault() : pinned);
                    if (selected != null) return new(selected.Source ?? preferred, selected);
                }
                order = order.Where(id => id != preferred).ToArray();
            }
            for (var rank = 0; rank < order.Count; rank++)
            {
                var id = order[rank];
                if (!request.Local.ContainsKey(id)) continue;
                var answer = localResults[id] = await ReadOneAsync(request, id);
                var candidate = BestVersion(id, answer, song, durationMs, picks);
                if (LyricsQuality.Better(candidate?.Assessment, best?.Assessment)) (best, bestRank) = (candidate, rank);
            }
        }
        for (var rank = 0; rank < order.Count; rank++)
        {
            var id = order[rank];
            request.Protocol.CancellationToken.ThrowIfCancellationRequested();
            if (!LyricsQuality.CanImprove(id, rank, best?.Assessment?.Ranked ?? -1, bestRank, song, durationMs, picks.Bonus(id))) continue;
            var lyrics = localResults.TryGetValue(id, out var local) ? local : await ReadOneAsync(request, id);
            var candidate = BestVersion(id, lyrics, song, durationMs, picks);
            var against = candidate?.Assessment?.CompareTo(best?.Assessment) ?? -1;
            if (against > 0 || against == 0 && rank < bestRank) (best, bestRank) = (candidate, rank);
        }
        if (best?.Lyrics != null) best.Lyrics.Source = best.SourceId;
        return best;
    }

    private async IAsyncEnumerable<ProtocolLyricsCandidate> ReadEveryVersionAsync(LyricsRequest request)
    {
        // A reader that goes away stops the sources not asked yet. Lyrics for a file are always read to the end, so there every
        // source is asked at once.
        var reads = request.Order.Select(providerId => (providerId, Answer: ReadOneAsync(request, providerId)));
        if (request.Sources.ForPermanentSidecar) reads = reads.ToArray();
        foreach (var (providerId, answer) in reads)
        {
            var lyrics = await answer;
            request.Protocol.CancellationToken.ThrowIfCancellationRequested();
            if (lyrics == null)
            {
                yield return new(providerId, null) { AutomaticEligible = request.IsAutomatic(providerId) };
                continue;
            }
            foreach (var version in LyricsVersions.Candidates(providerId, lyrics))
            {
                var id = lyrics.Versions == null ? providerId : LyricsVersions.SourceId(providerId, version.Metadata);
                if (request.Sources.OnlySourceId is { } selected && selected != providerId && selected != id) continue;
                yield return new(id, version)
                {
                    AutomaticEligible = request.IsAutomatic(providerId),
                    IsDefaultVersion = RichLyricsMapper.Map(lyrics) != null &&
                        (lyrics.Versions == null || id == LyricsVersions.SourceId(providerId, lyrics.Metadata))
                };
            }
        }
    }

    private Task<Guid?> RecordingIdAsync(LyricsRequest request, CancellationToken token) =>
        request.Snapshot.GetOrCreateAsync("recording", async shared =>
        {
            var id = request.RecordingId ?? (await RecordingOfAsync(request.Protocol, request.Song, request.SourceProvider,
                request.SourceExternalId, shared)).Id;
            return id == Guid.Empty ? null : id;
        }, token);

    // The recording the song is: a library song's own, or the one its id or its source's id names.
    private async Task<(Guid? Id, CanonicalRecordingIdentity? Recording)> RecordingOfAsync(ProtocolExecutionContext protocol, Song song,
        string? sourceProvider, string? sourceExternalId, CancellationToken token)
    {
        if (song.IsLocal)
            return (libraryIndex == null || string.IsNullOrWhiteSpace(song.Id) ? null
                : (await libraryIndex.FindByBackendItemAsync(protocol, song.Id, token))?.CanonicalRecordingId, null);
        if (song.CanonicalRecordingId != null || identities == null || protocol.Actor == null) return (song.CanonicalRecordingId, null);
        var publicId = !string.IsNullOrWhiteSpace(song.Id) ? song.Id :
            !string.IsNullOrWhiteSpace(sourceProvider) && !string.IsNullOrWhiteSpace(sourceExternalId)
                ? $"ext-{sourceProvider}-song-{sourceExternalId}" : null;
        if (publicId == null) return (null, null);
        var recording = await identities.ResolveRecordingAsync(protocol.Actor, publicId, token);
        return (recording?.Id, recording);
    }

    // The id to ask a source by, if any. Without discovery only what is known about the song already is used.
    private async Task<string?> LookupIdAsync(LyricsRequest request, string providerId, bool allowDiscovery, CancellationToken token)
    {
        var known = ResolveExternalId(providerId, request.ResourceKey, request.SourceProvider, request.SourceExternalId,
            request.SpotifyTrackId ?? request.Song.SpotifyId);
        if (known != null || !allowDiscovery || request.Protocol.Actor is not { } actor) return known;
        if (providerId == "spicylyrics") return await DiscoverSpotifyIdAsync(request, actor, token);
        if (crossLinks == null || string.IsNullOrWhiteSpace(request.SourceProvider) || string.IsNullOrWhiteSpace(request.SourceExternalId)) return null;
        var song = request.Song;
        request.Links = await request.Snapshot.GetOrCreateAsync("links", shared => crossLinks.ResolveAsync(
            new(request.ResourceKey, request.SourceProvider, request.SourceExternalId, song.Title, string.Join(", ", request.Artists), song.Album,
                null, (long?)song.Duration * 1000, song.Isrc, null, null),
            [], actor, request.Protocol.CorrelationId, shared), token);
        return request.Links.FirstOrDefault(item => item.Verified &&
            OdesliService.NormalizeProviderId(item.ProviderId) == OdesliService.NormalizeProviderId(providerId))?.ExternalId;
    }

    // The song's Spotify id, from its recording's links or from a verified link found for another source. Two different
    // ones leave the song without any.
    private async Task<string?> DiscoverSpotifyIdAsync(LyricsRequest request, ProviderActorContext actor, CancellationToken token)
    {
        if (await RecordingIdAsync(request, token) is { } recording && identities != null)
        {
            var stored = await identities.GetStoredSongsAsync(actor, recording.ToString("D"), token);
            token.ThrowIfCancellationRequested();
            var ids = SpotifyIds(stored.Where(item => item.ExternalProvider == "spotify").Select(item => item.ExternalId));
            if (ids.Length > 0) return ids.Length == 1 ? ids[0] : null;
        }
        var linked = SpotifyIds(request.Links.Where(item => item.Verified && OdesliService.NormalizeProviderId(item.ProviderId) == "spotify")
            .Select(item => item.ExternalId));
        return linked.Length == 1 ? linked[0] : null;

        static string[] SpotifyIds(IEnumerable<string?> values) => values
            .Select(value => SpotifyTrackReference.TryNormalize(value, out var id) ? id : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
    }

    private async Task<LyricsReadSpec?> PrepareSpecAsync(LyricsRequest request, string providerId, DateTimeOffset deadline, bool allowDiscovery,
        CancellationToken token)
    {
        var (protocol, song, householdOnly) = (request.Protocol, request.Song, request.Sources.HouseholdOnly);
        var externalId = await LookupIdAsync(request, providerId, allowDiscovery, token);
        if (providerId == "spicylyrics" && externalId == null) return null;
        var byRecording = externalId == null;
        var recording = byRecording ? await RecordingIdAsync(request, token) : request.RecordingId;
        if (byRecording && !recording.HasValue) return null;
        externalId ??= recording!.Value.ToString("D");
        var target = new ProviderExternalResourceId(providerId, ProviderResourceKind.Track, externalId);
        var source = byRecording ? new ProviderExternalResourceId("allstarr", ProviderResourceKind.Track, externalId) : target;
        var canonical = recording ?? new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{providerId}\n{externalId}")).AsSpan(0, 16));
        return new(protocol.Actor!, providerId, source, new(canonical, target, preferredFormat: ProviderLyricsFormat.LineTimed,
                trackTitle: string.IsNullOrWhiteSpace(song.Title) ? null : song.Title.Trim(),
                artistNames: request.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist)).Select(artist => artist.Trim()).ToArray(),
                albumTitle: string.IsNullOrWhiteSpace(song.Album) ? null : song.Album.Trim(), durationSeconds: song.Duration, isrc: song.Isrc)
        { Refresh = protocol.RefreshLyrics },
            householdOnly ? [ProviderAccountScope.Shared] : [ProviderAccountScope.Personal, ProviderAccountScope.Shared],
            protocol.CorrelationId, deadline, householdOnly)
        {
            ManualSelection = !protocol.RefreshLyrics &&
                (request.Sources.OnlySourceId != null || !request.BestOnly || providerId == request.PreferredProvider),
            Snapshot = request.Snapshot
        };
    }

    private async Task<LyricsInfo?> ReadOneAsync(LyricsRequest request, string providerId)
    {
        var protocol = request.Protocol;
        if (providers is not IProtocolLyricsExecutionGateway) return await TryReadAsync(request, providerId, protocol);
        var now = LyricsClock.GetUtcNow();
        // Nobody waits to read along with lyrics for a file, so a slow source gets longer, but one that hangs is left out.
        var deadline = now.Add(request.Sources.ForPermanentSidecar ? LookupOptions.RunOnTimeout : LookupOptions.SourceTimeout);
        if (protocol.Deadline < deadline) deadline = protocol.Deadline;
        if (deadline <= now) return null;
        using var timer = new CancellationTokenSource(deadline - now, LyricsClock);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken, timer.Token);
        try
        {
            return await TryReadAsync(request, providerId, WithLyricsToken(protocol, attempt.Token, deadline)).WaitAsync(attempt.Token);
        }
        catch (OperationCanceledException) when (!protocol.CancellationToken.IsCancellationRequested) { return null; }
    }

    private async Task<LyricsInfo?> TryReadAsync(LyricsRequest request, string providerId, ProtocolExecutionContext protocol)
    {
        if (request.Sources.ForPermanentSidecar && providerId == "spicylyrics") return null;
        try
        {
            var lyrics = request.Local.TryGetValue(providerId, out var local) ? await ReadLocalAsync(request, providerId, local, protocol)
                : request.Sources.CacheOnly || providerId is "backend" or "kept" ? null : await ReadRemoteAsync(request, providerId, protocol);
            protocol.CancellationToken.ThrowIfCancellationRequested();
            if (lyrics == null || string.IsNullOrWhiteSpace(lyrics.SyncedLyrics) && string.IsNullOrWhiteSpace(lyrics.PlainLyrics) && lyrics.Versions?.Count is not > 0)
                return null;
            if (!request.BestOnly && request.MissKey != null) await ForgetMissAsync(request.MissKey);
            return lyrics;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A source that is off, paused or has no account for this lookup is passed over, on every song until that
            // changes; only one that was asked and failed is worth a warning.
            var passedOver = exception is UnauthorizedAccessException or ProtocolProviderUnavailableException;
            logger.Log(passedOver ? LogLevel.Debug : LogLevel.Warning,
                "Lyrics source {Provider} gave no answer ({Reason}); trying the next one", providerId, FailureReason(exception));
            return null;
        }
    }

    private async Task<LyricsInfo?> ReadLocalAsync(LyricsRequest request, string providerId,
        Func<CancellationToken, Task<LyricsInfo?>> read, ProtocolExecutionContext protocol)
    {
        var lyrics = await read(protocol.CancellationToken);
        if (lyrics != null) lyrics.Source = providerId;
        if (request.Sources is { ReadOnly: false, HouseholdOnly: false }) await IndexAsync(protocol, request.Song, lyrics, request.RecordingId);
        return lyrics;
    }

    private async Task<LyricsInfo?> ReadRemoteAsync(LyricsRequest request, string providerId, ProtocolExecutionContext protocol)
    {
        var (song, token) = (request.Song, protocol.CancellationToken);
        var indexes = request.Sources is { ReadOnly: false, HouseholdOnly: false };
        ProviderLyricsResult? result;
        if (providers is IProtocolLyricsExecutionGateway gateway && protocol.Actor != null && !request.Sources.ForPermanentSidecar)
            result = await ReadPreparedAsync(request, gateway, providerId, protocol);
        else
        {
            var externalId = await LookupIdAsync(request, providerId, true, token);
            var recording = externalId == null && providerId != "spicylyrics" ? await RecordingIdAsync(request, token) : null;
            // Without anything to ask the source by, nothing is learned about what it has.
            if (externalId == null && recording == null) return null;
            result = await AskProviderAsync(request, providerId, externalId, recording, protocol);
        }
        token.ThrowIfCancellationRequested();
        if (result == null || string.IsNullOrWhiteSpace(result.Content) && result.Versions?.Any(version => !string.IsNullOrWhiteSpace(version.Content)) != true)
        {
            if (indexes && searchIndex != null)
                await searchIndex.ReconcileVersionsAsync(protocol, song, providerId, new HashSet<string>(), unavailable: true);
            return null;
        }
        var lyrics = LyricsVersions.Map(result, providerId, song.Duration);
        lyrics.TrackName = song.Title;
        lyrics.ArtistName = string.Join(", ", request.Artists);
        lyrics.AlbumName = song.Album;
        lyrics.Duration = song.Duration ?? 0;
        if (!indexes) return lyrics;
        await IndexAsync(protocol, song, lyrics, request.RecordingId);
        var versions = lyrics.Versions == null ? [] : LyricsVersions.Candidates(providerId, lyrics);
        foreach (var version in versions) await IndexAsync(protocol, song, version, request.RecordingId);
        if (searchIndex != null)
            await searchIndex.ReconcileVersionsAsync(protocol, song, providerId, versions.Select(version => version.Source!).ToHashSet(StringComparer.Ordinal));
        return lyrics;
    }

    private async Task<ProviderLyricsResult?> ReadPreparedAsync(LyricsRequest request, IProtocolLyricsExecutionGateway gateway,
        string providerId, ProtocolExecutionContext protocol)
    {
        var token = protocol.CancellationToken;
        var spec = await PrepareSpecAsync(request, providerId, protocol.Deadline, true, token);
        if (spec == null || await gateway.PrepareAsync(spec, token) is not { } prepared) return null;
        var result = await gateway.ExecuteAsync(prepared, LyricsCompletionMode.CacheOnly, token);
        if (!HasLyrics(result)) result = await gateway.ExecuteAsync(prepared, LyricsCompletionMode.RequestBound, token);
        return result == null ? null : result with
        { CacheProvenance = LyricsSearchIndex.AccountProvenance(prepared.Binding.AccountId, prepared.Binding.AccountRevision) };
    }

    private Task<ProviderLyricsResult?> AskProviderAsync(LyricsRequest request, string providerId, string? externalId, Guid? recording,
        ProtocolExecutionContext protocol)
    {
        var (song, artists, householdOnly) = (request.Song, request.Artists, request.Sources.HouseholdOnly);
        if (externalId == null)
            return providers.GetRecordingLyricsAsync(protocol, providerId, recording!.Value, ProviderLyricsFormat.LineTimed,
                song.Title, artists, song.Album, song.Duration, householdOnly, song.Isrc);
        return householdOnly
            ? providers.GetHouseholdLyricsAsync(protocol, providerId, externalId, ProviderLyricsFormat.LineTimed,
                song.Title, artists, song.Album, song.Duration, song.Isrc)
            : providers.GetLyricsAsync(protocol, providerId, externalId, ProviderLyricsFormat.LineTimed,
                song.Title, artists, song.Album, song.Duration, song.Isrc);
    }
}
