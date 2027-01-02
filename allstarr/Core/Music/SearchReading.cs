using allstarr.Core.Matching;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// What the services make of a search between them, so every list of one search is scored and arranged the same way.
/// </summary>
/// <param name="Spelling">The search as the services corrected it, or null when it was spelt right.</param>
/// <param name="Artist">The artist whose name was typed, or null.</param>
/// <param name="AlbumMeant">Most services put somebody else's album of that name first, so albums don't favour the artist.</param>
internal sealed record SearchReading(string Query, string? Spelling = null, string? Artist = null, bool AlbumMeant = false)
{
    internal SearchVotes Songs { get; init; } = new();
    internal SearchVotes Albums { get; init; } = new();
    internal SearchVotes Artists { get; init; } = new();

    /// <summary>What was typed and what it was corrected to. A row counts for the one it fits better.</summary>
    internal string[] Texts { get; } = Spelling == null ? [Query] : [Query, Spelling];

    internal double Score(Song song, bool hasKnownDurationVersion) => SearchRelevanceRanker.ForNamedArtist(
        Texts.Max(text => SearchRelevanceRanker.ScoreSong(text, song, hasKnownDurationVersion)), Artist, SearchRelevanceRanker.Credits(song), song.AlbumArtist);

    /// <summary>How well a service's song fits with what the other services say of it, and whether they agree on it.</summary>
    /// <param name="behind">An upload of a song that the library or a regular service has too.</param>
    internal (double Score, bool Agreed) Weigh(Song song, string key, bool hasKnownDurationVersion, bool behind)
    {
        var score = Score(song, hasKnownDurationVersion);
        if (behind) return (SearchResultOrder.BehindTheRelease(score), false);
        var agreed = Songs.Agreed(key);
        return (agreed ? Meant(score, song.Title, SearchRelevanceRanker.Credits(song), song.AlbumArtist) : score, agreed);
    }

    /// <summary>
    /// The score of a song the services agree on, or one of the library: when it is called just what was typed, it was meant.
    /// "midnight city" is M83's song, not one about a city by The Midnight.
    /// </summary>
    internal double Meant(double score, string title, string? artist, string? albumArtist) =>
        Artist == null && score >= 100 && Texts.Any(text => text.Trim().Contains(' ') && SearchRelevanceRanker.IsTitled(text, title, artist, albumArtist))
            ? SearchRelevanceRanker.Best : score;

    internal double Score(Album album) => SearchRelevanceRanker.ForNamedArtist(
        Texts.Max(text => SearchRelevanceRanker.ScoreAlbum(text, album)), AlbumMeant ? null : Artist, album.Artist, null);

    internal double Score(Artist artist) => Texts.Max(text => SearchRelevanceRanker.ScoreArtist(text, artist.Name));

    /// <summary>The reading of a search no service answered, or whose services' own answers weren't kept, from the rows found.</summary>
    internal static SearchReading Of(string query, IReadOnlyCollection<SearchRelevanceRanker.FoundName> songs,
        IReadOnlyCollection<SearchRelevanceRanker.FoundName> albums) => new(query, null, SearchRelevanceRanker.NamedArtist(query, songs, albums),
            SearchRelevanceRanker.AlbumMeant(query, albums));
}

/// <summary>Reads a search from the services' answers as they come in.</summary>
internal sealed class SearchReader(string query)
{
    private readonly SearchVotes songs = new(), albums = new(), artists = new();
    private readonly List<(string Catalogue, SearchListing Listing)> answers = [];
    private SearchReading? reading;

    internal bool Empty => answers.Count == 0;

    internal void Add(string provider, SearchListing listing)
    {
        var catalogue = ServiceCatalog.Of(provider);
        answers.Add((catalogue, listing));
        songs.Add(catalogue, listing.SongKeys);
        albums.Add(catalogue, listing.AlbumKeys);
        artists.Add(catalogue, listing.ArtistKeys);
        reading = null;
    }

    internal SearchReading Read()
    {
        if (reading != null) return reading;
        var spelling = SearchSpelling.Agreed(query, answers.Select(answer => (answer.Catalogue, answer.Listing.TopNames)));
        var (songNames, albumNames) = (answers.SelectMany(answer => answer.Listing.Songs).ToArray(), answers.SelectMany(answer => answer.Listing.Albums).ToArray());
        string? Named(string text) => SearchRelevanceRanker.NamedArtist(text, songNames, albumNames);
        return reading = new(query, spelling, (spelling == null ? null : Named(spelling)) ?? Named(query), SearchRelevanceRanker.AlbumMeant(spelling ?? query, albumNames))
        { Songs = songs, Albums = albums, Artists = artists };
    }
}
