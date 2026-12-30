using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Enrichment;
using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Protocols;
using allstarr.Core.NewReleases;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Moq;
using SmartPlaylistService = allstarr.Core.Playlists.Smart.SmartPlaylistService;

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

    private Mock<IProtocolProviderGateway> SimilarArtists(out List<string> asked)
    {
        var seeds = asked = [];
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 5, "deezer"))
            .ReturnsAsync((ProtocolExecutionContext _, string name, int _, int _, int _, string? _) => new() { Artists = [new Artist { Name = name, ExternalId = name }] });
        gateway.Setup(item => item.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 6))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id, int _) =>
            {
                seeds.Add(id);
                return [.. Enumerable.Range(0, 3).Select(index => new Artist { Name = $"Like {id} {index}", ExternalProvider = "deezer", ExternalId = $"Like {id} {index}" })];
            });
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 10))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id, int _) => [.. Enumerable.Range(0, 10).Select(index => new Song
            { Id = $"ext-deezer-song-{id}-{index}", ExternalProvider = "deezer", ExternalId = $"{id}-{index}", Title = $"{id} {index}", Artist = id })]);
        return gateway;
    }

    private SmartPlaylistService WithProviders(IProtocolProviderGateway gateway, NewReleasesService? follows = null) =>
        new(factory, clock, new SmartSongReader(factory), policies.Object, access.Object,
            new TasteService(factory, new SharedTagStore(factory, clock), clock), jobs: jobs, follows: follows, providers: gateway);

    [Fact]
    public async Task SimilarArtistsComeFromTheMostPlayedArtistsWhenNobodyIsFollowed()
    {
        await SeedRecipeSongs(5, 0);
        service = WithProviders(SimilarArtists(out var asked).Object);

        var mix = await service.CreateAsync(owner, Recipe(null, ("similar", 100)));

        Assert.Equal(20, mix.Songs.Count(item => item.Reason!.StartsWith("Similar to Old artist", StringComparison.Ordinal)));
        Assert.All(asked, name => Assert.StartsWith("Old artist", name));
        Assert.Equal(2, asked.Take(2).Distinct().Count());
    }

    [Fact]
    public async Task SimilarArtistsRotateThroughEveryoneTheListenerFollows()
    {
        var releases = new NewReleasesService(factory, clock, Mock.Of<allstarr.Providers.Contracts.IProviderRouter>(), Mock.Of<IDurableRuntimeSettings>());
        for (var index = 0; index < 8; index++) await releases.FollowAsync(owner, new("deezer", "followed-" + index, "Followed " + index));
        service = WithProviders(SimilarArtists(out var asked).Object, releases);
        var recipe = Recipe(null, ("similar", 100)) with { Recipe = new(10, [new("similar", 100)], Broaden: false) };
        var days = new List<string[]>();
        for (var day = 0; day < 14; day++)
        {
            asked.Clear();
            await service.PreviewAsync(owner, recipe);
            days.Add([.. asked]);
            asked.Clear();
            await service.PreviewAsync(owner, recipe);
            Assert.Equal(days[^1], asked);
            clock.UtcNow += TimeSpan.FromDays(1);
        }
        Assert.All(days, day => Assert.Equal(2, day.Length));
        Assert.True(days.SelectMany(day => day).Distinct().Count() >= 6);
    }
}
