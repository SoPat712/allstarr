namespace allstarr.Core.Music;

public sealed record MixRecipe(string Version, string Sentence, string Inputs, string Filters, string Order,
    int Target, int ArtistLimit, string Cadence, string Shortfall, int WindowDays = 0, int FallbackDays = 0, int MinimumPlays = 0, int InactiveMonths = 0);
public sealed record MixRecipeEvidence(MixRecipe Recipe, int LivePlays, int ImportedPlays,
    DateTimeOffset? ListeningFrom, DateTimeOffset? ListeningTo, string? HistoricalWindow,
    int PrimaryPlays, int FallbackPlays, int Candidates, int Qualified, int Shown, int FromMusic, int FromServices,
    IReadOnlyDictionary<string, int> Excluded, int? ProviderReads, int? ProviderFailures, string? Shortfall, int? ReleaseInboxEntries = null, string? TagChartStatus = null);

internal static class MixRecipes
{
    internal const int RecipeReads = 30, GenerationReads = 240, HistoryLookupReads = 60, PlaybackCheckReads = 120;
    internal const int RecentDays = 30, RotationDays = 90, LostPlays = 5, LostMonths = 6, ReleaseDays = 14, FrequentPlays = 10, TopArtists = 20, TopStyles = 10;
    // Uncharted never repeats a pick within the first of these, and within the second only when too few others are left.
    internal const int RepeatDays = 14, OfferedDays = 60;
    internal const int DaypartPlays = 20, TimeReady = 10, TogetherDays = 180;
    private const string Common = "Leaves out songs you can't play, explicit songs on clean-only accounts, anything you marked Never, songs you skipped early 3 times in 30 days, and repeats. Songs you marked Less come later.";
    internal static MixRecipe For(string kind, string? style = null) => kind switch
    {
        "on-repeat" => new("rotation-v3", $"Your most-played songs in {RecentDays} days, filled from {RotationDays} days.",
            "Completed plays from your library and connected services, including enabled imports.", Common,
            "Most plays in the last 30 days first, then the last 90 days; your taste decides between equal songs.",
            50, 2, "Updates every day", "Keep the eligible songs when fewer than 50 qualify. Under 30 live plays, use the latest imported 30-day window; its actual dates are shown.", WindowDays: RecentDays, FallbackDays: RotationDays),
        "rewind" => new("lost-v4", $"Songs played at least {LostPlays} times, or hearted and played before, with no play in {LostMonths} months.",
            "Full retained completed-play history and hearts from your library and connected services, including enabled imports.", Common + " At least 5 plays, or a heart and at least one play; last play at least 6 months ago.",
            "Songs like the ones you asked for more of first, then most plays, so hearted songs played less come later. Songs you marked Less come later.", 50, 3, "Updates every Monday", "Keep the eligible songs when fewer than 50 qualify.", MinimumPlays: LostPlays, InactiveMonths: LostMonths),
        PersonalMixRules.TimeOfDay => new("daypart-v1", $"Songs you play at this time of day: morning, afternoon, evening or late night, from the last {RotationDays} days.",
            "Completed plays in your time zone from your library and connected services, including enabled imports.", Common + $" Played in this part of the day; all your history is used when the last {RotationDays} days hold fewer than {DaypartPlays} such plays.",
            "Songs you play more at this hour than at others first.", 40, 2, "Updates at 5:00, 12:00, 17:00 and 22:00", $"At least {TimeReady} songs make the mix ready."),
        PersonalMixRules.OnThisDay => new("this-week-v1", "Songs you played this week, three days either side of today, in the earlier year with the most of them.",
            "Completed plays in your time zone, including enabled imports.", Common + $" That year needs at least {TimeReady} different songs.",
            "Most plays that week first.", 40, 3, "Updates every day", $"Not shown until an earlier year holds {TimeReady} songs from this week."),
        PersonalMixRules.YourYear => new("your-year-v1", "Your most played songs of the year, from December; until then, of the year before.",
            "Completed plays in your time zone, including enabled imports.", Common, "Most plays first.", 50, 50, "Updates every day",
            $"At least {TimeReady} songs make the mix ready."),
        _ when PersonalMixRules.IsTogether(kind) => new("together-v1", $"A mix for two listeners who both agreed: songs you both play, then each one's favourites by artists you share, from the last {TogetherDays} days.",
            "Both listeners' completed plays, without private listening or playlists either of you left out; the other listener's songs from the music you can both play.",
            Common + " Each song is labelled with whose pick it is.", "Songs you both play first, then one pick from each of you in turn.", 50, 3, "Updates every day",
            "Keep the eligible songs when fewer than 50 qualify; nothing is made until both listeners agree."),
        "discover-weekly" => new("uncharted-v3", $"Unplayed songs by artists related to your top {TopArtists} played artists; known styles must include one of your top {TopStyles}.",
            "Completed plays, canonical styles, provider artist relationships.", Common + $" Never played or hearted; related artist, with a shared top style when styles are known; no pick repeated within {RepeatDays} days, and within {OfferedDays} days only when there is nothing newer.",
            "Songs from your music first, then your services. The artists they come from take turns, a different one first each week.", 50, 2, "Updates every Monday", "Keep only evidenced relationships and styles; keep the eligible songs if fewer than 50 qualify."),
        "release-radar" => new("releases-v3", $"Releases from the last {ReleaseDays} days by followed artists or artists played at least {FrequentPlays} times.",
            "Your release inbox first, then releases by followed and frequently played artists.", Common + " One playable track per release, in track order.",
            "Newest releases first; your taste decides between releases of the same day.", 50, 2, "Updates every Friday", "Keep eligible releases; do not invent missing dates or releases.", WindowDays: ReleaseDays, MinimumPlays: FrequentPlays),
        "custom" => new("seed-v2", "Songs selected from your saved seed.", "Selected song or artist, related artists, available sound analysis and existing radio suggestions.",
            Common, "Seed artist and radio suggestions interleaved with similar sound; sound fills shortfalls before general favourites.",
            50, 2, "Stays as saved", "Use extra sound neighbours when related artists run short, then top up from favourites and your music."),
        "external" => new("linked-v1", "Your music service chooses the source songs and their order; Allstarr matches playable versions and applies your listening policy.",
            "Saved linked playlist snapshot.", "Playable matches and household listening policy.", "Source order, including source duplicates.",
            0, 0, "Saved source sync schedule", "Unmatched and unavailable songs are not shown; the source's private selection rules are unknown."),
        _ when kind.StartsWith("daily-", StringComparison.Ordinal) => new("blend-v3", $"Half familiar songs and half unplayed songs in {style ?? "your first known style"}, from artists you already play.",
            "Completed plays, hearts and canonical styles.", Common + " Saved track style or a style on that played artist’s own songs; unplayed picks must be from already-played artists.",
            $"Drawn anew each day, familiar and unplayed songs in turn. Songs you play, heart or asked for more of come up more often; songs played in the last {PersonalMixRules.BlendRestDays} days rest. Songs you marked Less come later.", 50, 2, "Updates every day",
            "Up to 25 familiar and 25 unplayed songs; keep either side's shortfall without borrowing from the other."),
        _ when PersonalMixMoods.Kinds.Contains(kind) => new(PersonalMixMoods.RecipeVersion, PersonalMixMoods.Rule(kind),
            "Your music, saved tags, available sound analysis, and evidenced service picks.", Common + " " + PersonalMixMoods.Rule(kind),
            "Songs that clearly carry the mood first, then songs in a fitting style; in each, your music before your services, then songs like the ones you asked for more of and the most plays. Songs you marked Less come later.",
            40, 2, "Updates every Monday", "Keep qualifying songs when fewer than 40 are available; at least 25 make the mix ready."),
        _ => throw new ArgumentException("Unknown mix recipe.")
    };
}
