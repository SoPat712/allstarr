namespace allstarr.Services.Jellyfin;

/// <summary>
/// The routes Allstarr asks Jellyfin for when a request is about one listener. Jellyfin 12 documents only the shapes
/// that carry the user in the <c>userId</c> query parameter (<c>Items?userId=</c>, <c>Items/{id}?userId=</c>,
/// <c>UserViews?userId=</c> and so on); the older <c>Users/{userId}/...</c> routes are gone from its API. Jellyfin 10.11,
/// the oldest version still supported, answers both, so every request Allstarr sends upstream, its own reads and the
/// requests it relays for an app alike, uses the current shape.
/// </summary>
public static class JellyfinItemRoutes
{
    /// <summary>The item listing as the given backend user sees it.</summary>
    public static string Items(string userId) => "Items?userId=" + Uri.EscapeDataString(userId);

    /// <summary>The item listing as the given backend user sees it, keeping an app's own query.</summary>
    public static string Items(string userId, string? clientQuery) => WithUser("Items", userId, clientQuery);

    /// <summary>One item as the given backend user sees it, with that user's data.</summary>
    public static string Item(string userId, string itemId) =>
        $"Items/{Uri.EscapeDataString(itemId)}?userId={Uri.EscapeDataString(userId)}";

    /// <summary>One item as the given backend user sees it, keeping an app's own query.</summary>
    public static string Item(string userId, string itemId, string? clientQuery) =>
        WithUser("Items/" + Uri.EscapeDataString(itemId), userId, clientQuery);

    /// <summary>
    /// Rewrites a request in the user-scoped shape older apps still send (for example
    /// <c>Users/{userId}/Items/{id}?Fields=...</c>) into the shape Jellyfin 12 answers
    /// (<c>Items/{id}?Fields=...&amp;userId={userId}</c>). Any other endpoint is returned unchanged.
    /// </summary>
    public static string Current(string endpoint)
    {
        if (!endpoint.StartsWith("Users/", StringComparison.OrdinalIgnoreCase)) return endpoint;
        var queryStart = endpoint.IndexOf('?');
        var path = queryStart < 0 ? endpoint : endpoint[..queryStart];
        var query = queryStart < 0 ? null : endpoint[(queryStart + 1)..];
        var segments = path.Split('/');
        if (segments.Length < 3 || segments[1].Length == 0) return endpoint;
        var current = CurrentPath(segments[2..]);
        return current == null ? endpoint : WithUser(current, Uri.UnescapeDataString(segments[1]), query);
    }

    private static string? CurrentPath(string[] rest) => rest switch
    {
        [var items] when Is(items, "Items") => "Items",
        [var items, var resume] when Is(items, "Items") && Is(resume, "Resume") => "UserItems/Resume",
        // Latest, Root and an item id keep their segment under Items.
        [var items, var item] when Is(items, "Items") && item.Length > 0 => "Items/" + item,
        [var items, var item, var data] when Is(items, "Items") && item.Length > 0 && (Is(data, "UserData") || Is(data, "Rating")) =>
            $"UserItems/{item}/{data}",
        [var items, var item, var extra] when Is(items, "Items") && item.Length > 0 &&
            (Is(extra, "Intros") || Is(extra, "LocalTrailers") || Is(extra, "SpecialFeatures")) => $"Items/{item}/{extra}",
        [var views] when Is(views, "Views") => "UserViews",
        [var grouping] when Is(grouping, "GroupingOptions") => "UserViews/GroupingOptions",
        [var suggestions] when Is(suggestions, "Suggestions") => "Items/Suggestions",
        [var search, var hints] when Is(search, "Search") && Is(hints, "Hints") => "Search/Hints",
        [var favorites, var item] when Is(favorites, "FavoriteItems") && item.Length > 0 => "UserFavoriteItems/" + item,
        [var played, var item] when Is(played, "PlayedItems") && item.Length > 0 => "UserPlayedItems/" + item,
        // A user has only the one picture.
        [var images, var primary, ..] when Is(images, "Images") && Is(primary, "Primary") && rest.Length <= 3 => "UserImage",
        _ => null
    };

    // The user named by the route wins over any userId the query also carries, as it did on the older routes.
    private static string WithUser(string path, string userId, string? query)
    {
        var kept = (query ?? string.Empty).TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(parameter => !Uri.UnescapeDataString(parameter.Split('=', 2)[0]).Equals("userId", StringComparison.OrdinalIgnoreCase))
            .Append("userId=" + Uri.EscapeDataString(userId));
        return path + "?" + string.Join('&', kept);
    }

    private static bool Is(string segment, string name) => segment.Equals(name, StringComparison.OrdinalIgnoreCase);
}
