using System.Text.Json.Nodes;
using System.Threading.Channels;
using allstarr.Controllers.ClientApi;
using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class RankedSearchRecordingRowsTests
{
    [Fact]
    public async Task ServiceCopiesWithTheSameIsrcAreOneRowAndLookalikesStayApart()
    {
        await using var search = new Search(["songs"]);
        await search.AddAsync("deezer", Song("ext-deezer-song-1", "deezer", "Walk", "Walk", 152, "GBAHT2100001"));
        // Song 3 has Walk's title, artist and length on another album without an ISRC: not proven, so its own row.
        var copy = Song("ext-tidal-song-2", "tidal", "Walk", "vertigo", 153, "GBAHT2100001");
        var lookalike = Song("ext-tidal-song-3", "tidal", "Walk", "One Foot In Front Of The Other", 152);
        var live = Song("ext-tidal-song-4", "tidal", "Walk (Live)", "Walk", 160, "GBAHT2100009");
        await search.AddAsync("tidal", copy, lookalike, live);

        var songs = (await search.FinalAsync())["sections"]!["songs"]!.AsArray();

        Assert.Equal(["ext-deezer-song-1", "ext-tidal-song-3", "ext-tidal-song-4"], songs.Select(Id).Order(StringComparer.Ordinal).ToArray());
        var walk = songs.Single(row => Id(row) == "ext-deezer-song-1")!;
        Assert.Equal([("deezer", "ext-deezer-song-1"), ("tidal", "ext-tidal-song-2")], Copies(walk));
        Assert.Equal("deezer", walk["source"]!.GetValue<string>());
        Assert.All(songs.Where(row => Id(row) != "ext-deezer-song-1"), row => Assert.Null(row!["alsoOn"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASongTypedWithAGuestOnlyOneServiceNamesIsFoundWhicheverCopyLeads(bool titled)
    {
        await using var search = new Search(["songs"], query: "walk dua lipa");
        await search.AddAsync("deezer", Song("ext-deezer-song-1", "deezer", "Walk", "Walk", 152, "GBAHT2100001"),
            Song("ext-deezer-song-9", "deezer", "Walk Dua", "Other", 200));
        var named = Song("ext-tidal-song-2", "tidal", titled ? "Walk (feat. Dua Lipa)" : "Walk", "Walk", 152, "GBAHT2100001");
        if (!titled) named.Song!.Artists = ["Griff", "Dua Lipa"];
        await search.AddAsync("tidal", named);

        var songs = (await search.FinalAsync())["sections"]!["songs"]!.AsArray();

        Assert.Equal(["ext-deezer-song-1", "ext-deezer-song-9"], songs.Select(Id));
        Assert.Equal([("deezer", "ext-deezer-song-1"), ("tidal", "ext-tidal-song-2")], Copies(songs[0]!));
    }

    [Theory]
    [InlineData("deezer", "ext-deezer-song-123")]
    [InlineData("spotiflac-deezer", "ext-spotiflac-deezer-song-deezer:123")]
    public async Task TwoSourcesCopiesOfOneServiceSongAreOneRowLedByTheSourceFirstInTheOrder(string first, string expected)
    {
        await using var search = new Search(["songs"], [first, first == "deezer" ? "spotiflac-deezer" : "deezer"]);
        // The extension answers first, without a length, so only the service id it names proves the two are one song.
        await search.AddAsync("spotiflac-deezer", Row("ext-spotiflac-deezer-song-deezer:123", "spotiflac-deezer", "songs", new Song
        {
            Id = "ext-spotiflac-deezer-song-deezer:123",
            ExternalProvider = "spotiflac-deezer",
            ExternalId = "deezer:123",
            Title = "Walk",
            Artist = "Griff"
        }, null));
        await search.AddAsync("deezer", Row("ext-deezer-song-123", "deezer", "songs", new Song
        {
            Id = "ext-deezer-song-123",
            ExternalProvider = "deezer",
            ExternalId = "123",
            Title = "Walk",
            Artist = "Griff",
            Album = "Walk",
            Duration = 152
        }, null));

        var row = Assert.Single((await search.FinalAsync())["sections"]!["songs"]!.AsArray())!;

        Assert.Equal(expected, Id(row));
        Assert.Equal(2, Copies(row).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASongAlreadyKnownKeepsItsRowWhicheverSourceAnswersFirst(bool knownFirst)
    {
        await using var search = new Search(["songs"], ["apple", "deezer"]);
        var known = Song("ext-spotify-song-known", "deezer", "Walk", "Walk", 152, "GBAHT2100001");
        known.Song!.CanonicalRecordingId = Guid.NewGuid();
        // The source first in the order lists a copy nothing links to the known song yet.
        var copy = Song("ext-apple-song-1", "apple", "Walk", "vertigo", 152, "GBAHT2100001");
        foreach (var row in knownFirst ? new[] { known, copy } : [copy, known])
            await search.AddAsync(ReferenceEquals(row, known) ? "deezer" : "apple", row);

        var walk = Assert.Single((await search.FinalAsync())["sections"]!["songs"]!.AsArray())!;

        Assert.Equal("ext-spotify-song-known", Id(walk));
        Assert.Equal([("deezer", "ext-spotify-song-known"), ("apple", "ext-apple-song-1")], Copies(walk));
    }

    [Fact]
    public async Task OneServicesCopiesOfARecordingAreOneRowWithoutAlsoOn()
    {
        await using var search = new Search(["songs"]);
        await search.AddAsync("apple", Song("ext-apple-song-1", "apple", "Into The Walls", "Vertigo", 188, "GBAHT2400001"),
            Song("ext-apple-song-2", "apple", "Into The Walls", "Vertigo (Tour Edition)", 188, "GBAHT2400001"));

        var row = Assert.Single((await search.FinalAsync())["sections"]!["songs"]!.AsArray())!;

        Assert.Equal("ext-apple-song-1", Id(row));
        Assert.Null(row["alsoOn"]);
    }

    [Fact]
    public async Task LibraryCopyTakesThePlaceOfEveryServiceRowProvenToBeIt()
    {
        await using var search = new Search(["songs"]);
        await search.AddAsync("deezer", Song("ext-deezer-song-1", "deezer", "Walk", "Walk", 152));
        // Allstarr matched this copy to the library song, though nothing in its metadata ties it to Deezer's.
        await search.AddAsync("tidal", Song("ext-tidal-song-2", "tidal", "Walk", "vertigo", 153) with { LibraryCopy = "lib-walk" });
        var native = new NativeMusicItem<object>(MusicItemKind.Song, "lib-walk", "Walk", "Griff", new object())
        { AlbumText = "Walk", DurationSeconds = 152 };
        await search.AddLibraryAsync(new RankedSearchRow(new JsonObject
        {
            ["Id"] = "lib-walk",
            ["Name"] = "Walk",
            ["score"] = 100d,
            ["source"] = "jellyfin",
            ["sourceName"] = "Jellyfin"
        }, "songs", Native: native));

        var final = await search.FinalAsync();

        var walk = Assert.Single(final["sections"]!["songs"]!.AsArray())!;
        Assert.Equal("lib-walk", Id(walk));
        Assert.Equal([("jellyfin", "lib-walk"), ("deezer", "ext-deezer-song-1"), ("tidal", "ext-tidal-song-2")], Copies(walk));
        Assert.Equal("lib-walk", Id(final["top"]));
        Assert.Equal(["lib-walk"], final["items"]!.AsArray().Select(Id).ToArray());
    }

    [Fact]
    public async Task AnotherServicesCopyOfAReleaseJoinsItAndLibraryAlbumsStayApart()
    {
        const string title = "I just wanna make a lot of money, be my own housewife";
        await using var search = new Search(["albums"]);
        await search.AddAsync("apple", Album("ext-apple-album-1", "apple", title + " - Single"));
        await search.AddAsync("deezer", Album("ext-deezer-album-2", "deezer", title), Album("ext-deezer-album-3", "deezer", title + " (Remixes)"));
        var native = new NativeMusicItem<object>(MusicItemKind.Album, "lib-album", title, "AT Musica", new object());
        await search.AddLibraryAsync(new RankedSearchRow(new JsonObject
        {
            ["Id"] = "lib-album",
            ["Name"] = title,
            ["score"] = 100d,
            ["source"] = "jellyfin",
            ["sourceName"] = "Jellyfin"
        }, "albums", Native: native));

        var albums = (await search.FinalAsync())["sections"]!["albums"]!.AsArray();

        Assert.Equal(["ext-apple-album-1", "ext-deezer-album-3", "lib-album"], albums.Select(Id).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal([("apple", "ext-apple-album-1"), ("deezer", "ext-deezer-album-2")], Copies(albums.Single(row => Id(row) == "ext-apple-album-1")!));
    }

    [Fact]
    public async Task ExplicitAndCleanEditionsStayApartAndSayWhichIsWhich()
    {
        const string title = "I Just Got A Lot On My Shoulders";
        await using var search = new Search(["albums"]);
        var explicitEdition = Album("ext-apple-album-1", "apple", title, true);
        explicitEdition.Item["Name"] = title + " [A]";
        await search.AddAsync("apple", explicitEdition, Album("ext-apple-album-2", "apple", title, false));
        // Another service's explicit edition joins Apple's explicit one; an album with one edition listed keeps its title.
        await search.AddAsync("deezer", Album("ext-deezer-album-3", "deezer", title, true), Album("ext-deezer-album-4", "deezer", "Other", true));

        var albums = (await search.FinalAsync())["sections"]!["albums"]!.AsArray();

        Assert.Equal([("ext-apple-album-1", title + " (Explicit) [A]"), ("ext-apple-album-2", title + " (Clean)"), ("ext-deezer-album-4", "Other")],
            albums.Select(row => (Id(row), row!["Name"]!.GetValue<string>())).OrderBy(row => row.Item1, StringComparer.Ordinal).ToArray());
        Assert.Equal([("apple", "ext-apple-album-1"), ("deezer", "ext-deezer-album-3")], Copies(albums.Single(row => Id(row) == "ext-apple-album-1")!));
    }

    private static RankedSearchRow Song(string id, string source, string title, string album, int duration, string? isrc = null) =>
        Row(id, source, "songs", new Song { Id = id, Title = title, Artist = "Griff", Album = album, Duration = duration, Isrc = isrc }, null);

    private static RankedSearchRow Album(string id, string source, string title, bool? isExplicit = null) =>
        Row(id, source, "albums", null, new Album { Id = id, Title = title, Artist = "AT Musica", Year = 2025, SongCount = 1, IsExplicit = isExplicit });

    private static RankedSearchRow Row(string id, string source, string section, Song? song, Album? album) => new(new JsonObject
    {
        ["Id"] = id,
        ["Name"] = song?.Title ?? album!.Title,
        ["score"] = 100d,
        ["source"] = source,
        ["sourceName"] = source
    }, section, Song: song, Album: album);

    private static string Id(JsonNode? row) => row!["Id"]!.GetValue<string>();

    private static (string, string)[] Copies(JsonNode row) => row["alsoOn"]!.AsArray()
        .Select(entry => (entry!["source"]!.GetValue<string>(), entry["id"]!.GetValue<string>())).ToArray();

    private sealed class Search : IAsyncDisposable
    {
        private readonly Channel<JsonNode> emitted = Channel.CreateUnbounded<JsonNode>();
        private readonly RankedSearchSnapshots snapshots;
        private readonly Task running;

        internal Search(IReadOnlyList<string> sections, IReadOnlyList<string>? sourceOrder = null, string query = "walk griff")
        {
            snapshots = new(query, 20, sections, "deezer", new ManualTimeProvider(),
                (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; },
                sourceOrder: sourceOrder);
            running = snapshots.RunAsync(CancellationToken.None);
        }

        internal Task AddAsync(string provider, params RankedSearchRow[] rows) => snapshots.AddAsync(provider, rows, CancellationToken.None);

        internal Task AddLibraryAsync(params RankedSearchRow[] rows) => snapshots.AddLibraryAsync(rows, CancellationToken.None);

        internal async Task<JsonNode> FinalAsync()
        {
            snapshots.Complete([]);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            JsonNode? last = null;
            while (emitted.Reader.TryRead(out var value)) last = value;
            Assert.True(last!["done"]!.GetValue<bool>());
            return last;
        }

        public async ValueTask DisposeAsync()
        {
            snapshots.Complete([]);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
