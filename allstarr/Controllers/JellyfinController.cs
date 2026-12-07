using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using Microsoft.AspNetCore.RateLimiting;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using allstarr.Models.Domain;
using allstarr.Models.Scrobbling;
using allstarr.Models.Settings;
using allstarr.Models.Subsonic;
using allstarr.Services;
using allstarr.Services.Local;
using allstarr.Services.Jellyfin;
using allstarr.Services.Subsonic;
using allstarr.Services.Spotify;
using allstarr.Services.Scrobbling;
using allstarr.Services.Admin;
using allstarr.Filters;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Protocols;
using allstarr.Core.Capabilities;
using allstarr.Core.Favorites;
using allstarr.Core.Playback;
using allstarr.Core.Intelligence;
using allstarr.Core.Matching;
using SkiaSharp;
using allstarr.Core.Music;

namespace allstarr.Controllers;

// Jellyfin remains the authentication authority while Allstarr augments its music surface.
[ServiceFilter(typeof(JellyfinItemResponseFilter))]
[ApiController]
[Route("")]
[ServiceFilter(typeof(JellyfinAuthFilter), Order = int.MinValue)]
[ServiceFilter(typeof(ProtocolExecutionContextFilter), Order = int.MinValue + 1)]
[ServiceFilter(typeof(CleanOnlyProtocolFilter), Order = int.MinValue + 2)]
public partial class JellyfinController : ControllerBase
{
    private const int MaximumArtworkBytes = 10 * 1024 * 1024;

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
    private readonly IAudioMuseRecommendationClient? _audioMuse;
    private readonly IBackendLibraryAccessResolver? _libraryAccess;
    private readonly IIntelligencePolicyService? _intelligencePolicies;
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
        IAudioMuseRecommendationClient? audioMuse = null,
        IIntelligencePolicyService? intelligencePolicies = null,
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
        _audioMuse = audioMuse;
        _intelligencePolicies = intelligencePolicies;

