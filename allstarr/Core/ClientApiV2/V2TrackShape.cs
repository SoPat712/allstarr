namespace allstarr.Core.ClientApiV2;

/// <summary>
/// The last step of building a track: whatever a service, a stored snapshot or the media server left out, every field
/// the contract promises is present with its type. Lists are never null, every named reference has a name, nested
/// objects are complete or absent, and a song with no title at all is not a track.
/// </summary>
internal static class V2TrackShape
{
    private static readonly IReadOnlyDictionary<string, string> NoIds = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The track with every required field filled in, or null when it has no title to show.</summary>
    internal static V2Track? Complete(V2Track track)
    {
        if (Text(track.Title) == null || Text(track.Id) == null) return null;
        var album = track.Album is { } shown && Text(shown.Name) != null ? shown with { Provider = Provider(shown.Provider) } : null;
        return track with
        {
            Aliases = Aliases(track.Aliases),
            ExternalIds = ExternalIds(track.ExternalIds),
            Provider = Provider(track.Provider),
            Artists = Refs(track.Artists),
            AlbumArtists = Refs(track.AlbumArtists),
            Featuring = Refs(track.Featuring),
            Album = album,
            TrackGainDb = Finite(track.TrackGainDb),
            AlbumGainDb = Finite(track.AlbumGainDb),
            LastPlayedAt = Timestamp(track.LastPlayedAt),
            Keep = Keep(track.Keep),
            Match = Match(track.Match),
            Lyrics = Lyrics(track.Lyrics)
        };
    }

    internal static IReadOnlyList<string> Aliases(IReadOnlyList<string>? aliases) =>
        aliases == null ? [] : aliases.Any(string.IsNullOrWhiteSpace) ? aliases.Where(alias => !string.IsNullOrWhiteSpace(alias)).ToArray() : aliases;

    internal static IReadOnlyDictionary<string, string> ExternalIds(IReadOnlyDictionary<string, string>? ids) =>
        ids == null ? NoIds : ids.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            ? ids.Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : ids;

    /// <summary>A credit with only an id names no one a listener could read, so it is left out.</summary>
    internal static IReadOnlyList<V2Ref> Refs(IReadOnlyList<V2Ref>? refs) =>
        refs == null ? [] : refs.All(Named) ? refs : refs.Where(Named).ToArray();

    private static bool Named(V2Ref? reference) => reference != null && Text(reference.Name) != null;

    /// <summary>A provider without an id is no provider; one without a name is called by its id.</summary>
    internal static V2Provider? Provider(V2Provider? provider) =>
        provider == null || Text(provider.Id) is not { } id ? null
            : Text(provider.Name) != null ? provider : provider with { Name = id };

    internal static V2Keep Keep(V2Keep? keep) =>
        keep == null || Text(keep.State) == null ? new("none", null) : keep with { Progress = Finite(keep.Progress) };

    /// <summary>A match is told by its state; without one there is no match to show. Unsaid authority is automatic.</summary>
    internal static V2Match? Match(V2Match? match) =>
        match == null || Text(match.State) is not { } state ? null
            : new(state, Finite(match.Confidence) is { } confidence ? Math.Clamp(confidence, 0, 1) : null, Text(match.Authority) ?? "automatic");

    internal static V2LyricsAvailability Lyrics(V2LyricsAvailability? lyrics) => lyrics ?? new(false, null, null);

    /// <summary>In UTC; a time at or before 1970 is a missing value written as a date, so it is left out.</summary>
    internal static DateTimeOffset? Timestamp(DateTimeOffset? value) =>
        value is { } at && at > DateTimeOffset.UnixEpoch ? at.ToUniversalTime() : null;

    private static double? Finite(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
