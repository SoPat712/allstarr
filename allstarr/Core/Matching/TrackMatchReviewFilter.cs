using allstarr.Core.Storage;

namespace allstarr.Core.Matching;

/// <summary>Which rows a Matches filter or search lists.</summary>
internal static class TrackMatchReviewFilter
{
    public static bool IsSupported(string? state) =>
        string.IsNullOrWhiteSpace(state) ||
        state.Equals("attention", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("needs", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("matched", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("history", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("automatic", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("manual_matches", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("manual_rejections", StringComparison.OrdinalIgnoreCase) ||
        Enum.TryParse<TrackMatchState>(state, true, out _);

    public static bool Includes(TrackMatchReviewRow row, string? state, bool playlistSearch = false)
    {
        // Playlist search counts automatic rejections as rejected too, not only manual ones.
        if (playlistSearch && string.Equals(state, "manual_rejections", StringComparison.OrdinalIgnoreCase))
            return row.State == TrackMatchState.Rejected || row.HasManualRejection;
        return state?.ToLowerInvariant() switch
        {
            "manual_matches" => row.HasManualMatch,
            "manual_rejections" => row.HasManualRejection,
            "automatic" => IsAutomatic(row.State, row.HasManualMatch, row.HasManualRejection),
            _ => MatchesState(row.State, state)
        };
    }

    public static bool IsPlaylistName(string term, IReadOnlyDictionary<string, string[]> playlists) =>
        term.Length > 0 && playlists.Values.Any(names => names.Any(name => name.Contains(term, StringComparison.OrdinalIgnoreCase)));

    public static bool MatchesSearch(TrackMatchReviewRow row, string term)
    {
        var folded = SearchFold(term);
        return SearchFold(row.Title).Contains(folded, StringComparison.Ordinal)
            || SearchFold(row.Artist).Contains(folded, StringComparison.Ordinal)
            || SearchFold(row.Album).Contains(folded, StringComparison.Ordinal)
            || SearchFold(row.ProviderId).Contains(folded, StringComparison.Ordinal)
            || row.PlaylistNames.Any(name => SearchFold(name).Contains(folded, StringComparison.Ordinal));
    }

    private static string SearchFold(string? value) =>
        (value ?? "").Trim().Replace('\u2019', '\'').ToLowerInvariant();

    internal static bool MatchesState(TrackMatchState state, string? filter) =>
        string.IsNullOrWhiteSpace(filter) ||
        (filter.Equals("attention", StringComparison.OrdinalIgnoreCase) && state is
            TrackMatchState.Suggested or TrackMatchState.Ambiguous) ||
        (filter.Equals("needs", StringComparison.OrdinalIgnoreCase) && state is
            TrackMatchState.Suggested or TrackMatchState.Ambiguous or TrackMatchState.Unresolved) ||
        (filter.Equals("matched", StringComparison.OrdinalIgnoreCase) && state is TrackMatchState.Accepted or TrackMatchState.Pinned) ||
        (filter.Equals("history", StringComparison.OrdinalIgnoreCase) && state is
            TrackMatchState.Accepted or TrackMatchState.Pinned or TrackMatchState.Rejected) ||
        state.ToString().Equals(filter, StringComparison.OrdinalIgnoreCase);

    // A song accepted without a score is the very song from the playlist, so it is as sure as a match gets.
    public static double Sureness(TrackMatchReviewRow row) =>
        row.Confidence ?? (row.State == TrackMatchState.Accepted && !row.HasManualMatch ? 1 : -1);

    public static bool IsAutomatic(TrackMatchState state, bool hasManualMatch, bool hasManualRejection) =>
        state == TrackMatchState.Accepted && !hasManualMatch && !hasManualRejection;
}
