namespace allstarr.Models.Settings;

public class CacheSettings
{
    public int SearchResultsMinutes { get; set; } = 60;
    public int SearchFirstAnswerMilliseconds { get; set; } = 1200;
    public int SearchBudgetMilliseconds { get; set; } = 3500;
    /// <summary>How long an app's search waits for music services once the library has answered.</summary>
    public int SearchAppWaitMilliseconds { get; set; } = 300;
    public int SearchBackgroundSeconds { get; set; } = 30;
    public int SearchFailureCooldownSeconds { get; set; } = 300;
    public int PlaylistImagesHours { get; set; } = 168;
    public int LyricsDays { get; set; } = 14;
    public int GenreDays { get; set; } = 30;
    public int MetadataDays { get; set; } = 7;
    public int OdesliLookupDays { get; set; } = 60;
    public int ProxyImagesDays { get; set; } = 14;
    public int TranscodeCacheMinutes { get; set; } = 60;

    public string MediaDirectory { get; set; } = "/app/data/cache/media";
    public int MediaMaximumMegabytes { get; set; } = 512;
    public int MediaMaximumEntryMegabytes { get; set; } = 16;
    public int MediaCleanupFileLimit { get; set; } = 10_000;
    public int MediaCleanupMinutes { get; set; } = 15;
    public Dictionary<string, int> CategoryMaximumEntries { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> CategoryMaximumMegabytes { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> CategoryEnabled { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan SearchResultsTTL => TimeSpan.FromMinutes(Math.Clamp(SearchResultsMinutes, 1, 1440));
    public TimeSpan SearchBudget => TimeSpan.FromMilliseconds(Math.Clamp(SearchBudgetMilliseconds, 100, 30000));
    public TimeSpan SearchAppWait => TimeSpan.FromMilliseconds(Math.Clamp(SearchAppWaitMilliseconds, 0, 30000));
    /// <summary>
    /// How long, at most, an app's search keeps waiting for the first music service with results when the library has no
    /// full page and no service has answered within <see cref="SearchAppWait"/>: finding what the listener doesn't own is
    /// what search is for, so a cold first search isn't answered from the library alone. As long as the search budget's
    /// default: a cold service often takes two to three and a half seconds for its first answer.
    /// </summary>
    public static readonly TimeSpan SearchAppColdWait = TimeSpan.FromMilliseconds(3500);
    /// <summary>
    /// How much longer an app's search waits when the services that have answered had other songs than the one typed: most
    /// services answer within a second. A misspelled search, which fits nothing, takes this much longer too.
    /// </summary>
    public static readonly TimeSpan SearchAppFitWait = TimeSpan.FromMilliseconds(600);
    public TimeSpan SearchFirstAnswer => TimeSpan.FromMilliseconds(Math.Clamp(SearchFirstAnswerMilliseconds, 100, 30000));
    public TimeSpan SearchBackgroundWindow => TimeSpan.FromSeconds(Math.Clamp(SearchBackgroundSeconds, 1, 120));
    public TimeSpan SearchFailureCooldown => TimeSpan.FromSeconds(Math.Clamp(SearchFailureCooldownSeconds, 1, 3600));
    public TimeSpan PlaylistImagesTTL => TimeSpan.FromHours(Math.Clamp(PlaylistImagesHours, 1, 8760));
    public TimeSpan LyricsTTL => TimeSpan.FromDays(Math.Clamp(LyricsDays, 1, 3650));
    public TimeSpan GenreTTL => TimeSpan.FromDays(Math.Clamp(GenreDays, 1, 3650));
    public TimeSpan MetadataTTL => TimeSpan.FromDays(Math.Clamp(MetadataDays, 1, 3650));
    public TimeSpan OdesliLookupTTL => TimeSpan.FromDays(Math.Clamp(OdesliLookupDays, 1, 3650));
    public TimeSpan ProxyImagesTTL => TimeSpan.FromDays(Math.Clamp(ProxyImagesDays, 1, 3650));
    public TimeSpan TranscodeCacheTTL => TimeSpan.FromMinutes(Math.Clamp(TranscodeCacheMinutes, 1, 10080));
}
