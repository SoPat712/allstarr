using allstarr.Core.Matching;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>Arranges what the services answered to one search for apps that get a single whole answer.</summary>
/// <param name="reading">What the services make of the search, from their own answers.</param>
internal sealed class SearchAnswerOrder(SearchReading reading)
{
    /// <param name="place">The listener's order of services, then the row's own place, from a row and its index.</param>
    internal List<Song> Songs(IEnumerable<Song> songs, Func<Song, int, (int, int)> place)
    {
        var rows = songs.ToArray();
        static double? Seconds(Song song) => song.PreciseDuration?.TotalSeconds ?? song.Duration;
        static string Title(Song song) => SearchRelevanceRanker.RecordingTitle(song.Title, song.Artist, song.AlbumArtist);
        var knownDurationTitles = rows.Where(song => Seconds(song) is > 0).Select(Title).ToHashSet(StringComparer.Ordinal);
        var released = rows.Where(song => !ServiceCatalog.IsUpload(song)).Select(SearchListing.SongKey).ToHashSet(StringComparer.Ordinal);
        return Arrange(rows, (song, index) =>
        {
            var key = SearchListing.SongKey(song);
            var score = reading.Score(song, knownDurationTitles.Contains(Title(song)));
            var behind = released.Contains(key) && ServiceCatalog.IsUpload(song);
            return new(behind ? SearchResultOrder.BehindTheRelease(score) : score, false, reading.Songs.For(key), Math.Max(1, song.SearchRoutes.Count),
                place(song, index), key, Seconds(song), !behind && reading.Songs.Agreed(key));
        });
    }

    /// <inheritdoc cref="Songs"/>
    internal List<Album> Albums(IEnumerable<Album> albums, Func<Album, int, (int, int)> place) => Arrange(albums, (album, index) =>
    {
        var key = SearchListing.AlbumKey(album);
        return new(reading.Score(album), false, reading.Albums.For(key), Place: place(album, index), Agreed: reading.Albums.Agreed(key));
    });

    /// <inheritdoc cref="Songs"/>
    internal List<Artist> Artists(IEnumerable<Artist> artists, Func<Artist, int, (int, int)> place) => Arrange(artists, (artist, index) =>
        new(reading.Score(artist), false, reading.Artists.For(SearchListing.ArtistKey(artist.Name)), Place: place(artist, index)));

    private static List<T> Arrange<T>(IEnumerable<T> rows, Func<T, int, SearchStanding> standing) =>
        SearchResultOrder.Arrange(rows.Select((row, index) => (Row: row, Index: index)), item => standing(item.Row, item.Index)).Select(item => item.Row).ToList();
}
