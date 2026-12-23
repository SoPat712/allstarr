using allstarr.Models.Domain;

namespace allstarr.Services.Common;

public static partial class SearchRelevanceRanker
{
    /// <inheritdoc cref="Fits(string, string, string?, string?)"/>
    public static bool Fits(string query, Song song) => song.AlternateTitles.Prepend(song.Title)
        .Any(title => !string.IsNullOrWhiteSpace(title) && Fits(query, title, song.Artist, song.AlbumArtist));

    public static double ScoreSong(string query, Song song, bool hasKnownDurationVersion = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ScoreSong(query, song.Title, song.Artist, song.Album, song.AlbumArtist,
            song.PreciseDuration?.TotalSeconds ?? song.Duration,
            song.CanonicalRecordingId is { } recording && recording != Guid.Empty ||
            song.Isrc?.Count(char.IsLetterOrDigit) == 12, hasKnownDurationVersion,
            song.IsLocal ? null : song.AlternateTitles, cancellationToken);
    }
}
