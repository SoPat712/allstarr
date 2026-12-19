using allstarr.Core.Caching;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

// When listeners find the lyrics they were shown wrong and pick another version, the source they pick got that song
// right. A source the household picks often gets a small lift for every song: at most 0.04, in proportion to its
// share of all active picks, and only once it has been picked a few times, so one pick can't swing anything.
public sealed class LyricsPickShares
{
    internal const double MaximumBonus = 0.04;
    internal const int MinimumPicks = 3;
    internal const string Reason = "picked_by_listeners";

    public static LyricsPickShares None { get; } = new(new Dictionary<string, double>(StringComparer.Ordinal));

    private readonly IReadOnlyDictionary<string, double> bonuses;

    private LyricsPickShares(IReadOnlyDictionary<string, double> bonuses) => this.bonuses = bonuses;

    // Takes the source of every active pick (a version id such as "lrclib:abc" counts for its source).
    internal static LyricsPickShares From(IEnumerable<string> pickedSourceIds)
    {
        var counts = pickedSourceIds.Where(id => !string.IsNullOrWhiteSpace(id)).GroupBy(LyricsVersions.ProviderId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var total = counts.Values.Sum();
        var bonuses = counts.Where(pair => pair.Value >= MinimumPicks)
            .ToDictionary(pair => pair.Key, pair => Math.Round(MaximumBonus * pair.Value / total, 4), StringComparer.Ordinal);
        return bonuses.Count == 0 ? None : new(bonuses);
    }

    internal double Bonus(string? sourceId) =>
        sourceId != null && bonuses.TryGetValue(LyricsVersions.ProviderId(sourceId), out var bonus) ? bonus : 0;

    internal LyricsScore? Apply(LyricsScore? score, string? sourceId) => LyricsQuality.WithPickBonus(score, Bonus(sourceId));
}

// The household's pick shares, read at most every few minutes so ranking never queries per version.
public sealed class LyricsSourcePicks(IDbContextFactory<AllstarrDbContext> factory, RecentValues recent, ILogger<LyricsSourcePicks> logger)
{
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);

    internal async Task<LyricsPickShares> GetAsync(CancellationToken token)
    {
        try { return await recent.GetAsync("lyrics:source-picks", FreshFor, LoadAsync, token); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Lyrics source picks are unavailable; ranking without them ({ErrorType})", error.GetType().Name);
            return LyricsPickShares.None;
        }
    }

    private async Task<LyricsPickShares> LoadAsync(CancellationToken token)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var picked = await db.RecordingLyricsChoices.AsNoTracking().Where(choice => choice.RevokedAt == null)
                .Select(choice => choice.SourceId).ToListAsync(token);
            return LyricsPickShares.From(picked);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Lyrics source picks could not be read ({ErrorType})", error.GetType().Name);
            return LyricsPickShares.None;
        }
    }
}
