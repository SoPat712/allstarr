using System.Text;
using System.Text.RegularExpressions;

namespace allstarr.Services.Subsonic;

/// <summary>
/// The Subsonic methods relayed to the media server unchanged. Those Allstarr answers have routes of their own, and the
/// rest (video, podcasts, shares, chat, administration, changing radio stations) is refused.
/// </summary>
public static partial class SubsonicMusicEndpointPolicy
{
    private const string MethodPrefix = "rest/";
    private const string ViewSuffix = ".view";

    public static readonly IReadOnlySet<string> RelayedMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "createBookmark",
        "createPlaylist",
        "deleteBookmark",
        "deletePlaylist",
        "findSonicPath",
        "getAlbumList",
        "getArtists",
        "getAvatar",
        "getBookmarks",
        "getInternetRadioStations",
        "getLicense",
        "getMusicFolders",
        "getScanStatus",
        "getSonicSimilarTracks",
        "getStarred",
        "getStarred2",
        "getTranscodeStream",
        "getUser",
        "search",
        "tokenInfo"
    };

    /// <summary>Returns the Subsonic method name for a relay path such as <c>rest/getArtists.view</c>.</summary>
    public static string? MethodName(string? endpoint)
    {
        var path = endpoint?.Trim().TrimStart('/');
        if (string.IsNullOrEmpty(path) || !path.StartsWith(MethodPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var method = path[MethodPrefix.Length..];
        if (method.EndsWith(ViewSuffix, StringComparison.OrdinalIgnoreCase))
            method = method[..^ViewSuffix.Length];
        return method.Length == 0 || method.Contains('/') ? null : method;
    }

    public static bool CanRelay(string? endpoint) =>
        MethodName(endpoint) is { } method && RelayedMethods.Contains(method);

    /// <summary>
    /// The media server's <c>getUser</c> answer without the rights to methods that are refused here, so an app doesn't
    /// offer to share a song or start a podcast and then fail.
    /// </summary>
    public static byte[] WithoutRefusedRights(byte[] user) =>
        Encoding.UTF8.GetBytes(RefusedRight().Replace(Encoding.UTF8.GetString(user), "$1false"));

    [GeneratedRegex("""(\b(?:shareRole|podcastRole|jukeboxRole|videoConversionRole)(?:"\s*:\s*|="))true\b""")]
    private static partial Regex RefusedRight();
}
