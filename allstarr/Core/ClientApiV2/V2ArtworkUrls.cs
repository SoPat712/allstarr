using System.Text;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Artwork urls for the native client API. The key names the item and its picture version, so a url never changes for the
/// same picture and a new picture gets a new url. Requests are served by the existing image route under the caller's sign-in.
/// </summary>
public static class V2ArtworkUrls
{
    public const string PathPrefix = "/allstarr/v1/artwork/";
    /// <summary>Marks a request that came in by an artwork url of this API, for the image route that serves it.</summary>
    public const string RequestMark = "allstarr.v2.artwork";
    public const int DefaultWidth = 600;
    private const int MinimumWidth = 32;
    private const int MaximumWidth = 2048;
    // An ArtistGrid song's id alone takes up to 220 characters, and the tag repeats it.
    private const int MaximumTagLength = 256;
    private const int MaximumKeyLength = 700;

    public static V2Artwork? For(string? itemId, string? tag)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(tag) || !IsSafeTag(tag) ||
            !(V2Ids.IsValidSource(itemId, V2IdKind.Track) || V2Ids.IsValidSource(itemId, V2IdKind.Album) ||
              V2Ids.IsValidSource(itemId, V2IdKind.Artist) || V2Ids.IsValidSource(itemId, V2IdKind.Playlist)))
            return null;
        var key = Convert.ToBase64String(Encoding.UTF8.GetBytes(itemId + "\n" + tag)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new(PathPrefix + key);
    }

    /// <summary>
    /// A library song's picture: its own when it has one, otherwise its album's. <paramref name="itemId"/> is the id the
    /// media server gave the item, not the spelling a caller asked by, so every spelling of the song names one url.
    /// </summary>
    internal static V2Artwork? ForLibrarySong(string itemId, string? tag, string? albumId, string? albumTag) =>
        For(itemId, tag) ?? For(albumId, albumTag);

    /// <summary>
    /// A service song's cover, named by the service song it is: a song read by its recording names the service song
    /// its details came from, so every route that returns the song gives one url, before and after it has a recording.
    /// </summary>
    internal static V2Artwork? ForServiceSong(string itemId, string? provider, string? externalId)
    {
        var parsed = LocalLibraryService.ParseExternalResource(itemId);
        var id = parsed is { isExternal: true, provider: "allstarr" } && !string.IsNullOrWhiteSpace(provider) && provider != "allstarr" &&
            !string.IsNullOrWhiteSpace(externalId) ? ClientCatalogIds.Resource(provider, ProviderResourceKind.Track, externalId)
            : ClientCatalogIds.Normalize(itemId);
        return For(id, id == null ? null : JellyfinItemArtwork.PrimaryImageTag(id, false));
    }

    /// <summary>A service album's cover, the same url wherever the album is named.</summary>
    internal static V2Artwork? ForServiceAlbum(string? albumId)
    {
        var id = ClientCatalogIds.Normalize(albumId);
        return For(id, id == null ? null : JellyfinItemArtwork.AlbumImageTag(id, false));
    }

    /// <summary>The url for a stored media-server image path (<c>/Items/{id}/Images/Primary?tag=</c>), or null for any other.</summary>
    internal static V2Artwork? FromImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/Items/", StringComparison.Ordinal)) return null;
        var split = path.Split('?', 2);
        var parts = split[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || parts[2] != "Images" || parts[3] != "Primary") return null;
        var tag = split.Length > 1 && QueryHelpers.ParseQuery(split[1]).TryGetValue("tag", out var value) ? value.ToString() : null;
        return For(Uri.UnescapeDataString(parts[1]), tag);
    }

    /// <summary>Turns an artwork key and requested width into the image route path and query, or null for anything invalid.</summary>
    internal static (string Path, QueryString Query)? Resolve(string key, string? width)
    {
        if (key.Length is 0 or > MaximumKeyLength || key.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))) return null;
        var padded = key.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        var bytes = new byte[padded.Length];
        if (!Convert.TryFromBase64String(padded, bytes, out var written)) return null;
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes, 0, written); }
        catch (DecoderFallbackException) { return null; }
        var parts = text.Split('\n');
        if (parts.Length != 2 || For(parts[0], parts[1]) == null) return null;
        var pixels = int.TryParse(width, out var requested) ? Math.Clamp(requested, MinimumWidth, MaximumWidth) : DefaultWidth;
        var query = QueryString.Create(new KeyValuePair<string, string?>[]
        {
            new("tag", parts[1]),
            new("maxWidth", pixels.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("quality", "90")
        });
        return ($"/Items/{Uri.EscapeDataString(parts[0])}/Images/Primary", query);
    }

    // Some services' ids carry a colon (an extension's "deezer:12108"), and an item's tag carries its id.
    private static bool IsSafeTag(string tag) =>
        tag.Length <= MaximumTagLength && tag.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');
}
