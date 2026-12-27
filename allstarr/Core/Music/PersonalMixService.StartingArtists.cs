using allstarr.Core.Storage;

namespace allstarr.Core.Music;

public sealed partial class PersonalMixService
{
    internal const int ChartSeedArtists = 5;
    // Played artists Uncharted starts from anew each week, and the reads finding one and their related artists takes.
    private const int WeeklySeeds = 3, SeedReads = 2;

    /// <summary>
    /// The artists whose related artists fill Discover Weekly and the mood mixes: the listener's most played artists,
    /// then, while they have fewer than <see cref="MixRecipes.TopArtists"/>, the artists they picked to start with.
    /// A listener with neither starts from the artists of the public chart, so a new listener's mixes are not empty.
    /// </summary>
    private async Task<IReadOnlyList<string>> SeedArtistsAsync(UserRecord user, string[] played,
        bool chartFiller, GenerationInputs inputs, CancellationToken token)
    {
        var seeds = played.Take(MixRecipes.TopArtists).ToList();
        if (seeds.Count >= MixRecipes.TopArtists) return seeds;
        var picked = (await settings.GetStartingArtistsAsync(user.Id, token))?.Names ?? [];
        foreach (var name in picked)
            if (seeds.Count < MixRecipes.TopArtists && !seeds.Contains(name, StringComparer.OrdinalIgnoreCase)) seeds.Add(name);
        // One cached public read, not charged to a mix's service allowance.
        if (seeds.Count == 0 && chartFiller && similarSongs != null)
        {
            seeds.AddRange(await similarSongs.ChartArtistsAsync(ChartSeedArtists, token));
            if (seeds.Count > 0)
                inputs.TagChartStatus ??= "No listening history or starting artists yet; started from the artists of the Deezer chart.";
        }
        return seeds;
    }
}
