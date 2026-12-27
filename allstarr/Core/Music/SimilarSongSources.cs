using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.Deezer;
using allstarr.Models.Settings;
using allstarr.Services.Common;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Music;

/// <summary>
/// One chain's answer. <see cref="Source"/> names the source whose suggestions these are, or the first of them ("Last.fm",
/// "ListenBrainz", "Deezer"), <see cref="Outcome"/> lists what each source tried said, and <see cref="Error"/> is set only when Last.fm
/// failed for a reason other than the Pro-only refusal and no later source had anything.
/// </summary>
public sealed record SimilarSongsAnswer(IReadOnlyList<SimilarTrackSuggestion> Suggestions, string? Source, string Outcome,
    ProviderError? Error = null);

/// <summary>
/// The one owner of name-only song suggestions: similar songs for radio, autoplay and mixes, and the tag charts
/// behind mood and daily mixes. Sources are asked in order until one answers: Last.fm while its key may read
/// (since December 2026 only keys of Last.fm Pro owners can), then ListenBrainz's public data, then Deezer's public
/// catalog, which needs no account. Callers resolve suggestions to playable songs themselves.
/// </summary>
public sealed class SimilarSongSources(
    LastFmSimilarTracks? lastFm = null,
    ListenBrainzSimilarTracks? listenBrainz = null,
    DeezerPublicCatalog? deezer = null,
    SharedTagSources? lastFmTags = null,
    SimilarSourceStatus? status = null,
    IOptions<PlaybackSettings>? playback = null)
{
    // Each fallback source gets a share of the caller's budget so a slow one cannot starve the next.
    private static readonly TimeSpan SourceBudget = TimeSpan.FromSeconds(3);
    // A source that knows only a song or two for a seed doesn't make a mix, so the next one adds to it.
    private const int Enough = 5;
    private readonly PlaybackSettings _playback = playback?.Value ?? new();
    private readonly SimilarSourceStatus _status = status ?? new();

    public SimilarSourceStatus Status => _status;

    /// <summary>Whether any similar-song source is wired in, so callers do not spend a read allowance on an empty chain.</summary>
    public bool HasSimilarSources => lastFm != null || listenBrainz != null || deezer != null;

    public async Task<SimilarSongsAnswer> FindAsync(ProtocolExecutionContext context, string artist, string title,
        string? publicId, int limit, CancellationToken token)
    {
        var outcomes = new List<string>();
        ProviderError? lastFmError = null;
        var found = new List<SimilarTrackSuggestion>();
        string? first = null;
        if (lastFm != null)
        {
            var answer = await lastFm.FindWithOutcomeAsync(context, artist, title, limit, token);
            outcomes.Add(answer.Outcome);
            RecordLastFm(answer.Outcome, answer.Suggestions.Count, answer.Error);
            if (Add("Last.fm", answer.Suggestions)) return Answer();
            if (answer.Error is { } error && error.Code != ProviderError.LastFmProRequiredCode) lastFmError = error;
        }
        if (listenBrainz != null && !string.IsNullOrWhiteSpace(publicId))
        {
            // ListenBrainz's similar recordings can be slow; with Deezer still to ask, it gets half of what the caller has
            // left, so a radio with a few seconds to answer still hears from Deezer.
            var budget = deezer != null && _playback.DeezerSimilarEnabled ? Share(context, 2) : SourceBudget;
            var (suggestions, state) = await WithinBudgetAsync(c => listenBrainz.FindWithStateAsync(context, publicId, limit, c), token, budget);
            outcomes.Add("listenbrainz: " + state);
            Record(SimilarSourceStatus.ListenBrainz, state, suggestions.Count);
            if (Add("ListenBrainz", suggestions)) return Answer();
        }
        if (deezer != null)
        {
            var (suggestions, state) = await WithinBudgetAsync(c => DeezerSimilarAsync(artist, title, limit, c), token);
            outcomes.Add("deezer: " + state);
            Record(SimilarSourceStatus.Deezer, state, suggestions.Count);
            Add("Deezer", suggestions);
        }
        return found.Count > 0 ? Answer() : new([], null, outcomes.Count == 0 ? "lastfm: unavailable" : Join(outcomes), lastFmError);

        bool Add(string source, IReadOnlyList<SimilarTrackSuggestion> suggestions)
        {
            if (suggestions.Count > 0) first ??= source;
            found.AddRange(suggestions);
            return found.Count >= Math.Min(Enough, limit);
        }

        SimilarSongsAnswer Answer() => new(found.Distinct().Take(limit).ToArray(), first, Join(outcomes));
    }

    /// <summary>Whether any tag chart source could answer without sending a read that is sure to be refused.</summary>
    public async Task<bool> CanReadTagChartsAsync(ProtocolExecutionContext? context, CancellationToken token) =>
        listenBrainz?.Enabled == true || deezer != null && _playback.DeezerSimilarEnabled ||
        lastFmTags != null && await lastFmTags.HasTagChartKeyAsync(context, token);

    /// <summary>Songs a source files under a style or mood tag, in the source's order.</summary>
    public async Task<SimilarSongsAnswer> TagTracksAsync(ProtocolExecutionContext? context, string tag, CancellationToken token)
    {
        var outcomes = new List<string>();
        if (lastFmTags != null)
        {
            if (await lastFmTags.HasTagChartKeyAsync(context, token))
            {
                IReadOnlyList<SimilarTrackSuggestion> chart;
                string state;
                try
                {
                    chart = await lastFmTags.TagTopTracksAsync(tag, token, context);
                    // The shared tag source keeps the refusal itself; a refused key reads as no usable key next time.
                    state = chart.Count > 0 ? "ok" : await lastFmTags.HasTagChartKeyAsync(context, token) ? "empty" : "pro-required";
                }
                catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    chart = [];
                    state = error is OperationCanceledException ? "timeout" : "unavailable";
                }
                outcomes.Add("lastfm: " + state);
                Record(SimilarSourceStatus.LastFm, state == "pro-required" ? "refused" : state, chart.Count,
                    state == "pro-required" ? ProviderError.LastFmProRequired().SafeMessage : null);
                if (chart.Count > 0) return new(chart, "Last.fm", Join(outcomes));
            }
            else outcomes.Add("lastfm: no-usable-key");
        }
        if (listenBrainz != null)
        {
            var (suggestions, state) = await WithinBudgetAsync(c => listenBrainz.TagTracksAsync(context, tag, c), token);
            outcomes.Add("listenbrainz: " + state);
            Record(SimilarSourceStatus.ListenBrainz, state, suggestions.Count);
            if (suggestions.Count > 0) return new(suggestions, "ListenBrainz", Join(outcomes));
        }
        if (deezer != null)
        {
            var (suggestions, state) = await WithinBudgetAsync(c => DeezerTagAsync(tag, c), token);
            outcomes.Add("deezer: " + state);
            Record(SimilarSourceStatus.Deezer, state, suggestions.Count);
            if (suggestions.Count > 0) return new(suggestions, "Deezer", Join(outcomes));
        }
        return new([], null, outcomes.Count == 0 ? "no tag chart source" : Join(outcomes));
    }

    /// <summary>
    /// Deezer's artist radio for the seed's artist. Songs by other artists come first, keeping Deezer's order, so a
    /// radio is not only the seed artist's catalog; the seed song itself is left out.
    /// </summary>
    private async Task<(IReadOnlyList<SimilarTrackSuggestion>, string)> DeezerSimilarAsync(string artist, string title, int limit,
        CancellationToken token)
    {
        if (!_playback.DeezerSimilarEnabled) return ([], "disabled");
        artist = MusicLyrics.StripPresentationLabels(artist);
        title = MusicLyrics.StripPresentationLabels(title);
        if (string.IsNullOrWhiteSpace(artist)) return ([], "invalid-seed");
        var state = "no-artist";
        foreach (var name in FuzzyMatcher.ArtistLookupNames(artist))
        {
            if (await deezer!.FindArtistIdAsync(name, token) is not { } id) continue;
            // Deezer keeps an empty page for some pairs of artists; the first of them still has a radio.
            state = "empty";
            var seedArtist = FuzzyMatcher.NormalizeForMatching(name);
            var seedTitle = FuzzyMatcher.NormalizeForMatching(title);
            var radio = (await deezer.ArtistRadioAsync(id, token))
                .Where(track => !(FuzzyMatcher.NormalizeForMatching(track.Artist) == seedArtist && FuzzyMatcher.NormalizeForMatching(track.Title) == seedTitle))
                .Select((track, index) => (track, index))
                .OrderBy(item => FuzzyMatcher.NormalizeForMatching(item.track.Artist) == seedArtist ? 1 : 0).ThenBy(item => item.index)
                .Select(item => item.track.Suggestion).Take(Math.Clamp(limit, 1, 50)).ToArray();
            if (radio.Length > 0) return (radio, "ok");
        }
        return ([], state);
    }

    /// <summary>
    /// A Deezer genre's chart when the tag names one of Deezer's genres ("rock", "hip hop"), otherwise the songs of the
    /// first public playlist named for the tag, which covers moods such as "chill".
    /// </summary>
    private async Task<(IReadOnlyList<SimilarTrackSuggestion>, string)> DeezerTagAsync(string tag, CancellationToken token)
    {
        if (!_playback.DeezerSimilarEnabled) return ([], "disabled");
        var wanted = FuzzyMatcher.NormalizeForMatching(tag);
        if (wanted.Length == 0) return ([], "invalid-seed");
        var genre = (await deezer!.GenresAsync(token)).FirstOrDefault(item => item.Id != 0 && item.Name.Split('/', '&')
            .Select(FuzzyMatcher.NormalizeForMatching).Prepend(FuzzyMatcher.NormalizeForMatching(item.Name)).Contains(wanted));
        IReadOnlyList<DeezerPublicTrack> tracks = [];
        if (genre.Name != null) tracks = await deezer.ChartTracksAsync(genre.Id, token);
        if (tracks.Count == 0 && (await deezer.SearchPlaylistsAsync(tag, token))
                .FirstOrDefault(item => item.TrackCount > 0 && FuzzyMatcher.NormalizeForMatching(item.Title).Contains(wanted, StringComparison.Ordinal)) is { } playlist)
            tracks = (await deezer.PlaylistAsync(playlist.Id, token))?.Tracks ?? [];
        var result = tracks.Select(track => track.Suggestion).Take(100).ToArray();
        return (result, result.Length > 0 ? "ok" : "empty");
    }

    // A source's share of the time the caller has left, never more than one source's budget.
    private static TimeSpan Share(ProtocolExecutionContext context, int sources)
    {
        var share = (context.Deadline - DateTimeOffset.UtcNow) / sources;
        return share > TimeSpan.Zero && share < SourceBudget ? share : SourceBudget;
    }

    private static async Task<(IReadOnlyList<SimilarTrackSuggestion>, string)> WithinBudgetAsync(
        Func<CancellationToken, Task<(IReadOnlyList<SimilarTrackSuggestion>, string)>> read, CancellationToken token,
        TimeSpan? within = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(within ?? SourceBudget);
        try { return await read(budget.Token); }
        catch (PublicSourceException error) { return ([], error.State); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ([], "timeout"); }
        catch (Exception error) when (error is not OperationCanceledException) { return ([], "unavailable"); }
    }

    private void RecordLastFm(string outcome, int count, ProviderError? error)
    {
        var state = outcome.StartsWith("lastfm: ", StringComparison.Ordinal) ? outcome[8..] : outcome;
        if (state is "no-listener" or "invalid-seed") return;
        Record(SimilarSourceStatus.LastFm, error?.Code == ProviderError.LastFmProRequiredCode ? "refused" : state switch
        {
            "no-account" or "no-key" => "not-set-up",
            "disabled" => "disabled",
            _ when count > 0 => "ok",
            _ => state
        }, count, error?.SafeMessage);
    }

    private void Record(string source, string state, int count, string? detail = null)
    {
        // A seed without a recording id says nothing about whether the source works.
        if (state is "invalid-seed" or "no-recording-id" or "no-artist") return;
        _status.Record(source, count > 0 ? "ok" : state, detail);
    }

    /// <summary>The artists of Deezer's overall chart in chart order: seeds for a listener with no history and no picks.</summary>
    public async Task<IReadOnlyList<string>> ChartArtistsAsync(int count, CancellationToken token)
    {
        if (deezer == null || !_playback.DeezerSimilarEnabled) return [];
        var (tracks, state) = await WithinBudgetAsync(async c =>
        {
            var chart = (await deezer.ChartTracksAsync(0, c)).Select(track => track.Suggestion).ToArray();
            return ((IReadOnlyList<SimilarTrackSuggestion>)chart, chart.Length > 0 ? "ok" : "empty");
        }, token);
        Record(SimilarSourceStatus.Deezer, state, tracks.Count);
        return tracks.Select(track => track.Artist).Distinct(StringComparer.OrdinalIgnoreCase).Take(count).ToArray();
    }

    private static string Join(IEnumerable<string> outcomes) => string.Join("; ", outcomes);
}
