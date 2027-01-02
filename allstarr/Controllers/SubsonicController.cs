using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Services.Local;
using allstarr.Services.Subsonic;
using allstarr.Filters;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Core.Protocols;
using allstarr.Core.Favorites;
using allstarr.Core.Playback;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using System.Globalization;

namespace allstarr.Controllers;

[ApiController]
[Route("")]
[RequestSizeLimit(allstarr.Middleware.RequestBodyLimits.SubsonicRequest)]
[ServiceFilter(typeof(SubsonicAuthFilter), Order = int.MinValue)]
[ServiceFilter(typeof(ProtocolExecutionContextFilter), Order = int.MinValue + 1)]
[ServiceFilter(typeof(CleanOnlyProtocolFilter), Order = int.MinValue + 2)]
[ServiceFilter(typeof(SubsonicExceptionFilter))]
[ServiceFilter(typeof(SubsonicEnvelopeResultFilter), Order = int.MaxValue)]
public partial class SubsonicController : ControllerBase
{
    private const int MaximumArtworkBytes = 10 * 1024 * 1024;

    private readonly SubsonicSettings _subsonicSettings;
    private readonly ILocalLibraryService _localLibraryService;
    private readonly SubsonicRequestParser _requestParser;
    private readonly SubsonicResponseBuilder _responseBuilder;
    private readonly SubsonicModelMapper _modelMapper;
    private readonly SubsonicProxyService _proxyService;
    private readonly SubsonicLyricsProtocolAdapter _lyricsProtocolAdapter;
    private readonly SubsonicRelayProtocolAdapter _relayProtocolAdapter;
    private readonly SubsonicSearchProtocolAdapter _searchProtocolAdapter;
    private readonly SubsonicScrobbleProtocolAdapter _scrobbleProtocolAdapter;
    private readonly SubsonicPlaybackSessions _playbackSessions;
    private readonly SubsonicVirtualPlaylistProtocolAdapter _virtualPlaylistProtocolAdapter;
    private readonly IApplicationCache _cache;
    private readonly IMediaAssetResolver _mediaAssets;
    private readonly ILogger<SubsonicController> _logger;
    private readonly MusicFavorites _favorites;
    private readonly MusicPlaybackObservations _playbackObservations;
    private readonly UpcomingSongPreparation? _upcomingSongs;
    private readonly IProtocolProviderGateway _providerGateway;
    private readonly MusicSearchService _musicSearch;
    private readonly ProviderStreamOpener _streamOpener;
    private readonly MusicMixService _musicMix;
    private readonly LibraryRadio _libraryRadio;
    private readonly MusicCatalogMerge _catalogMerge;
    private readonly ILibraryIndexService? _libraryIndex;
    private readonly FavoriteViewReader? _favoriteViews;
    private readonly MixCoverImageService _mixCoverImages;

    public SubsonicController(
        IOptions<SubsonicSettings> subsonicSettings,
        ILocalLibraryService localLibraryService,
        SubsonicRequestParser requestParser,
        SubsonicResponseBuilder responseBuilder,
        SubsonicModelMapper modelMapper,
        SubsonicProxyService proxyService,
        SubsonicLyricsProtocolAdapter lyricsProtocolAdapter,
        SubsonicRelayProtocolAdapter relayProtocolAdapter,
        SubsonicSearchProtocolAdapter searchProtocolAdapter,
        SubsonicScrobbleProtocolAdapter scrobbleProtocolAdapter,
        SubsonicVirtualPlaylistProtocolAdapter virtualPlaylistProtocolAdapter,
        IApplicationCache cache,
        IMediaAssetResolver mediaAssets,
        ILogger<SubsonicController> logger,
        IProtocolProviderGateway providerGateway,
        ProtocolStreamingResponseAdapter streamingResponseAdapter,
        MusicSearchService musicSearch,
        ProviderStreamOpener streamOpener,
        MusicMixService musicMix,
        LibraryRadio libraryRadio,
        MusicCatalogMerge catalogMerge,
        IFavoriteActionPipeline? favoriteActions = null,
        IPlaybackSignalPipeline? playbackSignals = null,
        ILibraryIndexService? libraryIndex = null,
        FavoriteViewReader? favoriteViews = null,
        SubsonicPlayQueueStore? playQueues = null,
        UpcomingSongPreparation? upcomingSongs = null,
        SubsonicPlaybackSessions? playbackSessions = null,
        MixCoverImageService? mixCoverImages = null)
    {
        _subsonicSettings = subsonicSettings.Value;
        _mixCoverImages = mixCoverImages ?? new MixCoverImageService();
        _libraryIndex = libraryIndex;
        _favoriteViews = favoriteViews;
        _playQueues = playQueues;
        _upcomingSongs = upcomingSongs;
        _localLibraryService = localLibraryService;
        _requestParser = requestParser;
        _responseBuilder = responseBuilder;
        _modelMapper = modelMapper;
        _proxyService = proxyService;
        _lyricsProtocolAdapter = lyricsProtocolAdapter;
        _relayProtocolAdapter = relayProtocolAdapter;
        _searchProtocolAdapter = searchProtocolAdapter;
        _scrobbleProtocolAdapter = scrobbleProtocolAdapter;
        _playbackSessions = playbackSessions ?? new SubsonicPlaybackSessions();
        _virtualPlaylistProtocolAdapter = virtualPlaylistProtocolAdapter;
        _cache = cache;
        _mediaAssets = mediaAssets;
        _logger = logger;
        _favorites = new MusicFavorites(favoriteActions, logger);
        _playbackObservations = new MusicPlaybackObservations(playbackSignals, logger);
        _providerGateway = providerGateway;
        _musicSearch = musicSearch;
        _streamOpener = streamOpener;
        _musicMix = musicMix;
        _libraryRadio = libraryRadio;
        _catalogMerge = catalogMerge;

        if (string.IsNullOrWhiteSpace(_subsonicSettings.Url))
        {
            throw new InvalidOperationException("Error: Environment variable SUBSONIC_URL is not set.");
        }
    }

    [HttpGet, HttpPost]
    [Route("rest/getLyricsBySongId")]
    [Route("rest/getLyricsBySongId.view")]
    public async Task<IActionResult> GetLyricsBySongId()
    {
        var parameters = await ExtractAllParameters();
        return await _lyricsProtocolAdapter.GetLyricsBySongIdAsync(
            parameters,
            HttpContext.RequireProtocolExecutionContext(),
            HttpContext.RequestAborted);
    }

    [HttpGet, HttpPost]
    [Route("rest/getLyrics")]
    [Route("rest/getLyrics.view")]
    public async Task<IActionResult> GetLyrics() => await _lyricsProtocolAdapter.GetLyricsAsync(
        await ExtractAllParameters(), HttpContext.RequireProtocolExecutionContext(), HttpContext.RequestAborted);

    // Reuse the authenticated query and form projection when available.
    private async Task<SubsonicRequestParameters> ExtractAllParameters()
    {
        if (HttpContext.Items.TryGetValue(SubsonicAuthFilter.RequestParametersItemKey, out var value) &&
            value is SubsonicRequestParameters verifiedParameters)
        {
            return verifiedParameters;
        }

        return await _requestParser.ExtractAllParametersAsync(Request);
    }

    private ProtocolExecutionContext CurrentProtocolContext =>
        HttpContext.Items.TryGetValue(ProtocolExecutionContextFactory.HttpContextItemKey, out var value) &&
        value is ProtocolExecutionContext context
            ? context
            : throw new InvalidOperationException("Authenticated Subsonic action has no protocol context.");

    private Task<Song?> GetProviderSongAsync(string provider, string externalId) =>
        _providerGateway.GetSongAsync(CurrentProtocolContext, provider, externalId);

