using System.Runtime.CompilerServices;
using allstarr.Core.Protocols;
using allstarr.Models.Lyrics;

namespace allstarr.Core.Music;

// Lyrics made for another edit can have the right length and still run seconds away from the music. Only the other
// sources can tell: about 3 in 100 songs had a version more than a second off while the rest agreed with each other.
internal static class LyricsTimingAgreement
{
    internal const string Reason = "timing_differs";
    private const int FewestSharedLines = 6;
    private const long Together = 400, Apart = 1000;
    private static readonly ConditionalWeakTable<LyricsInfo, Dictionary<(string Text, int Time), long>> KnownStarts = [];

    // Marks down each version most of the other sources contradict, and notes on the lyrics which ones they confirm.
    internal static IReadOnlyList<ProtocolLyricsCandidate> Compare(IReadOnlyList<ProtocolLyricsCandidate> candidates)
    {
        // One version for each source, since a source's versions can share a mistake.
        var fitting = candidates.Where(item => item.Lyrics != null && item.Assessment?.Reasons.Contains("duration_fits") == true)
            .GroupBy(item => LyricsVersions.ProviderId(item.SourceId), StringComparer.Ordinal)
            .ToDictionary(source => source.Key, source => source.MaxBy(item => item.Assessment)!.Lyrics!, StringComparer.Ordinal);
        if (fitting.Count < 3) return candidates;
        return candidates.Select(item =>
        {
            if (item.Lyrics == null || item.Assessment == null) return item;
            var provider = LyricsVersions.ProviderId(item.SourceId);
            var offsets = fitting.Where(other => other.Key != provider).Select(other => Offset(item.Lyrics, other.Value)).OfType<long>().Order().ToArray();
            if (offsets.Length < 2) return item;
            var middle = offsets[offsets.Length / 2];
            item.Lyrics.TimingConfirmed = IsMost(Near(offsets, 0) + 1);
            return Math.Abs(middle) >= Apart && IsMost(Near(offsets, middle)) ? item with { Assessment = item.Assessment.OutOfTime() } : item;

            bool IsMost(int versions) => versions * 2 > offsets.Length + 1;
        }).ToArray();
    }

    /// <summary>Whether these lyrics run at another time than ones the other sources confirmed.</summary>
    internal static bool Contradicts(LyricsInfo? lyrics, LyricsInfo? confirmed) =>
        lyrics != null && confirmed?.TimingConfirmed == true && Offset(lyrics, confirmed) is { } offset && Math.Abs(offset) >= Apart;

    private static int Near(long[] offsets, long around) => offsets.Count(offset => Math.Abs(offset - around) <= Together);

    // How much later the first version sings the lines both have. Nothing when they share too few lines, or when the
    // difference changes along the way, as it does between a studio and a live version.
    private static long? Offset(LyricsInfo first, LyricsInfo second)
    {
        var (starts, others) = (Starts(first), Starts(second));
        var offsets = starts.Where(line => others.ContainsKey(line.Key)).Select(line => line.Value - others[line.Key]).Order().ToArray();
        if (offsets.Length < FewestSharedLines) return null;
        var middle = offsets[offsets.Length / 2];
        return offsets.Count(offset => Math.Abs(offset - middle) <= Together) * 2 > offsets.Length ? middle : null;
    }

    private static Dictionary<(string Text, int Time), long> Starts(LyricsInfo lyrics) => KnownStarts.GetValue(lyrics, static lyrics =>
    {
        var starts = new Dictionary<(string, int), long>();
        var times = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in RichLyricsMapper.Map(lyrics)?.Lines ?? [])
        {
            if (line.StartMs is not { } start) continue;
            var text = string.Concat(line.Text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
            if (text.Length < 6) continue;
            // A chorus comes back, so its second time is compared with the other version's second time.
            var time = times[text] = times.GetValueOrDefault(text) + 1;
            starts[(text, time)] = start;
        }
        return starts;
    });
}
