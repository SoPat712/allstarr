using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed class LibraryAlbumLinksTests : IAsyncLifetime
{
    private const string Album = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private readonly Guid _administrator = Guid.CreateVersion7();
    private readonly Guid _listener = Guid.CreateVersion7();
    private readonly Clock _clock = new();
    private SqliteTestDatabase _database = null!;
    private LibraryAlbumLinks _links = null!;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(_database.Options);
        await using (var db = factory.CreateDbContext())
        {
            foreach (var id in new[] { _administrator, _listener })
                db.Users.Add(new()
                {
                    Id = id,
                    Enabled = true,
                    BackendType = "jellyfin",
                    BackendInstanceId = "main",
                    BackendPrincipalId = id.ToString(),
                    DisplayName = "Listener",
                    CreatedAt = _clock.UtcNow,
                    UpdatedAt = _clock.UtcNow
                });
            await db.SaveChangesAsync();
        }
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(Context(owner), new(true, ["music"])));
        _links = new(factory, access.Object, _clock);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task An_administrators_answer_covers_the_household_and_a_listeners_own_wins_for_them()
    {
        // A listener's answer is theirs alone.
        Assert.True(await _links.SetAsync(_listener, Album, "deezer", "7", false));
        Assert.Equal([new LibraryAlbumFix("deezer", "7", false, false)], await ReadAsync(_listener));
        Assert.Empty(await ReadAsync(_administrator));

        Assert.True(await _links.SetAsync(_administrator, Album, "deezer", "7", true));
        Assert.True(await _links.SetAsync(_administrator, Album, "qobuz", "3", true));
        Assert.Equal([new LibraryAlbumFix("deezer", "7", true, true), new LibraryAlbumFix("qobuz", "3", true, true)], await ReadAsync(_administrator));
        Assert.Equal([new LibraryAlbumFix("deezer", "7", false, false), new LibraryAlbumFix("qobuz", "3", true, true)], await ReadAsync(_listener));

        // Taken back, the household's stands for them again; the administrator takes that back for everyone.
        Assert.True(await _links.SetAsync(_listener, Album, "deezer", "7", null));
        Assert.Contains(new LibraryAlbumFix("deezer", "7", true, true), await ReadAsync(_listener));
        Assert.True(await _links.SetAsync(_administrator, Album, "deezer", "7", null));
        Assert.Equal([new LibraryAlbumFix("qobuz", "3", true, true)], await ReadAsync(_listener));
    }

    [Fact]
    public async Task One_answer_covers_a_release_on_every_source_of_its_service_and_either_spelling_of_the_library_album()
    {
        Assert.True(await _links.SetAsync(_listener, Album, "deezer", "7", true));
        // The Deezer extension's "deezer:7" is the same release, so its answer replaces the first.
        Assert.True(await _links.SetAsync(_listener, Album.Replace("-", "", StringComparison.Ordinal), "spotiflac-deezer", "deezer:7", false));
        var fix = Assert.Single(await ReadAsync(_listener));
        Assert.False(fix.Same);
        Assert.True(fix.Covers("deezer", "7"));

        // Several albums are read together, and one nobody answered for is absent.
        Assert.True(await _links.SetAsync(_listener, "album2", "deezer", "8", true));
        var read = await _links.ReadAsync(Context(_listener), [Album, "album2", "album3"]);
        Assert.Equal([Album, "album2"], read.Keys);
        Assert.False(await _links.SetAsync(_listener, "album2", "deezer", " ", true));
    }

    [Fact]
    public async Task The_songs_an_app_finds_missing_from_an_album_come_from_the_album_a_person_said_it_is()
    {
        var context = Context(_listener);
        Song Song(string id, string title) => new() { Id = "ext-deezer-song-" + id, Title = title, Artist = "Weezer", ExternalProvider = "deezer", ExternalId = id };
        Album Service(string id, params Song[] songs) => new() { Title = "Weezer", Artist = "Weezer", ExternalProvider = "deezer", ExternalId = id, Songs = [.. songs] };
        var albums = new[] { Service("blue", Song("1", "Buddy Holly"), Song("2", "Undone")), Service("live", Song("3", "Buddy Holly"), Song("4", "Surf Wax America")), Service("green", Song("5", "Hash Pipe")) };
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumSourcesAsync(context)).ReturnsAsync([new("deezer", true, true)]);
        gateway.Setup(item => item.SearchAsync(context, It.IsAny<string>(), 0, 10, 0, null)).ReturnsAsync(new SearchResult { Albums = [.. albums] });
        foreach (var album in albums) gateway.Setup(item => item.GetAlbumAsync(context, "deezer", album.ExternalId!)).ReturnsAsync(album);
        gateway.Setup(item => item.ListPlayableSongsAsync(context, It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> found) => found);
        var merge = new MusicCatalogMerge(gateway.Object, albumLinks: _links);
        async Task<string[]> MissingAsync() => [.. (await merge.MissingAlbumSongsAsync(context, "Weezer", "Weezer", ["Buddy Holly"], Album)).Select(song => song.Title)];

        Assert.Equal(["Undone"], await MissingAsync());

        // One that shares a song but isn't the album stops adding its songs.
        Assert.True(await _links.SetAsync(_listener, Album, "deezer", "blue", false));
        Assert.Equal(["Surf Wax America"], await MissingAsync());

        // The one a person picked needs no shared title.
        Assert.True(await _links.SetAsync(_listener, Album, "deezer", "green", true));
        Assert.Equal(["Hash Pipe"], await MissingAsync());

        // Another library album of that name isn't answered for.
        Assert.Equal(["Undone"], (await merge.MissingAlbumSongsAsync(context, "Weezer", "Weezer", ["Buddy Holly"], "album2")).Select(song => song.Title));
    }

    private async Task<IReadOnlyList<LibraryAlbumFix>> ReadAsync(Guid owner) =>
        (await _links.ReadAsync(Context(owner), [Album])).GetValueOrDefault(Album) ?? [];

    private ProtocolExecutionContext Context(Guid owner) => new(ProtocolKind.Jellyfin, "main", owner.ToString(),
        new AllstarrPrincipal(owner, "jellyfin", "main", owner.ToString(), "Listener", owner == _administrator), "album-links", _clock.UtcNow.AddMinutes(10), default);

    private sealed class Clock : IPlatformClock
    {
        public DateTimeOffset UtcNow => new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }
}