    // A source that is cooling down, failing or slow gives way to the stored album or another source's copy quickly.
    private async Task<Album?> GetProviderAlbumAsync(string provider, string externalId) =>
        await ServiceAlbumReads.ReadAsync(_providerGateway, CurrentProtocolContext, provider, externalId,
            async () => HttpContext.RequestServices?.GetService<SavedLibraryReader>() is { } reader
                ? await reader.AlbumAsync(CurrentProtocolContext, $"ext-{provider}-album-{externalId}", HttpContext.RequestAborted) : null) is { } album
            ? ServiceAlbumReads.AsListed(album) : null;

    private Task<Artist?> GetProviderArtistAsync(string provider, string externalId) =>
        _providerGateway.GetArtistAsync(CurrentProtocolContext, provider, externalId);

    // A service artist's page also lists the same artist's albums from other services.
    private async Task<List<Album>> GetProviderArtistAlbumsAsync(string provider, string externalId, Artist? artist = null) =>
        artist != null && HttpContext.RequestServices.GetService<StreamingArtistCatalog>() is { } catalog
            ? await catalog.AlbumsAsync(CurrentProtocolContext, provider, externalId, Task.FromResult<Artist?>(artist))
            : MusicAlbumReleases.Collapse(await _providerGateway.GetArtistAlbumsAsync(CurrentProtocolContext, provider, externalId));

    [HttpGet, HttpPost]
    [Route("rest/search2")]
    [Route("rest/search2.view")]
    public Task<IActionResult> Search2() => SearchAsync(SubsonicSearchProtocolAdapter.Search2);

    [HttpGet, HttpPost]
    [Route("rest/search3")]
    [Route("rest/search3.view")]
    public Task<IActionResult> Search3() => SearchAsync(SubsonicSearchProtocolAdapter.Search3);

    private async Task<IActionResult> SearchAsync(string method)
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var window = _searchProtocolAdapter.Parse(parameters, CurrentProtocolContext);
        var cleanQuery = window.Query;

        if (string.IsNullOrWhiteSpace(cleanQuery))
        {
            var result = await _proxyService.RelayRawAsync(
                $"rest/{method}",
                parameters,
                HttpContext.RequestAborted);
            return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
        }

