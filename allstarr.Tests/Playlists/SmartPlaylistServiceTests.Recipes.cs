using System.Text.Json;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Smart;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class SmartPlaylistServiceTests
{
    private static SmartPlaylistRequest Recipe(string? rules, params (string Source, int Share)[] parts) =>
        new("Friday mix", rules == null ? null : JsonDocument.Parse(rules).RootElement, TimeZoneId: "UTC",
            Recipe: new(20, parts.Select(part => new MixRecipeIngredient(part.Source, part.Share)).ToArray(), Hour: 6, Weekday: 5));

    private async Task SeedRecipeSongs(int rediscoveries, int unplayed)
    {
        for (var index = 0; index < rediscoveries; index++)
        {
            var id = await Track($"old-{index:D2}", $"Old {index:D2}", artist: $"Old artist {index}");
            for (var play = 0; play < 3; play++) await Play(id, $"old-{index:D2}", clock.UtcNow.AddDays(-300 - play));
        }
        for (var index = 0; index < unplayed; index++)
            await Track($"new-{index:D2}", index % 4 == 0 ? $"New {index:D2} (Live at the Hall)" : $"New {index:D2}", artist: $"New artist {index}");
    }

    [Fact]
    public void RecipeSharesBecomeSongCountsThatAddUpToTheSize()
    {
        Assert.Equal([10, 5, 5], DesignedMixes.Quotas(new(20, [new("followed", 50), new("similar", 25), new("rediscover", 25)])));
        Assert.Equal([3, 3, 4], DesignedMixes.Quotas(new(10, [new("hearted", 33), new("top", 33), new("unplayed", 34)])));
        Assert.Throws<ArgumentException>(() => DesignedMixes.Validate(new(20, [new("hearted", 60), new("top", 30)])));
        Assert.Throws<ArgumentException>(() => DesignedMixes.Validate(new(20, [new("hearted", 50), new("hearted", 50)])));
        Assert.Throws<ArgumentException>(() => DesignedMixes.Validate(new(5, [new("hearted", 100)])));
        Assert.Equal("0 6 * * 5", DesignedMixes.Cron(new(20, [new("hearted", 100)], 6, 5)));
    }

    [Fact]
    public async Task ADesignedMixFillsEachShareAndKeepsTheListenersExclusions()
    {
        await SeedRecipeSongs(15, 20);

        var mix = await service.CreateAsync(owner, Recipe("""{"all":[{"isNot":{"version":"live"}}]}""", ("rediscover", 50), ("unplayed", 50)));

        Assert.Equal(SmartPlaylistService.RecipeKind, mix.Kind);
        Assert.Equal(20, mix.Songs.Count);
        Assert.Equal(10, mix.Songs.Count(item => item.Song.Id.StartsWith("old-", StringComparison.Ordinal)));
        Assert.DoesNotContain(mix.Songs, item => item.Song.Title.Contains("Live", StringComparison.Ordinal));
        Assert.Null(mix.Shortfall);
        Assert.Equal("20 songs every Friday: 50% rediscoveries, 50% songs you haven't played; version isn't \"live\"", mix.Description);
        await using var db = factory.CreateDbContext();
        var schedule = await db.JobSchedules.SingleAsync(item => item.JobType == SmartPlaylistService.JobType && item.Enabled);
        Assert.Equal(("0 6 * * 5", JsonSerializer.Serialize(mix.Id)), (schedule.CronExpression, schedule.PayloadTemplateJson));
    }

    [Fact]
    public async Task TooFewSongsForOneShareWidenTheSourcesButNeverTheRules()
    {
        await SeedRecipeSongs(3, 20);

        var mix = await service.CreateAsync(owner, Recipe("""{"all":[{"isNot":{"version":"live"}}]}""", ("rediscover", 50), ("unplayed", 50)));

        Assert.Equal(18, mix.Songs.Count);
        Assert.Equal(3, mix.Songs.Count(item => item.Song.Id.StartsWith("old-", StringComparison.Ordinal)));
        Assert.DoesNotContain(mix.Songs, item => item.Song.Title.Contains("Live", StringComparison.Ordinal));
        Assert.Equal("Only 18 songs met the recipe and your rules.", mix.Shortfall);

        var unwidened = await service.PreviewAsync(owner, Recipe("""{"all":[{"isNot":{"version":"live"}}]}""", ("rediscover", 50), ("unplayed", 50)) with
        { Recipe = new(20, [new("rediscover", 50), new("unplayed", 50)], Broaden: false) });
        Assert.Equal(13, unwidened.Songs.Count);
    }

    [Fact]
    public async Task DesignedMixesShowInAppsAsMixesAndChangeOnlyOnTheirSchedule()
    {
        await SeedRecipeSongs(12, 12);
        var mix = await service.CreateAsync(owner, Recipe(null, ("rediscover", 50), ("unplayed", 50)));
        var playlists = new PlaylistVirtualizationService(factory, new(factory, access.Object), access.Object, smartPlaylists: service);

        var listed = Assert.Single(await playlists.ListAsync(Context(owner)));
        Assert.Equal("Mix", listed.PlaylistKind);
        Assert.Equal(SmartPlaylistService.RecipeKind, listed.Mix!.Kind);

        clock.UtcNow = clock.UtcNow.AddMinutes(10);
        await Play(await TrackId("new-01"), "new-01", clock.UtcNow);
        await service.PublishedAsync(Context(owner), default);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.Jobs.Where(item => item.Type == SmartPlaylistService.JobType).ToArrayAsync());
        await service.DeleteAsync(owner, mix.Id);
        Assert.Empty(await db.JobSchedules.Where(item => item.JobType == SmartPlaylistService.JobType && item.Enabled).ToArrayAsync());
    }
}
