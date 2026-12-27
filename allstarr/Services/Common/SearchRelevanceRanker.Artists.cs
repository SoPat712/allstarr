using allstarr.Models.Domain;

namespace allstarr.Services.Common;

public static partial class SearchRelevanceRanker
{
    private const int SongsThatNameAnArtist = 3;
    // From here on the start of a word is a name still being typed ("harry sty"); shorter ones begin too many names.
    private const int LettersOfAnUnfinishedName = 4;
    // For each song or album of the artist, this many of others may be called what was typed.
    private const int OtherSongsForEach = 2;
    private const int OtherAlbumsForEach = 4;
    // Four of the five-point steps: behind the artist's songs with the longest titles, ahead of what hardly fits.
    private const double OtherArtistStep = 20;

    /// <summary>One song or album a search found, with the services that have it; a library's own has none.</summary>
    public sealed record FoundName(string Title, string? Artist, string? AlbumArtist, IReadOnlyCollection<string> Services)
    {
        private (string Title, string Artist)? names;
        /// <summary>The title and the main artist as names are compared.</summary>
        internal (string Title, string Artist) Names => names ??= (RecordingTitle(Title, Artist, AlbumArtist), MainArtist(Artist, AlbumArtist));
    }

    /// <summary>
    /// The artist whose name was typed, when the songs found bear it out. Each service has one vote: it takes the word for a
    /// name when at least three of the songs it answers with are by that artist, and at least half as many as other artists
    /// have songs of that title. Services fill their answer with an artist's songs then, so "queen" and "journey" are the
    /// bands, while "halo" and "poison" stay titles, though bands are called that too. Of a longer name ("charli" for "Charli
    /// XCX") a third of a service's songs have to be the artist's. "The" may be left out: "beatles" is The Beatles.
    /// Half of the services have to say so. A little-known artist called "Redbone" has a page of songs at a few of them, and
    /// alone would push the song everybody means down the list.
    /// </summary>
    public static string? NamedArtist(string query, IEnumerable<FoundName> songs) => NamedArtist(query, songs, OtherSongsForEach);

    /// <summary>
    /// The artist whose name was typed, for an answer that has albums and no songs. Many small artists have an album called
    /// "Queen", so a quarter as many of the artist's own is enough: a service lists "News of the World" only when it takes
    /// the word for the band.
    /// </summary>
    public static string? ArtistNamedByAlbums(string query, IEnumerable<FoundName> albums) => NamedArtist(query, albums, OtherAlbumsForEach);

    // Each service's names, in the order given.
    private static IGrouping<string, FoundName>[] ByService(IEnumerable<FoundName> names)
    {
        var services = names.SelectMany(name => name.Services.DefaultIfEmpty("").Select(service => (Service: service, Name: name)))
            .GroupBy(item => item.Service, item => item.Name, StringComparer.Ordinal).ToArray();
        // The library lists what is called so and knows nothing of what was meant; it is asked only when no service answered.
        return services.Length > 1 ? services.Where(service => service.Key.Length > 0).ToArray() : services;
    }

    /// <summary>
    /// Whether an album was meant rather than the artist of that name: two thirds of the services list one that is called
    /// that, by somebody else, before anything by the artist. "Currents" is a band, but every service starts with the album
    /// by Tame Impala.
    /// </summary>
    /// <param name="albums">The albums found, each service's in its own order.</param>
    public static bool AlbumMeant(string query, IEnumerable<FoundName> albums)
    {
        var typed = FuzzyMatcher.NormalizeForMatching(query);
        var name = WithoutThe(typed);
        var services = ByService(albums);
        var titled = services.Count(service => service.Select(album => album.Names).FirstOrDefault(album =>
            album.Title == typed || WithoutThe(album.Artist) == name) is { Title: { } title } first && title == typed && WithoutThe(first.Artist) != name);
        return titled > 1 && titled * 3 >= services.Length * 2;
    }

    private static string? NamedArtist(string query, IEnumerable<FoundName> names, int othersForEach)
    {
        var services = ByService(names);
        var typed = FuzzyMatcher.NormalizeForMatching(query);
        return services.Select(service => NamedByOneService(query, service, othersForEach)).OfType<string>().GroupBy(name => name, StringComparer.Ordinal)
            .Where(name => name.Count() * 2 >= services.Length)
            .OrderByDescending(name => name.Count()).ThenByDescending(name => name.Key == typed).ThenBy(name => name.Key, StringComparer.Ordinal)
            .FirstOrDefault()?.Key;
    }

    private static string? NamedByOneService(string query, IEnumerable<FoundName> songs, int othersForEach)
    {
        var typed = FuzzyMatcher.NormalizeForMatching(query);
        if (typed.Length == 0) return null;
        var found = songs.Select(song => song.Names).Distinct().ToArray();
        var name = WithoutThe(typed);
        return found.Where(song => WithoutThe(song.Artist) is var artist && (artist == name || artist.StartsWith(name + " ", StringComparison.Ordinal) ||
                name.Length >= LettersOfAnUnfinishedName && artist.StartsWith(name, StringComparison.Ordinal)))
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

    /// <inheritdoc cref="NamedArtist(string, IEnumerable{FoundName})"/>
    public static string? NamedArtist(string query, IEnumerable<Song> songs) => NamedArtist(query, songs.Select(Found));

    /// <summary>The artist whose name was typed, borne out by the songs found, or by the albums when no songs were asked for.</summary>
    /// <inheritdoc cref="NamedArtist(string, IEnumerable{FoundName})"/>
    public static string? NamedArtist(string query, IReadOnlyCollection<FoundName> songs, IEnumerable<FoundName> albums) => songs.Count > 0
        ? NamedArtist(query, songs) : ArtistNamedByAlbums(query, albums);

    internal static FoundName Found(Song song) => new(song.Title, song.Artist, song.AlbumArtist,
        Catalogues(song.SearchRoutes.Select(route => route.ProviderId).Append(song.ExternalProvider)));

    internal static FoundName Found(Album album) => new(album.Title, album.Artist, null, Catalogues([album.ExternalProvider]));

    // Two sources that read one service's catalogue are one voice.
    internal static string[] Catalogues(IEnumerable<string?> providers) => providers.Where(provider => !string.IsNullOrWhiteSpace(provider))
        .Select(provider => Core.Matching.ServiceCatalog.Of(provider!)).Distinct(StringComparer.Ordinal).ToArray();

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
