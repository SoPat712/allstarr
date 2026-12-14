using System.Collections.Immutable;
using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.Favorites;
using allstarr.Core.Intelligence;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;
using SmartPlaylistService = allstarr.Core.Playlists.Smart.SmartPlaylistService;

namespace allstarr.Tests;

public sealed partial class SmartPlaylistServiceTests : IAsyncLifetime
{
    private const string Forgotten = """{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastPlayed":90}}]}""";
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private readonly Clock clock = new();
    private readonly Guid owner = Guid.NewGuid(), other = Guid.NewGuid();
    private readonly Mock<IEffectiveProviderPolicyResolver> policies = new();
    private readonly Mock<IBackendLibraryAccessResolver> access = new();
    private DurableJobQueue jobs = null!;
    private SmartPlaylistService service = null!;
    private string protocol = "jellyfin";
    private string filter = "All";

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        await using (var db = factory.CreateDbContext())
        {
            foreach (var id in new[] { owner, other }) db.Users.Add(new()
            { Id = id, BackendType = protocol, BackendInstanceId = "main", BackendPrincipalId = id.ToString(), DisplayName = "Listener" });
            await db.SaveChangesAsync();
        }
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(new EffectiveProviderPolicySnapshot(
                ImmutableDictionary<allstarr.Core.Capabilities.ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "Lossless", .07)
            { Preferences = new(filter) }));
        jobs = new DurableJobQueue(factory, new(), new(new()), clock);
        service = NewService();
    }

    public async Task DisposeAsync() => await database.DisposeAsync();

    private SmartPlaylistService NewService()
    {
        var tags = new SharedTagStore(factory, clock);
        return new(factory, clock, new SmartSongReader(factory), policies.Object, access.Object, new TasteService(factory, tags, clock), jobs: jobs);
    }

    private ProtocolExecutionContext Context(Guid user) => new(Enum.Parse<ProtocolKind>(protocol, true), "main", user.ToString(),
        new(user, protocol, "main", user.ToString(), "Listener", false), "smart-test", clock.UtcNow.AddMinutes(5), default);

    private static SmartPlaylistRequest Request(string rules, string name = "Forgotten hearts", string? sort = null, int? limit = null) =>
        new(name, JsonDocument.Parse(rules).RootElement, sort, null, limit);

    private async Task<Guid> Track(string id, string title, string artist = "Artist", int? year = null, string? genres = null,
        DateTimeOffset? added = null, string library = "music")
    {
        var row = new LibraryTrackRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            BackendLibraryId = library,
            Protocol = protocol,
            BackendInstanceId = "main",
            BackendItemId = id,
            FilePath = "/music/" + id + ".flac",
            Title = title,
            Artist = artist,
            Album = "Album",
            DurationMilliseconds = 200_000,
            DurationProvenance = "jellyfin",
            DurationRetrievedAt = clock.UtcNow,
            Year = year,
            Genres = genres,
            AddedAt = added ?? clock.UtcNow.AddYears(-1),
            IndexedAt = clock.UtcNow,
            SourceModifiedAt = clock.UtcNow.AddYears(-1),
            UpdatedAt = clock.UtcNow
        };
        await using var db = factory.CreateDbContext();
        db.LibraryTracks.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task Play(Guid track, string id, DateTimeOffset at, Guid? user = null)
    {
        await using var db = factory.CreateDbContext();
        db.ListeningEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            OwnerUserId = user ?? owner,
            Protocol = protocol,
            BackendInstanceId = "main",
            OccurrenceKey = Guid.NewGuid().ToString(),
            State = ListeningEventState.Completed,
            TrackReference = id,
            LibraryTrackId = track,
            Title = "t",
            Artist = "a",
            ListenedAt = at,
            StartedAt = at,
            UpdatedAt = at,
            SourceKind = "protocol",
            DurationMilliseconds = 200_000
        });
        await db.SaveChangesAsync();
    }

    private async Task Heart(string itemId, string? display = null)
    {
        var job = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<object>("favorite.change", "heart:" + itemId, new { }, owner));
        await using var db = factory.CreateDbContext();
        var accepted = new FavoriteEventRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            Protocol = protocol,
            BackendInstanceId = "main",
            BackendPrincipalId = owner.ToString(),
            ItemId = itemId,
            Operation = FavoriteOperation.Favorite,
            EventKey = "heart:" + itemId,
            JobId = job.JobId,
            CreatedAt = clock.UtcNow
        };
        db.FavoriteEvents.Add(accepted);
        db.FavoriteStates.Add(new()
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            Protocol = protocol,
            BackendInstanceId = "main",
            ItemId = itemId,
            LastEventId = accepted.Id,
            IsFavorite = true,
            DisplayMetadataJson = display
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedForgotten()
    {
        var recent = await Track("recent", "Played lately");
        var old = await Track("old", "Played long ago");
        await Track("never", "Never played");
        await Track("unhearted", "Not hearted");
        await Play(recent, "recent", clock.UtcNow.AddDays(-5));
        await Play(old, "old", clock.UtcNow.AddDays(-200));
        foreach (var id in new[] { "recent", "old", "never" }) await Heart(id);
    }

    [Fact]
    public async Task HeartedSongsNotPlayedLatelyAreChosenFromTheLibraryIndexAndHistory()
    {
        await SeedForgotten();

        var playlist = await service.CreateAsync(owner, Request(Forgotten, sort: "title"));

        Assert.Equal(["never", "old"], playlist.Songs.Select(item => item.Song.Id));
        Assert.Equal(2, playlist.Matched);
        Assert.Equal(1, playlist.Generation);
        Assert.Equal("Hearted, and last played not in the last 90 days", playlist.Description);
        Assert.Empty(await NewService().ListAsync(other));
    }

    [Fact]
    public async Task APreviewCountsEveryMatchAndShowsTheFirstSongsWithoutSaving()
    {
        for (var index = 0; index < 60; index++) await Track($"song-{index:D2}", $"Song {index:D2}", year: 1970 + index % 10, genres: "Rock; Punk");
        await Track("jazz", "Jazz song", year: 1975, genres: "Jazz");

        var preview = await service.PreviewAsync(owner, Request("""{"all":[{"is":{"genre":"rock"}},{"lt":{"year":1990}}]}""", sort: "title"));

        Assert.Equal(60, preview.Matched);
        Assert.Equal(SmartPlaylistService.PreviewSongs, preview.Songs.Count);
        Assert.Equal("song-00", preview.Songs[0].Song.Id);
        Assert.Empty(await service.ListAsync(owner));
    }

    [Fact]
    public async Task LimitAndSortChooseWhichSongsAPlaylistKeeps()
    {
        for (var index = 0; index < 5; index++)
            await Track($"new-{index}", $"New {index}", added: clock.UtcNow.AddDays(-index));
        await Track("older", "Older", added: clock.UtcNow.AddDays(-60));

        var playlist = await service.CreateAsync(owner, Request("""{"all":[{"inTheLast":{"dateAdded":30}}]}""", "Added this month", "-dateAdded", 3));

        Assert.Equal(["new-0", "new-1", "new-2"], playlist.Songs.Select(item => item.Song.Id));
        Assert.Equal(5, playlist.Matched);
    }

    [Fact]
    public async Task ServiceSongsTheListenerHeartedJoinAndFollowTheListeningPolicy()
    {
        await Heart("ext-deezer-song-7", JsonSerializer.Serialize(new FavoriteDisplaySnapshot(1, "ext-deezer-song-7", "song", "Service song", ["Service artist"])
        { IsExplicit = true }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var rules = """{"all":[{"is":{"loved":true}},{"isNot":{"source":"library"}}]}""";

        var playlist = await service.CreateAsync(owner, Request(rules));
        Assert.Equal("ext-deezer-song-7", Assert.Single(playlist.Songs).Song.Id);
        Assert.Equal("deezer", playlist.Songs[0].Source);

        filter = "CleanOnly";
        Assert.Equal(0, (await service.PreviewAsync(owner, Request(rules))).Matched);
    }

    [Theory]
    [InlineData("jellyfin")]
    [InlineData("subsonic")]
    public async Task SmartPlaylistsAppearInAppsAsReadOnlyPlaylists(string backend)
    {
        protocol = backend;
        await using (var db = factory.CreateDbContext())
        {
            foreach (var user in await db.Users.ToArrayAsync()) user.BackendType = backend;
            await db.SaveChangesAsync();
        }
        await SeedForgotten();
        var playlist = await service.CreateAsync(owner, Request(Forgotten));
        var playlists = new PlaylistVirtualizationService(factory, new(factory, access.Object), access.Object, smartPlaylists: service);

        var listed = Assert.Single(await playlists.ListAsync(Context(owner)));
        var read = await playlists.ReadAsync(Context(owner), playlist.PlaylistId);

        Assert.Equal(PlaylistVirtualizationService.CreateProtocolId(playlist.Id), listed.ProtocolId);
        Assert.Equal("Smart", listed.PlaylistKind);
        Assert.Equal(PlaylistLinkMode.Virtual, listed.Mode);
        Assert.Equal(playlist.Songs.Select(item => item.Song.Id), read!.Tracks.Select(track => track.BackendItemId));
        Assert.Empty(await playlists.ListAsync(Context(other)));
        Assert.Null(await playlists.ReadAsync(Context(other), playlist.PlaylistId));
        if (backend == "jellyfin")
        {
            var route = await new JellyfinPlaylistMutationResolver(factory, smartPlaylists: service).ResolveAsync(Context(owner), playlist.PlaylistId);
            Assert.Equal(new JellyfinPlaylistMutationRoute(false, null), route);
            Assert.Null(await new JellyfinPlaylistMutationResolver(factory, smartPlaylists: service).ResolveAsync(Context(other), playlist.PlaylistId));
        }
        else
        {
            var route = await new SubsonicPlaylistMutationResolver(factory, smartPlaylists: service).ResolveAsync(Context(owner), playlist.PlaylistId);
            Assert.Equal(new SubsonicPlaylistMutationRoute(false, null), route);
        }
        await service.UpdateAsync(owner, playlist.Id, Request(Forgotten) with { InApps = false });
        Assert.Empty(await playlists.ListAsync(Context(owner)));
    }

    [Fact]
    public async Task ANewPlayQueuesARefreshThatTakesTheSongOut()
    {
        await SeedForgotten();
        var playlist = await service.CreateAsync(owner, Request(Forgotten, sort: "title"));
        clock.UtcNow = clock.UtcNow.AddMinutes(10);
        await Play((await TrackId("old")), "old", clock.UtcNow.AddMinutes(-1));

        await service.PublishedAsync(Context(owner), default);
        await using (var db = factory.CreateDbContext())
        {
            var job = await db.Jobs.SingleAsync(item => item.Type == SmartPlaylistService.JobType);
            Assert.Equal(owner, job.OwnerUserId);
        }
        // A second read soon after does not check again.
        await service.PublishedAsync(Context(owner), default);
        await using (var db = factory.CreateDbContext())
            Assert.Equal(1, await db.Jobs.CountAsync(item => item.Type == SmartPlaylistService.JobType));

        var refreshed = await service.RefreshAsync(owner, playlist.Id);
        Assert.Equal(["never"], refreshed!.Songs.Select(item => item.Song.Id));
        Assert.Equal(2, refreshed.Generation);
        // Nothing changed since, so the next refresh keeps the same songs and generation.
        clock.UtcNow = clock.UtcNow.AddMinutes(10);
        Assert.Equal(2, (await service.RefreshAsync(owner, playlist.Id))!.Generation);
    }

    [Fact]
    public async Task OnePlaylistCanKeepOutTheSongsOfAnother()
    {
        await SeedForgotten();
        var forgotten = await service.CreateAsync(owner, Request(Forgotten));
        var rules = $$$"""{"all":[{"is":{"loved":true}},{"notInPlaylist":{"id":"sp_{{{forgotten.Id:N}}}"}}]}""";

        var rest = await service.CreateAsync(owner, Request(rules, "Hearted and recent"));

        Assert.Equal(["recent"], rest.Songs.Select(item => item.Song.Id));
        Assert.Equal("Hearted, and not in \"Forgotten hearts\"", rest.Description);
        var self = await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(owner, rest.Id,
            Request($$$"""{"all":[{"inPlaylist":{"id":"{{{rest.PlaylistId}}}"}}]}""")));
        Assert.Contains("itself", self.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADailyScheduleFollowsTheListenersPlaylistsAndStopsWhenTheLastIsDeleted()
    {
        await SeedForgotten();
        var playlist = await service.CreateAsync(owner, Request(Forgotten) with { TimeZoneId = "Europe/Lisbon" });
        await using (var db = factory.CreateDbContext())
        {
            var schedule = await db.JobSchedules.SingleAsync(item => item.JobType == SmartPlaylistService.JobType);
            Assert.True(schedule.Enabled);
            Assert.Equal(("30 5 * * *", "Europe/Lisbon", owner), (schedule.CronExpression, schedule.TimeZoneId, schedule.OwnerUserId));
        }

        await service.DeleteAsync(owner, playlist.Id);

        await using (var db = factory.CreateDbContext())
        {
            Assert.False((await db.JobSchedules.SingleAsync(item => item.JobType == SmartPlaylistService.JobType)).Enabled);
            Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "smart-playlist").ToArrayAsync());
        }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetAsync(owner, playlist.Id));
    }

    [Fact]
    public async Task SavingOverAChangeMadeElsewhereIsRefused()
    {
        await SeedForgotten();
        var playlist = await service.CreateAsync(owner, Request(Forgotten));
        await service.UpdateAsync(owner, playlist.Id, Request(Forgotten, "Renamed"), playlist.Revision);

        await Assert.ThrowsAsync<SmartPlaylistConflictException>(() => service.UpdateAsync(owner, playlist.Id, Request(Forgotten, "Again"), playlist.Revision));
        Assert.Equal("Renamed", (await service.GetAsync(owner, playlist.Id)).Name);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(owner, Request(Forgotten, limit: 5000)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(owner, Request(Forgotten, name: " ")));
    }

    [Fact]
    public async Task RulesOnLibraryColumnsGiveTheSameSongsWhetherSqliteOrMemoryAppliesThem()
    {
        await Track("a", "A", year: 1985, added: clock.UtcNow.AddDays(-3));
        await Track("b", "B", year: 1995, added: clock.UtcNow.AddDays(-3));
        await Track("c", "C", year: null, added: clock.UtcNow.AddDays(-40));
        var pushed = """{"all":[{"lt":{"year":1990}},{"inTheLast":{"dateAdded":30}}]}""";
        var memory = """{"any":[{"all":[{"lt":{"year":1990}},{"inTheLast":{"dateAdded":30}}]}]}""";

        var first = await service.PreviewAsync(owner, Request(pushed));
        var second = await service.PreviewAsync(owner, Request(memory));

        Assert.Equal(["a"], first.Songs.Select(item => item.Song.Id));
        Assert.Equal(first.Songs.Select(item => item.Song.Id), second.Songs.Select(item => item.Song.Id));
    }

    private async Task<Guid> TrackId(string id)
    {
        await using var db = factory.CreateDbContext();
        return await db.LibraryTracks.Where(item => item.BackendItemId == id).Select(item => item.Id).SingleAsync();
    }

    private sealed class Clock : TimeProvider, IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
