using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Protocols;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private async Task<IActionResult> ReadItemsByIdsAsync(
        string ids, int startIndex, int limit, string? userId)
    {
        // Jellyfin lists an item once however often an app names it.
        var requested = ids.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Length == 0) return CreateEmptyItemsResponse(startIndex);

        var execution = HttpContext.RequireProtocolExecutionContext();
        var items = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var nativeIds = new List<string>();
        var synthesizedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var itemId in requested)
        {
            var fork = await WritablePlaylists.ReadForkAsync(execution, itemId, HttpContext.RequestAborted);
            if (fork != null)
            {
                items[itemId] = JsonSerializer.SerializeToNode(_virtualPlaylistProtocolAdapter.ToItem(
                    ExternalTrackPresentation.ApplyPreferences(fork.Playlist, execution.Policy), itemId))!.AsObject();
                items[itemId]["ParentId"] = await _virtualPlaylistProtocolAdapter.PlaylistsFolderIdAsync(execution, HttpContext.RequestAborted);
                synthesizedIds.Add(itemId);
                continue;
            }
            if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(itemId))
            {
                if (await _virtualPlaylistProtocolAdapter.ReadItemAsync(execution, itemId, HttpContext.RequestAborted) is JsonResult view)
                {
                    items[itemId] = JsonSerializer.SerializeToNode(view.Value)!.AsObject();
                    synthesizedIds.Add(itemId);
                }
                continue;
            }
            var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(itemId);
            if (!isExternal)
            {
                if (!itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)) nativeIds.Add(itemId);
                continue;
            }

            var item = type switch
            {
                "song" => await _providerGateway.GetSongAsync(execution, provider!, externalId!) is { } song
                    ? _responseBuilder.ConvertSongToJellyfinItem(song) : null,
                "album" => await GetProviderAlbumAsync(provider!, externalId!, HttpContext.RequestAborted) is { } album
                    ? _responseBuilder.ConvertAlbumToJellyfinItem(album) : null,
                "artist" => await _providerGateway.GetArtistAsync(execution, provider!, externalId!) is { } artist
                    ? _responseBuilder.ConvertArtistToJellyfinItem(artist) : null,
                _ => null
            };
            if (item != null) items[itemId] = JsonSerializer.SerializeToNode(item)!.AsObject();
        }

        var parentId = Request.Query["ParentId"].ToString();
        var playlistsOnly = Request.Path.Value?.TrimEnd('/').Equals("/Playlists", StringComparison.OrdinalIgnoreCase) == true;
        var playlistRequest = playlistsOnly || JellyfinProviderQuery.Values(Request.Query["IncludeItemTypes"].ToString())
            .Contains("Playlist", StringComparer.OrdinalIgnoreCase);
        var musicPlaylistParent = nativeIds.Count > 0 && playlistRequest && parentId.Length > 0 &&
            await _virtualPlaylistProtocolAdapter.IsMusicLibraryAsync(execution, parentId, HttpContext.RequestAborted);
        JsonObject envelope = new();
        if (nativeIds.Count > 0)
        {
            var query = LibraryItemsQuery(nativeIds, userId);
            var (result, statusCode) = await _proxyService.GetJsonAsync(
                QueryHelpers.AddQueryString("Items", query), null, Request.Headers);
            if (statusCode != StatusCodes.Status200OK || result == null)
                return HandleProxyResponse(result, statusCode);

            envelope = JsonNode.Parse(result.RootElement.GetRawText()) as JsonObject ?? new JsonObject();
            var selected = nativeIds.ToHashSet(StringComparer.Ordinal);
            if (envelope["Items"] is JsonArray nativeItems)
            {
                foreach (var row in nativeItems.OfType<JsonObject>())
                {
                    if (row["Id"] is JsonValue value && value.TryGetValue<string>(out var id) &&
                        selected.Contains(id) && JellyfinMusicEndpointPolicy.IsMusicItem(row))
                        items[id] = row;
                }
            }
        }

        if (musicPlaylistParent && nativeIds.Any(id => !items.ContainsKey(id)))
        {
            var query = LibraryItemsQuery(nativeIds.Where(id => !items.ContainsKey(id)).ToArray(), userId);
            query.Remove("ParentId");
            query["IncludeItemTypes"] = "Playlist";
            query["Fields"] = string.Join(',', new[] { query.GetValueOrDefault("Fields"), "DateCreated,Etag,ParentId,Path,SortName,ProviderIds,ChildCount,Overview" }
                .Where(value => !string.IsNullOrEmpty(value)));
            var (result, statusCode) = await _proxyService.GetJsonAsync(
                QueryHelpers.AddQueryString("Items", query), null, Request.Headers);
            using (result)
            {
                if (statusCode != StatusCodes.Status200OK || result == null)
                    return HandleProxyResponse(result, statusCode);
                if (result.RootElement.TryGetProperty("Items", out var rows))
                    foreach (var row in rows.EnumerateArray())
                        if (row.TryGetProperty("Type", out var type) && type.GetString() == "Playlist" &&
                            row.TryGetProperty("Id", out var id) && nativeIds.Contains(id.GetString()!, StringComparer.Ordinal))
                        {
                            var item = JsonNode.Parse(row.GetRawText())!.AsObject();
                            new JellyfinItemFields(Request.Query).Apply(item);
                            items[id.GetString()!] = item;
                        }
            }
        }

        var playlistRows = items.Values.Where(item => item["Type"]?.ToString() == "Playlist").ToArray();
        if (playlistRows.Length > 0)
        {
            var visibleTargetIds = playlistRows.Select(item => item["Id"]?.ToString() ?? "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var summaries = await _virtualPlaylistProtocolAdapter.ListAsync(execution, HttpContext.RequestAborted, visibleTargetIds);
            await OverlayPlaylistSummariesAsync(playlistRows, summaries, execution);
        }

        var filter = new JellyfinProviderQuery(Request.Query);
        var mediaTypes = JellyfinProviderQuery.Values(Request.Query["MediaTypes"].ToString());
        var candidates = requested.Where(items.ContainsKey).Where(id => !playlistsOnly || items[id]["Type"]?.ToString() == "Playlist").Where(id => !synthesizedIds.Contains(id) ||
            filter.Matches(JsonSerializer.Deserialize<Dictionary<string, object?>>(items[id].ToJsonString())!) &&
            (mediaTypes.Length == 0 || mediaTypes.Contains("Audio", StringComparer.OrdinalIgnoreCase)))
            .ToArray();
        var musicParent = musicPlaylistParent || parentId.Length > 0 && candidates.Any(id => synthesizedIds.Contains(id) &&
            !parentId.Equals(items[id]["ParentId"]?.ToString(), StringComparison.OrdinalIgnoreCase)) &&
            await _virtualPlaylistProtocolAdapter.IsMusicLibraryAsync(execution, parentId, HttpContext.RequestAborted);
        var ordered = candidates.Where(id => !synthesizedIds.Contains(id) || parentId.Length == 0 || musicParent ||
                parentId.Equals(items[id]["ParentId"]?.ToString(), StringComparison.OrdinalIgnoreCase))
            .Select(id => items[id]).ToArray();
        envelope["Items"] = new JsonArray(ordered.Skip(Math.Max(0, startIndex)).Take(Math.Max(0, limit))
            .Select(item => item.DeepClone()).ToArray());
        envelope["TotalRecordCount"] = ordered.Length;
        envelope["StartIndex"] = startIndex;
        return new JsonResult(envelope);
    }

    // The app's own request, asking for these items only.
    private Dictionary<string, string?> LibraryItemsQuery(IReadOnlyCollection<string> ids, string? userId)
    {
        var query = Request.Query.ToDictionary(
            pair => pair.Key, pair => (string?)pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        query["Ids"] = string.Join(',', ids);
        query["StartIndex"] = "0";
        query["Limit"] = ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(userId)) query["userId"] = userId;
        return query;
    }
}
