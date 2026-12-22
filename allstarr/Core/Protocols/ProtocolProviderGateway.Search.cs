using allstarr.Core.Caching;
using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Settings;
using allstarr.Services.Common;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> searchWork = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SearchFailureState> searchFailures = new(StringComparer.Ordinal);
    // Sources whose rate limit on listeners' searches has been logged at Information already.
    private readonly ConcurrentDictionary<string, byte> searchRateLimitsNoted = new(StringComparer.Ordinal);

    private CacheSettings SearchSettings => searchSettings?.Value ??
        configuration?.GetSection("Cache").Get<CacheSettings>() ?? new();

    public async Task<ProviderOutcome<IReadOnlyList<Song>>> SearchAutomaticProviderSongsAsync(
        ProtocolExecutionContext protocol, string providerId, string query, int limit)
    {
        var id = NormalizeProvider(providerId);
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if (!IsAutomaticProvider(id, policy))
            return ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.CapabilityUnavailable));
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var playable = await ResolvePlayableProviderOrderAsync(protocol, actor, [id]);
        if (playable.Count == 0)
            return ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.CapabilityUnavailable));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            protocol, actor, ProviderCapabilityKind.Metadata, "protocol-playable-track-search",
            providerIds: playable, sourceTrackId: null, purpose: ProviderRoutePurpose.Automatic));
        var candidate = plan.Candidates.FirstOrDefault(item => NormalizeProvider(item.Provider.Id) == id);
        if (candidate == null)
            return ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.CapabilityUnavailable));
        var snapshot = await SearchProviderWithinWindowAsync(candidate, query, Math.Clamp(limit, 1, 200),
            true, false, false, SearchSettings).WaitAsync(protocol.CancellationToken);
        if (snapshot == null || snapshot.Error != null)
            return ProviderOutcome<IReadOnlyList<Song>>.Failure(snapshot?.Error ??
                new(ProviderErrorKind.TransientFailure, SearchSettings.SearchFailureCooldown));
        return ProviderOutcome<IReadOnlyList<Song>>.Success(snapshot.Result.Songs
            .Where(song => policy?.Includes(song) != false).ToArray());
    }

    private async Task<(IReadOnlyList<SearchSnapshot> Snapshots, IReadOnlyList<string> IncompleteProviderIds)> SearchPlayableProvidersWithinBudgetAsync(
        IReadOnlyList<ProviderRouteCandidate<IProviderMetadataCapability>> candidates,
        string query,
        int limit,
        CancellationToken cancellationToken,
        TimeSpan? within = null,
        bool background = false)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var budget = within ?? TimeSpan.FromSeconds(9);
        var settings = SearchSettings;
        var started = clock.GetTimestamp();
        var tasks = candidates.Select(async candidate =>
        {
            SearchSnapshot? snapshot;
            try
            {
                snapshot = await SearchProviderWithinWindowAsync(
                    candidate, query, limit, true, false, false, settings, backgroundWork: background);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogDebug("Playable search failed for provider {ProviderId}", candidate.Provider.Id);
                snapshot = null;
            }
            return (Snapshot: snapshot, CompletedAfter: clock.GetElapsedTime(started));
        }).ToArray();
        try
        {
            var remaining = budget - clock.GetElapsedTime(started);
            await Task.WhenAll(tasks).WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                clock, cancellationToken);
        }
        catch (TimeoutException)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();
        var droppedProviders = candidates.Where((_, index) =>
                !tasks[index].IsCompletedSuccessfully || tasks[index].Result.CompletedAfter > budget)
            .Select(candidate => candidate.Provider.Id)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (droppedProviders.Length > 0)
            logger?.LogInformation("Playable search budget expired for providers {ProviderIds}",
                string.Join(", ", droppedProviders));
        var snapshots = tasks.Where(task => task.IsCompletedSuccessfully && task.Result.CompletedAfter <= budget)
            .Select(task => task.Result.Snapshot)
            .OfType<SearchSnapshot>()
            .ToArray();
        var incompleteProviders = candidates.Where((_, index) =>
                !tasks[index].IsCompletedSuccessfully || tasks[index].Result.CompletedAfter > budget ||
                tasks[index].Result.Snapshot is not { Error: null })
            .Select(candidate => candidate.Provider.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (snapshots, incompleteProviders);
    }

    private async Task<SearchSnapshot?> SearchProviderWithinWindowAsync(
        ProviderRouteCandidate<IProviderMetadataCapability> candidate, string query, int limit,
        bool songs, bool albums, bool artists, CacheSettings settings, CancellationToken? streamCancellation = null,
        bool backgroundWork = false)
    {
        var context = candidate.Context;
        var scope = JsonSerializer.Serialize(new { context.Actor, context.Policy });
        var key = CacheKeyBuilder.BuildProviderSearchKey(candidate.Provider.Id, context.Account?.AccountId,
            context.Account?.Revision, scope, query, limit, songs, albums, artists);
        var windowKey = "search-window:" + CacheKeyBuilder.BuildProviderSearchKey(candidate.Provider.Id, context.Account?.AccountId,
            context.Account?.Revision, scope, query, 0, songs, albums, artists);
        var history = Intelligence.HistoryRequestBudget.Current != null;
        backgroundWork |= history || BackgroundSearchScope.Value;
        // Background work is held off on its own schedule, so a listener never waits on (or shares the skip of) its search.
        var workKey = history ? key + ":history" : backgroundWork ? key + ":background" : key;
        // Some sources do real work before their first await, so each starts on its own and can't hold up the others.
        var serialized = await RunSharedSearchAsync(workKey, SearchAsync, streamCancellation ?? CancellationToken.None);
        if (serialized == null) return null;
        var snapshot = JsonSerializer.Deserialize<SearchSnapshot>(serialized)!;
        for (var index = 0; index < snapshot.Result.Songs.Count; index++)
            snapshot.Result.Songs[index].PreciseDuration = snapshot.Durations[index];
        await CacheSongsAsync(context, snapshot.Result.Songs);
        await CacheResourcesAsync(context, snapshot.Result.Albums, snapshot.Result.Artists);
        return snapshot;

        async Task<string?> SearchAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await FetchAsync(streamCancellation == null, cancellationToken);
            }
            catch (Exception)
            {
                logger?.LogDebug("Provider search cache work failed for {ProviderId}", candidate.Provider.Id);
                return null;
            }
        }

        async Task<string?> FetchAsync(bool allowSmallerWindow = true, CancellationToken cancellationToken = default)
        {
            var clock = timeProvider ?? TimeProvider.System;
            var deadline = clock.GetUtcNow() + settings.SearchBackgroundWindow;
            using var background = new CancellationTokenSource(settings.SearchBackgroundWindow, clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(background.Token, cancellationToken);
            if (applicationCache?.IsEnabled == true)
            {
                try
                {
                    var cached = await applicationCache.GetStringAsync(key).WaitAsync(timeout.Token);
                    if (ValidSnapshot(cached)) return cached;
                    if (allowSmallerWindow && await applicationCache.GetStringAsync(windowKey).WaitAsync(timeout.Token) is { } window &&
                        JsonSerializer.Deserialize<CachedSearchWindow>(window) is { Limit: > 0 } previous &&
                        previous.Limit < limit && await applicationCache.GetStringAsync(CacheKeyBuilder.BuildProviderSearchKey(
                            candidate.Provider.Id, context.Account?.AccountId, context.Account?.Revision, scope, query,
                            previous.Limit, songs, albums, artists)).WaitAsync(timeout.Token) is { } smaller && ValidSnapshot(smaller))
                    {
                        // Keep the smaller cached answer available while the wider prefix fills in the background.
                        var expansionKey = workKey + ":expand";
                        var expansion = searchWork.GetOrAdd(expansionKey, entryKey => new(() => Task.Run(async () =>
                        {
                            try { return await FetchAsync(false); }
                            catch (Exception)
                            {
                                logger?.LogDebug("Provider search expansion failed for {ProviderId}", candidate.Provider.Id);
                                return null;
                            }
                            finally { searchWork.TryRemove(expansionKey, out _); }
                        })));
                        _ = expansion.Value;
                        return smaller;
                    }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception)
                {
                    logger?.LogDebug("Provider search cache read failed for {ProviderId}", candidate.Provider.Id);
                }
            }

            var failureKey = $"{candidate.Provider.Id}:{context.Account?.AccountId}:{context.Account?.Revision}";
            var failures = searchFailures.GetOrAdd(failureKey, _ => new());
            var lane = backgroundWork ? failures.Background : failures.Interactive;
            lock (failures)
            {
                // A pause from listeners' own searches holds background work off too, but never the other way round.
                var until = backgroundWork && failures.Background.PausedUntil > failures.Interactive.PausedUntil
                    ? failures.Background.PausedUntil : failures.Interactive.PausedUntil;
                if (until > clock.GetUtcNow())
                {
                    logger?.LogDebug("Skipping search for {ProviderId} during cooldown until {RetryAfter}",
                        candidate.Provider.Id, until);
                    return null;
                }
            }
            var turn = TakeSearchTurn(failures, backgroundWork, clock.GetUtcNow(), settings.SearchBackgroundWindow / 2);
            if (turn == null)
            {
                logger?.LogDebug("Background search for {ProviderId} skipped; the source is paced after pushing back",
                    candidate.Provider.Id);
                return null;
            }
            if (turn > TimeSpan.Zero) await Task.Delay(turn.Value, clock, timeout.Token);

            // Search may warm the cache after the listener response has finished.
            var execution = new ProviderExecutionContext(context.Actor, context.ProviderId, context.Account,
                context.Policy, context.OperationId, context.CorrelationId,
                deadline, timeout.Token);
            var request = new ProviderMetadataSearchRequest(query.Trim(), new ProviderPageRequest(limit));
            var songsTask = TrySearchAsync(() => candidate.Implementation.SearchTracksAsync(execution, request),
                timeout.Token, songs);
            var albumsTask = TrySearchAsync(() => candidate.Implementation.SearchAlbumsAsync(execution, request),
                timeout.Token, albums);
            var artistsTask = TrySearchAsync(() => candidate.Implementation.SearchArtistsAsync(execution, request),
                timeout.Token, artists);
            try
            {
                await Task.WhenAll(songsTask, albumsTask, artistsTask).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (!cancellationToken.IsCancellationRequested) RecordFailure("background timeout");
                return null;
            }

            var songPage = await songsTask;
            var albumPage = await albumsTask;
            var artistPage = await artistsTask;
            var failed = SearchFailed(songs, songPage) || SearchFailed(albums, albumPage) || SearchFailed(artists, artistPage);
            var rateLimit = new[] { songs ? songPage?.Error : null, albums ? albumPage?.Error : null, artists ? artistPage?.Error : null }
                .FirstOrDefault(item => item?.Kind == ProviderErrorKind.RateLimited);
            var error = failed ? rateLimit ?? songPage?.Error ?? albumPage?.Error ?? artistPage?.Error ??
                new ProviderError(ProviderErrorKind.TransientFailure) : null;
            if (failed)
            {
                // A rate limit is the service asking for a pause, not a sign that it is failing, and is honoured even
                // when the caller has already gone.
                if (rateLimit != null) RecordRateLimit(rateLimit.RetryAfter);
                else if (!cancellationToken.IsCancellationRequested &&
                    (!history || error?.Kind != ProviderErrorKind.Canceled))
                    RecordFailure("provider failure", error?.RetryAfter);
            }
            else
            {
                lock (failures)
                {
                    // A rate-limit pause runs its course: work that started before it must not end it by succeeding.
                    lane.Count = 0;
                    lane.RetryAfter = default;
                }
            }

            var albumItems = albumPage?.IsSuccess == true ? albumPage.RequireValue().Items : [];
            var artistItems = artistPage?.IsSuccess == true ? artistPage.RequireValue().Items : [];
            var result = new SearchResult
            {
                Songs = songPage?.IsSuccess == true
                    ? songPage.RequireValue().Items.Select(item => EnrichRelationships(Map(item), albumItems, artistItems)).ToList()
                    : [],
                Albums = albumItems.Select(Map).ToList(),
                Artists = artistItems.Select(Map).ToList()
            };
            var serialized = JsonSerializer.Serialize(new SearchSnapshot(result,
                result.Songs.Select(song => song.PreciseDuration).ToArray(),
                songPage?.IsSuccess == true ? songPage.RequireValue().Items.Select(item => item.Id).ToArray() : [], error));
            if (applicationCache?.IsEnabled == true &&
                !failed && (songPage?.IsSuccess == true || albumPage?.IsSuccess == true || artistPage?.IsSuccess == true))
            {
                try
                {
                    await applicationCache.SetStringAsync(windowKey,
                        JsonSerializer.Serialize(new CachedSearchWindow(limit)), TimeSpan.FromMinutes(10)).WaitAsync(timeout.Token);
                    await applicationCache.SetStringAsync(key, serialized, TimeSpan.FromMinutes(10)).WaitAsync(timeout.Token);
                }
                catch (Exception)
                {
                    logger?.LogDebug("Provider search cache write failed for {ProviderId}", candidate.Provider.Id);
                }
            }
            return serialized;

            void RecordFailure(string reason, TimeSpan? retryAfter = null)
            {
                lock (failures)
                {
                    lane.Count++;
                    if (retryAfter is { } delay) lane.RetryAfter = clock.GetUtcNow() + delay;
                    if (lane.Count < 3) return;
                    lane.RetryAfter = clock.GetUtcNow() + settings.SearchFailureCooldown;
                    failures.PushedBackAt = clock.GetUtcNow();
                    if (backgroundWork)
                        logger?.LogInformation("Background search for {ProviderId} cooling down until {RetryAfter} after repeated {Reason}",
                            candidate.Provider.Id, lane.RetryAfter, reason);
                    // A source used only when someone picks it (ArtistGrid's trackers, say) was asked in passing.
                    else if (!IsAutomaticProvider(NormalizeProvider(candidate.Provider.Id), null))
                        logger?.LogInformation("Search for {ProviderId} cooling down until {RetryAfter} after repeated {Reason}",
                            candidate.Provider.Id, lane.RetryAfter, reason);
                    else
                        logger?.LogWarning("Search for {ProviderId} cooling down until {RetryAfter} after repeated {Reason}",
                            candidate.Provider.Id, lane.RetryAfter, reason);
                }
            }

            void RecordRateLimit(TimeSpan? retryAfter)
            {
                var wait = SearchRateLimitWait(retryAfter);
                // Background work stays away for at least the failure cooldown, so what the service allows next goes to
                // listeners' searches rather than to the next batch of matching.
                var backgroundWait = wait > settings.SearchFailureCooldown ? wait : settings.SearchFailureCooldown;
                lock (failures)
                {
                    var now = clock.GetUtcNow();
                    failures.PushedBackAt = now;
                    var opened = false;
                    if (!backgroundWork && now + wait > failures.Interactive.RateLimitedUntil)
                    {
                        opened = failures.Interactive.RateLimitedUntil <= now;
                        failures.Interactive.RateLimitedUntil = now + wait;
                    }
                    if (now + backgroundWait > failures.Background.RateLimitedUntil)
                    {
                        opened |= backgroundWork && failures.Background.RateLimitedUntil <= now;
                        failures.Background.RateLimitedUntil = now + backgroundWait;
                    }
                    if (!opened) return;
                    if (backgroundWork)
                        logger?.LogInformation("Background search for {ProviderId} rate limited; background searches resume at {RetryAfter}",
                            candidate.Provider.Id, failures.Background.RateLimitedUntil);
                    else
                        // A service asking for a pause is expected (Apple's catalog does so often without an Apple
                        // account) and honoured here, so it is said once at Information and afterwards at Debug.
                        logger?.Log(searchRateLimitsNoted.TryAdd(failureKey, 0) ? LogLevel.Information : LogLevel.Debug,
                            "Search for {ProviderId} rate limited; resuming at {RetryAfter}",
                            candidate.Provider.Id, failures.Interactive.RateLimitedUntil);
                }
            }
        }
    }

    // Without a usable Retry-After, a short pause is enough for most services' limits to refill.
    private static readonly TimeSpan SearchRateLimitFallback = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SearchRateLimitMaximum = TimeSpan.FromHours(1);

    private static TimeSpan SearchRateLimitWait(TimeSpan? retryAfter) => retryAfter is not { } wait || wait <= TimeSpan.Zero
        ? SearchRateLimitFallback : wait > SearchRateLimitMaximum ? SearchRateLimitMaximum : wait;

    private static bool ValidSnapshot(string? serialized) => serialized != null &&
        JsonSerializer.Deserialize<SearchSnapshot>(serialized) is { } snapshot &&
        snapshot.Durations?.Length == snapshot.Result.Songs.Count && snapshot.TrackIds?.Length == snapshot.Result.Songs.Count;

    private IReadOnlyList<Song> CollapseMetadataSearchTracks(IReadOnlyList<Song> songs,
        IReadOnlyList<string> providerOrder, IReadOnlyList<string> searchOrder, EffectiveProviderPolicySnapshot? policy,
        ProtocolExecutionContext protocol, IReadOnlyDictionary<Song, IReadOnlyList<Song>> evidence)
    {
        var eligible = songs.Where(song => IsAutomaticProvider(NormalizeProvider(song.ExternalProvider), policy));
        var replacements = new Dictionary<Song, Song>(ReferenceEqualityComparer.Instance);
        var hidden = new HashSet<Song>(ReferenceEqualityComparer.Instance);
        // Copies are one row only on proof (see MusicSearchService.SameSearchRecording); anything less stays its own row. A
        // copy proven to be any copy already in a row joins it while its length agrees with all of them. Proof needs the same
        // artist and title, so only songs sharing those are compared.
        foreach (var group in eligible.GroupBy(MusicSearchService.RecordingKey, StringComparer.Ordinal).SelectMany(named =>
                     PartitionProvenTracks(named,
                         (left, right) => evidence.GetValueOrDefault(left, [left]).Any(first =>
                             evidence.GetValueOrDefault(right, [right]).Any(second => MusicSearchService.SameSearchRecording(first, second))),
                         (left, right) => evidence.GetValueOrDefault(left, [left]).All(first =>
                             evidence.GetValueOrDefault(right, [right]).All(second => SearchDurationsCompatible(first, second)))))
                 .Where(group => group.Count > 1))
        {
            var chosen = ChooseDisplaySource(protocol, group.Where(song => SearchDuration(song) is > 0).ToArray(), providerOrder);
            var first = group.Where(song => song.CanonicalRecordingId != null)
                .OrderBy(song => song.CanonicalRecordingId).FirstOrDefault() ??
                group.OrderBy(song => ProviderPriority(searchOrder, song.ExternalProvider)).First();
            chosen.Id = first.Id;
            chosen.CanonicalRecordingId = first.CanonicalRecordingId;
            chosen.SearchRoutes = SearchRoutes(group);
            replacements[group[0]] = chosen;
            foreach (var song in group.Skip(1)) hidden.Add(song);
        }
        return songs.Where(song => !hidden.Contains(song))
            .Select(song => replacements.GetValueOrDefault(song, song)).ToArray();
    }

    /// <summary>
    /// How long a search that is ready to answer still waits for the sources that name its songs: the one first in the
    /// search order, and one listed above another that reads the same service's catalogue. So the same song keeps one id
    /// whichever source was quickest. A quarter of a second: an app's search gives the services' rows
    /// <see cref="MusicSearchService.AppMergeGrace"/> to be put together once its wait is over, and the identity and
    /// album checks need the rest of it. The wait never runs past the search budget, and a source still at work
    /// afterwards fills the cache, so the next search lists its copy.
    /// </summary>
    internal static readonly TimeSpan PreferredCopyWait = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Waits, for at most <see cref="PreferredCopyWait"/> and <paramref name="remaining"/>, once another source has
    /// answered with songs or albums, while the first automatic source in the search order is still searching: it names
    /// what no source has named before. The same goes for a source listed above one that has answered and reads the same
    /// service (the Deezer extension and the built-in Deezer, say): their copies of a song are one song, and the source
    /// listed first names it. <paramref name="playable"/> is null when only albums are listed.
    /// </summary>
    private async Task WaitForNamingSourcesAsync(
        IReadOnlyList<ProviderRouteCandidate<IProviderMetadataCapability>> candidates,
        IReadOnlyList<Task<(SearchSnapshot? Snapshot, TimeSpan CompletedAfter)>> searches,
        IReadOnlyList<string> searchOrder, IReadOnlySet<string>? playable, EffectiveProviderPolicySnapshot? policy,
        TimeSpan remaining, CancellationToken cancellationToken)
    {
        var wait = remaining < PreferredCopyWait ? remaining : PreferredCopyWait;
        if (wait <= TimeSpan.Zero) return;
        // Only songs from sources the listener plays from automatically are listed and merged.
        string? Listed(int index)
        {
            var id = NormalizeProvider(candidates[index].Provider.Id);
            return playable?.Contains(id) != false && IsAutomaticProvider(id, policy) ? id : null;
        }
        bool AnsweredWithRows(int index) => searches[index].IsCompletedSuccessfully && searches[index].Result.Snapshot is { } answer &&
            (answer.Result.Songs.Count > 0 || playable == null && answer.Result.Albums.Count > 0);
        var naming = Enumerable.Range(0, candidates.Count).Where(index => Listed(index) != null)
            .OrderBy(index => ProviderPriority(searchOrder, Listed(index))).Select(index => (int?)index).FirstOrDefault();
        Task[] Preferred() => Enumerable.Range(0, candidates.Count)
            .Where(index => !searches[index].IsCompleted && Listed(index) is { } id &&
                Enumerable.Range(0, candidates.Count).Any(other => AnsweredWithRows(other) && Listed(other) is { } answered &&
                    (index == naming || ServiceCatalog.Of(answered) == ServiceCatalog.Of(id) &&
                        ProviderPriority(searchOrder, id) < ProviderPriority(searchOrder, answered))))
            .Select(index => (Task)searches[index]).ToArray();
        var pending = Preferred();
        if (pending.Length == 0) return;
        var deadline = Task.Delay(wait, timeProvider ?? TimeProvider.System, cancellationToken);
        while (pending.Length > 0 && !deadline.IsCompleted)
        {
            await Task.WhenAny(pending.Append(deadline));
            pending = Preferred();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Copies of one service song from several sources (the built-in Deezer's 123 and the Deezer extension's
    /// deezer:123) are one song: the source listed first in the search order keeps it, with the others' routes, and
    /// the other copies are returned to be left out. Only sources used automatically take part, as in the other merges.
    /// </summary>
    private HashSet<Song> OtherCopiesOfServiceSongs(IReadOnlyList<Song> songs, IReadOnlyList<string> searchOrder,
        EffectiveProviderPolicySnapshot? policy)
    {
        var others = new HashSet<Song>(ReferenceEqualityComparer.Instance);
        foreach (var copies in songs
                     .Where(song => !string.IsNullOrWhiteSpace(song.ExternalProvider) && !string.IsNullOrWhiteSpace(song.ExternalId) &&
                         IsAutomaticProvider(NormalizeProvider(song.ExternalProvider), policy))
                     .GroupBy(song => ServiceCatalog.Key(NormalizeProvider(song.ExternalProvider), song.ExternalId!), StringComparer.Ordinal)
                     .Where(group => group.Select(song => NormalizeProvider(song.ExternalProvider)).Distinct(StringComparer.Ordinal).Count() > 1))
        {
            var ordered = copies.OrderBy(song => ProviderPriority(searchOrder, song.ExternalProvider))
                .ThenBy(song => NormalizeProvider(song.ExternalProvider), StringComparer.Ordinal).ToArray();
            ordered[0].SearchRoutes = SearchRoutes(ordered);
            foreach (var other in ordered.Skip(1)) others.Add(other);
        }
        return others;
    }

    private static List<List<Song>> PartitionProvenTracks(IEnumerable<Song> songs, Func<Song, Song, bool> proven,
        Func<Song, Song, bool> compatible)
    {
        var groups = new List<List<Song>>();
        foreach (var song in songs)
        {
            var group = groups.FirstOrDefault(members => members.Any(member => proven(member, song)) &&
                members.All(member => compatible(member, song)));
            if (group == null) groups.Add([song]);
            else group.Add(song);
        }
        return groups;
    }

    private static List<List<Song>> PartitionSearchTracks(IEnumerable<Song> songs, Func<Song, Song, bool> compatible)
    {
        var groups = new List<List<Song>>();
        foreach (var song in songs)
        {
            var group = groups.FirstOrDefault(members => members.All(member => compatible(member, song)));
            if (group == null) groups.Add([song]);
            else group.Add(song);
        }
        return groups;
    }

    private static double? SearchDuration(Song song) => song.PreciseDuration?.TotalSeconds ?? song.Duration;

    private static bool SearchDurationsCompatible(Song left, Song right) =>
        SearchDuration(left) is not > 0 || SearchDuration(right) is not > 0 ||
        Math.Abs(SearchDuration(left)!.Value - SearchDuration(right)!.Value) <= 2;

    private static string SearchVersionKey(Song song) =>
        string.Join("|", FuzzyMatcher.SemanticVersionTags(string.Join(" ", song.Title, song.Album)).Order(StringComparer.Ordinal));

    private static List<ProviderExternalResourceId> SearchRoutes(IEnumerable<Song> songs) =>
        songs.SelectMany(song => song.SearchRoutes.Concat(
                string.IsNullOrWhiteSpace(song.ExternalProvider) || string.IsNullOrWhiteSpace(song.ExternalId)
                    ? [] : new[] { new ProviderExternalResourceId(NormalizeProvider(song.ExternalProvider), ProviderResourceKind.Track, song.ExternalId) }))
            .Distinct().ToList();

    private static bool SearchFailed<T>(bool enabled, ProviderOutcome<ProviderPage<T>>? outcome) =>
        enabled && (outcome == null || !outcome.IsSuccess &&
            outcome.Error?.Kind is not (ProviderErrorKind.NotSupported or ProviderErrorKind.NotFound));

    private sealed record SearchSnapshot(SearchResult Result, TimeSpan?[] Durations, ProviderExternalResourceId[] TrackIds,
        ProviderError? Error = null);

    private sealed record CachedSearchWindow(int Limit);

    /// <summary>
    /// Search pauses for one source account. Listeners' searches and background work (matching, history) keep separate
    /// failure counts, so a batch job that trips a source never takes it away from the search box.
    /// </summary>
    // Background searches against a source that pushed back within the last hour (a rate limit, or a cooldown after
    // repeated failures) are spaced to a few a minute, so matching, mixes and feeds cannot use up what the source allows
    // and leave listeners rate limited. Listener searches never wait for a turn; each one they send moves background
    // work's next turn back. A background search whose turn is further off than half its window is skipped, as during a
    // cooldown, so waiting searches cannot pile up.
    internal static readonly TimeSpan BackgroundSearchSpacing = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan BackgroundPacingMemory = TimeSpan.FromHours(1);

    private static readonly AsyncLocal<bool> BackgroundSearchScope = new();
    private static readonly AsyncLocal<AppSearchAnswer?> AppAnswerScope = new();

    /// <summary>
    /// Marks the searches started in the calling flow, until disposed, as an app's search box waiting on one whole
    /// answer: once <paramref name="answer"/> is ready they answer with the sources that have replied. The others keep
    /// going and fill the cache, so the same search lists them next time.
    /// </summary>
    internal static IDisposable AnswerAppBy(AppSearchAnswer answer)
    {
        var previous = AppAnswerScope.Value;
        AppAnswerScope.Value = answer;
        return new AppAnswerMark(previous);
    }

    private sealed class AppAnswerMark(AppSearchAnswer? previous) : IDisposable
    {
        public void Dispose() => AppAnswerScope.Value = previous;
    }

    /// <summary>
    /// Marks the searches started in the calling flow, until disposed, as background work: they wait behind listeners'
    /// searches and are paced against a source that pushed back. For durable jobs whose searches otherwise look like a
    /// listener's.
    /// </summary>
    internal static IDisposable BackgroundSearches()
    {
        var previous = BackgroundSearchScope.Value;
        BackgroundSearchScope.Value = true;
        return new BackgroundSearchMark(previous);
    }

    private sealed class BackgroundSearchMark(bool previous) : IDisposable
    {
        public void Dispose() => BackgroundSearchScope.Value = previous;
    }

    /// <summary>How long a search waits for its turn: zero to go now, null to skip it.</summary>
    private static TimeSpan? TakeSearchTurn(SearchFailureState failures, bool background, DateTimeOffset now, TimeSpan longestWait)
    {
        lock (failures)
        {
            if (failures.PushedBackAt == default || now - failures.PushedBackAt > BackgroundPacingMemory) return TimeSpan.Zero;
            if (!background)
            {
                if (now + BackgroundSearchSpacing > failures.NextBackgroundSearch)
                    failures.NextBackgroundSearch = now + BackgroundSearchSpacing;
                return TimeSpan.Zero;
            }
            var turn = failures.NextBackgroundSearch > now ? failures.NextBackgroundSearch : now;
            if (turn - now > longestWait) return null;
            failures.NextBackgroundSearch = turn + BackgroundSearchSpacing;
            return turn - now;
        }
    }

    private sealed class SearchFailureState
    {
        public SearchLaneState Interactive { get; } = new();
        public SearchLaneState Background { get; } = new();
        public DateTimeOffset PushedBackAt { get; set; }
        public DateTimeOffset NextBackgroundSearch { get; set; }
    }

    private sealed class SearchLaneState
    {
        public int Count { get; set; }
        public DateTimeOffset RetryAfter { get; set; }
        public DateTimeOffset RateLimitedUntil { get; set; }
        public DateTimeOffset PausedUntil => RetryAfter > RateLimitedUntil ? RetryAfter : RateLimitedUntil;
    }
}
