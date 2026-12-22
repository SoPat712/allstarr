using allstarr.Core.Capabilities;

namespace allstarr.Core.Music;

public sealed record PlaybackStartCandidate(int Index, ProviderMediaFormat? Media, TimeSpan? MedianStart,
    bool IsCached = false, ProviderMediaFormat? AvailableMedia = null);

public static class PlaybackStartPolicy
{
    private static readonly TimeSpan LosslessPatience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long, from the start of a play, a source of lower quality than the one it races waits before it starts: a
    /// fast lower-quality copy beats a dead or very slow better one, but not one that is merely a little slower.
    /// </summary>
    public static TimeSpan LowerQualityPatience => LosslessPatience;

    public static TimeSpan HedgeDelay(string? mode) => TimeSpan.FromSeconds(mode == "BestQuality" ? 6 : 2);

    public static bool ShouldHedge(string? mode, ProviderMediaFormat? current, PlaybackStartCandidate next) =>
        CompareQuality(next.Media, current) >= 0 || CompareQuality(next.AvailableMedia, next.Media) > 0 ||
        (next.IsCached ? mode == "FastStart" : !IsLimitedLossy(next.Media));

    /// <summary>
    /// Waits longer before racing a source known to be lossy, so it can't beat a slower lossless start. A start already
    /// known to be lossy itself has no lossless copy to protect, so it is raced after the usual delay.
    /// </summary>
    public static TimeSpan HedgeDelay(string? mode, ProviderAudioQuality quality, ProviderMediaFormat? next,
        ProviderMediaFormat? current = null) =>
        mode != "FastStart" && quality >= ProviderAudioQuality.Lossless && next != null && !IsLossless(next) &&
        (current == null || IsLossless(current))
            ? LosslessPatience : HedgeDelay(mode);

    public static IReadOnlyList<int> Order(string? mode, IReadOnlyList<PlaybackStartCandidate> candidates)
    {
        if (candidates.Count == 0) return [];
        candidates = candidates.Select(item => mode != "FastStart" && item.IsCached && CompareQuality(item.AvailableMedia, item.Media) > 0
            ? item with { Media = item.AvailableMedia, IsCached = false } : item).ToArray();
        var quality = candidates.OrderByDescending(item => item.Media, Comparer<ProviderMediaFormat?>.Create(CompareQuality)).ToArray();
        var cached = quality.FirstOrDefault(item => item.IsCached);
        // Among sources of the same top quality, the one that has been starting soonest goes first. The listener's
        // order decides only between sources that have not been timed: otherwise a slower source that happens to be
        // listed first is started, raced and beaten on every song.
        var best = quality.TakeWhile(item => CompareQuality(item.Media, quality[0].Media) == 0)
            .OrderBy(item => item.IsCached ? TimeSpan.Zero : item.MedianStart ?? TimeSpan.MaxValue).First();
        var starts = mode == "FastStart" ? candidates.ToArray() : candidates.Where(item => (!item.IsCached && (!IsLimitedLossy(item.Media) || IsLimitedLossy(best.Media))) ||
            CompareQuality(item.Media, best.Media) >= 0).ToArray();
        var fastest = (mode == "FastStart" ? [] : starts.Where(item => IsLossless(item.Media)))
            .OrderBy(item => item.IsCached ? TimeSpan.Zero : item.MedianStart ?? TimeSpan.MaxValue)
            .FirstOrDefault() ?? starts.OrderBy(item => item.IsCached ? TimeSpan.Zero : item.MedianStart ?? TimeSpan.MaxValue)
            .ThenByDescending(item => item.Media, Comparer<ProviderMediaFormat?>.Create(CompareQuality)).First();
        var selected = mode == "BestQuality" || mode != "FastStart" && best.MedianStart <= TimeSpan.FromSeconds(3) ? best : fastest;
        if (cached != null && (mode == "FastStart" || CompareQuality(cached.Media, best.Media) >= 0)) selected = cached;
        return new[] { selected.Index }.Concat(candidates.Where(item => item.Index != selected.Index)
            .OrderBy(item => item.Media != null && !IsLossless(item.Media))
            .ThenBy(item => IsLimitedLossy(item.Media))
            .ThenBy(item => item.IsCached ? TimeSpan.Zero : item.MedianStart ?? TimeSpan.MaxValue)
            .Select(item => item.Index)).ToArray();
    }

    public static bool IsLossless(ProviderMediaFormat? media) => media?.Codec is "flac" or "alac" or "wav" ||
        media?.Codec.StartsWith("pcm", StringComparison.Ordinal) == true;

    public static int CompareQuality(ProviderMediaFormat? left, ProviderMediaFormat? right) =>
        Quality(left).CompareTo(Quality(right));

    public static bool IsLimitedLossy(ProviderMediaFormat? media) =>
        media != null && !IsLossless(media) && media.Bitrate is > 0 and <= 160000;

    private static (bool Lossless, int Detail, int Rate) Quality(ProviderMediaFormat? media) =>
        IsLossless(media) ? (true, media?.BitDepth ?? 0, media?.SampleRate ?? 0)
            : (false, media?.Bitrate ?? 0, media?.SampleRate ?? 0);
}
