using allstarr.Providers.Contracts;
using allstarr.Models.Domain;

namespace allstarr.Providers.Spotify;

public static class ExternalTrackPlaybackPolicy
{
    public static bool CanUseForPlayback(Song? song)
    {
        if (song == null)
        {
            return false;
        }

        return song.IsLocal || CanUseForPlayback(song.ExternalProvider, song.Id);
    }

    public static bool CanUseForPlayback(string? provider, string? trackId = null)
    {
        // Tidal was once a metadata-only catalog; it is now a built-in streaming source like the others.
        return Normalize(provider).Length > 0;
    }

    public static string Normalize(string? provider) => ProviderIds.CompactKey(provider);
}
