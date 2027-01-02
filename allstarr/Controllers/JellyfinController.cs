using allstarr.Providers.Spotify;
using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using Microsoft.AspNetCore.RateLimiting;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Services.Local;
using allstarr.Services.Jellyfin;
using allstarr.Services.Scrobbling;
using allstarr.Services.Admin;
using allstarr.Filters;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Protocols;
using allstarr.Providers.Contracts;
using allstarr.Core.Favorites;
using allstarr.Core.Playback;
using allstarr.Core.Matching;
using allstarr.Core.Music;

namespace allstarr.Controllers;

// Jellyfin remains the authentication authority while Allstarr augments its music surface.
[ServiceFilter(typeof(JellyfinItemResponseFilter))]
[ApiController]
[Route("")]
[ServiceFilter(typeof(JellyfinAuthFilter), Order = int.MinValue)]
[ServiceFilter(typeof(ProtocolExecutionContextFilter), Order = int.MinValue + 1)]
[EmptyMusicListing(Order = int.MinValue + 2)]
[ServiceFilter(typeof(CleanOnlyProtocolFilter), Order = int.MinValue + 2)]
public partial class JellyfinController : ControllerBase
{
    private readonly JellyfinSettings _settings;
    private readonly SpotifyImportSettings _spotifySettings;
    private readonly ScrobblingSettings _scrobblingSettings;
    private readonly ILocalLibraryService _localLibraryService;
    private readonly JellyfinResponseBuilder _responseBuilder;
    private readonly IJellyfinSearchProtocolAdapter _searchProtocolAdapter;
    private readonly IJellyfinItemProtocolAdapter _itemProtocolAdapter;
    private readonly IJellyfinImageProtocolAdapter _imageProtocolAdapter;
    private readonly IJellyfinLyricsProtocolAdapter _lyricsProtocolAdapter;
    private readonly IJellyfinInteractionProtocolAdapter _interactionProtocolAdapter;
    private readonly JellyfinVirtualPlaylistProtocolAdapter _virtualPlaylistProtocolAdapter;
    private readonly ProtocolStreamingResponseAdapter _streamingResponseAdapter;
    private readonly MusicSearchService _musicSearch;
    private readonly ProviderStreamOpener _streamOpener;
    private readonly MusicMixService _musicMix;
    private readonly LibraryRadio _libraryRadio;
    private readonly JellyfinProxyService _proxyService;
    private readonly JellyfinSessionManager _sessionManager;
    private readonly IProtocolLyricsResolver _protocolLyricsResolver;
    private readonly ScrobblingHelper? _scrobblingHelper;
    private readonly IApplicationCache _cache;
    private readonly IMediaAssetResolver _mediaAssets;
    private readonly IConfiguration _configuration;
    private readonly ILogger<JellyfinController> _logger;
    private readonly MusicFavorites _favorites;
    private readonly FavoriteViewReader? _favoriteViews;
    private readonly MusicPlaybackObservations _playbackObservations;
    private readonly UpcomingSongPreparation? _upcomingSongs;
    private readonly IProtocolProviderGateway _providerGateway;
    private readonly IBackendLibraryAccessResolver? _libraryAccess;
    private readonly ILibraryIndexService? _libraryIndex;
    private readonly MixCoverImageService _mixCoverImages;
    private readonly ApplicationCacheRequestCoalescer _imageRequests;

    public JellyfinController(
        IOptions<JellyfinSettings> settings,
        IOptions<SpotifyImportSettings> spotifySettings,
        IOptions<ScrobblingSettings> scrobblingSettings,
        ILocalLibraryService localLibraryService,
        JellyfinResponseBuilder responseBuilder,
        IJellyfinSearchProtocolAdapter searchProtocolAdapter,
        IJellyfinItemProtocolAdapter itemProtocolAdapter,
        IJellyfinImageProtocolAdapter imageProtocolAdapter,
        IJellyfinLyricsProtocolAdapter lyricsProtocolAdapter,
        IJellyfinInteractionProtocolAdapter interactionProtocolAdapter,
        JellyfinVirtualPlaylistProtocolAdapter virtualPlaylistProtocolAdapter,
        ProtocolStreamingResponseAdapter streamingResponseAdapter,
        MusicSearchService musicSearch,
        ProviderStreamOpener streamOpener,
        MusicMixService musicMix,
        LibraryRadio libraryRadio,
        JellyfinProxyService proxyService,
        JellyfinSessionManager sessionManager,
        IApplicationCache cache,
        IMediaAssetResolver mediaAssets,
        IProtocolLyricsResolver protocolLyricsResolver,
        IConfiguration configuration,
        ILogger<JellyfinController> logger,
        IProtocolProviderGateway providerGateway,
        ScrobblingHelper? scrobblingHelper = null,
        IFavoriteActionPipeline? favoriteActions = null,
        IPlaybackSignalPipeline? playbackSignals = null,
        IBackendLibraryAccessResolver? libraryAccess = null,
        ILibraryIndexService? libraryIndex = null,
        FavoriteViewReader? favoriteViews = null,
        UpcomingSongPreparation? upcomingSongs = null,
        MixCoverImageService? mixCoverImages = null, ApplicationCacheRequestCoalescer? imageRequests = null)
    {
        _imageRequests = imageRequests ?? new(new ApplicationCacheActivityMetrics());
        _settings = settings.Value;
        _mixCoverImages = mixCoverImages ?? new MixCoverImageService();
        _libraryIndex = libraryIndex;
        _favoriteViews = favoriteViews;
        _upcomingSongs = upcomingSongs;
        _libraryAccess = libraryAccess;
        _spotifySettings = spotifySettings.Value;
        _scrobblingSettings = scrobblingSettings.Value;
        _localLibraryService = localLibraryService;
        _responseBuilder = responseBuilder;
        _searchProtocolAdapter = searchProtocolAdapter;
        _itemProtocolAdapter = itemProtocolAdapter;
        _imageProtocolAdapter = imageProtocolAdapter;
        _lyricsProtocolAdapter = lyricsProtocolAdapter;
        _interactionProtocolAdapter = interactionProtocolAdapter;
        _virtualPlaylistProtocolAdapter = virtualPlaylistProtocolAdapter;
        _streamingResponseAdapter = streamingResponseAdapter;
        _musicSearch = musicSearch;
        _streamOpener = streamOpener;
        _musicMix = musicMix;
        _libraryRadio = libraryRadio;
        _proxyService = proxyService;
        _sessionManager = sessionManager;
        _protocolLyricsResolver = protocolLyricsResolver;
        _scrobblingHelper = scrobblingHelper;
        _cache = cache;
        _mediaAssets = mediaAssets;
        _configuration = configuration;
        _logger = logger;
        _favorites = new MusicFavorites(favoriteActions, logger);
        _playbackObservations = new MusicPlaybackObservations(playbackSignals, logger);
        _providerGateway = providerGateway;

        if (string.IsNullOrWhiteSpace(_settings.Url))
        {
            throw new InvalidOperationException("JELLYFIN_URL environment variable is not set");
        }
    }