        if (string.IsNullOrWhiteSpace(_settings.Url))
        {
            throw new InvalidOperationException("JELLYFIN_URL environment variable is not set");
        }
    }

    private Task<Song?> GetProviderSongAsync(
        string provider,
        string externalId,
        CancellationToken cancellationToken = default) =>
        _providerGateway.GetSongAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId);

    private async Task<Album?> GetProviderAlbumAsync(
        string provider,
        string externalId,
        CancellationToken cancellationToken = default) =>
        await _providerGateway.GetAlbumAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId) ??
        await SavedAlbumAsync($"ext-{provider}-album-{externalId}", cancellationToken);

    // Albums built from playlist songs can come from a source with no album details; they open to their saved songs.
    private async Task<Album?> SavedAlbumAsync(string albumId, CancellationToken cancellationToken) =>
        HttpContext.GetProtocolExecutionContext() is { } protocol &&
        HttpContext.RequestServices?.GetService<SavedLibraryReader>() is { } reader
            ? await reader.AlbumAsync(protocol, albumId, cancellationToken)
            : null;

    private Task<Artist?> GetProviderArtistAsync(
        string provider,
        string externalId,
        CancellationToken cancellationToken = default) =>
        _providerGateway.GetArtistAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId);

    // A service artist's page also lists the same artist's albums from other services.
    private async Task<List<Album>> GetProviderArtistAlbumsAsync(
        string provider,
        string externalId,
        CancellationToken cancellationToken = default,
        Task<Artist?>? artist = null) =>
        artist != null && HttpContext.RequestServices.GetService<StreamingArtistCatalog>() is { } catalog
            ? await catalog.AlbumsAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId, artist)
            : MusicAlbumReleases.Collapse(await _providerGateway.GetArtistAlbumsAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId));

    private Task<List<Song>> GetProviderArtistTracksAsync(
        string provider,
        string externalId,
        CancellationToken cancellationToken = default) =>
        _providerGateway.GetArtistTracksAsync(HttpContext.RequireProtocolExecutionContext(), provider, externalId);

    // An album whose source has no art shows the cover of one of its saved songs.
    private async Task<string?> SavedSongCoverAsync(string albumId, CancellationToken cancellationToken)
    {
        foreach (var songId in (await SavedAlbumAsync(albumId, cancellationToken))?.Songs.Take(3).Select(item => item.Id) ?? [])
        {
            var song = _localLibraryService.ParseExternalId(songId);
            if (!song.isExternal || song.type != "song") continue;
            var cover = await GetProviderImageUrlAsync(song.provider!, "song", song.externalId!, cancellationToken);
            if (!ProviderArtworkFallback.IsFallback(song.provider, cover, "song")) return cover;
        }
        return null;
    }

    private async Task<string?> GetProviderImageUrlAsync(
        string provider,
        string resourceKind,
        string externalId,
        CancellationToken cancellationToken)
    {
        using var resolving = allstarr.Core.Operations.RequestTiming.Current?.Stage("resolve");
        var kind = resourceKind switch
        {
            "song" => ProviderResourceKind.Track,
            "album" => ProviderResourceKind.Album,
            "artist" => ProviderResourceKind.Artist,
            "playlist" => ProviderResourceKind.Playlist,
            _ => (ProviderResourceKind?)null
        };
        var protocol = ImageContext(cancellationToken);
        if (protocol?.Actor == null)
        {
            return kind.HasValue
                ? (await _providerGateway.GetPublicArtworkUriAsync(
                    provider, kind.Value, externalId, cancellationToken, storedRecordingOnly: provider == "allstarr"))?.AbsoluteUri
                : null;
        }

        var cover = resourceKind switch
        {
            "song" => await _providerGateway.GetStoredSongArtworkAsync(protocol, provider, externalId) ??
                (await _providerGateway.GetSongAsync(protocol, provider, externalId))?.CoverArtUrl,
            "album" => (await _providerGateway.GetAlbumAsync(protocol, provider, externalId))?.CoverArtUrl,
            "artist" => (await _providerGateway.GetArtistAsync(protocol, provider, externalId))?.ImageUrl,
            "playlist" => (await _providerGateway.GetPlaylistAsync(protocol, provider, externalId))?.CoverUrl,
            _ => null
        };
        // A source that only reads playlists has no song details of its own; the artwork saved with the song still shows.
        if (resourceKind is not ("song" or "album") || !ProviderArtworkFallback.IsFallback(provider, cover, resourceKind) || !kind.HasValue)
            return cover;
        try
        {
            return (await _providerGateway.GetPublicArtworkUriAsync(provider, kind.Value, externalId, cancellationToken))?.AbsoluteUri ?? cover;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogDebug(error, "Stored artwork unavailable for {Provider}/{ExternalId}", provider, externalId);
            return cover;
        }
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

        // Proxy to Jellyfin using the same route shape and query string the client sent.
        var endpoint = !string.IsNullOrWhiteSpace(userId)
            ? $"Users/{userId}/Items/{itemId}"
            : $"Items/{itemId}";

        if (Request.QueryString.HasValue)
        {
            endpoint = $"{endpoint}{Request.QueryString.Value}";
        }

        var (result, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        if (statusCode == 200 && result != null) await RememberNativeCatalogTypesAsync(result.RootElement);

        return HandleProxyResponse(result, statusCode);
    }

    private async Task<IActionResult> GetExternalItem(string provider, string? type, string externalId, CancellationToken cancellationToken = default)
    {
        switch (type)
        {
            case "song":
                var song = await GetProviderSongAsync(provider, externalId, cancellationToken);
                if (song == null) return _itemProtocolAdapter.ShapeNotFound("Song");
                return _itemProtocolAdapter.ShapeSong(song);

            case "album":
                var album = await GetProviderAlbumAsync(provider, externalId, cancellationToken);
                if (album == null) return _itemProtocolAdapter.ShapeNotFound("Album");
                return _itemProtocolAdapter.ShapeAlbum(album);

            case "artist":
                var artist = await GetProviderArtistAsync(provider, externalId, cancellationToken);
                if (artist == null) return _itemProtocolAdapter.ShapeNotFound("Artist");
                var albums = await GetProviderArtistAlbumsAsync(provider, externalId, cancellationToken, Task.FromResult<Artist?>(artist));

                foreach (var a in albums)
                {
                    if (string.IsNullOrEmpty(a.Artist)) a.Artist = artist.Name;
                    if (string.IsNullOrEmpty(a.ArtistId)) a.ArtistId = artist.Id;
                }

                if (_providerGateway is ProtocolProviderGateway gateway)
                    gateway.QueueAlbumPrefetch(HttpContext.RequireProtocolExecutionContext(), albums.Select(album => album.Id));
                return _itemProtocolAdapter.ShapeArtist(artist, albums);

            default:
                var s = await GetProviderSongAsync(provider, externalId, cancellationToken);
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
        using var merging = type == "album" ? allstarr.Core.Operations.RequestTiming.Current?.Stage("merge") : null;
        var items = await ReadExternalChildRowsAsync(provider, type, externalId, includeItemTypes,
            cancellationToken, selectedArtistId, artistRelation);
        return items == null ? _responseBuilder.CreateError(404, "Album not found") :
            await ShapeProviderQueryAsync(items, "ParentIndexNumber,IndexNumber,SortName");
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

        _logger.LogInformation(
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
        {
            var artist = await GetProviderArtistAsync(provider!, externalId!);
            if (artist == null)
            {
                return _responseBuilder.CreateError(404, "Artist not found");
            }

            var albums = await GetProviderArtistAlbumsAsync(provider!, externalId!, artist: Task.FromResult<Artist?>(artist));
            foreach (var a in albums)
            {
                if (string.IsNullOrEmpty(a.Artist)) a.Artist = artist.Name;
                if (string.IsNullOrEmpty(a.ArtistId)) a.ArtistId = artist.Id;
            }

            if (_providerGateway is ProtocolProviderGateway gateway)
                gateway.QueueAlbumPrefetch(HttpContext.RequireProtocolExecutionContext(), albums.Select(album => album.Id));
            return _responseBuilder.CreateArtistResponse(artist, albums);
        }

        var (jellyfinArtist, statusCode) = await _proxyService.GetArtistAsync(artistIdOrName, Request.Headers);
        if (jellyfinArtist == null)
        {
            return HandleProxyResponse(null, statusCode);
        }
        return HandleProxyResponse(jellyfinArtist, statusCode);
    }

    #endregion

    #region Images

    [HttpGet("Items/{itemId}/Images/{imageType}")]
    [HttpGet("Items/{itemId}/Images/{imageType}/{imageIndex}")]
    [HttpHead("Items/{itemId}/Images/{imageType}")]
    [HttpHead("Items/{itemId}/Images/{imageType}/{imageIndex}")]
    public async Task<IActionResult> GetImage(
        string itemId,
        string imageType,
        int imageIndex = 0,
        [FromQuery] int? maxWidth = null,
        [FromQuery] int? maxHeight = null,
        [FromQuery(Name = "tag")] string? tag = null,
        [FromQuery(Name = "format")] string? requestedFormat = null,
        [FromQuery] int? fillWidth = null,
        [FromQuery] int? fillHeight = null,
        [FromQuery] int? width = null,
        [FromQuery] int? height = null)
    {
        maxWidth = new[] { maxWidth, fillWidth, width }.Where(value => value > 0).Min();
        maxHeight = new[] { maxHeight, fillHeight, height }.Where(value => value > 0).Min();
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return NotFound();
        }

        var imageKey = _virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(itemId) || itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)
            ? CacheKeyBuilder.BuildImageVariantKey(itemId, imageType, imageIndex, tag, maxWidth, maxHeight,
                Request.Query["quality"], requestedFormat, HttpContext.GetProtocolExecutionContext()?.Actor?.EffectiveUserId)
            : null;
        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(itemId) || PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            var cover = await _virtualPlaylistProtocolAdapter.GetMixCoverAsync(
                HttpContext.GetProtocolExecutionContext(), itemId, HttpContext.RequestAborted);
            if (cover != null)
                return imageType.Equals("Primary", StringComparison.OrdinalIgnoreCase) && imageIndex == 0
                    ? await _mixCoverImages.CreateResponseAsync(cover, HttpContext, cacheVariant: imageKey) : MissingExternalImage();
        }

        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(itemId))
        {
            var sourceId = await _virtualPlaylistProtocolAdapter.GetImageSourceIdAsync(
                HttpContext.GetProtocolExecutionContext(), itemId, HttpContext.RequestAborted);
            if (sourceId == null) return MissingExternalImage();
            return PlaylistIdHelper.IsExternalPlaylist(sourceId)
                ? await GetPlaylistImage(sourceId, maxWidth, maxHeight, requestedFormat, imageKey, tag)
                : await RelayCurrentRequestToPlaylistTargetAsync(
                    Request.Path.Value!, itemId, sourceId);
        }

        if (PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            return await GetPlaylistImage(itemId, maxWidth, maxHeight, requestedFormat, imageKey, tag);
        }

        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(itemId);

        if (!isExternal)
        {
            return await RelayCurrentRequestAsync(Request.Path.Value!.TrimStart('/'));
        }

        if (type == "artist")
        {
            var url = await ResolveArtistImageUrlAsync(provider!, externalId!, HttpContext.RequestAborted);
            if (url == null) return MissingExternalImage();
            imageKey += ":artist-v1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));
        }

        // An app that draws its own placeholder for a cover that does not exist is answered "no picture" where other
        // apps get the service's mark, and its pictures are remembered apart from theirs. Every address of the native
        // API asks that way; on this route an app says so with standin=0.
        var native = HttpContext.Items.ContainsKey(allstarr.Core.ClientApiV2.V2ArtworkUrls.RequestMark) || Request.Query["standin"] == "0";
        if (native) imageKey += ":native";
        return await CachedImageAsync(imageKey!, provider!, maxWidth ?? maxHeight, requestedFormat, ReadAsync, artist: type == "artist" || native,
            tryAgain: native);

        async Task<ResolvedMediaAsset?> ReadAsync(CancellationToken token)
        {
            try
            {
                var asset = await ResolveExternalImageAsync(provider!, type!, externalId!, retryTransientFailures: true,
                    maxWidth, maxHeight, imageRevision: tag, cancellationToken: token, standIn: !native);
                if (asset != null) return asset;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to fetch cover art for {Provider}/{ExternalId}", provider, externalId); }

            if (type == "artist")
                return await ResolveExternalImageAsync(provider!, type, externalId!, width: maxWidth, height: maxHeight,
                    imageRevision: tag, cancellationToken: token, standIn: !native);

            if (type == "song" && HttpContext.GetProtocolExecutionContext() is { } protocol)
            {
                try
                {
                    var song = await _providerGateway.GetStoredSongAsync(ImageContext(token)!, provider!, externalId!);
                    var album = _localLibraryService.ParseExternalId(song?.AlbumId ?? "");
                    if (album.isExternal && album.type == "album")
                        return await ResolveExternalImageAsync(album.provider!, "album", album.externalId!,
                            width: maxWidth, height: maxHeight, storedOnly: true, imageRevision: tag, cancellationToken: token, standIn: !native);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger.LogDebug(ex, "Stored album artwork unavailable for {ItemId}", itemId); }
            }
            return null;
        }
    }

    [HttpGet("Items/{itemId}/Images/{imageType}/{imageIndex}/{tag}/{format}/{maxWidth}/{maxHeight}/{percentPlayed}/{unplayedCount}")]
    [HttpHead("Items/{itemId}/Images/{imageType}/{imageIndex}/{tag}/{format}/{maxWidth}/{maxHeight}/{percentPlayed}/{unplayedCount}")]
    public Task<IActionResult> GetImageByPath(
        string itemId,
        string imageType,
        int imageIndex,
        string tag,
        string format,
        int maxWidth,
        int maxHeight,
        double percentPlayed,
        int unplayedCount,
        [FromQuery] int? fillWidth = null,
        [FromQuery] int? fillHeight = null,
        [FromQuery] int? width = null,
        [FromQuery] int? height = null) =>
        GetImage(itemId, imageType, imageIndex, maxWidth, maxHeight, tag, format, fillWidth, fillHeight, width, height);

    private async Task<ResolvedMediaAsset?> ResolveExternalImageAsync(
        string provider,
        string resourceKind,
        string resourceId,
        bool retryTransientFailures = false,
        int? width = null,
        int? height = null,
        bool storedOnly = false,
        string? imageRevision = null,
        CancellationToken? cancellationToken = null,
        bool standIn = true)
    {
        var requestToken = cancellationToken ?? HttpContext.RequestAborted;
        var actor = HttpContext.GetProtocolExecutionContext()?.Actor;
        // Separate revisions keep shared source artwork from reusing a listener-scoped saved-song fallback.
        var revision = resourceKind switch
        {
            "album" => JellyfinItemArtwork.AlbumArtRevision + ":source",
            "song" => JellyfinItemArtwork.AlbumArtRevision,
            _ => null
        };
        var sourceRevision = revision;
        string? artistImage = null;
        if (resourceKind == "artist")
        {
            artistImage = await ResolveArtistImageUrlAsync(provider, resourceId, requestToken);
            if (artistImage == null) return null;
            revision = "artist-v1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(artistImage)));
        }
        if (imageRevision != null) revision += ":" + imageRevision;
        // A request that wants no stand-in keeps its pictures apart: a picture is remembered resized, and a resized mark
        // can no longer be told from a cover.
        if (!standIn)
        {
            revision += ":no-stand-in";
            sourceRevision += ":no-stand-in";
        }
        var identity = new MediaAssetIdentity(
            resourceKind is "song" or "album" or "artist" ? null : actor?.EffectiveUserId,
            null,
            provider,
            resourceKind,
            resourceId,
            Revision: revision,
            Width: width > 0 ? width : null,
            Height: height > 0 ? height : null);
        var albumFallback = false;

        async Task<MediaAssetSource?> FetchAsync(CancellationToken token, bool useListenerFallback)
        {
            async Task<MediaAssetSource?> Fetch()
            {
                if (resourceKind == "playlist" &&
                    ImageContext(token) is { Actor: not null } protocol)
                {
                    var artwork = await _providerGateway.ResolvePlaylistArtworkAsync(
                        protocol, provider, resourceId, MaximumArtworkBytes);
                    if (artwork != null)
                        return new MediaAssetSource(artwork.Bytes, artwork.ContentType);
                }

                string? coverUrl;
                if (storedOnly)
                {
                    using var resolving = allstarr.Core.Operations.RequestTiming.Current?.Stage("resolve");
                    coverUrl = (await _providerGateway.GetStoredAlbumAsync(ImageContext(token)!, provider, resourceId))?.CoverArtUrl;
                }
                else coverUrl = artistImage ?? await GetProviderImageUrlAsync(provider, resourceKind, resourceId, token);
                if ((storedOnly || actor == null) && string.IsNullOrWhiteSpace(coverUrl)) return null;
                if (resourceKind == "artist" && coverUrl?.StartsWith("/Items/", StringComparison.Ordinal) == true)
                {
                    var path = coverUrl.Split('?', 2);
                    var libraryId = Uri.UnescapeDataString(path[0].Split('/')[2]);
                    var image = await _proxyService.GetImageAsync(libraryId, maxWidth: width, maxHeight: height,
                        imageTag: path.Length == 2 ? Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(path[1])["tag"].ToString() : null,
                        clientHeaders: Request.Headers).WaitAsync(token);
                    return image.Body != null && image.ContentType != null ? new(image.Body, image.ContentType) : null;
                }
                if (resourceKind == "artist" && await ArtistArtworkCache.IsPlaceholderAsync(_cache, provider, coverUrl)) return null;
                if (resourceKind == "album" && ProviderArtworkFallback.IsFallback(provider, coverUrl, resourceKind))
                {
                    if (storedOnly || actor?.EffectiveUserId == null) return null;
                    if (!useListenerFallback) { albumFallback = true; return null; }
                    if (await SavedSongCoverAsync($"ext-{provider}-album-{resourceId}", token) is { } songCover)
                        coverUrl = songCover;
                }
                if (ProviderArtworkFallback.IsFallback(provider, coverUrl, resourceKind))
                    return standIn ? await ProviderArtworkFallback.ReadAsync(HttpContext.RequestServices, provider,
                        width.HasValue && height.HasValue ? Math.Max(width.Value, height.Value) : width ?? height, token, coverUrl) : null;
                if (!OutboundRequestGuard.TryCreateSafeHttpUri(
                        coverUrl, out var coverUri, out var validationReason) ||
                    coverUri == null)
                {
                    _logger.LogDebug(
                        "No usable external image URL for {Type} {Provider}/{ExternalId}: {Reason}",
                        resourceKind,
                        provider,
                        resourceId,
                        validationReason);
                    return null;
                }

                var originalCoverUri = coverUri;
                coverUri = SelectExternalArtworkVariant(
                    coverUri, provider, width, height);
                using var fetching = allstarr.Core.Operations.RequestTiming.Current?.Stage("fetch");
                HttpResponseMessage response;
                try { response = await _proxyService.HttpClient.GetAsync(coverUri, token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // A transport timeout is transient; a disconnected listener is not retried.
                    response = await _proxyService.HttpClient.GetAsync(coverUri, token);
                }
                using var responseLifetime = response;
                if (response.StatusCode is System.Net.HttpStatusCode.TooManyRequests or
                    System.Net.HttpStatusCode.ServiceUnavailable)
                    throw new HttpRequestException(
                        $"Transient error: {response.StatusCode}", null, response.StatusCode);
                var contentType = response.Content.Headers.ContentType?.MediaType;
                if (!response.IsSuccessStatusCode ||
                    response.Content.Headers.ContentLength > MaximumArtworkBytes ||
                    contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == false)
                    return null;
                await response.Content.LoadIntoBufferAsync(MaximumArtworkBytes, token);
                var bytes = await response.Content.ReadAsByteArrayAsync(token);
                if (resourceKind == "artist" &&
                    !await ArtistArtworkCache.ObserveAsync(_cache, provider, resourceId, coverUrl!, bytes)) return null;
                return new MediaAssetSource(
                    bytes,
                    contentType ?? DetectImageContentType(bytes),
                    response.Headers.ETag?.Tag,
                    response.Content.Headers.LastModified,
                    IsSizeSpecific: coverUri != originalCoverUri);
            }

            return retryTransientFailures
                ? await RetryHelper.RetryWithBackoffAsync(
                    Fetch,
                    _logger,
                    maxRetries: 3,
                    initialDelayMs: 500,
                    cancellationToken: requestToken)
                : await Fetch();
        }

        var shared = await _mediaAssets.ResolveAsync(identity, token => FetchAsync(token, false),
            MaximumArtworkBytes, requestToken);
        if (shared == null && imageRevision != null && resourceKind != "artist")
            shared = await _mediaAssets.ResolveAsync(identity with { Revision = sourceRevision },
                _ => Task.FromResult<MediaAssetSource?>(null), MaximumArtworkBytes, requestToken);
        if (shared != null || !albumFallback || actor?.EffectiveUserId is not { } listener) return shared;
        return await _mediaAssets.ResolveAsync(
            identity with { UserId = listener, Revision = JellyfinItemArtwork.AlbumArtRevision + ":saved" + (imageRevision == null ? "" : ":" + imageRevision) + (standIn ? "" : ":no-stand-in") },
            token => FetchAsync(token, true), MaximumArtworkBytes, requestToken);
    }

    internal static Uri SelectExternalArtworkVariant(
        Uri coverUri,
        string provider,
        int? width,
        int? height)
    {
        var size = width > 0 && height > 0
            ? Math.Min(width.Value, height.Value)
            : width > 0
                ? width.Value
                : height > 0
                    ? height.Value
                    : 0;
        // Spotify keeps each cover at 64, 300 and 640 px and its original size; ask for at least twice a small request.
        if (coverUri.Host.Equals("i.scdn.co", StringComparison.OrdinalIgnoreCase))
        {
            var spotify = Regex.Match(coverUri.AbsolutePath, "^/image/ab67616d(?:00004851|00001e02|0000b273|000082c1)([0-9a-f]+)$",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            return spotify.Success
                ? new UriBuilder(coverUri) { Path = $"/image/ab67616d{(size is > 0 and <= 300 ? "0000b273" : "000082c1")}{spotify.Groups[1].Value}" }.Uri
                : coverUri;
        }
        // Deezer draws a cover at any square size up to 1000 px.
        if (coverUri.Host.EndsWith(".dzcdn.net", StringComparison.OrdinalIgnoreCase))
        {
            var deezerSize = size > 0 ? Math.Clamp(size * 2, 500, 1000) : 1000;
            var deezerPath = Regex.Replace(coverUri.AbsolutePath, @"/\d+x\d+-(?=[^/]+$)", $"/{deezerSize}x{deezerSize}-",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            return deezerPath == coverUri.AbsolutePath ? coverUri : new UriBuilder(coverUri) { Path = deezerPath }.Uri;
        }
        if (size == 0 ||
            !provider.StartsWith("apple", StringComparison.OrdinalIgnoreCase) ||
            !coverUri.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase))
            return coverUri;

        size = Math.Min(size, 3000);
        var path = Regex.Replace(
            coverUri.AbsolutePath,
            @"/\d+x\d+bb(?=\.[^/]+$)",
            $"/{size}x{size}bb",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(50));
        return path == coverUri.AbsolutePath
            ? coverUri
            : new UriBuilder(coverUri) { Path = path }.Uri;
    }

    private async Task<string?> ResolveArtistImageUrlAsync(string provider, string id, CancellationToken token)
    {
        if (await ArtistArtworkCache.ReadResourceAsync(_cache, provider, id) is { } stored)
        {
            var resolved = await ArtistArtworkCache.ResolveAsync(_cache, ImageContext(token), stored);
            if (resolved != null) return resolved;
            var lookupResult = await LookupArtistReleasesAsync(ImageContext(token), provider, id, token);
            if (lookupResult != null)
            {
                await ArtistArtworkCache.PrepareSearchAsync(_cache, ImageContext(token)!, [], [stored], lookupResult.Value.Albums, lookupResult.Value.Tracks);
                return await ArtistArtworkCache.ResolveAsync(_cache, ImageContext(token), stored);
            }
            return null;
        }
        var url = await GetProviderImageUrlAsync(provider, "artist", id, token);
        var created = await ArtistArtworkCache.ReadResourceAsync(_cache, provider, id) ?? new Artist
        { Id = $"ext-{provider}-artist-{id}", ExternalProvider = provider, ExternalId = id, ImageUrl = url };
        var lookup = await LookupArtistReleasesAsync(ImageContext(token), provider, id, token);
        if (lookup != null)
            await ArtistArtworkCache.PrepareSearchAsync(_cache, ImageContext(token)!, [], [created], lookup.Value.Albums, lookup.Value.Tracks);
        else
            await ArtistArtworkCache.RememberAsync(_cache, ImageContext(token), created);
        return await ArtistArtworkCache.ResolveResourceAsync(_cache, ImageContext(token), provider, id, url);
    }

    private async Task<(List<Album> Albums, List<Song> Tracks)?> LookupArtistReleasesAsync(
        ProtocolExecutionContext? protocol, string provider, string externalId, CancellationToken token)
    {
        if (protocol == null) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            var albumsTask = _providerGateway.GetArtistAlbumsAsync(protocol, provider, externalId, 10);
            var tracksTask = _providerGateway.GetArtistTracksAsync(protocol, provider, externalId, 10);
            await Task.WhenAll(albumsTask, tracksTask).WaitAsync(linked.Token);
            return (await albumsTask, await tracksTask);
        }
        catch (Exception error) when (error is not OperationCanceledException || timeout.IsCancellationRequested)
        {
            _logger.LogDebug("Artist release lookup was unavailable for {Provider}/{Id} ({Error})", provider, externalId, error.GetType().Name);
            return null;
        }
    }

    private ProtocolExecutionContext? ImageContext(CancellationToken token)
    {
        var source = HttpContext.GetProtocolExecutionContext();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        return source == null ? null : new(source.Protocol, source.BackendInstanceId, source.VerifiedBackendPrincipalId,
            source.Principal, source.CorrelationId, source.Deadline < deadline ? source.Deadline : deadline, token, source.Client)
        {
            Policy = source.Policy,
            IsReadOnly = source.IsReadOnly,
            RequestedItemId = source.RequestedItemId,
            UseStoredBackendCredentials = source.UseStoredBackendCredentials,
            BackendCredentialReferenceId = source.BackendCredentialReferenceId
        };
    }

    private sealed record CachedArtwork(MediaAssetSource? Image, bool Retry = false);

    private async Task<IActionResult> CachedImageAsync(string key, string provider, int? size, string? requestedFormat,
        Func<CancellationToken, Task<ResolvedMediaAsset?>> read, bool artist = false, bool tryAgain = false)
    {
        var entry = await _cache.GetAsync<CachedArtwork>(key);
        entry ??= await _imageRequests.RunAsync(key, async () =>
        {
            if (await _cache.GetAsync<CachedArtwork>(key) is { } cached) return cached;
            // A disconnected image loader must not cancel the fetch shared by other listeners.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            CachedArtwork result;
            try
            {
                var asset = await read(timeout.Token).WaitAsync(timeout.Token);
                result = new(asset == null ? null : FormatImage(asset, requestedFormat));
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                result = new(artist ? null : await ProviderArtworkFallback.ReadAsync(HttpContext.RequestServices, provider, size,
                    CancellationToken.None), true);
            }
            if (result.Image != null) await _cache.SetAsync(key, result, result.Retry ? TimeSpan.FromSeconds(60) : null);
            return result;
        }, CancellationToken.None);
        if (entry.Image == null) return entry.Retry && tryAgain ? ImageNotReady() : MissingExternalImage();
        if (!entry.Retry) return CreateConditionalImageResponse(entry.Image.Bytes, entry.Image.ContentType);
        Response.Headers.CacheControl = "private, max-age=60";
        return File(entry.Image.Bytes, entry.Image.ContentType);
    }

    private IActionResult CreateFormattedImageResponse(ResolvedMediaAsset asset, string? requestedFormat)
    {
        var image = FormatImage(asset, requestedFormat);
        return image == null ? MissingExternalImage() : CreateConditionalImageResponse(image.Bytes, image.ContentType);
    }

    private MediaAssetSource? FormatImage(
        ResolvedMediaAsset asset,
        string? requestedFormat)
    {
        using var rendering = allstarr.Core.Operations.RequestTiming.Current?.Stage("render");
        var format = requestedFormat?.ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => SKEncodedImageFormat.Jpeg,
            "png" => SKEncodedImageFormat.Png,
            "webp" => SKEncodedImageFormat.Webp,
            _ => (SKEncodedImageFormat?)null
        };
        if (format == null)
            return new(asset.Bytes, asset.ContentType);
        var contentType = format == SKEncodedImageFormat.Jpeg
            ? "image/jpeg"
            : format == SKEncodedImageFormat.Png
                ? "image/png"
                : "image/webp";
        if (HasEncodedImageSignature(asset.Bytes, format.Value))
            return new(asset.Bytes, contentType);

        try
        {
            using var data = SKData.CreateCopy(asset.Bytes);
            using var codec = SKCodec.Create(data);
            var info = codec?.Info;
            if (info is not { Width: > 0, Height: > 0 })
                return null;
            if ((long)info.Value.Width * info.Value.Height > MediaAssetResolver.MaximumDecodedPixels)
                return null;
            using var bitmap = SKBitmap.Decode(codec);
            using var image = bitmap == null ? null : SKImage.FromBitmap(bitmap);
            using var encoded = image?.Encode(format.Value, 90);
            var bytes = encoded?.ToArray();
            if (bytes is { Length: > 0 } && bytes.Length <= MaximumArtworkBytes)
            {
                return new(bytes, contentType);
            }
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Unable to encode requested Jellyfin image format {Format}", requestedFormat);
        }

        return null;
    }

    private static bool HasEncodedImageSignature(
        ReadOnlySpan<byte> bytes,
        SKEncodedImageFormat format) =>
        format switch
        {
            SKEncodedImageFormat.Jpeg => bytes.Length >= 3 &&
                                         bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            SKEncodedImageFormat.Png => bytes.Length >= 8 &&
                                        bytes[..8].SequenceEqual(
                                            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            SKEncodedImageFormat.Webp => bytes.Length >= 12 &&
                                         bytes[..4].SequenceEqual("RIFF"u8) &&
                                         bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
            _ => false
        };

    private static string DetectImageContentType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return "image/png";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            return "image/webp";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        // Extension and legacy metadata fixtures may not expose a reliable upstream
        // content type. JPEG remains the compatibility fallback used by Jellyfin.
        return "image/jpeg";
    }

    private IActionResult MissingExternalImage()
    {
        Response.Headers.CacheControl = "no-store";
        return new ContentResult { StatusCode = StatusCodes.Status404NotFound };
    }

    // The lookup ran out of time, which says nothing about whether a picture exists: an app that asked for no stand-in
    // is told to ask again instead of being told there is none.
    private IActionResult ImageNotReady()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.RetryAfter = "5";
        return new ContentResult { StatusCode = StatusCodes.Status503ServiceUnavailable };
    }

    private IActionResult CreateConditionalImageResponse(byte[] imageBytes, string contentType)
    {
        var response = _imageProtocolAdapter.Shape(
            imageBytes,
            contentType,
            Request.Headers);
        Response.Headers.ETag = response.ETag;
        Response.Headers.CacheControl = "private, max-age=86400";

        if (response.StatusCode == StatusCodes.Status304NotModified)
        {
            return StatusCode(response.StatusCode);
        }

        return File(response.Body!, response.ContentType);
    }

    private async Task<string?> ResolveCurrentSpotifyPlaylistImageTagAsync(string itemId, string imageType)
    {
        try
        {
            var (itemResult, statusCode) = await _proxyService.GetJsonAsync($"Items/{itemId}", null, Request.Headers);
            if (itemResult == null || statusCode != 200)
            {
                _logger.LogDebug(
                    "Skipping Jellyfin {ImageType} image tag resolution for Spotify playlist {PlaylistId}: upstream returned {StatusCode}",
                    imageType,
                    itemId,
                    statusCode);
                return null;
            }

            using var itemDocument = itemResult;
            var imageTag = ExtractImageTag(itemDocument.RootElement, imageType);

            if (!string.IsNullOrWhiteSpace(imageTag))
            {
                _logger.LogDebug(
                    "Resolved current Jellyfin {ImageType} image tag for Spotify playlist {PlaylistId}: {ImageTag}",
                    imageType,
                    itemId,
                    imageTag);
            }

            return imageTag;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "Failed to resolve current Jellyfin {ImageType} image tag for Spotify playlist {PlaylistId}",
                imageType,
                itemId);
            return null;
        }
    }

    #endregion

    #region Favorites

    [HttpPost("Users/{userId}/FavoriteItems/{itemId}")]
    [HttpPost("UserFavoriteItems/{itemId}")]
    public async Task<IActionResult> MarkFavorite(string itemId, string? userId = null)
    {
        if (LocalLibraryService.ParseExternalResource(itemId).type == "song" && await ResolveKnownNativeTrackAsync(itemId) is { } native)
            itemId = native;
        if (string.IsNullOrEmpty(userId))
        {
            userId = Request.Query["userId"].ToString();
        }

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

        var endpoint = $"UserFavoriteItems/{itemId}";
        if (!string.IsNullOrEmpty(userId))
        {
            endpoint = $"{endpoint}?userId={userId}";
        }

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
        if (LocalLibraryService.ParseExternalResource(itemId).type == "song" && await ResolveKnownNativeTrackAsync(itemId) is { } native)
            itemId = native;
        if (string.IsNullOrEmpty(userId))
        {
            userId = Request.Query["userId"].ToString();
        }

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

        var endpoint = $"UserFavoriteItems/{itemId}";
        if (!string.IsNullOrEmpty(userId))
        {
            endpoint = $"{endpoint}?userId={userId}";
        }

        _logger.LogDebug("Proxying unfavorite request to Jellyfin: {Endpoint}", endpoint);

        var (result, statusCode) = await _proxyService.DeleteAsync(endpoint, Request.Headers);

        if (statusCode is >= 200 and < 300)
        {
            NoteFavoriteChange(itemId, false);
            await RecordFavoriteEventSafelyAsync(itemId, FavoriteOperation.Unfavorite);
        }

        return HandleProxyResponse(result, statusCode);
    }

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

    [HttpGet("Items/{itemId}/Similar")]
    [HttpGet("Albums/{itemId}/Similar")]
    [HttpGet("Songs/{itemId}/Similar")]
    [HttpGet("Artists/{itemId}/Similar")]
    public Task<IActionResult> GetSimilarItems(
        string itemId,
        [FromQuery] int limit = 50,
        [FromQuery] string? fields = null,
        [FromQuery] string? userId = null)
        => ReadRecommendationAsync(itemId, limit, fields, userId, "similar", () => GetSimilarItemsCoreAsync(itemId, limit, fields, userId));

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

                    return _responseBuilder.CreateJsonResponse(new
                    {
                        Items = similarArtists,
                        TotalRecordCount = similarArtists.Count,
                        StartIndex = 0
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to get similar artists for external artist {ItemId}", itemId);
                    return _responseBuilder.CreateJsonResponse(new
                    {
                        Items = Array.Empty<object>(),
                        TotalRecordCount = 0,
                        StartIndex = 0
                    });
                }
            }

            try
            {
                var similarSongs = await ProjectMixSongsAsync(await _musicMix.SimilarSongsAsync(
                        HttpContext.RequireProtocolExecutionContext(), provider!, externalId!, itemId, limit));

                return _responseBuilder.CreateJsonResponse(new
                {
                    Items = similarSongs,
                    TotalRecordCount = similarSongs.Count,
                    StartIndex = 0
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get similar items for external song {ItemId}", itemId);
                return _responseBuilder.CreateJsonResponse(new
                {
                    Items = Array.Empty<object>(),
                    TotalRecordCount = 0,
                    StartIndex = 0
                });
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

        var (result, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);

        return HandleProxyResponse(result, statusCode);
    }

    private JellyfinNativeMusicSearch MixNativeSearch()
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        return new JellyfinNativeMusicSearch(
            _ => Task.FromResult<(JsonDocument?, int)>((null, 200)),
            (id, token) => _proxyService.GetJsonAsync(
                $"Users/{Uri.EscapeDataString(context.VerifiedBackendPrincipalId)}/Items/{Uri.EscapeDataString(id)}",
                null, Request.Headers, token));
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
        => ReadRecommendationAsync(itemId, limit, fields, userId, "instant", () => GetInstantMixCoreAsync(itemId, limit, fields, userId));

    private async Task<IActionResult> GetInstantMixCoreAsync(string itemId, int limit, string? fields, string? userId)
    {
        fields = QueryList("Fields", fields);
        if (JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(itemId))
        {
            return await RelaySynthesizedPlaylistTargetAsync(
                Request.Path.Value!.TrimStart('/'),
                itemId);
        }

        var sonicMix = await TryGetSonicInstantMixAsync(itemId, limit, fields);
        if (sonicMix != null) return sonicMix;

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
                var shuffledMix = resourceType is "song" or "artist"
                    ? (await _musicMix.RadioAsync(HttpContext.RequireProtocolExecutionContext(), provider!, resourceType!,
                        externalId!, itemId, limit, MixNativeSearch(), HttpContext.RequestAborted)).Select(RenderSearchEntry).ToList()
                    : await ProjectMixSongsAsync(await _musicMix.InstantMixAsync(
                        HttpContext.RequireProtocolExecutionContext(), provider!, resourceType!, externalId!, itemId, limit));

                return CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix(shuffledMix));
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

        // Native mixes remain transparent relays, including route shape and query parameters.
        var endpoint = Request.Path.Value!.TrimStart('/');

        if (Request.QueryString.HasValue)
        {
            endpoint = $"{endpoint}{Request.QueryString.Value}";
        }

        var (result, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);

        return HandleProxyResponse(result, statusCode);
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
        var (isExternal, _, resourceType, _) = _localLibraryService.ParseExternalId(id);
        return JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(id) ||
               isExternal && resourceType != "artist"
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

    [HttpGet("", Order = 99)]
    public async Task<IActionResult> ProxyRootRequest()
    {
        return await ProxyRequest("web/index.html");
    }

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

        var blockedPrefixes = new[]
        {
            "system/restart",
            "system/shutdown",
            "system/configuration",
            "system/logs",
            "system/activitylog",
            "plugins/",
            "scheduledtasks/",
            "startup/",
            "users/new",
            "library/refresh",
            "library/virtualfolders",
            "branding/",
            "notifications/admin"
        };

        if (blockedPrefixes.Any(prefix =>
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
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

        var playlistFork = await TryEditPlaylistForkAsync(path);
        if (playlistFork != null) return playlistFork;
        var deletedPlaylist = await TryDeleteWritablePlaylistAsync(path);
        if (deletedPlaylist != null) return deletedPlaylist;
        var writablePlaylist = await TryWritablePlaylistAsync(path);
        if (writablePlaylist != null) return writablePlaylist;

        var playlistItemsRequestId = GetExactPlaylistItemsRequestId(path);
        if (HttpMethods.IsGet(Request.Method) && !string.IsNullOrEmpty(playlistItemsRequestId))
        {
            if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(playlistItemsRequestId))
            {
                return await GetPlaylistTracks(playlistItemsRequestId);
            }

            if (PlaylistIdHelper.IsExternalPlaylist(playlistItemsRequestId))
            {
                return await GetPlaylistTracks(playlistItemsRequestId);
            }

            if (_spotifySettings.Enabled)
            {
                _logger.LogDebug("=== PLAYLIST REQUEST ===");
                _logger.LogInformation("Playlist ID: {PlaylistId}", playlistItemsRequestId);
                _logger.LogInformation("Spotify Enabled: {Enabled}", _spotifySettings.Enabled);
                _logger.LogInformation("Configured Playlists: {Playlists}", string.Join(", ", _spotifySettings.Playlists.Select(p => $"{p.Name}:{p.Id}")));
                _logger.LogInformation("Is configured: {IsConfigured}", _spotifySettings.IsSpotifyPlaylist(playlistItemsRequestId));

                if (_spotifySettings.IsSpotifyPlaylist(playlistItemsRequestId))
                {
                    _logger.LogInformation("========================================");
                    _logger.LogInformation("=== INTERCEPTING SPOTIFY PLAYLIST ===");
                    _logger.LogInformation("Playlist ID: {PlaylistId}", playlistItemsRequestId);
                    _logger.LogInformation("========================================");
                    return await GetPlaylistTracks(playlistItemsRequestId);
                }
            }

            var durable = await _virtualPlaylistProtocolAdapter.ReadItemsAsync(
                HttpContext.RequireProtocolExecutionContext(), playlistItemsRequestId,
                Request.Headers, Request.Query, HttpContext.RequestAborted);
            if (durable != null) return durable;

            var playlistItemsPath = path;
            if (Request.QueryString.HasValue)
            {
                playlistItemsPath = $"{playlistItemsPath}{Request.QueryString.Value}";
            }

            _logger.LogDebug("Using transparent Jellyfin passthrough for non-injected playlist {PlaylistId}",
                playlistItemsRequestId);
            return await ProxyMusicItemsResponseAsync(playlistItemsPath);
        }

        var playlistRequestId = GetPlaylistRequestId(path);
        if (!string.IsNullOrEmpty(playlistRequestId) &&
            JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(playlistRequestId) &&
            JellyfinMusicEndpointPolicy.SupportsSynthesizedPlaylistRoute(Request, playlistRequestId))
        {
            return await RelaySynthesizedPlaylistTargetAsync(path, playlistRequestId);
        }

        // Relay non-JSON assets without forcing them through JSON parsing.
        if (path.Contains("/Images/", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            return await RelayCurrentRequestAsync(path);
        }

        // Search requests must reach the merge handlers before transparent fallback.
        var searchTerm = Request.Query["SearchTerm"].ToString();

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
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
        }

        try
        {
            var needsPlaylistCountRewrite = HttpMethods.IsGet(Request.Method) &&
                _spotifySettings.Enabled &&
                Request.Query["IncludeItemTypes"].ToString()
                    .Contains("Playlist", StringComparison.OrdinalIgnoreCase);
            if (!needsPlaylistCountRewrite)
            {
                return await RelayCurrentRequestAsync(path);
            }

            var fullPath = path;
            var safePathForLogs = path;
            if (Request.QueryString.HasValue)
            {
                fullPath = $"{path}{Request.QueryString.Value}";
                safePathForLogs = $"{path}{MaskSensitiveQueryString(Request.QueryString.Value)}";
            }

            JsonDocument? result;
            int statusCode;

            if (HttpContext.Request.Method == HttpMethod.Post.Method)
            {
                Request.EnableBuffering();

                _logger.LogDebug("POST request to {Path}: Method={Method}, ContentType={ContentType}, ContentLength={ContentLength}",
                    safePathForLogs, Request.Method, Request.ContentType, Request.ContentLength);

                string body;
                using (var reader = new StreamReader(Request.Body, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
                {
                    body = await reader.ReadToEndAsync();
                }

                Request.Body.Position = 0;

                if (string.IsNullOrWhiteSpace(body))
                {
                    _logger.LogWarning("Empty POST body received from client for {Path}, ContentLength={ContentLength}, ContentType={ContentType}",
                        safePathForLogs, Request.ContentLength, Request.ContentType);
                    _logger.LogWarning("Empty POST body metadata: HeaderCount={HeaderCount}", Request.Headers.Count);
                }
                else
                {
                    _logger.LogDebug("POST body received from client for {Path}: {BodyLength} bytes, ContentType={ContentType}",
                        safePathForLogs, body.Length, Request.ContentType);
                }

                (result, statusCode) = await _proxyService.PostJsonAsync(fullPath, body, Request.Headers);
            }
            else
            {
                (result, statusCode) = await _proxyService.GetJsonAsync(fullPath, null, Request.Headers);
            }

            if (result == null)
            {
                if (statusCode == 204)
                {
                    return NoContent();
                }
                else if (statusCode == 401)
                {
                    return Unauthorized();
                }
                else if (statusCode == 403)
                {
                    return Forbid();
                }
                else if (statusCode == 404)
                {
                    return NotFound();
                }
                else if (statusCode >= 400 && statusCode < 500)
                {
                    return StatusCode(statusCode);
                }
                else if (statusCode >= 500)
                {
                    return StatusCode(statusCode);
                }

                return NoContent();
            }

            if (ShouldProcessSpotifyPlaylistCounts(result, Request.Query["IncludeItemTypes"].ToString()))
            {
                _logger.LogDebug("Response has Items property, checking for Spotify playlists to update counts");
            }

            // Cloning preserves scalar and array payloads that object deserialization can distort.
            return new JsonResult(result.RootElement.Clone()) { StatusCode = statusCode };
        }
        catch (HttpRequestException httpEx)
        {
            var statusCode = httpEx.StatusCode.HasValue ? (int)httpEx.StatusCode.Value : 502;

            _logger.LogError(httpEx, "HTTP error proxying request to Jellyfin for {Path}: {StatusCode}", path, statusCode);

            if (statusCode == 404)
            {
                return NotFound();
            }
            else if (statusCode >= 400 && statusCode < 500)
            {
                return StatusCode(statusCode, new { error = $"Jellyfin returned {statusCode}" });
            }
            else
            {
                return StatusCode(502, new { error = "Failed to connect to Jellyfin server" });
            }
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

    private bool IsLocalItem(Dictionary<string, object?> item)
    {
        if (!item.TryGetValue("Id", out var idObj)) return false;

        var id = idObj is JsonElement idEl ? idEl.GetString() : idObj?.ToString();
        if (string.IsNullOrEmpty(id)) return false;

        return !id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase);
    }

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

    // Stable synthetic UUIDs keep external playback identity consistent across reports.
    private string GenerateUuidFromString(string input)
    {
        using var md5 = System.Security.Cryptography.MD5.Create();
        var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));

        // Set UUID version and RFC 4122 variant bits.
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

        var guid = new Guid(hash);
        return guid.ToString();
    }

}
