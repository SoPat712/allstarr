using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// What one service listed for a search, in its own order, taken before anything is left out or put in another order. A
/// service whose songs can't be played here still says which song people mean.
/// </summary>
/// <param name="SongKeys">The songs, albums and artists as the services' votes tell them apart.</param>
/// <param name="TopNames">What the top of the answer is called, for telling how the service read a misspelt search.</param>
internal sealed record SearchListing(IReadOnlyList<string> SongKeys, IReadOnlyList<string> AlbumKeys, IReadOnlyList<string> ArtistKeys,
    IReadOnlyList<SearchRelevanceRanker.FoundName> Songs, IReadOnlyList<SearchRelevanceRanker.FoundName> Albums, IReadOnlyList<string> TopNames)
{
    internal static SearchListing Of(SearchResult answer) => Of(answer.Songs, answer.Albums, answer.Artists);

    internal static SearchListing Of(IReadOnlyList<Song> songs, IReadOnlyList<Album> albums, IReadOnlyList<Artist> artists) => new(
        songs.Select(SongKey).ToArray(), albums.Select(AlbumKey).ToArray(), artists.Select(artist => ArtistKey(artist.Name)).ToArray(),
        songs.Select(SearchRelevanceRanker.Found).ToArray(), albums.Select(SearchRelevanceRanker.Found).ToArray(), SearchSpelling.TopNames(songs, albums, artists));

    /// <summary>One song by its main artist, whichever service, album or recording code it comes with.</summary>
    internal static string SongKey(Song song) => MusicSearchService.RecordingKey(song);

    internal static string AlbumKey(Album album) => AlbumKey(album.Title, album.Artist);

    internal static string AlbumKey(string title, string? artist) =>
        FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(artist).FirstOrDefault() ?? "") + "\u001f" +
        FuzzyMatcher.NormalizeAlbumForMatching(title);

    internal static string ArtistKey(string name) => FuzzyMatcher.NormalizeForMatching(name);
}