        var nativeParameters = parameters;
        if (window.SongOffset > 0 && window.SongCount > 0)
            nativeParameters = nativeParameters.SetValue("songOffset", "0").SetValue("songCount", window.SongFetchCount.ToString(CultureInfo.InvariantCulture));
        if (window.AlbumOffset > 0 && window.AlbumCount > 0)
            nativeParameters = nativeParameters.SetValue("albumOffset", "0").SetValue("albumCount", window.AlbumFetchCount.ToString(CultureInfo.InvariantCulture));
        if (window.ArtistOffset > 0 && window.ArtistCount > 0)
            nativeParameters = nativeParameters.SetValue("artistOffset", "0").SetValue("artistCount", window.ArtistFetchCount.ToString(CultureInfo.InvariantCulture));
        var context = CurrentProtocolContext;
        // Library results come from the music folders the listener chose; an app that names one folder keeps its pick within them.
        var libraries = HttpContext.RequestServices.GetService<ListeningLibraries>();
        var picked = parameters.GetValueOrDefault("musicFolderId");
        IReadOnlyList<string>? searched = null;
        if (libraries != null)
            try { searched = await libraries.SearchedAsync(context, picked, HttpContext.RequestAborted); }
            // Search never fails over the choice; it searches every folder instead.
            catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested) { }
        var native = new SubsonicNativeMusicSearch(_proxyService, _modelMapper, _responseBuilder, nativeParameters, format, method,
            searched == null || searched.Count > 0 && !string.IsNullOrWhiteSpace(picked) ? null : searched);
        var playlists = _subsonicSettings.EnableExternalPlaylists && window.AlbumCount > 0
            ? new MusicSearchWindow(window.AlbumFetchCount, Take: window.AlbumOffset == 0 ? window.AlbumCount : null)
            : MusicSearchWindow.None;
        var merged = await _musicSearch.SearchAsync(
            context,
            new MusicSearchRequest(
                cleanQuery,
                new MusicSearchWindow(window.SongCount > 0 ? window.SongFetchCount : 0, Take: window.SongOffset == 0 ? window.SongCount : null),
                new MusicSearchWindow(window.AlbumCount > 0 ? window.AlbumFetchCount : 0, Take: window.AlbumOffset == 0 ? window.AlbumCount : null),
                new MusicSearchWindow(window.ArtistCount > 0 ? window.ArtistFetchCount : 0, Take: window.ArtistOffset == 0 ? window.ArtistCount : null),
                playlists,
                HideLinkedProviderArtists: true)
            { ForApp = true },
            searched == null ? (INativeMusicSearch<object>)native : new SearchedLibraryCopies<object>(native, libraries!, context, searched),
            HttpContext.RequestAborted);
        var paginationScope = System.Text.Json.JsonSerializer.Serialize(new { Method = method, native.IsJson, MusicFolderId = parameters.GetValueOrDefault("musicFolderId") });
        merged = new(
            _musicSearch.ApplySubsonicSearchWindow(context, cleanQuery, paginationScope + ":songs", window.SongOffset, window.SongCount,
                merged.Songs, SearchEntryId),
            _musicSearch.ApplySubsonicSearchWindow(context, cleanQuery, paginationScope + ":albums", window.AlbumOffset, window.AlbumCount,
                merged.Albums, SearchEntryId),
            _musicSearch.ApplySubsonicSearchWindow(context, cleanQuery, paginationScope + ":artists", window.ArtistOffset, window.ArtistCount,
                merged.Artists, SearchEntryId));
        var rendered = _modelMapper.RenderSearchResult(
            merged,
            native.IsJson,
            SubsonicSearchProtocolAdapter.UsesDirectoryAlbums(method));
        return RenderSearchResult(rendered, native.IsJson, SubsonicSearchProtocolAdapter.ResultElement(method));
    }

    private static string SearchEntryId(MusicSearchEntry<object> entry) => entry.Native?.Id ?? entry.Song?.Id ??
        entry.Album?.Id ?? entry.Artist?.Id ?? entry.Playlist!.Id;

    [AcceptVerbs("GET", "POST", "HEAD")]
    [Route("rest/stream")]
    [Route("rest/stream.view")]
    public async Task<IActionResult> Stream()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
            return ErrorWithStatus(format, 10, "Missing id parameter", StatusCodes.Status400BadRequest);

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);
        if (isExternal && await PlayableLibraryCopyAsync(id) is { } nativeId)
        {
            id = nativeId;
            parameters = parameters.SetValue("id", nativeId);
            isExternal = false;
        }

        if (!isExternal)
        {
            if (!await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().AllowsAsync(HttpContext, id))
                return StatusCode(403, new { error = CleanOnlyProtocolContent.UnavailableMessage });
            return await _proxyService.RelayStreamAsync(parameters, HttpContext.RequestAborted);
        }

        return await StreamProviderSongAsync(id, provider!, externalId!, format, parameters);
    }

    // getTranscodeDecision answers for service songs itself, so the stream it describes is Allstarr's to serve as well.
    private async Task<IActionResult> TranscodeStreamAsync(string endpoint, string format, SubsonicRequestParameters parameters)
    {
        var id = parameters.GetValueOrDefault("mediaId", "");
        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);
        if (isExternal && await LibraryCopyAsync(id) is { } nativeId)
        {
            parameters = parameters.SetValue("mediaId", nativeId);
            isExternal = false;
        }
        if (!isExternal)
            return await _proxyService.RelayMediaAsync(endpoint, parameters, HttpContext.RequestAborted, Request.Headers);

        var target = QueryHelpers.ParseQuery(parameters.GetValueOrDefault("transcodeParams", ""))
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        if (parameters.HasNonEmptyValue("offset")) target["timeOffset"] = parameters.GetValueOrDefault("offset", "");
        return await StreamProviderSongAsync(id, provider!, externalId!, format, SubsonicRequestParameters.FromDictionary(target));
    }

    private async Task<IActionResult> StreamProviderSongAsync(string id, string provider, string externalId, string format,
        SubsonicRequestParameters parameters)
    {
        var delivery = ProviderAudioDeliveryRequests.Subsonic(parameters);
        try
        {
            return await _streamOpener.OpenAsync(
                HttpContext,
                CurrentProtocolContext with { RequestedItemId = id },
                provider,
                externalId,
                delivery.Quality,
                delivery);
        }
        catch (ProviderAudioOffsetException ex)
        {
            var result = _responseBuilder.CreateError(format, 0, ex.Message);
            if (result is JsonResult json) json.StatusCode = (int)ex.StatusCode;
            if (result is ContentResult content) content.StatusCode = (int)ex.StatusCode;
            return result;
        }
        catch (ProviderAudioProfileException ex)
        {
            return _responseBuilder.CreateError(format, 0, ex.Message);
        }
        catch (Exception ex)
        {
            var error = SubsonicExceptionFilter.Map(
                ex,
                HttpContext.RequestAborted.IsCancellationRequested);
            _logger.LogWarning(
                "Typed provider stream route failed safely for {Provider} ({ExceptionType})",
                provider,
                ex.GetType().Name);
            (ex as ProtocolProviderUnavailableException)?.MarkResponse(Response);
            return StatusCode(error.StatusCode, new { error = error.Message });
        }
    }

    // Folder-based clients open provider albums, artists and playlists found through search2 here.
    [HttpGet, HttpPost]
    [Route("rest/getMusicDirectory")]
    [Route("rest/getMusicDirectory.view")]
    public async Task<IActionResult> GetMusicDirectory()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var id = parameters.GetValueOrDefault("id", "");
        var ns = XNamespace.Get("http://subsonic.org/restapi");
        string? name = null;
        var children = new List<object>();

        if (PlaylistIdHelper.IsExternalPlaylist(id))
        {
            var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);
            var playlist = await _providerGateway.GetPlaylistAsync(CurrentProtocolContext, provider, externalId);
            if (playlist != null)
            {
                name = playlist.Name;
                var tracks = await _providerGateway.GetPlaylistTracksAsync(CurrentProtocolContext, provider, externalId);
                children.AddRange(tracks.Select(song => SongChild(song)));
            }
        }
        else
        {
            var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
            if (!isExternal || type is not ("album" or "artist"))
            {
                var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getMusicDirectory";
                var relayed = await _proxyService.RelayRawAsync(relayEndpoint, parameters, HttpContext.RequestAborted, Request.Headers);
                return _relayProtocolAdapter.CreateResult(relayed, $"application/{format}");
            }
            if (type == "album")
            {
                var album = await GetProviderAlbumAsync(provider!, externalId!);
                if (album != null)
                {
                    name = album.Title;
                    children.AddRange(album.Songs.Select(song => SongChild(song)));
                }
            }
            else
            {
                var artist = await GetProviderArtistAsync(provider!, externalId!);
                if (artist != null)
                {
                    name = artist.Name;
                    foreach (var album in await GetProviderArtistAlbumsAsync(provider!, externalId!, artist))
                    {
                        if (string.IsNullOrEmpty(album.Artist)) album.Artist = artist.Name;
                        album.ArtistId ??= artist.Id;
                        children.Add(format == "json"
                            ? _responseBuilder.ConvertAlbumToDirectoryJson(album)
                            : _responseBuilder.ConvertAlbumToDirectoryXml(album, ns));
                    }
                }
            }
        }

        if (name == null) return _responseBuilder.CreateError(format, 70, "Directory not found");
        if (format == "json")
        {
            return _responseBuilder.CreateJsonResponse(new
            {
                status = "ok",
                version = "1.16.1",
                directory = new Dictionary<string, object> { ["id"] = id, ["name"] = name, ["child"] = children }
            });
        }
        var directory = new XElement(ns + "directory", new XAttribute("id", id), new XAttribute("name", name));
        foreach (var child in children.OfType<XElement>())
        {
            child.Name = ns + "child";
            directory.Add(child);
        }
        return Content(new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "ok"),
            new XAttribute("version", "1.16.1"),
            directory)).ToString(), "application/xml");

        object SongChild(Song song) => format == "json"
            ? _responseBuilder.ConvertSongToJson(song)
            : _responseBuilder.ConvertSongToXml(song, ns);
    }

    // Provider seeds get a mix from the shared mix owner; library songs get the backend's answer with new songs added.
    [HttpGet, HttpPost]
    [Route("rest/getSimilarSongs")]
    [Route("rest/getSimilarSongs.view")]
    public Task<IActionResult> GetSimilarSongs() => GetProviderMixAsync("similarSongs");

    [HttpGet, HttpPost]
    [Route("rest/getSimilarSongs2")]
    [Route("rest/getSimilarSongs2.view")]
    public Task<IActionResult> GetSimilarSongs2() => GetProviderMixAsync("similarSongs2");

    private async Task<IActionResult> GetProviderMixAsync(string element)
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var id = parameters.GetValueOrDefault("id", "");
        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
        var count = int.TryParse(parameters.GetValueOrDefault("count"), out var requested) && requested > 0
            ? Math.Min(requested, 500)
            : 50;
        if (!isExternal || type is not ("song" or "album" or "artist"))
            return await GetLibraryMixAsync(element, parameters, format, id, count);

        IReadOnlyList<MusicSearchEntry<object>> entries;
        var native = new SubsonicNativeMusicSearch(_proxyService, _modelMapper, _responseBuilder, parameters, format);
        try
        {
            entries = await _musicMix.RadioAsync(CurrentProtocolContext, provider!, type, externalId!, id, count, native,
                HttpContext.RequestAborted);
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Provider mix for {Provider} was unavailable ({ExceptionType})", provider, error.GetType().Name);
            entries = [];
        }
        var rendered = _modelMapper.RenderSearchResult(new MusicSearchResult<object>(entries, [], []), format == "json");
        return CreateSongListResponse(format, element, rendered.Songs);
    }

    private async Task<IActionResult> GetLibraryMixAsync(string element, SubsonicRequestParameters parameters, string format, string id, int count)
    {
        var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? $"rest/get{char.ToUpperInvariant(element[0])}{element[1..]}";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        var relaying = _proxyService.RelayRawAsync(relayEndpoint, parameters, HttpContext.RequestAborted, Request.Headers);
        var adding = _libraryRadio.NewSongsAsync(CurrentProtocolContext, id, count,
            new SubsonicNativeMusicSearch(_proxyService, _modelMapper, _responseBuilder, parameters, format), stop.Token);
        try
        {
            var relayed = await relaying;
            var own = relayed.IsSuccessStatusCode ? _modelMapper.ParseSongList(relayed.Body, relayed.ContentType, element) : null;
            if (own == null || await adding is not { Count: > 0 } added)
                return _relayProtocolAdapter.CreateResult(relayed, $"application/{format}");

            var isJson = relayed.ContentType?.Contains("json") == true;
            var songs = LibraryRadio.Blend(own.Select(song => SubsonicModelMapper.ToNativeItem(song, MusicItemKind.Song)).ToArray(),
                added, Math.Max(count, own.Count));
            return CreateSongListResponse(isJson ? "json" : "xml", element,
                _modelMapper.RenderSearchResult(new MusicSearchResult<object>(songs, [], []), isJson).Songs);
        }
        finally { await stop.CancelAsync(); }
    }

    // Provider artists have no backend record; answer with the provider's similar artists, or an empty,
    // valid artist info when the provider has none.
    [HttpGet, HttpPost]
    [Route("rest/getArtistInfo")]
    [Route("rest/getArtistInfo.view")]
    public Task<IActionResult> GetArtistInfo() => GetArtistInfoAsync("artistInfo");

    [HttpGet, HttpPost]
    [Route("rest/getArtistInfo2")]
    [Route("rest/getArtistInfo2.view")]
    public Task<IActionResult> GetArtistInfo2() => GetArtistInfoAsync("artistInfo2");

    private async Task<IActionResult> GetArtistInfoAsync(string element)
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(parameters.GetValueOrDefault("id", ""));
        if (!isExternal)
        {
            var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? $"rest/get{char.ToUpperInvariant(element[0])}{element[1..]}";
            var relayed = await _proxyService.RelayRawAsync(relayEndpoint, parameters, HttpContext.RequestAborted, Request.Headers);
            return _relayProtocolAdapter.CreateResult(relayed, $"application/{format}");
        }
        if (type != "artist") return CreateSongListResponse(format, element, [], songsElement: null);

        var count = int.TryParse(parameters.GetValueOrDefault("count"), out var requested) && requested > 0
            ? Math.Min(requested, 200)
            : 20;
        IReadOnlyList<Artist> similarArtists;
        Artist? metadata = null;
        try
        {
            metadata = await _providerGateway.GetStoredArtistAsync(CurrentProtocolContext, provider!, externalId!);
            similarArtists = (await _providerGateway.GetSimilarArtistsAsync(CurrentProtocolContext with { IsReadOnly = true }, provider!, externalId!, count) ?? [])
                .Take(count).ToList();
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Similar artists for {Provider} were unavailable ({ExceptionType})", provider, error.GetType().Name);
            similarArtists = [];
        }
        return CreateSongListResponse(format, element, [], songsElement: null, similarArtists, ArtistDescription(metadata));
    }

    private IActionResult CreateSongListResponse(string format, string element, IReadOnlyList<object> songs,
        string? songsElement = "song", IReadOnlyList<Artist>? similarArtists = null,
        IReadOnlyDictionary<string, string>? description = null)
    {
        var ns = XNamespace.Get("http://subsonic.org/restapi");
        if (format == "json")
        {
            var body = new Dictionary<string, object>();
            if (songsElement != null) body[songsElement] = songs;
            foreach (var pair in description ?? new Dictionary<string, string>()) body[pair.Key] = pair.Value;
            if (similarArtists is { Count: > 0 })
                body["similarArtist"] = similarArtists.Select(_responseBuilder.ConvertArtistToJson).ToList();
            return _responseBuilder.CreateJsonResponse(new Dictionary<string, object>
            {
                ["status"] = "ok",
                ["version"] = "1.16.1",
                [element] = body
            });
        }
        var list = new XElement(ns + element);
        foreach (var pair in description ?? new Dictionary<string, string>()) list.Add(new XElement(ns + pair.Key, pair.Value));
        if (songsElement != null)
            list.Add(songs);
        foreach (var artist in similarArtists ?? [])
        {
            var similar = _responseBuilder.ConvertArtistToXml(artist, ns);
            similar.Name = ns + "similarArtist";
            list.Add(similar);
        }
        return Content(new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "ok"),
            new XAttribute("version", "1.16.1"),
            list)).ToString(), "application/xml");
    }

    // Library top songs come first; provider songs led by the same artist fill the remaining room.
    [HttpGet, HttpPost]
    [Route("rest/getTopSongs")]
    [Route("rest/getTopSongs.view")]
    public async Task<IActionResult> GetTopSongs()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var artist = parameters.GetValueOrDefault("artist", "").Trim();
        var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getTopSongs";
        var id = parameters.GetValueOrDefault("id", "");
        var (externalArtist, provider, type, externalId) = _localLibraryService.ParseExternalId(id);
        if (externalArtist && type == "artist")
            return await GetProviderTopSongsAsync(parameters, format, provider!, type!, externalId!);
        var nativeTask = _proxyService.RelayRawAsync(relayEndpoint, parameters, HttpContext.RequestAborted, Request.Headers);
        // OpenSubsonic apps name the artist by id alone, and the services are searched by name.
        if (artist.Length == 0 && !externalArtist && id.Length > 0) artist = await ReadLibraryArtistNameAsync(id, parameters);
        if (artist.Length == 0)
            return _relayProtocolAdapter.CreateResult(await nativeTask, $"application/{format}");

        var count = int.TryParse(parameters.GetValueOrDefault("count"), out var requested) && requested > 0
            ? Math.Min(requested, 500)
            : 50;
        var providerTask = SearchArtistSongsAsync(artist, Math.Min(Math.Max(count, 20) * 2, 100));
        var native = await nativeTask;
        var providerSongs = await providerTask;
        var nativeSongs = native.IsSuccessStatusCode ? _modelMapper.ParseSongList(native.Body, native.ContentType, "topSongs") : null;
        var added = nativeSongs == null
            ? []
            : MusicTopSongs.Extend(artist, nativeSongs.Select(SubsonicModelMapper.SongTitle), providerSongs,
                count - nativeSongs.Count);
        if (nativeSongs == null || added.Count == 0)
            return _relayProtocolAdapter.CreateResult(native, $"application/{format}");

        var isJson = native.ContentType?.Contains("json") == true;
        var ns = XNamespace.Get("http://subsonic.org/restapi");
        var songs = nativeSongs.Concat(added.Select(song => isJson
            ? (object)_responseBuilder.ConvertSongToJson(song)
            : _responseBuilder.ConvertSongToXml(song, ns))).ToList();
        if (isJson)
        {
            return _responseBuilder.CreateJsonResponse(new
            {
                status = "ok",
                version = "1.16.1",
                topSongs = new { song = songs }
            });
        }
        foreach (var element in songs.OfType<XElement>()) element.Name = ns + "song";
        return Content(new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "ok"),
            new XAttribute("version", "1.16.1"),
            new XElement(ns + "topSongs", songs))).ToString(), "application/xml");
    }

    // A provider outage must not cost the listener the library's own top songs.
    private async Task<IReadOnlyList<Song>> SearchArtistSongsAsync(string artist, int limit)
    {
        try
        {
            return (await _providerGateway.SearchAsync(CurrentProtocolContext, artist, limit, 0, 0)).Songs;
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Provider songs for top songs were unavailable ({ExceptionType})", error.GetType().Name);
            return [];
        }
    }

    // OpenSubsonic clients such as Feishin ask before streaming. Provider songs always play
    // directly; native songs, including owned copies of provider songs, keep the backend's answer.
    [HttpGet, HttpPost]
    [Route("rest/getTranscodeDecision")]
    [Route("rest/getTranscodeDecision.view")]
    public async Task<IActionResult> GetTranscodeDecision()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var mediaId = parameters.GetValueOrDefault("mediaId", "");
        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(mediaId);
        if (isExternal && _libraryIndex != null &&
            await _libraryIndex.ResolveKnownTrackAsync(CurrentProtocolContext, mediaId, HttpContext.RequestAborted) is { } nativeId &&
            await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().AllowsAsync(HttpContext, nativeId))
        {
            parameters = parameters.SetValue("mediaId", nativeId);
            isExternal = false;
        }

        if (isExternal)
        {
            var delivery = await _streamOpener.InspectAsync(CurrentProtocolContext with { RequestedItemId = mediaId },
                provider!, externalId!, ProviderAudioDeliveryRequests.Subsonic(parameters, decision: true));
            return _responseBuilder.CreateTranscodeDecisionResponse(format, delivery);
        }

        var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getTranscodeDecision";
        var result = await _proxyService.RelayRawAsync(
            relayEndpoint,
            parameters,
            HttpContext.RequestAborted,
            Request.Headers);
        return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
    }

    [HttpGet, HttpPost]
    [Route("rest/getSong")]
    [Route("rest/getSong.view")]
    public async Task<IActionResult> GetSong()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);
        if (isExternal && await LibraryCopyAsync(id) is { } nativeId)
        {
            parameters = parameters.SetValue("id", nativeId);
            isExternal = false;
        }

        if (!isExternal)
        {
            var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getSong";
            var result = await _proxyService.RelayRawAsync(
                relayEndpoint,
                parameters,
                HttpContext.RequestAborted,
                Request.Headers);
            return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
        }

        var song = _providerGateway is ProtocolProviderGateway gateway
            ? await gateway.GetSongPageAsync(CurrentProtocolContext, provider!, externalId!)
            : await GetProviderSongAsync(provider!, externalId!);

        if (song == null)
        {
            return _responseBuilder.CreateError(format, 70, "Song not found");
        }

        return _responseBuilder.CreateSongResponse(format, song);
    }

    [HttpGet, HttpPost]
    [Route("rest/getArtist")]
    [Route("rest/getArtist.view")]
    public async Task<IActionResult> GetArtist()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);

        if (isExternal)
        {
            var artist = await GetProviderArtistAsync(provider!, externalId!);
            if (artist == null)
            {
                return _responseBuilder.CreateError(format, 70, "Artist not found");
            }

            var albums = await GetProviderArtistAlbumsAsync(provider!, externalId!, artist);

            // Deezer's artist-albums payload omits artist identity.
            foreach (var album in albums)
            {
                if (string.IsNullOrEmpty(album.Artist))
                {
                    album.Artist = artist.Name;
                }
                if (string.IsNullOrEmpty(album.ArtistId))
                {
                    album.ArtistId = artist.Id;
                }
            }

            var nativeRows = await ReadOwnedArtistAlbumsAsync(artist, albums, parameters, format);
            var owned = DescribeNativeAlbums(nativeRows, artist.Name);
            var merged = MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(owned.Concat(albums)));
            var nativeAlbums = nativeRows.DistinctBy(row => SubsonicModelMapper.ToNativeItem(row, MusicItemKind.Album).Id)
                .ToDictionary(row => SubsonicModelMapper.ToNativeItem(row, MusicItemKind.Album).Id, StringComparer.Ordinal);
            return _responseBuilder.CreateArtistResponse(format, artist, merged, nativeAlbums);
        }

        var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getArtist";
        var nativeResult = await _proxyService.RelayRawAsync(
            relayEndpoint,
            parameters,
            HttpContext.RequestAborted);
        return await MergeProviderChildrenAsync(nativeResult, format, "artist", "album", async (name, _, titles, nativeAlbums) =>
            (await _catalogMerge.MissingArtistAlbumsAsync(CurrentProtocolContext, name, nativeAlbums, id))
            .Select(album =>
            {
                var title = ExternalTrackPresentation.Title(album.Title, false, CurrentProtocolContext.Policy?.Preferences);
                if (format == "json")
                {
                    var rendered = _responseBuilder.ConvertAlbumToJson(album);
                    rendered["name"] = title;
                    return (object)rendered;
                }
                var xml = _responseBuilder.ConvertAlbumToXml(album, XNamespace.Get("http://subsonic.org/restapi"));
                xml.SetAttributeValue("name", title);
                return xml;
            }).ToList());
    }

    [HttpGet, HttpPost]
    [Route("rest/getAlbum")]
    [Route("rest/getAlbum.view")]
    public async Task<IActionResult> GetAlbum()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }

        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(id))
        {
            return await ReadVirtualPlaylistAsync(id, format, parameters);
        }

        if (PlaylistIdHelper.IsExternalPlaylist(id))
        {
            var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);

            var playlist = await _providerGateway.GetPlaylistAsync(CurrentProtocolContext, provider, externalId);
            if (playlist == null)
            {
                return _responseBuilder.CreateError(format, 70, "Playlist not found");
            }

            var tracks = await _providerGateway.GetPlaylistTracksAsync(CurrentProtocolContext, provider, externalId);

            // Subsonic clients consume external playlists through the album shape.
            return _responseBuilder.CreatePlaylistAsAlbumResponse(format, playlist, tracks);
        }

        var (isExternal, albumProvider, albumExternalId) = _localLibraryService.ParseSongId(id);

        if (isExternal)
        {
            var album = await GetProviderAlbumAsync(albumProvider!, albumExternalId!);

            if (album == null)
            {
                return _responseBuilder.CreateError(format, 70, "Album not found");
            }

            return _responseBuilder.CreateAlbumResponse(format, album, await AlbumSongRowsAsync(album.Songs, parameters, format));
        }

        var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getAlbum";
        var nativeResult = await _proxyService.RelayRawAsync(
            relayEndpoint,
            parameters,
            HttpContext.RequestAborted);
        return await MergeProviderChildrenAsync(nativeResult, format, "album", "song", async (name, artist, titles, _) =>
            await AlbumSongRowsAsync(await _catalogMerge.MissingAlbumSongsAsync(CurrentProtocolContext, name, artist ?? "", titles, id),
                parameters, format));
    }

    /// <summary>
    /// Appends provider children (albums of an artist, songs of an album) to a native answer.
    /// Native fields stay untouched; when providers add nothing or fail, the answer passes through.
    /// </summary>
    private async Task<IActionResult> MergeProviderChildrenAsync(
        SubsonicProxyResponse native,
        string format,
        string parentElement,
        string childElement,
        Func<string, string?, IReadOnlyCollection<string>, IReadOnlyList<Album>, Task<List<object>>> findMissing)
    {
        var passthrough = _relayProtocolAdapter.CreateResult(native, $"application/{format}");
        if (!native.IsSuccessStatusCode || native.Body.Length == 0) return passthrough;
        var isJson = native.ContentType?.Contains("json") == true;
        if (isJson != (format == "json")) return passthrough;
        var childTitle = childElement == "song" ? "title" : "name";
        try
        {
            if (isJson)
            {
                var root = System.Text.Json.Nodes.JsonNode.Parse(native.Body)?["subsonic-response"]?.AsObject();
                if (root?["status"]?.GetValue<string>() != "ok" || root[parentElement] is not System.Text.Json.Nodes.JsonObject parent)
                    return passthrough;
                var name = parent["name"]?.GetValue<string>() ?? "";
                var artist = parent["artist"]?.GetValue<string>();
                var children = parent[childElement] switch
                {
                    System.Text.Json.Nodes.JsonArray array => array,
                    System.Text.Json.Nodes.JsonObject single => [single.DeepClone()],
                    _ => []
                };
                var titles = children.Select(child => child?[childTitle]?.GetValue<string>() ?? "").ToList();
                var nativeAlbums = childElement == "album" ? DescribeNativeAlbums(children.OfType<System.Text.Json.Nodes.JsonObject>()
                    .Select(child => (object)(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(child) ?? [])), name) : [];
                var missing = await FindMissingSafelyAsync(findMissing, name, artist, titles, nativeAlbums);
                if (missing.Count == 0) return passthrough;
                // An album can hold the listener's file under another title than the service's.
                var held = children.Select(child => child?["id"]?.ToString()).ToHashSet(StringComparer.Ordinal);
                var added = missing.Select(item => System.Text.Json.JsonSerializer.SerializeToNode(item)!.AsObject())
                    .Where(child => !held.Contains(child["id"]?.ToString())).ToArray();
                if (added.Length == 0) return passthrough;
                if (childElement == "song")
                {
                    var discs = AlbumSongs.DiscsBeside(children.Select(child => DiscOf(child?["discNumber"]?.ToString())),
                        [.. added.Select(child => DiscOf(child["discNumber"]?.ToString()))]);
                    foreach (var (child, disc) in added.Zip(discs))
                        if (disc == null) child.Remove("discNumber");
                        else child["discNumber"] = disc;
                }
                foreach (var child in added) children.Add(child);
                if (childElement == "song")
                    children = new System.Text.Json.Nodes.JsonArray(children
                        .OrderBy(child => AlbumTrackOrder(child?["discNumber"]?.ToString(), 1))
                        .ThenBy(child => AlbumTrackOrder(child?["track"]?.ToString()))
                        .Select(child => child!.DeepClone()).ToArray());
                parent[childElement] = children;
                UpdateCounts(parent, childElement, children.Count);
                return Content(new System.Text.Json.Nodes.JsonObject { ["subsonic-response"] = root.DeepClone() }.ToJsonString(),
                    native.ContentType ?? "application/json");
            }

            var document = XDocument.Parse(System.Text.Encoding.UTF8.GetString(native.Body));
            var ns = document.Root?.GetDefaultNamespace() ?? XNamespace.None;
            var parentXml = document.Root?.Element(ns + parentElement);
            if (document.Root?.Attribute("status")?.Value != "ok" || parentXml == null) return passthrough;
            var xmlTitles = parentXml.Elements(ns + childElement).Select(child => child.Attribute(childTitle)?.Value ?? "").ToList();
            var xmlMissing = await FindMissingSafelyAsync(findMissing, parentXml.Attribute("name")?.Value ?? "",
                parentXml.Attribute("artist")?.Value, xmlTitles, childElement == "album"
                    ? DescribeNativeAlbums(parentXml.Elements(ns + childElement).Cast<object>(), parentXml.Attribute("name")?.Value ?? "") : []);
            var xmlHeld = parentXml.Elements(ns + childElement).Select(child => child.Attribute("id")?.Value).ToHashSet(StringComparer.Ordinal);
            var xmlAdded = xmlMissing.OfType<XElement>().Where(child => !xmlHeld.Contains(child.Attribute("id")?.Value)).ToArray();
            if (xmlAdded.Length == 0) return passthrough;
            if (childElement == "song")
            {
                var discs = AlbumSongs.DiscsBeside(parentXml.Elements(ns + childElement).Select(child => DiscOf(child.Attribute("discNumber")?.Value)),
                    [.. xmlAdded.Select(child => DiscOf(child.Attribute("discNumber")?.Value))]);
                foreach (var (child, disc) in xmlAdded.Zip(discs)) child.SetAttributeValue("discNumber", disc);
            }
            foreach (var element in xmlAdded)
            {
                element.Name = ns + childElement;
                parentXml.Add(element);
            }
            if (childElement == "song")
            {
                var ordered = parentXml.Elements(ns + childElement)
                    .OrderBy(child => AlbumTrackOrder(child.Attribute("discNumber")?.Value, 1))
                    .ThenBy(child => AlbumTrackOrder(child.Attribute("track")?.Value)).ToArray();
                parentXml.Elements(ns + childElement).Remove();
                parentXml.Add(ordered);
            }
            var total = parentXml.Elements(ns + childElement).Count();
            if (childElement == "album") parentXml.SetAttributeValue("albumCount", total);
            else parentXml.SetAttributeValue("songCount", total);
            return Content(document.ToString(), native.ContentType ?? "application/xml");
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or System.Xml.XmlException or InvalidOperationException)
        {
            return passthrough;
        }

        static void UpdateCounts(System.Text.Json.Nodes.JsonObject parent, string child, int total)
        {
            if (child == "album") parent["albumCount"] = total;
            else parent["songCount"] = total;
        }
    }

    private async Task<List<object>> FindMissingSafelyAsync(
        Func<string, string?, IReadOnlyCollection<string>, IReadOnlyList<Album>, Task<List<object>>> findMissing,
        string name,
        string? artist,
        IReadOnlyCollection<string> titles,
        IReadOnlyList<Album> nativeAlbums)
    {
        if (string.IsNullOrWhiteSpace(name)) return [];
        try
        {
            return await findMissing(name, artist, titles, nativeAlbums);
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Provider additions were unavailable ({ExceptionType})", error.GetType().Name);
            return [];
        }
    }

    private static Album[] DescribeNativeAlbums(IEnumerable<object> rows, string artist) => rows.Select(row =>
    {
        var album = SubsonicModelMapper.ToNativeItem(row, MusicItemKind.Album).AlbumMetadata!;
        if (string.IsNullOrWhiteSpace(album.Artist)) album.Artist = artist;
        return album;
    }).ToArray();

    private static int? DiscOf(string? value) => int.TryParse(value, out var disc) ? disc : null;

    private static int AlbumTrackOrder(string? value, int fallback = 0) =>
        int.TryParse(value, out var number) && number > 0 ? number : fallback;

    // Virtual playlists are read-only projections; native IDs remain transparent relays.
    [HttpGet, HttpPost]
    [Route("rest/getPlaylist")]
    [Route("rest/getPlaylist.view")]
    public async Task<IActionResult> GetPlaylist()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", string.Empty);
        var format = parameters.GetValueOrDefault("f", "xml");
        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(id))
        {
            return await ReadVirtualPlaylistAsync(id, format, parameters);
        }

        var endpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getPlaylist";
        var result = await _proxyService.RelayRawAsync(
            endpoint, parameters, HttpContext.RequestAborted, Request.Headers);
        var saved = await WritablePlaylists.ReadAsync(CurrentProtocolContext, id, HttpContext.RequestAborted);
        if (saved != null) result = MergeWritablePlaylist(result, saved);
        return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
    }

    [HttpGet, HttpPost]
    [Route("rest/getPlaylists")]
    [Route("rest/getPlaylists.view")]
    public async Task<IActionResult> GetPlaylists()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var endpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getPlaylists";
        var result = await _proxyService.RelayRawAsync(
            endpoint, parameters, HttpContext.RequestAborted, Request.Headers);
        result = await AddStreamedSongsToPlaylistsAsync(result);
        var merged = await _virtualPlaylistProtocolAdapter.ListAsync(
            CurrentProtocolContext,
            format,
            result,
            HttpContext.RequestAborted);
        return _relayProtocolAdapter.CreateResult(merged, $"application/{format}");
    }

    // Synthetic cover IDs encode provider and type as ext-{provider}-{type}-{id}.
    [HttpGet, HttpPost]
    [Route("rest/getCoverArt")]
    [Route("rest/getCoverArt.view")]
    public async Task<IActionResult> GetCoverArt()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");

        if (string.IsNullOrWhiteSpace(id))
            return ErrorWithStatus(format, 10, "Missing id parameter", StatusCodes.Status400BadRequest);

        var mixCoverId = _virtualPlaylistProtocolAdapter.TryParseMixCoverId(id, out var mixPlaylistId);
        if (mixCoverId || _virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(id) || PlaylistIdHelper.IsExternalPlaylist(id))
        {
            var found = await _virtualPlaylistProtocolAdapter.GetMixCoverAsync(
                CurrentProtocolContext, mixCoverId ? mixPlaylistId : id, HttpContext.RequestAborted);
            if (found is { } cover) return await _mixCoverImages.CreateResponseAsync(cover.Input, HttpContext, owner: cover.Owner);
            if (mixCoverId) return NotFound();
        }

        if (PlaylistIdHelper.IsExternalPlaylist(id))
        {
            try
            {
                var (provider, externalId) = PlaylistIdHelper.ParsePlaylistId(id);
                var playlist = await _providerGateway.GetPlaylistAsync(CurrentProtocolContext, provider, externalId);

                var asset = await ResolveExternalImageAsync(
                    provider, "playlist", externalId, playlist?.CoverUrl);
                return asset == null ? NotFound() : File(asset.Bytes, asset.ContentType);
            }
            catch (Exception ex)
            {
                var error = SubsonicExceptionFilter.Map(
                    ex,
                    HttpContext.RequestAborted.IsCancellationRequested);
                _logger.LogWarning(
                    "Playlist cover art failed safely ({ExceptionType})",
                    ex.GetType().Name);
                return StatusCode(error.StatusCode);
            }
        }

        var (isExternal, coverProvider, type, coverExternalId) = _localLibraryService.ParseExternalId(id);

        if (!isExternal)
        {
            try
            {
                var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? "rest/getCoverArt";
                var result = await _proxyService.RelayRawAsync(
                    relayEndpoint,
                    parameters,
                    HttpContext.RequestAborted,
                    Request.Headers);
                return _relayProtocolAdapter.CreateResult(result, "image/jpeg");
            }
            catch (Exception ex)
            {
                var error = SubsonicExceptionFilter.Map(
                    ex,
                    HttpContext.RequestAborted.IsCancellationRequested);
                _logger.LogWarning(
                    "Native Subsonic cover art relay failed safely ({ExceptionType})",
                    ex.GetType().Name);
                return StatusCode(error.StatusCode);
            }
        }

        var coverUrl = await ProviderCoverUrlAsync(coverProvider!, type, coverExternalId!);
        if (coverUrl != null || ProviderArtworkFallback.IsFallback(coverProvider, coverUrl, type ?? "song"))
        {
            int? size = int.TryParse(parameters.GetValueOrDefault("size"), out var requestedSize) && requestedSize > 0 ? requestedSize : null;
            var asset = await ResolveExternalImageAsync(
                coverProvider!, type ?? "song", coverExternalId!, coverUrl, size);
            if (asset != null)
            {
                var etag = ImageConditionalRequestHelper.ComputeStrongETag(asset.Bytes);
                Response.Headers.ETag = etag;
                Response.Headers.CacheControl = $"private, max-age={(asset.IsStandIn ? (int)MediaAssetResolver.StandInFreshFor.TotalSeconds : 86400)}";
                return ImageConditionalRequestHelper.MatchesIfNoneMatch(Request.Headers, etag)
                    ? StatusCode(StatusCodes.Status304NotModified) : File(asset.Bytes, asset.ContentType);
            }
        }

        return NotFound();
    }

    private async Task<string?> ProviderCoverUrlAsync(string provider, string? type, string externalId)
    {
        if (type == "album")
            return await _providerGateway.GetStoredAlbumArtworkAsync(CurrentProtocolContext, provider, externalId) ??
                (await _providerGateway.GetAlbumAsync(CurrentProtocolContext, provider, externalId))?.CoverArtUrl;
        if (type != "artist")
            // Legacy cover IDs may refer to an album with the same external ID.
            return (await GetProviderSongAsync(provider, externalId))?.CoverArtUrl ??
                (await _providerGateway.GetAlbumAsync(CurrentProtocolContext, provider, externalId))?.CoverArtUrl;

        var artist = await GetProviderArtistAsync(provider, externalId);
        if (artist == null) return null;
        await ArtistArtworkCache.PrepareSearchAsync(_cache, CurrentProtocolContext, [], [artist]);
        if (artist.ImageUrl == null && !string.IsNullOrWhiteSpace(artist.ExternalProvider) && !string.IsNullOrWhiteSpace(artist.ExternalId) &&
            await ArtistReleaseLookup.ReadAsync(_providerGateway, CurrentProtocolContext, artist.ExternalProvider, artist.ExternalId, _logger,
                HttpContext.RequestAborted) is { } releases)
            await ArtistArtworkCache.PrepareSearchAsync(_cache, CurrentProtocolContext, [], [artist], releases.Albums, releases.Tracks);
        return artist.ImageUrl;
    }

    private async Task<ResolvedMediaAsset?> ResolveExternalImageAsync(
        string provider,
        string resourceKind,
        string resourceId,
        string? coverUrl,
        int? size = null)
    {
        var actor = CurrentProtocolContext.Actor;
        if (resourceKind == "artist" && await ArtistArtworkCache.IsPlaceholderAsync(_cache, provider, coverUrl)) return null;
        return await _mediaAssets.ResolveAsync(
            new MediaAssetIdentity(
                actor?.EffectiveUserId,
                null,
                provider,
                resourceKind,
                resourceId,
                Revision: resourceKind == "artist" ? "artist-v1:" + coverUrl : null,
                Width: size,
                Height: size),
            async token =>
            {
                // A song whose source names no cover, or one that can't be loaded, may carry one in its own file.
                async Task<MediaAssetSource?> FileCoverAsync() => resourceKind == "song" &&
                    await _providerGateway.ReadSongFileCoverAsync(provider, resourceId, MaximumArtworkBytes, token) is { } cover
                        ? new(cover.Bytes, cover.ContentType) : null;

                if (ProviderArtworkFallback.IsFallback(provider, coverUrl, resourceKind))
                    return await FileCoverAsync() ??
                        await ProviderArtworkFallback.ReadCoverAsync(HttpContext.RequestServices, provider, size, token, coverUrl);
                if (resourceKind == "playlist")
                {
                    var artwork = await _providerGateway.ResolvePlaylistArtworkAsync(
                        CurrentProtocolContext, provider, resourceId, MaximumArtworkBytes);
                    if (artwork != null)
                        return new MediaAssetSource(artwork.Bytes, artwork.ContentType);
                }

                if (!OutboundRequestGuard.TryCreateSafeHttpUri(
                        coverUrl, out var coverUri, out var validationReason) || coverUri == null)
                {
                    _logger.LogWarning(
                        "Blocked external image URL for {Provider}/{ResourceId}: {Reason}",
                        provider, resourceId, validationReason);
                    return null;
                }

                // Cover addresses come from provider and extension metadata, so they are fetched only from public addresses.
                var external = HttpContext?.RequestServices?.GetService<IHttpClientFactory>()?
                    .CreateClient(OutboundRequestGuard.MetadataHttpClientName) ?? _proxyService.HttpClient;
                using var response = await external.GetAsync(coverUri, token);
                var declared = response.Content.Headers.ContentType?.MediaType;
                if (!response.IsSuccessStatusCode ||
                    response.Content.Headers.ContentLength > MaximumArtworkBytes ||
                    declared != null && ImageContent.ContentType(declared, default) == null)
                    return await FileCoverAsync();
                await response.Content.LoadIntoBufferAsync(MaximumArtworkBytes, token);
                var bytes = await response.Content.ReadAsByteArrayAsync(token);
                // Without a declared type the bytes must be a picture; anything else an address answered stays here.
                if (ImageContent.ContentType(declared, bytes) is not { } contentType) return null;
                if (resourceKind == "artist" &&
                    !await ArtistArtworkCache.ObserveAsync(_cache, provider, resourceId, coverUrl!, bytes)) return null;
                return new MediaAssetSource(
                    bytes,
                    contentType,
                    response.Headers.ETag?.Tag,
                    response.Content.Headers.LastModified);
            },
            MaximumArtworkBytes,
            HttpContext.RequestAborted);
    }

    private IActionResult ErrorWithStatus(string format, int code, string message, int statusCode)
    {
        var result = _responseBuilder.CreateError(format, code, message);
        if (result is JsonResult json) json.StatusCode = statusCode;
        if (result is ContentResult content) content.StatusCode = statusCode;
        return result;
    }

    // The library's own copy of a service's song, when this listener may hear it.
    private async Task<string?> LibraryCopyAsync(string id) =>
        _libraryIndex != null &&
        await _libraryIndex.ResolveKnownTrackAsync(CurrentProtocolContext, id, HttpContext.RequestAborted) is { } nativeId &&
        await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().AllowsAsync(HttpContext, nativeId)
            ? nativeId : null;

    // The copy to play; a song a service already began to send goes on from there.
    private async Task<string?> PlayableLibraryCopyAsync(string id)
    {
        var streams = HttpContext.RequestServices.GetService<PlaybackDeliveryActivityStore>();
        if (streams?.ContinuesStream(CurrentProtocolContext, id, Request.Headers.Range) == true) return null;
        var copy = await LibraryCopyAsync(id);
        if (copy != null) streams?.LibraryOpened(CurrentProtocolContext, id);
        return copy;
    }

    #region Helper Methods

    private IActionResult RenderSearchResult(
        (List<object> Songs, List<object> Albums, List<object> Artists) merged,
        bool isJson,
        string resultElement)
    {
        var (mergedSongs, mergedAlbums, mergedArtists) = merged;
        if (isJson)
        {
            return _responseBuilder.CreateJsonResponse(new Dictionary<string, object>
            {
                ["status"] = "ok",
                ["version"] = "1.16.1",
                [resultElement] = new
                {
                    song = mergedSongs,
                    album = mergedAlbums,
                    artist = mergedArtists
                }
            });
        }
        else
        {
            var ns = XNamespace.Get("http://subsonic.org/restapi");
            var searchResult = new XElement(ns + resultElement);

            foreach (var artist in mergedArtists.Cast<XElement>())
            {
                searchResult.Add(artist);
            }
            foreach (var album in mergedAlbums.Cast<XElement>())
            {
                searchResult.Add(album);
            }
            foreach (var song in mergedSongs.Cast<XElement>())
            {
                searchResult.Add(song);
            }

            var doc = new XDocument(
                new XElement(ns + "subsonic-response",
                    new XAttribute("status", "ok"),
                    new XAttribute("version", "1.16.1"),
                    searchResult
                )
            );

            return Content(doc.ToString(), "application/xml");
        }
    }

    #endregion

    [HttpGet, HttpPost]
    [Route("rest/star")]
    [Route("rest/star.view")]
    public Task<IActionResult> Star() => ChangeFavoritesAsync(FavoriteOperation.Favorite);

    [HttpGet, HttpPost]
    [Route("rest/unstar")]
    [Route("rest/unstar.view")]
    public Task<IActionResult> Unstar() => ChangeFavoritesAsync(FavoriteOperation.Unfavorite);

    private async Task<IActionResult> ChangeFavoritesAsync(FavoriteOperation operation)
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        string[] keys = ["id", "albumId", "artistId"];
        var externalIds = keys.SelectMany(parameters.GetAllValues)
            .Where(id => PlaylistIdHelper.IsExternalPlaylist(id) || _localLibraryService.ParseExternalId(id).isExternal)
            .ToHashSet(StringComparer.Ordinal);
        var refuseProvider = externalIds.Count > 0 && !CurrentProtocolContext.CanRunUserScopedWork;
        var native = parameters;
        foreach (var key in keys) native = native.RemoveValues(key, externalIds);
        var hasNative = keys.Any(native.HasNonEmptyValue);
        if (externalIds.Count > 0 && !hasNative)
        {
            if (refuseProvider)
                return _responseBuilder.CreateError(format, 50, "A linked Allstarr user is required for external favorite actions");
            foreach (var id in externalIds) await RecordFavoriteEventSafelyAsync(id, operation);
            return _responseBuilder.CreateOkResponse(format);
        }
        try
        {
            var endpoint = Request.Path.Value?.TrimStart('/') ??
                           (operation == FavoriteOperation.Favorite ? "rest/star" : "rest/unstar");
            var result = await _proxyService.RelayRawAsync(endpoint, native, HttpContext.RequestAborted, Request.Headers);
            if ((int)result.StatusCode is >= 200 and < 300)
            {
                if (refuseProvider)
                    return _responseBuilder.CreateError(format, 50, "Native favorites were relayed; a linked Allstarr user is required for external favorite actions");
                await RecordFavoriteEventsAsync(native, operation);
                foreach (var id in externalIds) await RecordFavoriteEventSafelyAsync(id, operation);
            }
            return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
        }
        catch (HttpRequestException error)
        {
            _logger.LogError("Error connecting to Subsonic server for favorite operation ({ExceptionType})", error.GetType().Name);
            return _responseBuilder.CreateError(format, 0, "Error connecting to Subsonic server");
        }
    }

    [HttpGet, HttpPost]
    [Route("rest/updatePlaylist")]
    [Route("rest/updatePlaylist.view")]
    public async Task<IActionResult> UpdatePlaylist()
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        var writable = await TryWritablePlaylistMutationAsync("updatePlaylist", parameters);
        if (writable != null) return writable;
        var playlistId = parameters.GetValueOrDefault("playlistId", "");
        if (!_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(playlistId))
        {
            return await RelayMutation("rest/updatePlaylist", parameters);
        }

        var route = await _virtualPlaylistProtocolAdapter.ResolveMutationAsync(
            CurrentProtocolContext,
            playlistId,
            HttpContext.RequestAborted);
        if (route == null)
        {
            return _responseBuilder.CreateError(format, 50, "Playlist is not available to this user");
        }

        if (!route.Writable || string.IsNullOrWhiteSpace(route.TargetPlaylistId))
        {
            return _responseBuilder.CreateError(format, 50, "Playlist is read-only");
        }

        return await RelayMutation(
            "rest/updatePlaylist",
            parameters.ReplaceValue("playlistId", route.TargetPlaylistId));
    }

    [HttpGet, HttpPost]
    [Route("rest/scrobble")]
    [Route("rest/scrobble.view")]
    public async Task<IActionResult> Scrobble() =>
        await ScrobblePlaybackAsync(await ExtractAllParameters());

    private async Task<IActionResult> RelayMutation(
        string endpoint,
        SubsonicRequestParameters parameters)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        var relayEndpoint = Request.Path.Value?.TrimStart('/') ?? endpoint;
        try
        {
            var result = await _proxyService.RelayRawAsync(
                relayEndpoint,
                parameters,
                HttpContext.RequestAborted,
                Request.Headers);
            if (endpoint == "rest/savePlayQueue" && UpcomingPlaybackQueue.IsSuccessfulSubsonicSave(result))
            {
                var queue = UpcomingPlaybackQueue.ParseSubsonic(parameters, false);
                _upcomingSongs?.RememberQueue(CurrentProtocolContext, queue.Current, queue.Next);
            }
            return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                "Error connecting to Subsonic server for {Endpoint} ({ExceptionType})",
                relayEndpoint,
                ex.GetType().Name);
            return _responseBuilder.CreateError(format, 0, "Error connecting to Subsonic server");
        }
    }

    private Task RecordFavoriteEventSafelyAsync(string itemId, FavoriteOperation operation) =>
        _favorites.RecordAsync(CurrentProtocolContext, itemId, operation, Request.Headers, HttpContext.RequestAborted);

    private async Task RecordFavoriteEventsAsync(SubsonicRequestParameters parameters, FavoriteOperation operation)
    {
        foreach (var itemId in parameters.GetAllValues("id")
                     .Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.Ordinal))
        {
            await RecordFavoriteEventSafelyAsync(itemId, operation);
        }
    }

    // Lowest-priority catch-all relays unhandled Subsonic methods unchanged.
    [HttpGet, HttpPost]
    [Route("{**endpoint}")]
    public async Task<IActionResult> GenericEndpoint(string endpoint)
    {
        var parameters = await ExtractAllParameters();
        var format = parameters.GetValueOrDefault("f", "xml");
        if (!SubsonicMusicEndpointPolicy.CanRelay(endpoint))
        {
            // Allstarr only exposes music; video, podcasts, sharing and administration stay behind it.
            var denied = _responseBuilder.CreateError(format, 70, "This method is not available through Allstarr");
            switch (denied)
            {
                case JsonResult json: json.StatusCode = StatusCodes.Status404NotFound; break;
                case ContentResult content: content.StatusCode = StatusCodes.Status404NotFound; break;
            }
            return denied;
        }

        var writable = await TryWritablePlaylistMutationAsync(SubsonicMusicEndpointPolicy.MethodName(endpoint), parameters);
        if (writable != null) return writable;

        try
        {
            var method = SubsonicMusicEndpointPolicy.MethodName(endpoint);
            // The one relayed method that answers with a whole song.
            if ("getTranscodeStream".Equals(method, StringComparison.OrdinalIgnoreCase))
                return await TranscodeStreamAsync(endpoint, format, parameters);
            var result = await _proxyService.RelayRawAsync(
                endpoint,
                parameters,
                HttpContext.RequestAborted,
                Request.Headers);
            if ("getUser".Equals(method, StringComparison.OrdinalIgnoreCase))
                result = result with { Body = SubsonicMusicEndpointPolicy.WithoutRefusedRights(result.Body) };
            if ((method is "savePlayQueue" or "savePlayQueueByIndex") && UpcomingPlaybackQueue.IsSuccessfulSubsonicSave(result))
            {
                var queue = UpcomingPlaybackQueue.ParseSubsonic(parameters, method == "savePlayQueueByIndex");
                _upcomingSongs?.RememberQueue(CurrentProtocolContext, queue.Current, queue.Next);
            }
            return _relayProtocolAdapter.CreateResult(result, $"application/{format}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                "Error connecting to Subsonic server for endpoint {Endpoint} ({ExceptionType})",
                endpoint,
                ex.GetType().Name);
            return _responseBuilder.CreateError(format, 0, "Error connecting to Subsonic server");
        }
    }

}
