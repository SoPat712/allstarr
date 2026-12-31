using allstarr.Models.Domain;
using allstarr.Models.Lyrics;

namespace allstarr.Core.Music;

internal sealed record LyricsScore(double Score, IReadOnlyList<string> Reasons, int LineCount = 0) : IComparable<LyricsScore>
{
    // The lines say who sings them, for more than one singer. Apps put a duet's voices on two sides.
    internal bool HasSecondVoice { get; init; }
    internal bool HasBackingVocals { get; init; }
    // The small lift a source gets when listeners often pick it (see LyricsPickShares). It only orders versions
    // against each other and is never stored with a payload's score.
    internal double PickBonus { get; init; }
    internal double Ranked => Score + PickBonus;

    // Below lyrics timed by line: those at least follow the music.
    internal LyricsScore OutOfTime() => Reasons.Contains(LyricsTimingAgreement.Reason) ? this
        : this with { Score = Math.Max(0, Score - 0.35), PickBonus = 0, Reasons = [.. Reasons, LyricsTimingAgreement.Reason] };

    // Orders versions of the same song's lyrics, the better one last.
    public int CompareTo(LyricsScore? other)
    {
        if (other == null) return 1;
        var order = Score.CompareTo(other.Score);
        if (order == 0) order = HasSecondVoice.CompareTo(other.HasSecondVoice);
        if (order == 0) order = HasBackingVocals.CompareTo(other.HasBackingVocals);
        if (order == 0) order = PickBonus.CompareTo(other.PickBonus);
        return order == 0 ? LineCount.CompareTo(other.LineCount) : order;
    }
}

