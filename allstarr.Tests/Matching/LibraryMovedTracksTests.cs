using System.Net;
using System.Text;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Jellyfin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class LibraryMovedTracksTests : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _hearted = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();
    private readonly FakeBackend _backend = new();

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using var db = _factory.CreateDbContext();
        db.Users.AddRange(User(_hearted, "ada"), User(_other, "ben"));
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task AMovedSongKeepsTheHeartAndPlaysOfTheListenerWhoHadThem()
    {
        await AddTrackAsync("old-item", "Music/Artist/Album/01 Song.flac", "Song", isrc: "USX9P0000001", duration: 200_000);
        _backend.Marks[_hearted] = [new("old-item", true, 5, _clock.UtcNow.AddDays(-1))];
        var moved = new LibraryMovedTracks(_factory, [_backend], _clock);
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        await MarkGoneAsync("old-item");
        _backend.Marks[_hearted] = [];
        await AddTrackAsync("new-item", "Music/Artist/Album (Deluxe)/01 Song.flac", "Song", isrc: "USX9P0000001", duration: 200_400);
        _clock.UtcNow += LibraryMovedTracks.MinimumInterval;
        var pass = await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        Assert.Equal(1, pass.Carried);
        var write = Assert.Single(_backend.Writes);
        Assert.Equal((_hearted, "new-item"), (write.Listener, write.Item));
        Assert.True(write.Change.Favorite);
        Assert.Equal(5, write.Change.PlayCount);
        await using var db = _factory.CreateDbContext();
        Assert.DoesNotContain(await db.LibraryListenerMarks.ToArrayAsync(), mark => mark.BackendItemId == "old-item");
    }

    [Fact]
    public async Task AnotherVersionOfTheSongNeverGetsTheHeart()
    {
        await AddTrackAsync("old-item", "Music/Artist/Album/01 Song.flac", "Song", isrc: null, duration: 200_000);
        _backend.Marks[_hearted] = [new("old-item", true, 0, null)];
        var moved = new LibraryMovedTracks(_factory, [_backend], _clock);
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        await MarkGoneAsync("old-item");
        _backend.Marks[_hearted] = [];
        await AddTrackAsync("live-item", "Music/Artist/Live/01 Song (Live).flac", "Song (Live)", isrc: null, duration: 260_000);
        await AddTrackAsync("edit-item", "Music/Artist/Single/01 Song.flac", "Song", isrc: null, duration: 180_000);
        _clock.UtcNow += LibraryMovedTracks.MinimumInterval;
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        Assert.Empty(_backend.Writes);
        await using var db = _factory.CreateDbContext();
        // The heart is kept while the song is gone, in case the moved file is indexed later.
        Assert.Null(Assert.Single(await db.LibraryListenerMarks.ToArrayAsync()).MovedToItemId);
    }

    [Fact]
    public async Task AnEmptyAnswerFromTheServerForgetsNoHearts()
    {
        await AddTrackAsync("old-item", "Music/Artist/Album/01 Song.flac", "Song", isrc: "USX9P0000004", duration: 200_000);
        await AddTrackAsync("kept-item", "Music/Artist/Album/02 Other.flac", "Other", isrc: "USX9P0000005", duration: 210_000);
        _backend.Marks[_hearted] = [new("old-item", true, 0, null), new("kept-item", true, 0, null)];
        var moved = new LibraryMovedTracks(_factory, [_backend], _clock);
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        // The library's disk wasn't there: the server lists nothing, and nobody has a heart on anything.
        _backend.Marks[_hearted] = [];
        _clock.UtcNow += LibraryMovedTracks.MinimumInterval;
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        // It comes back with a new id for one song; the other one is listed again without its heart.
        await MarkGoneAsync("old-item");
        await AddTrackAsync("new-item", "Music/Artist/Album/01 Song.flac", "Song", isrc: "USX9P0000004", duration: 200_000);
        _clock.UtcNow += LibraryMovedTracks.MinimumInterval;
        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.Where(row => row.BackendItemId == "kept-item")
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IndexedAt, _clock.UtcNow));
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        Assert.Equal("new-item", Assert.Single(_backend.Writes).Item);
        await using var after = _factory.CreateDbContext();
        Assert.DoesNotContain(await after.LibraryListenerMarks.ToArrayAsync(), mark => mark.BackendItemId == "kept-item");
    }

    [Fact]
    public async Task AHeartAlreadyOnTheNewCopyIsLeftAsItIs()
    {
        await AddTrackAsync("old-item", "Music/A/01 Song.flac", "Song", isrc: "USX9P0000002", duration: 200_000);
        _backend.Marks[_hearted] = [new("old-item", true, 0, null)];
        var moved = new LibraryMovedTracks(_factory, [_backend], _clock);
        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);
        await MarkGoneAsync("old-item");
        _backend.Marks[_hearted] = [];
        await AddTrackAsync("new-item", "Music/B/01 Song.flac", "Song", isrc: "USX9P0000002", duration: 200_000);
        _backend.Current["new-item"] = new("new-item", true, 0, null);
        _clock.UtcNow += LibraryMovedTracks.MinimumInterval;

        await moved.RunAsync(ProtocolKind.Jellyfin, "backend", default);

        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public void TwoCopiesOfTheSongLeaveTheOneWithTheOldFileName()
    {
        var old = Track("old", "Music/Album/03 Song.flac", "Song", "USX9P0000003", 200_000);
        var moved = Track("moved", "Music/Album (Remaster)/03 Song.flac", "Song", "USX9P0000003", 200_000);
        var copy = Track("copy", "Music/Best Of/11 Song.flac", "Song", "USX9P0000003", 200_000);

        Assert.Equal("moved", LibraryMovedTracks.Replacement(old, [moved, copy]));
        Assert.Null(LibraryMovedTracks.Replacement(old, [copy, Track("copy-2", "Music/Hits/02 Song.flac", "Song", "USX9P0000003", 200_000)]));
        Assert.False(LibraryMovedTracks.SameRecording(old, Track("part", "Music/Album/04 Song.flac", "Song, Part II", null, 200_000)));
        Assert.False(LibraryMovedTracks.SameRecording(old, Track("other", "Music/Album/03 Song.flac", "Song", "USX9P0000099", 200_000)));
    }

    [Fact]
    public void ASongWithoutAnArtistTagMovesOnlyWithItsFileNameOrIds()
    {
        var old = Track("old", "Music/One/Track 01.mp3", "Track 01", null, 200_000);
        old.Artist = string.Empty;
        var other = Track("other", "Music/Two/Untitled.mp3", "Track 01", null, 200_000);
        other.Artist = string.Empty;
        var renamedFolder = Track("moved", "Music/Three/Track 01.mp3", "Track 01", null, 200_000);
        renamedFolder.Artist = string.Empty;

        Assert.False(LibraryMovedTracks.SameRecording(old, other));
        Assert.True(LibraryMovedTracks.SameRecording(old, renamedFolder));
    }

    [Fact]
    public async Task JellyfinMarksAreReadPerListenerAndWrittenThroughTheCurrentRouteOnly()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = new Handler(async request =>
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            var path = request.RequestUri!.PathAndQuery;
            if (path.StartsWith("/UserItems/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (path.StartsWith("/Users/", StringComparison.Ordinal)) throw new InvalidOperationException("Older user route used: " + path);
            var json = path.Contains("Filters=IsFavorite", StringComparison.Ordinal)
                ? """{"Items":[{"Id":"a1","UserData":{"IsFavorite":true,"PlayCount":0}}]}"""
                : """{"Items":[{"Id":"a2","UserData":{"IsFavorite":false,"PlayCount":4,"LastPlayedDate":"2026-11-30T10:00:00Z"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });
        var marks = new JellyfinListenerMarks(new HttpClient(handler), new JellyfinSettings { Url = "http://jellyfin.test", ApiKey = "test-key" });
        var listener = User(_hearted, "ada");

        var read = await marks.ReadAsync(listener, default);
        var written = await marks.WriteAsync(listener, "a3", new(true, 4, null), default);

        Assert.Equal(["a1", "a2"], read!.Select(mark => mark.BackendItemId).Order());
        Assert.Equal(4, read!.Single(mark => mark.BackendItemId == "a2").PlayCount);
        Assert.All(requests.Where(item => item.Method == HttpMethod.Get), item => Assert.Contains("UserId=principal-ada", item.Path));
        Assert.True(written);
        var write = Assert.Single(requests, item => item.Method == HttpMethod.Post);
        Assert.Equal("/UserItems/a3/UserData?userId=principal-ada", write.Path);
        Assert.Equal("""{"IsFavorite":true,"PlayCount":4,"Played":true}""", write.Body);
    }

    private async Task AddTrackAsync(string item, string path, string title, string? isrc, long duration)
    {
        await using var db = _factory.CreateDbContext();
        var track = Track(item, path, title, isrc, duration);
        track.IndexedAt = _clock.UtcNow;
        db.LibraryTracks.Add(track);
        await db.SaveChangesAsync();
    }

    private async Task MarkGoneAsync(string item)
    {
        await using var db = _factory.CreateDbContext();
        await db.LibraryTracks.Where(row => row.BackendItemId == item)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.IndexedAt, LibraryTrackRecord.Gone));
    }

    private LibraryTrackRecord Track(string item, string path, string title, string? isrc, long duration) => new()
    {
        Id = Guid.CreateVersion7(),
        OwnerUserId = _hearted,
        BackendLibraryId = "music",
        Protocol = "jellyfin",
        BackendInstanceId = "backend",
        BackendItemId = item,
        FilePath = "/media/" + path,
        Title = title,
        Artist = "Artist",
        Isrc = isrc,
        DurationMilliseconds = duration,
        IndexedAt = _clock.UtcNow,
        SourceModifiedAt = _clock.UtcNow,
        UpdatedAt = _clock.UtcNow
    };

    private UserRecord User(Guid id, string name) => new()
    {
        Id = id,
        DisplayName = name,
        Enabled = true,
        BackendType = "jellyfin",
        BackendInstanceId = "backend",
        BackendPrincipalId = "principal-" + name,
        CreatedAt = _clock.UtcNow,
        UpdatedAt = _clock.UtcNow
    };

    private sealed class FakeBackend : ILibraryListenerMarksBackend
    {
        public Dictionary<Guid, ListenerMark[]> Marks { get; } = [];
        public Dictionary<string, ListenerMark> Current { get; } = [];
        public List<(Guid Listener, string Item, ListenerMarkChange Change)> Writes { get; } = [];
        public ProtocolKind Protocol => ProtocolKind.Jellyfin;
        public bool CarriesPlays => true;

        public Task<IReadOnlyList<ListenerMark>?> ReadAsync(UserRecord listener, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ListenerMark>?>(Marks.GetValueOrDefault(listener.Id) ?? []);

        public Task<ListenerMark?> ReadItemAsync(UserRecord listener, string backendItemId, CancellationToken token) =>
            Task.FromResult<ListenerMark?>(Current.GetValueOrDefault(backendItemId) ?? new(backendItemId, false, 0, null));

        public Task<bool> WriteAsync(UserRecord listener, string backendItemId, ListenerMarkChange change, CancellationToken token)
        {
            Writes.Add((listener.Id, backendItemId, change));
            return Task.FromResult(true);
        }
    }

    private sealed class Clock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }
}
