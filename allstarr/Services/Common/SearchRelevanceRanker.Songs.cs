using allstarr.Models.Domain;

namespace allstarr.Services.Common;

public static partial class SearchRelevanceRanker
{
    /// <inheritdoc cref="Fits(string, string, string?, string?)"/>
    public static bool Fits(string query, Song song) => song.AlternateTitles.Prepend(song.Title)
        .Any(title => !string.IsNullOrWhiteSpace(title) && Fits(query, title, Credits(song), song.AlbumArtist));

    /// <summary>Everybody credited with the song, the main artist first.</summary>
    public static string Credits(Song song) => song.Artists.Count > 1 ? string.Join(", ", song.Artists) : song.Artist;

    /// <param name="guests">Who else is on it, as other services' copies of the song say.</param>
    public static double ScoreSong(string query, Song song, bool hasKnownDurationVersion = false, IEnumerable<string>? guests = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ScoreSong(query, song.Title, song.Artist, song.Album, song.AlbumArtist,
            song.PreciseDuration?.TotalSeconds ?? song.Duration,
            song.CanonicalRecordingId is { } recording && recording != Guid.Empty ||
            song.Isrc?.Count(char.IsLetterOrDigit) == 12, hasKnownDurationVersion,
            song.IsLocal ? null : song.AlternateTitles, song.Artists.Skip(1).Concat(guests ?? []), cancellationToken);
    }
}
