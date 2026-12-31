using allstarr.Models.Domain;
using allstarr.Providers.Apple;
using allstarr.Services.Common;

namespace allstarr.Core.Artwork;

/// <summary>Which service's cover a song has when several services have the song.</summary>
internal static class SharedCover
{
    /// <summary>
    /// The copy whose cover stands for the song: one from the album most of the services file it under. Equals go by the
    /// order the copies come in.
    /// </summary>
    internal static Song? Pick(IEnumerable<Song> copies)
    {
        var covered = copies.Where(HasCover).ToArray();
        return covered.Where(copy => !string.IsNullOrWhiteSpace(copy.Album))
            .GroupBy(copy => FuzzyMatcher.NormalizeAlbumForMatching(copy.Album), StringComparer.Ordinal)
            .MaxBy(Services)?.First() ?? covered.FirstOrDefault();
    }

    /// <summary>How many services the copies come from; a service can list one song on several albums.</summary>
    internal static int Services(IEnumerable<Song> copies) =>
        copies.Select(copy => AppleMusicClient.NormalizeProviderId(copy.ExternalProvider ?? "")).Distinct(StringComparer.Ordinal).Count();

    private static bool HasCover(Song copy) => !ProviderArtworkFallback.IsFallback(copy.ExternalProvider, copy.CoverArtUrl, "song");
}
