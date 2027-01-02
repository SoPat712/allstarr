using System.Text.RegularExpressions;
using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Mvc;
using SkiaSharp;
using allstarr.Services.Jellyfin;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private const int MaximumArtworkBytes = 10 * 1024 * 1024;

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

        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(itemId);
        var isPlaylist = _virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(itemId);
        // An address can carry any tag, so a service's cover is kept under the one Allstarr gives it: otherwise each new
        // tag would fetch and convert the same cover again.
        if (!isPlaylist) tag = JellyfinItemArtwork.ServiceCoverTag(itemId, isExternal ? type : null);
        var listener = HttpContext.GetProtocolExecutionContext()?.Actor?.EffectiveUserId;
        var imageKey = isPlaylist
            ? CacheKeyBuilder.BuildImageVariantKey(itemId, imageType, imageIndex, tag, maxWidth, maxHeight,
                Request.Query["quality"], requestedFormat, listener)
            : isExternal
                ? CacheKeyBuilder.BuildImageVariantKey(itemId, tag, maxWidth, maxHeight, EncodedFormat(requestedFormat)?.ToString(), listener)
                : null;
        if (isPlaylist || PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            var found = await _virtualPlaylistProtocolAdapter.GetMixCoverAsync(
                HttpContext.GetProtocolExecutionContext(), itemId, HttpContext.RequestAborted);
            if (found is { } cover)
                return imageType.Equals("Primary", StringComparison.OrdinalIgnoreCase) && imageIndex == 0
                    ? await _mixCoverImages.CreateResponseAsync(cover.Input, HttpContext, owner: cover.Owner, cacheVariant: imageKey) : MissingExternalImage();
        }

        if (isPlaylist)
        {
            var sourceId = await _virtualPlaylistProtocolAdapter.GetImageSourceIdAsync(
                HttpContext.GetProtocolExecutionContext(), itemId, HttpContext.RequestAborted);
            if (sourceId == null) return MissingExternalImage();
            return PlaylistIdHelper.IsExternalPlaylist(sourceId)
                ? await GetPlaylistImage(sourceId, maxWidth, maxHeight, requestedFormat, imageKey!, tag)
                : await RelayCurrentRequestToPlaylistTargetAsync(
                    Request.Path.Value!, itemId, sourceId);
        }

        if (PlaylistIdHelper.IsExternalPlaylist(itemId))
        {
            return await GetPlaylistImage(itemId, maxWidth, maxHeight, requestedFormat, imageKey!, tag);
        }

        if (!isExternal)
        {
            return await RelayCurrentRequestAsync(Request.Path.Value!.TrimStart('/'));
        }

        if (type == "artist")
        {
            var url = await ResolveArtistImageUrlAsync(provider!, externalId!, HttpContext.RequestAborted);
            if (url == null) return MissingExternalImage();
            imageKey += ":" + ArtistImageRevision(url);
        }

        // An app that draws its own placeholder for a cover that does not exist is answered "no picture" where other
        // apps get the service's mark, and its pictures are remembered apart from theirs. Every address of the native
        // API asks that way; on this route an app says so with standin=0.
        var native = HttpContext.Items.ContainsKey(allstarr.Core.ClientApiV2.V2ArtworkUrls.RequestMark) || Request.Query["standin"] == "0";
        if (native) imageKey += ":native";
        var image = new ExternalImage(provider!, type!, externalId!) { Width = maxWidth, Height = maxHeight, Tag = tag, StandIn = !native };
        return await CachedImageAsync(imageKey!, provider!, maxWidth ?? maxHeight, requestedFormat,
            token => ReadItemImageAsync(image, itemId, token), artist: type == "artist" || native, tryAgain: native);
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

    /// <summary>A picture of a service's item, and how it may be found.</summary>
    private sealed record ExternalImage(string Provider, string Kind, string Id)
    {
        public int? Width { get; init; }
        public int? Height { get; init; }
        /// <summary>The version of the picture: Allstarr's own for a song or album, the one the app asked for for a playlist.</summary>
        public string? Tag { get; init; }
        public bool Retry { get; init; }
        public bool StoredOnly { get; init; }
        /// <summary>Whether the service's mark may be shown for a picture that is missing.</summary>
        public bool StandIn { get; init; } = true;
        public bool FromFile { get; init; }
        public ProviderActorContext? Actor { get; init; }
        /// <summary>The address of an artist's picture, which is settled before the picture is looked for.</summary>
        public string? ArtistUrl { get; init; }
        /// <summary>Set when an album has no cover of its own, so that of a song the listener saved may be shown.</summary>
        public bool WantsSavedCover { get; set; }
    }

    // The item's own picture, then its album's, then the one in the song's own file.
    private async Task<ResolvedMediaAsset?> ReadItemImageAsync(ExternalImage image, string itemId, CancellationToken token)
    {
        try
        {
            if (await ResolveExternalImageAsync(image with { Retry = true }, token) is { } asset) return asset;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to fetch cover art for {Provider}/{ExternalId}", image.Provider, image.Id); }

        if (image.Kind == "artist") return await ResolveExternalImageAsync(image, token);
        if (image.Kind != "song") return null;

        ExternalImage? album = null;
        if (HttpContext.GetProtocolExecutionContext() != null)
        {
            try
            {
                var song = await _providerGateway.GetStoredSongAsync(ImageContext(token)!, image.Provider, image.Id);
                var parsed = _localLibraryService.ParseExternalId(song?.AlbumId ?? "");
                if (parsed is { isExternal: true, type: "album" })
                {
                    album = image with { Provider = parsed.provider!, Kind = "album", Id = parsed.externalId! };
                    if (await ResolveExternalImageAsync(album with { StoredOnly = true }, token) is { } albumCover) return albumCover;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogDebug(ex, "Stored album artwork unavailable for {ItemId}", itemId); }
        }
        if (await ResolveExternalImageAsync(image with { FromFile = true }, token) is { } own) return own;
        // Nothing is left but to ask for the album's cover, which may load where the song's didn't.
        return album == null ? null : await ResolveExternalImageAsync(album with { StandIn = false }, token);
    }

    private async Task<ResolvedMediaAsset?> ResolveExternalImageAsync(ExternalImage image, CancellationToken token)
    {
        image = image with { Actor = HttpContext.GetProtocolExecutionContext()?.Actor };
        // Separate revisions keep shared source artwork from reusing a listener-scoped saved-song fallback.
        var revision = image.Kind switch
        {
            "album" => JellyfinItemArtwork.AlbumArtRevision + ":source",
            "song" => JellyfinItemArtwork.AlbumArtRevision,
            _ => null
        };
        if (image.Kind == "artist")
        {
            image = image with { ArtistUrl = await ResolveArtistImageUrlAsync(image.Provider, image.Id, token) };
            if (image.ArtistUrl == null) return null;
            revision = ArtistImageRevision(image.ArtistUrl);
        }
        if (image.Tag != null) revision += ":" + image.Tag;
        // A request that wants no stand-in keeps its pictures apart: a picture is remembered resized, and a resized mark
        // can no longer be told from a cover.
        if (!image.StandIn) revision += ":no-stand-in";
        var identity = new MediaAssetIdentity(
            image.Kind is "song" or "album" or "artist" ? null : image.Actor?.EffectiveUserId,
            null,
            image.Provider,
            image.Kind,
            image.Id,
            Revision: revision,
            Width: image.Width > 0 ? image.Width : null,
            Height: image.Height > 0 ? image.Height : null);
        if (image.FromFile)
            return await _mediaAssets.ResolveAsync(identity, fetch => ReadFileCoverAsync(image, fetch), MaximumArtworkBytes, token);

        var shared = await _mediaAssets.ResolveAsync(identity, fetch => ReadAsync(false, fetch), MaximumArtworkBytes, token);
        if (shared == null && image.Tag != null && image.Kind == "playlist")
            shared = await _mediaAssets.ResolveAsync(identity with { Revision = null },
                _ => Task.FromResult<MediaAssetSource?>(null), MaximumArtworkBytes, token);
        if (shared != null || !image.WantsSavedCover || image.Actor?.EffectiveUserId is not { } listener) return shared;
        var savedRevision = JellyfinItemArtwork.AlbumArtRevision + ":saved" + (image.Tag == null ? "" : ":" + image.Tag) +
            (image.StandIn ? "" : ":no-stand-in");
        return await _mediaAssets.ResolveAsync(identity with { UserId = listener, Revision = savedRevision },
            fetch => ReadAsync(true, fetch), MaximumArtworkBytes, token);

        Task<MediaAssetSource?> ReadAsync(bool savedCover, CancellationToken fetch) => image.Retry
            ? RetryHelper.RetryWithBackoffAsync(() => ReadExternalImageAsync(image, savedCover, fetch), _logger,
                maxRetries: 3, initialDelayMs: 500, cancellationToken: token)
            : ReadExternalImageAsync(image, savedCover, fetch);
    }

    private static string ArtistImageRevision(string url) =>
        "artist-v1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));

    // A song whose source names no cover, or one that can't be loaded, may carry one in its own file. That is a request
    // to the source, so it comes last. Many apps ask for pictures without a sign-in: like a cover's address, the file is
    // then read only for an id that names the source.
    private async Task<MediaAssetSource?> ReadFileCoverAsync(ExternalImage image, CancellationToken token) =>
        image.Kind == "song" && (image.Actor != null || image.Provider != "allstarr") &&
        await _providerGateway.ReadSongFileCoverAsync(image.Provider, image.Id, MaximumArtworkBytes, token) is { } cover
            ? new(cover.Bytes, cover.ContentType) : null;

    private async Task<MediaAssetSource?> ReadExternalImageAsync(ExternalImage image, bool savedCover, CancellationToken token)
    {
        var (provider, kind, id) = image;
        if (kind == "playlist" && ImageContext(token) is { Actor: not null } protocol)
        {
            var artwork = await _providerGateway.ResolvePlaylistArtworkAsync(protocol, provider, id, MaximumArtworkBytes);
            if (artwork != null) return new(artwork.Bytes, artwork.ContentType);
        }

        var coverUrl = image.StoredOnly ? await StoredAlbumCoverUrlAsync(image, token)
            : image.ArtistUrl ?? await GetProviderImageUrlAsync(provider, kind, id, token);
        if ((image.StoredOnly || image.Actor == null) && string.IsNullOrWhiteSpace(coverUrl)) return null;
        if (kind == "artist" && coverUrl?.StartsWith("/Items/", StringComparison.Ordinal) == true)
            return await ReadLibraryImageAsync(image, coverUrl, token);
        if (kind == "artist" && await ArtistArtworkCache.IsPlaceholderAsync(_cache, provider, coverUrl)) return null;
        if (kind == "album" && ProviderArtworkFallback.IsFallback(provider, coverUrl, kind))
        {
            if (image.StoredOnly || image.Actor?.EffectiveUserId == null) return null;
            if (!savedCover) { image.WantsSavedCover = true; return null; }
            if (await SavedSongCoverAsync($"ext-{provider}-album-{id}", token) is { } songCover)
                coverUrl = songCover;
        }
        if (ProviderArtworkFallback.IsFallback(provider, coverUrl, kind))
            return image.StandIn ? await ReadFileCoverAsync(image, token) ?? await ProviderArtworkFallback.ReadCoverAsync(HttpContext.RequestServices, provider,
                image is { Width: { } width, Height: { } height } ? Math.Max(width, height) : image.Width ?? image.Height, token, coverUrl) : null;
        if (OutboundRequestGuard.TryCreateSafeHttpUri(coverUrl, out var coverUri, out var validationReason) && coverUri != null)
            return await DownloadExternalImageAsync(image, coverUri, coverUrl!, token);
        _logger.LogDebug(
            "No usable external image URL for {Type} {Provider}/{ExternalId}: {Reason}",
            kind,
            provider,
            id,
            validationReason);
        return null;
    }

    private async Task<string?> StoredAlbumCoverUrlAsync(ExternalImage image, CancellationToken token)
    {
        using var resolving = RequestTiming.Current?.Stage("resolve");
        return (await _providerGateway.GetStoredAlbumAsync(ImageContext(token)!, image.Provider, image.Id))?.CoverArtUrl;
    }

    // An artist who is in the library too is shown with the library's picture.
    private async Task<MediaAssetSource?> ReadLibraryImageAsync(ExternalImage image, string coverUrl, CancellationToken token)
    {
        var path = coverUrl.Split('?', 2);
        var libraryId = path[0].Split('/')[2];
        // Services fill in this address too, and the id becomes part of a request to the media server.
        if (libraryId.Length == 0 || !libraryId.All(letter => char.IsAsciiLetterOrDigit(letter) || letter == '-')) return null;
        var (body, contentType) = await _proxyService.GetImageAsync(libraryId, maxWidth: image.Width, maxHeight: image.Height,
            imageTag: path.Length == 2 ? Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(path[1])["tag"].ToString() : null,
            clientHeaders: Request.Headers).WaitAsync(token);
        return body != null && contentType != null ? new(body, contentType) : null;
    }

    private async Task<MediaAssetSource?> DownloadExternalImageAsync(ExternalImage image, Uri coverUri, string coverUrl, CancellationToken token)
    {
        var variant = SelectExternalArtworkVariant(coverUri, image.Provider, image.Width, image.Height);
        using var fetching = RequestTiming.Current?.Stage("fetch");
        HttpResponseMessage response;
        var external = ExternalArtworkClient();
        try { response = await external.GetAsync(variant, token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // A transport timeout is transient; a disconnected listener is not retried.
            response = await external.GetAsync(variant, token);
        }
        using var responseLifetime = response;
        if (response.StatusCode is System.Net.HttpStatusCode.TooManyRequests or
            System.Net.HttpStatusCode.ServiceUnavailable)
            throw new HttpRequestException(
                $"Transient error: {response.StatusCode}", null, response.StatusCode);
        var declared = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode ||
            response.Content.Headers.ContentLength > MaximumArtworkBytes ||
            declared != null && ImageContent.ContentType(declared, default) == null)
            return null;
        await response.Content.LoadIntoBufferAsync(MaximumArtworkBytes, token);
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        // Without a declared type the bytes must be a picture; anything else an address answered stays here.
        if (ImageContent.ContentType(declared, bytes) is not { } contentType) return null;
        if (image.Kind == "artist" &&
            !await ArtistArtworkCache.ObserveAsync(_cache, image.Provider, image.Id, coverUrl, bytes)) return null;
        return new MediaAssetSource(
            bytes,
            contentType,
            response.Headers.ETag?.Tag,
            response.Content.Headers.LastModified,
            IsSizeSpecific: variant != coverUri);
    }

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
        using var resolving = RequestTiming.Current?.Stage("resolve");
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
            "album" => await _providerGateway.GetStoredAlbumArtworkAsync(protocol, provider, externalId) ??
                (await _providerGateway.GetAlbumAsync(protocol, provider, externalId))?.CoverArtUrl,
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
            if (await ArtistReleaseLookup.ReadAsync(_providerGateway, ImageContext(token), provider, id, _logger, token) is not { } found) return null;
            await ArtistArtworkCache.PrepareSearchAsync(_cache, ImageContext(token)!, [], [stored], found.Albums, found.Tracks);
            return await ArtistArtworkCache.ResolveAsync(_cache, ImageContext(token), stored);
        }
        string? url;
        try { url = await GetProviderImageUrlAsync(provider, "artist", id, token); }
        catch (ProtocolProviderUnavailableException error)
        {
            // A source that cannot describe the artist now (not signed in, not ready, no artist pages at all) leaves the
            // picture missing: apps show their own placeholder at once instead of retrying an optional image.
            _logger.LogDebug("Artist picture unavailable from {Provider}: {Reason}", provider, error.Message);
            return null;
        }
        var created = await ArtistArtworkCache.ReadResourceAsync(_cache, provider, id) ?? new Artist
        { Id = $"ext-{provider}-artist-{id}", ExternalProvider = provider, ExternalId = id, ImageUrl = url };
        if (await ArtistReleaseLookup.ReadAsync(_providerGateway, ImageContext(token), provider, id, _logger, token) is { } releases)
            await ArtistArtworkCache.PrepareSearchAsync(_cache, ImageContext(token)!, [], [created], releases.Albums, releases.Tracks);
        else
            await ArtistArtworkCache.RememberAsync(_cache, ImageContext(token), created);
        return await ArtistArtworkCache.ResolveResourceAsync(_cache, ImageContext(token), provider, id, url);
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

    private sealed record CachedArtwork(MediaAssetSource? Image, bool Retry = false, bool IsStandIn = false);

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
                result = new(asset == null ? null : await PictureWork.RunAsync(() => FormatImage(asset, requestedFormat), timeout.Token),
                    IsStandIn: asset?.IsStandIn == true);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                result = new(artist ? null : await ProviderArtworkFallback.ReadAsync(HttpContext.RequestServices, provider, size,
                    CancellationToken.None), true);
            }
            if (result.Image != null) await _cache.SetAsync(key, result, result.Retry ? TimeSpan.FromSeconds(60)
                : result.IsStandIn ? MediaAssetResolver.StandInFreshFor : null);
            return result;
        }, CancellationToken.None);
        if (entry.Image == null) return entry.Retry && tryAgain ? ImageNotReady() : MissingExternalImage();
        if (!entry.Retry)
        {
            var image = CreateConditionalImageResponse(entry.Image.Bytes, entry.Image.ContentType);
            if (entry.IsStandIn) Response.Headers.CacheControl = $"private, max-age={(int)MediaAssetResolver.StandInFreshFor.TotalSeconds}";
            return image;
        }
        Response.Headers.CacheControl = "private, max-age=60";
        return File(entry.Image.Bytes, entry.Image.ContentType);
    }

    private static SKEncodedImageFormat? EncodedFormat(string? requested) => requested?.ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => SKEncodedImageFormat.Jpeg,
        "png" => SKEncodedImageFormat.Png,
        "webp" => SKEncodedImageFormat.Webp,
        _ => null
    };

    private MediaAssetSource? FormatImage(
        ResolvedMediaAsset asset,
        string? requestedFormat)
    {
        using var rendering = RequestTiming.Current?.Stage("render");
        var format = EncodedFormat(requestedFormat);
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

    // Cover addresses come from provider and extension metadata, so they are fetched only from public addresses.
    private HttpClient ExternalArtworkClient() =>
        HttpContext?.RequestServices?.GetService<IHttpClientFactory>()?.CreateClient(OutboundRequestGuard.MetadataHttpClientName) ??
        _proxyService.HttpClient;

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
}
