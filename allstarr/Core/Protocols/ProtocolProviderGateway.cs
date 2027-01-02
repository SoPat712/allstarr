using allstarr.Core.Caching;
using allstarr.Core.Providers;
using allstarr.Core.ClientApi;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using System.Net;
using allstarr.Core.Health;
using allstarr.Core.Music;
using System.Collections.Immutable;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Core.ManagedFiles;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Settings;
using allstarr.Services.Common;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway(
    IProviderRouter router,
    IProviderRegistry registry,
    IHttpClientFactory httpClientFactory,
    IConfiguration? configuration = null,
    IApplicationCache? applicationCache = null,
    ILogger<ProtocolProviderGateway>? logger = null,
    ManagedTrackCacheService? managedTrackCache = null,
    PlaybackDeliveryActivityStore? playbackActivity = null,
    IEffectiveProviderPolicyResolver? effectivePolicies = null,
    ITrackIdentityService? identities = null,
    IProviderOutcomeObserver? outcomes = null,
    RecordingKeptFiles? keptFiles = null,
    TimeProvider? timeProvider = null,
    IOptions<CacheSettings>? searchSettings = null,
    IProviderAudioVerifier? audioVerifier = null,
    Enrichment.SharedTagQueue? sharedTags = null, LyricsSearchChanges? lyricsChanges = null,
    TrackMatchDecisionEngine? playbackMatcher = null,
    ProviderStatusManager? providerStatuses = null,
    ClientEvents.IClientEventPublisher? clientEvents = null,
    Music.UnplayableSongs? unplayableSongs = null,
    IProviderRouteAccountResolver? accounts = null) : IProtocolProviderGateway
{
    internal const string StreamingClientName = "ProtocolProviderStreaming";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // Read by the nested classes too, which can't reach a constructor parameter.
    private readonly IProviderRouter router = router;
    private readonly IProviderRegistry registry = registry;
    private readonly IHttpClientFactory httpClientFactory = httpClientFactory;
    private readonly IApplicationCache? applicationCache = applicationCache;
    private readonly ILogger<ProtocolProviderGateway>? logger = logger;
    private readonly ManagedTrackCacheService? managedTrackCache = managedTrackCache;
    private readonly PlaybackDeliveryActivityStore? playbackActivity = playbackActivity;
    private readonly ITrackIdentityService? identities = identities;
    private readonly IProviderOutcomeObserver? outcomes = outcomes;
    private readonly ClientEvents.IClientEventPublisher? clientEvents = clientEvents;
    private readonly Music.UnplayableSongs? unplayableSongs = unplayableSongs;
    private readonly IProviderAudioVerifier streamVerifier = audioVerifier ?? new ProviderAudioVerifier();
    private ITrackMediaFactsStore? MediaFacts => identities as ITrackMediaFactsStore;
    private const int ProviderSearchConcurrency = 4;
    private static readonly TimeSpan ManualSourceMoment = TimeSpan.FromMilliseconds(100);
    private const int RelationshipSearchLimit = 10;
    private static readonly TimeSpan ExactRouteMissTtl = TimeSpan.FromMinutes(2);

    public async Task<Uri?> GetPublicArtworkUriAsync(
        string providerId,
        ProviderResourceKind resourceKind,
        string externalId,
        CancellationToken cancellationToken = default,
        bool storedRecordingOnly = false,
        bool storedOnly = false)
    {
        providerId = NormalizeProvider(providerId);
        if (resourceKind == ProviderResourceKind.Track && await shownCovers.ReadSharedAsync(providerId, externalId) is { } shared &&
            (providerId == "allstarr" || (await ResolveEffectivePolicyAsync(PublicMetadataContext(cancellationToken)))?.IsEnabled(providerId) != false))
            return new(shared);
        if (resourceKind == ProviderResourceKind.Track &&
            await GetStoredSongAsync(PublicMetadataContext(cancellationToken), providerId, externalId) is { CoverArtUrl: { } cover } &&
            Uri.TryCreate(cover, UriKind.Absolute, out var storedArtwork) && storedArtwork.Scheme is "http" or "https")
            return storedArtwork;
        if (identities != null && resourceKind is ProviderResourceKind.Track or ProviderResourceKind.Album or ProviderResourceKind.Artist &&
            await identities.GetStoredArtworkUriAsync(new(providerId, resourceKind, externalId), cancellationToken) is { } stored)
        {
            if (resourceKind != ProviderResourceKind.Artist) return stored;
            var cleaned = await ArtistArtworkCache.ResolveResourceAsync(applicationCache, null, providerId, externalId, stored.AbsoluteUri);
            return Uri.TryCreate(cleaned, UriKind.Absolute, out var image) ? image : null;
        }
        if (!storedOnly && await ShownCoverAsync(resourceKind, providerId, externalId, cancellationToken) is { } shown) return shown;
        if (storedOnly || storedRecordingOnly && providerId == "allstarr") return null;
        if (providerId != "allstarr" && (!IsPublicMetadataProvider(providerId) ||
            !ResolveProviderOrder(ProviderCapabilityKind.Metadata).Contains(providerId))) return null;
        if (resourceKind is not (ProviderResourceKind.Track or ProviderResourceKind.Album or
            ProviderResourceKind.Artist or ProviderResourceKind.Playlist)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var candidate = await PlanPublicMetadataAsync(providerId, "public-artwork", timeout.Token,
            resourceKind == ProviderResourceKind.Track ? externalId : null);
        if (candidate == null) return null;
        var id = candidate.TrackId ?? new ProviderExternalResourceId(providerId, resourceKind, externalId);
        ProviderArtworkReference? artwork = null;
        switch (resourceKind)
        {
            case ProviderResourceKind.Track:
                var track = await candidate.Implementation.GetTrackAsync(candidate.Context, new(id));
                if (track.IsSuccess) artwork = track.RequireValue().Artwork;
                break;
            case ProviderResourceKind.Album:
                var album = await candidate.Implementation.GetAlbumAsync(candidate.Context, new(id));
                if (album.IsSuccess) artwork = album.RequireValue().Artwork;
                break;
            case ProviderResourceKind.Artist:
                var artist = await candidate.Implementation.GetArtistAsync(candidate.Context, new(id));
                if (artist.IsSuccess)
                {
                    var mapped = Map(artist.RequireValue());
                    await ArtistArtworkCache.PrepareSearchAsync(applicationCache, PublicMetadataContext(cancellationToken), [], [mapped]);
                    return Uri.TryCreate(mapped.ImageUrl, UriKind.Absolute, out var image) ? image : null;
                }
                break;
            case ProviderResourceKind.Playlist:
                var playlist = await candidate.Implementation.GetPlaylistArtworkAsync(candidate.Context, id);
                if (playlist.IsSuccess) artwork = playlist.RequireValue();
                break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return artwork?.PublicUri;
    }

    public async Task<ProviderTrackCover?> ReadSongFileCoverAsync(string providerId, string externalId, int maximumBytes,
        CancellationToken cancellationToken = default)
    {
        providerId = NormalizeProvider(providerId);
        try
        {
            if (await PlanPublicMetadataAsync(providerId, "public-track-cover", cancellationToken, externalId) is not { } candidate) return null;
            var cover = await candidate.Implementation.ReadTrackCoverAsync(candidate.Context,
                candidate.TrackId ?? new(providerId, ProviderResourceKind.Track, externalId), maximumBytes);
            cancellationToken.ThrowIfCancellationRequested();
            return cover.IsSuccess ? cover.RequireValue() : null;
        }
        // It is asked last, when only a stand-in is left, and that is still shown when it fails.
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug("The cover in a {Provider} song's file could not be read ({ErrorType})", providerId, error.GetType().Name);
            return null;
        }
    }

    public async Task<Song?> GetPublicSongAsync(string providerId, string externalId,
        CancellationToken cancellationToken = default)
    {
        providerId = NormalizeProvider(providerId);
        if (await GetStoredSongAsync(PublicMetadataContext(cancellationToken), providerId, externalId) is { } stored)
            return stored;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var candidate = await PlanPublicMetadataAsync(providerId, "public-playback-metadata", timeout.Token, externalId);
        if (candidate == null) return null;
        var outcome = await candidate.Implementation.GetTrackAsync(candidate.Context,
            new(candidate.TrackId ?? new(providerId, ProviderResourceKind.Track, externalId)));
        cancellationToken.ThrowIfCancellationRequested();
        if (outcome.IsSuccess)
        {
            var song = Map(outcome.RequireValue());
            await ApplyKnownPublicIdsAsync(candidate.Context, [song]);
            return song;
        }
        if (outcome.Error!.Kind is ProviderErrorKind.NotFound or ProviderErrorKind.NotSupported or
            ProviderErrorKind.CapabilityUnavailable) return null;
        ThrowRouteFailure(outcome.Error);
        return null;
    }

    private async Task<ProviderRouteCandidate<IProviderMetadataCapability>?> PlanPublicMetadataAsync(
        string providerId, string operation, CancellationToken cancellationToken, string? trackId = null)
    {
        if (providerId == "allstarr")
        {
            if (!Guid.TryParse(trackId, out var recordingId)) return null;
            var known = await router.PlanAsync<IProviderMetadataCapability>(Request(
                new(ProviderActorKind.PublicRead, null), ProviderCapabilityKind.Metadata, operation,
                ResolveProviderOrder(ProviderCapabilityKind.Metadata),
                new("allstarr", ProviderResourceKind.Track, recordingId.ToString("D")),
                deadline: DateTimeOffset.UtcNow.AddSeconds(30), cancellationToken: cancellationToken));
            return known.Candidates.FirstOrDefault();
        }
        if (!IsPublicMetadataProvider(providerId) ||
            !ResolveProviderOrder(ProviderCapabilityKind.Metadata).Contains(providerId)) return null;
        // The id names the source, so one that is only used when it is chosen, as ArtistGrid is, answers too.
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            new(ProviderActorKind.PublicRead, null), ProviderCapabilityKind.Metadata,
            operation, [providerId], null, deadline: DateTimeOffset.UtcNow.AddSeconds(30),
            cancellationToken: cancellationToken, purpose: ProviderRoutePurpose.ManualSelection));
        return plan.Candidates.SingleOrDefault();
    }

    public IReadOnlyList<string> GetProviderOrder(ProviderCapabilityKind capability) =>
        ResolveProviderOrder(capability);

    public async Task<IReadOnlyList<string>> GetPlayableProviderOrderAsync(
        ProviderActorContext actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.EffectiveUserId is not { } userId || userId == Guid.Empty) return [];
        var effectivePolicy = effectivePolicies == null
            ? null
            : await effectivePolicies.ResolveForUserAsync(
                userId, cancellationToken);
        var configuredOrder = ResolveProviderOrder(ProviderCapabilityKind.Streaming);
        if (effectivePolicy != null)
            configuredOrder = effectivePolicy.ApplyProviderAvailability(
                ProviderCapabilityKind.Streaming, configuredOrder);
        return await ResolvePlayableProviderOrderAsync(
            actor,
            configuredOrder,
            correlationId: "provider-playable-order",
            deadline: DateTimeOffset.UtcNow.AddMinutes(1),
            cancellationToken: cancellationToken);
    }

    private Task<EffectiveProviderPolicySnapshot?> ResolveEffectivePolicyAsync(ProtocolExecutionContext protocol)
    {
        var userId = protocol.Actor?.EffectiveUserId;
        if (protocol.Policy is { } policy && policy.UserId == userId)
            return Task.FromResult<EffectiveProviderPolicySnapshot?>(policy);
        return ResolveAsync();

        async Task<EffectiveProviderPolicySnapshot?> ResolveAsync() => effectivePolicies == null
            ? null
            : userId is { } resolvedUserId
                ? await effectivePolicies.ResolveForUserAsync(resolvedUserId, protocol.CancellationToken)
                : await effectivePolicies.ResolveAsync(protocol.CancellationToken);
    }

    public Task<SearchResult> SearchAsync(
        ProtocolExecutionContext protocol,
        string query,
        int songLimit,
        int albumLimit,
        int artistLimit,
        string? providerId = null) => SearchCoreAsync(protocol, query, songLimit, albumLimit, artistLimit, providerId,
            CurrentAppAnswer);

    private async Task<SearchResult> SearchCoreAsync(
        ProtocolExecutionContext protocol,
        string query,
        int songLimit,
        int albumLimit,
        int artistLimit,
        string? providerId,
        AppSearchAnswer? app)
    {
        var answerBy = app?.Ready;
        ArgumentNullException.ThrowIfNull(protocol);
        var requestedProviderId = string.IsNullOrWhiteSpace(providerId)
            ? null
            : NormalizeProvider(providerId);
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var effectivePolicy = await ResolveEffectivePolicyAsync(protocol);
        var playableOrder = songLimit > 0
            ? await ResolvePlayableProviderOrderAsync(
                protocol,
                actor,
                ResolveProviderOrder(ProviderCapabilityKind.Streaming, effectivePolicy))
            : [];
        var playableProviders = playableOrder.ToHashSet(StringComparer.Ordinal);
        var fetchLimit = Math.Clamp(Math.Max(songLimit, Math.Max(albumLimit, artistLimit)), 1, 200);
        var providerOrder = ResolveProviderOrder(ProviderCapabilityKind.Metadata, effectivePolicy)
            .Where(item => requestedProviderId == null || item == requestedProviderId)
            .ToArray();
        if (providerOrder.Length == 0) return new SearchResult();
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            protocol,
            actor,
            ProviderCapabilityKind.Metadata,
            "protocol-metadata-search",
            providerIds: providerOrder,
            sourceTrackId: null,
            purpose: ProviderRoutePurpose.ManualSelection));

        var settings = SearchSettings;
        var searchStarted = clock.GetTimestamp();
        var searchBudget = settings.SearchBudget;
        var asked = plan.Candidates.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var searchTasks = plan.Candidates.Select(async (candidate, index) =>
        {
            var snapshot = await SearchProviderWithinWindowAsync(candidate, query, fetchLimit, songLimit > 0, albumLimit > 0,
                artistLimit > 0, settings, refresh: protocol.RefreshSearch, serviceAsked: () => asked[index].TrySetResult());
            return (Snapshot: snapshot, CompletedAfter: clock.GetElapsedTime(searchStarted));
        }).ToArray();
        // Ends for each source once its remembered answer is in, or it has none and the service is being asked.
        var looked = searchTasks.Select((task, index) => (Task)Task.WhenAny(task, asked[index].Task)).ToArray();
        // A manual-only source (ArtistGrid's trackers, say) joins when it has answered in time but is never waited for:
        // the search answers on the sources used automatically, unless there are none.
        var awaited = Enumerable.Range(0, searchTasks.Length)
            .Where(index => IsAutomaticProvider(NormalizeProvider(plan.Candidates[index].Provider.Id), effectivePolicy)).ToArray();
        if (awaited.Length == 0) awaited = Enumerable.Range(0, searchTasks.Length).ToArray();
        SearchResult Found(int index) => searchTasks[index].Result.Snapshot!.Result;
        bool Has(int index, string text) => Useful(index) && (Found(index).Songs.Any(song => SearchRelevanceRanker.Fits(text, song)) ||
            Found(index).Albums.Any(album => SearchRelevanceRanker.Fits(text, album.Title, album.Artist)) ||
            Found(index).Artists.Any(artist => SearchRelevanceRanker.Fits(text, artist.Name)));
        // A search goes out early only with what was typed in it, not with whatever one service had instead. A typo is in no
        // answer, so what the services agree was meant counts as well.
        var fitting = new bool?[searchTasks.Length];
        bool Fits() => awaited.Any(index => Useful(index) && (fitting[index] ??= Has(index, query))) ||
            SearchSpelling.Agreed(query, awaited.Where(Useful).Select(index => (ServiceCatalog.Of(plan.Candidates[index].Provider.Id),
                SearchSpelling.TopNames(Found(index).Songs, Found(index).Albums, Found(index).Artists)))) is { } meant && awaited.Any(index => Has(index, meant));
        bool Useful(int index)
        {
            if (!searchTasks[index].IsCompletedSuccessfully || searchTasks[index].Result.Snapshot is not { } answer) return false;
            return answer.Result.Songs.Count > 0 && playableProviders.Contains(NormalizeProvider(plan.Candidates[index].Provider.Id)) ||
                answer.Result.Albums.Count > 0 || answer.Result.Artists.Count > 0;
        }
        // The preferred source and two others are plenty once what was typed is among their rows. Remembered answers take no
        // time to speak of and are all read first, so the same search again never knows less than it did before.
        bool Enough() => !protocol.SearchEveryService && awaited.Length > 0 && searchTasks[awaited[0]].IsCompleted &&
            awaited.Count(Useful) >= 3 && awaited.All(index => looked[index].IsCompleted) && Fits();
        await WaitForFirstAnswersAsync(awaited.SelectMany(index => new[] { searchTasks[index], looked[index] }).ToArray(),
            () => !protocol.SearchEveryService && awaited.Any(Useful), settings, protocol.CancellationToken, Enough, answerBy,
            app == null ? null : () => app.ServiceAnswered(Fits()));
        if (awaited.All(index => searchTasks[index].IsCompleted))
            await GiveOthersAMomentAsync(searchTasks.Where((task, index) => !task.IsCompleted && !awaited.Contains(index)).ToArray(), answerBy,
                protocol.CancellationToken);
        if (songLimit > 0 || albumLimit > 0)
            await WaitForNamingSourcesAsync(plan.Candidates, searchTasks, providerOrder, songLimit > 0 ? playableProviders : null, effectivePolicy,
                searchBudget - clock.GetElapsedTime(searchStarted), protocol.CancellationToken);
        // What has answered now is the answer; anything finishing while it is put together waits for the next search, so
        // the same sources always give the same rows.
        var answered = searchTasks.Select(task => task.IsCompletedSuccessfully).ToArray();
        var answeredAt = (long)clock.GetElapsedTime(searchStarted).TotalMilliseconds;

        var answers = plan.Candidates.Select((candidate, index) => (candidate, searchTasks[index]))
            .Where((_, index) => answered[index] && searchTasks[index].Result.CompletedAfter <= searchBudget)
            .Select(item => (item.candidate, item.Item2.Result.Snapshot)).ToArray();
        var (routed, trackLookups, searchSongs, reader) = Gather(query, answers, playableProviders);
        await ArtistArtworkCache.PrepareSearchAsync(applicationCache, protocol, [], routed.Artists,
            routed.Albums, searchSongs);

        if (albumLimit > 0 && routed.Albums.Count > 1 && effectivePolicy?.Preferences.ExplicitFilter != "CleanOnly")
            routed.Albums = await EnrichAlbumReleasesAsync(protocol, routed.Albums, plan.Candidates, answerBy);
        var albumsChecked = (long)clock.GetElapsedTime(searchStarted).TotalMilliseconds;
        var songs = await CollapseVerifiedSearchTracksAsync(
            routed.Songs.Where(song => effectivePolicy?.Includes(song) != false).ToArray(),
            trackLookups.Where(item => effectivePolicy?.Includes(item.Song) != false).ToArray(),
            playableOrder, providerOrder, effectivePolicy, protocol);
        // The answer doesn't wait for this: it only lets the covers load without a sign-in.
        _ = RememberShownCoversAsync(songs, routed.Albums);
        logger?.LogInformation("Search answered after {Milliseconds} ms with {Answered} of {Sources} sources; still working: {Pending}. " +
                "{Rows} rows merged at {MergedMilliseconds} ms (albums checked at {AlbumsChecked} ms)",
            answeredAt, answered.Count(done => done), searchTasks.Length,
            string.Join(", ", plan.Candidates.Where((_, index) => !answered[index]).Select(candidate => candidate.Provider.Id)),
            routed.Songs.Count + routed.Albums.Count + routed.Artists.Count, (long)clock.GetElapsedTime(searchStarted).TotalMilliseconds, albumsChecked);
        // Of rows that match equally well, one that plays by itself comes before one that has to be picked.
        var rowOrder = providerOrder.OrderBy(provider => !IsAutomaticProvider(NormalizeProvider(provider), effectivePolicy)).ToArray();
        (int Service, int Index) Place(string? provider, int index) => (ProviderPriority(rowOrder, provider), index);
        var reading = reader.Read();
        var order = new SearchAnswerOrder(reading);
        return new SearchResult
        {
            Incomplete = awaited.Any(index => !answered[index] || searchTasks[index].Result.Snapshot is not { Error: null }),
            Reading = reader.Empty ? null : reading,
            Songs = order.Songs(songs.DistinctBy(song => Key(song.ExternalProvider, song.ExternalId, song.Id), StringComparer.Ordinal),
                (song, index) => Place(FirstServiceOf(song, rowOrder), index)).Take(songLimit).ToList(),
            Albums = MusicAlbumReleases.Within(order.Albums(CleanAlbums(MusicAlbumReleases.Collapse(routed.Albums), effectivePolicy)
                .DistinctBy(album => Key(album.ExternalProvider, album.ExternalId, album.Id), StringComparer.Ordinal),
                (album, index) => Place(album.ExternalProvider, index)), albumLimit),
            Artists = order.Artists(routed.Artists.DistinctBy(artist => Key(artist.ExternalProvider, artist.ExternalId, artist.Id), StringComparer.Ordinal),
                (artist, index) => Place(artist.ExternalProvider, index)).Take(artistLimit).ToList()
        };
    }

    // Every service's rows in source order. Songs come only from services that can play them; Seen holds all of them.
    private (SearchResult Rows, List<(Song Song, TrackIdentityLookup Lookup)> Tracks, List<Song> Seen, SearchReader Reader) Gather(string query,
        IEnumerable<(ProviderRouteCandidate<IProviderMetadataCapability> Candidate, SearchSnapshot? Snapshot)> answers,
        HashSet<string> playableProviders)
    {
        var rows = new SearchResult();
        var tracks = new List<(Song Song, TrackIdentityLookup Lookup)>();
        var seen = new List<Song>();
        var reader = new SearchReader(query);
        foreach (var (candidate, snapshot) in answers)
        {
            if (snapshot == null) continue;
            var result = snapshot.Result;
            reader.Add(candidate.Provider.Id, SearchListing.Of(result));
            if (playableProviders.Contains(NormalizeProvider(candidate.Provider.Id)))
            {
                for (var index = 0; index < result.Songs.Count; index++)
                {
                    var song = result.Songs[index];
                    if (unplayableSongs?.Contains(song) == true) continue;
                    rows.Songs.Add(song);
                    tracks.Add((song, new TrackIdentityLookup(candidate.Context, snapshot.TrackIds[index])));
                }
            }
            rows.Albums.AddRange(result.Albums);
            rows.Artists.AddRange(result.Artists);
            seen.AddRange(result.Songs);
        }
        return (rows, tracks, seen, reader);
    }

    // Once every automatic source has answered, one still at work (a manual-only source answering from its cache, say) gets
    // a moment more, never longer.
    private async Task GiveOthersAMomentAsync(Task[] others, Task? answerBy, CancellationToken cancellationToken)
    {
        if (others.Length == 0 || answerBy?.IsCompleted == true) return;
        var waits = new List<Task> { Task.WhenAll(others), Task.Delay(ManualSourceMoment, clock, cancellationToken) };
        if (answerBy != null) waits.Add(answerBy);
        await Task.WhenAny(waits);
        cancellationToken.ThrowIfCancellationRequested();
    }

    // Apps wait for one whole answer, so it can't be held back for the slowest of many sources. Once the first window has
    // passed, any useful answer goes out; whatever arrives later still fills the cache for the next search.
    // An app's search (answerBy given) answers when answerBy ends, whatever has arrived by then; usefulAnswerArrived tells
    // it when the first useful answer is in, which a cold first search waits for.
    private async Task WaitForFirstAnswersAsync(IReadOnlyList<Task> work, Func<bool> hasUsefulAnswer, CacheSettings settings, CancellationToken cancellationToken,
        Func<bool>? hasEnough = null, Task? answerBy = null, Action? usefulAnswerArrived = null)
    {
        var latest = Task.Delay(settings.SearchBudget, clock, cancellationToken);
        var soon = settings.SearchFirstAnswer < settings.SearchBudget ? Task.Delay(settings.SearchFirstAnswer, clock, cancellationToken) : latest;
        while (!latest.IsCompleted && answerBy?.IsCompleted != true)
        {
            // Listed before the checks below, so a source finishing in between still wakes this loop.
            var pending = work.Where(task => !task.IsCompleted).Append(latest).ToArray();
            if (usefulAnswerArrived != null && hasUsefulAnswer()) usefulAnswerArrived();
            if (pending.Length == 1) break;
            if (soon.IsCompleted && hasUsefulAnswer() || hasEnough?.Invoke() == true) break;
            var wake = soon.IsCompleted ? pending : pending.Append(soon);
            await Task.WhenAny(answerBy == null ? wake : wake.Append(answerBy));
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<IReadOnlyList<Song>> CollapseVerifiedSearchTracksAsync(
        IReadOnlyList<Song> songs,
        IReadOnlyList<(Song Song, TrackIdentityLookup Lookup)> trackLookups,
        IReadOnlyList<string> providerOrder,
        IReadOnlyList<string> searchOrder,
        EffectiveProviderPolicySnapshot? policy,
        ProtocolExecutionContext protocol)
    {
        var cancellationToken = protocol.CancellationToken;
        var otherCopies = OtherCopiesOfServiceSongs(songs, searchOrder, policy);
        if (otherCopies.Count > 0)
        {
            songs = songs.Where(song => !otherCopies.Contains(song)).ToArray();
            trackLookups = trackLookups.Where(item => !otherCopies.Contains(item.Song)).ToArray();
        }
        var automaticSongs = songs.Where(song => IsAutomaticProvider(NormalizeProvider(song.ExternalProvider), policy)).ToArray();
        trackLookups = trackLookups.Where(item => IsAutomaticProvider(item.Lookup.ExternalId.ProviderId, policy)).ToArray();
        var known = new List<(Song Song, Guid Recording, string? PublicId)>();
        if (identities != null)
        {
            try
            {
                var resolved = await identities.ResolveManyAsync(
                    trackLookups.Select(item => item.Lookup).ToArray(), cancellationToken);
                known.AddRange(trackLookups.Select((entry, index) => (entry.Song, Identity: resolved[index]))
                    .Where(item => item.Identity?.Verification == ProviderIdentityVerification.Verified &&
                                   item.Identity.VerificationMethod is not (
                                       "automatic-suggestion" or
                                       ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
                                       ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod))
                    .Select(item => (item.Song, item.Identity!.CanonicalRecordingId, item.Identity.PublicId)));
                await AddKnownByIsrcAsync(protocol, trackLookups.Where((_, index) => resolved[index] == null)
                    .Select(item => item.Song).ToArray(), known);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                logger?.LogDebug("Verified search identity lookup failed; grouping only by ISRC");
            }
        }

        // One row per proven recording: a known song proves it, and so does the same ISRC from two different providers
        // in this response.
        var groupBySong = new Dictionary<Song, string>(ReferenceEqualityComparer.Instance);
        var groupByIsrc = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (song, recording, publicId) in known)
        {
            if (!string.IsNullOrWhiteSpace(publicId))
            {
                song.Id = publicId;
                song.CanonicalRecordingId = recording;
            }
            var group = $"recording:{recording:N}";
            groupBySong[song] = group;
            if (NormalizeIsrc(song.Isrc) is { } isrc) groupByIsrc.TryAdd(isrc, group);
        }
        foreach (var song in automaticSongs)
        {
            if (groupBySong.ContainsKey(song) || NormalizeIsrc(song.Isrc) is not { } isrc) continue;
            if (!groupByIsrc.TryGetValue(isrc, out var group))
            {
                group = $"isrc:{isrc}";
                groupByIsrc[isrc] = group;
            }
            groupBySong[song] = group;
        }

        var hidden = new HashSet<Song>(ReferenceEqualityComparer.Instance);
        var evidence = new Dictionary<Song, IReadOnlyList<Song>>(ReferenceEqualityComparer.Instance);
        foreach (var song in songs) song.SearchRoutes = SearchRoutes([song]);
        foreach (var group in automaticSongs.Where(groupBySong.ContainsKey).GroupBy(song => (
                     Identity: groupBySong[song], Version: SearchVersionKey(song),
                     Mixed: FuzzyMatcher.IsContinuousMixExcerpt(song.Title, song.Album))))
            // A shared ISRC proves one recording only when artist, title, version and length agree as well.
            foreach (var members in PartitionSearchTracks(group, (left, right) =>
                         group.Key.Identity.StartsWith("recording:", StringComparison.Ordinal)
                             ? SearchDurationsCompatible(left, right) &&
                                 (left.CanonicalRecordingId != null && left.CanonicalRecordingId == right.CanonicalRecordingId ||
                                  MusicSearchService.SameRecordingFacts(left, right, allowSparse: true))
                             : MusicSearchService.SameSearchRecording(left, right)))
            {
                var identity = known.FirstOrDefault(item => members.Any(song => ReferenceEquals(song, item.Song)));
                // A song nobody knew yet is named by the source listed first in the search order; which source plays it is
                // decided when it is played.
                var best = identity.Song == null ? members.OrderBy(song => ProviderPriority(searchOrder, song.ExternalProvider)).First()
                    : members.Any(song => !string.IsNullOrWhiteSpace(song.AlbumId)) ? ChooseDisplaySource(protocol, members, providerOrder)
                    : members.OrderBy(song => ProviderPriority(providerOrder, song.ExternalProvider)).First();
                if (!string.IsNullOrWhiteSpace(identity.PublicId))
                {
                    best.Id = identity.PublicId;
                    best.CanonicalRecordingId = identity.Recording;
                }
                // The album and single copies of one recording on one service are one row too.
                if (members.Count < 2) continue;
                best.SearchRoutes = SearchRoutes(members);
                evidence[best] = members;
                foreach (var song in members)
                    if (!ReferenceEquals(song, best)) hidden.Add(song);
            }
        var rows = CollapseMetadataSearchTracks(songs.Where(song => !hidden.Contains(song)).ToArray(),
            providerOrder, searchOrder, policy, protocol, evidence);
        KeepSearchCopies(protocol, rows, songs, policy);
        // A row of several copies stands where the best placed of them did, not where the copy it shows did: a hit is on many
        // albums, and the copy shown is often not the one its service lists first.
        var places = new Dictionary<ProviderExternalResourceId, (int Service, int Row)>();
        var own = new Dictionary<Song, (int Service, int Row)>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < songs.Count; index++)
        {
            own[songs[index]] = (ProviderPriority(searchOrder, songs[index].ExternalProvider), index);
            if (CopyTrack(songs[index]) is { } track) places.TryAdd(track, own[songs[index]]);
        }
        return rows.OrderBy(row => row.SearchRoutes.Where(places.ContainsKey).Select(track => places[track])
            .DefaultIfEmpty(own.GetValueOrDefault(row, (int.MaxValue, int.MaxValue))).Min()).ToArray();
    }

    // The service first in the order among those that have the song: one that shows another service's copy is no lesser match.
    private static string? FirstServiceOf(Song song, IReadOnlyList<string> order) => song.SearchRoutes.Select(track => track.ProviderId)
        .Append(song.ExternalProvider).MinBy(provider => ProviderPriority(order, provider));

    /// <summary>
    /// A copy no source link names yet is still a known song when its ISRC, artist, title, version and length say so.
    /// Playing it would join the two the same way, so search gives the known ID already, whichever source answered.
    /// </summary>
    private async Task AddKnownByIsrcAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> unlinked,
        List<(Song Song, Guid Recording, string? PublicId)> known)
    {
        var coded = unlinked.Select(song => (Song: song, Isrc: NormalizeIsrc(song.Isrc))).Where(item => item.Isrc != null).ToArray();
        if (coded.Length == 0 || identities == null) return;
        ILookup<string, Song>? stored;
        try
        {
            stored = await identities.GetStoredSongsByIsrcAsync(protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null),
                coded.Select(item => item.Isrc!).Distinct(StringComparer.Ordinal).ToArray(), protocol.CancellationToken);
        }
        catch (Exception) when (!protocol.CancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug("Known songs could not be looked up by ISRC");
            return;
        }
        if (stored == null) return;
        foreach (var (song, isrc) in coded)
        {
            if (stored[isrc!].FirstOrDefault(item => MusicSearchService.SameSearchRecording(item, song)) is not { CanonicalRecordingId: { } recording } match)
                continue;
            // Two rows of one answer never carry one ID: a copy that would stay a row of its own keeps its own.
            if (known.Any(item => item.Recording == recording &&
                    (!SearchDurationsCompatible(item.Song, song) || SearchVersionKey(item.Song) != SearchVersionKey(song)))) continue;
            known.Add((song, recording, match.Id));
        }
    }

    private static string? NormalizeIsrc(string? isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc)) return null;
        var normalized = new string(isrc.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return normalized.Length == 12 ? normalized : null;
    }

    private static int ProviderPriority(IReadOnlyList<string> order, string? provider)
    {
        for (var index = 0; index < order.Count; index++)
        {
            if (NormalizeProvider(order[index]) == NormalizeProvider(provider)) return index;
        }
        return int.MaxValue;
    }

    private static async Task<ProviderOutcome<ProviderPage<T>>?> TrySearchAsync<T>(
        Func<Task<ProviderOutcome<ProviderPage<T>>>> search,
        CancellationToken cancellationToken,
        bool enabled = true)
    {
        if (!enabled) return null;
        try
        {
            return await search();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<Song>> SearchPlayableSongsAsync(
        ProtocolExecutionContext protocol, string query, int limit) =>
        (await SearchSongsAsync(protocol, query, limit, ProviderRoutePurpose.ManualSelection)).Songs;

    public async Task<IReadOnlyList<Song>> SearchPlayableSongsWithinAsync(
        ProtocolExecutionContext protocol, string query, int limit, TimeSpan budget) =>
        (await SearchSongsAsync(protocol, query, limit, ProviderRoutePurpose.ManualSelection, budget)).Songs;

    public async Task<IReadOnlyList<Song>> SearchAutomaticSongsAsync(
        ProtocolExecutionContext protocol, string query, int limit) =>
        (await SearchSongsAsync(protocol, query, limit, ProviderRoutePurpose.Automatic)).Songs;

    // Matching runs over whole libraries and feeds, so its searches are background work: they give way to listeners when a
    // source pushes back, and their failures don't pause the source for listeners.
    public Task<MatchingSongSearchResult> SearchMatchingSongsAsync(
        ProtocolExecutionContext protocol, string query, int limit) =>
        SearchSongsAsync(protocol, query, limit, ProviderRoutePurpose.Automatic, background: true);

    private async Task<MatchingSongSearchResult> SearchSongsAsync(
        ProtocolExecutionContext protocol, string query, int limit, ProviderRoutePurpose purpose, TimeSpan? budget = null,
        bool background = false)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        limit = Math.Clamp(limit, 1, 200);
        var configuredProviderOrder = ResolveProviderOrder(ProviderCapabilityKind.Streaming)
            .Select(NormalizeProvider)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (configuredProviderOrder.Length == 0) return new([], []);

        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var effectivePolicy = await ResolveEffectivePolicyAsync(protocol);
        if (effectivePolicy != null)
        {
            configuredProviderOrder = ResolveProviderOrder(
                    ProviderCapabilityKind.Streaming,
                    effectivePolicy)
                .Select(NormalizeProvider)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        var providerOrder = await ResolvePlayableProviderOrderAsync(
            protocol, actor, configuredProviderOrder);
        if (purpose == ProviderRoutePurpose.Automatic)
            providerOrder = providerOrder.Where(item => IsAutomaticProvider(item, effectivePolicy)).ToArray();
        if (providerOrder.Count == 0) return new([], []);
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            protocol,
            actor,
            ProviderCapabilityKind.Metadata,
            "protocol-playable-track-search",
            providerIds: providerOrder,
            sourceTrackId: null,
            purpose: purpose));
        var (snapshots, incompleteProviders) = await SearchPlayableProvidersWithinBudgetAsync(
            plan.Candidates, query, limit, protocol.CancellationToken, budget, background);
        var songs = snapshots.SelectMany(snapshot => snapshot.Result.Songs)
            .Where(song => effectivePolicy?.Includes(song) != false)
            .Where(song => providerOrder.Contains(
                NormalizeProvider(song.ExternalProvider), StringComparer.Ordinal));
        // Matching needs every provider route so equivalent recordings remain available as fallbacks.
        return new(Merge(
            songs,
            limit,
            item => Key(item.ExternalProvider, item.ExternalId, item.Id),
            item => item.ExternalProvider,
            providerOrder), incompleteProviders);
    }

    private async Task<IReadOnlyList<string>> ResolvePlayableProviderOrderAsync(
        ProtocolExecutionContext protocol,
        ProviderActorContext actor,
        IReadOnlyList<string> configuredProviderOrder) =>
        await ResolvePlayableProviderOrderAsync(
            actor,
            configuredProviderOrder,
            protocol.CorrelationId,
            protocol.Deadline,
            protocol.CancellationToken);

    private async Task<IReadOnlyList<string>> ResolvePlayableProviderOrderAsync(
        ProviderActorContext actor,
        IReadOnlyList<string> configuredProviderOrder,
        string correlationId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        if (configuredProviderOrder.Count == 0) return [];
        if (actor.Kind == ProviderActorKind.PublicRead)
            return configuredProviderOrder.Where(IsPublicStreamingProvider).ToArray();
        var streaming = await router.PlanAsync<IProviderStreamingCapability>(Request(
            actor,
            ProviderCapabilityKind.Streaming,
            "protocol-playable-provider-check",
            configuredProviderOrder,
            sourceTrackId: null,
            correlationId: correlationId,
            deadline: deadline,
            cancellationToken: cancellationToken,
            purpose: ProviderRoutePurpose.ManualSelection));
        var allowed = streaming.Candidates.Select(item => item.Provider.Id)
            .Select(NormalizeProvider)
            .ToHashSet(StringComparer.Ordinal);
        return configuredProviderOrder.Where(allowed.Contains).ToArray();
    }

    public async Task<Song?> GetSongAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId)
    {
        var routedProviderId = NormalizeProvider(providerId);
        return await ShownAsync(await ReadSongAsync(protocol, routedProviderId, externalId), routedProviderId, externalId);
    }

    private async Task<Song?> ReadSongAsync(ProtocolExecutionContext protocol, string routedProviderId, string externalId)
    {
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if (routedProviderId != "allstarr" && policy?.IsEnabled(routedProviderId) == false)
            throw new UnauthorizedAccessException("That source is disabled for this listener.");
        await RefreshSongDetailAsync(protocol, routedProviderId, externalId);
        var stored = await GetStoredSongAsync(protocol, routedProviderId, externalId);
        if (stored != null && (NormalizeProvider(stored.ExternalProvider) == "allstarr" ||
            string.IsNullOrWhiteSpace(stored.Album) || !string.IsNullOrWhiteSpace(stored.AlbumId)))
            return stored;
        if (await PickedSongAsync(protocol, routedProviderId, externalId, policy) is { } picked)
            return stored ?? await ReadSongAsync(protocol, picked.ProviderId, picked.Value);
        if ((routedProviderId == "allstarr" || IsAutomaticProvider(routedProviderId, policy)) &&
            identities != null && await identities.ResolveRecordingAsync(
                protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null),
                $"ext-{routedProviderId}-song-{externalId}", protocol.CancellationToken) != null)
        {
            // Its sources are only asked for the album's id here. What is already known names the song without them, and an
            // app that is refused the song's facts never starts it, though another source may play it.
            try { return await GetKnownSongAsync(protocol, routedProviderId, externalId) ?? stored; }
            catch (Exception error) when (stored != null && !protocol.CancellationToken.IsCancellationRequested)
            {
                logger?.LogDebug("A {Provider} song is shown from what is known about it ({ErrorType})", routedProviderId, error.GetType().Name);
                return stored;
            }
        }
        if (stored != null) return stored;
        if (routedProviderId == "allstarr") return await GetKnownSongAsync(protocol, routedProviderId, externalId);
        var routed = await PlanExactAsync<IProviderMetadataCapability>(
            protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-get-track");
        if (routed.Candidate != null)
        {
            var id = new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Track, externalId);
            var song = await FullMetadataAsync<Song>(routed.Candidate.Context, ProviderResourceKind.Track, externalId, async execution =>
            {
                var outcome = await routed.Candidate.Implementation.GetTrackAsync(execution, new ProviderTrackLookupRequest(id));
                if (outcome.IsSuccess)
                    return await EnrichRelationshipsAsync(routed.Candidate with { Context = execution }, outcome.RequireValue());
                if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return null;
                ThrowRouteFailure(outcome.Error);
                return null;
            });
            if (song != null)
            {
                await ApplyKnownPublicIdsAsync(routed.Candidate.Context, [song], protocol, policy);
                return policy?.Includes(song) == false ? null : song;
            }
        }

        return await GetKnownSongAsync(protocol, routedProviderId, externalId);
    }

    public async Task<Song?> GetExactSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        (await ReadExactSongAsync(protocol, providerId, externalId)).Song;

    // The song from its service's own page now, or as it was last stored when the page can't be read.
    private async Task<(Song? Song, bool FromPage)> ReadExactSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        protocol.RequireActor();
        var provider = NormalizeProvider(providerId);
        var id = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, externalId);
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if (policy?.IsEnabled(provider) == false)
            throw new UnauthorizedAccessException("That source is disabled for this listener.");
        var routed = await PlanExactAsync<IProviderMetadataCapability>(protocol, provider,
            ProviderCapabilityKind.Metadata, "protocol-current-match-metadata");
        if (routed.Candidate is not { } candidate || NormalizeProvider(candidate.Context.ProviderId) != provider ||
            candidate.Context.Actor != protocol.RequireActor())
            return default;
        bool Matches(Song song) => !song.IsLocal && NormalizeProvider(song.ExternalProvider) == provider && song.ExternalId == id.Value;
        var cached = await ReadCachedSongAsync(candidate.Context.Actor, provider, id.Value, candidate.Context.Account);
        if (cached != null && (!Matches(cached) || policy?.Includes(cached) == false)) cached = null;
        try
        {
            var outcome = await candidate.Implementation.GetTrackAsync(candidate.Context, new(id));
            protocol.CancellationToken.ThrowIfCancellationRequested();
            if (!outcome.IsSuccess)
            {
                if (cached != null || outcome.Error!.Kind == ProviderErrorKind.NotFound) return (cached, false);
                ThrowRouteFailure(outcome.Error);
                return default;
            }
            var metadata = outcome.RequireValue();
            if (NormalizeProvider(metadata.Id.ProviderId) != provider || metadata.Id.Value != id.Value) return (cached, false);
            var song = Map(metadata);
            if (policy?.Includes(song) == false) return default;
            await CacheSongsAsync(candidate.Context, [song], true);
            return (song, true);
        }
        catch (Exception exception) when (cached != null && exception is not OperationCanceledException)
        {
            logger?.LogDebug(exception, "Current recording metadata was unavailable for {ProviderId}", provider);
            return (cached, false);
        }
    }

    public Task<Album?> GetAlbumAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        GetAlbumCoreAsync(protocol, providerId, externalId, false);

    private async Task<Album?> GetAlbumCoreAsync(ProtocolExecutionContext protocol, string providerId, string externalId, bool prefetch)
    {
        var routedProviderId = NormalizeProvider(providerId);
        (ProviderRouteCandidate<IProviderMetadataCapability>? Candidate, ProviderRoutePlan<IProviderMetadataCapability> Plan) routed;
        using (RequestTiming.Current?.Stage("resolve"))
            routed = await PlanExactAsync<IProviderMetadataCapability>(
                protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-get-album");
        if (routed.Candidate != null)
        {
            var id = new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Album, externalId);
            Album? album;
            using (RequestTiming.Current?.Stage("fetch"))
            {
                album = await FullMetadataAsync<Album>(routed.Candidate.Context, ProviderResourceKind.Album, externalId, async execution =>
                {
                    var outcome = await routed.Candidate.Implementation.GetAlbumAsync(execution, new ProviderAlbumLookupRequest(id));
                    if (outcome.IsSuccess) return Map(outcome.RequireValue());
                    if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return null;
                    ThrowRouteFailure(outcome.Error);
                    return null;
                }, prefetch);
            }
            if (album == null || prefetch) return album;
            using var matching = RequestTiming.Current?.Stage("match");
            var policy = await ResolveEffectivePolicyAsync(protocol);
            Music.ServiceAlbumReads.KeepAllowed(album, policy);
            await NameAlbumSongsAsync([album], songs => ApplyKnownPublicIdsAsync(routed.Candidate.Context, songs, protocol, policy));
            return album;
        }

        return null;
    }

    public async Task<Artist?> GetArtistAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId)
    {
        var routedProviderId = NormalizeProvider(providerId);
        (ProviderRouteCandidate<IProviderMetadataCapability>? Candidate, ProviderRoutePlan<IProviderMetadataCapability> Plan) routed;
        try
        {
            routed = await PlanExactAsync<IProviderMetadataCapability>(
                protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-get-artist");
        }
        catch (ProtocolProviderUnavailableException paused) when (!paused.Lasting)
        {
            if (await ReadWhilePausedAsync<Artist>(protocol, routedProviderId, ProviderResourceKind.Artist, externalId) is not { } stored) throw;
            await ArtistArtworkCache.PrepareSearchAsync(applicationCache, protocol, [], [stored]);
            return stored;
        }
        if (routed.Candidate != null)
        {
            var id = new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Artist, externalId);
            var artist = await FullMetadataAsync<Artist>(routed.Candidate.Context, ProviderResourceKind.Artist, externalId, async execution =>
            {
                var outcome = await routed.Candidate.Implementation.GetArtistAsync(execution, new ProviderArtistLookupRequest(id));
                if (outcome.IsSuccess) return Map(outcome.RequireValue());
                if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return null;
                ThrowRouteFailure(outcome.Error);
                return null;
            });
            if (artist != null)
                await ArtistArtworkCache.PrepareSearchAsync(applicationCache, protocol, [], [artist]);
            return artist;
        }

        return null;
    }

    public Task<List<Album>> GetArtistAlbumsAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        ArtistAlbumsAsync(protocol, providerId, externalId, null);

    public Task<List<Album>> GetArtistAlbumsAsync(ProtocolExecutionContext protocol, string providerId, string externalId, int limit) =>
        ArtistAlbumsAsync(protocol, providerId, externalId, Math.Clamp(limit, 1, 200));

    private async Task<List<Album>> ArtistAlbumsAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, int? limit)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        var routedProviderId = NormalizeProvider(providerId);
        if (protocol.IsReadOnly)
        {
            var known = MusicAlbumReleases.Collapse(await ReadKnownRelationshipsAsync<Album>(protocol, routedProviderId, externalId, "albums"));
            if (limit == null) return known;
            return CleanAlbums(known, await ResolveEffectivePolicyAsync(protocol)).Take(limit.Value).ToList();
        }
        var policy = await ResolveEffectivePolicyAsync(protocol);
        var listing = $"{externalId}:albums:{limit}:{policy?.Preferences.ExplicitFilter}";
        (ProviderRouteCandidate<IProviderMetadataCapability>? Candidate, ProviderRoutePlan<IProviderMetadataCapability> Plan) routed;
        try
        {
            routed = await PlanExactAsync<IProviderMetadataCapability>(
                protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-get-artist-albums");
        }
        catch (ProtocolProviderUnavailableException paused) when (!paused.Lasting)
        {
            if (await ReadWhilePausedAsync<List<Album>>(protocol, routedProviderId, ProviderResourceKind.Artist, listing) is not { } stored) throw;
            await NameAlbumSongsAsync(stored, songs => UseStoredPublicIdsAsync(protocol, routedProviderId, songs, policy));
            return CleanAlbums(MusicAlbumReleases.Collapse(stored), policy).ToList();
        }
        if (routed.Candidate != null)
        {
            var id = new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Artist, externalId);
            var albums = await FullMetadataAsync<List<Album>>(routed.Candidate.Context, ProviderResourceKind.Artist, listing, FetchAsync) ?? [];
            await NameAlbumSongsAsync(albums, songs => ApplyKnownPublicIdsAsync(routed.Candidate.Context, songs, protocol));
            await CacheResourcesAsync(routed.Candidate.Context, albums, []);
            if (limit == null) await CacheKnownRelationshipsAsync(protocol, routed.Candidate.Context, externalId, "albums", albums);
            return CleanAlbums(MusicAlbumReleases.Collapse(albums), policy).ToList();

            async Task<List<Album>?> FetchAsync(ProviderExecutionContext execution)
            {
                var albums = new List<Album>();
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                var pages = 0;
                do
                {
                    var outcome = await routed.Candidate.Implementation.GetArtistAlbumsAsync(
                        execution,
                        new ProviderArtistItemsRequest(id, new ProviderPageRequest(limit ?? 200, cursor)));
                    if (!outcome.IsSuccess)
                    {
                        if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return [];
                        if (outcome.Error.Kind is ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable)
                            return [];
                        ThrowRouteFailure(outcome.Error);
                    }
                    var page = outcome.RequireValue();
                    var mapped = page.Items.Select(Map).ToList();
                    if (limit is { } cap) mapped = mapped.Take(cap).ToList();
                    albums.AddRange(mapped);
                    cursor = page.NextCursor;
                    pages++;
                    // One page is enough unless clean-only removed every album; then at most two further pages.
                    var stop = limit != null && (CleanAlbums(albums, policy).Any() || pages >= 3 || cursor == null);
                    if (stop) break;
                    if (cursor != null && (seenCursors.Count >= 1_000 || !seenCursors.Add(cursor)))
                        throw new HttpRequestException("The provider repeated an artist-album page cursor.");
                } while (cursor != null);
                return albums;
            }
        }

        return [];
    }

    public async Task<List<Song>> GetSimilarSongsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int limit)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        var routedProviderId = NormalizeProvider(providerId);
        if (routedProviderId == "allstarr") return await GetSongsLikeRecordingAsync(protocol, externalId, limit);
        var routed = await PlanExactAsync<IProviderMetadataCapability>(
            protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-similar-tracks");
        if (routed.Candidate == null) return [];
        return await ReadSimilarSongsAsync(protocol, routed.Candidate, new(routedProviderId, ProviderResourceKind.Track, externalId), limit);
    }

    // Allstarr's own id stands for a recording that several services can have. The first of them with songs like it answers.
    private async Task<List<Song>> GetSongsLikeRecordingAsync(ProtocolExecutionContext protocol, string externalId, int limit)
    {
        if (identities == null) return [];
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var recording = await identities.ResolveRecordingAsync(actor, $"ext-allstarr-song-{externalId}", protocol.CancellationToken);
        if (recording == null) return [];
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(protocol, actor, ProviderCapabilityKind.Metadata,
            "protocol-metadata-similar-tracks", ResolveProviderOrder(ProviderCapabilityKind.Metadata, await ResolveEffectivePolicyAsync(protocol)),
            new("allstarr", ProviderResourceKind.Track, recording.Id.ToString("D"))));
        foreach (var candidate in plan.Candidates)
            if (candidate.TrackId is { } track && await ReadSimilarSongsAsync(protocol, candidate, track, limit) is { Count: > 0 } found)
                return found;
        return [];
    }

    private async Task<List<Song>> ReadSimilarSongsAsync(ProtocolExecutionContext protocol,
        ProviderRouteCandidate<IProviderMetadataCapability> candidate, ProviderExternalResourceId track, int limit)
    {
        var outcome = await candidate.Implementation.GetSimilarTracksAsync(candidate.Context,
            new ProviderSimilarTracksRequest(track, Math.Clamp(limit, 1, 200)));
        if (!outcome.IsSuccess) return [];
        var tracks = outcome.RequireValue().Items.Select(Map).ToList();
        var policy = await ResolveEffectivePolicyAsync(protocol);
        await ApplyKnownPublicIdsAsync(candidate.Context, tracks, protocol);
        return tracks.Where(song => policy?.Includes(song) != false).ToList();
    }

    public async Task<List<Artist>> GetSimilarArtistsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int limit)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        var routedProviderId = NormalizeProvider(providerId);
        if (protocol.IsReadOnly)
            return (await ReadKnownRelationshipsAsync<Artist>(protocol, routedProviderId, externalId, "similar"))
                .Take(Math.Max(0, limit)).ToList();
        var routed = await PlanExactAsync<IProviderMetadataCapability>(
            protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-similar-artists");
        if (routed.Candidate == null) return [];
        var outcome = await routed.Candidate.Implementation.GetSimilarArtistsAsync(
            routed.Candidate.Context,
            new ProviderSimilarArtistsRequest(
                new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Artist, externalId),
                Math.Clamp(limit, 1, 200)));
        if (!outcome.IsSuccess) return [];
        var artists = outcome.RequireValue().Items.Select(Map).ToList();
        await CacheKnownRelationshipsAsync(protocol, routed.Candidate.Context, externalId, "similar", artists);
        return artists;
    }

    public Task<List<Song>> GetArtistTracksAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        ArtistTracksAsync(protocol, providerId, externalId, null);

    public Task<List<Song>> GetArtistTracksAsync(ProtocolExecutionContext protocol, string providerId, string externalId, int limit) =>
        ArtistTracksAsync(protocol, providerId, externalId, Math.Clamp(limit, 1, 200));

    private async Task<List<Song>> ArtistTracksAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, int? limit)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        var routedProviderId = NormalizeProvider(providerId);
        if (protocol.IsReadOnly)
        {
            var known = await ReadKnownRelationshipsAsync<Song>(protocol, routedProviderId, externalId, "tracks");
            var currentPolicy = await ResolveEffectivePolicyAsync(protocol);
            return known.Where(song => currentPolicy?.Includes(song) != false).Take(limit ?? int.MaxValue).ToList();
        }
        (ProviderRouteCandidate<IProviderMetadataCapability>? Candidate, ProviderRoutePlan<IProviderMetadataCapability> Plan) routed;
        try
        {
            routed = await PlanExactAsync<IProviderMetadataCapability>(
                protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-get-artist-tracks");
        }
        catch (ProtocolProviderUnavailableException paused) when (!paused.Lasting)
        {
            if (await ReadWhilePausedAsync<List<Song>>(protocol, routedProviderId, ProviderResourceKind.Artist,
                    $"{externalId}:tracks:{limit}") is not { } stored) throw;
            var currentPolicy = await ResolveEffectivePolicyAsync(protocol);
            await UseStoredPublicIdsAsync(protocol, routedProviderId, stored, currentPolicy);
            return stored.Where(song => currentPolicy?.Includes(song) != false).ToList();
        }
        if (routed.Candidate != null)
        {
            var id = new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Artist, externalId);
            var tracks = await FullMetadataAsync<List<Song>>(routed.Candidate.Context, ProviderResourceKind.Artist,
                $"{externalId}:tracks:{limit}", FetchAsync) ?? [];
            var policy = await ResolveEffectivePolicyAsync(protocol);
            await ApplyKnownPublicIdsAsync(routed.Candidate.Context, tracks, protocol);
            if (limit == null) await CacheKnownRelationshipsAsync(protocol, routed.Candidate.Context, externalId, "tracks", tracks);
            return tracks.Where(song => policy?.Includes(song) != false).ToList();

            async Task<List<Song>?> FetchAsync(ProviderExecutionContext execution)
            {
                var tracks = new List<Song>();
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                do
                {
                    var outcome = await routed.Candidate.Implementation.GetArtistTracksAsync(
                        execution,
                        new ProviderArtistItemsRequest(id, new ProviderPageRequest(limit is { } count ? count - tracks.Count : 200, cursor)));
                    if (!outcome.IsSuccess)
                    {
                        if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return [];
                        if (outcome.Error.Kind is ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable)
                            return [];
                        ThrowRouteFailure(outcome.Error);
                    }
                    var page = outcome.RequireValue();
                    tracks.AddRange(page.Items.Take(limit is { } remaining ? remaining - tracks.Count : int.MaxValue).Select(Map));
                    cursor = page.NextCursor;
                    if (tracks.Count >= limit) break;
                    if (cursor != null && (seenCursors.Count >= 1_000 || !seenCursors.Add(cursor)))
                        throw new HttpRequestException("The provider repeated an artist-track page cursor.");
                } while (cursor != null);
                return tracks;
            }
        }

        return [];
    }

    private static bool CanDeliverCached(ProtocolExecutionContext protocol, ProtocolProviderStream stream) =>
        protocol.AudioDelivery is not { } delivery || delivery.Evaluate(stream.Lease.Media).Supported ||
        ProviderAudioTranscoder.Plan(delivery, stream.Lease.Media) != null;

    private async Task<double?> ExpectedPlaybackDurationAsync(ProviderExecutionContext execution, ProviderExternalResourceId track,
        ProviderExternalResourceId? requestedRecording = null)
    {
        if (applicationCache?.IsEnabled == true)
        {
            var song = await ReadPlaybackMetadataAsync(execution, track);
            PlaybackStartTimings.Current?.Catalog(song);
            var seconds = song?.PreciseDuration?.TotalSeconds ?? song?.Duration;
            if (seconds is > 0) return seconds;
        }
        if (identities != null && requestedRecording != null)
        {
            try
            {
                var recording = await identities.GetRecordingAvailabilityAsync(execution, ProtocolItemId(requestedRecording), execution.CancellationToken);
                if (recording?.DurationMilliseconds is > 0) return recording.DurationMilliseconds.Value / 1000d;
            }
            catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested)
            { logger?.LogDebug("The recording timeline is unavailable ({ErrorType})", error.GetType().Name); }
        }
        return null;
    }

    private async Task<Song?> ReadPlaybackMetadataAsync(ProviderExecutionContext execution, ProviderExternalResourceId track) =>
        await ReadCachedSongAsync(execution.Actor, track.ProviderId, track.Value, execution.Account) ??
        (execution.Account != null && IsPublicMetadataProvider(track.ProviderId)
            ? await ReadCachedSongAsync(execution.Actor, track.ProviderId, track.Value) : null);

    private ProtocolExecutionOptions Timeouts
    {
        get
        {
            var options = new ProtocolExecutionOptions();
            configuration?.GetSection(ProtocolExecutionOptions.SectionName).Bind(options);
            return options;
        }
    }

    private async Task<(ProviderRouteCandidate<TCapability>? Candidate, ProviderRoutePlan<TCapability> Plan)>
        PlanExactAsync<TCapability>(
            ProtocolExecutionContext protocol,
            string providerId,
            ProviderCapabilityKind capability,
            string operationId,
            ProviderExternalResourceId? sourceTrackId = null,
            ProviderAudioQuality quality = ProviderAudioQuality.Any,
            IReadOnlyList<ProviderAccountScope>? allowedAccountScopes = null)
        where TCapability : class, IProviderCapability
    {
        ArgumentNullException.ThrowIfNull(protocol);
        var plan = await router.PlanAsync<TCapability>(Request(
            protocol,
            protocol.Actor ?? (capability == ProviderCapabilityKind.Metadata && IsPublicMetadataProvider(providerId) &&
                ResolveProviderOrder(capability).Contains(providerId)
                ? new ProviderActorContext(ProviderActorKind.PublicRead, null)
                : protocol.RequireActor()),
            capability,
            operationId,
            [providerId],
            sourceTrackId,
            quality, allowedAccountScopes: allowedAccountScopes,
            purpose: protocol.RefreshLyrics && capability == ProviderCapabilityKind.Lyrics
                ? ProviderRoutePurpose.Automatic : ProviderRoutePurpose.ManualSelection));
        var candidate = plan.Candidates.SingleOrDefault();
        if (candidate == null && plan.Decision.Candidates.Any(item =>
                item.ProviderId.Equals(providerId, StringComparison.Ordinal) &&
                item.ReasonCode != "capability-unavailable"))
        {
            ThrowRejectedRoute(plan.Decision.Candidates.First(item => item.ProviderId == providerId), capability: capability);
        }
        return (candidate, plan);
    }

    private bool IsPublicMetadataProvider(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;
        return registry.FindByCapability(ProviderCapabilityKind.Metadata, includeNonOperational: true)
            .Any(descriptor => descriptor.Id.Equals(NormalizeProvider(providerId), StringComparison.Ordinal) &&
                               (descriptor.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Metadata).AccountRequirement == ProviderAccountRequirement.None ||
                                descriptor.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Metadata).SupportsPublicRead));
    }

    private bool IsPublicStreamingProvider(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;
        return registry.FindByCapability(ProviderCapabilityKind.Streaming)
            .Any(descriptor => descriptor.Id.Equals(NormalizeProvider(providerId), StringComparison.Ordinal) &&
                               descriptor.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Streaming)
                                   .AccountRequirement == ProviderAccountRequirement.None);
    }

    private bool IsAutomaticProvider(string providerId, EffectiveProviderPolicySnapshot? policy) =>
        policy?.IsAutomatic(providerId) ??
        (!registry.TryGet(providerId, out var provider) || provider!.DefaultUseMode == ProviderUseMode.Automatic);

    private IReadOnlyList<string> ResolveProviderOrder(
        ProviderCapabilityKind capability,
        EffectiveProviderPolicySnapshot? effectivePolicy = null)
    {
        var definition = ProviderOrderPolicyCatalog.Find(capability);
        if (definition == null) return [];
        var availableProviders = registry.FindByCapability(capability, includeNonOperational: true)
            .Select(provider => NormalizeProvider(provider.Id))
            .Concat(capability == ProviderCapabilityKind.Lyrics ? ["backend", "kept"] : Array.Empty<string>())
            .ToArray();
        if (effectivePolicy != null)
        {
            return effectivePolicy.ApplyProviderAvailability(capability, availableProviders);
        }
        var configured = (configuration?[definition.SettingKey] ??
                          configuration?[definition.BootstrapKey] ??
                          definition.DefaultValue)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var disabled = (configuration?["Providers:Disabled"] ??
                        configuration?["MULTI_PROVIDER_DISABLED_PROVIDERS"] ??
                        string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeProvider)
            .ToImmutableHashSet(StringComparer.Ordinal);
        var ordered = ProviderOrderPolicyCatalog.NormalizeOrder(capability, configured)
            .Where(providerId => !disabled.Contains(providerId))
            .Where(providerId => availableProviders.Contains(providerId, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        ordered.AddRange(availableProviders
            .Where(providerId => !disabled.Contains(providerId) &&
                                 !ordered.Contains(providerId, StringComparer.Ordinal))
            .OrderBy(providerId => providerId == "monochrome")
            .ThenBy(providerId => providerId, StringComparer.Ordinal));
        return ordered;
    }

    private static ProviderRouteRequest Request(
        ProtocolExecutionContext protocol,
        ProviderActorContext actor,
        ProviderCapabilityKind capability,
        string operationId,
        IEnumerable<string> providerIds,
        ProviderExternalResourceId? sourceTrackId,
        ProviderAudioQuality quality = ProviderAudioQuality.Any,
        bool allowFallback = false,
        bool allowManagedDownloads = false,
        string? idempotencyKey = null,
        IReadOnlyList<ProviderAccountScope>? allowedAccountScopes = null,
        ProviderRoutePurpose purpose = ProviderRoutePurpose.Automatic) => Request(
        actor,
        capability,
        operationId,
        providerIds,
        sourceTrackId,
        quality,
        allowFallback,
        allowManagedDownloads,
        idempotencyKey,
        protocol.CorrelationId,
        protocol.Deadline,
        protocol.CancellationToken,
        allowedAccountScopes,
        purpose);

    private static ProviderRouteRequest Request(
        ProviderActorContext actor,
        ProviderCapabilityKind capability,
        string operationId,
        IEnumerable<string> providerIds,
        ProviderExternalResourceId? sourceTrackId,
        ProviderAudioQuality quality = ProviderAudioQuality.Any,
        bool allowFallback = false,
        bool allowManagedDownloads = false,
        string? idempotencyKey = null,
        string correlationId = "provider-route",
        DateTimeOffset deadline = default,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ProviderAccountScope>? allowedAccountScopes = null,
        ProviderRoutePurpose purpose = ProviderRoutePurpose.Automatic) => new(
        capability,
        actor,
        new ProviderExecutionPolicy(
            new ProviderQualityPolicy(ProviderAudioQuality.Any, quality == ProviderAudioQuality.Any
                ? ProviderAudioQuality.HighResolution
                : quality, allowTranscode: true),
            ProviderExplicitContentPolicy.Allow,
            allowFallback,
            allowSharedAccount: actor.Kind != ProviderActorKind.PublicRead,
            allowManagedDownloads,
            providerIds),
        operationId,
        correlationId,
        deadline,
        providerIds,
        providerStates: providerIds.Select(id => new ProviderRouteProviderState(
            id,
            availableQualities:
            [
                ProviderAudioQuality.Any,
                ProviderAudioQuality.DataSaver,
                ProviderAudioQuality.Lossy,
                ProviderAudioQuality.Lossless,
                ProviderAudioQuality.HighResolution
            ], allowedAccountScopes: allowedAccountScopes)),
        sourceTrackId: sourceTrackId,
        idempotencyKey: idempotencyKey,
        cancellationToken: cancellationToken,
        purpose: purpose);

    // Refusals that mean this listener may not use the source or the song at all; any other refusal of a song to play
    // means no source can play it right now (its account is off or missing, the source is turned off or unwell).
    private static readonly HashSet<string> ListenerDenials = new(StringComparer.Ordinal)
    {
        "account-personal-to-another-listener", "account-not-authorized", "account-scope-denied", "public-read-not-allowed",
        "execution-policy-denied", "provider-not-allowed", "provider-terms-denied", "explicit-content-denied",
        "explicit-state-unknown"
    };

    internal static readonly TimeSpan TransientRetryAfter = TimeSpan.FromSeconds(15);

    private void ThrowRejectedRoute(ProviderRouteCandidateDecision rejection, bool quiet = false, bool playback = false,
        ProviderCapabilityKind capability = ProviderCapabilityKind.Streaming)
    {
        PlaybackStartTimings.Current?.Refuse(rejection.ReasonCode);
        if (rejection.ProviderId == ProviderIds.AppleMusicKit &&
            rejection.ReasonCode is "account-personal-to-another-listener" or "account-scope-denied")
            throw new ProtocolProviderAccountAccessException();
        if (rejection.ReasonCode == ProviderError.AppleDownloadGatewayUpdateRequired().Code)
        {
            if (!quiet) logger?.LogWarning("Apple download gateway needs an update ({Provider})", rejection.ProviderId);
            throw new ProtocolProviderUnavailableException(ProviderError.AppleDownloadGatewayUpdateRequired());
        }
        if (rejection.ReasonCode == ProviderError.AppleDownloadSignInRequired().Code ||
            rejection.ProviderId == ProviderIds.AppleMusicKit && rejection.ReasonCode == "account-required")
        {
            // Without any Apple account, Apple downloads were never set up: that is no warning, only a note for debugging.
            var setUp = rejection.ReasonCode == ProviderError.AppleDownloadSignInRequired().Code;
            if (!quiet) logger?.Log(setUp ? LogLevel.Warning : LogLevel.Debug, "Apple download needs sign-in ({Provider})", rejection.ProviderId);
            throw new ProtocolProviderUnavailableException(ProviderError.AppleDownloadSignInRequired());
        }
        // These clear by themselves, so an app is told when to ask again; a source that is off or has no account isn't.
        // A paused source says how long its pause has left, so an app doesn't come back again and again within it.
        if (rejection.ReasonCode is "health-degraded" or "health-unavailable" or "health-unauthorized" or
            "circuit-open" or "sidecar-not-ready" or "rate-limit-budget-exhausted")
            throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.CapabilityUnavailable,
                rejection.ReasonCode == "circuit-open" && outcomes?.GetPauseRemaining(rejection.ProviderId, rejection.ProviderAccountId,
                    capability) is { } remaining && remaining > TransientRetryAfter ? remaining : TransientRetryAfter));
        if (playback && !ListenerDenials.Contains(rejection.ReasonCode))
            throw new ProtocolProviderUnavailableException(ProviderError.NoPlayableSource());
        throw new UnauthorizedAccessException("The provider route is not available to this user.");
    }

    private static void ThrowRouteFailure(ProviderError error)
    {
        PlaybackStartTimings.Current?.Refuse(error.Code);
        throw RouteFailure(error);
    }

    private static Exception RouteFailure(ProviderError error) => error switch
    {
        { Code: LocalCapacityException.Code } => new LocalCapacityException(),
        { Code: ProviderError.StreamFileChangedCode } => new ProtocolProviderUnavailableException(error),
        { Code: "stream-range-unavailable" } => new HttpRequestException(error.SafeMessage, null,
            HttpStatusCode.RequestedRangeNotSatisfiable),
        { Code: "audio-profile-unavailable" } => new ProviderAudioProfileException(error.SafeMessage),
        { Code: "apple-download-sign-in-required" } => new ProtocolProviderUnavailableException(error),
        // A source that paused itself for a known wait (its sign-in needs verifying again, say) answers 503 with that
        // wait, so an app skips the song now and asks again later instead of reading a 502 as a broken server.
        { Kind: ProviderErrorKind.CapabilityUnavailable, RetryAfter: not null } => new ProtocolProviderUnavailableException(error),
        _ => error.Kind switch
        {
            ProviderErrorKind.NotFound => new FileNotFoundException(error.SafeMessage),
            ProviderErrorKind.Unauthorized or ProviderErrorKind.Forbidden or
                ProviderErrorKind.AccountNeedsConfiguration or ProviderErrorKind.AccountNeedsReauthentication =>
                new UnauthorizedAccessException(error.SafeMessage),
            ProviderErrorKind.Canceled => new OperationCanceledException(error.SafeMessage),
            ProviderErrorKind.RateLimited => new HttpRequestException(error.SafeMessage, null,
                System.Net.HttpStatusCode.TooManyRequests),
            ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable =>
                new NotSupportedException(error.SafeMessage),
            _ => new HttpRequestException(error.SafeMessage)
        }
    };

    private List<T> Merge<T>(
        IEnumerable<T> routed,
        int limit,
        Func<T, string> key,
        Func<T, string?> provider,
        IReadOnlyList<string>? preferredOrder = null)
    {
        var items = routed
            .DistinctBy(key, StringComparer.Ordinal)
            .ToList();
        var preferred = preferredOrder?
            .Select(NormalizeProvider)
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? (configuration?["Providers:MetadataOrder"] ??
                          configuration?["MULTI_PROVIDER_METADATA_ORDER"] ??
                          "apple-download,deezer,qobuz")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeProvider)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var groups = items
            .GroupBy(item => NormalizeProvider(provider(item)), StringComparer.Ordinal)
            .OrderBy(group =>
            {
                var index = preferred.IndexOf(group.Key);
                return index < 0 ? int.MaxValue : index;
            })
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new Queue<T>(group))
            .ToList();
        var merged = new List<T>();
        while (merged.Count < Math.Max(0, limit) && groups.Any(group => group.Count > 0))
        {
            foreach (var group in groups)
            {
                if (group.Count > 0 && merged.Count < limit)
                {
                    merged.Add(group.Dequeue());
                }
            }
        }
        return merged;
    }

    private static string NormalizeProvider(string? provider) => provider?.ToLowerInvariant() switch
    {
        ProviderIds.AppleMusicLegacy or ProviderIds.AppleDownload => ProviderIds.AppleMusicKit,
        null or "" => "unknown",
        var value => value
    };

    private static string Key(string? providerId, string? externalId, string fallback) =>
        !string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(externalId)
            ? $"{providerId}:{externalId}"
            : fallback;
}
