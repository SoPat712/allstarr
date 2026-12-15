namespace allstarr.Core.Matching;

/// <summary>
/// The MusicBrainz artist id a media server or a service gives an artist. It names one act, so two artists that both
/// carry one are the same act when the ids agree and different acts when they do not, whatever their names.
/// </summary>
internal static class ArtistMusicBrainzIds
{
    private static readonly string[] Names = ["MusicBrainzArtist", "musicbrainz-artist", "musicbrainzartist", "musicbrainz"];

    /// <summary>The id among an artist's ids, or null when it has none or it is not a MusicBrainz id.</summary>
    internal static Guid? Of(IEnumerable<KeyValuePair<string, string>>? ids)
    {
        if (ids == null) return null;
        foreach (var (name, value) in ids)
            if (Names.Contains(name, StringComparer.OrdinalIgnoreCase) && Guid.TryParse(value?.Trim(), out var id) && id != Guid.Empty)
                return id;
        return null;
    }

    /// <summary>True for the same act, false for different acts, and null when either side has no id to compare.</summary>
    internal static bool? Same(Guid? first, Guid? second) => first is { } left && second is { } right ? left == right : null;
}
