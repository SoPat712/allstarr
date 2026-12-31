using System.Net;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Models.Search;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SkiaSharp;

namespace allstarr.Tests;

public sealed class LibraryLyricsAndCoversTests : IAsyncLifetime
{
    private const string Lines = "[00:01.00]First line\n[00:04.00]Second line";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "allstarr-lyrics-covers", Guid.NewGuid().ToString("N"));
    private readonly Guid _administrator = Guid.CreateVersion7();
    private readonly Guid _listener = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();
    private readonly Clock _clock = new();
    private readonly MediaServer _server = new();
    private readonly JellyfinSettings _settings = new() { Url = "http://jellyfin.example.com", ApiKey = "server-key" };
    private readonly Mock<IProtocolLyricsResolver> _lookup = new();
    private readonly Mock<IProtocolProviderGateway> _services = new();
    private readonly List<ProtocolExecutionContext> _lookups = [];
    private LyricsInfo? _found = new() { SyncedLyrics = Lines, Source = "lrclib" };
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private DurableJobQueue _jobs = null!;
    private TestBackendLibraryAccess _access = null!;
    private ChosenLyricsFiles _writer = null!;
    private LibraryMissingLyrics _lyrics = null!;
    private LibraryMissingCovers _covers = null!;
    private LibraryFileLyrics _files = null!;
    private Func<IManagedFileOperations, ChosenLyricsFiles> _writerWith = null!;

    private string Music => Path.Combine(_directory, "music");
    private string SongFile => Path.Combine(Music, "Artist", "Album", "01 Song.wav");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SongFile)!);
        await File.WriteAllBytesAsync(SongFile, AudioDamageCheckTests.Wave(4, 4));
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = _factory.CreateDbContext())
        {
            UserRecord User(Guid id, string name, string backend = "jellyfin") => new()
            {
                Id = id,
                DisplayName = name,
                Enabled = true,
                IsAdmin = id != _listener,
                BackendType = backend,
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal-" + name.ToLowerInvariant(),
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            };
            db.Users.AddRange(User(_administrator, "Ada"), User(_listener, "Ben"), User(_other, "Dov", "subsonic"));
            await db.SaveChangesAsync();
        }
        var options = new DurableJobOptions();
        _jobs = new(_factory, options, new JobPayloadPolicy(options), new SystemPlatformClock());
        _access = new(_factory, "music");

        var household = new Mock<IDurableRuntimeSettings>();
        var folders = JsonSerializer.Serialize(new[] { new PromotionRoot(Guid.CreateVersion7(), "Music", Music, "/media/music", "music") });
        household.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, folders, folders, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        // Saving a chosen version to the file is off, as it is unless a household turns it on.
        household.Setup(item => item.GetAsync(ChosenLyricsFiles.SettingKey, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(ChosenLyricsFiles.SettingKey, RuntimeSettingValueType.Boolean, false, "false", RuntimeSettingOrigin.Bootstrap, 0, null, null, null));
        _files = new LibraryFileLyrics(new PromotionRoots(household.Object, _factory, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Promotion:AllowedBase"] = _directory }).Build()));
        var jellyfin = _settings;
        var held = new JellyfinItemLyrics(new HttpClient(_server), jellyfin);
        _writerWith = operations => new(household.Object, _factory, _jobs, _files, new TagLibManagedTagFileMutator(), operations, held,
            new StorageOptions { DataDirectory = Path.Combine(_directory, "data") }, TimeProvider.System, NullLogger<ChosenLyricsFiles>.Instance);
        _writer = _writerWith(new PhysicalManagedFileOperations());
        _lookup.Setup(item => item.FindAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<ProtocolLyricsSources>()))
            .ReturnsAsync((ProtocolExecutionContext context, Song _, string _, ProtocolLyricsSources _) =>
            {
                _lookups.Add(context);
                return _found?.Copy();
            });
        _lyrics = new(_factory, _access, _lookup.Object, _files, _writer, held, time: _clock);
        _covers = new(_factory, _access, _services.Object, _server, Options.Create(jellyfin), NullLogger<LibraryMissingCovers>.Instance);
    }

    public async Task DisposeAsync()
    {
        _lyrics.Dispose();
        _covers.Dispose();
        await _database.DisposeAsync();
        Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task SongsWithoutLyricsAreListedFromTheIndexWithoutAskingAnyone()
    {
        await SongAsync("Beta", artist: "Zed");
        await SongAsync("alpha 100%", artist: "Abel", album: "First");
        await SongAsync("Sung", hasLyrics: true);
        await SongAsync("New", hasLyrics: null);
        await SongAsync("Left", gone: true);
        await SongAsync("Elsewhere", library: "audiobooks");
        var admin = Controller(_administrator);

        var list = Body(Assert.IsType<OkObjectResult>(await admin.Songs(default)).Value);
        Assert.True(list.GetProperty("supported").GetBoolean());
        Assert.Equal(["alpha 100%", "Beta"], list.GetProperty("songs").EnumerateArray().Select(song => song.GetProperty("title").GetString()));
        Assert.Equal((2, 1), (list.GetProperty("total").GetInt32(), list.GetProperty("notRead").GetInt32()));
        Assert.Equal("csrf-fixture", list.GetProperty("csrfToken").GetString());
        var first = list.GetProperty("songs")[0];
        Assert.Equal(["id", "title", "artist", "album", "durationMs", "suggestion"], first.EnumerateObject().Select(field => field.Name));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("suggestion").ValueKind);

        // Pages and searches are cut from the same list, and a sign the search language knows is just a sign.
        var second = Body(Assert.IsType<OkObjectResult>(await admin.Songs(default, offset: 1, limit: 1)).Value);
        Assert.Equal("Beta", Assert.Single(second.GetProperty("songs").EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal(2, second.GetProperty("total").GetInt32());
        Assert.Equal(1, Body(((OkObjectResult)await admin.Songs(default, search: " ALPHA ")).Value).GetProperty("total").GetInt32());
        Assert.Equal(1, Body(((OkObjectResult)await admin.Songs(default, search: "0%")).Value).GetProperty("total").GetInt32());
        Assert.Equal(1, Body(((OkObjectResult)await admin.Songs(default, search: "first")).Value).GetProperty("total").GetInt32());
        Assert.Equal(0, Body(((OkObjectResult)await admin.Songs(default, search: "_")).Value).GetProperty("total").GetInt32());

        Assert.Empty(_server.Requests);
        Assert.Empty(_lookups);
    }

    [Fact]
    public async Task ASuggestionIsLookedUpWhenItIsAskedForAndRememberedForTheList()
    {
        var song = await SongAsync("Song");
        var admin = Controller(_administrator);

        var suggestion = Body(Assert.IsType<OkObjectResult>(await admin.SuggestLyrics(song, default)).Value);
        Assert.Equal(("found", "lrclib", "LRCLIB", "line", Lines, true), (suggestion.GetProperty("state").GetString(), suggestion.GetProperty("sourceId").GetString(),
            suggestion.GetProperty("source").GetString(), suggestion.GetProperty("timing").GetString(), suggestion.GetProperty("lyrics").GetString(),
            suggestion.GetProperty("canSave").GetBoolean()));
        // Looking doesn't count as a listener reading the song's lyrics.
        Assert.True(Assert.Single(_lookups).IsReadOnly);
        // The media server was asked about this one song, because its lyrics may be newer than the last scan.
        Assert.Equal(["GET /Audio/item-Song/Lyrics"], _server.Requests);

        await admin.SuggestLyrics(song, default);
        Assert.Single(_lookups);
        var listed = Body(((OkObjectResult)await admin.Songs(default)).Value).GetProperty("songs")[0].GetProperty("suggestion");
        Assert.Equal(("found", "LRCLIB"), (listed.GetProperty("state").GetString(), listed.GetProperty("source").GetString()));
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("lyrics").ValueKind);
        // Nothing was written by looking.
        Assert.Null(LibraryFileLyrics.Own(SongFile));
        Assert.Null(await RunAsync());
    }

    [Fact]
    public async Task WordTimedAndPlainLyricsSaySo()
    {
        var first = await SongAsync("Song");
        var second = await SongAsync("Other");
        _found = new()
        {
            Source = "lyricsplus:1",
            SyncedLyrics = "structured timing",
            TimedLines = [new("Two words", TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500),
                [new("Two ", TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)), new("words", TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300))])]
        };
        var words = await _lyrics.SuggestAsync(Execution(_administrator), first);
        Assert.Equal(("found", "word", "LyricsPlus"), (words!.State, words.Timing, words.Source));
        Assert.Contains("<00:00.100>Two <00:00.300>words", words.Lyrics);

        _found = new() { PlainLyrics = "Only text\nTwice", Source = "genius" };
        var plain = await _lyrics.SuggestAsync(Execution(_administrator), second);
        Assert.Equal(("found", "plain", "Only text\nTwice"), (plain!.State, plain.Timing, plain.Lyrics));
    }

    [Fact]
    public async Task InstrumentalsLeaveTheListAndASearchStillFindsThem()
    {
        await SongAsync("Sung");
        await SongAsync("Named (Instrumental)");
        var quiet = await SongAsync("Quiet");
        _found = new() { Instrumental = true, Source = "lrclib" };
        await _lyrics.SuggestAsync(Execution(_administrator), quiet);

        async Task<string[]> Listed(string? search = null) =>
            [.. (await _lyrics.ListAsync(Execution(_administrator), search, 0, 50)).Songs.Select(song => song.Title)];
        Assert.Equal(["Sung"], await Listed());
        Assert.Equal(["Quiet"], await Listed("quiet"));

        // The source was wrong: asked again, somebody has the words.
        _found = new() { SyncedLyrics = Lines, Source = "lrclib" };
        Assert.Equal("found", (await _lyrics.SuggestAsync(Execution(_administrator), quiet))!.State);
        Assert.Equal(["Quiet", "Sung"], (await Listed()).Order());
    }

    [Fact]
    public async Task NothingFoundAnInstrumentalAndSourcesStillLookingAreToldApart()
    {
        var song = await SongAsync("Song");
        var instrumental = await SongAsync("Instrumental");
        var slow = await SongAsync("Slow");
        _found = null;
        Assert.Equal("none", (await _lyrics.SuggestAsync(Execution(_administrator), song))!.State);
        _found = new() { SyncedLyrics = "[00:01.00]♪", Source = "lrclib" };
        Assert.Equal("instrumental", (await _lyrics.SuggestAsync(Execution(_administrator), instrumental))!.State);

        // Every answer takes the whole reading time: the lookup goes on in the background, so nothing is settled yet.
        _found = null;
        _lookups.Clear();
        _clock.EachRead = TimeSpan.FromSeconds(2);
        Assert.Equal("pending", (await _lyrics.SuggestAsync(Execution(_administrator), slow))!.State);
        Assert.InRange(_lookups.Count, 2, 10);
        _clock.EachRead = TimeSpan.Zero;
        _found = new() { SyncedLyrics = Lines, Source = "lrclib" };
        Assert.Equal("found", (await _lyrics.SuggestAsync(Execution(_administrator), slow))!.State);
    }

    [Fact]
    public async Task ASongThatGotLyricsSinceTheScanLeavesTheList()
    {
        var song = await SongAsync("Song");
        _server.Lyrics.Add("item-Song");

        Assert.Equal("has-lyrics", (await _lyrics.SuggestAsync(Execution(_administrator), song))!.State);
        Assert.Empty(_lookups);
        Assert.Equal(0, (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Total);
    }

    [Fact]
    public async Task ApprovedLyricsGoIntoTheFileExactlyAsShownAndToTheMediaServer()
    {
        var song = await SongAsync("Song");
        var admin = Controller(_administrator);
        var suggestion = Body(((OkObjectResult)await admin.SuggestLyrics(song, default)).Value);
        // What a source answers later doesn't matter: the text approved is the one that was read.
        _found = new() { SyncedLyrics = "[00:01.00]Something else", Source = "lrclib" };

        var approved = Assert.IsType<AcceptedResult>(await admin.ApproveLyrics(song, new(suggestion.GetProperty("revision").GetString()), default));
        Assert.NotEqual(Guid.Empty, Body(approved.Value).GetProperty("jobId").GetGuid());
        // Until the work runs the song is as it was.
        Assert.Null(LibraryFileLyrics.Own(SongFile));
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);

        Assert.Equal(Lines, LibraryFileLyrics.Own(SongFile));
        Assert.Equal("POST /Audio/item-Song/Lyrics?fileName=lyrics.lrc " + Lines, _server.Requests[^1]);
        Assert.Equal([SongFile], Directory.GetFiles(Path.GetDirectoryName(SongFile)!));
        Assert.Empty(Body(((OkObjectResult)await admin.Songs(default)).Value).GetProperty("songs").EnumerateArray());
        await using var db = _factory.CreateDbContext();
        var written = await db.AuditEvents.AsNoTracking().SingleAsync(item => item.Category == "lyrics" && item.Action == "file.written");
        Assert.Equal((_administrator, "item-Song"), (written.ActorUserId!.Value, written.SubjectId));
    }

    [Fact]
    public async Task LyricsTheFileAlreadyHoldsAreSuggestedAndOnlyHandedToTheMediaServer()
    {
        new TagLibManagedTagFileMutator().Apply(SongFile, new Dictionary<string, string> { ["lyrics"] = Lines }, default);
        var before = await File.ReadAllBytesAsync(SongFile);
        var song = await SongAsync("Song");

        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        Assert.Equal(("found", "file", "The song's own file", Lines), (suggestion!.State, suggestion.SourceId, suggestion.Source, suggestion.Lyrics));
        Assert.Empty(_lookups);
        Assert.NotNull((await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion.Revision))!.JobId);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);

        Assert.Equal(before, await File.ReadAllBytesAsync(SongFile));
        Assert.Equal("POST /Audio/item-Song/Lyrics?fileName=lyrics.lrc " + Lines, _server.Requests[^1]);
        Assert.Equal(0, (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Total);
    }

    [Fact]
    public async Task AFailedWriteLeavesTheFileAsItWasAndTheSongInTheList()
    {
        await File.WriteAllTextAsync(SongFile, "this is no song");
        var before = await File.ReadAllBytesAsync(SongFile);
        var modified = File.GetLastWriteTimeUtc(SongFile);
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);

        var failed = await RunAsync();

        Assert.Equal((DurableJobCompletionKind.Failed, "lyrics_file_write_failed"), (failed!.Kind, failed.ErrorCode));
        Assert.Equal(before, await File.ReadAllBytesAsync(SongFile));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(SongFile));
        Assert.Equal([SongFile], Directory.GetFiles(Path.GetDirectoryName(SongFile)!));
        Assert.DoesNotContain(_server.Requests, request => request.StartsWith("POST", StringComparison.Ordinal));
        Assert.Equal(1, (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Total);
    }

    [Fact]
    public async Task AMediaServerThatIsAwayLeavesTheFileAloneUntilItIsBack()
    {
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);
        _server.Away = true;
        var claim = await _jobs.ClaimNextAsync("lyrics-test", [ChosenLyricsFiles.JobType]);

        var away = await _writer.ExecuteAsync(new(claim!, null!), default);
        Assert.Equal((DurableJobCompletionKind.Retry, "lyrics_file_server_away"), (away.Kind, away.ErrorCode));
        Assert.Null(LibraryFileLyrics.Own(SongFile));
        Assert.Equal(503, Assert.IsType<ObjectResult>(await Controller(_administrator).SuggestLyrics(song, default)).StatusCode);

        // Somebody else gave the song lyrics while it was away: those stay, and the file isn't touched.
        _server.Away = false;
        _server.Lyrics.Add("item-Song");
        var kept = await _writer.ExecuteAsync(new(claim!, null!), default);
        Assert.Equal((DurableJobCompletionKind.Succeeded, ChosenLyricsFiles.HasOwnLyrics), (kept.Kind, kept.ErrorCode));
        Assert.Null(LibraryFileLyrics.Own(SongFile));
        Assert.DoesNotContain(_server.Requests, request => request.StartsWith("POST", StringComparison.Ordinal));
        Assert.Equal(0, (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Total);
    }

    [Fact]
    public async Task LyricsTaggedIntoTheFileAfterTheSuggestionSurviveAnApproval()
    {
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);
        // Somebody tags the file by hand; the media server hasn't looked at it again yet.
        const string own = "[00:02.00]My own words";
        new TagLibManagedTagFileMutator().Apply(SongFile, new Dictionary<string, string> { ["lyrics"] = own }, default);
        var before = await File.ReadAllBytesAsync(SongFile);

        var done = await RunAsync();

        Assert.Equal((DurableJobCompletionKind.Succeeded, ChosenLyricsFiles.HasOwnLyrics), (done!.Kind, done.ErrorCode));
        Assert.Equal(before, await File.ReadAllBytesAsync(SongFile));
        Assert.Empty(Handed());
        await using (var db = _factory.CreateDbContext())
            Assert.Equal(ChosenLyricsFiles.HasOwnLyrics, (await db.Jobs.AsNoTracking().SingleAsync()).LastErrorCode);
        // The media server doesn't show them yet, so they are what is suggested next, in place of the ones shown before.
        var next = await _lyrics.SuggestAsync(Execution(_administrator), song);
        Assert.Equal(("file", own), (next!.SourceId, next.Lyrics));
        await _lyrics.ApproveAsync(Execution(_administrator), song, next.Revision);
        Assert.Null((await RunAsync())!.ErrorCode);
        Assert.Equal(own, LibraryFileLyrics.Own(SongFile));
        Assert.EndsWith(own, Assert.Single(Handed()));
    }

    [Theory]
    [InlineData(".lrc")]
    [InlineData(".elrc")]
    [InlineData(".txt")]
    public async Task ALyricsFileBesideTheSongIsTheSongsOwn(string type)
    {
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);
        var before = await File.ReadAllBytesAsync(SongFile);
        await File.WriteAllTextAsync(Path.ChangeExtension(SongFile, type), "[00:02.00]My own file");

        var done = await RunAsync();

        Assert.Equal((DurableJobCompletionKind.Succeeded, ChosenLyricsFiles.HasOwnLyrics), (done!.Kind, done.ErrorCode));
        Assert.Equal(before, await File.ReadAllBytesAsync(SongFile));
        Assert.Empty(Handed());
        _lookups.Clear();
        Assert.Equal("has-lyrics", (await _lyrics.SuggestAsync(Execution(_administrator), song))!.State);
        Assert.Empty(_lookups);
        Assert.Equal(0, (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Total);
    }

    [Fact]
    public async Task LyricsThatArriveWhileTheFileIsBeingWrittenAreKeptToo()
    {
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);
        var before = await File.ReadAllBytesAsync(SongFile);
        var operations = new Mock<IManagedFileOperations>();
        operations.Setup(item => item.CopyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string source, string destination, CancellationToken token) =>
            {
                await new PhysicalManagedFileOperations().CopyAsync(source, destination, token);
                await File.WriteAllTextAsync(Path.ChangeExtension(SongFile, ".lrc"), "[00:02.00]Just in time", token);
            });
        _writer = _writerWith(operations.Object);

        Assert.Equal(ChosenLyricsFiles.HasOwnLyrics, (await RunAsync())!.ErrorCode);

        Assert.Equal(before, await File.ReadAllBytesAsync(SongFile));
        Assert.Empty(Handed());
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(SongFile)!).Length);
    }

    [Theory]
    [InlineData("a", 251)]
    [InlineData("歌", 83)]
    public async Task ASongWithTheLongestNameAFileCanHaveTakesItsLyrics(string letter, int count)
    {
        var name = string.Concat(Enumerable.Repeat(letter, count)) + ".wav";
        var file = Path.Combine(Music, "Artist", "Album", name);
        await File.WriteAllBytesAsync(file, AudioDamageCheckTests.Wave(4, 4));
        var song = await SongAsync("Song", path: "/media/music/Artist/Album/" + name);
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);

        var done = await RunAsync();

        Assert.Equal((DurableJobCompletionKind.Succeeded, null), (done!.Kind, done.ErrorCode));
        Assert.Equal(Lines, LibraryFileLyrics.Own(file));
        Assert.Equal(new[] { file, SongFile }.Order(), Directory.GetFiles(Path.GetDirectoryName(file)!).Order());
    }

    [Fact]
    public async Task AFolderAllstarrMayNotWriteInSaysSoBeforeAnythingIsApproved()
    {
        var song = await SongAsync("Song");
        _files.CanWriteIn = _ => false;

        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        Assert.Equal((false, "read-only"), (suggestion!.CanSave, suggestion.SaveProblem));
        var refused = Assert.IsType<ConflictObjectResult>(await Controller(_administrator).ApproveLyrics(song, new(suggestion.Revision), default));
        Assert.Equal("read-only", Body(refused.Value).GetProperty("code").GetString());
        Assert.Null(await RunAsync());
        var listed = Body(((OkObjectResult)await Controller(_administrator).Songs(default)).Value).GetProperty("songs")[0].GetProperty("suggestion");
        Assert.Equal((false, "read-only"), (listed.GetProperty("canSave").GetBoolean(), listed.GetProperty("saveProblem").GetString()));

        // Once it may, reading the list again is enough.
        _files.CanWriteIn = _ => true;
        Assert.True((await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Songs[0].Suggestion!.CanSave);
        Assert.NotNull((await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion.Revision))!.JobId);

        // Lyrics the file holds already aren't written, so they can be handed over from a folder that only reads.
        new TagLibManagedTagFileMutator().Apply(SongFile, new Dictionary<string, string> { ["lyrics"] = Lines }, default);
        _files.CanWriteIn = _ => false;
        Assert.True((await _lyrics.SuggestAsync(Execution(_administrator), song))!.CanSave);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASaveThatIsNotAllowedToWriteSaysThatAndIsNotTriedAgain(bool mountedReadOnly)
    {
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);
        // A read-only mount fails like a busy file does; only the folder itself tells them apart.
        var operations = new Mock<IManagedFileOperations>();
        operations.Setup(item => item.CopyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(mountedReadOnly ? new IOException("Read-only file system") : new UnauthorizedAccessException());
        _files.CanWriteIn = _ => !mountedReadOnly;
        _writer = _writerWith(operations.Object);

        var failed = await RunAsync();

        Assert.Equal((DurableJobCompletionKind.Failed, "lyrics_file_read_only"), (failed!.Kind, failed.ErrorCode));
        Assert.Null(LibraryFileLyrics.Own(SongFile));
        Assert.Empty(Handed());
    }

    [Fact]
    public async Task LyricsTheMediaServerRefusedAreNeverCalledUnwritten()
    {
        var song = await SongAsync("Song");
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion!.Revision);
        _server.RefusesLyrics = true;
        var claim = await _jobs.ClaimNextAsync("lyrics-test", [ChosenLyricsFiles.JobType]);
        async Task<(DurableJobCompletionKind, string?)> TryAsync() =>
            await _writer.ExecuteAsync(new(claim!, null!), default) is var done ? (done.Kind, done.ErrorCode) : default;

        Assert.Equal((DurableJobCompletionKind.Retry, "lyrics_file_server_unavailable"), await TryAsync());
        Assert.Equal(Lines, LibraryFileLyrics.Own(SongFile));
        // The next try doesn't even reach the media server. The file is written all the same.
        _server.Away = true;
        Assert.Equal((DurableJobCompletionKind.Retry, "lyrics_file_server_unavailable"), await TryAsync());
        // By now the media server has read them from the file itself: that is what was approved, not something of its own.
        (_server.Away, _server.RefusesLyrics) = (false, false);
        _server.Lyrics.Add("item-Song");
        Assert.Equal((DurableJobCompletionKind.Succeeded, null), await TryAsync());
        Assert.Equal(0, (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Total);
    }

    [Fact]
    public async Task LookingAgainAfterNothingWasFoundAsksAgain()
    {
        var song = await SongAsync("Song");
        _found = null;
        Assert.Equal("none", (await _lyrics.SuggestAsync(Execution(_administrator), song))!.State);
        Assert.False(Assert.Single(_lookups).RefreshLyrics);
        Assert.Equal("none", (await _lyrics.ListAsync(Execution(_administrator), null, 0, 50)).Songs[0].Suggestion!.State);

        _found = new() { SyncedLyrics = Lines, Source = "lrclib" };
        Assert.Equal("found", (await _lyrics.SuggestAsync(Execution(_administrator), song))!.State);
        // Past what the lookup remembers of its own, too: it doesn't ask again for a day about a song nobody had.
        Assert.True(_lookups[^1].RefreshLyrics);
        Assert.Equal(2, _lookups.Count);
    }

    [Fact]
    public async Task OnlyTheSuggestionThatWasShownCanBeApproved()
    {
        var song = await SongAsync("Song");
        var outside = await SongAsync("Outside", path: "/srv/elsewhere/Song.wav");
        var admin = Controller(_administrator);
        // Never asked for, another text than the one shown, and a song that isn't listed.
        Assert.Equal("changed", await RefusedAsync(song, "made-up"));
        await _lyrics.SuggestAsync(Execution(_administrator), song);
        Assert.Equal("changed", await RefusedAsync(song, "made-up"));
        Assert.Equal("changed", await RefusedAsync(song, null));
        Assert.IsType<NotFoundObjectResult>(await admin.ApproveLyrics(Guid.NewGuid(), new("made-up"), default));
        Assert.IsType<NotFoundObjectResult>(await admin.SuggestLyrics(Guid.NewGuid(), default));

        // A file in no folder Allstarr knows is still suggested for, but not written.
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), outside);
        Assert.False(suggestion!.CanSave);
        Assert.Equal("unreachable", await RefusedAsync(outside, suggestion.Revision));
        Assert.Null(await RunAsync());

        async Task<string?> RefusedAsync(Guid id, string? revision) =>
            Body(Assert.IsType<ConflictObjectResult>(await admin.ApproveLyrics(id, new(revision), default)).Value).GetProperty("code").GetString();
    }

    [Fact]
    public async Task ListenersCannotReachAnyOfIt()
    {
        var song = await SongAsync("Song");
        _server.Albums = [("album-1", "Bare", null)];
        var suggestion = await _lyrics.SuggestAsync(Execution(_administrator), song);
        _server.Requests.Clear();
        var listener = Controller(_listener, administrator: false);

        foreach (var answer in new[]
                 {
                     await listener.Songs(default), await listener.SuggestLyrics(song, default),
                     await listener.ApproveLyrics(song, new(suggestion!.Revision), default), await listener.Albums(default),
                     await listener.SuggestCover("album-1", default), await listener.CoverImage("album-1", default)
                 })
            Assert.Equal(403, Assert.IsType<ObjectResult>(answer).StatusCode);
        Assert.Empty(_server.Requests);

        // Without the page's form token an administrator's browser approves nothing either.
        Assert.IsType<BadRequestObjectResult>(await Controller(_administrator, validToken: false).ApproveLyrics(song, new(suggestion.Revision), default));
        // Someone who stopped being an administrator between the approval and the write is refused by the work itself.
        await _lyrics.ApproveAsync(Execution(_administrator), song, suggestion.Revision);
        await using (var db = _factory.CreateDbContext())
            await db.Users.Where(user => user.Id == _administrator).ExecuteUpdateAsync(update => update.SetProperty(user => user.IsAdmin, false));
        Assert.Equal("lyrics_file_not_allowed", (await RunAsync())!.ErrorCode);
        Assert.Null(LibraryFileLyrics.Own(SongFile));
    }

    [Fact]
    public async Task AnAccountTheMediaServerDoesNotAnswerForGetsAnErrorInsteadOfAnEmptyList()
    {
        await SongAsync("Song");
        _access.Permissions[_administrator] = BackendLibraryAccess.Unavailable;
        Assert.Equal(503, Assert.IsType<ObjectResult>(await Controller(_administrator).Songs(default)).StatusCode);
        Assert.Equal(503, Assert.IsType<ObjectResult>(await Controller(_administrator).Albums(default)).StatusCode);

        // Another library's songs are not this administrator's to see or change.
        _access.Permissions[_administrator] = new(true, ["audiobooks"]);
        Assert.Equal(0, Body(((OkObjectResult)await Controller(_administrator).Songs(default)).Value).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task WithoutSavedAccessTheCoversSayWhereToGiveIt()
    {
        _settings.ApiKey = "";
        var refused = Assert.IsType<ObjectResult>(await Controller(_administrator).Albums(default));
        Assert.Equal((503, "backend_access_missing"), (refused.StatusCode, Body(refused.Value).GetProperty("code").GetString()));
        Assert.Contains("Settings → People and sign-in", Body(refused.Value).GetProperty("error").GetString());
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task WithoutSavedAccessASongsSuggestionSaysTheSame()
    {
        var song = await SongAsync("Song");
        _settings.ApiKey = "";
        var refused = Assert.IsType<ObjectResult>(await Controller(_administrator).SuggestLyrics(song, default));
        Assert.Equal((503, "backend_access_missing"), (refused.StatusCode, Body(refused.Value).GetProperty("code").GetString()));
        Assert.Contains("Settings → People and sign-in", Body(refused.Value).GetProperty("error").GetString());
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task JellyfinAlbumsWithoutACoverAreReadInPagesAndKeptForAMoment()
    {
        _server.Albums = [.. Enumerable.Range(0, 1003).Select(number => ($"album-{number:0000}", $"Album {number:0000}", number % 500 == 1 ? null : (string?)"tag"))];
        var admin = Controller(_administrator);

        var list = Body(Assert.IsType<OkObjectResult>(await admin.Albums(default)).Value);
        Assert.Equal(["Album 0001", "Album 0501", "Album 1001"], list.GetProperty("albums").EnumerateArray().Select(album => album.GetProperty("title").GetString()));
        Assert.Equal((3, "jellyfin"), (list.GetProperty("total").GetInt32(), list.GetProperty("server").GetString()));
        Assert.Equal("/media/music/Artist/Album 0001", list.GetProperty("albums")[0].GetProperty("folder").GetString());
        // Three pages for a thousand albums, and none of them asked about on its own.
        Assert.Equal(3, _server.Requests.Count);

        Assert.Equal(1, Body(((OkObjectResult)await admin.Albums(default, search: "0501")).Value).GetProperty("total").GetInt32());
        await admin.Albums(default, offset: 2);
        Assert.Equal(3, _server.Requests.Count);
        await admin.Albums(default, refresh: true);
        Assert.Equal(6, _server.Requests.Count);
        _services.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ASubsonicServersAlbumsComeFromTheIndexAndItsSongsAreNotListed()
    {
        await SongAsync("One", album: "Bare", path: "Artist/Bare/01.flac", user: _other);
        await SongAsync("Two", album: "Bare", path: "Artist/Bare/02.flac", user: _other);
        await SongAsync("Three", album: "Half", path: "Artist/Half/01.flac", user: _other);
        await SongAsync("Four", album: "Half", path: "Artist/Half/02.flac", user: _other, cover: "subsonic-cover:al-1");
        // Another artist's album of the same name keeps its own row.
        await SongAsync("Five", artist: "Someone", album: "Half", path: "Someone/Half/01.flac", user: _other);
        var admin = Controller(_other, backend: "subsonic");

        var albums = Body(Assert.IsType<OkObjectResult>(await admin.Albums(default)).Value);
        Assert.Equal("subsonic", albums.GetProperty("server").GetString());
        Assert.Equal([("Bare", "Artist/Bare"), ("Half", "Someone/Half")], albums.GetProperty("albums").EnumerateArray()
            .Select(album => (album.GetProperty("title").GetString()!, album.GetProperty("folder").GetString()!)));

        var songs = Body(Assert.IsType<OkObjectResult>(await admin.Songs(default)).Value);
        Assert.False(songs.GetProperty("supported").GetBoolean());
        Assert.Empty(songs.GetProperty("songs").EnumerateArray());
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task ACoverIsSuggestedForTheAlbumItselfAndCanBeSaved()
    {
        _server.Albums = [("album-1", "Bare", null)];
        var picture = Picture(640);
        _server.Pictures["https://img.example.com/bare.jpg"] = picture;
        _server.Pictures["https://img.example.com/small.jpg"] = Picture(120);
        Search("deezer",
            new() { Title = "Bare Trees", Artist = "Artist", ExternalProvider = "deezer", CoverArtUrl = "https://img.example.com/trees.jpg" },
            new() { Title = "Bare", Artist = "Someone Else", ExternalProvider = "deezer", CoverArtUrl = "https://img.example.com/else.jpg" },
            new() { Title = "Bare", Artist = "Artist", ExternalProvider = "deezer", CoverArtUrl = "/api/admin/providers/deezer/cover" },
            new() { Title = "Bare (Deluxe Edition)", Artist = "Artist", ExternalProvider = "deezer", CoverArtUrl = "https://img.example.com/small.jpg" });
        Search(null, new Album { Title = "Bare", Artist = "Artist", ExternalProvider = "qobuz", CoverArtUrl = "https://img.example.com/bare.jpg" });
        var admin = Controller(_administrator);
        Assert.IsType<NotFoundObjectResult>(await admin.CoverImage("album-1", default));

        var suggestion = Body(Assert.IsType<OkObjectResult>(await admin.SuggestCover("album-1", default)).Value);
        Assert.Equal(("found", "qobuz", "Bare", "Artist", 640, 640, picture.Length, "cover.jpg"), (suggestion.GetProperty("state").GetString(),
            suggestion.GetProperty("source").GetString(), suggestion.GetProperty("title").GetString(), suggestion.GetProperty("artist").GetString(),
            suggestion.GetProperty("width").GetInt32(), suggestion.GetProperty("height").GetInt32(), suggestion.GetProperty("bytes").GetInt32(),
            suggestion.GetProperty("fileName").GetString()));
        // Neither the wrong album, the wrong artist nor a service's own mark was fetched; the thumbnail was, and passed over.
        Assert.Equal(["GET /small.jpg", "GET /bare.jpg"], _server.Requests.Where(request => request.EndsWith(".jpg", StringComparison.Ordinal)));

        var shown = Assert.IsType<FileContentResult>(await admin.CoverImage("album-1", default));
        Assert.Equal(picture, shown.FileContents);
        Assert.Equal(("image/jpeg", ""), (shown.ContentType, shown.FileDownloadName));
        Assert.Equal("cover.jpg", Assert.IsType<FileContentResult>(await admin.CoverImage("album-1", default, download: true)).FileDownloadName);
        // Asked for again, nothing is searched or fetched; the list says a cover was found.
        var asked = _server.Requests.Count;
        await admin.SuggestCover("album-1", default);
        Assert.Equal("found", Body(((OkObjectResult)await admin.Albums(default)).Value).GetProperty("albums")[0].GetProperty("suggestion").GetProperty("state").GetString());
        Assert.Equal(asked, _server.Requests.Count);
        Assert.IsType<NotFoundObjectResult>(await admin.SuggestCover("album-2", default));
        Assert.False(File.Exists(Path.Combine(Music, "Artist", "Bare", "cover.jpg")));
    }

    [Fact]
    public async Task AnAlbumNoServiceKnowsIsToldApartFromOneTheyHaveNotAnsweredFor()
    {
        _server.Albums = [("album-1", "Bare", null), ("album-2", "Other", null)];
        _services.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 8, 0, "deezer")).ThrowsAsync(new HttpRequestException());
        var answer = new SearchResult { Incomplete = true };
        _services.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 8, 0, null)).ReturnsAsync(() => answer);

        Assert.Equal("pending", (await _covers.SuggestAsync(Execution(_administrator), "album-1"))!.State);
        answer = new();
        Assert.Equal("none", (await _covers.SuggestAsync(Execution(_administrator), "album-1"))!.State);
        Assert.Equal("none", (await _covers.ListAsync(Execution(_administrator), "bare", 0, 50)).Albums[0].Suggestion!.State);
        Assert.Null((await _covers.ListAsync(Execution(_administrator), "other", 0, 50)).Albums[0].Suggestion);

        // Looking again after nothing was found asks the services again, not what they answered a moment ago.
        _services.Verify(item => item.SearchAsync(It.Is<ProtocolExecutionContext>(context => context.RefreshSearch), It.IsAny<string>(), 0, 8, 0, null), Times.Never);
        _server.Pictures["https://img.example.com/bare.jpg"] = Picture(640);
        answer = new() { Albums = [new() { Title = "Bare", Artist = "Artist", ExternalProvider = "qobuz", CoverArtUrl = "https://img.example.com/bare.jpg" }] };
        Assert.Equal("found", (await _covers.SuggestAsync(Execution(_administrator), "album-1"))!.State);
        _services.Verify(item => item.SearchAsync(It.Is<ProtocolExecutionContext>(context => context.RefreshSearch), It.IsAny<string>(), 0, 8, 0, null), Times.Once);
    }

    private void Search(string? source, params Album[] albums) =>
        _services.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Bare", 0, 8, 0, source))
            .ReturnsAsync(new SearchResult { Albums = [.. albums] });

    private static byte[] Picture(int side)
    {
        using var bitmap = new SKBitmap(side, side);
        bitmap.Erase(SKColors.SteelBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return encoded.ToArray();
    }

    private async Task<Guid> SongAsync(string title, bool? hasLyrics = false, string artist = "Artist", string album = "Album", string library = "music",
        string? path = null, bool gone = false, Guid? user = null, string? cover = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = _factory.CreateDbContext();
        db.LibraryTracks.Add(new()
        {
            Id = id,
            OwnerUserId = user ?? _administrator,
            Protocol = user == _other ? "subsonic" : "jellyfin",
            BackendInstanceId = "backend",
            BackendLibraryId = library,
            BackendItemId = "item-" + title,
            FilePath = path ?? "/media/music/Artist/Album/01 Song.wav",
            Title = title,
            Artist = artist,
            Album = album,
            ProviderIdsJson = "{}",
            DurationMilliseconds = 4000,
            CoverArtReference = cover,
            HasLyrics = user == _other ? null : hasLyrics,
            IndexedAt = gone ? LibraryTrackRecord.Gone : _clock.UtcNow,
            SourceModifiedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
            Revision = 1
        });
        await db.SaveChangesAsync();
        return id;
    }

    private IEnumerable<string> Handed() => _server.Requests.Where(request => request.StartsWith("POST", StringComparison.Ordinal));

    private async Task<DurableJobCompletion?> RunAsync()
    {
        if (await _jobs.ClaimNextAsync("lyrics-test", [ChosenLyricsFiles.JobType]) is not { } claim) return null;
        var completion = await _writer.ExecuteAsync(new(claim, null!), default);
        await _jobs.CompleteAsync(claim, completion);
        return completion;
    }

    private static ProtocolExecutionContext Execution(Guid user) => new(ProtocolKind.Jellyfin, "backend", "principal-ada",
        new(user, "jellyfin", "backend", "principal-ada", "Ada", true), "lyrics-test", DateTimeOffset.UtcNow.AddMinutes(5), default);

    private LibraryLyricsAndCoversController Controller(Guid user, bool administrator = true, bool validToken = true, string backend = "jellyfin")
    {
        var context = new DefaultHttpContext { TraceIdentifier = "lyrics-test" };
        context.SignIn(user, administrator, userId: user == _administrator ? "principal-ada" : user == _listener ? "principal-ben" : "principal-dov",
            name: "Fixture", backendType: backend, instance: "backend", token: "");
        var antiforgery = new Mock<IAntiforgery>();
        antiforgery.Setup(item => item.GetAndStoreTokens(It.IsAny<HttpContext>()))
            .Returns(new AntiforgeryTokenSet("csrf-fixture", "cookie-fixture", "field", "X-Allstarr-CSRF"));
        antiforgery.Setup(item => item.IsRequestValidAsync(It.IsAny<HttpContext>())).ReturnsAsync(validToken);
        return new(_lyrics, _covers, new AdminProtocolExecutionContextFactory(_factory, new SystemPlatformClock()), antiforgery.Object)
        { ControllerContext = new() { HttpContext = context } };
    }

    private static JsonElement Body(object? value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    /// <summary>A clock that moves on by a set step at every look, so a lookup can take as long as a test wants.</summary>
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan EachRead { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks += EachRead.Ticks;
    }

    /// <summary>A media server with its lyrics and albums, and the places covers are fetched from.</summary>
    private sealed class MediaServer : HttpMessageHandler, IHttpClientFactory
    {
        public bool Away { get; set; }
        public bool RefusesLyrics { get; set; }
        public HashSet<string> Lyrics { get; } = [];
        public (string Id, string Title, string? Cover)[] Albums { get; set; } = [];
        public Dictionary<string, byte[]> Pictures { get; } = [];
        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!;
            var body = request.Content == null ? "" : " " + await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add($"{request.Method} {address.PathAndQuery}{body}");
            if (Away) return new(HttpStatusCode.ServiceUnavailable);
            if (address.Host == "img.example.com")
                return Pictures.TryGetValue(address.AbsoluteUri, out var bytes)
                    ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : new(HttpStatusCode.NotFound);
            Assert.Contains("Token=\"server-key\"", string.Join(' ', request.Headers.GetValues("Authorization")), StringComparison.Ordinal);
            if (address.AbsolutePath == "/Items")
            {
                var query = System.Web.HttpUtility.ParseQueryString(address.Query);
                Assert.Equal(("MusicAlbum", "music", "principal-ada"), (query["IncludeItemTypes"], query["ParentId"], query["UserId"]));
                var items = Albums.Skip(int.Parse(query["StartIndex"]!)).Take(int.Parse(query["Limit"]!)).Select(album => new
                {
                    album.Id,
                    Name = album.Title,
                    AlbumArtist = "Artist",
                    Path = "/media/music/Artist/" + album.Title,
                    ImageTags = album.Cover == null ? new Dictionary<string, string>() : new() { ["Primary"] = album.Cover }
                });
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { Items = items, TotalRecordCount = Albums.Length })) };
            }
            var item = address.AbsolutePath.Split('/')[2];
            if (request.Method == HttpMethod.Get) return new(Lyrics.Contains(item) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            if (RefusesLyrics) return new(HttpStatusCode.InternalServerError);
            Lyrics.Add(item);
            return new(HttpStatusCode.OK);
        }
    }
}
