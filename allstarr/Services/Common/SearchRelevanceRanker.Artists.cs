using allstarr.Models.Domain;

namespace allstarr.Services.Common;

public static partial class SearchRelevanceRanker
{
    private const int SongsThatNameAnArtist = 3;
    // For each song or album of the artist, this many of others may be called what was typed.
    private const int OtherSongsForEach = 2;
    private const int OtherAlbumsForEach = 4;
    // Four of the five-point steps: behind the artist's songs with the longest titles, ahead of what hardly fits.
    private const double OtherArtistStep = 20;

    /// <summary>
    /// The artist whose name was typed, when the songs found bear it out: at least three are by that artist, and at least
    /// half as many as other artists have songs of that title. Services fill their answer with an artist's songs when they
    /// take the word for a name, so "queen" and "journey" are the bands, while "halo" and "poison" stay titles, though bands
    /// are called that too. Of a longer name ("charli" for "Charli XCX") a third of all songs found have to be the artist's.
    /// "The" may be left out: "beatles" is The Beatles.
    /// </summary>
    public static string? NamedArtist(string query, IEnumerable<(string Title, string? Artist, string? AlbumArtist)> songs) =>
        NamedArtist(query, songs, OtherSongsForEach);

    /// <summary>
    /// The artist whose name was typed, for an answer that has albums and no songs. Many small artists have an album called
    /// "Queen", so a quarter as many of the artist's own is enough: a service lists "News of the World" only when it takes
    /// the word for the band. That keeps "boston" (4 to 15) apart from "blue" (10 to 61), which is an album first.
    /// </summary>
    public static string? ArtistNamedByAlbums(string query, IEnumerable<(string Title, string? Artist, string? AlbumArtist)> albums) =>
        NamedArtist(query, albums, OtherAlbumsForEach);

    private static string? NamedArtist(string query, IEnumerable<(string Title, string? Artist, string? AlbumArtist)> songs, int othersForEach)
    {
        var typed = FuzzyMatcher.NormalizeForMatching(query);
        if (typed.Length == 0) return null;
        var found = songs.Select(song => (Title: RecordingTitle(song.Title, song.Artist, song.AlbumArtist), Artist: MainArtist(song.Artist, song.AlbumArtist)))
            .Distinct().ToArray();
        var name = WithoutThe(typed);
        return found.Where(song => WithoutThe(song.Artist) is var artist && (artist == name || artist.StartsWith(name + " ", StringComparison.Ordinal)))
            .GroupBy(song => song.Artist, StringComparer.Ordinal)
            .Where(songs => songs.Count() >= SongsThatNameAnArtist && (WithoutThe(songs.Key) == name || songs.Count() * 3 >= found.Length) &&
                songs.Count() * othersForEach >= found.Count(song => song.Title == typed && song.Artist != songs.Key))
            .OrderByDescending(songs => songs.Key == typed).ThenByDescending(songs => WithoutThe(songs.Key) == name).ThenByDescending(songs => songs.Count())
            .FirstOrDefault()?.Key;
    }

    /// <summary>How well an artist fits what was typed. "The" may be left out of the name.</summary>
    public static double ScoreArtist(string query, string name, string? alsoKnownAs = null, CancellationToken cancellationToken = default)
    {
        var score = Score(query, name, alsoKnownAs, cancellationToken: cancellationToken);
        var typed = FuzzyMatcher.NormalizeForMatching(query);
        return typed.Length > 0 && WithoutThe(FuzzyMatcher.NormalizeForMatching(name)) == typed ? Math.Max(score, 100) : score;
    }

    private static string WithoutThe(string name) => name.StartsWith("the ", StringComparison.Ordinal) ? name[4..] : name;

    /// <inheritdoc cref="NamedArtist(string, IEnumerable{ValueTuple{string, string, string}})"/>
    public static string? NamedArtist(string query, IEnumerable<Song> songs) =>
        NamedArtist(query, songs.Select(song => (song.Title, (string?)song.Artist, song.AlbumArtist)));

    /// <summary>The artist whose name was typed, borne out by the songs found, or by the albums when no songs were asked for.</summary>
    /// <inheritdoc cref="NamedArtist(string, IEnumerable{ValueTuple{string, string, string}})"/>
    public static string? NamedArtist(string query, IReadOnlyCollection<Song> songs, IEnumerable<Album> albums) => songs.Count > 0
        ? NamedArtist(query, songs) : ArtistNamedByAlbums(query, albums.Select(album => (album.Title, (string?)album.Artist, (string?)null)));

    /// <summary>
    /// A song or album the artist has no part in steps back when an artist was named. Their own keep their score, so they
    /// don't pass the artist in a list of both.
    /// </summary>
    /// <param name="asTyped">
    /// One of the library titled exactly as typed (<see cref="IsTitled"/>) stays too: with one at home, it may be what was meant.
    /// </param>
    public static double ForNamedArtist(double score, string? named, string? artist, string? albumArtist, bool asTyped = false) =>
        named == null || asTyped || MainArtist(artist, albumArtist) == named ||
        FuzzyMatcher.SplitCredits(artist).Any(credit => FuzzyMatcher.NormalizeForMatching(credit) == named)
            ? score : Math.Max(0, score - OtherArtistStep);

    /// <summary>Whether the song or album is called exactly what was typed.</summary>
    public static bool IsTitled(string query, string title, string? artist, string? albumArtist) =>
        RecordingTitle(title, artist, albumArtist) == FuzzyMatcher.NormalizeForMatching(query);

    private static string MainArtist(string? artist, string? albumArtist) => FuzzyMatcher.NormalizeForMatching(
        FuzzyMatcher.SplitCredits(string.IsNullOrWhiteSpace(artist) ? albumArtist : artist).FirstOrDefault() ?? "");
}
