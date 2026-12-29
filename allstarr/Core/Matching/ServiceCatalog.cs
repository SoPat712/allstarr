using allstarr.Core.Artwork;
using allstarr.Core.Providers.AppleMusicKit;

namespace allstarr.Core.Matching;

/// <summary>
/// Sources that read one service's catalogue share its ids: an artist id from the Apple Music extension names the same
/// artist as that id from the built-in Apple Music source. That is proof on its own, with no names involved.
/// </summary>
internal static class ServiceCatalog
{
    /// <summary>The service a source reads from, such as "deezer" for both Deezer sources.</summary>
    internal static string Of(string providerId) =>
        ProviderArtworkResolver.Brand(AppleMusicClient.NormalizeProviderId(providerId));

    /// <summary>Whether anybody can put an album up at the service, so one release may be there several times, each cut its own way.</summary>
    internal static bool TakesUploads(string providerId) => Of(providerId) == "soundcloud";

    /// <summary>One key for an id whichever of a service's sources gave it.</summary>
    internal static string Key(string providerId, string id)
    {
        var service = Of(providerId);
        // Some extensions spell their ids "deezer:123".
        var prefix = service + ":";
        return prefix + (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? id[prefix.Length..] : id);
    }

    internal static bool Same(string providerId, string id, string otherProviderId, string otherId) =>
        string.Equals(Key(providerId, id), Key(otherProviderId, otherId), StringComparison.Ordinal);

    /// <summary>The id as <paramref name="source"/> spells it, another source of the same service.</summary>
    internal static string IdAt(string source, string providerId, string id)
    {
        var key = Key(providerId, id);
        return PrefixedSources.Contains(source) ? key : key[(Of(providerId).Length + 1)..];
    }

    // Community sources known to spell a service's ids "service:id". A song id is translated toward them only for
    // these, so a guess at another source's spelling never becomes a request.
    private static readonly HashSet<string> PrefixedSources = new(StringComparer.Ordinal)
    {
        "spotiflac-deezer", "spotiflac-tidal-web", "spotiflac-qobuz-web", "spotiflac-beatport"
    };

    /// <summary>
    /// The id <paramref name="toProvider"/> knows a song by when <paramref name="fromProvider"/> calls it
    /// <paramref name="id"/> and both read the same service's catalogue (the built-in Deezer's 123 is the Deezer
    /// extension's deezer:123); null when the two read different services or the spelling isn't known.
    /// </summary>
    internal static string? SongIdFor(string fromProvider, string id, string toProvider)
    {
        if (string.IsNullOrWhiteSpace(id) || string.Equals(fromProvider, toProvider, StringComparison.Ordinal)) return null;
        var service = Of(fromProvider);
        if (service is "allstarr" or "jellyfin" or "subsonic" or "navidrome" ||
            !string.Equals(service, Of(toProvider), StringComparison.Ordinal)) return null;
        var prefix = service + ":";
        var prefixed = id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        var bare = prefixed ? id[prefix.Length..] : id;
        if (bare.Length == 0 || bare.Contains(':')) return null;
        if (PrefixedSources.Contains(toProvider)) return prefix + bare;
        // Toward a source that spells ids plainly, only an id spelled with the service's own prefix is translated.
        return prefixed && !toProvider.StartsWith("spotiflac-", StringComparison.Ordinal) ? bare : null;
    }
}
