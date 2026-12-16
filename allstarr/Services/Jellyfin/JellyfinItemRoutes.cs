namespace allstarr.Services.Jellyfin;

/// <summary>
/// Paths for the library reads Allstarr makes on a listener's behalf. Jellyfin 10.9 and later answer
/// <c>Items?userId=</c> and <c>Items/{id}?userId=</c>; Jellyfin 12 no longer answers the older
/// <c>Users/{userId}/Items</c> routes. Relays that rebuild a client's own request keep the client's shape instead.
/// </summary>
public static class JellyfinItemRoutes
{
    /// <summary>The item listing as the given backend user sees it.</summary>
    public static string Items(string userId) => "Items?userId=" + Uri.EscapeDataString(userId);

    /// <summary>One item as the given backend user sees it, with that user's data.</summary>
    public static string Item(string userId, string itemId) =>
        $"Items/{Uri.EscapeDataString(itemId)}?userId={Uri.EscapeDataString(userId)}";
}
