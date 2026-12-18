using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace allstarr.Tests;

/// <summary>Every play report resolves its song; it reads the rows that can be that song, not the whole library.</summary>
public sealed class PlaybackTrackResolverReadTests : IAsyncLifetime
{
    // Each other song's provider ids hold "providerXtrack", which an unescaped LIKE "_" would take for "provider_track".
    private const int OtherSongs = 300;
    private SqliteTestDatabase database = null!;
    private readonly Guid user = Guid.CreateVersion7();
    private readonly Guid plainRow = Guid.CreateVersion7();
    private readonly TrackRows rows = new();
    private Factory factory = null!;
    private PlaybackTrackResolver resolver = null!;

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        var seeding = new Factory(database.Options, null);
        await using var db = await seeding.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new()
        {
            Id = user,
            BackendType = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = "principal",
            DisplayName = "Listener",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        });
        for (var index = 0; index < OtherSongs; index++)
            db.LibraryTracks.Add(Track(Guid.CreateVersion7(), $"other-{index:D4}", $"Other {index}",
                $"{{\"deezer\":\"other-{index}\",\"spotify\":\"providerXtrack\"}}", now));
        db.LibraryTracks.Add(Track(plainRow, "b3da2d43a204f256c1e47a60cfc43470", "Plain", "{}", now));
        db.LibraryTracks.Add(Track(Guid.CreateVersion7(), "with-provider", "Provider", "{\"deezer\":\"provider_track\"}", now));
        db.LibraryTracks.Add(Track(Guid.CreateVersion7(), "odd item/id", "Odd", "{}", now));
        await db.SaveChangesAsync();
        factory = new(database.Options, rows);
        resolver = new PlaybackTrackResolver(factory, new TestBackendLibraryAccess(factory, "music"));
    }

    public async Task DisposeAsync() => await database.DisposeAsync();

    [Theory]
    [InlineData("b3da2d43a204f256c1e47a60cfc43470", "Plain")]
    [InlineData("provider_track", "Provider")]
    [InlineData("deezer:provider_track", "Provider")]
    [InlineData("DEEZER:PROVIDER_TRACK", "Provider")]
    [InlineData("external:deezer:provider_track", "Provider")]
    [InlineData("ext-deezer-song-provider_track", "Provider")]
    [InlineData("ext-deezer-provider_track", "Provider")]
    public async Task APlayReportReadsOnlyTheRowsThatCanBeItsSong(string itemId, string title)
    {
        rows.Count = 0;

        var resolved = await resolver.ResolveAsync(Payload(itemId));

        Assert.Equal(title, resolved?.Title);
        Assert.Equal(1, rows.Count);
    }

    [Fact]
    public async Task ALibraryRowIdResolvesWithoutReadingTheLibrary()
    {
        rows.Count = 0;

        var resolved = await resolver.ResolveAsync(Payload(plainRow.ToString("D").ToUpperInvariant()));

        Assert.Equal("Plain", resolved?.Title);
        Assert.Equal(1, rows.Count);
    }

    [Fact]
    public async Task AnIdWithOtherCharactersStillResolvesByReadingTheLibrary()
    {
        rows.Count = 0;

        var resolved = await resolver.ResolveAsync(Payload("odd item/id"));

        Assert.Equal("Odd", resolved?.Title);
        Assert.Equal(OtherSongs + 3, rows.Count);
    }

    [Fact]
    public async Task AnUnknownSongReadsNoLibraryRows()
    {
        rows.Count = 0;

        Assert.Null(await resolver.ResolveAsync(Payload("ext-deezer-song-missing")));
        Assert.Equal(0, rows.Count);
    }

    private PlaybackSignalPayload Payload(string itemId) => new(new(user, "jellyfin", "backend"), PlaybackTransition.Progress,
        itemId, "device", "session", TimeSpan.FromSeconds(30).Ticks, DateTimeOffset.UtcNow, new string('a', 64));

    private LibraryTrackRecord Track(Guid id, string itemId, string title, string providerIds, DateTimeOffset now) => new()
    {
        Id = id,
        OwnerUserId = user,
        BackendLibraryId = "music",
        Protocol = "jellyfin",
        BackendInstanceId = "backend",
        BackendItemId = itemId,
        FilePath = $"/media/{id:N}.flac",
        Title = title,
        Artist = "Artist",
        DurationMilliseconds = 180_000,
        ProviderIdsJson = providerIds,
        IndexedAt = now,
        SourceModifiedAt = now,
        UpdatedAt = now
    };

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options, TrackRows? rows) : IDbContextFactory<AllstarrDbContext>
    {
        private readonly DbContextOptions<AllstarrDbContext> counted = rows == null ? options
            : new DbContextOptionsBuilder<AllstarrDbContext>(options).AddInterceptors(rows).Options;

        public AllstarrDbContext CreateDbContext() => new(counted);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken token = default) => Task.FromResult(new AllstarrDbContext(counted));
    }

    /// <summary>Counts library song rows the resolver turns into objects.</summary>
    private sealed class TrackRows : IMaterializationInterceptor
    {
        public int Count;

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is LibraryTrackRecord) Interlocked.Increment(ref Count);
            return entity;
        }
    }
}
