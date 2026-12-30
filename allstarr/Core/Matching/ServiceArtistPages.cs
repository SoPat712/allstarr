using allstarr.Providers.Contracts;
using allstarr.Core.Music;

namespace allstarr.Core.Matching;

/// <summary>
/// The addresses of artists' pages on streaming services, as MusicBrainz lists them. One page can be listed under several
/// addresses, one for each country's store, so pages are compared by the service's id and never by address.
/// </summary>
internal static class ServiceArtistPages
{
    // Apple Music's id is the same everywhere, but MusicBrainz lists the store somebody happened to use.
    private static readonly string[] AppleStores =
        ["us", "gb", "fr", "de", "jp", "kr", "be", "nl", "se", "es", "it", "br", "ca", "au", "mx", "in"];

    // Services that number their artists, where anything else in an address is not an id.
    private static readonly HashSet<string> Numbered = new(StringComparer.Ordinal) { "applemusic", "deezer", "tidal", "qobuz", "beatport" };

    /// <summary>The artist an address is the page of, as <see cref="ServiceCatalog.Key"/> spells it, or null when it is something else.</summary>
    internal static string? Key(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return null;
        var host = uri.IdnHost.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        (string Provider, string Id)? page = host switch
        {
            "itunes.apple.com" or "music.apple.com" when segments.Contains("artist") && segments[^1] != "artist" =>
                (ProviderIds.AppleMusicKit, segments[^1].StartsWith("id", StringComparison.Ordinal) ? segments[^1][2..] : segments[^1]),
            "www.qobuz.com" when segments.Contains("interpreter") => (ProviderIds.Qobuz, segments[^1]),
            "www.beatport.com" or "beatport.com" when segments is ["artist", _, var id] => ("beatport", id),
            _ when host.StartsWith("music.amazon.", StringComparison.Ordinal) && segments is ["artists", var id, ..] => ("amazon", id),
            // A channel on YouTube itself is another id than the artist's page on YouTube Music.
            "youtube.com" or "www.youtube.com" or "m.youtube.com" => null,
            _ => SearchLink.Parse(address) is { Kind: SearchLinkKind.Artist } link ? (link.Service, link.Id) : null
        };
        return page is { } found && Plain(found.Id) &&
            (!Numbered.Contains(ServiceCatalog.Of(found.Provider)) || found.Id.All(char.IsAsciiDigit))
            ? ServiceCatalog.Key(found.Provider, found.Id) : null;
    }

    /// <summary>The addresses MusicBrainz can list a service's artist under; empty for a service whose addresses need more than the id.</summary>
    internal static IReadOnlyList<string> Addresses(string providerId, string artistId)
    {
        var service = ServiceCatalog.Of(providerId);
        var id = ServiceCatalog.Key(providerId, artistId)[(service.Length + 1)..];
        if (!Plain(id)) return [];
        return service switch
        {
            "applemusic" => [.. AppleStores.Select(store => $"https://music.apple.com/{store}/artist/{id}")],
            "spotify" => [$"https://open.spotify.com/artist/{id}"],
            "deezer" => [$"https://www.deezer.com/artist/{id}"],
            "tidal" => [$"https://tidal.com/artist/{id}"],
            "qobuz" => [$"https://open.qobuz.com/artist/{id}"],
            "amazonmusic" => [$"https://music.amazon.com/artists/{id}"],
            "youtubemusic" => [$"https://music.youtube.com/channel/{id}"],
            _ => []
        };
    }

    private static bool Plain(string id) => id.Length is > 0 and <= 100 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
