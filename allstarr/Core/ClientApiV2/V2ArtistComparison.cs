using allstarr.Core.Matching;
using allstarr.Models.Domain;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// What an app shows a person deciding whether a library artist and a same-named artist elsewhere are one act: each
/// side's newest albums and what the two share. Hints only; nothing here links artists or is saved.
/// </summary>
internal static class V2ArtistComparison
{
    private const int AlbumsShown = 4;
    private const int SharedAlbumsShown = 5;

    /// <summary>Up to four albums, newest first and those without a year last; albums of one year keep the order given.</summary>
    internal static IReadOnlyList<V2AlbumPreview> Newest(IEnumerable<V2AlbumPreview> albums) =>
        albums.Where(album => !string.IsNullOrWhiteSpace(album.Title)).OrderBy(album => album.Year == null)
            .ThenByDescending(album => album.Year).Take(AlbumsShown).ToArray();

    internal static V2AlbumPreview Preview(V2AlbumSummary album) => new(album.Title) { Id = album.Id, Year = album.Year, Artwork = album.Artwork };

    /// <summary>A service album; one without a usable id still shows its title and year.</summary>
    internal static V2AlbumPreview Preview(Album album) => V2Ids.IsValidSource(album.Id, V2IdKind.Album)
        ? Preview(V2AlbumEndpoints.Summary(album.Id, album)) : new(album.Title) { Year = album.Year };

    /// <summary>A service artist's song count: its albums' song counts added up, when the service gave every one.</summary>
    internal static int? SongCount(IReadOnlyCollection<Album>? albums) =>
        albums is { Count: > 0 } && albums.All(album => album.SongCount is > 0) ? albums.Sum(album => album.SongCount!.Value) : null;

    /// <summary>
    /// What the two share: album titles when both sides' albums are known, and songs with the same ISRC when the songs
    /// were compared. Null when neither could be compared.
    /// </summary>
    internal static V2ArtistInCommon? InCommon(string name, IReadOnlyList<string>? libraryAlbums, IReadOnlyCollection<Album>? serviceAlbums,
        int? sharedSongs)
    {
        var albums = libraryAlbums == null || serviceAlbums is not { Count: > 0 } ? null
            : LibraryArtistIndex.SharedAlbums(name, libraryAlbums, serviceAlbums, SharedAlbumsShown);
        return albums == null && sharedSongs == null ? null : new() { Albums = albums, Songs = sharedSongs };
    }
}
