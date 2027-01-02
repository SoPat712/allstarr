using System.Text.Json.Nodes;
using System.Threading.Channels;
using allstarr.Controllers.ClientApi;
using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class RankedSearchSnapshotsTests
{
    [Fact]
    public async Task RankedMixedItemsMatchMergedRankingStayCappedAndKeepTheirIds()
    {
        const string query = "say now";
        var song = new Song { Id = "song", Title = "Brick By Brick", Artist = "Say Now", Duration = 200 };
        var album = new Album { Id = "album", Title = "Release", Artist = "Say Now" };
        var artist = new Artist { Id = "artist", Name = "Say Now" };
        var playlist = new ExternalPlaylist { Id = "playlist", Name = "Say Now", CuratorName = "Curator" };
        var rows = new[]
        {
            Row(song.Id, "songs", SearchRelevanceRanker.ScoreSong(query, song), song: song),
            Row(album.Id, "albums", SearchRelevanceRanker.ScoreAlbum(query, album), album: album),
            Row(artist.Id, "artists", SearchRelevanceRanker.Score(query, artist.Name), artist.Name),
            Row(playlist.Id, "playlists", SearchRelevanceRanker.Score(query, playlist.Name, playlist.CuratorName), playlist: playlist)
        };
        var merged = new MusicSearchResult<object>([new() { Song = song }],
            [new() { Album = album }, new() { Playlist = playlist }], [new() { Artist = artist }]);
        static string[] Together(MusicSearchResult<object> lists) => MusicSearchService.RankTogether(query, lists)
            .Select(entry => entry.Artist?.Id ?? entry.Album?.Id ?? entry.Playlist?.Id ?? entry.Song!.Id).Take(4).ToArray();
        var late = new Song { Id = "near-tie", Title = "Supermarket", Artist = "Say Now", Duration = 200, Isrc = "USAA12345678" };
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots(query, 4, ["songs", "albums", "artists", "playlists"], "preferred", clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("first", rows, CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        var first = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Together(merged), first["items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()));
        Assert.Contains(first["items"]!.AsArray(), item => item!["Id"]!.GetValue<string>() == first["top"]!["Id"]!.GetValue<string>());
        await snapshots.AddAsync("last", [Row(late.Id, "songs", 96, song: late)], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var final = await emitted.Reader.ReadAsync();
        Assert.Equal(4, final["items"]!.AsArray().Count);
        Assert.Equal(Together(merged with { Songs = [new() { Song = late }, .. merged.Songs] }), final["items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()));
        Assert.All(final["items"]!.AsArray(), item => Assert.NotNull(item!["score"]));
    }

    [Fact]
    public async Task RankedSnapshotsHoldCoalesceRerankAndAlwaysFlushTheFinalState()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<(DateTimeOffset At, JsonNode Value)>();
        var snapshots = new RankedSearchSnapshots("say now", 2, ["songs", "artists"], "preferred", clock,
            (value, _) =>
            {
                emitted.Writer.TryWrite((clock.GetUtcNow(), RankedSearchSnapshotJson.Of(value)));
                return Task.CompletedTask;
            });
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("fast", [Row("loose", "songs", 60), Row("near", "artists", 95, "Say Now Club")], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(399));
        Assert.False(emitted.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var first = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, first.Value["revision"]!.GetValue<int>());
        Assert.Equal("near", first.Value["top"]!["Id"]!.GetValue<string>());
        Assert.Null(first.Value["late"]);
        await snapshots.AddAsync("preferred", [Row("brick", "songs", 95, song:
            new Song { Id = "brick", Title = "Brick By Brick", Artist = "Say Now", Duration = 200 }),
            Row("exact", "artists", 100, "Say Now")], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(250));
        clock.Advance(TimeSpan.FromMilliseconds(249));
        Assert.False(emitted.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var second = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, second.Value["revision"]!.GetValue<int>());
        Assert.Equal("brick", second.Value["sections"]!["songs"]![0]!["Id"]!.GetValue<string>());
        Assert.Equal("exact", second.Value["top"]!["Id"]!.GetValue<string>());
        Assert.Equal(["fast", "preferred"], second.Value["providers"]!.AsArray().Select(value => value!.GetValue<string>()));
        await snapshots.AddAsync("third", [Row("near-tie", "songs", 96, song:
            new Song { Id = "near-tie", Title = "Supermarket", Artist = "Say Now", Duration = 200, Isrc = "USAA12345678" }),
            Row("another-exact", "artists", 100, "SAY NOW")], CancellationToken.None);
        await snapshots.AddAsync("fourth", [], CancellationToken.None);
        snapshots.Complete(["late-provider"]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var final = await emitted.Reader.ReadAsync();
        Assert.Equal(3, final.Value["revision"]!.GetValue<int>());
        Assert.True(final.Value["done"]!.GetValue<bool>());
        Assert.Equal("late-provider", final.Value["late"]![0]!.GetValue<string>());
        Assert.Equal("exact", final.Value["top"]!["Id"]!.GetValue<string>());
        Assert.Equal(["fast", "preferred", "third", "fourth"], final.Value["providers"]!.AsArray().Select(value => value!.GetValue<string>()));
        Assert.Equal(["near-tie", "brick"], final.Value["sections"]!["songs"]!.AsArray().Select(value => value!["Id"]!.GetValue<string>()));
        Assert.Equal(["songs", "artists"], final.Value["sections"]!.AsObject().Select(pair => pair.Key));
        Assert.All(final.Value["sections"]!.AsObject(), section => Assert.True(section.Value!.AsArray().Count <= 2));
        Assert.True(second.At - first.At >= TimeSpan.FromMilliseconds(250));
        Assert.Equal(second.At, final.At);
    }

    [Fact]
    public async Task RankedSnapshotsReleaseEarlyOnlyAfterThePreferredProviderAndAnotherAnswer()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("say now", 1, ["songs"], "preferred", clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("other", [Row("old", "songs", 60)], CancellationToken.None);
        await snapshots.AddAsync("third", [], CancellationToken.None);
        Assert.False(emitted.Reader.TryRead(out _));
        await snapshots.AddAsync("preferred", [Row("best", "songs", 95), Row("unrequested", "artists", 100, "Say Now")], CancellationToken.None);
        var first = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DateTimeOffset.UnixEpoch, clock.GetUtcNow());
        Assert.Equal("best", first["top"]!["Id"]!.GetValue<string>());
        Assert.Equal(["songs"], first["sections"]!.AsObject().Select(pair => pair.Key));
        Assert.Single(first["sections"]!["songs"]!.AsArray());
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await emitted.Reader.ReadAsync())["done"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RankedSnapshotsSlowLibrarySearchEmitsExternalFirstThenIncludesLibraryOnArrival()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("juice wrld", 20, ["artists"], "preferred", clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);

        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("preferred", [Row("ext-baby", "artists", 95, "BABY juice WRLD [A]")], CancellationToken.None);
        await snapshots.AddAsync("other", [], CancellationToken.None);

        var first = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, first["revision"]!.GetValue<int>());
        Assert.Equal("ext-baby", first["top"]!["Id"]!.GetValue<string>());

        var libraryArtist = new NativeMusicItem<object>(MusicItemKind.Artist, "lib-juice", "Juice WRLD", null, new object());
        var libRow = new RankedSearchRow(new JsonObject { ["Id"] = "lib-juice", ["Name"] = "Juice WRLD", ["score"] = 100d },
            "artists", Native: libraryArtist);
        await snapshots.AddLibraryAsync([libRow], CancellationToken.None);

        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));

        var second = await emitted.Reader.ReadAsync();
        Assert.Equal(2, second["revision"]!.GetValue<int>());
        Assert.Equal("lib-juice", second["top"]!["Id"]!.GetValue<string>());
        Assert.True(second["done"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RankedSnapshotsPutNewRowsWhereTheyBelongWhateverIsAlreadyListed()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("query", 10, ["songs"], "missing", clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("first", [Row("a", "songs", 60)], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await snapshots.AddAsync("second", [Row("b", "songs", 64), Row("c", "songs", 68), Row("d", "songs", 72)], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var final = await emitted.Reader.ReadAsync();
        Assert.Equal(["d", "c", "b", "a"], final["sections"]!["songs"]!.AsArray().Select(row => row!["Id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task RankedSnapshotsCompleteBeforeTheFirstPaintTimerWhenAllProvidersHaveAnswered()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<JsonNode>();
        var snapshots = new RankedSearchSnapshots("query", 10, ["songs"], "only", clock,
            (value, _) => { emitted.Add(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);
        await snapshots.AddAsync("only", [Row("song", "songs", 95)], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(Assert.Single(emitted)["done"]!.GetValue<bool>());
        Assert.Equal(DateTimeOffset.UnixEpoch, clock.GetUtcNow());
    }

    [Fact]
    public async Task RankedSnapshotsStillPublishTheFinalStateWhenWhatTheyWaitForOutlastsTheWaitLimit()
    {
        // The refresh never finishes on its own, as a read held up behind a busy server would not in time.
        var clock = new ManualTimeProvider();
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emitted = new List<(JsonNode Value, bool WaitEnded)>();
        var snapshots = new RankedSearchSnapshots("query", 10, ["songs"], "only", clock,
            (value, token) => { emitted.Add((RankedSearchSnapshotJson.Of(value), token.IsCancellationRequested)); return Task.CompletedTask; },
            async (_, token) =>
            {
                refreshing.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        using var waitLimit = new CancellationTokenSource();
        var running = snapshots.RunAsync(CancellationToken.None, waitLimit.Token);
        await snapshots.AddAsync("only", [Row("song", "songs", 95)], CancellationToken.None);
        snapshots.Complete(["slow"]);
        await refreshing.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Empty(emitted);

        await waitLimit.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(4));
        var (final, waitEnded) = Assert.Single(emitted);
        Assert.True(final["done"]!.GetValue<bool>());
        Assert.Equal("slow", Assert.Single(final["late"]!.AsArray())!.GetValue<string>());
        Assert.Equal("song", Assert.Single(final["sections"]!["songs"]!.AsArray())!["Id"]!.GetValue<string>());
        // The publisher is told the wait is over, so it waits for nothing more either.
        Assert.True(waitEnded);
    }

    [Fact]
    public async Task RankedSnapshotsGiveTheSameRowsWhicheverServiceAnswersFirst()
    {
        static Song Copy(string id, string album) =>
            new() { Id = id, Title = "Get Lucky", Artist = "Daft Punk", Album = album, Duration = 369, Isrc = "USQX91300108" };
        RankedSearchRow[] Answer(string source) =>
        [
            ServiceRow(source + "-lucky", source, Copy(source + "-lucky", "Random Access Memories")),
            ServiceRow(source + "-edit", source, new Song { Id = source + "-edit", Title = "Get Lucky", Artist = "Daft Punk",
                Album = source + " single", Duration = 248 })
        ];
        var finals = new List<JsonNode>();
        foreach (var order in new[] { new[] { "deezer", "tidal", "ytmusic" }, ["ytmusic", "deezer", "tidal"], ["tidal", "ytmusic", "deezer"] })
        {
            var clock = new ManualTimeProvider();
            var emitted = Channel.CreateUnbounded<JsonNode>();
            var snapshots = new RankedSearchSnapshots("get lucky", 10, ["songs"], "tidal", clock,
                (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; },
                sourceOrder: ["tidal", "deezer", "ytmusic"]);
            var running = snapshots.RunAsync(CancellationToken.None);
            foreach (var source in order) await snapshots.AddAsync(source, Answer(source), CancellationToken.None);
            snapshots.Complete([]);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            JsonNode? last = null;
            while (emitted.Reader.TryRead(out var snapshot)) last = snapshot;
            finals.Add(last!);
        }

        string[] Rows(JsonNode snapshot) => snapshot["sections"]!["songs"]!.AsArray().Select(row => row!["Id"]!.GetValue<string>()).ToArray();
        string[] AlsoOn(JsonNode snapshot) => snapshot["sections"]!["songs"]!.AsArray()
            .Single(row => row!["Id"]!.GetValue<string>() == "tidal-lucky")!["alsoOn"]!.AsArray()
            .Select(entry => entry!["source"]!.GetValue<string>()).ToArray();
        // The recording all three services have is one row led by the listener's first service, its copies in order.
        Assert.Equal(["deezer-edit", "tidal-edit", "tidal-lucky", "ytmusic-edit"], Rows(finals[0]).Order(StringComparer.Ordinal));
        Assert.Equal(["tidal", "deezer", "ytmusic"], AlsoOn(finals[0]));
        foreach (var final in finals.Skip(1))
        {
            Assert.Equal(Rows(finals[0]), Rows(final));
            Assert.Equal(AlsoOn(finals[0]), AlsoOn(final));
        }
    }

    [Fact]
    public async Task RankedSnapshotsListANamedArtistsSongsFirstAndKeepTheArtistAboveThem()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("queen", 10, ["songs", "artists"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        Song Titled(string title, string artist) => new() { Id = title + artist, Title = title, Artist = artist, Duration = 200 };
        var running = snapshots.RunAsync(CancellationToken.None);
        await snapshots.AddAsync("apple", [ServiceRow("titled", "apple", Titled("Queen", "Loren Gray")),
            Row("band", "artists", SearchRelevanceRanker.Score("queen", "Queen"), "Queen")], CancellationToken.None);
        await snapshots.AddAsync("deezer", [ServiceRow("one", "deezer", Titled("Bohemian Rhapsody", "Queen")),
            ServiceRow("two", "deezer", Titled("Under Pressure", "Queen")), ServiceRow("three", "deezer", Titled("Don't Stop Me Now", "Queen"))], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));

        JsonNode last = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        while (last["late"] == null) last = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["band", "one", "two", "three", "titled"], last["items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task RankedSnapshotsMoveAnUploadBehindTheAlbumOnceARegularServiceHasTheSong()
    {
        static RankedSearchRow Listed(string source, string title, int seconds, string album = "") => ServiceRow($"{source} {title}", source, new Song
        {
            Id = $"{source} {title}",
            ExternalProvider = source,
            ExternalId = title,
            Title = title,
            Artist = "Fall Out Boy",
            Album = album,
            Duration = seconds
        });
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("save rock and roll fall out boy", 10, ["songs"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("soundcloud", [Listed("soundcloud", "Save Rock And Roll", 252)], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(["soundcloud Save Rock And Roll"], Ids(await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)), "songs"));

        await snapshots.AddAsync("deezer", [Listed("deezer", "Save Rock And Roll", 281, "Save Rock And Roll"),
            Listed("deezer", "The Phoenix", 245, "Save Rock And Roll"), Listed("deezer", "Alone Together", 203, "Save Rock And Roll")], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var update)) last = update;

        Assert.Equal(["deezer Save Rock And Roll", "deezer The Phoenix", "deezer Alone Together", "soundcloud Save Rock And Roll"], Ids(last, "songs"));
        Assert.Equal(Ids(last, "songs"), last["items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task RankedSnapshotsPlaceSongsByWhatTheServicesAgreeOnWhicheverAnswersFirst()
    {
        static RankedSearchRow Halo(string source, string artist, string? isrc = null) => ServiceRow($"{source}-{artist}", source,
            new Song { Id = $"{source}-{artist}", Title = "Halo", Artist = artist, Duration = 200 + artist.Length, Isrc = isrc });
        // Two services list the well-known one, one of them last, and the third service knows no recording codes.
        var answers = new Dictionary<string, Func<RankedSearchRow[]>>
        {
            ["apple"] = () => [Halo("apple", "Beyonce", "USSM10804556"), Halo("apple", "Haley James Scott", "USWB10600001"), Halo("apple", "Soil", "USJRP0110001")],
            ["deezer"] = () => [Halo("deezer", "Zuriel", "QZES82100001"), Halo("deezer", "Soil", "USJRP0110001"), Halo("deezer", "Beyonce", "USSM10804556")],
            ["jiosaavn"] = () => [Halo("jiosaavn", "Rang"), Halo("jiosaavn", "Vapor Canvas")]
        };
        foreach (var order in new[] { new[] { "jiosaavn", "deezer", "apple" }, ["deezer", "jiosaavn", "apple"], ["apple", "deezer", "jiosaavn"] })
        {
            var clock = new ManualTimeProvider();
            var emitted = Channel.CreateUnbounded<JsonNode>();
            var snapshots = new RankedSearchSnapshots("halo", 10, ["songs"], null, clock,
                (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; },
                sourceOrder: ["apple", "deezer", "jiosaavn"]);
            var running = snapshots.RunAsync(CancellationToken.None);
            await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
            await snapshots.AddAsync(order[0], answers[order[0]](), CancellationToken.None);
            await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
            clock.Advance(TimeSpan.FromMilliseconds(400));
            var shown = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(answers[order[0]]().Select(row => row.Song!.Id), Ids(shown, "songs"));
            foreach (var later in order[1..])
            {
                await snapshots.AddAsync(later, answers[later](), CancellationToken.None);
                clock.Advance(TimeSpan.FromMilliseconds(250));
            }
            snapshots.Complete([]);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            var last = await emitted.Reader.ReadAsync();
            while (emitted.Reader.TryRead(out var update)) last = update;

            Assert.Equal(["apple-Beyonce", "apple-Soil", "apple-Haley James Scott", "deezer-Zuriel", "jiosaavn-Rang", "jiosaavn-Vapor Canvas"], Ids(last, "songs"));
            Assert.Equal(Ids(last, "songs"), last["items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()));
        }
    }

    [Theory]
    [InlineData("apple", "deezer")]
    [InlineData("deezer", "apple")]
    public async Task RankedSnapshotsPlaceAKnownSongByTheFirstServicesAnswerThoughBothGiveItOneId(string first, string second)
    {
        // Allstarr knows Beyonce's: both services answer with the same id. Only Apple lists it first.
        var canonical = Guid.NewGuid();
        RankedSearchRow Known(string source) => ServiceRow("known", source, new Song { Id = "known", Title = "Halo", Artist = "Beyonce", Duration = 261, CanonicalRecordingId = canonical });
        static RankedSearchRow Other(string source, string artist) => ServiceRow($"{source}-{artist}", source,
            new Song { Id = $"{source}-{artist}", Title = "Halo", Artist = artist, Duration = 200 + artist.Length });
        var answers = new Dictionary<string, RankedSearchRow[]>
        {
            ["apple"] = [Known("apple"), Other("apple", "Haley James Scott")],
            ["deezer"] = [Other("deezer", "Zuriel"), Known("deezer")]
        };
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var clock = new ManualTimeProvider();
        var snapshots = new RankedSearchSnapshots("halo", 10, ["songs"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; }, sourceOrder: ["apple", "deezer"]);
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync(first, answers[first], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await snapshots.AddAsync(second, answers[second], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;

        Assert.Equal(["known", "apple-Haley James Scott", "deezer-Zuriel"], Ids(last, "songs"));
        var row = last["sections"]!["songs"]![0]!;
        Assert.Equal("apple", row["source"]!.GetValue<string>());
        // Both copies are one song under one id, so there is nothing to choose between.
        Assert.Null(row["alsoOn"]);
    }

    [Fact]
    public async Task RankedSnapshotsListANamedArtistsSongsBeforeOtherSongsOfTheLibrary()
    {
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("queen", 10, ["songs"], null, new ManualTimeProvider(),
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        Song By(string title, string artist) => new() { Id = title, Title = title, Artist = artist, Duration = 200 };
        var running = snapshots.RunAsync(CancellationToken.None);
        await snapshots.AddLibraryAsync([LibraryRow("Queen Lizzy", "Charli XCX"), LibraryRow("Queen", "Perfume Genius")], CancellationToken.None);
        await snapshots.AddAsync("deezer", [ServiceRow("one", "deezer", By("Bohemian Rhapsody", "Queen")),
            ServiceRow("two", "deezer", By("Under Pressure", "David Bowie & Queen")), ServiceRow("three", "deezer", By("Don't Stop Me Now", "Queen")),
            ServiceRow("four", "deezer", By("Radio Ga Ga", "Queen"))], CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;

        // One at home that is called just that may be what was meant.
        Assert.Equal("Queen", Ids(last, "songs")[0]);
        Assert.Equal(["four", "one", "three", "two"], Ids(last, "songs")[1..5].Order(StringComparer.Ordinal));
        Assert.Equal("Queen Lizzy", Ids(last, "songs")[5]);
    }

    [Fact]
    public async Task RankedSnapshotsListANamedArtistsAlbumsFirstOnceSongsShowThatOneWasNamed()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("queen", 10, ["songs", "albums"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        RankedSearchRow Album(string title, string artist)
        {
            var album = new Album { Id = title, Title = title, Artist = artist };
            return Row(title, "albums", SearchRelevanceRanker.ScoreAlbum("queen", album), album: album);
        }
        Song By(string title, string artist) => new() { Id = title, Title = title, Artist = artist, Duration = 200 };
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("deezer", [Album("Queen (Bonus Version)", "Nicki Minaj"), Album("Greatest Hits", "Queen"),
            ServiceRow("one", "deezer", By("Queen", "Perfume Genius"))], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        var first = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["Queen (Bonus Version)", "Greatest Hits"], Ids(first, "albums"));

        await snapshots.AddAsync("qobuz", [ServiceRow("two", "qobuz", By("Bohemian Rhapsody", "Queen")),
            ServiceRow("three", "qobuz", By("Don't Stop Me Now", "Queen")), ServiceRow("four", "qobuz", By("Radio Ga Ga", "Queen"))],
            CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;
        Assert.Equal(["Greatest Hits", "Queen (Bonus Version)"], Ids(last, "albums"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RankedSnapshotsOfferNoTopResultUntilSomethingCalledWhatWasTypedCame(bool betterComes)
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("halo", 10, ["songs"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddLibraryAsync([LibraryRow("1999 (Alphalove remix)", "Charli XCX", "halo")], CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        var first = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(Ids(first, "songs"));
        Assert.Null(first["top"]);

        if (betterComes)
            await snapshots.AddAsync("deezer", [ServiceRow("halo", "deezer", new Song { Id = "halo", Title = "Halo", Artist = "Beyonce", Duration = 261 })],
                CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;
        // Letters found inside another word are no answer: the song stays listed and nothing leads.
        Assert.Equal(betterComes ? "halo" : null, last["top"]?["Id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RankedSnapshotsNameATopResultOnceHalfOfTheServicesAnsweredAndAgree(bool owned)
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("hello", 10, ["songs"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        snapshots.Expect(4);
        var running = snapshots.RunAsync(CancellationToken.None);
        async Task<JsonNode> AfterAsync(string service, params string[] artists)
        {
            var songs = artists.Select(artist => new Song { Id = service + artist, Title = "Hello", Artist = artist, Duration = 200 + artist.Length * 10 }).ToList();
            await snapshots.AddAsync(service, songs.Select(song => ServiceRow(song.Id, service, song)).ToArray(), CancellationToken.None,
                listing: SearchListing.Of(songs, [], []));
            var delay = TimeSpan.FromMilliseconds(service == "deezer" ? 400 : 250);
            await clock.WaitForTimersAsync(delay);
            clock.Advance(delay);
            return await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        if (owned) await snapshots.AddLibraryAsync([LibraryRow("Hello", "Somebody Else", "hello")], CancellationToken.None);

        var first = await AfterAsync("deezer", "Night Uploads", "Adele");
        Assert.NotEmpty(Ids(first, "songs"));
        Assert.Null(first["top"]);
        // Half have answered, and only what is in the library is sure to stay.
        var second = await AfterAsync("qobuz", "Another Band");
        Assert.Equal(owned ? "Hello" : null, second["top"]?["Id"]!.GetValue<string>());
        var third = await AfterAsync("tidal", "Adele");
        Assert.Equal(owned ? "Hello" : "deezerAdele", third["top"]!["Id"]!.GetValue<string>());
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ATopResultThatWasNamedStaysUntilASurerOneIs()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("hello", 10, ["songs"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        snapshots.Expect(4);
        var running = snapshots.RunAsync(CancellationToken.None);
        var tops = new List<string?>();
        foreach (var (service, artist) in new[] { ("deezer", "Adele"), ("qobuz", "Adele"), ("tidal", "Another Band"), ("melon", "Night Uploads"), ("genie", "Somebody Else") })
        {
            var song = new Song { Id = service + artist, Title = "Hello", Artist = artist, Duration = 200 };
            await snapshots.AddAsync(service, [ServiceRow(song.Id, service, song)], CancellationToken.None, listing: SearchListing.Of([song], [], []));
            var delay = TimeSpan.FromMilliseconds(tops.Count == 0 ? 400 : 250);
            await clock.WaitForTimersAsync(delay);
            clock.Advance(delay);
            tops.Add((await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)))["top"]?["Id"]!.GetValue<string>());
        }
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        // Two of five no longer make half of the services, and nothing else is any surer.
        Assert.Equal([null, "deezerAdele", "deezerAdele", "deezerAdele", "deezerAdele"], tops);
    }

    [Fact]
    public async Task TheLastSnapshotNamesItsBestAnswerThoughNoTwoServicesAgree()
    {
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("halo", 10, ["songs"], null, clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; });
        snapshots.Expect(3);
        var running = snapshots.RunAsync(CancellationToken.None);
        await snapshots.AddAsync("deezer", [ServiceRow("halo", "deezer", new Song { Id = "halo", Title = "Halo", Artist = "Beyonce", Duration = 261 })],
            CancellationToken.None, listing: SearchListing.Of([], [], []));
        snapshots.Complete(["qobuz", "tidal"]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;
        Assert.Equal("halo", last["top"]!["Id"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheTopResultReadsTheNamesOfEveryCopyJoinedInARow()
    {
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("monster nicki minaj", 10, ["songs"], null, new ManualTimeProvider(),
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; }, sourceOrder: ["deezer", "qobuz", "soundcloud"]);
        var running = snapshots.RunAsync(CancellationToken.None);
        async Task AnswerAsync(string service, string title, string artist, string? isrc)
        {
            var song = new Song { Id = service, Title = title, Artist = artist, Duration = 378, Isrc = isrc };
            await snapshots.AddAsync(service, [ServiceRow(service, service, song)], CancellationToken.None, listing: SearchListing.Of([song], [], []));
        }
        // The copy that is shown leaves out a guest the other one names.
        await AnswerAsync("deezer", "Monster", "Kanye West", "USAA12345678");
        await AnswerAsync("qobuz", "Monster (feat. JAŸ-Z, Rick Ross, Nicki Minaj & Bon Iver)", "Kanye West", "USAA12345678");
        await AnswerAsync("soundcloud", "Monster (ft. Nicki Minaj, Jay-Z, Rick Ross, Bon Iver)", "MIXTAPES", null);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;
        Assert.Equal(2, Ids(last, "songs").Length);
        Assert.Equal("deezer", last["top"]!["Id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, "deezerM83", "deezerThe Midnight")]
    [InlineData(true, "Midnight City", "deezerM83", "deezerThe Midnight")]
    public async Task ASongCalledJustWhatWasTypedComesFirstAndTheListenersOwnBeforeIt(bool owned, params string[] expected)
    {
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots("midnight city", 10, ["songs"], null, new ManualTimeProvider(),
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; }, sourceOrder: ["deezer", "qobuz"]);
        var running = snapshots.RunAsync(CancellationToken.None);
        if (owned) await snapshots.AddLibraryAsync([LibraryRow("Midnight City", "Forester", "midnight city", 251)], CancellationToken.None);
        foreach (var service in new[] { "deezer", "qobuz" })
        {
            Song[] songs =
            [
                new() { Id = service + "The Midnight", Title = "City Dreams", Artist = "The Midnight", Duration = 180, Isrc = "USAA10000001" },
                new() { Id = service + "M83", Title = "Midnight City", Artist = "M83", Duration = 244, Isrc = "USAA10000002" }
            ];
            if (service == "deezer") Array.Reverse(songs);
            await snapshots.AddAsync(service, songs.Select(song => ServiceRow(song.Id, service, song)).ToArray(), CancellationToken.None,
                listing: SearchListing.Of(songs, [], []));
        }
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        var last = await emitted.Reader.ReadAsync();
        while (emitted.Reader.TryRead(out var later)) last = later;
        Assert.Equal(expected, Ids(last, "songs"));
    }

    private static string[] Ids(JsonNode snapshot, string section) =>
        snapshot["sections"]![section]!.AsArray().Select(row => row!["Id"]!.GetValue<string>()).ToArray();

    private static RankedSearchRow LibraryRow(string title, string artist, string query = "queen", int? seconds = null) => new(
        new JsonObject
        {
            ["Id"] = title,
            ["Name"] = title,
            ["source"] = "jellyfin",
            ["score"] = SearchRelevanceRanker.ScoreSong(query, title, artist, durationSeconds: seconds, provenRecording: true)
        }, "songs", Native: new NativeMusicItem<object>(MusicItemKind.Song, title, title, artist, new object()) { DurationSeconds = seconds });

    private static RankedSearchRow ServiceRow(string id, string source, Song song)
    {
        var item = new JsonObject { ["Id"] = id, ["Name"] = song.Title, ["source"] = source, ["sourceName"] = source };
        item["score"] = SearchRelevanceRanker.ScoreSong("get lucky", song);
        return new(item, "songs", Song: song);
    }

    private static RankedSearchRow Row(string id, string section, double score, string? artistName = null,
        Song? song = null, Album? album = null, ExternalPlaylist? playlist = null) => new(
        new JsonObject { ["Id"] = id, ["Name"] = artistName ?? id, ["score"] = score }, section,
        Song: song, Artist: artistName == null ? null : new Artist { Id = id, Name = artistName }, Album: album, Playlist: playlist);
}

/// <summary>A published snapshot as one JSON object of the rows it lists, in order, so a test reads every list at once.</summary>
internal static class RankedSearchSnapshotJson
{
    internal static JsonNode Of(RankedSearchBatch batch)
    {
        static JsonArray Rows(IEnumerable<RankedSearchRow> rows) => new(rows.Select(row => (JsonNode?)row.Item.DeepClone()).ToArray());
        static JsonArray Names(IEnumerable<string> names) => new(names.Select(name => (JsonNode?)name).ToArray());
        var value = new JsonObject
        {
            ["revision"] = batch.Revision,
            ["done"] = batch.Late != null,
            ["providers"] = Names(batch.Providers),
            ["top"] = batch.Top?.Item.DeepClone(),
            ["items"] = Rows(batch.Items),
            ["sections"] = new JsonObject(batch.Sections.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)Rows(pair.Value))))
        };
        if (batch.Late != null) value["late"] = Names(batch.Late);
        return value;
    }
}
