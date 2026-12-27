using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// Whether a library album and a service album of one name and artist are the same album, told by their songs. The
/// client API's album pages and the artist index both go by it, so an album never counts as the same in one and not
/// in the other.
/// </summary>
internal static class AlbumSongs
{
    // Copies of one song differ by seconds between pressings and services, as the matcher allows for library copies.
    private const int SameSongSeconds = 12;

    internal sealed record LibrarySong(string Title, string Artist, long? Milliseconds, string? Id = null);

    // The same title and the same version of it, on albums already of one name and artist: a live take, a remix or a
    // re-recording is another song. Lengths must be close where both are stated; where one is not, as in some
    // services' album lists, the song's own artists must agree instead.
    internal static bool SameSong(LibrarySong own, string? ownAlbum, Song song, string? album) =>
        FuzzyMatcher.RecordingVersionsMatch(own.Title, ownAlbum, song.Title, album) &&
        FuzzyMatcher.TitleAnnotationsMatch(own.Title, own.Artist, song.Title, song.Artist) &&
        FuzzyMatcher.NormalizeTitleForMatching(own.Title, own.Artist, song.Artist) ==
        FuzzyMatcher.NormalizeTitleForMatching(song.Title, song.Artist, own.Artist) &&
        (own.Milliseconds is > 0 && song.Duration is > 0
            ? Math.Abs(own.Milliseconds.Value - song.Duration.Value * 1000L) <= SameSongSeconds * 1000L
            : FuzzyMatcher.SplitCredits(own.Artist).Select(FuzzyMatcher.NormalizeForMatching)
                .Intersect(FuzzyMatcher.SplitCredits(song.Artist).Select(FuzzyMatcher.NormalizeForMatching), StringComparer.Ordinal).Any());

    /// <summary>The library album's songs found among a service album's, each paired with one of its own.</summary>
    internal static IReadOnlyList<(LibrarySong Own, Song Song)> Shared(IEnumerable<LibrarySong> own, string? ownAlbum, IEnumerable<Song> songs, string? album)
    {
        var left = songs.ToList();
        var shared = new List<(LibrarySong, Song)>();
        foreach (var song in own)
            if (left.FindIndex(candidate => SameSong(song, ownAlbum, candidate, album)) is >= 0 and var found)
            {
                shared.Add((song, left[found]));
                left.RemoveAt(found);
            }
        return shared;
    }

    /// <summary>
    /// Whether that many shared songs make the two one album: every song of the shorter album is on the other. A list the
    /// service cut short says nothing about the songs it leaves out, so it proves only what every library song found on it proves.
    /// </summary>
    internal static bool Prove(int shared, int own, Album album) =>
        shared > 0 && (shared == own || !ServiceAlbumReads.IsPartial(album) && shared == Math.Min(own, album.Songs.Count));
}
