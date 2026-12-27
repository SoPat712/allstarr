using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed class JellyfinLibraryRefresherTests
{
    private const string Song = "Amber Choir/Harbor (2020)/01 - Low Tide.flac";

    [Fact]
    public async Task ANewSongOfAKnownAlbum_RefreshesOnlyTheAlbumsFolder()
    {
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)", "/music/Amber Choir/Slate (2021)", "/music/Choir");

        Assert.True((await jellyfin.RefreshAsync(Song)).Accepted);

        Assert.Equal(["/music/Amber Choir/Harbor (2020)"], jellyfin.Refreshed);
        Assert.Equal(0, jellyfin.LibraryScans);
    }

    [Fact]
    public async Task ANewAlbumOfAKnownArtist_RefreshesTheArtistsFolder()
    {
        var jellyfin = new Jellyfin("/music/Amber Choir/Slate (2021)", "/music/The Amber Choir/Harbor (2020)");

        await jellyfin.RefreshAsync(Song, "Amber Choir/Harbor (2020)/02 - High Tide.flac");

        Assert.Equal(["/music/Amber Choir"], jellyfin.Refreshed);
        Assert.Equal(0, jellyfin.LibraryScans);
    }

    [Fact]
    public async Task ANewArtist_ScansTheLibraryWithoutWaiting()
    {
        var jellyfin = new Jellyfin("/music/Cedar Fields/Slate (2021)");

        await jellyfin.RefreshAsync(Song);
        // One new artist among the added songs needs the scan, which finds the others too.
        await jellyfin.RefreshAsync("Cedar Fields/Slate (2021)/01 - Dusk.flac", Song);
        // So does a song right in the library's own folder.
        await jellyfin.RefreshAsync("01 - Dusk.flac");

        Assert.Empty(jellyfin.Refreshed);
        Assert.Equal(3, jellyfin.LibraryScans);
        Assert.Equal(TimeSpan.Zero, jellyfin.Waited);
    }

    [Fact]
    public async Task ASongItsFolderDoesNotShow_IsFoundByScanningTheLibrary()
    {
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)") { Lists = _ => false };

        Assert.True((await jellyfin.RefreshAsync(Song)).Accepted);

        Assert.Equal(["/music/Amber Choir/Harbor (2020)"], jellyfin.Refreshed);
        Assert.Equal(1, jellyfin.LibraryScans);
        Assert.InRange(jellyfin.Waited, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12));
    }

    [Fact]
    public async Task OneMissingSongOfSeveral_ScansTheLibrary()
    {
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)") { Lists = path => path.Contains("Low Tide", StringComparison.Ordinal) };

        await jellyfin.RefreshAsync(Song, "Amber Choir/Harbor (2020)/02 - High Tide.flac");

        Assert.Equal(1, jellyfin.LibraryScans);
    }

    [Fact]
    public async Task ASongWhoseFileWasReplaced_IsReadAgainWithoutTheOldFilesIds()
    {
        const string path = "/music/" + Song;
        var asked = new List<string>();
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)")
        { Replaced = path, Fails = request => { asked.Add(request.Method + request.RequestUri!.Query); return null; } };

        Assert.True((await jellyfin.RefreshAsync(Song)).Accepted);

        Assert.Equal([path], jellyfin.Refreshed);
        Assert.Equal(0, jellyfin.LibraryScans);
        Assert.Equal("""{"Name":"Low Tide","Genres":["Folk"],"ProviderIds":{"MusicBrainzAlbum":"album"}}""", jellyfin.Edited);
        Assert.Equal("GET?userId=principal", asked[0]);
        Assert.Contains("MetadataRefreshMode=FullRefresh", asked[^1]);
        Assert.Contains("ReplaceAllMetadata=true", asked[^1]);
        Assert.Contains("ReplaceAllImages=false", asked[^1]);

        // It is read again even when the server keeps the ids.
        var strict = new Jellyfin("/music/Amber Choir/Harbor (2020)")
        { Replaced = path, Fails = request => request is { Method.Method: "POST", RequestUri.Query: "" } ? HttpStatusCode.Forbidden : null };
        Assert.True((await strict.RefreshAsync(Song)).Accepted);
        Assert.Equal([path], strict.Refreshed);

        // A server that no longer has the song by that id looks in its folder.
        var renamed = new Jellyfin("/music/Amber Choir/Harbor (2020)")
        { Replaced = path, Fails = request => request.RequestUri!.Query.Contains("userId", StringComparison.Ordinal) ? HttpStatusCode.NotFound : null };
        await renamed.RefreshAsync(Song);
        Assert.Equal(["/music/Amber Choir/Harbor (2020)"], renamed.Refreshed);
    }

    [Theory]
    [InlineData("GET", HttpStatusCode.InternalServerError)]
    [InlineData("GET", HttpStatusCode.OK)]
    [InlineData("POST", HttpStatusCode.NotFound)]
    [InlineData("POST", HttpStatusCode.Forbidden)]
    public async Task AFolderRequestThatFails_ScansTheLibrary(string method, HttpStatusCode status)
    {
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)")
        { Fails = request => request.Method.Method == method && !request.RequestUri!.AbsolutePath.StartsWith("/Items/music/", StringComparison.Ordinal) ? status : null };

        Assert.True((await jellyfin.RefreshAsync(Song)).Accepted);

        Assert.Empty(jellyfin.Refreshed);
        Assert.Equal(1, jellyfin.LibraryScans);
    }

    [Fact]
    public async Task ASlowJellyfin_IsGivenTimeToReadTheSongsTags()
    {
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)") { ReadsAfter = TimeSpan.FromSeconds(3) };

        await jellyfin.RefreshAsync(Song);

        Assert.Equal(0, jellyfin.LibraryScans);
        Assert.InRange(jellyfin.Waited, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6));

        // A song that is listed needs no scan, even when its file takes longer to read.
        var slower = new Jellyfin("/music/Amber Choir/Harbor (2020)") { ReadsAfter = TimeSpan.FromMinutes(1) };
        await slower.RefreshAsync(Song);
        Assert.Equal(0, slower.LibraryScans);
        Assert.InRange(slower.Waited, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12));
    }

    [Fact]
    public async Task AnArtistInTwoFoldersOfTheLibrary_RefreshesBoth()
    {
        // The new album belongs under either; the song shows wherever it was put.
        var jellyfin = new Jellyfin("/music/Amber Choir/Harbor (2020)", @"D:\more music\Amber Choir\Slate (2021)");

        await jellyfin.RefreshAsync(Song);

        Assert.Equal(["/music/Amber Choir/Harbor (2020)", "D:/more music/Amber Choir"], jellyfin.Refreshed.Order(StringComparer.Ordinal));
        Assert.Equal(0, jellyfin.LibraryScans);
    }

    [Fact]
    public async Task SongsInMoreFoldersThanAreWorthAsking_ScanTheLibrary()
    {
        var albums = Enumerable.Range(1, 21).Select(number => $"Artist {number}/Album").ToArray();
        var jellyfin = new Jellyfin(albums.Select(album => "/music/" + album).ToArray());

        await jellyfin.RefreshAsync(albums.Select(album => album + "/01 - Dusk.flac").ToArray());

        Assert.Empty(jellyfin.Refreshed);
        Assert.Equal(1, jellyfin.LibraryScans);
    }

    [Fact]
    public async Task TheRefreshJob_NamesTheNewFilesOnlyWhenItKnowsThemAll()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new DbFactory(database.Options);
        var user = Guid.CreateVersion7();
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new UserRecord
            {
                Id = user,
                DisplayName = "Owner",
                Enabled = true,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var refresher = new NotingRefresher();
        var handler = new BackendLibraryRefreshJobHandler(factory, new([refresher]), new SystemPlatformClock(), new TestBackendLibraryAccess(factory, "music"));
        var (added, held, unnamed) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        async Task<IReadOnlyCollection<string>> PlacedFor(params Guid[] recordings)
        {
            var payload = new BackendLibraryRefreshJobPayload("music", "backend", "principal")
            { RecordingIds = recordings, Placed = new() { [added] = Song }, Known = new() { [held] = "library-item" } };
            var claim = new DurableJobClaim(Guid.CreateVersion7(), 1, "library.refresh", JsonSerializer.SerializeToElement(payload),
                user, null, null, JsonSerializer.SerializeToElement(new { }), "correlation");
            var result = await handler.ExecuteAsync(new(claim, new ServiceCollection().BuildServiceProvider()), default);
            Assert.Equal(DurableJobCompletionKind.Succeeded, result.Kind);
            return refresher.Last!.Placed;
        }

        Assert.Equal([Song], await PlacedFor(added));
        Assert.Equal([Song], await PlacedFor(added, held));
        Assert.Empty(await PlacedFor(added, unnamed));
    }

    // A Jellyfin that knows the folders it is given and lists a new song once the song's folder was refreshed.
    private sealed class Jellyfin : HttpMessageHandler
    {
        private readonly List<string> known = [];
        private readonly HurriedTime time = new();
        private string[] placed = [];
        private DateTimeOffset? asked;
        public List<string> Refreshed { get; } = [];
        public int LibraryScans { get; private set; }
        public TimeSpan Waited => time.Now - DateTimeOffset.UnixEpoch;
        public Func<string, bool> Lists { get; init; } = _ => true;
        public string? Replaced { get; init; }
        public string? Edited { get; private set; }
        public TimeSpan ReadsAfter { get; init; } = TimeSpan.FromMilliseconds(100);
        public Func<HttpRequestMessage, HttpStatusCode?> Fails { get; init; } = _ => null;

        public Jellyfin(params string[] albums)
        {
            foreach (var album in albums)
            {
                var artist = album[..album.LastIndexOfAny(['/', '\\'])];
                if (artist is not "/music" && !known.Contains(artist)) known.Add(artist);
                known.Add(album);
            }
        }

        public Task<BackendLibraryRefreshResult> RefreshAsync(params string[] songs)
        {
            placed = songs;
            return new JellyfinLibraryRefresher(new HttpClient(this), new JellyfinSettings { Url = "https://jellyfin.test", ApiKey = "secret" }, time)
                .RefreshAsync(new(ProtocolKind.Jellyfin, "backend", "principal", new AllstarrPrincipal(Guid.CreateVersion7(), "jellyfin", "backend",
                    "principal", "Owner", false), "refresh-test", DateTimeOffset.UtcNow.AddMinutes(5), default), new("music") { Placed = songs, ReplacedItemId = Replaced == null ? null : Id(Replaced) }, default);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Fails(request) is { } status) return new HttpResponseMessage(status) { Content = new StringContent("<html>") };
            var address = request.RequestUri!.AbsolutePath.Split('/');
            if (request.Method == HttpMethod.Post)
            {
                var item = Uri.UnescapeDataString(address[2]);
                if (address.Length == 3) Edited = await request.Content!.ReadAsStringAsync(cancellationToken);
                else if (item == "music") LibraryScans++;
                else { Refreshed.Add(Path(item).Replace('\\', '/')); asked = time.Now; }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (address.Length == 3)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {"Name":"Low Tide","Genres":["Folk"],
                     "ProviderIds":{"MusicBrainzAlbum":"album","MusicBrainzRecording":"old-recording","MusicBrainzTrack":"old-track"}}
                    """, Encoding.UTF8, "application/json")
                };
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var parent = query["ParentId"].ToString();
            var items = query.ContainsKey("Recursive")
                ? asked == null ? [] : placed.Where(Lists).Select(song => Entry("song", "/music/" + song, time.Now - asked >= ReadsAfter))
                : known.Where(folder => parent == "music" ? !known.Contains(folder[..folder.LastIndexOfAny(['/', '\\'])])
                    : folder[..folder.LastIndexOfAny(['/', '\\'])] == Path(parent)).Select(folder => Entry(Id(folder), folder, false));
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(new { Items = items }), Encoding.UTF8, "application/json") };
        }

        private static object Entry(string id, string path, bool read) => new { Id = id, Path = path, RunTimeTicks = read ? 1000 : (long?)null };
        private static string Id(string path) => Convert.ToHexString(Encoding.UTF8.GetBytes(path));
        private static string Path(string id) => Encoding.UTF8.GetString(Convert.FromHexString(id));
    }

    // Every wait passes at once and moves the clock on by its length.
    private sealed class HurriedTime : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Now += dueTime;
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Passed();
        }

        private sealed class Passed : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class NotingRefresher : IBackendLibraryRefresher
    {
        public BackendLibraryRefreshRequest? Last { get; private set; }
        public ProtocolKind Protocol => ProtocolKind.Jellyfin;
        public Task<BackendLibraryRefreshResult> RefreshAsync(ProtocolExecutionContext context, BackendLibraryRefreshRequest request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(new BackendLibraryRefreshResult(true));
        }
    }

    private sealed class DbFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