    private Task<Song?> GetProviderSongAsync(string provider, string externalId) =>
        _providerGateway.GetSongAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId);

    // A page about a song shows what its service says about it, which a search's line doesn't have.
    private Task<Song?> GetProviderSongPageAsync(string provider, string externalId) =>
        _providerGateway is ProtocolProviderGateway gateway
            ? gateway.GetSongPageAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId)
            : GetProviderSongAsync(provider, externalId);

    // A source that is cooling down, failing or slow gives way to the saved album or another source's copy quickly.
    // Every album item and song list is read here, so they all count the songs this listener's list shows.
    private async Task<Album?> GetProviderAlbumAsync(
        string provider,
        string externalId,
        CancellationToken cancellationToken = default) =>
        await ServiceAlbumReads.ReadAsync(_providerGateway, HttpContext.RequireProtocolExecutionContext(), provider, externalId,
            () => SavedAlbumAsync($"ext-{provider}-album-{externalId}", cancellationToken)) is { } album
            ? ServiceAlbumReads.AsListed(album) : null;

    // Albums built from playlist songs can come from a source with no album details; they open to their saved songs.
    private async Task<Album?> SavedAlbumAsync(string albumId, CancellationToken cancellationToken) =>
        HttpContext.GetProtocolExecutionContext() is { } protocol &&
        HttpContext.RequestServices?.GetService<SavedLibraryReader>() is { } reader
            ? await reader.AlbumAsync(protocol, albumId, cancellationToken)
            : null;

    private Task<Artist?> GetProviderArtistAsync(string provider, string externalId) =>
        _providerGateway.GetArtistAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId);

    // A service artist's page also lists the same artist's albums from other services.
    private async Task<List<Album>> GetProviderArtistAlbumsAsync(string provider, string externalId, Task<Artist?>? artist = null) =>
        artist != null && HttpContext.RequestServices.GetService<StreamingArtistCatalog>() is { } catalog
            ? await catalog.AlbumsAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId, artist)
            : MusicAlbumReleases.Collapse(await _providerGateway.GetArtistAlbumsAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId));

    private async Task<(Artist Artist, List<Album> Albums)?> GetProviderArtistPageAsync(string provider, string externalId)
    {
        var artist = await GetProviderArtistAsync(provider, externalId);
        if (artist == null) return null;
        var albums = await GetProviderArtistAlbumsAsync(provider, externalId, Task.FromResult<Artist?>(artist));
        foreach (var album in albums)
        {
            if (string.IsNullOrEmpty(album.Artist)) album.Artist = artist.Name;
            if (string.IsNullOrEmpty(album.ArtistId)) album.ArtistId = artist.Id;
        }
        if (_providerGateway is ProtocolProviderGateway gateway)
            gateway.QueueAlbumPrefetch(HttpContext.RequireProtocolExecutionContext(), albums.Select(album => album.Id));
        return (artist, albums);
    }

    #region Items

    [HttpGet("Items/{itemId}", Order = 10)]
    [HttpGet("Users/{userId}/Items/{itemId}", Order = 10)]
    public async Task<IActionResult> GetItem(string itemId, string? userId = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return _responseBuilder.CreateError(400, "Missing item ID");
        }

        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(itemId))
        {
            return await _virtualPlaylistProtocolAdapter.ReadItemAsync(
                       HttpContext.RequireProtocolExecutionContext(), itemId, HttpContext.RequestAborted)
                   ?? _responseBuilder.CreateError(404, "Playlist not found");
        }

        var durable = await _virtualPlaylistProtocolAdapter.ReadItemAsync(
            HttpContext.RequireProtocolExecutionContext(), itemId, HttpContext.RequestAborted);
        if (durable != null) return durable;

        var linkedPlaylist = _spotifySettings.Enabled
            ? _spotifySettings.GetPlaylistByJellyfinId(itemId)
            : null;
        if (linkedPlaylist != null)
        {
            var projection = await _virtualPlaylistProtocolAdapter.ReadItemBySourceAsync(
                HttpContext.RequireProtocolExecutionContext(),
                "spotify",
                linkedPlaylist.Id,
                itemId,
                HttpContext.RequestAborted);
            if (projection != null) return projection;
        }

        if (PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            return await GetPlaylistAsAlbum(itemId);
        }

        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(itemId);
        if (isExternal && type == "song" && await ResolveKnownNativeTrackAsync(itemId) is { } nativeId)
        {
            itemId = nativeId;
            isExternal = false;
        }

        if (isExternal)
        {
            return await GetExternalItem(provider!, type, externalId!, HttpContext.RequestAborted);
        }

        // Proxy to Jellyfin with the client's query string, in the route shape Jellyfin 12 answers whichever one the
        // client used.
        var endpoint = !string.IsNullOrWhiteSpace(userId)
            ? JellyfinItemRoutes.Item(userId, itemId, Request.QueryString.Value)
            : $"Items/{Uri.EscapeDataString(itemId)}{Request.QueryString.Value}";

        var (result, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        if (statusCode == 200 && result != null)
        {
            await RememberNativeCatalogTypesAsync(result.RootElement);
            if (result.RootElement.ValueKind == JsonValueKind.Object &&
                result.RootElement.TryGetProperty("Type", out var kind) && kind.ValueEquals("Playlist"))
            {
                var item = JsonNode.Parse(result.RootElement.GetRawText())!.AsObject();
                if (await AddStreamedSongsToSummariesAsync([item], HttpContext.RequireProtocolExecutionContext()))
                {
                    result.Dispose();
                    return HandleProxyResponse(JsonDocument.Parse(item.ToJsonString()), statusCode);
                }
            }
        }

        return HandleProxyResponse(result, statusCode);
    }

    private async Task<IActionResult> GetExternalItem(string provider, string? type, string externalId, CancellationToken cancellationToken = default)
    {
        switch (type)
        {
            case "song":
                var song = await GetProviderSongPageAsync(provider, externalId);
                if (song == null) return _itemProtocolAdapter.ShapeNotFound("Song");
                return _itemProtocolAdapter.ShapeSong(song);

            case "album":
                using (ServiceAlbumReads.Watch(_logger, "album item", provider))
                {
                    var album = await GetProviderAlbumAsync(provider, externalId, cancellationToken);
                    if (album == null) return _itemProtocolAdapter.ShapeNotFound("Album");
                    using (RequestTiming.Current?.Stage("render")) return _itemProtocolAdapter.ShapeAlbum(album);
                }

            case "artist":
                return await GetProviderArtistPageAsync(provider, externalId) is { } page
                    ? _itemProtocolAdapter.ShapeArtist(page.Artist, page.Albums) : _itemProtocolAdapter.ShapeNotFound("Artist");

            default:
                var s = await GetProviderSongPageAsync(provider, externalId);
                if (s != null) return _itemProtocolAdapter.ShapeSong(s);

                var alb = await GetProviderAlbumAsync(provider, externalId, cancellationToken);
                if (alb != null) return _itemProtocolAdapter.ShapeAlbum(alb);

                return _itemProtocolAdapter.ShapeNotFound("Item");
        }
    }

    private enum ExternalArtistRelation
    {
        All,
        AlbumArtist,
        ContributingArtist
    }

    private async Task<IActionResult> GetExternalChildItems(
        string provider,
        string type,
        string externalId,
        string? includeItemTypes,
        CancellationToken cancellationToken = default,
        string? selectedArtistId = null,
        ExternalArtistRelation artistRelation = ExternalArtistRelation.All)
    {
        using var merging = type == "album" ? RequestTiming.Current?.Stage("merge") : null;
        var items = await ReadExternalChildRowsAsync(provider, type, externalId, includeItemTypes,
            cancellationToken, selectedArtistId, artistRelation);
        if (items != null) items = await WithLibraryCopiesAsync(items, cancellationToken);
        return items == null ? _responseBuilder.CreateError(404, "Album not found") :
            await ShapeProviderQueryAsync(items, "ParentIndexNumber,IndexNumber,SortName", oneAlbum: type == "album");
    }

    #endregion

    #region Artists

    [HttpGet("Artists", Order = 1)]
    [HttpGet("Artists/AlbumArtists", Order = 1)]
    public async Task<IActionResult> GetArtists(
        [FromQuery] string? searchTerm,
        [FromQuery] int limit = 50,
        [FromQuery] int startIndex = 0)
    {
        if (IsFavoritesOnlyRequest())
            return await ReadFavoriteItemsAsync(searchTerm, "MusicArtist", startIndex, limit, null,
                Request.Path.Value?.TrimStart('/'));

        _logger.LogDebug("GetArtists called: searchTerm={SearchTerm}, limit={Limit}", searchTerm, limit);

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            return await ReadArtistSearchAsync(searchTerm.Trim().Trim('"'), limit);
        }

        // Clean-only projection must keep its JSON input uncompressed.
        if (HttpContext.GetProtocolExecutionContext()?.Policy?.Preferences.ExplicitFilter is null or "CleanOnly")
        {
            var endpoint = $"{Request.Path.Value?.TrimStart('/') ?? "Artists"}{Request.QueryString}";
            var (result, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
            return HandleProxyResponse(result, statusCode);
        }
        return await RelayCurrentRequestAsync(Request.Path.Value?.TrimStart('/') ?? "Artists");
    }

    private async Task<(JsonDocument? Body, int StatusCode)> GetLocalArtistsResultForCurrentRequest(string cleanQuery)
    {
        var endpoint = Request.Path.Value?.TrimStart('/') ?? "Artists";

        var queryParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in Request.Query)
        {
            queryParams[kvp.Key] = kvp.Value.ToString();
        }

        // Normalize recovered SearchTerm while preserving every other client parameter.
        queryParams["SearchTerm"] = cleanQuery;
        queryParams["StartIndex"] = "0";
        queryParams["Limit"] = int.MaxValue.ToString(CultureInfo.InvariantCulture);

        _logger.LogDebug(
            "SEARCH TRACE: local artists proxy request endpoint='{Endpoint}' query='{SafeQuery}'",
            endpoint,
            ToSafeQueryStringForLogs(queryParams));

        return await ReadSearchedLibrariesAsync(endpoint, queryParams, "Items", default);
    }

    // This lower-priority route must not shadow /Artists/AlbumArtists.
    [HttpGet("Artists/{artistIdOrName}", Order = 10)]
    public async Task<IActionResult> GetArtist(string artistIdOrName)
    {
        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(artistIdOrName);

        if (isExternal)
            return await GetProviderArtistPageAsync(provider!, externalId!) is { } page
                ? _responseBuilder.CreateArtistResponse(page.Artist, page.Albums)
                : _responseBuilder.CreateError(404, "Artist not found");

        var (jellyfinArtist, statusCode) = await _proxyService.GetArtistAsync(artistIdOrName, Request.Headers);
        return HandleProxyResponse(jellyfinArtist, statusCode);
    }

    #endregion

    #region Favorites

    [HttpPost("Users/{userId}/FavoriteItems/{itemId}")]
    [HttpPost("UserFavoriteItems/{itemId}")]
    public async Task<IActionResult> MarkFavorite(string itemId, string? userId = null)
    {
        (itemId, userId) = await FavoriteTargetAsync(itemId, userId);

        _logger.LogDebug("MarkFavorite called: userId={UserId}, itemId={ItemId}, route={Route}",
            userId, itemId, Request.Path);

        var (isExternal, provider, type, externalId) =
            _localLibraryService.ParseExternalId(itemId);
        if (isExternal && type == "song" && !await KnownExternalSongAsync(provider, externalId))
            return NotFound(new { error = "The song was not found." });
        if (isExternal || PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            await RecordFavoriteEventSafelyAsync(itemId, FavoriteOperation.Favorite);
            return CreateProtocolResponse(_interactionProtocolAdapter.ShapeFavorite(itemId, true));
        }

        var endpoint = FavoriteEndpoint(itemId, userId);
        _logger.LogDebug("Proxying favorite request to Jellyfin: {Endpoint}", endpoint);

        var (result, statusCode) = await _proxyService.PostJsonAsync(endpoint, "{}", Request.Headers);

        if (statusCode is >= 200 and < 300)
        {
            NoteFavoriteChange(itemId, true);
            await RecordFavoriteEventSafelyAsync(itemId, FavoriteOperation.Favorite);
        }

        return HandleProxyResponse(result, statusCode);
    }

    [HttpDelete("Users/{userId}/FavoriteItems/{itemId}")]
    [HttpDelete("UserFavoriteItems/{itemId}")]
    public async Task<IActionResult> UnmarkFavorite(string itemId, string? userId = null)
    {
        (itemId, userId) = await FavoriteTargetAsync(itemId, userId);

        _logger.LogDebug("UnmarkFavorite called: userId={UserId}, itemId={ItemId}, route={Route}",
            userId, itemId, Request.Path);

        // External favorite state is logical only. Managed-file removal is a separate explicit action.
        var (isExternal, _, _, _) =
            _localLibraryService.ParseExternalId(itemId);
        if (isExternal || PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            await RecordFavoriteEventSafelyAsync(itemId, FavoriteOperation.Unfavorite);
            _logger.LogInformation(
                "Unfavorited external item {ItemId}; managed files were preserved",
                itemId);

            return CreateProtocolResponse(_interactionProtocolAdapter.ShapeFavorite(itemId, false));
        }

        var endpoint = FavoriteEndpoint(itemId, userId);
        _logger.LogDebug("Proxying unfavorite request to Jellyfin: {Endpoint}", endpoint);

        var (result, statusCode) = await _proxyService.DeleteAsync(endpoint, Request.Headers);

        if (statusCode is >= 200 and < 300)
        {
            NoteFavoriteChange(itemId, false);
            await RecordFavoriteEventSafelyAsync(itemId, FavoriteOperation.Unfavorite);
        }

        return HandleProxyResponse(result, statusCode);
    }

    // A service's song the library has is a heart on the library's own copy.
    private async Task<(string ItemId, string UserId)> FavoriteTargetAsync(string itemId, string? userId)
    {
        if (LocalLibraryService.ParseExternalResource(itemId).type == "song" && await ResolveKnownNativeTrackAsync(itemId) is { } native)
            itemId = native;
        return (itemId, string.IsNullOrEmpty(userId) ? Request.Query["userId"].ToString() : userId);
    }

    private static string FavoriteEndpoint(string itemId, string userId) =>
        userId.Length == 0 ? $"UserFavoriteItems/{itemId}" : $"UserFavoriteItems/{itemId}?userId={userId}";

    private void NoteFavoriteChange(string itemId, bool favorite)
    {
        if (HttpContext.GetProtocolExecutionContext() is { } context && !string.IsNullOrEmpty(context.VerifiedBackendPrincipalId))
            _sessionManager.NoteFavoriteChange(context.BackendInstanceId, context.VerifiedBackendPrincipalId, itemId, favorite);
    }

    // A heart on a song a service says does not exist would only leave a placeholder row in favourites, so it is refused
    // as a made-up library id is. A service that cannot be reached right now still takes the heart, and so does an id of a
    // source no installed service reads any more (version 2's default source), so a favourites sync never stalls on it.
    private async Task<bool> KnownExternalSongAsync(string? provider, string? externalId)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(externalId)) return false;
        if (HttpContext.RequestServices.GetService<IProviderRegistry>() is not { } registry ||
            !registry.TryGet(registry.ResolveProviderId(provider), out _)) return true;
        var protocol = HttpContext.RequireProtocolExecutionContext();
        try
        {
            return await _providerGateway.GetSongAsync(protocol, provider, externalId) != null;
        }
        catch (HttpRequestException) { return true; }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or
            InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task RecordFavoriteEventSafelyAsync(string itemId, FavoriteOperation operation)
    {
        if (!CanRunOptionalUserScopedWork()) return;
        await _favorites.RecordAsync(HttpContext.RequireProtocolExecutionContext(), itemId, operation,
            Request.Headers, HttpContext.RequestAborted);
        await FollowFavoriteArtistSafelyAsync(itemId, operation == FavoriteOperation.Favorite);
    }

    // Favouriting an artist follows it for new releases and unfavouriting stops, so one action works in every app.
    // Anything that isn't an artist is left alone, and a follow that fails never fails the favourite.
    private async Task FollowFavoriteArtistSafelyAsync(string itemId, bool followed)
    {
        var (isExternal, _, type, _) = _localLibraryService.ParseExternalId(itemId);
        if (isExternal && type != "artist" || PlaylistIdHelper.IsExternalPlaylist(itemId) ||
            HttpContext.RequestServices.GetService<Core.ClientApi.ReleaseReader>() is not { } releases) return;
        try { await releases.FollowAsync(HttpContext, HttpContext.RequireProtocolExecutionContext(), itemId, followed); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Following the favourited artist {ItemId} failed", itemId);
        }
    }

    #endregion

    #region Recommendations & Instant Mix

    private const int MaximumSuggestions = 500;

    [HttpGet("Items/{itemId}/Similar")]
    [HttpGet("Albums/{itemId}/Similar")]
    [HttpGet("Songs/{itemId}/Similar")]
    [HttpGet("Artists/{itemId}/Similar")]
    public Task<IActionResult> GetSimilarItems(
        string itemId,
        [FromQuery] int limit = 50,
        [FromQuery] string? fields = null,
        [FromQuery] string? userId = null)
    {
        limit = Math.Min(limit, MaximumSuggestions);
        return ReadRecommendationAsync(itemId, limit, fields, userId, "similar", () => GetSimilarItemsCoreAsync(itemId, limit, fields, userId));
    }

    private async Task<IActionResult> GetSimilarItemsCoreAsync(string itemId, int limit, string? fields, string? userId)
    {
        var (externalAlbum, albumProvider, albumType, albumId) = _localLibraryService.ParseExternalId(itemId);
        var songOrArtistRoute = Request.Path.Value is { } path &&
            (path.Contains("/Songs/", StringComparison.OrdinalIgnoreCase) || path.Contains("/Artists/", StringComparison.OrdinalIgnoreCase));
        if ((externalAlbum && albumType == "album" || !externalAlbum && !songOrArtistRoute) &&
            await TrySimilarAlbumsAsync(itemId, limit) is { } similarAlbums)
            return similarAlbums;
        if (externalAlbum && albumType == "album")
            return await GetRelatedProviderAlbumsAsync(itemId, albumProvider!, albumId!, limit);

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(itemId);

        if (isExternal)
        {
            if (itemId.Contains("-artist-", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var similarArtists = (await _providerGateway.GetSimilarArtistsAsync(
                            HttpContext.RequireProtocolExecutionContext(), provider!, externalId!, limit))
                        .Take(Math.Max(limit, 0))
                        .Select(_responseBuilder.ConvertArtistToJellyfinItem)
                        .ToList();

                    return SimilarItems(similarArtists);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to get similar artists for external artist {ItemId}", itemId);
                    return SimilarItems([]);
                }
            }

            try
            {
                var similarSongs = await ProjectMixSongsAsync(await _musicMix.SimilarSongsAsync(
                        HttpContext.RequireProtocolExecutionContext(), provider!, externalId!, itemId, limit));

                return SimilarItems(similarSongs);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get similar items for external song {ItemId}", itemId);
                return SimilarItems([]);
            }
        }

        var endpoint = Request.Path.Value?.Contains("/Artists/", StringComparison.OrdinalIgnoreCase) == true
            ? $"Artists/{itemId}/Similar"
            : Request.Path.Value?.Contains("/Albums/", StringComparison.OrdinalIgnoreCase) == true
                ? $"Albums/{itemId}/Similar"
                : $"Items/{itemId}/Similar";

        // Preserve the full query string for Jellyfin's optional similarity parameters.
        if (Request.QueryString.HasValue)
        {
            endpoint = $"{endpoint}{Request.QueryString.Value}";
        }

        // Without similar songs of its own the answer stays empty: Feishin then asks for the instant mix.
        return await WithNewSongsAsync(endpoint, itemId, limit, keepEmpty: true);
    }

    private IActionResult SimilarItems(List<Dictionary<string, object?>> items) =>
        _responseBuilder.CreateJsonResponse(new { Items = items, TotalRecordCount = items.Count, StartIndex = 0 });

    private JellyfinNativeMusicSearch MixNativeSearch()
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        // A read the answer no longer waits for can outlive the request, whose own headers are then used for another one.
        var headers = new HeaderDictionary(Request.Headers.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
        return new JellyfinNativeMusicSearch(
            _ => Task.FromResult<(JsonDocument?, int)>((null, 200)),
            (id, token) => _proxyService.GetJsonAsync(
                JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, id),
                null, headers, token));
    }

    private async Task<List<Dictionary<string, object?>>> ProjectMixSongsAsync(IReadOnlyList<Song> songs)
    {
        var entries = await _musicSearch.ProjectSongsAsync(HttpContext.RequireProtocolExecutionContext(), songs,
            MixNativeSearch(), HttpContext.RequestAborted);
        return entries.Select(RenderSearchEntry).ToList();
    }

    [HttpGet("Songs/{itemId}/InstantMix")]
    [HttpGet("Items/{itemId}/InstantMix")]
    [HttpGet("Albums/{itemId}/InstantMix")]
    [HttpGet("Artists/{itemId}/InstantMix")]
    [HttpGet("MusicGenres/{itemId}/InstantMix")]
    [HttpGet("Playlists/{itemId}/InstantMix")]
    public Task<IActionResult> GetInstantMix(
        string itemId,
        [FromQuery] int limit = 50,
        [FromQuery] string? fields = null,
        [FromQuery] string? userId = null)
    {
        limit = Math.Min(limit, MaximumSuggestions);
        return ReadRecommendationAsync(itemId, limit, fields, userId, "instant", () => GetInstantMixCoreAsync(itemId, limit));
    }

    private async Task<IActionResult> GetInstantMixCoreAsync(string itemId, int limit)
    {
        if (JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(itemId))
        {
            return await RelaySynthesizedPlaylistTargetAsync(
                Request.Path.Value!.TrimStart('/'),
                itemId);
        }

        var (isExternal, provider, resourceType, externalId) =
            _localLibraryService.ParseExternalId(itemId);

        if (isExternal)
        {
            if (resourceType is not ("song" or "album" or "artist"))
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!CanRunOptionalUserScopedWork())
            {
                return CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix([]));
            }

            var clock = HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var started = clock.GetTimestamp();
            try
            {
                return CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix(
                    await RadioSongsAsync(provider!, resourceType, externalId!, itemId, limit)));
            }
            catch (OperationCanceledException ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
            {
                var elapsed = clock.GetElapsedTime(started);
                _logger.LogInformation(ex, "Instant mix for external song {ItemId} timed out after {ElapsedMilliseconds} ms; returning 0 songs",
                    itemId, (long)elapsed.TotalMilliseconds);
                return CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix([]));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
            {
                _logger.LogError(ex, "Failed to create instant mix for external song {ItemId}", itemId);
                return CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix([]));
            }
        }

        return await WithNewSongsAsync($"{Request.Path.Value!.TrimStart('/')}{Request.QueryString.Value}", itemId, limit);
    }

    [HttpGet("MusicGenres/InstantMix")]
    public Task<IActionResult> GetMusicGenreInstantMixById(
        [FromQuery] string id,
        [FromQuery] int limit = 50,
        [FromQuery] string? fields = null,
        [FromQuery] string? userId = null)
    {
        var (isExternal, _, _, _) = _localLibraryService.ParseExternalId(id);
        return isExternal || JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(id)
            ? Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden))
            : GetInstantMix(id, limit, fields, userId);
    }

    [HttpGet("Artists/InstantMix", Order = 1)]
    public Task<IActionResult> GetArtistInstantMixById(
        [FromQuery] string id,
        [FromQuery] int limit = 50,
        [FromQuery] string? fields = null,
        [FromQuery] string? userId = null)
    {
        return JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(id)
            ? Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden))
            : GetInstantMix(id, limit, fields, userId);
    }

    private bool CanRunOptionalUserScopedWork() =>
        _interactionProtocolAdapter.CanRunOptionalUserWork(HttpContext.GetProtocolExecutionContext());

    private IActionResult CreateProtocolResponse(JellyfinProtocolResponse response) =>
        new ContentResult
        {
            StatusCode = response.StatusCode,
            ContentType = response.ContentType,
            Content = response.Body
        };

    #endregion

    #region System & Proxy

    [HttpGet("System/Info/Public")]
    public async Task<IActionResult> GetPublicSystemInfo()
    {
        var (upstream, statusCode) = await _proxyService.GetJsonAsync(
            "System/Info/Public",
            clientHeaders: Request.Headers);
        using (upstream)
        {
            if (statusCode == StatusCodes.Status200OK && upstream != null &&
                JsonNode.Parse(upstream.RootElement.GetRawText()) is JsonObject publicInfo)
            {
                // Clients must connect back through Allstarr, but every Jellyfin-owned
                // identity and capability field remains authoritative.
                publicInfo["LocalAddress"] = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
                return Content(publicInfo.ToJsonString(), "application/json");
            }

            _logger.LogWarning(
                "Jellyfin public system information returned {StatusCode}; server identity is unavailable",
                statusCode);
            return _responseBuilder.CreateJsonResponse(new
            {
                LocalAddress = $"{Request.Scheme}://{Request.Host}{Request.PathBase}",
                ServerName = "Allstarr",
                Version = AppVersion.Version,
                ProductName = "Allstarr (Jellyfin Proxy)",
                OperatingSystem = Environment.OSVersion.Platform.ToString(),
                StartupWizardCompleted = true
            });
        }
    }

    // Jellyfin sends a browser on to web/. Its page names its scripts and styles relative to that folder, so answering
    // the page itself here made the browser look for them at the root, where nothing was found and the page stayed blank.
    [HttpGet("", Order = 99)]
    public IActionResult ProxyRootRequest() => Redirect("web/");

    private async Task<IActionResult> RelayCurrentRequestAsync(string path)
    {
        var endpoint = Request.QueryString.HasValue
            ? $"{path}{Request.QueryString.Value}"
            : path;
        var upstream = await _proxyService.SendPassthroughResponseAsync(
            Request,
            endpoint,
            HttpContext.RequestAborted);
        return new ProtocolRelayResponseResult(upstream);
    }

    private Task<IActionResult> RelayCurrentRequestToPlaylistTargetAsync(
        string path,
        string playlistId,
        string targetPlaylistId)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(segments, segment =>
            segment.Equals(playlistId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return Task.FromResult<IActionResult>(BadRequest());
        segments[index] = Uri.EscapeDataString(targetPlaylistId);
        return RelayCurrentRequestAsync(string.Join('/', segments));
    }

    private async Task<IActionResult> RelaySynthesizedPlaylistTargetAsync(
        string path,
        string playlistId)
    {
        if (!_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(playlistId))
        {
            return Conflict(new { error = "Playlist is read-only." });
        }

        var route = await _virtualPlaylistProtocolAdapter.ResolveMutationAsync(
            HttpContext.RequireProtocolExecutionContext(),
            playlistId,
            HttpContext.RequestAborted);
        if (route == null) return NotFound();
        if (!route.Writable || string.IsNullOrWhiteSpace(route.TargetPlaylistId))
        {
            return Conflict(new { error = "Playlist is read-only." });
        }

        return await RelayCurrentRequestToPlaylistTargetAsync(
            path, playlistId, route.TargetPlaylistId);
    }

    // The lowest-priority catch-all relays only requests that escaped explicit music routes.
    // Privileged Jellyfin operations are denied at this public proxy boundary.
    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", Route = "{**path}", Order = 100)]
    [EnableRateLimiting(AdminSignInRateLimiting.PolicyName)]
    [NativeSignInFallback]
    public async Task<IActionResult> ProxyRequest(string path)
    {
        if (path.Equals("allstarr", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("allstarr/", StringComparison.OrdinalIgnoreCase))
            return NotFound(allstarr.Core.ClientApi.ClientApiError.ForStatus(404));

        // The slash matters to a browser: without it the page's own scripts are looked up at the root.
        if (path.Equals("web", StringComparison.OrdinalIgnoreCase) && Request.Path.Value?.EndsWith('/') != true)
            return RedirectPermanent("web/" + Request.QueryString.Value);

        // Admin controllers own this namespace; never forward it upstream.
        if (path.StartsWith("api/admin", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Admin route {Path} reached ProxyRequest - this should be handled by admin controllers", path);
            return NotFound(new { error = "Admin endpoint not found" });
        }

        if (path.Contains("session", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("capabilit", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("🔍 SESSION/CAPABILITY REQUEST: {Method} /{Path}{Query}", Request.Method, path,
                MaskSensitiveQueryString(Request.QueryString.Value));
        }
        else
        {
            _logger.LogDebug("ProxyRequest: {Method} /{Path}", Request.Method, path);
        }

        if (BlockedPathPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("BLOCKED: Access denied to admin endpoint: {Path} from {IP}",
                path,
                HttpContext.Connection.RemoteIpAddress);
            return StatusCode(403, new
            {
                error = "Access to administrative endpoints is not allowed through this proxy",
                path = path
            });
        }

        if (await TryEditPlaylistForkAsync(path) is { } playlistFork) return playlistFork;
        if (await TryDeleteWritablePlaylistAsync(path) is { } deletedPlaylist) return deletedPlaylist;
        if (await TryWritablePlaylistAsync(path) is { } writablePlaylist) return writablePlaylist;
        if (HttpMethods.IsGet(Request.Method) && GetExactPlaylistItemsRequestId(path) is { Length: > 0 } playlistId)
            return await ReadPlaylistItemsAsync(path, playlistId);

        var playlistRequestId = GetPlaylistRequestId(path);
        if (!string.IsNullOrEmpty(playlistRequestId) &&
            JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(playlistRequestId) &&
            JellyfinMusicEndpointPolicy.SupportsSynthesizedPlaylistRoute(Request, playlistRequestId))
        {
            return await RelaySynthesizedPlaylistTargetAsync(path, playlistRequestId);
        }

        // Relay non-JSON assets without forcing them through JSON parsing.
        if (path.Contains("/Images/", StringComparison.OrdinalIgnoreCase) ||
            AssetSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            return await RelayCurrentRequestAsync(path);

        // Search requests must reach the merge handlers before transparent fallback.
        return await TrySearchAsync(path) ?? await RelayOrExplainAsync(path);
    }

    private static readonly string[] BlockedPathPrefixes =
    [
        "system/restart", "system/shutdown", "system/configuration", "system/logs", "system/activitylog", "plugins/",
        "scheduledtasks/", "startup/", "users/new", "library/refresh", "library/virtualfolders", "notifications/admin"
    ];

    private static readonly string[] AssetSuffixes =
        [".txt", ".xml", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".m3u8", ".m3u", ".ts"];

    private async Task<IActionResult> ReadPlaylistItemsAsync(string path, string playlistId)
    {
        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(playlistId) || PlaylistIdHelper.IsExternalPlaylist(playlistId))
            return await GetPlaylistTracks(playlistId);

        // A playlist still named in the SpotifyImport:Playlists setting reads through its durable playlist link.
        if (_spotifySettings.Enabled && _spotifySettings.IsSpotifyPlaylist(playlistId))
        {
            _logger.LogDebug("Reading configured Spotify playlist {PlaylistId} through its playlist link", playlistId);
            return await GetPlaylistTracks(playlistId);
        }

        var durable = await _virtualPlaylistProtocolAdapter.ReadItemsAsync(
            HttpContext.RequireProtocolExecutionContext(), playlistId,
            Request.Headers, Request.Query, HttpContext.RequestAborted);
        if (durable != null) return durable;

        _logger.LogDebug("Using transparent Jellyfin passthrough for non-injected playlist {PlaylistId}", playlistId);
        return await ProxyMusicItemsResponseAsync(path + Request.QueryString.Value);
    }

    private async Task<IActionResult?> TrySearchAsync(string path)
    {
        var searchTerm = Request.Query["SearchTerm"].ToString();
        if (string.IsNullOrWhiteSpace(searchTerm)) return null;
        _logger.LogDebug("ProxyRequest intercepting search request: Path={Path}, SearchTerm={SearchTerm}", path, searchTerm);

        if (path.EndsWith("/items", StringComparison.OrdinalIgnoreCase) || path.Equals("items", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Redirecting to SearchItems");
            return await SearchItems(
                searchTerm: searchTerm,
                includeItemTypes: Request.Query["IncludeItemTypes"],
                limit: int.TryParse(Request.Query["Limit"], out var limit) ? limit : 100,
                startIndex: int.TryParse(Request.Query["StartIndex"], out var start) ? start : 0,
                parentId: Request.Query["ParentId"],
                sortBy: Request.Query["SortBy"],
                recursive: Request.Query["Recursive"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase),
                userId: path.Contains("/users/", StringComparison.OrdinalIgnoreCase) && path.Split('/').Length > 2 ? path.Split('/')[2] : null);
        }

        if (path.Contains("/artists", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Redirecting to GetArtists");
            return await GetArtists(
                searchTerm: searchTerm,
                limit: int.TryParse(Request.Query["Limit"], out var limit) ? limit : 50,
                startIndex: int.TryParse(Request.Query["StartIndex"], out var start) ? start : 0);
        }
        return null;
    }

    // Passes the request on as it is and says which kind of failure kept it from an answer.
    private async Task<IActionResult> RelayOrExplainAsync(string path)
    {
        try
        {
            var listsPlaylists = HttpMethods.IsGet(Request.Method) &&
                _spotifySettings.Enabled &&
                Request.Query["IncludeItemTypes"].ToString()
                    .Contains("Playlist", StringComparison.OrdinalIgnoreCase);
            if (!listsPlaylists) return await RelayCurrentRequestAsync(path);

            var (result, statusCode) = await _proxyService.GetJsonAsync(path + Request.QueryString.Value, null, Request.Headers);
            // The media server's own refusal or failure is the answer; anything else without a body has no content.
            if (result == null)
                return statusCode >= StatusCodes.Status400BadRequest ? StatusCode(statusCode) : NoContent();
            // Cloning preserves scalar and array payloads that object deserialization can distort.
            return new JsonResult(result.RootElement.Clone()) { StatusCode = statusCode };
        }
        catch (HttpRequestException httpEx)
        {
            var statusCode = httpEx.StatusCode.HasValue ? (int)httpEx.StatusCode.Value : 502;
            _logger.LogError(httpEx, "HTTP error proxying request to Jellyfin for {Path}: {StatusCode}", path, statusCode);
            return statusCode switch
            {
                404 => NotFound(),
                >= 400 and < 500 => StatusCode(statusCode, new { error = $"Jellyfin returned {statusCode}" }),
                _ => StatusCode(502, new { error = "Failed to connect to Jellyfin server" })
            };
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Proxy request cancelled or timed out for {Path}", path);
            return StatusCode(504, new { error = "Request to Jellyfin timed out" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Proxy request failed for {Path}", path);
            return _responseBuilder.CreateError(502, "Proxy error");
        }
    }

    #endregion

    private (string? deviceId, string? client, string? device, string? version) ExtractDeviceInfo(IHeaderDictionary headers)
    {
        string? deviceId = null;
        string? client = null;
        string? device = null;
        string? version = null;

        // Most clients use X-Emby-Authorization; generic Authorization is the fallback.
        string? authStr = null;
        if (headers.TryGetValue("X-Emby-Authorization", out var embyAuthHeader))
        {
            authStr = embyAuthHeader.ToString();
        }
        else if (headers.TryGetValue("Authorization", out var authHeader))
        {
            authStr = authHeader.ToString();
        }

        if (!string.IsNullOrEmpty(authStr))
        {
            // Jellyfin encodes device fields in its MediaBrowser authorization grammar.
            var parts = authStr.Replace("MediaBrowser ", "").Split(',');
            foreach (var part in parts)
            {
                var kv = part.Trim().Split('=');
                if (kv.Length == 2)
                {
                    var key = kv[0].Trim();
                    var value = kv[1].Trim('"');
                    if (key == "DeviceId") deviceId = value;
                    else if (key == "Client") client = value;
                    else if (key == "Device") device = value;
                    else if (key == "Version") version = value;
                }
            }
        }

        return (deviceId, client, device, version);
    }
}
