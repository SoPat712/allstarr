using allstarr.Core.Caching;
using allstarr.Core.Identity;
using System.Text.Json;
using allstarr.Core.Playlists;
using allstarr.Core.ClientApi;
using allstarr.Services.Jellyfin;

namespace allstarr.Middleware;

public sealed class JellyfinMusicEndpointPolicyMiddleware(
    RequestDelegate next,
    ILogger<JellyfinMusicEndpointPolicyMiddleware> logger)
{
    private static readonly TimeSpan ItemTypeCacheDuration = TimeSpan.FromMinutes(5);

    public async Task InvokeAsync(
        HttpContext context,
        JellyfinProxyService proxyService,
        IApplicationCache cache,
        ClientApiAvailability availability)
    {
        // The administration application is separately protected by its port, network,
        // and session middleware. This policy governs only the public Jellyfin proxy.
        if (context.Connection.LocalPort == 5275 || IsInfrastructureRoute(context.Request.Path) ||
            IsClientHeaderPreflight(context.Request) && await availability.IsEnabledAsync(context))
        {
            await next(context);
            return;
        }

        var referencedItemId = JellyfinMusicEndpointPolicy.ReferencedItemId(context.Request.Path.Value);
        if (PlaylistVirtualizationService.IsUnresolvedItemId(referencedItemId))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(context.Response.Body, new
            {
                error = "This playlist item has no playable source."
            }, cancellationToken: context.RequestAborted);
            return;
        }

        var imagePath = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
            !allstarr.Filters.JellyfinAuthFilter.HasClientCredentials(context.Request) &&
            (PlaylistVirtualizationService.TryParseProtocolId(referencedItemId, out _) ||
             JellyfinMusicEndpointPolicy.IsSynthesizedMusicItemId(referencedItemId ?? "")) &&
            imagePath.Length >= 4 && imagePath[0].Equals("Items", StringComparison.OrdinalIgnoreCase) &&
            imagePath[2].Equals("Images", StringComparison.OrdinalIgnoreCase) &&
            (!imagePath[3].Equals("Primary", StringComparison.OrdinalIgnoreCase) || imagePath.Length >= 5 && imagePath[4] != "0"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.Headers.CacheControl = "no-store";
            return;
        }

        var decision = JellyfinMusicEndpointPolicy.Evaluate(context.Request);
        context.Items[typeof(JellyfinEndpointDecision)] = decision;
        if (decision.Access is JellyfinEndpointAccess.RequiresMusicItem or
            JellyfinEndpointAccess.RequiresPlaylistItem)
        {
            var itemId = referencedItemId;
            var allowed = itemId != null && (decision.Access switch
            {
                JellyfinEndpointAccess.RequiresMusicItem =>
                    JellyfinMusicEndpointPolicy.IsSynthesizedMusicItemId(itemId)
                        ? JellyfinMusicEndpointPolicy.SupportsSynthesizedItemRoute(context.Request, itemId)
                        : (await GetItemTypeAsync(itemId, proxyService, cache,
                            listenerHeaders: ListenerHeaders(context.Request))) is var known &&
                          (known.IsMusic || known.IsMusicLibrary && IsRead(context.Request)),
                JellyfinEndpointAccess.RequiresPlaylistItem =>
                    !JellyfinMusicEndpointPolicy.IsSynthesizedMusicItemId(itemId) &&
                    (await GetItemTypeAsync(
                        itemId,
                        proxyService,
                        cache,
                        ClientAuthHeaders(context.Request),
                        requireType: true))
                        .ItemType?.Equals("Playlist", StringComparison.OrdinalIgnoreCase) == true,
                _ => false
            });
            if (!allowed)
            {
                await DenyAsync(
                    context,
                    decision.Access == JellyfinEndpointAccess.RequiresPlaylistItem
                        ? "The referenced Jellyfin item is not a playlist."
                        : "The referenced Jellyfin item is not music-related.");
                return;
            }
        }

        if (decision.Allowed)
        {
            await next(context);
            return;
        }

        await DenyAsync(context, decision.Reason);
    }

    private async Task<ItemTypeCacheEntry> GetItemTypeAsync(
        string itemId,
        JellyfinProxyService proxyService,
        IApplicationCache cache,
        IHeaderDictionary? clientHeaders = null,
        bool requireType = false,
        IHeaderDictionary? listenerHeaders = null)
    {
        var cacheKey = CacheKeyBuilder.BuildJellyfinItemTypeKey(itemId);
        var cached = await cache.GetAsync<ItemTypeCacheEntry>(cacheKey);
        if (cached != null && (!requireType || cached.ItemType != null)) return cached;

        // Preserve client scope when present; public artwork has no client token and
        // uses Allstarr's internal credential. JellyfinAuthFilter still verifies the
        // client after this policy gate.
        var (itemType, collectionType) = await ReadItemTypeAsync(itemId, proxyService, clientHeaders);
        // A new installation has no media-server key of its own unless library scans were turned on, so that lookup
        // found nothing and every library song was refused. The listener's own sign-in can still say what the item is.
        if (itemType == null && clientHeaders == null && listenerHeaders != null)
            (itemType, collectionType) = await ReadItemTypeAsync(itemId, proxyService, listenerHeaders);
        var result = new ItemTypeCacheEntry(JellyfinMusicEndpointPolicy.IsMusicItemType(itemType), itemType,
            // The playlists folder is read like a music library's folder: apps open its tile and artwork.
            JellyfinMusicEndpointPolicy.IsMusicLibraryFolder(itemType, collectionType) ||
            JellyfinMusicEndpointPolicy.IsPlaylistsFolder(itemType, collectionType));
        if (itemType != null)
        {
            await cache.SetAsync(cacheKey, result, ItemTypeCacheDuration);
        }
        return result;
    }

    private static async Task<(string? Type, string? CollectionType)> ReadItemTypeAsync(
        string itemId,
        JellyfinProxyService proxyService,
        IHeaderDictionary? headers)
    {
        var (item, statusCode) = await proxyService.GetItemAsync(Uri.EscapeDataString(itemId), headers);
        using (item)
        {
            if (statusCode != StatusCodes.Status200OK || item == null || !item.RootElement.TryGetProperty("Type", out var type))
                return (null, null);
            return (type.GetString(), item.RootElement.TryGetProperty("CollectionType", out var collection) &&
                collection.ValueKind == JsonValueKind.String ? collection.GetString() : null);
        }
    }

    private static bool IsRead(HttpRequest request) => HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

    // The listener's sign-in from its headers or, as many players send it, from the stream address.
    private static IHeaderDictionary? ListenerHeaders(HttpRequest request)
    {
        if (AuthHeaderHelper.HasAuthentication(request.Headers)) return request.Headers;
        var token = allstarr.Filters.JellyfinAuthFilter.QueryCredential(request);
        return token == null ? null : new HeaderDictionary { ["X-Emby-Token"] = token };
    }

    private async Task DenyAsync(HttpContext context, string reason)
    {
        // Opening the media server's own web app through Allstarr asks for dozens of scripts, styles, fonts and icons,
        // each refused here by design; they are debug detail. A refused API route stays a warning.
        logger.Log(
            IsStaticWebAsset(context.Request.Path) ? LogLevel.Debug : LogLevel.Warning,
            "Blocked non-music Jellyfin route {Method} {Path}; reason={Reason}",
            context.Request.Method,
            context.Request.Path.Value,
            reason);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(context.Response.Body, new
        {
            error = "This Allstarr endpoint only exposes music-related Jellyfin operations.",
            route = context.Request.Path.Value
        }, cancellationToken: context.RequestAborted);
    }

    private static readonly HashSet<string> StaticWebAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".css", ".map", ".woff", ".woff2", ".ttf", ".eot", ".otf", ".png", ".jpg", ".jpeg", ".gif",
        ".svg", ".ico", ".webp", ".webmanifest", ".html", ".htm", ".wasm"
    };

    internal static bool IsStaticWebAsset(PathString path)
    {
        var value = path.Value ?? "";
        if (path.StartsWithSegments("/web", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("favicon", StringComparison.OrdinalIgnoreCase)) return true;
        var name = value[(value.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 && StaticWebAssetExtensions.Contains(name[dot..]);
    }

    private static bool IsInfrastructureRoute(PathString path) =>
        path.StartsWithSegments("/health");

    private static bool IsClientHeaderPreflight(HttpRequest request) =>
        HttpMethods.IsOptions(request.Method) && request.Headers.Origin.Count > 0 &&
        request.Headers.AccessControlRequestMethod.Count > 0 &&
        request.Headers.AccessControlRequestHeaders.ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(header => header.StartsWith("X-Allstarr-", StringComparison.OrdinalIgnoreCase));

    private static IHeaderDictionary? ClientAuthHeaders(HttpRequest request) =>
        AuthHeaderHelper.HasAuthentication(request.Headers)
            ? request.Headers
            : null;

    // A music library's own folder is read like music (its item and picture, which the views list advertises) but is
    // never changed through this proxy.
    private sealed record ItemTypeCacheEntry(bool IsMusic, string? ItemType = null, bool IsMusicLibrary = false);
}
