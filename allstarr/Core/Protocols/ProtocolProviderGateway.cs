using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Providers;
using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using System.Net;
using System.Diagnostics;
using allstarr.Core.Health;
using allstarr.Core.Music;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Immutable;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Core.Downloads;
using allstarr.Core.ManagedFiles;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Settings;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Protocols;

public sealed record MatchingSongSearchResult(
    IReadOnlyList<Song> Songs,
    IReadOnlyList<string> IncompleteProviderIds);

/// <summary>
/// The provider boundary used by protocol adapters for synthesized resources.
/// Native backend resources never enter this gateway and remain transparent relays.
/// </summary>
public interface IProtocolProviderGateway
{
    IReadOnlyList<string> GetProviderOrder(ProviderCapabilityKind capability);

    Task<IReadOnlyList<string>> GetPlayableProviderOrderAsync(
        ProviderActorContext actor,
        CancellationToken cancellationToken = default);

    Task<SearchResult> SearchAsync(
        ProtocolExecutionContext protocol,
        string query,
        int songLimit,
        int albumLimit,
        int artistLimit,
        string? providerId = null);

    Task<IReadOnlyList<string>> StreamSearchAsync(ProtocolExecutionContext protocol, string query, int limit,
        bool songs, bool albums, bool artists, bool playlists,
        Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> writeBatch,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Song>> SearchPlayableSongsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    /// <summary>Playable songs from the services that answer within the budget; slower services are left out.</summary>
    Task<IReadOnlyList<Song>> SearchPlayableSongsWithinAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit,
        TimeSpan budget) => SearchPlayableSongsAsync(protocol, query, limit);

    Task<IReadOnlyList<Song>> SearchAutomaticSongsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    Task<MatchingSongSearchResult> SearchMatchingSongsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    Task<ProviderOutcome<IReadOnlyList<Song>>> SearchAutomaticProviderSongsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string query,
        int limit);

    Task<Song?> GetSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    Task<Song?> GetExactSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    Task<bool> CanPlaySongAsync(ProtocolExecutionContext protocol, Song song);

    /// <summary>
    /// The songs search would list for this listener: library songs, and service songs from a source that can stream
    /// to them now. Lists built from a service's catalog use it so they never offer a song nothing available can play.
    /// </summary>
    Task<IReadOnlyList<Song>> ListPlayableSongsAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs) =>
        Task.FromResult(songs);

    /// <summary>Gives album songs read earlier the ids they go by now, as a read of their album would. They keep their place on it.</summary>
    Task UseKnownSongIdsAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs) => Task.CompletedTask;

    Task<Song?> GetStoredSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<Song?>(null);

    Task<string?> GetStoredSongArtworkAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<string?>(null);

    Task<string?> GetStoredAlbumArtworkAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<string?>(null);

    Task<Album?> GetStoredAlbumAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<Album?>(null);

    Task<Artist?> GetStoredArtistAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<Artist?>(null);

    Task RememberTrackAsync(ProtocolExecutionContext protocol, string itemId);

    /// <summary>
    /// Remembers what a song is, from what its listing showed or from its source's own page, so a song that never played can
    /// be named and matched. False when neither says.
    /// </summary>
    Task<bool> NameSongAsync(ProtocolExecutionContext protocol, string itemId) => Task.FromResult(false);

    /// <summary>Remembers a song a mix lists, as <see cref="RememberTrackAsync"/> does, without the mix waiting for it.</summary>
    void RememberListedTrack(ProtocolExecutionContext protocol, string itemId) { }

    /// <summary>
    /// Joins the services' copies of an album's songs, each list being one song's, so every copy names the same recording
    /// before anyone plays it. The album's page doesn't wait for it.
    /// </summary>
    void RememberAlbumCopies(ProtocolExecutionContext protocol, IReadOnlyList<IReadOnlyList<Song>> songs) { }

    Task<CanonicalRecordingIdentity?> ResolveRecordingOnlySongAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<CanonicalRecordingIdentity?>(null);

    Task<Song?> GetPublicSongAsync(string providerId, string externalId, CancellationToken cancellationToken = default);

    Task<Album?> GetAlbumAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    /// <summary>
    /// The sources service albums are read from automatically, in the listener's search order, including those that are
    /// cooling down after failures.
    /// </summary>
    Task<IReadOnlyList<ProtocolAlbumSource>> GetAlbumSourcesAsync(ProtocolExecutionContext protocol) =>
        Task.FromResult<IReadOnlyList<ProtocolAlbumSource>>([]);

    Task<Artist?> GetArtistAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    // storedOnly answers from stored covers alone, for any source; storedRecordingOnly does so only for recordings.
    Task<Uri?> GetPublicArtworkUriAsync(
        string providerId,
        ProviderResourceKind resourceKind,
        string externalId,
        CancellationToken cancellationToken = default,
        bool storedRecordingOnly = false,
        bool storedOnly = false);

    Task<List<Album>> GetArtistAlbumsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    async Task<List<Album>> GetArtistAlbumsAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, int limit) =>
        (await GetArtistAlbumsAsync(protocol, providerId, externalId)).Take(Math.Clamp(limit, 1, 200)).ToList();

    Task<List<Song>> GetArtistTracksAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    async Task<List<Song>> GetArtistTracksAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, int limit) =>
        (await GetArtistTracksAsync(protocol, providerId, externalId)).Take(limit).ToList();

    Task<List<Song>> GetSimilarSongsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int limit) => Task.FromResult(new List<Song>());

    Task<List<Artist>> GetSimilarArtistsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int limit) => Task.FromResult(new List<Artist>());

    Task<List<ExternalPlaylist>> SearchPlaylistsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    Task<ExternalPlaylist?> GetPlaylistAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    Task<ProviderPlaylistArtwork?> ResolvePlaylistArtworkAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int maximumBytes) => Task.FromResult<ProviderPlaylistArtwork?>(null);

    /// <summary>The cover in a service song's own file, for a song that has no other cover to show.</summary>
    Task<ProviderTrackCover?> ReadSongFileCoverAsync(
        string providerId,
        string externalId,
        int maximumBytes,
        CancellationToken cancellationToken = default) => Task.FromResult<ProviderTrackCover?>(null);

    Task<List<Song>> GetPlaylistTracksAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    Task<string?> GetStreamingProviderAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<string?>(null);

    Task<ProtocolProviderStream?> OpenStreamAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderAudioQuality quality,
        string? rangeHeader,
        bool headOnly = false);

    Task<ProviderLyricsResult?> GetRecordingLyricsAsync(
        ProtocolExecutionContext protocol, string providerId, Guid recordingId,
        ProviderLyricsFormat? preferredFormat = null, string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null, string? albumTitle = null, int? durationSeconds = null,
        bool householdOnly = false, string? isrc = null);

    Task<ProviderLyricsResult?> GetHouseholdLyricsAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId,
        ProviderLyricsFormat? preferredFormat = null, string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null, string? albumTitle = null, int? durationSeconds = null, string? isrc = null);

    Task<ProviderLyricsResult?> GetLyricsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderLyricsFormat? preferredFormat = null,
        string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null,
        string? albumTitle = null,
        int? durationSeconds = null,
        string? isrc = null);
}

public sealed class ProtocolProviderAccountAccessException()
    : UnauthorizedAccessException("This song plays from another listener's Apple Music account. Ask an administrator to share it.");

