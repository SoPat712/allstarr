using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using allstarr.Core.Music;
using allstarr.Services.Jellyfin;
using allstarr.Core.Protocols;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    [HttpGet("Items/Filters", Order = 1)]
    [HttpGet("Items/Filters2", Order = 1)]
    [HttpGet("Genres", Order = 1)]
    [HttpGet("Studios", Order = 1)]
    [HttpGet("Years", Order = 1)]
    public Task<IActionResult> GetConstrainedMusicBrowse() =>
        ProxyConstrainedMusicQueryAsync("IncludeItemTypes", JellyfinMusicEndpointPolicy.DefaultMusicItemTypes);

    [HttpGet("Items/Suggestions", Order = 1)]
    [HttpGet("Users/{userId}/Suggestions", Order = 1)]
    public Task<IActionResult> GetConstrainedMusicSuggestions() =>
        ProxyConstrainedMusicQueryAsync("Type", JellyfinMusicEndpointPolicy.DefaultMusicItemTypes);

    // Jellyfin builds this list from songs and shows their albums. Asked for every music kind, 10.11 lists artists and
    // the same album several times.
    [HttpGet("Items/Latest", Order = 1)]
    [HttpGet("Users/{userId}/Items/Latest", Order = 1)]
    public Task<IActionResult> GetConstrainedMusicLatest() => ProxyConstrainedMusicQueryAsync("IncludeItemTypes", "Audio");

    [HttpGet("UserItems/Resume", Order = 1)]
    [HttpGet("Users/{userId}/Items/Resume", Order = 0)]
    public Task<IActionResult> GetConstrainedMusicResume() =>
        ProxyConstrainedMusicQueryAsync("IncludeItemTypes", JellyfinMusicEndpointPolicy.DefaultMusicItemTypes,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["MediaTypes"] = "Audio" });

    [HttpGet("Library/MediaFolders", Order = 1)]
    [HttpGet("UserViews", Order = 1)]
    [HttpGet("Users/{userId}/Views", Order = 1)]
    public async Task<IActionResult> GetMusicLibraryViews()
    {
        var endpoint = BuildCurrentEndpoint();
        var (body, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        if (statusCode == StatusCodes.Status403Forbidden &&
            Request.Path.Value?.TrimEnd('/').Equals("/Library/MediaFolders", StringComparison.OrdinalIgnoreCase) == true)
        {
            body?.Dispose();
            (body, statusCode) = await _proxyService.GetJsonAsync(
                $"UserViews{Request.QueryString}", null, Request.Headers);
        }
        return FilterMusicLibraryViews(body, statusCode);
    }

    private IActionResult FilterMusicLibraryViews(
        JsonDocument? body,
        int statusCode,
        bool rootFoldersOnly = false,
        int startIndex = 0,
        int? limit = null)
    {
        if (body == null) return HandleProxyResponse(body, statusCode);

        using (body)
        {
            if (statusCode != StatusCodes.Status200OK)
                return HandleProxyResponse(body, statusCode);

            _virtualPlaylistProtocolAdapter.RememberLibraryViews(HttpContext.RequireProtocolExecutionContext(), body.RootElement);
            var original = body.RootElement.GetRawText();
            var root = JsonNode.Parse(original) as JsonObject;
            if (root?["Items"] is not JsonArray items)
                return Content(original, "application/json");

            var filtered = items
                .Where(item => item is JsonObject candidate && IsMusicLibraryView(candidate, rootFoldersOnly))
                .Select(item => item!.DeepClone())
                .ToArray();
            items.Clear();
            foreach (var item in filtered.Skip(Math.Max(0, startIndex)).Take(Math.Max(0, limit ?? int.MaxValue)))
                items.Add(item);
            root["TotalRecordCount"] = filtered.Length;
            if (rootFoldersOnly) root["StartIndex"] = Math.Max(0, startIndex);

            return Content(root.ToJsonString(), "application/json");
        }
    }

    // Views and root folders keep the music libraries and the playlists folder, as Jellyfin lists them, so apps that
    // browse by library tiles still show Playlists; other libraries (films, shows) are left out.
    private static bool IsMusicLibraryView(JsonObject candidate, bool rootFoldersOnly)
    {
        var type = candidate["Type"]?.GetValue<string>();
        var collectionType = candidate["CollectionType"]?.GetValue<string>();
        if (JellyfinMusicEndpointPolicy.IsPlaylistsFolder(type, collectionType)) return true;
        return rootFoldersOnly
            ? JellyfinMusicEndpointPolicy.IsMusicLibraryFolder(type, collectionType)
            : string.Equals(collectionType, "music", StringComparison.OrdinalIgnoreCase);
    }

    // The one part of the configuration a listener's app reads. The rest stays closed.
    [HttpGet("System/Configuration/encoding")]
    public Task<IActionResult> GetEncodingConfiguration() => RelayCurrentRequestAsync("System/Configuration/encoding");

    [HttpGet("Items/Root", Order = 1)]
    public async Task<IActionResult> GetMusicLibraryRoot()
    {
        var credentialQuery = Request.Query
            .Where(item => item.Key.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
                           item.Key.Equals("access_token", StringComparison.OrdinalIgnoreCase) ||
                           item.Key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) ||
                           item.Key.Equals("UserId", StringComparison.OrdinalIgnoreCase))
            .SelectMany(item => item.Value.Select(value =>
                new KeyValuePair<string, string?>(item.Key, value)))
            .ToArray();
        var queryString = QueryString.Create(credentialQuery);
        var musicLibraryIds = await _proxyService.GetMusicLibraryIdsForFilteringAsync(
            queryString.Value,
            Request.Headers);
        if (musicLibraryIds.Count == 0)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "A Jellyfin music library could not be identified." });

        var endpoint = musicLibraryIds.Count == 1
            ? $"Items/{Uri.EscapeDataString(musicLibraryIds[0])}{queryString}"
            : $"Items/Root{queryString}";
        var (body, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        return HandleProxyResponse(body, statusCode);
    }

    [HttpGet("Items/Counts", Order = 1)]
    public async Task<IActionResult> GetMusicItemCounts()
    {
        var (body, statusCode) = await _proxyService.GetJsonAsync(BuildCurrentEndpoint(), null, Request.Headers);
        if (body == null) return HandleProxyResponse(body, statusCode);

        using (body)
        {
            var root = JsonNode.Parse(body.RootElement.GetRawText()) as JsonObject ?? new JsonObject();
            foreach (var key in new[]
                     {
                         "MovieCount", "SeriesCount", "EpisodeCount", "MusicVideoCount",
                         "TrailerCount", "ProgramCount", "BookCount", "BoxSetCount"
                     })
            {
                root[key] = 0;
            }

            root["ItemCount"] = Number(root, "SongCount") + Number(root, "AlbumCount") + Number(root, "ArtistCount");
            return Content(root.ToJsonString(), "application/json");
        }
    }

    [HttpGet("Items/{itemId}/PlaybackInfo", Order = 1)]
    [HttpPost("Items/{itemId}/PlaybackInfo", Order = 1)]
    public async Task<IActionResult> GetMusicPlaybackInfo(string itemId)
    {
        var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(itemId);
        if (isExternal && type == "song" && await ResolveKnownNativeTrackAsync(itemId) is { } nativeId)
            return await ProxyPlaybackInfoAsync($"Items/{Uri.EscapeDataString(nativeId)}/PlaybackInfo{NativeQuery(nativeId)}");
        if (!isExternal)
        {
            var upstream = BuildCurrentEndpoint();
            return await ProxyPlaybackInfoAsync(upstream);
        }

        if (!string.Equals(type, "song", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(externalId))
        {
            return NotFound(new { error = "The external item is not a playable track." });
        }

        var song = await GetProviderSongAsync(provider, externalId);
        if (song == null) return NotFound(new { error = "Track metadata was not found." });

        // Preserve a new alias until playback records it; known recordings keep their saved ID.
        if (!song.CanonicalRecordingId.HasValue) song.Id = itemId;

        var deliveryRequest = await ReadAudioDeliveryRequestAsync();
        var delivery = await _streamOpener.InspectAsync(
            HttpContext.RequireProtocolExecutionContext() with { RequestedItemId = itemId }, provider, externalId, deliveryRequest);
        var mediaSources = _responseBuilder.CreatePlaybackMediaSources(song, delivery);
        return new JsonResult(new
        {
            MediaSources = mediaSources ?? Array.Empty<object>(),
            PlaySessionId = Guid.NewGuid().ToString("N"),
            ErrorCode = delivery.Supported ? null : "NoCompatibleStream"
        });
    }

    private async Task<IActionResult> ProxyPlaybackInfoAsync(string endpoint)
    {
        if (HttpMethods.IsPost(Request.Method))
        {
            using var reader = new StreamReader(Request.Body);
            var body = await reader.ReadToEndAsync(HttpContext.RequestAborted);
            var (result, statusCode) = await _proxyService.PostJsonAsync(endpoint, body, Request.Headers);
            return HandleProxyResponse(result, statusCode);
        }

        var (getResult, getStatus) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        return HandleProxyResponse(getResult, getStatus);
    }

    private async Task<IActionResult> ProxyConstrainedMusicQueryAsync(
        string parameterName,
        string defaults,
        IReadOnlyDictionary<string, string>? additionalDefaults = null)
    {
        var query = QueryHelpers.ParseQuery(Request.QueryString.Value ?? string.Empty)
            .ToDictionary(entry => entry.Key, entry => entry.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        if (!query.TryGetValue(parameterName, out var types) || string.IsNullOrWhiteSpace(types))
        {
            query[parameterName] = defaults;
        }
        if (additionalDefaults != null)
        {
            foreach (var (key, value) in additionalDefaults)
            {
                if (!query.TryGetValue(key, out var current) || string.IsNullOrWhiteSpace(current)) query[key] = value;
            }
        }

        var path = Request.Path.Value?.TrimStart('/') ?? string.Empty;
        var endpoint = query.Count == 0
            ? path
            : path + QueryString.Create(query.Select(entry => new KeyValuePair<string, string?>(entry.Key, entry.Value)));
        var (body, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        return HandleProxyResponse(body, statusCode);
    }

    private async Task<IActionResult> ProxyMusicItemsResponseAsync(string endpoint)
    {
        var (body, statusCode) = await _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        return HandleProxyResponse(body == null ? null : KeepMusicRows(body), statusCode);
    }

    /// <summary>The media server's list without the rows that are not music, otherwise as it answered.</summary>
    private static JsonDocument KeepMusicRows(JsonDocument body, bool folders = false)
    {
        if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("Items", out var rows) ||
            rows.ValueKind != JsonValueKind.Array) return body;
        bool Kept(JsonElement row) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("Type", out var type) &&
            type.ValueKind == JsonValueKind.String && (JellyfinMusicEndpointPolicy.IsMusicItemType(type.GetString()) ||
                                                       folders && type.ValueEquals("Folder"));
        if (rows.EnumerateArray().All(Kept)) return body;
        using (body)
        {
            var root = JsonObject.Create(body.RootElement)!;
            var kept = new JsonArray(rows.EnumerateArray().Where(Kept).Select(row => JsonNode.Parse(row.GetRawText())).ToArray());
            root["Items"] = kept;
            // An app pages by the total, so only the rows left out come off it.
            root["TotalRecordCount"] = body.RootElement.TryGetProperty("TotalRecordCount", out var total) && total.TryGetInt32(out var count)
                ? Math.Max(kept.Count, count - (rows.GetArrayLength() - kept.Count)) : kept.Count;
            return JsonSerializer.SerializeToDocument(root);
        }
    }

    private string BuildCurrentEndpoint() =>
        (Request.Path.Value?.TrimStart('/') ?? string.Empty) + Request.QueryString.Value;

    private static int Number(JsonObject root, string name) =>
        root[name]?.GetValue<int>() ?? 0;

    private async Task<ProviderAudioDeliveryRequest> ReadAudioDeliveryRequestAsync()
    {
        if (!HttpMethods.IsPost(Request.Method) || Request.ContentLength == 0 || Request.ContentType == null)
            return ProviderAudioDeliveryRequests.Jellyfin(Request.Query);
        try
        {
            using var body = await JsonDocument.ParseAsync(Request.Body, cancellationToken: HttpContext.RequestAborted);
            if (body.RootElement.ValueKind != JsonValueKind.Object)
                return new() { Error = "Invalid audio profile." };
            return ProviderAudioDeliveryRequests.Jellyfin(Request.Query, body.RootElement);
        }
        catch (JsonException)
        {
            return new() { Error = "Invalid audio profile." };
        }
    }
}
