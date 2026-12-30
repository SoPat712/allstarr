using allstarr.Providers.Contracts;
using System.Globalization;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Favorites;
using allstarr.Core.Protocols;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private async Task<IActionResult> ReadFavoriteItemsAsync(string? searchTerm, string? includeItemTypes,
        int startIndex, int limit, string? userId, string? nativeEndpoint = null)
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        IReadOnlyList<FavoriteViewItem> saved = [];
        if (_favoriteViews != null && (userId == null || userId == context.VerifiedBackendPrincipalId))
        {
            try { saved = await _favoriteViews.ReadForRequestAsync(HttpContext); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { _logger.LogWarning("Saved favorites are unavailable ({ExceptionType})", exception.GetType().Name); }
        }
        var parent = Request.Query["ParentId"].ToString();
        var libraryScope = parent.Length != 0 && saved.Count != 0 && await IsListenerMusicLibraryAsync(parent) ? parent : _settings.LibraryId;
        var types = (includeItemTypes ?? JellyfinMusicEndpointPolicy.DefaultMusicItemTypes)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = Request.Query["Ids"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(FavoriteViewReader.ItemComparer(saved));
        var favoriteRows = saved.Where(item => ids.Count == 0 || ids.Contains(item.ItemId))
            .Where(item => JellyfinFavoriteScope.Matches(item, Request.Query, libraryScope))
            .Where(item => string.IsNullOrWhiteSpace(searchTerm) || item.Display.Title.Contains(searchTerm, StringComparison.OrdinalIgnoreCase) ||
                item.Display.Artists.Any(artist => artist.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)) ||
                item.Display.Album?.Contains(searchTerm, StringComparison.OrdinalIgnoreCase) == true)
            .Select(item => (Item: item, Row: _responseBuilder.ConvertFavoriteToJellyfinItem(item)))
            .Where(item => types.Contains(item.Row["Type"]?.ToString() ?? "")).ToArray();
        foreach (var (item, row) in favoriteRows)
            row[JellyfinFavoriteProtocolAdapter.FavoritedAtField] = JellyfinFavoriteProtocolAdapter.FormatFavoritedAt(item.FavoritedAt);
        var favorites = favoriteRows.Select(item => item.Row).ToArray();
        var query = Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        query["IncludeItemTypes"] = string.Join(',', types);
        if (searchTerm != null) query["SearchTerm"] = searchTerm;
        var start = Math.Max(0, startIndex);
        var size = Math.Max(0, limit);
        var sortBy = Request.Query["SortBy"].ToString();
        var sortOrder = Request.Query["SortOrder"].ToString();
        IHeaderDictionary headers = Request.Headers;
        if (favorites.Length != 0)
        {
            headers = new HeaderDictionary(Request.Headers.Where(header =>
                    !header.Key.Equals("If-None-Match", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("If-Modified-Since", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase));
        }
        var endpoint = nativeEndpoint ?? (userId == null ? "Items" : JellyfinItemRoutes.Items(userId));
        var restricted = JellyfinFavoriteScope.RestrictNativeQuery(query);
        async Task<(System.Text.Json.JsonDocument? Native, int Status)> ReadNativeAsync() => restricted
            ? (System.Text.Json.JsonSerializer.SerializeToDocument(new { Items = Array.Empty<object>(), TotalRecordCount = 0, StartIndex = start }), 200)
            : await _proxyService.GetJsonAsync(endpoint, query, headers);

        if (favorites.Length == 0)
        {
            var (passed, passedStatus) = await ReadNativeAsync();
            if (passed == null || passedStatus != 200 || System.Text.Json.Nodes.JsonNode.Parse(passed.RootElement.GetRawText()) is not System.Text.Json.Nodes.JsonObject untouched ||
                !await AddFavoriteHeartTimesAsync(untouched, userId))
                return HandleProxyResponse(passed, passedStatus);
            return FavoriteItemsResult(passed, untouched, passedStatus);
        }

        // Title, artist and album sorts are ordered by Allstarr over the whole list, so pages never skip or repeat.
        if (JellyfinFavoriteProtocolAdapter.MergedSortFor(sortBy) is { } mergedSort)
        {
            query["StartIndex"] = "0";
            query["Limit"] = MergedFavoriteSortLimit.ToString(CultureInfo.InvariantCulture);
            var (all, allStatus) = await ReadNativeAsync();
            if (all == null || allStatus != 200) return HandleProxyResponse(all, allStatus);
            var sorted = JellyfinFavoriteProtocolAdapter.MergeSorted(all, favoriteRows
                    .Select(item => (item.Row, FavoriteSortFieldsFor(item.Item, item.Row))).ToArray(),
                start, size, mergedSort, JellyfinFavoriteProtocolAdapter.IsDescending(sortOrder));
            if (sorted != null)
            {
                await AddFavoriteHeartTimesAsync(sorted, userId);
                return FavoriteItemsResult(all, sorted, allStatus);
            }
            _logger.LogInformation("Library favourites were too many or unreadable to order together; using the media server's order for this page");
        }

        query["StartIndex"] = "0";
        query["Limit"] = Math.Min(int.MaxValue, (long)start + size).ToString(CultureInfo.InvariantCulture);
        var (native, status) = await ReadNativeAsync();
        if (native == null || status != 200) return HandleProxyResponse(native, status);
        var root = JellyfinFavoriteProtocolAdapter.Merge(native, favorites, start, size, sortBy, sortOrder);
        if (root == null) return HandleProxyResponse(native, status);
        await AddFavoriteHeartTimesAsync(root, userId);
        return FavoriteItemsResult(native, root, status);
    }

    // Library favourites are read whole for merged sorts. Above this many, the page falls back to the
    // media server's order with saved favourites after it, as it did before merged sorting.
    internal const int MergedFavoriteSortLimit = 5000;

    private static FavoriteSortFields FavoriteSortFieldsFor(FavoriteViewItem item, Dictionary<string, object?> row) =>
        new(row.GetValueOrDefault("Id")?.ToString() ?? item.ItemId, item.Display.Title,
            item.Display.AlbumArtists.FirstOrDefault(), item.Display.Artists.FirstOrDefault(),
            item.Display.Album ?? (item.Resource.ResourceKind == ProviderResourceKind.Album ? item.Display.Title : null));

    private async Task<bool> AddFavoriteHeartTimesAsync(System.Text.Json.Nodes.JsonObject root, string? userId)
    {
        if (_favoriteViews == null || userId != null && userId != HttpContext.RequireProtocolExecutionContext().VerifiedBackendPrincipalId)
            return false;
        var ids = JellyfinFavoriteProtocolAdapter.RowsWithoutFavoritedAt(root);
        if (ids.Count == 0) return false;
        try { return JellyfinFavoriteProtocolAdapter.AddFavoritedAt(root, await _favoriteViews.ReadHeartTimesForRequestAsync(HttpContext, ids)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning("Favourite times are unavailable ({ExceptionType})", exception.GetType().Name);
            return false;
        }
    }

    private ContentResult FavoriteItemsResult(System.Text.Json.JsonDocument native, System.Text.Json.Nodes.JsonObject root, int status)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.Remove("ETag");
        Response.Headers.Remove("Last-Modified");
        // Only the rows on this page need their original text kept, not every library favourite read for sorting.
        IEnumerable<string> originals = root["Items"] is System.Text.Json.Nodes.JsonArray page && native.RootElement.TryGetProperty("Items", out var items) &&
            items.ValueKind == System.Text.Json.JsonValueKind.Array
            ? PageOriginals(items, page) : [native.RootElement.GetRawText()];
        return new ContentResult
        {
            Content = NativeItemText.PreserveJson(originals, root.ToJsonString(), "Id"),
            ContentType = "application/json",
            StatusCode = status
        };
    }

    private static IEnumerable<string> PageOriginals(System.Text.Json.JsonElement items, System.Text.Json.Nodes.JsonArray page)
    {
        var wanted = page.OfType<System.Text.Json.Nodes.JsonObject>().Select(item => item["Id"]?.ToString())
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        return items.EnumerateArray().Where(item => item.ValueKind == System.Text.Json.JsonValueKind.Object &&
                item.TryGetProperty("Id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String && wanted.Contains(id.GetString()!))
            .Select(item => item.GetRawText()).ToArray();
    }

    // Hearted service items belong to no library, so any music library the listener can read includes them, as browsing
    // without a library does.
    private async Task<bool> IsListenerMusicLibraryAsync(string parent)
    {
        if (parent == _settings.LibraryId) return true;
        if (_libraryAccess == null || HttpContext.GetProtocolExecutionContext() is not { } execution) return false;
        var access = await _libraryAccess.ResolveAsync(execution, HttpContext.RequestAborted);
        return access.Succeeded && access.LibraryIds.Any(id => id == parent ||
            Guid.TryParse(id, out var library) && Guid.TryParse(parent, out var requested) && library == requested);
    }
}