public sealed class ProtocolProviderUnavailableException(ProviderError error)
    : HttpRequestException(error.SafeMessage, null, HttpStatusCode.ServiceUnavailable)
{
    /// <summary>When the cause clears by itself (a source that is unwell or rate limited), how long to wait first.</summary>
    public TimeSpan? RetryAfter => error.RetryAfter;

    /// <summary>Tells the app when to ask again, when that is known.</summary>
    internal void MarkResponse(HttpResponse response)
    {
        if (RetryAfter is { } wait)
            response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The song can't play until someone changes a setting: no source may play it (each is off, manual-only or has no
    /// account), or Apple needs a sign-in or a gateway update. Asking again soon won't help, so apps can skip it.
    /// </summary>
    public bool Lasting => error.Code is "no-playable-source" || error.Code == ProviderError.AppleDownloadSignInRequired().Code ||
        error.Code == ProviderError.AppleDownloadGatewayUpdateRequired().Code;
}

public sealed record ProtocolProviderStream(
    HttpResponseMessage Response,
    ProviderStreamLease Lease,
    string ServingProviderId,
    string? ServingExternalId = null,
    Guid? ServingAccountId = null,
    bool IsCached = false,
    ProviderAudioQuality EffectiveQuality = ProviderAudioQuality.Any,
    string SelectionReason = "provider-priority",
    long? ServingAccountRevision = null)
{
    internal object ObservationToken { get; } = new();
    internal PlaybackFileFacts FileFacts { get; init; } = new();
    internal Func<CancellationToken, Task<HttpResponseMessage>>? OpenOriginalResponseAsync { get; init; }
    public Guid? ServingManagedFileId { get; init; }
    internal string? StoredFilePath { get; init; }
}

internal sealed class PlaybackFileFacts
{
    internal Song? Catalog { get; init; }
    internal Func<TrackMediaFacts, CancellationToken, Task>? RecordAsync { get; set; }
    internal TrackMediaFacts? Measured { get; set; }
    internal double? ExpectedDurationSeconds { get; set; }
    internal bool DurationIsDerived { get; set; }
    internal Action? SourceFailed { get; set; }
    internal bool Failed { get; set; }
    /// <summary>
    /// The length of the file the listener was sent, as its source declared it. Unlike <see cref="Size"/> it never
    /// comes from what was stored about the song before, so it can prove that a later request reads the same file.
    /// </summary>
    internal long? DeliveredSize { get; set; }
    private long size = -1;
    public long? Size
    {
        get { var value = Interlocked.Read(ref size); return value < 0 ? null : value; }
        set => Interlocked.Exchange(ref size, value ?? -1);
    }
    public ProviderMediaFormat? Media { get; set; }
}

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
    private const string StreamingClientName = "ProtocolProviderStreaming";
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

        var routed = new SearchResult();
        var trackLookups = new List<(Song Song, TrackIdentityLookup Lookup)>();
        var settings = SearchSettings;
        var clock = timeProvider ?? TimeProvider.System;
        var searchStarted = clock.GetTimestamp();
        var searchBudget = settings.SearchBudget;
        var searchTasks = plan.Candidates.Select(async candidate =>
        {
            var snapshot = await SearchProviderWithinWindowAsync(
                candidate, query, fetchLimit, songLimit > 0, albumLimit > 0, artistLimit > 0, settings, refresh: protocol.RefreshSearch);
            return (Snapshot: snapshot, CompletedAfter: clock.GetElapsedTime(searchStarted));
        }).ToArray();
        // A manual-only source (ArtistGrid's trackers, say) joins when it has answered in time but is never waited for:
        // the search answers on the sources used automatically, unless there are none.
        var awaited = Enumerable.Range(0, searchTasks.Length)
            .Where(index => IsAutomaticProvider(NormalizeProvider(plan.Candidates[index].Provider.Id), effectivePolicy)).ToArray();
        if (awaited.Length == 0) awaited = Enumerable.Range(0, searchTasks.Length).ToArray();
        // An app's search goes out early only with what was typed in it, not with whatever one service had instead.
        var fitting = new bool?[searchTasks.Length];
        bool Fits(int index)
        {
            if (!Useful(index)) return false;
            var found = searchTasks[index].Result.Snapshot!.Result;
            return fitting[index] ??= songLimit > 0 ? found.Songs.Any(song => SearchRelevanceRanker.Fits(query, song))
                : found.Albums.Any(album => SearchRelevanceRanker.Fits(query, album.Title, album.Artist)) ||
                    found.Artists.Any(artist => SearchRelevanceRanker.Fits(query, artist.Name));
        }
        bool Useful(int index)
        {
            if (!searchTasks[index].IsCompletedSuccessfully || searchTasks[index].Result.Snapshot is not { } answer) return false;
            return answer.Result.Songs.Count > 0 && playableProviders.Contains(NormalizeProvider(plan.Candidates[index].Provider.Id)) ||
                answer.Result.Albums.Count > 0 || answer.Result.Artists.Count > 0;
        }
        // The preferred source and two others are plenty, so a search answered from cache doesn't sit out the window.
        await WaitForFirstAnswersAsync(awaited.Select(index => (Task)searchTasks[index]).ToArray(), () => !protocol.SearchEveryService && awaited.Any(Useful), settings,
            protocol.CancellationToken, () => !protocol.SearchEveryService && awaited.Length > 0 && searchTasks[awaited[0]].IsCompleted && awaited.Count(Useful) >= 3, answerBy,
            app == null ? null : () => app.ServiceAnswered(awaited.Any(Fits)));
        // Once every automatic source has answered, one still at work (a manual-only source answering from its cache, say)
        // gets a moment more, never longer.
        var unawaited = searchTasks.Where((task, index) => !task.IsCompleted && !awaited.Contains(index)).ToArray();
        if (unawaited.Length > 0 && awaited.All(index => searchTasks[index].IsCompleted) && answerBy?.IsCompleted != true)
        {
            var moment = Task.Delay(ManualSourceMoment, clock, protocol.CancellationToken);
            var waits = new List<Task> { Task.WhenAll(unawaited), moment };
            if (answerBy != null) waits.Add(answerBy);
            await Task.WhenAny(waits);
            protocol.CancellationToken.ThrowIfCancellationRequested();
        }
        if (songLimit > 0 || albumLimit > 0)
            await WaitForNamingSourcesAsync(plan.Candidates, searchTasks, providerOrder, songLimit > 0 ? playableProviders : null, effectivePolicy,
                searchBudget - clock.GetElapsedTime(searchStarted), protocol.CancellationToken);
        // What has answered now is the answer; anything finishing while it is put together waits for the next search, so
        // the same sources always give the same rows.
        var answered = searchTasks.Select(task => task.IsCompletedSuccessfully).ToArray();
        logger?.LogInformation("Search answered after {Milliseconds} ms with {Answered} of {Sources} sources; still working: {Pending}",
            (long)clock.GetElapsedTime(searchStarted).TotalMilliseconds, answered.Count(done => done), searchTasks.Length,
            string.Join(", ", plan.Candidates.Where((_, index) => !answered[index]).Select(candidate => candidate.Provider.Id)));

        var searchSongs = new List<Song>();
        var reader = new SearchReader(query);
        for (var index = 0; index < searchTasks.Length; index++)
        {
            if (!answered[index]) continue;
            var outcome = searchTasks[index].Result;
            if (outcome.CompletedAfter > searchBudget) continue;
            var snapshot = outcome.Snapshot;
            if (snapshot == null) continue;
            var result = snapshot.Result;
            var candidate = plan.Candidates[index];
            reader.Add(candidate.Provider.Id, SearchListing.Of(result));
            if (playableProviders.Contains(NormalizeProvider(candidate.Provider.Id)))
            {
                for (var songIndex = 0; songIndex < result.Songs.Count; songIndex++)
                {
                    var song = result.Songs[songIndex];
                    if (unplayableSongs?.Contains(song) == true) continue;
                    routed.Songs.Add(song);
                    trackLookups.Add((song, new TrackIdentityLookup(candidate.Context, snapshot.TrackIds[songIndex])));
                }
            }
            routed.Albums.AddRange(result.Albums);
            routed.Artists.AddRange(result.Artists);
            searchSongs.AddRange(result.Songs);
        }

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
        logger?.LogInformation("Search results merged at {Milliseconds} ms from {Rows} rows (albums checked at {AlbumsChecked} ms)",
            (long)clock.GetElapsedTime(searchStarted).TotalMilliseconds, routed.Songs.Count + routed.Albums.Count + routed.Artists.Count, albumsChecked);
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

    // Apps wait for one whole answer, so it can't be held back for the slowest of many sources. Once the first window has
    // passed, any useful answer goes out; whatever arrives later still fills the cache for the next search.
    // An app's search (answerBy given) answers when answerBy ends, whatever has arrived by then; usefulAnswerArrived tells
    // it when the first useful answer is in, which a cold first search waits for.
    private async Task WaitForFirstAnswersAsync(IReadOnlyList<Task> work, Func<bool> hasUsefulAnswer, CacheSettings settings, CancellationToken cancellationToken,
        Func<bool>? hasEnough = null, Task? answerBy = null, Action? usefulAnswerArrived = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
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
        // A row of several copies stands where the best placed of them did. It used to stand where the copy it shows did, and
        // the better a song is known, the more albums have it: the hit a service listed first came eleventh.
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
        var routed = await PlanExactAsync<IProviderMetadataCapability>(
            protocol, routedProviderId, ProviderCapabilityKind.Metadata, "protocol-metadata-similar-tracks");
        if (routed.Candidate == null) return [];
        var outcome = await routed.Candidate.Implementation.GetSimilarTracksAsync(
            routed.Candidate.Context,
            new ProviderSimilarTracksRequest(
                new ProviderExternalResourceId(routedProviderId, ProviderResourceKind.Track, externalId),
                Math.Clamp(limit, 1, 200)));
        if (!outcome.IsSuccess) return [];
        var tracks = outcome.RequireValue().Items.Select(Map).ToList();
        var policy = await ResolveEffectivePolicyAsync(protocol);
        await ApplyKnownPublicIdsAsync(routed.Candidate.Context, tracks, protocol);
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

    public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit) => SearchPlaylistsCoreAsync(protocol, query, limit, CurrentAppAnswer?.Ready);

    private async Task<List<ExternalPlaylist>> SearchPlaylistsCoreAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit,
        Task? answerBy)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        limit = Math.Clamp(limit, 1, 200);
        if (protocol.Actor is null) return [];

        var actor = protocol.RequireActor();
        var effectivePolicy = await ResolveEffectivePolicyAsync(protocol);
        var providerOrder = ResolveProviderOrder(ProviderCapabilityKind.Playlist, effectivePolicy);
        var plan = await router.PlanAsync<IProviderPlaylistCapability>(Request(
            protocol,
            actor,
            ProviderCapabilityKind.Playlist,
            "protocol-playlist-search",
            providerIds: providerOrder,
            sourceTrackId: null));
        var settings = SearchSettings;
        var gate = new SemaphoreSlim(ProviderSearchConcurrency);
        var searches = plan.Candidates.Select(candidate => Task.Run(() => SearchProviderAsync(candidate))).ToArray();
        await WaitForFirstAnswersAsync(searches, () => searches.Any(task => task.IsCompletedSuccessfully && task.Result.Count > 0),
            settings, protocol.CancellationToken, answerBy: answerBy);
        return searches.Where(task => task.IsCompletedSuccessfully).SelectMany(task => task.Result).Take(limit).ToList();

        async Task<List<ExternalPlaylist>> SearchProviderAsync(ProviderRouteCandidate<IProviderPlaylistCapability> candidate)
        {
            var context = candidate.Context;
            var scope = JsonSerializer.Serialize(new { context.Actor, context.Policy, Kind = "playlists" });
            var key = CacheKeyBuilder.BuildProviderSearchKey(candidate.Provider.Id, context.Account?.AccountId,
                context.Account?.Revision, scope, query, limit, false, false, false);
            var serialized = await RunSharedSearchAsync(key, async cancellation => JsonSerializer.Serialize(
                await SearchPlaylistsCachedAsync(candidate, query, limit, settings, gate, cancellation)), CancellationToken.None);
            return serialized == null ? [] : JsonSerializer.Deserialize<List<ExternalPlaylist>>(serialized) ?? [];
        }
    }

    private async Task<List<ExternalPlaylist>> SearchPlaylistsCachedAsync(ProviderRouteCandidate<IProviderPlaylistCapability> candidate,
        string query, int limit, CacheSettings settings, SemaphoreSlim gate, CancellationToken cancellationToken = default)
    {
        var context = candidate.Context;
        var scope = JsonSerializer.Serialize(new { context.Actor, context.Policy, Kind = "playlists" });
        var key = CacheKeyBuilder.BuildProviderSearchKey(candidate.Provider.Id, context.Account?.AccountId, context.Account?.Revision,
            scope, query, limit, false, false, false);
        var clock = timeProvider ?? TimeProvider.System;
        try
        {
            if (applicationCache?.IsEnabled == true && await applicationCache.GetStringAsync(key).WaitAsync(cancellationToken) is { } cached &&
                JsonSerializer.Deserialize<List<ExternalPlaylist>>(cached) is { } known) return known;
            // A late answer is still worth keeping, so this outlives the request that started it.
            using var background = new CancellationTokenSource(settings.SearchBackgroundWindow, clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(background.Token, cancellationToken);
            await gate.WaitAsync(timeout.Token);
            ProviderOutcome<ProviderPage<ProviderPlaylistSummary>> outcome;
            try
            {
                var request = candidate.Implementation.SearchPlaylistsAsync(new ProviderExecutionContext(context.Actor, context.ProviderId,
                    context.Account, context.Policy, context.OperationId, context.CorrelationId, clock.GetUtcNow() + settings.SearchBackgroundWindow, timeout.Token),
                    new ProviderPlaylistSearchRequest(query, new ProviderPageRequest(limit)));
                outcome = cancellationToken.CanBeCanceled ? await request.WaitAsync(timeout.Token) : await request;
            }
            finally { gate.Release(); }
            if (!outcome.IsSuccess) return [];
            var playlists = outcome.RequireValue().Items.Select(Map).ToList();
            if (applicationCache?.IsEnabled == true)
            {
                var serialized = JsonSerializer.Serialize(playlists);
                await applicationCache.SetStringAsync(key, serialized, TimeSpan.FromMinutes(10));
            }
            return playlists;
        }
        catch (Exception error)
        {
            logger?.LogDebug("Playlist search failed for {ProviderId} ({ErrorType})", candidate.Provider.Id, error.GetType().Name);
            return [];
        }
    }

    public async Task<ExternalPlaylist?> GetPlaylistAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId)
    {
        var (_, summary) = await ReadPlaylistSummaryAsync(
            protocol, providerId, externalId, "protocol-playlist-get");
        return summary == null ? null : Map(summary);
    }

    public async Task<ProviderPlaylistArtwork?> ResolvePlaylistArtworkAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int maximumBytes)
    {
        var (candidate, summary) = await ReadPlaylistSummaryAsync(
            protocol, providerId, externalId, "protocol-playlist-artwork");
        if (candidate == null || summary?.Artwork?.ResourceId == null) return null;

        var outcome = await candidate.Implementation.ResolveArtworkAsync(
            candidate.Context,
            new ProviderPlaylistArtworkRequest(summary.Artwork, maximumBytes));
        if (outcome.IsSuccess) return outcome.RequireValue();
        if (outcome.Error!.Kind is ProviderErrorKind.NotFound or
            ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable)
            return null;
        ThrowRouteFailure(outcome.Error);
        return null;
    }

    public async Task<List<Song>> GetPlaylistTracksAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (protocol.Actor is null)
            throw new UnauthorizedAccessException("A resolved user is required for provider playlists.");

        providerId = NormalizeProvider(providerId);
        var routed = await PlanExactAsync<IProviderPlaylistCapability>(
            protocol, providerId, ProviderCapabilityKind.Playlist, "protocol-playlist-get-tracks");
        if (routed.Candidate != null)
        {
            var playlistId = new ProviderExternalResourceId(providerId, ProviderResourceKind.Playlist, externalId);
            var tracks = new List<Song>();
            string? cursor = null;
            do
            {
                var outcome = await routed.Candidate.Implementation.GetPlaylistTracksAsync(
                    routed.Candidate.Context,
                    new ProviderPlaylistTracksRequest(playlistId, new ProviderPageRequest(200, cursor)));
                if (!outcome.IsSuccess)
                {
                    if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return [];
                    ThrowRouteFailure(outcome.Error);
                }
                var page = outcome.RequireValue().Tracks;
                tracks.AddRange(page.Items.Where(item => item.Metadata != null).Select(item => Map(item.Metadata!)));
                cursor = page.NextCursor;
            } while (cursor != null);
            var policy = await ResolveEffectivePolicyAsync(protocol);
            await CacheSongsAsync(routed.Candidate.Context, tracks);
            await ApplyKnownPublicIdsAsync(routed.Candidate.Context, tracks, protocol);
            return await ProjectCleanPlaylistAsync(protocol, tracks, policy);
        }

        return [];
    }

    private async Task<(ProviderRouteCandidate<IProviderPlaylistCapability>? Candidate,
        ProviderPlaylistSummary? Summary)> ReadPlaylistSummaryAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        string operationId)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (protocol.Actor is null)
            throw new UnauthorizedAccessException("A resolved user is required for provider playlists.");

        providerId = NormalizeProvider(providerId);
        var routed = await PlanExactAsync<IProviderPlaylistCapability>(
            protocol, providerId, ProviderCapabilityKind.Playlist, operationId);
        if (routed.Candidate == null)
        {

            return (null, null);
        }

        var playlistId = new ProviderExternalResourceId(
            providerId, ProviderResourceKind.Playlist, externalId);
        var outcome = await routed.Candidate.Implementation.GetPlaylistTracksAsync(
            routed.Candidate.Context,
            new ProviderPlaylistTracksRequest(playlistId, new ProviderPageRequest(1)));
        if (outcome.IsSuccess) return (routed.Candidate, outcome.RequireValue().Playlist);
        if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return (routed.Candidate, null);
        ThrowRouteFailure(outcome.Error);
        return (routed.Candidate, null);
    }

    private static readonly TimeSpan QuickAvailabilityWait = TimeSpan.FromMilliseconds(200);
    // How long the song's own page and links may take before it is also looked for by name at the other sources.
    private static readonly TimeSpan LinkedSourcePatience = TimeSpan.FromSeconds(2);
    // Beside a source nobody can vouch for, only as long as it takes to note down the song both searches go by.
    private static readonly TimeSpan LinkedSourceHeadStart = TimeSpan.FromMilliseconds(300);
    private static readonly ProviderMediaFormat UnknownMedia = new("application/octet-stream", "unknown", "unknown");

    /// <param name="standsIn">The song plays in place of the one asked for, which keeps an identity of its own.</param>
    /// <param name="chosen">A person picked this copy, so nothing another service sent of the same recording plays for it.</param>
    private async Task<ProtocolProviderStream?> OpenSourceAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderAudioQuality quality,
        string? rangeHeader,
        bool headOnly,
        bool standsIn = false,
        bool chosen = false)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (protocol.Actor is null) return null;

        protocol.CancellationToken.ThrowIfCancellationRequested();
        using var routeTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Route);
        var clock = timeProvider ?? TimeProvider.System;
        var asked = (Protocol: protocol, Provider: providerId, Song: externalId, Quality: quality);
        var streamCancellation = protocol.CancellationToken;
        var streamOpeningStartedAt = clock.GetUtcNow();
        var parsedRange = headOnly ? null : StreamByteRanges.Parse(rangeHeader);
        var rangeStart = parsedRange?.Ranges.Single().From;
        var resuming = parsedRange != null && rangeStart != 0;
        var cacheReplay = managedTrackCache != null && !headOnly && !protocol.IsReadOnly &&
            !protocol.IsPreparation && !protocol.IsOriginalDownload &&
            (parsedRange != null || protocol.AudioDelivery?.StartTimeTicks is > 0);
        var protocolDeadline = protocol.Deadline;
        if (resuming && streamOpeningStartedAt.Add(ProgressiveCachingStream.SeekWaitTimeout) < protocolDeadline)
            protocolDeadline = streamOpeningStartedAt.Add(ProgressiveCachingStream.SeekWaitTimeout);
        if (protocolDeadline <= streamOpeningStartedAt)
            throw new OperationCanceledException(protocol.CancellationToken);
        using var openingTimeout = new CancellationTokenSource(protocolDeadline - streamOpeningStartedAt, clock);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken, openingTimeout.Token);
        protocol = new ProtocolExecutionContext(protocol.Protocol, protocol.BackendInstanceId,
            protocol.VerifiedBackendPrincipalId, protocol.Principal, protocol.CorrelationId,
            protocolDeadline, opening.Token, protocol.Client)
        {
            Policy = protocol.Policy,
            RequestedItemId = protocol.RequestedItemId,
            IsPreparation = protocol.IsPreparation,
            PreparationQuality = protocol.PreparationQuality,
            IsOriginalDownload = protocol.IsOriginalDownload,
            RetainOriginalMedia = protocol.RetainOriginalMedia,
            IsReadOnly = protocol.IsReadOnly,
            UseStoredBackendCredentials = protocol.UseStoredBackendCredentials,
            AudioDelivery = protocol.IsOriginalDownload ? null : protocol.AudioDelivery
        };
        if (protocol.IsOriginalDownload) quality = ProviderAudioQuality.Any;
        providerId = NormalizeProvider(providerId);
        var actor = protocol.RequireActor();
        if (await ResolveRecordingOnlySongAsync(protocol, providerId, externalId) is { } named)
            // A song of a service that can't play any is chosen as its recording, wherever that plays from.
            (providerId, externalId, chosen) = ("allstarr", named.Id.ToString("D"), false);
        var effectivePolicy = await ResolveEffectivePolicyAsync(protocol);
        if (providerId != "allstarr" && effectivePolicy?.IsEnabled(providerId) == false)
            throw new UnauthorizedAccessException("That source is disabled for this listener.");
        if (!protocol.IsOriginalDownload && quality == ProviderAudioQuality.Any && effectivePolicy != null)
        {
            quality = AudioQualityPolicy.RequestedQuality(effectivePolicy.AudioQuality);
        }
        // The configured quality is a ceiling for every route, including original file requests.
        if (effectivePolicy != null) quality = AudioQualityPolicy.Limit(quality, effectivePolicy.AudioQuality);
        if (protocol.IsPreparation && (managedTrackCache?.CanPrepare(protocol) != true ||
            quality == ProviderAudioQuality.DataSaver || effectivePolicy?.AudioQuality == "DataSaver")) return null;
        var trackId = new ProviderExternalResourceId(
            providerId, ProviderResourceKind.Track, externalId);
        if (!await AllowsCleanPlaybackAsync(protocol, trackId))
            throw new UnauthorizedAccessException(CleanOnlyProtocolContent.UnavailableMessage);
        var itemId = protocol.RequestedItemId ?? ProtocolItemId(trackId);
        var knownAs = standsIn ? ProtocolItemId(trackId) : itemId;
        if (protocol.IsPreparation && playbackActivity?.WasStreamOpened(itemId) == true) return null;
        var underway = resuming && !protocol.IsReadOnly ? playbackActivity?.StartUnderway(protocol, itemId, quality) : null;
        var previous = playbackActivity?.StreamFor(protocol, itemId, quality);
        if (underway != null)
        {
            // The song is just starting for this app, and its rest has to come from the source that start gets, not from the
            // one an earlier play had.
            var patience = asked.Protocol.Deadline - clock.GetUtcNow();
            if (patience <= TimeSpan.Zero) throw new OperationCanceledException(protocol.CancellationToken);
            if (patience > ProgressiveCachingStream.LongestSeekWait) patience = ProgressiveCachingStream.LongestSeekWait;
            await underway.WaitAsync(patience, clock, asked.Protocol.CancellationToken);
            return await OpenSourceAsync(asked.Protocol, asked.Provider, asked.Song, asked.Quality, rangeHeader, headOnly, standsIn, chosen);
        }
        // Picked while the song plays, the copy waits for its next start: the rest of a file comes from where it began.
        if (chosen && resuming && previous != null && (previous.ProviderId != providerId || previous.ExternalId != externalId)) return null;
        using var starting = resuming || headOnly || protocol.IsReadOnly || protocol.IsPreparation ? null
            : playbackActivity?.Starting(protocol, itemId, quality);
        var canonicalDownload = protocol.IsOriginalDownload && providerId == "allstarr";
        // The rest of a file being saved comes from the source its beginning came from, also when that was another
        // source than its own.
        var pinnedDownload = parsedRange != null && (canonicalDownload || protocol.IsOriginalDownload && resuming &&
            previous != null && previous.ProviderId != providerId) ? previous : null;
        var hasPlaybackIdentity = !chosen && (canonicalDownload || !protocol.IsOriginalDownload &&
            (!string.IsNullOrWhiteSpace(protocol.Client.DeviceId) ||
             protocol.Protocol == ProtocolKind.Subsonic && !string.IsNullOrWhiteSpace(protocol.Client.ClientId)));
        // Set once the song's sources are known; a copy the household keeps isn't replaced.
        Action<ProtocolProviderStream>? lookForBetterCopy = null;
        // Legacy provider requests without a device retain their direct provider route across ranges.
        if ((chosen || hasPlaybackIdentity || providerId == "allstarr" || protocol.IsOriginalDownload) &&
            (pinnedDownload == null || pinnedDownload.ManagedFileId != null) &&
            (providerId == "allstarr" || IsAutomaticProvider(providerId, effectivePolicy)))
        {
            ProtocolProviderStream? kept;
            using (PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Kept))
                kept = await OpenHouseholdKeptAsync(protocol, trackId, quality, headOnly, onlyFromItsService: chosen);
            if (kept != null)
            {
                if (pinnedDownload != null && kept.ServingManagedFileId != pinnedDownload.ManagedFileId)
                {
                    kept.Response.Dispose();
                    throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
                }
                if (protocol.IsPreparation) { kept.Response.Dispose(); return null; }
                // A copy kept since the song started may be another file; the rest of this one comes from its own source.
                if (!resuming || ContinuesServedFile(previous, kept)) return await OpenedAsync(kept, null, null);
                kept.Response.Dispose();
            }
        }
        if (await PickedSongAsync(protocol, providerId, externalId, effectivePolicy) is { } picked)
            (providerId, externalId, trackId) = (picked.ProviderId, picked.Value, picked);
        var exactRouteMissKey = CacheKeyBuilder.BuildPlaybackRouteNegativeKey(
            actor.EffectiveUserId,
            providerId,
            externalId,
            quality.ToString());
        if (!cacheReplay && (identities == null || registry.FindByCapability(ProviderCapabilityKind.Streaming).Count == 0) &&
            applicationCache?.IsEnabled == true && await applicationCache.ExistsAsync(exactRouteMissKey))
        {
            logger?.LogDebug(
                "Skipping repeated playback translation miss for chosen provider {ChosenProvider}",
                providerId);
            return null;
        }

        var availabilityOrder = StoredStreamingOrder(effectivePolicy);
        var providerOrder = ResolveProviderOrder(ProviderCapabilityKind.Streaming, effectivePolicy);
        if (effectivePolicy?.IsEnabled(providerId) != false)
        {
            providerOrder = providerOrder.Append(providerId).Distinct(StringComparer.Ordinal).ToArray();
        }
        if (!hasPlaybackIdentity && providerId != "allstarr" && pinnedDownload == null)
        {
            // A song whose own service only lists it is saved from one that has the audio.
            if (!protocol.IsOriginalDownload && !providerOrder.Contains(providerId, StringComparer.Ordinal)) return null;
            providerOrder = [providerId];
        }
        if (pinnedDownload?.ManagedFileId != null)
            throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
        // Prefer the prior encoding when it still exists, but a lost session must not block playback.
        if ((resuming || pinnedDownload != null) && previous != null && providerOrder.Contains(previous.ProviderId, StringComparer.Ordinal))
            providerOrder = new[] { previous.ProviderId }.Concat(providerOrder).Distinct(StringComparer.Ordinal).ToArray();
        var streamRequest = Request(
            protocol,
            actor,
            ProviderCapabilityKind.Streaming,
            "protocol-stream-open",
            providerOrder,
            (resuming || pinnedDownload != null) && previous != null && previous.ManagedFileId == null
                ? new ProviderExternalResourceId(previous.ProviderId, ProviderResourceKind.Track, previous.ExternalId)
                : trackId,
            quality,
            allowFallback: true,
            allowManagedDownloads: true);
        if (!resuming && !headOnly && hasPlaybackIdentity && !protocol.IsOriginalDownload && !protocol.IsReadOnly && !protocol.IsPreparation &&
            (providerId == "allstarr" || IsAutomaticProvider(providerId, effectivePolicy)))
        {
            var joining = JoinSearchCopiesAsync(protocol, knownAs, ProtocolItemId(trackId), effectivePolicy, quality);
            _ = joining.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // A database that is slow to answer costs the start no more than this; the copies then help the next play.
            if (!joining.IsCompleted) await Task.WhenAny(joining, Task.Delay(QuickAvailabilityWait, clock, protocol.CancellationToken));
            protocol.CancellationToken.ThrowIfCancellationRequested();
        }
        var plan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
        var alternatives = new AlternativeAnswers();
        if (!chosen && effectivePolicy is { } listener && !resuming && !headOnly && !protocol.IsOriginalDownload && !protocol.IsReadOnly && !protocol.IsPreparation)
            lookForBetterCopy = played => LookForBetterCopyBesideTheAudio(protocol, trackId, played, plan.Candidates, availabilityOrder, listener, quality, alternatives);
        routeTiming?.Dispose();
        using var selectionTiming = PlaybackStartTimings.Current?.Selecting();
        if (pinnedDownload != null)
        {
            plan = plan with
            {
                Candidates = plan.Candidates.Where(candidate => candidate.Provider.Id == pinnedDownload.ProviderId &&
                    (candidate.TrackId ?? trackId).Value == pinnedDownload.ExternalId &&
                    candidate.Context.Account?.AccountId == pinnedDownload.AccountId &&
                    candidate.Context.Account?.Revision == pinnedDownload.AccountRevision).ToArray()
            };
            if (plan.Candidates.Count == 0)
                throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));
        }
        if (plan.Candidates.Count == 0 && streamRequest.SourceTrackId != trackId)
        {
            streamRequest = Request(protocol, actor, ProviderCapabilityKind.Streaming, "protocol-stream-open",
                providerOrder, trackId, quality, allowFallback: true, allowManagedDownloads: true);
            plan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
        }
        if (!chosen && !hasPlaybackIdentity && !resuming && !headOnly && !protocol.IsReadOnly && !protocol.IsPreparation &&
            !protocol.IsOriginalDownload && IsAutomaticProvider(providerId, effectivePolicy) &&
            plan.Candidates.Any(candidate => HasFailingPlaybackHealth(protocol, candidate)))
        {
            providerOrder = ResolveProviderOrder(ProviderCapabilityKind.Streaming, effectivePolicy)
                .Append(providerId).Distinct(StringComparer.Ordinal).ToArray();
            streamRequest = Request(protocol, actor, ProviderCapabilityKind.Streaming, "protocol-stream-open",
                providerOrder, trackId, quality, allowFallback: true, allowManagedDownloads: true);
            plan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
        }
        if (cacheReplay)
        {
            var cacheStartCandidates = effectivePolicy != null && hasPlaybackIdentity && !resuming && rangeStart == 0
                ? plan.Candidates.Where(candidate => IsAutomaticProvider(candidate.Provider.Id, effectivePolicy)).ToArray() : [];
            var cacheStartFacts = new List<PlaybackStartCandidate>();
            for (var index = 0; index < cacheStartCandidates.Length; index++)
                if (await ReadPlaybackStartCandidateAsync(protocol, cacheStartCandidates[index], trackId, quality, index) is { } fact)
                    cacheStartFacts.Add(fact);
            var checkedCacheRoutes = new HashSet<(string Provider, Guid? Account, long? Revision, string Track)>();
            async Task<ProtocolProviderStream?> OpenCompleteCacheAsync(ProviderRoutePlan<IProviderStreamingCapability> cachePlan)
            {
                foreach (var candidate in cachePlan.Candidates)
                {
                    if (candidate.Provider.Id != providerId &&
                        (!IsAutomaticProvider(candidate.Provider.Id, effectivePolicy) ||
                         providerId != "allstarr" && !IsAutomaticProvider(providerId, effectivePolicy))) continue;
                    var cachedTrack = candidate.TrackId ?? trackId;
                    if (!checkedCacheRoutes.Add((cachedTrack.ProviderId, candidate.Context.Account?.AccountId,
                        candidate.Context.Account?.Revision, cachedTrack.Value))) continue;
                    var cached = await OpenAvailableCacheAsync(protocol, candidate.Context, cachedTrack, quality,
                        rangeStart, true, true, protocol.CancellationToken, resuming ? previous : null);
                    if (cached != null && resuming && !ContinuesServedFile(previous, cached))
                    {
                        cached.Response.Dispose();
                        continue;
                    }
                    if (cached != null)
                    {
                        if (effectivePolicy?.Preferences.PlaybackStart != "FastStart" && cacheStartFacts.Any(fact =>
                            PlaybackStartPolicy.CompareQuality(fact.Media, cached.Lease.Media) > 0 ||
                            PlaybackStartPolicy.CompareQuality(fact.AvailableMedia, cached.Lease.Media) > 0))
                        {
                            cached.Response.Dispose();
                            continue;
                        }
                        var selected = await OpenedAsync(cached with { SelectionReason = "replay:managed-cache" }, candidate.Context, cachedTrack);
                        ScheduleCacheUpgrade(protocol, cacheStartCandidates, cacheStartFacts, trackId, quality);
                        return selected;
                    }
                }
                return null;
            }

            // Keep operational health out of complete-file recovery without widening any upstream route.
            if (await OpenCompleteCacheAsync(plan) is { } normalCached) return normalCached;
            if (plan.Decision.Candidates.Any(candidate => candidate.Status == ProviderRouteDecisionStatus.Rejected))
            {
                var cacheOnlyPlan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest with { CacheOnly = true });
                if (await OpenCompleteCacheAsync(cacheOnlyPlan) is { } recoveredCached) return recoveredCached;
            }
        }
        var availabilityAttempted = false;
        var linkedSourcesTried = false;
        Task<bool>? laterLookup = null;
        // The latest moment this request may still use. A download source's start is given longer than the request's own
        // deadline, so a search for another source after it gets the rest of that window instead of none.
        var fallbackLimit = protocolDeadline;
        Task<bool>? alternativeMatch = null;
        var alternativeTried = false;
        var alternativeGate = new object();
        if (plan.Candidates.Count == 1 && !resuming && !headOnly && !protocol.IsOriginalDownload &&
            !protocol.IsReadOnly && !protocol.IsPreparation && hasPlaybackIdentity && identities != null && applicationCache?.IsEnabled == true &&
            (providerId == "allstarr" || IsAutomaticProvider(providerId, effectivePolicy)))
        {
            var candidate = plan.Candidates[0];
            var source = candidate.TrackId ?? trackId;
            var cachedMedia = await AvailableCachedMediaAsync(protocol, candidate.Context, source, quality, protocol.CancellationToken);
            if (cachedMedia == null)
            {
                try
                {
                    var song = await ReadPlaybackMetadataAsync(candidate.Context, source);
                    if (song != null)
                    {
                        // Other sources for a song known at only one are looked for alongside the play, not before it, so
                        // the first play isn't held up: a source found at once joins the start, one found later can still
                        // race a slow start, and either helps later plays. That starts with the song's own page, which a
                        // slow service can take seconds to answer.
                        var known = plan;
                        async Task<bool> LookUpAsync()
                        {
                            await RememberPlayedTrackAsync(candidate.Context, source, knownAs);
                            await identities.RememberPlaybackMetadataAsync(candidate.Context, source, song, protocol.CancellationToken);
                            return await TryResolvePlaybackAvailabilityAsync(known, availabilityOrder, trackId,
                                exactRouteMissKey, effectivePolicy, quality);
                        }
                        // A source that delivers, and lossless, has nothing to gain from a moment's wait for another.
                        var enough = outcomes?.GetPlaybackTrust(candidate.Context) == PlaybackTrust.Proven &&
                            PlaybackStartPolicy.IsLossless(outcomes.GetPlaybackStart(candidate.Context, quality)?.Media);
                        // It begins with database writes, which are over before their task is returned, so only a thread of its
                        // own keeps the wait below to its limit.
                        var lookup = Task.Run(LookUpAsync, protocol.CancellationToken);
                        _ = lookup.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        if (!lookup.IsCompleted && (enough || await Task.WhenAny(lookup, Task.Delay(QuickAvailabilityWait,
                            timeProvider ?? TimeProvider.System, protocol.CancellationToken)) != lookup))
                            laterLookup = lookup;
                        else if (lookup.IsCompletedSuccessfully && lookup.Result)
                            plan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException || !protocol.CancellationToken.IsCancellationRequested)
                { logger?.LogDebug("Playback alternatives are unavailable ({ErrorType})", error.GetType().Name); }
            }
        }
        // A search that would start with too little of the request left uses the rest of the start's window instead.
        ProtocolExecutionContext SearchContext() =>
            protocol.Deadline - clock.GetUtcNow() >= SearchSettings.SearchBudget || fallbackLimit <= protocol.Deadline
                ? protocol : WithDeadline(protocol, fallbackLimit);
        ProviderRouteRequest StreamRequestFor(ProtocolExecutionContext context) => ReferenceEquals(context, protocol)
            ? streamRequest
            : Request(context, actor, ProviderCapabilityKind.Streaming, "protocol-stream-open", streamRequest.ProviderPriority,
                streamRequest.SourceTrackId, quality, allowFallback: true, allowManagedDownloads: true);
        // The song is looked for at the listener's other sources once per request: a slow start and a failed one share it.
        // When the source it found failed too, or nobody can vouch for it (further), the search goes on; it leaves out the
        // sources already linked.
        Task<bool> MatchAlternativeAsync(bool afterFailure = false, bool further = false)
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
                alternativeMatch = TryMatchPlaybackAlternativeAsync(SearchContext(), trackId, availabilityOrder, effectivePolicy, quality,
                    alternatives, LinksOf(plan.Candidates), racing, waiting: afterFailure || further || racing != null || NobodyVouched());
                _ = alternativeMatch.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return alternativeMatch;
            }
        }
        bool NobodyVouched() => outcomes != null && !plan.Candidates.Any(candidate => outcomes.GetPlaybackTrust(candidate.Context) == PlaybackTrust.Proven);
        // Asked again only by a race, which counts its starts; the plain loop below starts over after each find.
        async Task<bool> ResolveAvailabilityAsync(bool afterFailure = false, bool again = false)
        {
            if (chosen || protocol.IsPreparation || availabilityAttempted && !again ||
                // A song is saved from its own source, and from another only when that one gave nothing.
                protocol.IsOriginalDownload && (!afterFailure || resuming || pinnedDownload != null) ||
                !afterFailure && !hasPlaybackIdentity && providerId != "allstarr" ||
                providerId != "allstarr" && !IsAutomaticProvider(providerId, effectivePolicy)) return false;
            var searching = afterFailure ? SearchContext() : protocol;
            var extended = !ReferenceEquals(searching, protocol);
            if (extended) streamRequest = StreamRequestFor(searching);
            // Sources the song is linked to already go first; when those fail too, it is looked for.
            if (afterFailure && !hasPlaybackIdentity && providerId != "allstarr" && !linkedSourcesTried)
            {
                linkedSourcesTried = true;
                providerOrder = ResolveProviderOrder(ProviderCapabilityKind.Streaming, effectivePolicy)
                    .Append(providerId).Distinct(StringComparer.Ordinal).ToArray();
                streamRequest = Request(searching, actor, ProviderCapabilityKind.Streaming, "protocol-stream-open",
                    providerOrder, trackId, quality, allowFallback: true, allowManagedDownloads: true);
                var expanded = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
                if (expanded.Candidates.Any(candidate => candidate.Provider.Id != providerId))
                {
                    plan = expanded;
                    return true;
                }
                plan = expanded;
            }
            availabilityAttempted = true;
            if (protocol.IsReadOnly) return false;
            try
            {
                // The plan in hand carries the request's own deadline, which has passed.
                if (extended && plan.Request.Deadline < searching.Deadline)
                    plan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
                // The search of the listener's other services names such a song too, but only when one of them can be
                // asked; with none, this is the only place it gets its name. Either way it is named once per play.
                Func<Task<bool>>? name = afterFailure && providerId != "allstarr"
                    ? () => alternatives.NameAsync(async () =>
                    {
                        // The source's own page may be asked for the song's code, and gets no longer than a search would.
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(searching.CancellationToken);
                        limit.CancelAfter(SearchSettings.SearchBudget);
                        return await RememberFailedSourceAsync(searching, trackId, limit.Token);
                    })
                    : null;
                var resolving = TryResolvePlaybackAvailabilityAsync(plan, availabilityOrder, trackId,
                    exactRouteMissKey, effectivePolicy, quality, name: name);
                // With nothing playing, both ways of looking for the song start at once.
                var linked = afterFailure
                    ? await PlaybackStartRace.FirstFoundAsync([() => resolving, () => MatchAlternativeAsync(afterFailure: true)], 2,
                        TimeSpan.Zero, clock, searching.CancellationToken)
                    : await resolving;
                // A copy the other search found after this one had already answered counts too.
                linked |= alternatives.TakeFound();
                if (linked) plan = await router.PlanAsync<IProviderStreamingCapability>(streamRequest);
                return linked;
            }
            catch (OperationCanceledException) when (afterFailure && !streamCancellation.IsCancellationRequested) { return false; }
        }
        // Sources the plan left out because they are paused never get a turn; the listener's status still names them.
        async Task NotePausedSourcesAsync()
        {
            if (outcomes == null || protocol.IsReadOnly || protocol.IsPreparation || PlaybackStartTimings.Current is not { Enabled: true }) return;
            // Sources skipped before any request: paused, rate limited, unwell or waiting for their helper.
            var paused = plan.Decision.Candidates.Where(item => item.Status == ProviderRouteDecisionStatus.Rejected &&
                item.ReasonCode is "circuit-open" or "rate-limit-budget-exhausted" or "health-unavailable" or "health-unauthorized" or
                    "sidecar-not-ready" && IsAutomaticProvider(item.ProviderId, effectivePolicy)).ToArray();
            if (paused.Length == 0) return;
            // Only a source that would otherwise have been asked counts: one without the song was never a choice.
            var reachable = await router.PlanAsync<IProviderStreamingCapability>(plan.Request with { CacheOnly = true });
            foreach (var item in paused.Where(item => reachable.Candidates.Any(candidate => candidate.Provider.Id == item.ProviderId &&
                candidate.Context.Account?.AccountId == item.ProviderAccountId)))
            {
                var wait = outcomes.GetPauseRemaining(item.ProviderId, item.ProviderAccountId, plan.Request.Capability);
                switch (item.ReasonCode)
                {
                    case "circuit-open": NoteAttempt(protocol, item.ProviderId, null, paused: true, wait: wait); break;
                    case "rate-limit-budget-exhausted":
                        NoteAttempt(protocol, item.ProviderId, new(ProviderErrorKind.RateLimited, wait ?? TransientRetryAfter)); break;
                    case "health-unauthorized": NoteAttempt(protocol, item.ProviderId, new(ProviderErrorKind.Unauthorized)); break;
                    default: NoteAttempt(protocol, item.ProviderId, new(ProviderErrorKind.CapabilityUnavailable)); break;
                }
            }
        }
        await NotePausedSourcesAsync();
        if (plan.Candidates.Count == 0)
        {
            await ResolveAvailabilityAsync(afterFailure: true);
            await NotePausedSourcesAsync();
        }
        if (plan.Candidates.Count == 0 &&
            await PickedSongAsync(protocol, providerId, externalId, effectivePolicy, byHouseholdRule: true) is { } handPicked)
            return await OpenSourceAsync(asked.Protocol, handPicked.ProviderId, handPicked.Value, asked.Quality, rangeHeader, headOnly, standsIn);
        if (plan.Candidates.Count == 0)
        {
            if (plan.Decision.Candidates.Any(item =>
                    item.ProviderId.Equals(providerId, StringComparison.Ordinal) &&
                    item.ReasonCode is not ("capability-unavailable" or "verified-identity-required")))
            {
                ThrowRejectedRoute(plan.Decision.Candidates.First(item => item.ProviderId == providerId), protocol.IsPreparation,
                    playback: true);
            }

            var isTranslationMiss = plan.Decision.Candidates.Any(item =>
                    item.ReasonCode == "verified-identity-required") &&
                plan.Decision.Candidates.All(item =>
                    item.ReasonCode is "capability-unavailable" or "verified-identity-required");
            if (isTranslationMiss && identities == null && applicationCache?.IsEnabled == true)
            {
                await applicationCache.SetStringAsync(
                    exactRouteMissKey,
                    "1",
                    ExactRouteMissTtl);
            }
            return null;
        }

        var boundedDownloadStart = protocol.IsOriginalDownload && !resuming &&
            !headOnly && !protocol.IsReadOnly && !protocol.IsPreparation;
        var startDeadline = protocolDeadline;
        if (boundedDownloadStart)
        {
            var startBudget = canonicalDownload ? GetSourceStartTimeout() : GetOriginalDownloadStartTimeout();
            if (streamOpeningStartedAt.Add(startBudget) < startDeadline)
                startDeadline = streamOpeningStartedAt.Add(startBudget);
        }

        if (effectivePolicy != null && hasPlaybackIdentity && pinnedDownload == null && !headOnly && !protocol.IsReadOnly &&
            (!protocol.IsOriginalDownload || canonicalDownload && !resuming) && !protocol.IsPreparation &&
            (providerId == "allstarr" || IsAutomaticProvider(providerId, effectivePolicy)))
        {
            var boundedStart = boundedDownloadStart || plan.Candidates.Count(candidate => IsAutomaticProvider(candidate.Provider.Id, effectivePolicy)) > 1;
            // A play with several sources keeps the whole protocol deadline: each source gets a bounded share of it
            // (OpenWithStartPreferenceAsync), so one slow source can no longer use up the start. A download's start
            // keeps its own bound.
            if (boundedDownloadStart && streamOpeningStartedAt.Add(GetSourceStartTimeout()) < startDeadline)
                startDeadline = streamOpeningStartedAt.Add(GetSourceStartTimeout());
            if (!boundedStart && !resuming && plan.Candidates.Any(candidate => candidate.Implementation is IProviderDownloadStreamingCapability))
                startDeadline = streamOpeningStartedAt.Add(GetDownloadStreamTimeout());
            var remaining = startDeadline - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new OperationCanceledException(protocol.CancellationToken);
            openingTimeout.CancelAfter(remaining);
            if (startDeadline > fallbackLimit) fallbackLimit = startDeadline;
            // A song known at only one source, or only at sources that don't both deliver and start quickly, is looked for
            // elsewhere once its start is slow, so sources that keep the listener waiting and then fail have already been
            // raced by another that has the song.
            var soleSource = plan.Candidates.Count == 1 && identities != null && !resuming;
            // A source paused for this song starts nothing, however quick it usually is.
            bool Quick(ProviderRouteCandidate<IProviderStreamingCapability> candidate) =>
                outcomes?.GetPlaybackTrust(candidate.Context) == PlaybackTrust.Proven &&
                !outcomes.IsPlaybackCoolingDown(candidate.Context, candidate.TrackId ?? trackId, quality) &&
                outcomes.GetPlaybackStart(candidate.Context, quality)?.MedianStart <=
                PlaybackStartPolicy.HedgeDelay(effectivePolicy.Preferences.PlaybackStart ?? "Balanced");
            var noneQuick = identities != null && outcomes != null && !resuming && !protocol.IsOriginalDownload &&
                plan.Candidates.Count > 1 && !plan.Candidates.Any(Quick);
            // Quick, but only with a lower quality than asked for: a service that delivers may have a better copy, and it can
            // still join while the play waits for the known ones that might.
            var better = laterLookup != null || soleSource || noneQuick || resuming || protocol.IsOriginalDownload ||
                plan.Candidates.Any(candidate => Quick(candidate) && !IsBelow(quality, outcomes?.GetPlaybackStart(candidate.Context, quality)?.Media))
                ? [] : BetterServices(plan.Candidates, availabilityOrder, quality);
            Task<bool> LookForBetterAsync()
            {
                var looking = FindBetterCopyAsync(SearchContext(), trackId, better, LinksOf(plan.Candidates), effectivePolicy, quality, alternatives);
                _ = looking.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return looking;
            }
            var lookedFurther = false;
            Func<CancellationToken, Task<ProviderRoutePlan<IProviderStreamingCapability>?>>? laterSources =
                laterLookup == null && !soleSource && !noneQuick && better.Length == 0 ? null : async token =>
                {
                    // Asked again when what it found first is a source nobody can vouch for.
                    var further = lookedFurther;
                    lookedFurther = true;
                    var found = further ? await MatchAlternativeAsync(further: true).WaitAsync(token)
                        : better.Length > 0 ? await LookForBetterAsync().WaitAsync(token)
                        : laterLookup == null ? await MatchAlternativeAsync().WaitAsync(token)
                        : !soleSource ? await laterLookup.WaitAsync(token)
                        : await PlaybackStartRace.FirstFoundAsync([() => laterLookup, () => MatchAlternativeAsync()], 2,
                            NobodyVouched() ? LinkedSourceHeadStart : LinkedSourcePatience, clock, token);
                    if (!(alternatives.TakeFound() || found)) return null;
                    return await router.PlanAsync<IProviderStreamingCapability>(StreamRequestFor(SearchContext()));
                };
            // A sole source not known to deliver, and to start quickly, is looked for elsewhere as the play begins rather
            // than once its start turns out slow, so a source that has the song can race it.
            if (laterSources is { } look && soleSource && !Quick(plan.Candidates[0]))
            {
                var early = look(protocol.CancellationToken);
                _ = early.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                var first = true;
                laterSources = token =>
                {
                    if (!first) return look(token);
                    first = false;
                    return early.WaitAsync(token);
                };
            }
            return await OpenWithStartPreferenceAsync(protocol, plan, trackId, quality,
                effectivePolicy, startDeadline, DownloadTransferDeadline(streamOpeningStartedAt, protocolDeadline),
                parsedRange, openingTimeout.Token, streamCancellation, OpenedAsync,
                // Another service's copy found now is all but never the file the listener already has part of.
                async () => (!resuming || previous == null) && await ResolveAvailabilityAsync(afterFailure: true, again: true) ? plan : null,
                laterSources: laterSources, resuming: resuming, served: resuming ? previous : null);
        }

        if (!resuming && !headOnly && !protocol.IsReadOnly && !protocol.IsPreparation)
            plan = plan with { Candidates = plan.Candidates.OrderBy(candidate => HasFailingPlaybackHealth(protocol, candidate)).ToArray() };
        string? fallbackReason = null;
        ProviderError? lastFailure = null;
        ProviderError? originalFailure = null;
        ProviderError? cooldownFailure = null;
        ProviderError? rangeFailure = null;
        LocalCapacityException? capacityFailure = null;
        var sourceAttempts = 0;
        var attemptedRoutes = new HashSet<(string Provider, Guid? Account, string Track)>();
        for (var candidateIndex = 0; candidateIndex < plan.Candidates.Count; candidateIndex++)
        {
            protocol.CancellationToken.ThrowIfCancellationRequested();
            var candidate = plan.Candidates[candidateIndex];
            if (candidate.Provider.Id != providerId &&
                (!IsAutomaticProvider(candidate.Provider.Id, effectivePolicy) || providerId != "allstarr" && !IsAutomaticProvider(providerId, effectivePolicy)))
                continue;
            if (protocol.IsPreparation && !ProviderStreamOpener.PreparationProviders.Contains(candidate.Provider.Id)) return null;
            var servingTrack = candidate.TrackId ?? trackId;
            if (!await AllowsCleanPlaybackAsync(protocol, servingTrack, candidate.Context)) continue;
            var servedStart = resuming && ServedBy(previous, candidate, servingTrack);
            var sourceQuality = servedStart && previous!.AccountId == candidate.Context.Account?.AccountId &&
                previous.AccountRevision == candidate.Context.Account?.Revision ? previous.SourceQuality : quality;
            if (!attemptedRoutes.Add((candidate.Provider.Id, candidate.Context.Account?.AccountId, servingTrack.Value))) continue;
            var routeReason = string.Join(':',
                fallbackReason ?? "provider-priority",
                candidate.Context.Account?.ResolutionReason ?? "account-free");
            var cacheScope = managedTrackCache?.ScopeFor(protocol, candidate.Context.Account?.AccountId,
                sourceQuality, candidate.Context.Account?.Revision) ?? new DownloadedSongMappingScope(candidate.Context.Account?.AccountId, sourceQuality);
            var coordinate = !protocol.IsReadOnly && !headOnly && managedTrackCache != null;
            using var cacheOpening = coordinate ? await managedTrackCache!.BeginOpenAsync(
                servingTrack, cacheScope, candidate.Context.Account?.Revision, protocol.IsPreparation, protocol.CancellationToken,
                originalDownload: protocol.IsOriginalDownload) : null;
            if (coordinate && cacheOpening == null) return null;
            var cached = protocol.IsReadOnly ? null : await OpenAvailableCacheAsync(protocol, candidate.Context,
                servingTrack, sourceQuality, rangeStart, false, parsedRange != null, protocol.CancellationToken,
                resuming ? previous : null);
            if (cached != null && resuming && !ContinuesServedFile(previous, cached))
            {
                cached.Response.Dispose();
                cached = null;
            }
            if (cached != null)
            {
                if (!CanDeliverCached(protocol, cached))
                {
                    cached.Response.Dispose();
                    lastFailure = ProviderError.AudioProfileUnavailable();
                    continue;
                }
                if (protocol.IsPreparation) { cached.Response.Dispose(); return null; }
                return await OpenedAsync(cached with { SelectionReason = $"{routeReason}:managed-cache" }, candidate.Context, servingTrack);
            }
            if (!protocol.IsReadOnly && outcomes?.GetPlaybackCooldownFailure(candidate.Context, servingTrack, quality) is { } coolingDownError &&
                !(servedStart && MayResumePaused(coolingDownError)))
            {
                NoteCooldown(protocol, candidate.Context, servingTrack, quality, coolingDownError);
                cooldownFailure ??= coolingDownError;
                fallbackReason = "fallback-source-cooldown";
                if (candidateIndex + 1 == plan.Candidates.Count && await ResolveAvailabilityAsync(afterFailure: true))
                    candidateIndex = -1;
                continue;
            }
            if (sourceAttempts++ >= 4) break;
            var candidateDeadline = protocolDeadline;
            if (boundedDownloadStart)
                candidateDeadline = startDeadline;
            else if (!resuming && candidate.Implementation is IProviderDownloadStreamingCapability)
            {
                opening.Token.ThrowIfCancellationRequested();
                candidateDeadline = streamOpeningStartedAt.Add(GetDownloadStreamTimeout());
            }
            var candidateRemaining = candidateDeadline - clock.GetUtcNow();
            if (candidateRemaining > TimeSpan.Zero)
                openingTimeout.CancelAfter(candidateRemaining);
            else
                openingTimeout.Cancel();
            opening.Token.ThrowIfCancellationRequested();
            using var sourceStartTimeout = new CancellationTokenSource(candidateIndex + 1 < plan.Candidates.Count &&
                !protocol.IsOriginalDownload && !protocol.IsReadOnly
                ? resuming ? candidateRemaining / 2 : GetSourceStartTimeout() : Timeout.InfiniteTimeSpan, clock);
            using var sourceAbandonment = CancellationTokenSource.CreateLinkedTokenSource(sourceStartTimeout.Token, openingTimeout.Token);
            using var sourceStart = CancellationTokenSource.CreateLinkedTokenSource(protocol.CancellationToken, sourceStartTimeout.Token);
            var candidateExecution = new ProviderExecutionContext(
                candidate.Context.Actor,
                candidate.Context.ProviderId,
                candidate.Context.Account,
                candidate.Context.Policy,
                candidate.Context.OperationId,
                candidate.Context.CorrelationId,
                candidateDeadline,
                sourceStart.Token,
                candidate.Context.IdempotencyKey)
            {
                IsReadOnly = protocol.IsReadOnly,
                PlaybackAbandonment = sourceAbandonment.Token,
                PlaybackTransferDeadline = !protocol.IsReadOnly && !protocol.IsPreparation &&
                    candidate.Implementation is IProviderDownloadStreamingCapability
                        ? DownloadTransferDeadline(streamOpeningStartedAt, protocolDeadline) : null
            };
            var leaseRequest = new ProviderStreamLeaseRequest(
                servingTrack,
                sourceQuality,
                rangeStart);

            if (protocol.IsReadOnly && protocol.AudioDelivery != null &&
                await AvailableCachedMediaAsync(protocol, candidate.Context, servingTrack, quality, protocol.CancellationToken) is { } cachedMedia)
            {
                var known = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                known.Content.Headers.ContentType = new(cachedMedia.MimeType);
                return new ProtocolProviderStream(known, new("inspection", new Uri("https://inspection.invalid/audio"),
                    protocol.Deadline, false, false, cachedMedia, ProviderStreamRetryBehavior.DoNotRetry),
                    candidate.Provider.Id, servingTrack.Value, IsCached: true);
            }

            if (protocol.IsReadOnly && candidate.Implementation is IProviderDownloadStreamingCapability)
            {
                // Inspect known media without preparing a download workspace. A service that learns a song's format
                // only by fetching it still has the song: it answers with an unknown format, judged when the song opens.
                var probe = await candidate.Implementation.ProbeStreamAsync(candidateExecution, leaseRequest);
                if (!probe.IsSuccess || !probe.RequireValue().Available) continue;
                var media = probe.RequireValue().Media ?? UnknownMedia;
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(media.MimeType);
                return new ProtocolProviderStream(response, new ProviderStreamLease("inspection",
                    new Uri("https://inspection.invalid/audio"), protocol.Deadline, false, false, media,
                    ProviderStreamRetryBehavior.DoNotRetry), candidate.Provider.Id, servingTrack.Value);
            }

            var leaseFailed = false;
            async Task<ProviderOutcome<ProviderStreamLease>> ResolveLeaseAsync()
            {
                var resolved = await candidate.Implementation.GetStreamLeaseAsync(candidateExecution, leaseRequest);
                leaseFailed = !resolved.IsSuccess;
                return resolved;
            }

            async Task<HttpResponseMessage> OpenLeaseAtAsync(ProviderStreamLease lease, RangeHeaderValue? range,
                EntityTagHeaderValue? entityTag, CancellationToken token)
            {
                using var request = new HttpRequestMessage(
                    headOnly ? HttpMethod.Head : HttpMethod.Get,
                    lease.ProtectedSourceUri);
                if (range != null && lease.SupportsByteRanges) request.Headers.Range = range;
                if (entityTag != null) request.Headers.IfRange = new RangeConditionHeaderValue(entityTag);
                var pending = lease.ProtectedResponseFactory != null
                    ? lease.ProtectedResponseFactory(request, token)
                    : httpClientFactory.CreateClient(StreamingClientName).SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        token);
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

            Task<HttpResponseMessage> OpenLeaseAsync(ProviderStreamLease lease) =>
                OpenLeaseAtAsync(lease, parsedRange, null, sourceStart.Token);

            var started = Stopwatch.GetTimestamp();
            ProviderOutcome<(HttpResponseMessage Response, ProviderStreamLease Lease)> outcome;
            try
            {
                outcome = await OpenCandidateAsync(ResolveLeaseAsync, OpenLeaseAsync,
                    headOnly, parsedRange, sourceStart.Token,
                    await ExpectedPlaybackDurationAsync(candidateExecution, servingTrack, headOnly || protocol.IsReadOnly || protocol.IsOriginalDownload || protocol.IsPreparation ? null : trackId), protocol.AudioDelivery,
                    async (_, offset, end, token) =>
                    {
                        var refreshed = await candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(candidateExecution, token, opening: true),
                            new(servingTrack, sourceQuality, offset));
                        if (!refreshed.IsSuccess) ThrowRouteFailure(refreshed.Error!);
                        return await OpenLeaseAtAsync(refreshed.RequireValue(), new(offset, end), null, token);
                    }, candidate.Provider.Id);
            }
            catch (OperationCanceledException) when (!protocol.CancellationToken.IsCancellationRequested)
            {
                outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(new(ProviderErrorKind.TransientFailure));
            }
            catch (LocalCapacityException error)
            {
                capacityFailure ??= error;
                outcome = ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(ProviderError.LocalCapacity());
            }
            protocol.CancellationToken.ThrowIfCancellationRequested();
            if (outcome.Error?.Code == LocalCapacityException.Code)
            {
                // Says nothing about the source; another may need no conversion place, or find one free by then.
                capacityFailure ??= new();
                if (candidateIndex + 1 < plan.Candidates.Count) continue;
                throw capacityFailure;
            }
            // An offset past this source's file says nothing about its health.
            var outsideFile = outcome.Error?.Code == "stream-range-unavailable";
            if (!protocol.IsReadOnly && !headOnly && !outsideFile && outcome.Error?.Code != "audio-profile-unavailable")
                outcomes?.ObservePlayback(candidateExecution, servingTrack, quality, outcome.Error, Stopwatch.GetElapsedTime(started),
                    outcome.IsSuccess ? outcome.RequireValue().Lease.Media : null);
            if (!protocol.IsReadOnly && !leaseFailed && !outsideFile && outcome.Error?.Code != "audio-profile-unavailable" && (!headOnly || !outcome.IsSuccess))
                outcomes?.Observe(candidate.Context, ProviderCapabilityKind.Streaming,
                    outcome.Error, Stopwatch.GetElapsedTime(started));
            // The service itself said this song has no full stream, so search stops offering it.
            if (leaseFailed && outcome.Error?.Kind == ProviderErrorKind.IncompatibleMedia)
                unplayableSongs?.Record(servingTrack.ProviderId, servingTrack.Value);
            if (outcome.IsSuccess)
            {
                var (response, lease) = outcome.RequireValue();
                var failureReported = 0;
                var sourceFacts = new PlaybackFileFacts
                {
                    ExpectedDurationSeconds = await ExpectedPlaybackDurationAsync(candidateExecution, servingTrack, headOnly || protocol.IsReadOnly || protocol.IsOriginalDownload || protocol.IsPreparation ? null : trackId)
                };
                void SourceFailed()
                {
                    if (Interlocked.Exchange(ref failureReported, 1) != 0) return;
                    sourceFacts.Failed = true;
                    var error = new ProviderError(ProviderErrorKind.TransientFailure);
                    outcomes?.ObservePlayback(candidateExecution, servingTrack, quality, error, Stopwatch.GetElapsedTime(started));
                    outcomes?.Observe(candidateExecution, ProviderCapabilityKind.Streaming, error, Stopwatch.GetElapsedTime(started));
                    logger?.LogInformation("Playback source {Provider} stopped after opening ({FailureCode})", candidate.Provider.Id, error.Code);
                }
                sourceFacts.SourceFailed = SourceFailed;
                async Task<HttpResponseMessage> ResumeAsync(long offset, long? end, EntityTagHeaderValue tag, CancellationToken token)
                {
                    var refreshed = await candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(candidateExecution, token),
                        new(servingTrack, sourceQuality, offset));
                    if (!refreshed.IsSuccess) ThrowRouteFailure(refreshed.Error!);
                    return await OpenLeaseAtAsync(refreshed.RequireValue(), new(offset, end), tag, token);
                }
                if (!headOnly && !protocol.IsReadOnly)
                    await ProviderPlaybackStream.AttachAsync(response, lease.SupportsByteRanges, ResumeAsync,
                        SourceFailed, clock, streamCancellation);
                async Task<HttpResponseMessage> OpenOriginalResponseAsync(CancellationToken token)
                {
                    var complete = await OpenCandidateAsync(
                        () => candidate.Implementation.GetStreamLeaseAsync(ResumeExecution(candidateExecution, token), new(servingTrack, sourceQuality)),
                        selected => OpenLeaseAtAsync(selected, null, null, token), false, null, token,
                        sourceFacts.ExpectedDurationSeconds, timingProvider: candidate.Provider.Id);
                    if (!complete.IsSuccess) ThrowRouteFailure(complete.Error!);
                    var full = complete.RequireValue().Response;
                    sourceFacts.Measured = PrefetchedStream.Facts(full.Content);
                    sourceFacts.Media = sourceFacts.Measured?.Media ?? complete.RequireValue().Lease.Media;
                    try
                    {
                        await ProviderPlaybackStream.AttachAsync(full, complete.RequireValue().Lease.SupportsByteRanges, ResumeAsync,
                            SourceFailed, clock, token);
                        return full;
                    }
                    catch { full.Dispose(); throw; }
                }
                var stream = new ProtocolProviderStream(response, lease, candidate.Provider.Id,
                    servingTrack.Value, candidate.Context.Account?.AccountId,
                    EffectiveQuality: sourceQuality,
                    SelectionReason: $"{routeReason}:remote",
                    ServingAccountRevision: candidate.Context.Account?.Revision)
                {
                    FileFacts = sourceFacts,
                    OpenOriginalResponseAsync = headOnly || protocol.IsReadOnly ? null : OpenOriginalResponseAsync
                };
                if (!resuming || ContinuesServedFile(previous, stream))
                    return await OpenedAsync(stream, candidateExecution, servingTrack);
                stream.Response.Dispose();
                lastFailure = ProviderError.StreamFileChanged(TransientRetryAfter);
                fallbackReason = $"fallback-{lastFailure.Code}";
                continue;
            }
            NoteAttempt(protocol, candidate.Provider.Id, outcome.Error,
                timedOut: sourceStartTimeout.IsCancellationRequested || openingTimeout.IsCancellationRequested);
            if (outsideFile)
            {
                if (pinnedDownload != null || EndsAtRange(previous, servedStart, servingTrack, trackId, parsedRange) ||
                    previous == null && candidateIndex + 1 == plan.Candidates.Count && lastFailure == null)
                    ThrowRouteFailure(outcome.Error!);
                if (previous == null) rangeFailure ??= outcome.Error;
                else lastFailure = ProviderError.StreamFileChanged(TransientRetryAfter);
                fallbackReason = $"fallback-{outcome.Error!.Code}";
                continue;
            }
            lastFailure = outcome.Error;
            originalFailure ??= outcome.Error;
            if (pinnedDownload != null) ThrowRouteFailure(outcome.Error!);
            var fallback = router.EvaluateFallback(plan, candidateIndex, outcome.Error!);
            if (fallback?.Disposition == ProviderFallbackDisposition.Advance)
            {
                if (!protocol.IsPreparation)
                    logger?.LogInformation("Playback advanced from {Provider} after {FailureCode}",
                        candidate.Provider.Id, outcome.Error!.Code);
                fallbackReason = fallback.ReasonCode.StartsWith("fallback-", StringComparison.Ordinal)
                    ? fallback.ReasonCode
                    : $"fallback-{fallback.ReasonCode}";
                continue;
            }
            if (fallback?.Disposition == ProviderFallbackDisposition.Exhausted && await ResolveAvailabilityAsync(afterFailure: true))
            {
                candidateIndex = -1;
                fallbackReason = $"fallback-{outcome.Error!.Code}";
                continue;
            }
            ThrowRouteFailure(originalFailure ?? outcome.Error!);
        }

        if (protocol.IsReadOnly || protocol.IsPreparation) return null;
        if (capacityFailure != null) throw capacityFailure;
        var failure = originalFailure ?? lastFailure ?? rangeFailure ?? cooldownFailure;
        if (failure != null) ThrowRouteFailure(failure);
        throw new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure));

        async Task<ProtocolProviderStream> OpenedAsync(ProtocolProviderStream stream,
            ProviderExecutionContext? execution, ProviderExternalResourceId? servingTrack)
        {
            // Nobody else knows this stream yet: when the app leaves at this moment, it is closed here, and with it the
            // saved file or the connection behind it.
            try { return await AcceptAsync(stream, execution, servingTrack); }
            catch { stream.Response.Dispose(); throw; }
        }

        async Task<ProtocolProviderStream> AcceptAsync(ProtocolProviderStream stream,
            ProviderExecutionContext? execution, ProviderExternalResourceId? servingTrack)
        {
            using var acceptanceTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Acceptance, stream.ServingProviderId);
            stream.FileFacts.DeliveredSize ??= FileLength(stream);
            var selectedTrack = servingTrack ?? new ProviderExternalResourceId(stream.ServingProviderId,
                ProviderResourceKind.Track, stream.ServingExternalId ?? trackId.Value);
            if (!await AllowsCleanPlaybackAsync(protocol, selectedTrack, execution))
            {
                stream.Response.Dispose();
                throw new UnauthorizedAccessException(CleanOnlyProtocolContent.UnavailableMessage);
            }
            PlaybackStartTimings.Current?.Select(stream.ServingProviderId, stream.IsCached, execution?.Account?.Scope.ToString());
            PlaybackStartTimings.Current?.Catalog(stream.FileFacts.Catalog);
            PlaybackStartTimings.Current?.Route(stream.ServingProviderId, stream.IsCached, stream.SelectionReason,
                stream.EffectiveQuality.ToString(), execution?.Account?.Scope.ToString(), stream.ServingExternalId);
            if (execution != null && servingTrack != null && PlaybackStartTimings.Current is { } trace)
            {
                try { trace.Catalog(await ReadPlaybackMetadataAsync(execution, servingTrack)); }
                catch (Exception error) when (error is not OperationCanceledException)
                { logger?.LogDebug("Playback catalog label is unavailable ({ErrorType})", error.GetType().Name); }
            }
            if (!protocol.IsOriginalDownload && !protocol.IsReadOnly && execution != null && servingTrack != null && MediaFacts is { } store)
                stream.FileFacts.RecordAsync ??= async (facts, token) =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
                    using var writing = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
                    var recording = new ProviderExecutionContext(execution.Actor, execution.ProviderId, execution.Account,
                        execution.Policy, execution.OperationId, execution.CorrelationId, clock.GetUtcNow().AddSeconds(30),
                        writing.Token, execution.IdempotencyKey);
                    await store.RememberMediaFactsAsync(recording, servingTrack, facts, writing.Token);
                    var changed = new List<string>(2);
                    if (facts.ReplayGain?.TrackGain is not null) changed.Add("loudness");
                    if (facts.Transitions is not null) changed.Add("transitions");
                    if (changed.Count > 0 && execution.Actor.EffectiveUserId is { } listener)
                        clientEvents?.Publish(listener, ClientEvents.ClientEvent.Loudness(itemId, changed));
                };
            var prefixFacts = PrefetchedStream.Facts(stream.Response.Content);
            var measured = stream.FileFacts.Measured ?? prefixFacts;
            var measuredCache = stream.IsCached && measured is { Media: { SampleRate: > 0, Channels: > 0 } } &&
                measured.Media.Codec != "unknown";
            if (!measuredCache && protocol.Actor != null && servingTrack != null && MediaFacts is { } retainedFacts)
            {
                var retained = new Song { ExternalProvider = servingTrack.ProviderId, ExternalId = servingTrack.Value };
                try
                {
                    await retainedFacts.ApplyStoredMediaFactsAsync(protocol.Actor, [retained], streamCancellation);
                    if (retained.Container != null || retained.Codec != null || retained.Size is > 0 || retained.SampleRate is > 0)
                    {
                        var saved = new TrackMediaFacts(new(AudioMediaFacts.Mime(retained.Container ?? "unknown"), retained.Container ?? "unknown",
                            retained.Codec ?? "unknown", retained.Bitrate, retained.SampleRate, retained.BitDepth, retained.Channels),
                            retained.Size, retained.PreciseDuration?.TotalSeconds, retained.ReplayGain)
                        { Transitions = retained.Transitions };
                        measured = measured?.WithFallback(saved) ?? saved;
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { logger?.LogDebug("Stored media facts are unavailable ({ErrorType})", error.GetType().Name); }
            }
            measured ??= stream.IsCached
                ? new TrackMediaFacts(stream.Lease.Media, stream.Response.Content.Headers.ContentLength) : null;
            if (measured != null)
            {
                measured = measured.WithFallback(new(stream.Lease.Media));
                if (measured.Media != stream.Lease.Media)
                {
                    var lease = stream.Lease;
                    stream = stream with
                    {
                        Lease = new(lease.LeaseId, lease.ProtectedSourceUri, lease.ExpiresAt,
                        lease.SupportsByteRanges, lease.SupportsSeeking, measured.Media, lease.RetryBehavior,
                        lease.ProtectedResponseFactory, lease.QualityDowngradeReason)
                    };
                }
                stream.FileFacts.Media = measured.Media;
                stream.FileFacts.Size = measured.Size;
                stream.FileFacts.Measured = measured;
                if (!measuredCache && !protocol.IsOriginalDownload && !protocol.IsReadOnly && !headOnly && execution != null && servingTrack != null && MediaFacts is { } mediaStore)
                {
                    try { await mediaStore.RememberMediaFactsAsync(execution, servingTrack, measured, streamCancellation); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { logger?.LogDebug("Could not retain measured media facts ({ErrorType})", error.GetType().Name); }
                }
            }
            PlaybackStartTimings.Current?.Receive(measured ?? new(stream.Lease.Media));
            PlaybackStartTimings.Current?.ObserveMedia(() => stream.FileFacts.Measured);
            if (!protocol.IsOriginalDownload && !protocol.IsReadOnly && protocol.AudioDelivery is { } delivery &&
                delivery.Evaluate(stream.Lease.Media) is { Supported: false } rejected &&
                ProviderAudioTranscoder.Plan(delivery, stream.Lease.Media) == null)
            {
                stream.Response.Dispose();
                throw new ProviderAudioProfileException(rejected.Error!);
            }
            if (!protocol.IsReadOnly && !headOnly && managedTrackCache != null && !stream.IsCached)
            {
                Task<Song?>? metadata = null;
                Task<Song?> Metadata() => metadata ??= GetSongAsync(protocol.IsOriginalDownload ? protocol with { IsReadOnly = true } : protocol,
                    stream.ServingProviderId, stream.ServingExternalId!);
                try
                {
                    if (!protocol.IsOriginalDownload) StreamDurationGuidance.Attach(stream, Metadata);
                    await managedTrackCache.WrapAsync(stream, protocol, stream.ServingProviderId, stream.ServingExternalId!,
                        false, Metadata, streamCancellation);
                }
                catch { stream.Response.Dispose(); throw; }
            }
            if (!(measuredCache && providerId == "allstarr") && !protocol.IsOriginalDownload && !protocol.IsReadOnly && !headOnly && !protocol.IsPreparation && execution != null && servingTrack != null)
                RememberPlayedTrackBesideTheAudio(execution, servingTrack, knownAs);
            lookForBetterCopy?.Invoke(stream);
            if (!protocol.IsOriginalDownload && !protocol.IsReadOnly && !headOnly && stream.ServingProviderId == "monochrome" && !stream.Lease.SupportsByteRanges &&
                execution != null && identities != null)
            {
                try
                {
                    var known = await identities.GetRecordingAvailabilityAsync(execution, knownAs, execution.CancellationToken);
                    if (known?.DurationMilliseconds is > 0 and < 86400000)
                    {
                        stream.Response.Headers.Remove("X-Allstarr-Duration-Seconds");
                        stream.Response.Headers.Add("X-Allstarr-Duration-Seconds",
                            (known.DurationMilliseconds.Value / 1000d).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger?.LogDebug("Stored playback duration is unavailable ({ErrorType})", error.GetType().Name);
                }
            }
            stream.Response.Headers.Remove("X-Allstarr-Provider");
            stream.Response.Headers.Add("X-Allstarr-Provider", stream.ServingProviderId);
            stream.Response.Headers.Remove("X-Allstarr-Route-Reason");
            stream.Response.Headers.Add("X-Allstarr-Route-Reason", stream.SelectionReason);
            if (!protocol.IsReadOnly && !headOnly && !protocol.IsPreparation)
                playbackActivity?.StreamOpened(protocol, itemId, quality, stream);
            if (!protocol.IsPreparation)
                logger?.LogInformation("Opened external playback from {Provider} (cached: {Cached})",
                    stream.ServingProviderId, stream.IsCached);
            return stream;
        }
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

    private ProviderExecutionContext ResumeExecution(ProviderExecutionContext original, CancellationToken token, bool opening = false)
    {
        var deadline = (timeProvider ?? TimeProvider.System).GetUtcNow().Add(ProgressiveCachingStream.SeekWaitTimeout);
        if (opening && original.Deadline < deadline) deadline = original.Deadline;
        return new(original.Actor, original.ProviderId, original.Account, original.Policy, original.OperationId,
            original.CorrelationId, deadline, token, original.IdempotencyKey)
        {
            PlaybackAbandonment = opening ? original.PlaybackAbandonment : CancellationToken.None,
            PlaybackTransferDeadline = original.PlaybackTransferDeadline
        };
    }

    private static ProtocolExecutionContext WithDeadline(ProtocolExecutionContext protocol, DateTimeOffset deadline) =>
        new(protocol.Protocol, protocol.BackendInstanceId, protocol.VerifiedBackendPrincipalId, protocol.Principal,
            protocol.CorrelationId, deadline, protocol.CancellationToken, protocol.Client)
        {
            Policy = protocol.Policy,
            RequestedItemId = protocol.RequestedItemId,
            IsPreparation = protocol.IsPreparation,
            PreparationQuality = protocol.PreparationQuality,
            IsOriginalDownload = protocol.IsOriginalDownload,
            RetainOriginalMedia = protocol.RetainOriginalMedia,
            IsReadOnly = protocol.IsReadOnly,
            UseStoredBackendCredentials = protocol.UseStoredBackendCredentials,
            BackendCredentialReferenceId = protocol.BackendCredentialReferenceId,
            AudioDelivery = protocol.AudioDelivery,
            RefreshLyrics = protocol.RefreshLyrics
        };

    private TimeSpan GetDownloadStreamTimeout()
    {
        var options = new ProtocolExecutionOptions();
        configuration?.GetSection(ProtocolExecutionOptions.SectionName).Bind(options);
        return options.GetDownloadStreamTimeout();
    }

    private DateTimeOffset DownloadTransferDeadline(DateTimeOffset started, DateTimeOffset protocolDeadline)
    {
        var deadline = started.Add(GetDownloadStreamTimeout());
        return deadline > protocolDeadline ? deadline : protocolDeadline;
    }

    private TimeSpan GetOriginalDownloadStartTimeout()
    {
        var options = new ProtocolExecutionOptions();
        configuration?.GetSection(ProtocolExecutionOptions.SectionName).Bind(options);
        return options.GetOperationTimeout();
    }

    private TimeSpan GetSourceStartTimeout()
    {
        var options = new ProtocolExecutionOptions();
        configuration?.GetSection(ProtocolExecutionOptions.SectionName).Bind(options);
        return options.GetSourceStartTimeout();
    }

    private async Task<ProviderOutcome<(HttpResponseMessage Response, ProviderStreamLease Lease)>> OpenCandidateAsync(
        Func<Task<ProviderOutcome<ProviderStreamLease>>> resolve,
        Func<ProviderStreamLease, Task<HttpResponseMessage>> open,
        bool headOnly,
        RangeHeaderValue? requestedRange,
        CancellationToken cancellationToken,
        double? expectedDuration = null,
        ProviderAudioDeliveryRequest? delivery = null,
        Func<ProviderStreamLease, long, long?, CancellationToken, Task<HttpResponseMessage>>? openVerificationRange = null,
        string? timingProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var outcome = "failed";
        try
        {
            var result = await OpenCandidateCoreAsync(resolve, open, headOnly, requestedRange, cancellationToken,
                expectedDuration, delivery, openVerificationRange, timingProvider);
            outcome = result.Error?.Code ?? "ready";
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            var error = new ProviderError(ProviderErrorKind.Unauthorized);
            outcome = error.Code;
            return ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(error);
        }
        catch (OperationCanceledException) { outcome = "canceled"; throw; }
        finally
        {
            if (!headOnly) logger?.LogInformation("Playback start attempt {Provider}: {Outcome} in {ElapsedMs} ms",
                timingProvider ?? "unknown", outcome, Math.Round(clock.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private async Task<ProviderOutcome<(HttpResponseMessage Response, ProviderStreamLease Lease)>> OpenCandidateCoreAsync(
        Func<Task<ProviderOutcome<ProviderStreamLease>>> resolve,
        Func<ProviderStreamLease, Task<HttpResponseMessage>> open,
        bool headOnly,
        RangeHeaderValue? requestedRange,
        CancellationToken cancellationToken,
        double? expectedDuration = null,
        ProviderAudioDeliveryRequest? delivery = null,
        Func<ProviderStreamLease, long, long?, CancellationToken, Task<HttpResponseMessage>>? openVerificationRange = null,
        string? timingProvider = null)
    {
        ProviderStreamLease? lease = null;
        ProviderError error = new(ProviderErrorKind.TransientFailure);
        PlaybackStartTimings.Current?.Selected();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var retryTiming = attempt > 0 ? PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Retry, timingProvider) : null;
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage? response = null;
            var transferred = false;
            try
            {
                if (lease == null || lease.RetryBehavior == ProviderStreamRetryBehavior.RefreshLease)
                {
                    using var leaseTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Lease, timingProvider);
                    var result = await resolve().WaitAsync(cancellationToken);
                    if (!result.IsSuccess) return ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(result.Error!);
                    lease = result.RequireValue();
                }
                using (PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Source, timingProvider))
                    response = await open(lease);
                if (response.IsSuccessStatusCode)
                {
                    if (!headOnly && !StreamByteRanges.Matches(response, requestedRange))
                    {
                        error = new(ProviderErrorKind.IncompatibleMedia);
                        break;
                    }
                    if (response.StatusCode == HttpStatusCode.OK && (!lease.SupportsByteRanges || requestedRange != null))
                    {
                        response.Headers.AcceptRanges.Clear();
                        response.Content.Headers.ContentRange = null;
                    }
                    response.Content.Headers.ContentType ??= new MediaTypeHeaderValue(lease.Media.MimeType);
                    var expectedMedia = lease.Media;
                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if ((mediaType == null || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                        mediaType is "application/octet-stream" or "video/mp4") &&
                        (headOnly || await PrefetchedStream.PrepareAsync(response, cancellationToken).WaitAsync(cancellationToken)))
                    {
                        using var verificationTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Verify, timingProvider);
                        var measured = PrefetchedStream.Facts(response.Content);
                        if (!headOnly)
                        {
                            var verified = await streamVerifier.VerifyPrefixAsync(response, expectedMedia, expectedDuration,
                                cancellationToken, openVerificationRange == null ? null :
                                    (offset, end, token) => openVerificationRange(lease, offset, end, token));
                            if (!verified.IsSuccess) { error = verified.Error!; break; }
                            measured = verified.RequireValue();
                        }
                        if (measured != null)
                        {
                            var media = measured.Media;
                            if (media.Codec == "unknown" && ProviderAudioDeliveryRequest.Container(media.Container) == ProviderAudioDeliveryRequest.Container(lease.Media.Container))
                                media = new(media.MimeType, media.Container, lease.Media.Codec, lease.Media.Bitrate,
                                    lease.Media.SampleRate, lease.Media.BitDepth, lease.Media.Channels);
                            lease = new(lease.LeaseId, lease.ProtectedSourceUri, lease.ExpiresAt, lease.SupportsByteRanges,
                                lease.SupportsSeeking, media, lease.RetryBehavior, lease.ProtectedResponseFactory, lease.QualityDowngradeReason);
                        }
                        if (!headOnly && delivery?.Evaluate(lease.Media) is { Supported: false } &&
                            ProviderAudioTranscoder.Plan(delivery, lease.Media) == null)
                        {
                            error = ProviderError.AudioProfileUnavailable();
                            break;
                        }
                        transferred = true;
                        return ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Success((response, lease));
                    }
                    error = new(ProviderErrorKind.IncompatibleMedia);
                    break;
                }
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    var range = response.Content.Headers.ContentRange;
                    error = requestedRange != null && range is { HasRange: false, Length: { } length } &&
                        range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
                        !StreamByteRanges.TryResolve(requestedRange, length, out _, out _)
                            ? ProviderError.StreamRangeUnavailable() : new(ProviderErrorKind.IncompatibleMedia);
                    break;
                }
                var retryAfter = response.Headers.RetryAfter;
                error = response.StatusCode == HttpStatusCode.TooManyRequests ? new(ProviderErrorKind.RateLimited,
                    retryAfter?.Delta ?? (retryAfter?.Date is { } retryDate
                        ? TimeSpan.FromSeconds(Math.Max(0, (retryDate - DateTimeOffset.UtcNow).TotalSeconds)) : TimeSpan.FromSeconds(30))) :
                    StreamError(response.StatusCode);
                if (!ShouldRetry(lease, response.StatusCode)) break;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                error = exception is HttpRequestException { StatusCode: { } status }
                    ? StreamError(status) : new(ProviderErrorKind.TransientFailure);
                if (lease?.RetryBehavior is null or ProviderStreamRetryBehavior.DoNotRetry ||
                    exception is HttpRequestException { StatusCode: { } failedStatus } && !ShouldRetry(lease, failedStatus)) break;
            }
            finally
            {
                if (!transferred) response?.Dispose();
            }
        }
        return ProviderOutcome<(HttpResponseMessage, ProviderStreamLease)>.Failure(error);
    }

    private static ProviderError StreamError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.Gone => ProviderError.TrackUnavailable(),
        HttpStatusCode.Unauthorized => new(ProviderErrorKind.Unauthorized),
        HttpStatusCode.Forbidden => ProviderError.TrackUnavailable(ProviderErrorKind.Forbidden),
        HttpStatusCode.TooManyRequests => new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(30)),
        HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => new(ProviderErrorKind.TransientFailure),
        _ => new(ProviderErrorKind.PermanentFailure)
    };

    private static bool ShouldRetry(ProviderStreamLease lease, HttpStatusCode statusCode) =>
        lease.RetryBehavior != ProviderStreamRetryBehavior.DoNotRetry &&
        (statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
         statusCode >= HttpStatusCode.InternalServerError ||
         lease.RetryBehavior == ProviderStreamRetryBehavior.RefreshLease &&
         statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

    public Task<ProviderLyricsResult?> GetRecordingLyricsAsync(
        ProtocolExecutionContext protocol, string providerId, Guid recordingId,
        ProviderLyricsFormat? preferredFormat = null, string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null, string? albumTitle = null, int? durationSeconds = null,
        bool householdOnly = false, string? isrc = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (recordingId == Guid.Empty) throw new ArgumentException("A recording ID is required.", nameof(recordingId));
        protocol.CancellationToken.ThrowIfCancellationRequested();
        return GetLyricsCoreAsync(protocol, providerId, recordingId.ToString("D"), preferredFormat, trackTitle,
            artistNames, albumTitle, durationSeconds, householdOnly ? [ProviderAccountScope.Shared] : null, recordingId, isrc);
    }

    public Task<ProviderLyricsResult?> GetHouseholdLyricsAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId,
        ProviderLyricsFormat? preferredFormat = null, string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null, string? albumTitle = null, int? durationSeconds = null, string? isrc = null) =>
        GetLyricsCoreAsync(protocol, providerId, externalId, preferredFormat, trackTitle, artistNames, albumTitle,
            durationSeconds, [ProviderAccountScope.Shared], isrc: isrc);

    public Task<ProviderLyricsResult?> GetLyricsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderLyricsFormat? preferredFormat = null,
        string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null,
        string? albumTitle = null,
        int? durationSeconds = null,
        string? isrc = null) =>
        GetLyricsCoreAsync(protocol, providerId, externalId, preferredFormat, trackTitle, artistNames, albumTitle,
            durationSeconds, null, isrc: isrc);

    private async Task<ProviderLyricsResult?> GetLyricsCoreAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, ProviderLyricsFormat? preferredFormat,
        string? trackTitle, IReadOnlyList<string>? artistNames, string? albumTitle, int? durationSeconds,
        IReadOnlyList<ProviderAccountScope>? allowedAccountScopes, Guid? recordingId = null, string? isrc = null)
    {
        providerId = NormalizeProvider(providerId);
        var trackId = new ProviderExternalResourceId(providerId, ProviderResourceKind.Track, externalId);
        var sourceTrackId = recordingId.HasValue
            ? new ProviderExternalResourceId("allstarr", ProviderResourceKind.Track, recordingId.Value.ToString("D")) : trackId;
        var routed = await PlanExactAsync<IProviderLyricsCapability>(
            protocol,
            providerId,
            ProviderCapabilityKind.Lyrics,
            "protocol-lyrics-get",
            sourceTrackId, allowedAccountScopes: allowedAccountScopes);
        if (routed.Candidate == null || recordingId.HasValue && routed.Candidate.TrackId == null) return null;
        var canonicalBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{providerId}\n{externalId}"));
        var canonicalId = recordingId ?? new Guid(canonicalBytes.AsSpan(0, 16));
        var outcome = await routed.Candidate.Implementation.FetchLyricsAsync(
            routed.Candidate.Context,
            new ProviderLyricsRequest(
                canonicalId,
                routed.Candidate.TrackId ?? trackId,
                preferredFormat: preferredFormat,
                trackTitle: trackTitle,
                artistNames: artistNames,
                albumTitle: albumTitle,
                durationSeconds: durationSeconds,
                isrc: isrc)
            { Refresh = protocol.RefreshLyrics });
        if (outcome.IsSuccess)
        {
            var result = outcome.RequireValue() with { CacheProvenance = LyricsSearchIndex.AccountProvenance(routed.Candidate.Context.Account) };
            if (!protocol.IsReadOnly && recordingId.HasValue && protocol.Actor?.EffectiveUserId is { } user)
                lyricsChanges?.RecordingChanged(user, recordingId.Value);
            return result.Availability == ProviderLyricsAvailabilityState.Available ||
                result.Versions?.Any(version => version.Availability == ProviderLyricsAvailabilityState.Available) == true ? result : null;
        }
        if (outcome.Error!.Kind is ProviderErrorKind.NotFound or ProviderErrorKind.CapabilityUnavailable or ProviderErrorKind.NotSupported)
            return null;
        ThrowRouteFailure(outcome.Error);
        return null;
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

    internal static Song Map(ProviderTrackMetadata item)
    {
        var artists = item.Artists.Select(artist => artist.Name).ToList();
        return new Song
        {
            Id = ProtocolItemId(item.Id),
            ExternalProvider = PublicProviderId(item.Id),
            ExternalId = item.Id.Value,
            Title = item.Title,
            AlternateTitles = item.AlternateTitles.ToList(),
            IsBestVersion = item.IsBestVersion,
            Artist = artists.FirstOrDefault() ?? string.Empty,
            Artists = artists,
            ArtistId = item.Artists.FirstOrDefault()?.ArtistId is { } primaryArtist
                ? ProtocolItemId(primaryArtist)
                : null,
            ArtistIds = item.Artists
                .Select(artist => artist.ArtistId is { } artistId ? ProtocolItemId(artistId) : string.Empty)
                .ToList(),
            Album = item.AlbumTitle ?? string.Empty,
            AlbumId = item.AlbumId is { } albumId ? ProtocolItemId(albumId) : null,
            Duration = item.Duration.HasValue ? (int)item.Duration.Value.TotalSeconds : null,
            PreciseDuration = item.Duration,
            Bitrate = item.Media?.Bitrate ?? item.Bitrate,
            Size = item.Size,
            Container = item.Media?.Container,
            Codec = item.Media?.Codec,
            SampleRate = item.Media?.SampleRate,
            BitDepth = item.Media?.BitDepth,
            Channels = item.Media?.Channels,
            TotalDiscs = item.TotalDiscs,
            Upc = item.Upc,
            MusicalKey = item.MusicalKey,
            Notes = item.Notes,
            ReplayGain = item.ReplayGain,
            Genres = item.Genres.ToList(),
            Isrc = item.Isrc,
            CoverArtUrl = item.Artwork?.PublicUri?.ToString() ?? ProviderArtworkFallback.CoverPath(item.Id.ProviderId),
            CoverArtUrlLarge = item.Artwork?.PublicUri?.ToString() ?? ProviderArtworkFallback.CoverPath(item.Id.ProviderId),
            Track = item.TrackNumber,
            DiscNumber = item.DiscNumber,
            TotalTracks = item.TotalTracks,
            Year = item.Year,
            Genre = item.Genre,
            Bpm = item.Bpm,
            SpotifyId = item.SpotifyId,
            ReleaseDate = item.ReleaseDate,
            AlbumArtist = item.AlbumArtist,
            AlbumArtists = item.AlbumArtists.Select(artist => artist.ArtistId is { } artistId
                ? Map(new ProviderArtistMetadata(artistId, artist.Name))
                : new Artist { Name = artist.Name }).ToList(),
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.Ordinal),
            Composer = item.Composer,
            Label = item.Label,
            Copyright = item.Copyright,
            Contributors = item.Contributors.ToList(),
            ExplicitContentLyrics = item.ExplicitContentLyrics ?? (item.IsExplicit switch
            {
                true => 1,
                false => 0,
                null => null
            }),
            IsLocal = false
        };
    }

    private async Task<Song> EnrichRelationshipsAsync(
        ProviderRouteCandidate<IProviderMetadataCapability> candidate,
        ProviderTrackMetadata item)
    {
        var song = Map(item);
        if (!string.IsNullOrWhiteSpace(song.AlbumId) &&
            song.ArtistIds.All(id => !string.IsNullOrWhiteSpace(id)))
            return song;

        async Task<IReadOnlyList<T>> Search<T>(Func<Task<ProviderOutcome<ProviderPage<T>>>> action)
        {
            try
            {
                var outcome = await action();
                return outcome.IsSuccess ? outcome.RequireValue().Items : [];
            }
            catch (OperationCanceledException) when (candidate.Context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                logger?.LogDebug(
                    "Optional metadata relationship enrichment failed for provider {ProviderId}",
                    candidate.Provider.Id);
                return [];
            }
        }

        var missingArtists = item.Artists
            .Where(artist => artist.ArtistId == null)
            .Select(artist => artist.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(RelationshipSearchLimit)
            .Select(name => Search(() => candidate.Implementation.SearchArtistsAsync(
                candidate.Context,
                new ProviderMetadataSearchRequest(name, new ProviderPageRequest(RelationshipSearchLimit)))))
            .ToArray();
        var albumTask = item.AlbumId == null && !string.IsNullOrWhiteSpace(item.AlbumTitle)
            ? Search(() => candidate.Implementation.SearchAlbumsAsync(
                candidate.Context,
                new ProviderMetadataSearchRequest(
                    item.AlbumTitle,
                    new ProviderPageRequest(RelationshipSearchLimit))))
            : Task.FromResult<IReadOnlyList<ProviderAlbumMetadata>>([]);

        var artistTask = Task.WhenAll(missingArtists);
        await Task.WhenAll(artistTask, albumTask);
        return EnrichRelationships(
            song,
            await albumTask,
            (await artistTask).SelectMany(artists => artists));
    }

    private static Song EnrichRelationships(
        Song song,
        IEnumerable<ProviderAlbumMetadata> albums,
        IEnumerable<ProviderArtistMetadata> artists)
    {
        ProviderAlbumMetadata? album = null;
        if (string.IsNullOrWhiteSpace(song.AlbumId) && !string.IsNullOrWhiteSpace(song.Album))
        {
            var artistNames = song.Artists
                .Append(song.AlbumArtist)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matches = albums.Where(candidate =>
                    candidate.Title.Equals(song.Album, StringComparison.OrdinalIgnoreCase) &&
                    candidate.Artists.Any(credit => artistNames.Contains(credit.Name)))
                .Take(2)
                .ToArray();
            if (matches.Length == 1)
            {
                album = matches[0];
                song.AlbumId = ProtocolItemId(album.Id);
            }
        }

        for (var index = 0; index < song.Artists.Count && index < song.ArtistIds.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(song.ArtistIds[index])) continue;
            var name = song.Artists[index];
            var ids = artists
                .Where(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(candidate => candidate.Id)
                .Concat((album?.Artists ?? [])
                    .Where(credit => credit.ArtistId != null &&
                                     credit.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .Select(credit => credit.ArtistId!))
                .Distinct()
                .Take(2)
                .ToArray();
            if (ids.Length == 1) song.ArtistIds[index] = ProtocolItemId(ids[0]);
        }

        if (song.ArtistIds.Count > 0 && !string.IsNullOrWhiteSpace(song.ArtistIds[0]))
            song.ArtistId = song.ArtistIds[0];
        return song;
    }

    internal static Album Map(ProviderAlbumMetadata item)
    {
        var artists = item.Artists.Select(artist => artist.ArtistId is { } creditId
            ? Map(new ProviderArtistMetadata(creditId, artist.Name))
            : new Artist { Name = artist.Name }).ToList();
        var songs = item.Tracks.Select(Map).ToList();
        foreach (var song in songs)
        {
            song.AlbumId ??= ProtocolItemId(item.Id);
            if (string.IsNullOrWhiteSpace(song.Album))
                song.Album = item.Title;
            song.ReleaseDate ??= item.ReleaseDate;
            if (song.Year is null or <= 0) song.Year = item.Year ?? ReleaseYear(item.ReleaseDate);
            song.TotalTracks ??= item.TrackCount;
            if (string.IsNullOrWhiteSpace(song.AlbumArtist))
                song.AlbumArtist = item.Artists.FirstOrDefault()?.Name;
            if (song.AlbumArtists.Count == 0)
                song.AlbumArtists = artists.ToList();
        }

        return new Album
        {
            Id = ProtocolItemId(item.Id),
            ExternalProvider = PublicProviderId(item.Id),
            ExternalId = item.Id.Value,
            Title = item.Title,
            Artist = item.Artists.FirstOrDefault()?.Name ?? string.Empty,
            ArtistId = item.Artists.FirstOrDefault()?.ArtistId is { } artistId
                ? ProtocolItemId(artistId)
                : null,
            Artists = artists,
            Label = item.Label,
            IsExplicit = item.IsExplicit,
            Upc = item.Upc,
            Edition = item.Edition,
            ReleaseType = item.ReleaseType,
            ExclusionReason = item.ExclusionReason,
            Notes = item.Notes,
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.Ordinal),
            LastFmUrl = item.LastFmUrl,
            SongCount = item.TrackCount is > 0 ? item.TrackCount : null,
            CoverArtUrl = item.Artwork?.PublicUri?.ToString() ?? ProviderArtworkFallback.CoverPath(item.Id.ProviderId),
            Year = item.Year,
            ReleaseDate = item.ReleaseDate,
            Genre = item.Genre,
            Songs = songs,
            IsLocal = false
        };
    }

    internal static Artist Map(ProviderArtistMetadata item) => new()
    {
        Id = ProtocolItemId(item.Id),
        ExternalProvider = PublicProviderId(item.Id),
        ExternalId = item.Id.Value,
        Name = item.Name,
        Genres = item.Genres.ToList(),
        Biography = item.Biography,
        ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.Ordinal),
        LastFmUrl = item.LastFmUrl,
        ImageUrl = item.Artwork?.PublicUri?.ToString(),
        IsLocal = false
    };

    private static string PublicProviderId(ProviderExternalResourceId id) =>
        id.ProviderId == ProviderIds.AppleMusicKit && !allstarr.Core.Providers.AppleMusicKit.AppleMusicKitMetadataCapabilityAdapter.IsLibrary(id.Value)
            ? ProviderIds.AppleDownload : id.ProviderId;

    private static int? ReleaseYear(string? date) =>
        date?.Length >= 4 && int.TryParse(date[..4], out var year) && year > 0 ? year : null;

    internal static string ProtocolItemId(ProviderExternalResourceId id) =>
        $"ext-{PublicProviderId(id)}-{id.ResourceKind switch
        {
            ProviderResourceKind.Track => "song",
            ProviderResourceKind.Album => "album",
            ProviderResourceKind.Artist => "artist",
            ProviderResourceKind.Playlist => "playlist",
            _ => throw new ArgumentOutOfRangeException(nameof(id), id.ResourceKind, "Unsupported protocol resource kind.")
        }}-{id.Value}";

    internal static ExternalPlaylist Map(ProviderPlaylistSummary item) => new()
    {
        Id = ProtocolItemId(item.Id),
        Provider = PublicProviderId(item.Id),
        ExternalId = item.Id.Value,
        Name = item.Name,
        Description = item.Description,
        CuratorName = item.Owner.DisplayName,
        TrackCount = item.TrackCount ?? 0,
        Duration = item.DurationSeconds ?? 0,
        CoverUrl = item.Artwork?.PublicUri?.ToString(),
        CreatedDate = item.CreatedDate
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
