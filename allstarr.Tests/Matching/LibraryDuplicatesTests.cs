using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed class LibraryDuplicatesTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "allstarr-duplicates", Guid.NewGuid().ToString("N"));
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly Guid _rootId = Guid.CreateVersion7();
    private readonly DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private LibraryDuplicates _duplicates = null!;
    private string _music = null!;

    public async Task InitializeAsync()
    {
        _music = Path.Combine(_directory, "library", "music");
        Directory.CreateDirectory(_music);
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = _factory.CreateDbContext())
        {
            db.Users.Add(new UserRecord
            {
                Id = _owner,
                DisplayName = "Ada",
                Enabled = true,
                IsAdmin = true,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal-ada",
                CreatedAt = _now,
                UpdatedAt = _now
            });
            await db.SaveChangesAsync();
        }
        var settings = new Mock<IDurableRuntimeSettings>();
        var value = JsonSerializer.Serialize(new[] { new PromotionRoot(_rootId, "Music", _music, "/media/music", "music") });
        settings.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        var roots = new PromotionRoots(settings.Object, _factory, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Promotion:AllowedBase"] = Path.Combine(_directory, "library") }).Build());
        var state = new DurableStorageState(new StorageOptions
        {
            DataDirectory = _database.StorageOptions.DataDirectory,
            DatabaseFileName = _database.StorageOptions.DatabaseFileName
        });
        state.Set(DurableStorageReadiness.Ready, "fixture");
        var clock = new Clock(_now);
        var index = new LibraryIndexService(_factory, state, clock, new TrackIdentityService(_factory, state, clock),
            Mock.Of<IBackendLibraryAccessResolver>());
        _duplicates = new LibraryDuplicates(_factory, roots, index, clock);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task ACopyAllstarrAddedGoesToTheHoldingFolderAndComesBack()
    {
        var original = await TrackAsync("original", "/media/music/Artist/Album/01 Song.flac", "Song", "Album", "USX9P0000001", 200_000);
        var added = await TrackAsync("added", "/media/music/Artist/Album/01 Song (2).flac", "Song", "Album", "USX9P0000001", 200_500);
        var single = await TrackAsync("single", "/media/music/Artist/Song/01 Song.mp3", "Song", "Song", "USX9P0000001", 199_000);
        await TrackAsync("live", "/media/music/Artist/Live/01 Song (Live).flac", "Song (Live)", "Live", null, 260_000);
        await TrackAsync("part-two", "/media/music/Artist/Album/02 Song, Part II.flac", "Song, Part II", "Album", null, 200_000);
        var placed = await PlacedFileAsync("Artist/Album/01 Song (2).flac");
        await File.WriteAllTextAsync(Path.ChangeExtension(placed, ".lrc"), "[00:01.00] words");

        var group = Assert.Single(await _duplicates.FindAsync("jellyfin", "backend", default));

        Assert.Equal([original, added, single], group.Copies.Select(copy => copy.LibraryTrackId));
        Assert.Equal(["keep", "quarantine", "manual"], group.Copies.Select(copy => copy.Action));
        Assert.Contains("/media/music/Artist/Song/01 Song.mp3", group.Copies[2].Reason);
        Assert.Contains("isrc", group.Evidence);

        var action = await _duplicates.QuarantineAsync("jellyfin", "backend", group.Key, _owner, default);

        var held = Assert.Single(action!.Quarantined);
        Assert.Equal(single, Assert.Single(action.LeftForYou).LibraryTrackId);
        Assert.False(File.Exists(placed));
        Assert.False(File.Exists(Path.ChangeExtension(placed, ".lrc")));
        var holding = Path.Combine(_music, LibraryDuplicates.HoldingFolder, held.Id.ToString("N"));
        Assert.True(File.Exists(Path.Combine(holding, "01 Song (2).flac")));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.NotNull((await db.ManagedFiles.SingleAsync()).RemovedAt);
            Assert.False(await db.LibraryTracks.AnyAsync(item => item.Id == added));
        }
        // The media server's own files are never touched.
        Assert.True(File.Exists(Path.Combine(_music, "Artist", "Album", "01 Song.flac")));

        Assert.True(await _duplicates.RestoreAsync("jellyfin", "backend", held.Id, _owner, default));

        Assert.True(File.Exists(placed));
        Assert.True(File.Exists(Path.ChangeExtension(placed, ".lrc")));
        Assert.False(Directory.Exists(holding));
        await using var verify = _factory.CreateDbContext();
        Assert.Null((await verify.ManagedFiles.SingleAsync()).RemovedAt);
        Assert.NotNull((await verify.LibraryQuarantine.SingleAsync()).RestoredAt);
    }

    [Fact]
    public async Task AGroupThatChangedIsNotActedOn()
    {
        await TrackAsync("one", "/media/music/A/Album/01 Song.flac", "Song", "Album", "USX9P0000002", 200_000);
        await TrackAsync("two", "/media/music/B/Other/05 Song.flac", "Song", "Other", "USX9P0000002", 200_000);

        Assert.Null(await _duplicates.QuarantineAsync("jellyfin", "backend", "0000000000", _owner, default));
    }

    [Theory]
    [InlineData("Song", "Album", "/m/A/Album/01 Song.flac", "Song", "Best Of", "/m/B/Best/04 Song.flac", null)]
    [InlineData("Song", "Album", "/m/A/Album/01 Song.flac", "Song (Remix)", "Album", "/m/A/Remixes/01 Song.flac", "version")]
    [InlineData("Song", "Album", "/m/A/Album/01 Song.flac", "Song", "Live at the Hall", "/m/A/Live/01 Song.flac", "version")]
    [InlineData("Song, Part II", "Album", "/m/A/Album/02 a.flac", "Song, Part III", "Album 2", "/m/A/Album 2/03 b.flac", "part")]
    [InlineData("Song", "Album", "/m/A/Album/Disc 1/01 Song.flac", "Song", "Album", "/m/A/Album/Disc 2/01 Song.flac", "disc")]
    [InlineData("Intro", "Album", "/m/A/Album/01 Intro.flac", "Intro", "Album", "/m/A/Album/09 Intro.flac", "track")]
    [InlineData("Song", "Album", "/music/A/Album/01 Song.flac", "Song", "Album", "/mnt/share/A/Album/01 Song.flac", "same-file")]
    public void CopiesAreKeptApartByWhatMakesThemDifferent(string titleA, string albumA, string pathA, string titleB, string albumB, string pathB, string? veto)
    {
        LibraryTrackRecord Make(string id, string title, string album, string path) => new()
        {
            Id = Guid.CreateVersion7(),
            BackendItemId = id,
            Title = title,
            Artist = "Artist",
            Album = album,
            FilePath = path,
            DurationMilliseconds = 200_000
        };

        Assert.Equal(veto, LibraryDuplicates.Veto(Make("a", titleA, albumA, pathA), Make("b", titleB, albumB, pathB)));
    }

    [Fact]
    public void SongsWithoutAnArtistTagAreNotOneSongByTitleAndLength()
    {
        LibraryTrackRecord Make(string id, string artist, string path) => new()
        {
            Id = Guid.CreateVersion7(),
            BackendItemId = id,
            Title = "Track 01",
            Artist = artist,
            FilePath = path,
            DurationMilliseconds = 200_000
        };

        Assert.False(LibraryDuplicates.Linked(Make("a", "", "/m/One/Track 01.mp3"), Make("b", "", "/m/Two/Track 01.mp3")));
        Assert.True(LibraryDuplicates.Linked(Make("a", "Band", "/m/One/Track 01.mp3"), Make("b", "Band", "/m/Two/Track 01.mp3")));
    }

    private async Task<Guid> TrackAsync(string item, string path, string title, string album, string? isrc, long duration)
    {
        var id = Guid.CreateVersion7();
        await using var db = _factory.CreateDbContext();
        db.LibraryTracks.Add(new LibraryTrackRecord
        {
            Id = id,
            OwnerUserId = _owner,
            BackendLibraryId = "music",
            Protocol = "jellyfin",
            BackendInstanceId = "backend",
            BackendItemId = item,
            FilePath = path,
            Title = title,
            Artist = "Artist",
            Album = album,
            Isrc = isrc,
            DurationMilliseconds = duration,
            IndexedAt = _now,
            SourceModifiedAt = _now,
            UpdatedAt = _now
        });
        await db.SaveChangesAsync();
        // Real copies exist for the files the test moves or must leave alone.
        var local = Path.Combine(_music, path["/media/music/".Length..]);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, "audio " + item);
        return id;
    }

    private async Task<string> PlacedFileAsync(string relative)
    {
        var path = Path.Combine(_music, relative);
        var length = new FileInfo(path).Length;
        await using var db = _factory.CreateDbContext();
        db.ManagedFiles.Add(new ManagedFileOwnershipEntity
        {
            Id = Guid.CreateVersion7(),
            RootId = _rootId,
            TargetRootPath = _music,
            CanonicalPath = path,
            ContentSha256 = new string('a', 64),
            Length = length,
            PlacementMethod = ManagedFilePlacementMethod.Copy,
            OwnerUserId = _owner,
            ScopeKey = ManagedFileScopeKey.Create(_owner, _rootId),
            ReferenceCount = 1,
            IsManaged = true,
            CreatedAt = _now,
            Revision = 1
        });
        await db.SaveChangesAsync();
        return path;
    }

    private sealed class Clock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }
}
