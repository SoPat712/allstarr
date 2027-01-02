using System.Globalization;
using System.Text.Json.Nodes;

namespace allstarr.Services.Jellyfin;

public enum JellyfinEndpointAccess
{
    Music,
    ClientControl,
    RequiresMusicItem,
    RequiresPlaylistItem,
    Denied
}

public sealed record JellyfinEndpointDecision(
    JellyfinEndpointAccess Access,
    string Reason)
{
    public bool Allowed => Access != JellyfinEndpointAccess.Denied;

    /// <summary>What a refusal answers: 403 for what Allstarr keeps closed, 404 for an address it doesn't have.</summary>
    public int RefusalStatus { get; init; } = StatusCodes.Status403Forbidden;
}

// The public proxy is music-only and denies every route not explicitly classified.
public static class JellyfinMusicEndpointPolicy
{
    public const string DefaultMusicItemTypes = "Audio,MusicAlbum,MusicArtist,Playlist,MusicGenre";

    private static readonly HashSet<string> MusicItemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Audio",
        "MusicAlbum",
        "MusicArtist",
        "Playlist",
        "MusicGenre"
    };

    private static readonly HashSet<string> MixRoutes = new(StringComparer.OrdinalIgnoreCase) { "Items", "Albums", "Songs", "Artists" };

    private static readonly string[] AlwaysDeniedPrefixes =
    {
        "api/admin",
        "videos",
        "movies",
        "shows",
        "episodes",
        "trailers",
        "persons",
        "livetv",
        "channels",
        "collections",
        "syncplay",
        "plugins",
        "scheduledtasks",
        "startup",
        "branding",
        "notifications",
        "system/restart",
        "system/shutdown",
        "system/configuration",
        "system/logs",
        "system/activitylog",
        "library/refresh",
        "library/virtualfolders",
        "users/new"
    };

    // Where the addresses of Jellyfin's own API start, apart from the closed areas above.
    private static readonly HashSet<string> JellyfinAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "albums", "artists", "audio", "auth", "backup", "clientlog", "devices", "displaypreferences", "environment",
        "fallbackfont", "genres", "getutctime", "items", "libraries", "library", "livestreams", "localization",
        "mediasegments", "musicgenres", "packages", "playback", "playingitems", "playlists", "providers", "quickconnect",
        "repositories", "search", "sessions", "songs", "studios", "system", "tmdb", "userfavoriteitems", "userimage",
        "useritems", "userplayeditems", "users", "userviews", "years"
    };

    public static JellyfinEndpointDecision Evaluate(HttpRequest request)
    {
        var path = Normalize(request.Path.Value);
        var method = request.Method;

        if (MatchesPrefix(path, "allstarr"))
            return Control("The client API owns this namespace.");

        if (path.Equals("web/configurationpage", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("web/configurationpages", StringComparison.OrdinalIgnoreCase))
        {
            return Deny("Dashboard configuration APIs are outside the client bootstrap surface.");
        }

        if (string.IsNullOrEmpty(path) || path.Equals("web", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("web/", StringComparison.OrdinalIgnoreCase))
        {
            return Control("Jellyfin web bootstrap");
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && IsPublicBranding(path))
            return Control("The web app reads the sign-in page's note and styles before anyone signs in.");

        if (HttpMethods.IsDelete(method) && path.Equals("videos/activeencodings", StringComparison.OrdinalIgnoreCase))
            return Control("An app tells Jellyfin that it is done with a transcode.");

        if (HttpMethods.IsGet(method) && path.Equals("system/configuration/encoding", StringComparison.OrdinalIgnoreCase))
            return Control("Kodi reads it before it starts a song, and Jellyfin shows it to every listener.");

        if (AlwaysDeniedPrefixes.Any(prefix => MatchesPrefix(path, prefix)))
        {
            return Deny("The route is outside Allstarr's music-only Jellyfin surface.");
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 &&
            segments[0].Equals("playlists", StringComparison.OrdinalIgnoreCase) &&
            IsSynthesizedPlaylistId(segments[1]) &&
            !SupportsSynthesizedPlaylistRoute(request, segments[1]))
        {
            return Deny("The synthesized playlist route is not implemented by Allstarr.");
        }

        if (segments.Length >= 2 &&
            !segments[0].Equals("playlists", StringComparison.OrdinalIgnoreCase) &&
            IsSynthesizedMusicItemId(segments[1]) &&
            !SupportsSynthesizedItemRoute(request, segments[1]))
        {
            return Deny("The synthesized resource route is not implemented by Allstarr.");
        }

        if (IsClientControlRoute(method, path))
        {
            return Control("Required for authentication or audio-client operation.");
        }

        if (IsDirectMusicRoute(method, path))
        {
            return CatalogItemId(segments) == null
                ? Music("The route is explicitly music-scoped.")
                : RequiresItem("The media server answers this route for any item, whatever the address calls it.");
        }

        if (HttpMethods.IsDelete(method) && segments.Length == 2 &&
            segments[0].Equals("items", StringComparison.OrdinalIgnoreCase) && IsSynthesizedPlaylistId(segments[1]))
            return Music("Playlist deletion is authorized through the scoped target resolver.");

        if (IsPlaylistItemRoute(method, path))
        {
            return RequiresPlaylist("A library item and its picture can only be changed or deleted when it is a playlist.");
        }

        if (IsMusicItemRoute(method, path))
        {
            return RequiresItem("The route is permitted only when the referenced item is music-related.");
        }

        if (IsMusicQueryRoute(method, path, request.Query))
        {
            return Music("The generic route is explicitly constrained to music item types.");
        }

        // Apps look for a server plugin by asking for its address and take a 404 to mean it isn't there. Kodi gives up on
        // its whole sync after any other refusal.
        return Deny("The route is not part of the supported music-only Jellyfin surface.") with
        { RefusalStatus = JellyfinAreas.Contains(segments[0]) ? StatusCodes.Status403Forbidden : StatusCodes.Status404NotFound };
    }

    /// <summary>
    /// The audio address of a song asked for as a video, which is how mpv-shim and JellyCon play everything. Jellyfin sends
    /// the same file from both. The item itself is checked afterwards, so a film stays refused.
    /// </summary>
    public static string? SongAddress(string? path)
    {
        var segments = Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3 && segments[0].Equals("videos", StringComparison.OrdinalIgnoreCase) &&
               segments[2].ToLowerInvariant() is var part &&
               (part is "stream" or "master.m3u8" or "main.m3u8" or "hls" or "hls1" || part.StartsWith("stream.", StringComparison.Ordinal))
            ? "/Audio/" + string.Join('/', segments[1..]) : null;
    }

    /// <summary>The operator's sign-in note, styles and splash picture, which Jellyfin shows to everyone.</summary>
    public static bool IsPublicBranding(string? path) => Normalize(path).ToLowerInvariant() is
        "branding/configuration" or "branding/css" or "branding/css.css" or "branding/splashscreen";

    /// <summary>
    /// What is left of a listing's <c>IncludeItemTypes</c> on a server that holds only music: null when the request
    /// names no other kind, else the music kinds it names, which may be none.
    /// </summary>
    public static IReadOnlyList<string>? MusicKindsOfMixedListing(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return null;
        var path = Normalize(request.Path.Value);
        if (ListsOnlyOtherKinds(path)) return [];
        if (!ListsByKind(path)) return null;
        if (!request.Query.TryGetValue("IncludeItemTypes", out var raw) || string.IsNullOrWhiteSpace(raw.ToString()))
        {
            // Jellyfin Web's search asks for videos and photos by media type alone.
            var media = request.Query["MediaTypes"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return media.Length > 0 && media.All(OtherMediaTypes.Contains) ? [] : null;
        }
        var kinds = raw.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var music = kinds.Where(MusicItemTypes.Contains).ToArray();
        // Jellyfin reads a repeated parameter's values one by one and adds up the kinds in each, which makes another kind.
        return music.Length == kinds.Length && raw.Count == 1 ? null : music;
    }

    private static readonly HashSet<string> ItemExtras = new(StringComparer.OrdinalIgnoreCase)
    {
        "ancestors", "collections", "externalidinfos", "intros", "localtrailers", "specialfeatures", "thememedia", "themesongs", "themevideos"
    };

    // The ones an older app reads under Users/{user}/Items/{item}.
    private static readonly HashSet<string> OlderItemExtras = new(StringComparer.OrdinalIgnoreCase)
    {
        "intros", "localtrailers", "specialfeatures"
    };

    /// <summary>
    /// The item whose extras an app reads for its page (the folders above it, theme music, collections it is in), when
    /// the item isn't in the library. Such an item has none, and Jellyfin says so with an empty list, never a refusal.
    /// </summary>
    public static string? ItemWithoutExtras(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return null;
        var segments = Normalize(request.Path.Value).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (IsMediaSegments(segments) || IsLyricsSearch(segments))
            return IsSynthesizedMusicItemId(segments[1]) ? segments[1] : null;
        var item = segments.Length == 3 && segments[0].Equals("items", StringComparison.OrdinalIgnoreCase) ? segments[1]
            : segments.Length == 5 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
              segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) ? segments[3] : null;
        return item != null && ItemExtras.Contains(segments[^1]) && IsSynthesizedMusicItemId(item) ? item : null;
    }

    // Where a song's intro or outro can be skipped. Newer apps ask before every play.
    private static bool IsMediaSegments(string[] segments) =>
        segments.Length == 2 && segments[0].Equals("mediasegments", StringComparison.OrdinalIgnoreCase);

    private static bool IsLyricsSearch(string[] segments) =>
        segments.Length == 4 && segments[0].Equals("audio", StringComparison.OrdinalIgnoreCase) &&
        segments[2].Equals("remotesearch", StringComparison.OrdinalIgnoreCase) &&
        segments[3].Equals("lyrics", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> OtherMediaTypes = new(StringComparer.OrdinalIgnoreCase) { "Video", "Photo", "Book" };

    // Jellyfin Web reads these on its home and search pages whatever the server holds, and asks again when refused.
    private static bool ListsOnlyOtherKinds(string path) => path.ToLowerInvariant() is
        "persons" or "livetv/programs" or "livetv/programs/recommended" or "shows/nextup" or "syncplay/list";

    private static bool ListsByKind(string path) =>
        IsUserItems(path) || IsUserSearchHints(path) || IsUserItemList(path, "latest") || IsUserItemList(path, "resume") ||
        path.ToLowerInvariant() is "items" or "items/latest" or "items/filters" or "items/filters2" or "useritems/resume" or
            "search/hints" or "genres" or "studios" or "years";

    private static bool IsUserItemList(string path, string name)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 4 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
               segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) &&
               segments[3].Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMusicItemType(string? itemType) =>
        !string.IsNullOrWhiteSpace(itemType) && MusicItemTypes.Contains(itemType);

    /// <summary>Whether an item may be in an answer: music and the folders that hold it, never a film somebody asked for by id.</summary>
    public static bool IsMusicItem(JsonObject item)
    {
        var (type, collection) = (item["Type"]?.ToString(), item["CollectionType"]?.ToString());
        return type == null || IsMusicItemType(type) || IsMusicLibraryFolder(type, collection) || IsPlaylistsFolder(type, collection);
    }

    /// <summary>A music library's own folder, as the media server's views list it.</summary>
    public static bool IsMusicLibraryFolder(string? itemType, string? collectionType) =>
        string.Equals(itemType, "CollectionFolder", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(collectionType, "music", StringComparison.OrdinalIgnoreCase);

    /// <summary>The media server's playlists folder, which its views list beside the music libraries.</summary>
    public static bool IsPlaylistsFolder(string? itemType, string? collectionType) =>
        string.Equals(itemType, "ManualPlaylistsFolder", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(itemType, "PlaylistsFolder", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(collectionType, "playlists", StringComparison.OrdinalIgnoreCase);

    public static bool IsSynthesizedMusicItemId(string itemId) =>
        itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase) ||
        itemId.StartsWith("vplaylist-", StringComparison.OrdinalIgnoreCase) ||
        itemId.StartsWith("allstarr-vpl-", StringComparison.OrdinalIgnoreCase);

    public static bool IsSynthesizedPlaylistId(string itemId) =>
        itemId.StartsWith("vplaylist-", StringComparison.OrdinalIgnoreCase) ||
        itemId.StartsWith("allstarr-vpl-", StringComparison.OrdinalIgnoreCase) ||
        (itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase) &&
         itemId.Contains("-playlist-", StringComparison.OrdinalIgnoreCase));

    public static bool SupportsSynthesizedPlaylistRoute(HttpRequest request, string playlistId)
    {
        var segments = Normalize(request.Path.Value)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 ||
            !segments[0].Equals("playlists", StringComparison.OrdinalIgnoreCase) ||
            !segments[1].Equals(playlistId, StringComparison.OrdinalIgnoreCase))
            return false;

        if (HttpMethods.IsGet(request.Method))
        {
            return segments.Length == 2 ||
                   segments.Length == 3 &&
                   (segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) ||
                    segments[2].Equals("users", StringComparison.OrdinalIgnoreCase) ||
                    segments[2].Equals("instantmix", StringComparison.OrdinalIgnoreCase)) ||
                   segments.Length == 4 &&
                   segments[2].Equals("users", StringComparison.OrdinalIgnoreCase);
        }

        if (HttpMethods.IsPost(request.Method))
        {
            return segments.Length == 2 ||
                   segments.Length == 3 &&
                   segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) ||
                   segments.Length == 4 &&
                   segments[2].Equals("users", StringComparison.OrdinalIgnoreCase) ||
                   segments.Length == 6 &&
                   segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) &&
                   segments[4].Equals("move", StringComparison.OrdinalIgnoreCase);
        }

        return HttpMethods.IsDelete(request.Method) &&
               (segments.Length == 3 &&
                segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) ||
                segments.Length == 4 &&
                segments[2].Equals("users", StringComparison.OrdinalIgnoreCase));
    }

    public static bool SupportsSynthesizedItemRoute(HttpRequest request, string itemId)
    {
        var path = Normalize(request.Path.Value);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
            return false;
        var directItem = segments[1].Equals(itemId, StringComparison.OrdinalIgnoreCase);
        var userScopedItem = segments.Length is 4 or 5 &&
                             segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
                             segments[3].Equals(itemId, StringComparison.OrdinalIgnoreCase);
        if (!directItem && !userScopedItem)
            return false;

        var method = request.Method;
        var isGet = HttpMethods.IsGet(method);
        var isRead = isGet || HttpMethods.IsHead(method);
        var isSong = IsSynthesizedSongId(itemId);

        // Jellyfin looks at the item, not at the address: an album's mix is the same under Items, Albums, Songs and Artists.
        if (isGet && segments.Length == 3 && MixRoutes.Contains(segments[0]) &&
            (segments[2].Equals("similar", StringComparison.OrdinalIgnoreCase) ||
             segments[2].Equals("instantmix", StringComparison.OrdinalIgnoreCase)))
            return isSong || IsSynthesizedArtistId(itemId) || IsSynthesizedAlbumId(itemId);

        if (segments[0].Equals("items", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length == 2) return isRead || HttpMethods.IsDelete(method) && IsSynthesizedPlaylistId(itemId);
            if (segments[2].Equals("images", StringComparison.OrdinalIgnoreCase))
                return isRead && SupportsSynthesizedImageRoute(segments);
            if (segments[2].Equals("download", StringComparison.OrdinalIgnoreCase) ||
                segments[2].Equals("file", StringComparison.OrdinalIgnoreCase))
                return isSong && isRead && segments.Length == 3;
            if (segments[2].Equals("playbackinfo", StringComparison.OrdinalIgnoreCase))
                return isSong && (isGet || HttpMethods.IsPost(method)) && segments.Length == 3;
            return isSong && isGet && segments.Length == 3 && segments[2].Equals("lyrics", StringComparison.OrdinalIgnoreCase);
        }

        if (segments[0].Equals("audio", StringComparison.OrdinalIgnoreCase) && segments.Length == 5 &&
            segments[2].Equals("hls", StringComparison.OrdinalIgnoreCase))
        {
            return isSong && isRead && segments[3].Length == 32 && segments[3].All(Uri.IsHexDigit) &&
                   segments[4] is "init.mp4" or "0.mp4";
        }

        if (segments[0].Equals("audio", StringComparison.OrdinalIgnoreCase) && segments.Length == 3)
        {
            return isSong && (segments[2].StartsWith("stream", StringComparison.OrdinalIgnoreCase)
                ? isRead
                : segments[2].Equals("universal", StringComparison.OrdinalIgnoreCase) ||
                  segments[2].Equals("main.m3u8", StringComparison.OrdinalIgnoreCase) ||
                  segments[2].Equals("master.m3u8", StringComparison.OrdinalIgnoreCase)
                    ? isRead
                    : segments[2].Equals("lyrics", StringComparison.OrdinalIgnoreCase) && isGet);
        }

        if (segments[0].Equals("artists", StringComparison.OrdinalIgnoreCase))
            return IsSynthesizedArtistId(itemId) && isGet && segments.Length == 2;

        if (segments.Length == 4 &&
            segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            segments[2].Equals("items", StringComparison.OrdinalIgnoreCase))
            return isRead;

        if (OlderPlaybackReport(segments) != null) return isSong;

        if (segments[^1].Equals("userdata", StringComparison.OrdinalIgnoreCase))
            return IsUserItemAction(segments) &&
                   (isGet || HttpMethods.IsPost(method) && itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase));

        return itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase) &&
               (HttpMethods.IsPost(method) || HttpMethods.IsDelete(method)) &&
               ((segments.Length == 4 &&
                 segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
                 (segments[2].Equals("favoriteitems", StringComparison.OrdinalIgnoreCase) ||
                  segments[2].Equals("playeditems", StringComparison.OrdinalIgnoreCase))) ||
                (segments.Length == 2 &&
                 (segments[0].Equals("userfavoriteitems", StringComparison.OrdinalIgnoreCase) ||
                  segments[0].Equals("userplayeditems", StringComparison.OrdinalIgnoreCase))) ||
                (segments[^1].Equals("rating", StringComparison.OrdinalIgnoreCase) && IsUserItemAction(segments)));
    }

    // UserItems/{item}/{action}, and how it was written before Jellyfin 10.9: Users/{user}/Items/{item}/{action}.
    private static bool IsUserItemAction(string[] segments) =>
        segments.Length == 3 && segments[0].Equals("useritems", StringComparison.OrdinalIgnoreCase) ||
        segments.Length == 5 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
        segments[2].Equals("items", StringComparison.OrdinalIgnoreCase);

    private static bool IsSynthesizedSongId(string itemId)
    {
        if (!itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)) return false;
        if (itemId.Contains("-song-", StringComparison.OrdinalIgnoreCase)) return true;
        return !itemId.Contains("-album-", StringComparison.OrdinalIgnoreCase) &&
               !itemId.Contains("-artist-", StringComparison.OrdinalIgnoreCase) &&
               !itemId.Contains("-playlist-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSynthesizedArtistId(string itemId) =>
        itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase) &&
        itemId.Contains("-artist-", StringComparison.OrdinalIgnoreCase);

    private static bool IsSynthesizedAlbumId(string itemId) =>
        itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase) &&
        itemId.Contains("-album-", StringComparison.OrdinalIgnoreCase);

    private static bool SupportsSynthesizedImageRoute(string[] segments)
    {
        if (segments.Length < 4 ||
            !segments[3].Equals("primary", StringComparison.OrdinalIgnoreCase))
            return false;
        if (segments.Length == 4) return true;
        if (segments.Length == 5) return segments[4] == "0";
        if (segments.Length != 11 ||
            segments[4] != "0" ||
            !new[] { "jpg", "jpeg", "png", "webp" }.Contains(
                segments[6], StringComparer.OrdinalIgnoreCase) ||
            !int.TryParse(segments[7], NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(segments[8], NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            width is < 0 or > 4096 ||
            height is < 0 or > 4096 ||
            !double.TryParse(segments[9], NumberStyles.Float, CultureInfo.InvariantCulture, out var played) ||
            played != 0)
            return false;

        return int.TryParse(
                   segments[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unplayed) &&
               unplayed == 0;
    }

    public static bool ContainsOnlyMusicItemTypes(string? rawTypes)
    {
        if (string.IsNullOrWhiteSpace(rawTypes)) return false;

        var types = rawTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return types.Length > 0 && types.All(MusicItemTypes.Contains);
    }

    private static bool IsClientControlRoute(string method, string path)
    {
        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
            (path.Equals("system/info", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("system/info/public", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("system/endpoint", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("getutctime", StringComparison.OrdinalIgnoreCase) ||
             // Settings pages fill their language and country lists from these before they can save.
             MatchesPrefix(path, "localization") ||
             path.Equals("users/me", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("users/public", StringComparison.OrdinalIgnoreCase) ||
             IsUserProfile(path) ||
             path.Equals("userimage", StringComparison.OrdinalIgnoreCase) ||
             IsUserProfileImage(path)))
        {
            return true;
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsPost(method)) &&
            path.Equals("system/ping", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
            (path.Equals("socket", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("playback/bitratetest", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("library/mediafolders", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("userviews", StringComparison.OrdinalIgnoreCase) ||
             IsUserList(path, "views") ||
             path.Equals("userviews/groupingoptions", StringComparison.OrdinalIgnoreCase) ||
             IsUserList(path, "groupingoptions") ||
             path.Equals("items/root", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("items/counts", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) &&
            MatchesPrefix(path, "displaypreferences")) return true;

        // A listener's own settings, which Jellyfin lets nobody else change.
        if (HttpMethods.IsPost(method) &&
            (path.Equals("users/configuration", StringComparison.OrdinalIgnoreCase) || IsUserList(path, "configuration")))
            return true;

        if (HttpMethods.IsPost(method) &&
            (path.Equals("users/authenticatebyname", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("users/authenticatewithquickconnect", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("sessions/logout", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
            (path.Equals("quickconnect/enabled", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("quickconnect/connect", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (HttpMethods.IsPost(method) &&
            (path.Equals("quickconnect/initiate", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("quickconnect/authorize", StringComparison.OrdinalIgnoreCase)))
            return true;

        if ((HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) &&
            (path.Equals("sessions/capabilities", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("sessions/capabilities/full", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (IsSessionRemoteControlRoute(method, path))
        {
            return true;
        }

        return HttpMethods.IsPost(method) &&
               (path.Equals("sessions/playing", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("sessions/playing/progress", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("sessions/playing/stopped", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("sessions/playing/ping", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("sessions/viewing", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSessionRemoteControlRoute(string method, string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 1 &&
            segments[0].Equals("sessions", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethods.IsGet(method);
        }

        if (!HttpMethods.IsPost(method) || segments.Length is < 3 or > 4 ||
            !segments[0].Equals("sessions", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(segments[1]))
        {
            return false;
        }

        if (segments.Length == 3)
        {
            return segments[2].Equals("command", StringComparison.OrdinalIgnoreCase) ||
                   segments[2].Equals("message", StringComparison.OrdinalIgnoreCase) ||
                   segments[2].Equals("playing", StringComparison.OrdinalIgnoreCase) ||
                   segments[2].Equals("viewing", StringComparison.OrdinalIgnoreCase);
        }

        return segments[2].Equals("command", StringComparison.OrdinalIgnoreCase) ||
               segments[2].Equals("playing", StringComparison.OrdinalIgnoreCase) ||
               segments[2].Equals("system", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDirectMusicRoute(string method, string path)
    {
        var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (isRead && segments.Length > 0 &&
            segments[0].Equals("artists", StringComparison.OrdinalIgnoreCase) &&
            (segments.Length <= 2 ||
             (segments.Length == 3 &&
              (segments[2].Equals("instantmix", StringComparison.OrdinalIgnoreCase) ||
               segments[2].Equals("similar", StringComparison.OrdinalIgnoreCase))) ||
             (segments.Length is 4 or 5 &&
              segments[2].Equals("images", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        if (isRead && segments.Length == 3 &&
            (segments[0].Equals("albums", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("songs", StringComparison.OrdinalIgnoreCase)) &&
            (segments[2].Equals("instantmix", StringComparison.OrdinalIgnoreCase) ||
             segments[2].Equals("similar", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (isRead && segments.Length > 0 &&
            (segments[0].Equals("genres", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("musicgenres", StringComparison.OrdinalIgnoreCase)) &&
            (segments.Length == 1 &&
             segments[0].Equals("musicgenres", StringComparison.OrdinalIgnoreCase) ||
             segments.Length == 2 ||
             (segments.Length == 3 &&
              segments[2].Equals("instantmix", StringComparison.OrdinalIgnoreCase)) ||
             (segments.Length is 4 or 5 &&
              segments[2].Equals("images", StringComparison.OrdinalIgnoreCase))))
            return true;

        if (isRead && segments.Length == 2 && segments[0].Equals("years", StringComparison.OrdinalIgnoreCase)) return true;

        if (isRead && segments[0].Equals("studios", StringComparison.OrdinalIgnoreCase) &&
            (segments.Length == 2 || segments.Length is 4 or 5 && segments[2].Equals("images", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (isRead && segments.Length == 3 &&
            segments[0].Equals("providers", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("lyrics", StringComparison.OrdinalIgnoreCase))
            return true;

        if (HttpMethods.IsGet(method) && path.Equals("playlists", StringComparison.OrdinalIgnoreCase))
            return true;

        if (isRead && segments.Length >= 2 &&
            segments[0].Equals("playlists", StringComparison.OrdinalIgnoreCase) &&
            (segments.Length == 2 ||
             (segments.Length == 3 &&
              (segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) ||
               segments[2].Equals("users", StringComparison.OrdinalIgnoreCase) ||
               segments[2].Equals("instantmix", StringComparison.OrdinalIgnoreCase))) ||
             (segments.Length == 4 &&
              segments[2].Equals("users", StringComparison.OrdinalIgnoreCase))))
            return true;

        if (HttpMethods.IsPost(method) && segments.Length == 1 &&
            segments[0].Equals("playlists", StringComparison.OrdinalIgnoreCase))
            return true;

        if ((HttpMethods.IsPost(method) || HttpMethods.IsDelete(method)) &&
            segments.Length >= 2 &&
            segments[0].Equals("playlists", StringComparison.OrdinalIgnoreCase) &&
            ((segments.Length == 2 && HttpMethods.IsPost(method)) ||
             (segments.Length == 3 &&
              segments[2].Equals("items", StringComparison.OrdinalIgnoreCase)) ||
             (segments.Length == 4 &&
              segments[2].Equals("users", StringComparison.OrdinalIgnoreCase)) ||
             (segments.Length == 6 && HttpMethods.IsPost(method) &&
              segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) &&
              segments[4].Equals("move", StringComparison.OrdinalIgnoreCase))))
            return true;

        if (HttpMethods.IsPost(method) &&
            (path.Equals("items/remotesearch/musicalbum", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("items/remotesearch/musicartist", StringComparison.OrdinalIgnoreCase))) return true;

        return (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && IsSpecificGenre(path);
    }

    private static bool IsMusicItemRoute(string method, string path)
    {
        if (!(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ||
              HttpMethods.IsPost(method) || HttpMethods.IsDelete(method)))
        {
            return false;
        }

        var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return false;

        if (segments[0].Equals("audio", StringComparison.OrdinalIgnoreCase)) return isRead;

        if (OlderPlaybackReport(segments) is { } report)
            return report.Length == 2 ? HttpMethods.IsPost(method) || HttpMethods.IsDelete(method) : HttpMethods.IsPost(method);

        if (segments[0].Equals("items", StringComparison.OrdinalIgnoreCase) &&
            !ReservedItemsSegment(segments[1]) &&
            HasAllowedItemSuffix(method, segments))
        {
            return true;
        }

        if (segments.Length == 4 &&
            segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) &&
            !segments[3].Equals("latest", StringComparison.OrdinalIgnoreCase) &&
            !segments[3].Equals("resume", StringComparison.OrdinalIgnoreCase)) return true;

        if (isRead && IsMediaSegments(segments)) return true;

        // The older user-scoped forms of UserItems/{id}/Rating, UserItems/{id}/UserData and Items/{id}/Intros.
        if (segments.Length == 5 &&
            segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            segments[2].Equals("items", StringComparison.OrdinalIgnoreCase) &&
            (segments[4].Equals("rating", StringComparison.OrdinalIgnoreCase) ||
             segments[4].Equals("userdata", StringComparison.OrdinalIgnoreCase) ||
             isRead && OlderItemExtras.Contains(segments[4]))) return true;

        if (segments.Length == 4 &&
            segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            (segments[2].Equals("favoriteitems", StringComparison.OrdinalIgnoreCase) ||
             segments[2].Equals("playeditems", StringComparison.OrdinalIgnoreCase))) return true;

        if (segments[0].Equals("useritems", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("resume", StringComparison.OrdinalIgnoreCase)) return false;

        return segments.Length >= 2 &&
               (segments[0].Equals("userfavoriteitems", StringComparison.OrdinalIgnoreCase) ||
                segments[0].Equals("userplayeditems", StringComparison.OrdinalIgnoreCase) ||
                segments[0].Equals("useritems", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The <c>PlayingItems/{item}</c> or <c>PlayingItems/{item}/Progress</c> an older app reports its plays to, without
    /// the <c>Users/{user}</c> some put before it.
    /// </summary>
    private static string[]? OlderPlaybackReport(string[] segments)
    {
        if (segments.Length > 2 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase)) segments = segments[2..];
        return segments.Length is 2 or 3 && segments[0].Equals("playingitems", StringComparison.OrdinalIgnoreCase) &&
               (segments.Length == 2 || segments[2].Equals("progress", StringComparison.OrdinalIgnoreCase)) ? segments : null;
    }

    private static bool IsPlaylistItemRoute(string method, string path)
    {
        if (!HttpMethods.IsPost(method) && !HttpMethods.IsDelete(method)) return false;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // The older address of an item, which the media server is asked for under the current one.
        if (segments.Length == 4 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            segments[2].Equals("items", StringComparison.OrdinalIgnoreCase)) return true;
        return (segments.Length == 2 || segments.Length is 4 or 5 &&
                segments[2].Equals("images", StringComparison.OrdinalIgnoreCase) &&
                segments[3].Equals("primary", StringComparison.OrdinalIgnoreCase)) &&
               segments[0].Equals("items", StringComparison.OrdinalIgnoreCase) &&
               !ReservedItemsSegment(segments[1]);
    }

    public static string? ReferencedItemId(string? rawPath)
    {
        var path = Normalize(rawPath);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return null;

        if (segments[0].Equals("items", StringComparison.OrdinalIgnoreCase) &&
            !ReservedItemsSegment(segments[1])) return segments[1];
        if (segments[0].Equals("audio", StringComparison.OrdinalIgnoreCase)) return segments[1];
        if (CatalogItemId(segments) is { } named) return named;
        if (OlderPlaybackReport(segments) is { } report) return report[1];
        if (IsMediaSegments(segments)) return segments[1];
        if (segments.Length >= 4 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            segments[2].Equals("items", StringComparison.OrdinalIgnoreCase)) return segments[3];
        if (segments.Length >= 4 && segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
            (segments[2].Equals("favoriteitems", StringComparison.OrdinalIgnoreCase) ||
             segments[2].Equals("playeditems", StringComparison.OrdinalIgnoreCase))) return segments[3];
        if (segments[0].Equals("useritems", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("resume", StringComparison.OrdinalIgnoreCase)) return null;
        if (segments[0].Equals("userfavoriteitems", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("userplayeditems", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("useritems", StringComparison.OrdinalIgnoreCase)) return segments[1];
        return null;
    }

    // The item in Artists/{id}, Albums/{id}/Similar and the like. An artist can also be asked for by name, and that
    // only ever finds artists.
    private static string? CatalogItemId(string[] segments) =>
        segments.Length is 2 or 3 && !segments[0].Equals("items", StringComparison.OrdinalIgnoreCase) &&
        MixRoutes.Contains(segments[0]) && Guid.TryParse(segments[1], out _) ? segments[1] : null;

    private static bool ReservedItemsSegment(string segment) =>
        segment.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("suggestions", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("filters", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("filters2", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("counts", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("root", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("remotesearch", StringComparison.OrdinalIgnoreCase);

    private static bool HasAllowedItemSuffix(string method, string[] segments)
    {
        var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        if (segments.Length == 2) return isRead;
        var suffix = segments[2];
        if (!isRead)
        {
            return HttpMethods.IsPost(method) &&
                   suffix.Equals("playbackinfo", StringComparison.OrdinalIgnoreCase);
        }

        return suffix.Equals("images", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("download", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("file", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("similar", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("instantmix", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("playbackinfo", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("lyrics", StringComparison.OrdinalIgnoreCase) ||
               suffix.Equals("remoteimages", StringComparison.OrdinalIgnoreCase) ||
               segments.Length == 3 && ItemExtras.Contains(suffix);
    }

    private static bool IsMusicQueryRoute(string method, string path, IQueryCollection query)
    {
        if (!(HttpMethods.IsGet(method) || HttpMethods.IsHead(method))) return false;

        var isItems = path.Equals("items", StringComparison.OrdinalIgnoreCase) || IsUserItems(path);
        var isHints = path.Equals("search/hints", StringComparison.OrdinalIgnoreCase) || IsUserSearchHints(path);
        var usesIncludeTypes = IsUserItemList(path, "latest") || path.Equals("items/latest", StringComparison.OrdinalIgnoreCase) ||
                               path.Equals("items/filters", StringComparison.OrdinalIgnoreCase) ||
                               path.Equals("items/filters2", StringComparison.OrdinalIgnoreCase) ||
                               path.Equals("genres", StringComparison.OrdinalIgnoreCase) ||
                               path.Equals("studios", StringComparison.OrdinalIgnoreCase) ||
                               path.Equals("years", StringComparison.OrdinalIgnoreCase);
        var isResume = path.Equals("useritems/resume", StringComparison.OrdinalIgnoreCase) || IsUserItemList(path, "resume");
        var isSuggestions = path.Equals("items/suggestions", StringComparison.OrdinalIgnoreCase) || IsUserList(path, "suggestions");
        if (!isItems && !isHints && !usesIncludeTypes && !isSuggestions && !isResume) return false;

        if (isItems)
        {
            var requestedTypes = query["IncludeItemTypes"].ToString();
            return string.IsNullOrWhiteSpace(requestedTypes) || ContainsOnlyMusicItemTypes(requestedTypes);
        }
        if (isHints)
        {
            var requestedTypes = query["IncludeItemTypes"].ToString();
            return string.IsNullOrWhiteSpace(requestedTypes) || ContainsOnlyMusicItemTypes(requestedTypes);
        }

        if (usesIncludeTypes || isResume)
        {
            var requestedTypes = query["IncludeItemTypes"].ToString();
            return string.IsNullOrWhiteSpace(requestedTypes) || ContainsOnlyMusicItemTypes(requestedTypes);
        }

        var suggestionTypes = query["Type"].ToString();
        return string.IsNullOrWhiteSpace(suggestionTypes) || ContainsOnlyMusicItemTypes(suggestionTypes);
    }

    private static bool IsUserItems(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3 &&
               segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
               segments[2].Equals("items", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUserSearchHints(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 4 &&
               segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
               segments[2].Equals("search", StringComparison.OrdinalIgnoreCase) &&
               segments[3].Equals("hints", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUserProfileImage(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 4 &&
               segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
               segments[2].Equals("images", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUserProfile(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 2 &&
               segments[0].Equals("users", StringComparison.OrdinalIgnoreCase);
    }

    // Users/{user}/{name}, as older apps write UserViews and Items/Suggestions.
    private static bool IsUserList(string path, string name)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3 &&
               segments[0].Equals("users", StringComparison.OrdinalIgnoreCase) &&
               segments[2].Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSpecificGenre(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 1 &&
               segments[0].Equals("genres", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesPrefix(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? path) => (path ?? string.Empty).Trim().Trim('/');

    private static JellyfinEndpointDecision Music(string reason) =>
        new(JellyfinEndpointAccess.Music, reason);

    private static JellyfinEndpointDecision Control(string reason) =>
        new(JellyfinEndpointAccess.ClientControl, reason);

    private static JellyfinEndpointDecision RequiresItem(string reason) =>
        new(JellyfinEndpointAccess.RequiresMusicItem, reason);

    private static JellyfinEndpointDecision RequiresPlaylist(string reason) =>
        new(JellyfinEndpointAccess.RequiresPlaylistItem, reason);

    private static JellyfinEndpointDecision Deny(string reason) =>
        new(JellyfinEndpointAccess.Denied, reason);
}