internal static class LyricsQuality
{
    // Stored lyric checks remember this score by payload and song length, so read nothing else from the song.
    internal static LyricsScore? Evaluate(LyricsInfo? lyrics, Song song, long? recordingDurationMs = null)
    {
        if (lyrics == null || lyrics.SyncedLyrics == null && lyrics.PlainLyrics == null && !lyrics.Instrumental) return null;
        var clean = LyricsCleanup.Clean(lyrics);
        var rich = RichLyricsMapper.MapClean(clean);
        if (rich == null && !lyrics.Instrumental && !string.IsNullOrWhiteSpace(lyrics.SyncedLyrics) &&
            !LyricsCleanup.IsInstrumental(lyrics.SyncedLyrics) &&
            LyricsTiming.ReadLines(lyrics) is not { Count: > 0 } && MusicLyrics.ParseSyncedLines(lyrics.SyncedLyrics).Count == 0) return null;
        var lines = rich?.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).ToArray() ?? [];
        if (lines.Length == 0 || lines.All(line => LyricsCleanup.IsInstrumental(line.Text)))
            return new(0, ["instrumental", "non_empty_lines"], lines.Length);
        var wordTimed = rich!.Lines.Any(line => !LyricsCleanup.IsInstrumental(line.Text) && line.Words.Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .Select(word => word.StartMs).Distinct().Skip(1).Any()) ||
            (clean.TimedLines ?? []).SelectMany(line => line.VocalParts ?? [line]).Any(line => !LyricsCleanup.IsInstrumental(line.Text) &&
                line.Segments is { Count: 1 } && line.Segments.Any(segment =>
                    !string.IsNullOrWhiteSpace(segment.Text) && !segment.Text.Any(char.IsWhiteSpace) &&
                    segment.Duration is { } wordDuration && wordDuration > TimeSpan.Zero));
        var format = rich!.Format == "plain" ? "plain" : wordTimed ? "word" : "line";
        var score = BaseScore(format);
        var reasons = new List<string> { format switch { "word" => "synced_words", "line" => "synced_lines", _ => "plain_text" } };
        if (format != "plain" && Duration(song, recordingDurationMs) is { } duration)
        {
            // Mapper end times can be inferred from song length; only body timestamps measure coverage.
            var last = LastTimestamp(clean);
            var fits = last >= duration * 0.6 && last <= duration + Math.Max(2000, duration * 0.02);
            score += fits ? 0.1 : -0.25;
            reasons.Add(fits ? "duration_fits" : "duration_mismatch");
        }
        // A media server can hand back a word-timed line with the spaces between its words lost ("I'maworkingbitch").
        // Such a version is unreadable, so any version that reads properly comes before it. Scripts written without
        // spaces are left alone.
        var wordy = lines.Where(line => line.Words.Count(word => !string.IsNullOrWhiteSpace(word.Text)) >= 3 &&
            line.Text.Where(char.IsLetter).All(letter => letter < '\u0530')).ToArray();
        if (wordy.Length >= 3 && wordy.Count(line => line.Text.Length >= 10 && !line.Text.Any(char.IsWhiteSpace)) * 2 > wordy.Length)
        {
            score -= 0.6;
            reasons.Add("words_run_together");
        }
        var censored = lines.Count(line => line.Text.Any(char.IsLetter) &&
            System.Text.RegularExpressions.Regex.IsMatch(line.Text, @"\p{L}\*+|\*+\p{L}|\*{3,}"));
        if (censored > 0)
        {
            score -= 0.2 * censored / lines.Length;
            reasons.Add("censored_words");
        }
        reasons.Add("non_empty_lines");
        return new(Math.Clamp(score, 0, 1), reasons, lines.Length)
        {
            HasSecondVoice = lines.Select(line => line.Voice).OfType<string>().Distinct().Skip(1).Any(),
            HasBackingVocals = lines.Any(line => line.Part == "background")
        };
    }

    internal static bool Better(LyricsScore? candidate, LyricsScore? current) => candidate != null && candidate.CompareTo(current) > 0;

    // A version that is already marked down (out of time, run together, censored) or has no lyrics gets no lift, and
    // the lift stays below the smallest step between clean versions (0.05), so it never lifts a version past a better
    // format or a version whose timing fits.
    internal static LyricsScore? WithPickBonus(LyricsScore? score, double bonus) =>
        score == null || bonus <= 0 || score.PickBonus > 0 ||
        !score.Reasons.Any(reason => reason is "synced_words" or "synced_lines" or "plain_text") ||
        score.Reasons.Any(reason => reason is "duration_mismatch" or LyricsTimingAgreement.Reason or "words_run_together" or "censored_words")
            ? score
            : score with { PickBonus = Math.Min(bonus, LyricsPickShares.MaximumBonus), Reasons = [.. score.Reasons, LyricsPickShares.Reason] };

    internal static long? Duration(Song song, long? recordingDurationMs = null) =>
        recordingDurationMs is > 0 ? recordingDurationMs : song.PreciseDuration is { TotalMilliseconds: > 0 } precise
            ? (long)precise.TotalMilliseconds : song.Duration is > 0 ? song.Duration.Value * 1000L : null;

    internal static double Rank(string? format) => BaseScore(format);

    private static double BaseScore(string? format) => format switch { "word" => 0.9, "line" => 0.6, "plain" => 0.3, _ => 0 };

    internal static double Maximum(string sourceId, Song song, long? recordingDurationMs = null)
    {
        var format = sourceId switch { "genius" => "plain", "spotify" => "line", _ => "word" };
        return BaseScore(format) + (format != "plain" && Duration(song, recordingDurationMs) != null ? 0.1 : 0);
    }

    // The score is the best version's ranked score so far; the bonus is the lift this source would get from listener picks.
    internal static bool CanImprove(string sourceId, int rank, double score, int bestRank, Song song, long? recordingDurationMs = null,
        double bonus = 0)
    {
        var most = Maximum(sourceId, song, recordingDurationMs) + Math.Clamp(bonus, 0, LyricsPickShares.MaximumBonus);
        return most > score || most == score && rank < bestRank;
    }

    private static double LastTimestamp(LyricsInfo lyrics)
    {
        if (lyrics.TimingCoverageMilliseconds is { } coverage) return coverage;
        if (lyrics.TimedLines is { Count: > 0 })
            return lyrics.TimedLines.SelectMany(line => line.VocalParts ?? [line]).Select(line =>
                Math.Max((line.Start + (line.Duration ?? TimeSpan.Zero)).TotalMilliseconds,
                    (line.Segments ?? []).Select(segment => (segment.Start + (segment.Duration ?? TimeSpan.Zero)).TotalMilliseconds)
                        .DefaultIfEmpty(0).Max())).DefaultIfEmpty(0).Max();
        return MusicLyrics.ParseSyncedLines(lyrics.SyncedLyrics).Select(line =>
            Math.Max(line.StartMilliseconds, (line.Cues ?? []).Select(cue => cue.EndMilliseconds ?? cue.StartMilliseconds)
                .DefaultIfEmpty(0).Max())).DefaultIfEmpty(0).Max();
    }
}
