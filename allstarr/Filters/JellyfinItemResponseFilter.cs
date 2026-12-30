using allstarr.Core.Artwork;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Playlists;
using allstarr.Core.Favorites;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace allstarr.Filters;

public sealed class JellyfinItemResponseFilter(JellyfinProxyService proxy, IMediaAssetResolver? artwork = null,
    FavoriteViewReader? favorites = null, ProviderUserDataStore? userData = null) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        try
        {
            await PrepareAsync(context.Result, context.HttpContext);
        }
        catch (HttpRequestException)
        {
            context.Result = new StatusCodeResult(StatusCodes.Status502BadGateway);
        }
        await next();
    }

    internal async Task PrepareAsync(IActionResult result, HttpContext http)
    {
        var root = result switch
        {
            JsonResult json => JsonSerializer.SerializeToNode(json.Value),
            ContentResult { ContentType: "application/json", Content: { } content } => JsonNode.Parse(content),
            _ => null
        };
        if (root == null) return;
        if (await HydrateStandaloneUserDataAsync(root, result, http)) return;
        var allItems = BaseItems(root).ToArray();
        var items = allItems.Where(IsExternal).ToArray();
        if (items.Length == 0) return;
        var virtualPlaylistsOnly = items.All(item => PlaylistVirtualizationService.TryParseProtocolId(item["Id"]!.GetValue<string>(), out _));
        using var merging = allstarr.Core.Operations.RequestTiming.Current?.Stage("merge");

        var instance = http.GetProtocolExecutionContext()?.BackendInstanceId;
        if (instance == null) return;
        var nativeServerId = allItems.Where(item => !IsExternal(item))
            .Select(item => item["ServerId"]?.GetValue<string>()).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
        if (nativeServerId != null) proxy.RememberServerId(instance, nativeServerId);
        var serverId = await proxy.GetServerIdAsync(instance, http.RequestAborted);
        http.Items[JellyfinResponseBuilder.ServerIdItemKey] = serverId;
        IReadOnlyList<FavoriteViewItem> favoriteView = favorites == null || virtualPlaylistsOnly ? [] : await favorites.ReadForRequestAsync(http);
        var saved = favoriteView.Select(item => item.ItemId).ToHashSet(FavoriteViewReader.ItemComparer(favoriteView));
        await HydrateItemUserDataAsync(items, http);
        await HydrateSavedMembershipAsync(items, http);
        foreach (var item in items)
        {
            item.Remove("ServerId");
            item.Insert(Math.Min(1, item.Count), "ServerId", JsonValue.Create(serverId));
            if (artwork != null && item["ImageTags"]?["Primary"] is JsonValue primary &&
                primary.TryGetValue<string>(out var tag) && !string.IsNullOrWhiteSpace(tag))
            {
                var parsed = LocalLibraryService.ParseExternalResource(item["Id"]!.GetValue<string>());
                if (parsed.isExternal && await artwork.GetCachedBlurHashAsync(new MediaAssetIdentity(
                    http.GetProtocolExecutionContext()?.Actor?.EffectiveUserId, null,
                    parsed.provider!, parsed.type!, parsed.externalId!)) is { Length: > 0 } hash)
                {
                    var hashes = new JsonObject { [tag] = hash };
                    if (item["AlbumPrimaryImageTag"] is JsonValue albumTag && albumTag.TryGetValue<string>(out var album))
                        hashes[album] = hash;
                    item["ImageBlurHashes"] = new JsonObject { ["Primary"] = hashes };
                }
            }
            var id = item["Id"]!.GetValue<string>();
            if (FavoriteDisplaySnapshot.Resource(id) != null && item["UserData"] is JsonObject userData)
                userData["IsFavorite"] = saved.Contains(id);
            if (!http.Items.ContainsKey(JellyfinItemFields.PlaylistMembersKey)) JellyfinItemFields.ForRequest(http).Apply(item);
        }
        if (bool.TryParse(http.Request.Query["IsFavorite"], out var favoriteOnly))
            FilterProviderFavorites(root, favoriteOnly);
        else if (http.Request.Query["Filters"].ToString().Split(',', StringSplitOptions.TrimEntries)
            .Contains("IsFavorite", StringComparer.OrdinalIgnoreCase))
            FilterProviderFavorites(root, true);
        if (!http.Response.HasStarted)
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.Remove("ETag");
            http.Response.Headers.Remove("Last-Modified");
        }
        if (result is JsonResult jsonResult) jsonResult.Value = root;
        else if (result is ContentResult contentResult)
            contentResult.Content = JellyfinQueryResponseRows.Preserve(
                NativeItemText.PreserveJson(contentResult.Content!, root.ToJsonString(), "Id"), http);
    }

    private static bool IsExternal(JsonObject item)
    {
        var id = item["Id"]!.GetValue<string>();
        return id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(PlaylistVirtualizationService.IdPrefix, StringComparison.Ordinal) ||
            id.StartsWith(PlaylistVirtualizationService.UnresolvedItemPrefix, StringComparison.Ordinal);
    }

    private static IEnumerable<JsonObject> BaseItems(JsonNode node)
    {
        if (node is JsonObject item)
        {
            if (!item.ContainsKey("ItemId") && item["Id"] is JsonValue id && id.TryGetValue<string>(out _) &&
                item["Type"] is JsonValue type && type.TryGetValue<string>(out var kind) &&
                kind is "Audio" or "MusicAlbum" or "MusicArtist" or "Playlist")
            {
                yield return item;
                if (!IsExternal(item)) yield break;
            }
            foreach (var child in item.Select(pair => pair.Value).OfType<JsonNode>())
                foreach (var nested in BaseItems(child)) yield return nested;
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.OfType<JsonNode>())
                foreach (var nested in BaseItems(child)) yield return nested;
        }
    }

    private static async Task HydrateSavedMembershipAsync(IEnumerable<JsonObject> items, HttpContext http)
    {
        var datedItems = items.Where(item => item["Type"]?.GetValue<string>() != "Playlist").ToArray();
        if (datedItems.Length == 0 || !JellyfinItemFields.ForRequest(http).Includes("DateCreated")) return;
        var reader = http.RequestServices?.GetService<SavedLibraryReader>();
        if (reader == null) return;
        var dates = await reader.ReadDatesForRequestAsync(http);
        foreach (var item in datedItems)
            if (item["Id"]?.GetValue<string>() is { } id && dates.TryGetValue(id, out var added))
                item["DateCreated"] = added.ToString("O");
    }

    private async Task HydrateItemUserDataAsync(JsonObject[] items, HttpContext http)
    {
        if (userData == null) return;
        var saved = await userData.ReadForRequestAsync(http, items.Select(item => item["Id"]!.GetValue<string>()));
        foreach (var item in items)
        {
            var id = item["Id"]!.GetValue<string>();
            if (ProviderUserDataStore.IsProviderItem(id) && item["UserData"] is JsonObject data)
                MusicUserDataProjection.Jellyfin(data, saved.GetValueOrDefault(id) ?? new());
        }
    }

    private async Task<bool> HydrateStandaloneUserDataAsync(JsonNode root, IActionResult result, HttpContext http)
    {
        if (userData == null || root is not JsonObject data || data["ItemId"] is not JsonValue value ||
            !value.TryGetValue<string>(out var id) || !ProviderUserDataStore.IsProviderItem(id) ||
            !data.ContainsKey("PlaybackPositionTicks") || !data.ContainsKey("IsFavorite")) return false;
        var saved = await userData.ReadForRequestAsync(http, [id]);
        MusicUserDataProjection.Jellyfin(data, saved.GetValueOrDefault(id) ?? new());
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.Remove("ETag");
        http.Response.Headers.Remove("Last-Modified");
        if (result is JsonResult json) json.Value = root;
        else if (result is ContentResult content)
            content.Content = NativeItemText.PreserveJson(content.Content!, root.ToJsonString(), "Id");
        return true;
    }

    private static void FilterProviderFavorites(JsonNode node, bool favorite)
    {
        if (node is JsonObject root)
        {
            if (root["Items"] is JsonArray items)
            {
                var excluded = items.OfType<JsonObject>().Where(item =>
                    item["Id"] is JsonValue id && id.TryGetValue<string>(out var value) &&
                    FavoriteDisplaySnapshot.Resource(value) != null && item["UserData"] is JsonObject data &&
                    data["IsFavorite"]?.GetValue<bool>() != favorite).ToArray();
                foreach (var item in excluded) items.Remove(item);
                if (root["TotalRecordCount"] is JsonValue count && count.TryGetValue<long>(out var total))
                    root["TotalRecordCount"] = Math.Max(0, total - excluded.Length);
            }
            foreach (var child in root.Select(pair => pair.Value).OfType<JsonNode>()) FilterProviderFavorites(child, favorite);
        }
        else if (node is JsonArray array)
            foreach (var child in array.OfType<JsonNode>()) FilterProviderFavorites(child, favorite);
    }
}
