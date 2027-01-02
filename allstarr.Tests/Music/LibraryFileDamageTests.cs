using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed class LibraryFileDamageTests : IAsyncLifetime
{
    private const string Song = "0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a01";
    private static readonly DateTime Ripped = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "allstarr-file-damage", Guid.NewGuid().ToString("N"));
    private readonly Guid _administrator = Guid.CreateVersion7();
    private readonly Guid _listener = Guid.CreateVersion7();
    private readonly Guid _outsider = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();
    private readonly TestClock _clock = new(new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly MediaServer _server = new();
    private readonly MediaConversionGate _conversions = new();
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private DurableJobQueue _jobs = null!;
    private TestBackendLibraryAccess _access = null!;
    private LibraryFileDamage _damage = null!;

    private string Mounted => Path.Combine(_directory, "music", "Artist", "Album", "01 Song.wav");
    private string Workspace => Path.Combine(_directory, "cache", "file-checks");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Mounted)!);
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = _factory.CreateDbContext())
        {
            UserRecord User(Guid id, string name, string backend = "jellyfin") => new()
            {
                Id = id,
                DisplayName = name,
                Enabled = true,
                IsAdmin = id == _administrator,
                BackendType = backend,
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal-" + name.ToLowerInvariant(),
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            };
            db.Users.AddRange(User(_administrator, "Ada"), User(_listener, "Ben"), User(_outsider, "Cleo"), User(_other, "Dov", "subsonic"));
            await db.SaveChangesAsync();
        }
        var options = new DurableJobOptions();
        _jobs = new(_factory, options, new JobPayloadPolicy(options), _clock);
        _access = new(_factory, "music");
        _access.Permissions[_outsider] = new(true, ["audiobooks"]);
        _damage = Create(_factory, _jobs, _clock, _access, _server, _directory, _conversions);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task APlayedFileIsReadOnceAndAgainOnlyWhenItChanged()
    {
        await TrackAsync();
        await RipAsync(12, Ripped);

        // Started twice before it was read, once by its dashed spelling, and by a second listener too: one read.
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await _damage.QueuePlayedAsync(_listener, Guid.Parse(Song).ToString("D"), default);
        await _damage.QueuePlayedAsync(_administrator, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Null(await RunAsync());
        Assert.Equal(1, (await CheckAsync()).Revision);

        var mark = Assert.Single(await ReadAsync(Song));
        Assert.Equal(new AudioDamageRange(12000, 20000), Assert.Single(mark.Value.Ranges));
        Assert.Equal(_clock.UtcNow, mark.Value.CheckedAt);
        Assert.Single(await ReadAsync(Guid.Parse(Song).ToString("D")));

        // Another play, on another day and by someone else, finds the file already read.
        _clock.UtcNow = _clock.UtcNow.AddDays(3);
        await _damage.QueuePlayedAsync(_administrator, Song, default);
        Assert.Null(await RunAsync());

        // A good copy in its place: the old mark goes at the play itself, before the new file is read.
        await RipAsync(20, Ripped.AddDays(1));
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Empty(await ReadAsync(Song));
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Empty(await ReadAsync(Song));
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Null(await RunAsync());

        // The damaged file put back is another change, not one already dealt with.
        await RipAsync(12, Ripped);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Single(await ReadAsync(Song));
        await using var db = _factory.CreateDbContext();
        Assert.Equal(LibraryFileCheckRecord.Damaged, Assert.Single(await db.LibraryFileChecks.AsNoTracking().ToArrayAsync()).State);
        Assert.Empty(_server.Requests);
    }

    [MediaToolsFact]
    public async Task AClipIsHalfAMinuteForListenersOfTheLibraryAndIsNoPlay()
    {
        await TrackAsync();
        await File.WriteAllBytesAsync(Mounted, AudioDamageCheckTests.Wave(90, 90));
        var clips = new LibrarySongClips(_factory, _access, Files(_factory, _server, _directory), _conversions);

        // Asked for by either spelling of the id.
        foreach (var id in new[] { Song, Guid.Parse(Song).ToString("D") })
        {
            var clip = await clips.OpenAsync(_listener, id, default);
            Assert.Equal("mp3", AudioMediaFacts.ReadPrefix(clip!, clip!.Length)!.Media.Codec);
            // 192 kbit/s for thirty seconds, give or take a frame.
            Assert.InRange(clip.Length, 700_000, 760_000);
        }

        Assert.Null(await clips.OpenAsync(_outsider, Song, default));
        Assert.Null(await clips.OpenAsync(_listener, "0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b01", default));
        File.Delete(Mounted);
        Assert.Null(await clips.OpenAsync(_listener, Song, default));
        Assert.Null(await RunAsync());
        await using var db = _factory.CreateDbContext();
        Assert.Empty(await db.AuditEvents.AsNoTracking().ToArrayAsync());
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(20_000L, 0)]
    [InlineData(36_000L, 6)]
    [InlineData(45_000L, 15)]
    [InlineData(180_000L, 60)]
    public void AClipStartsAThirdIntoTheSongAndStillFits(long? duration, int start) =>
        Assert.Equal(start, LibrarySongClips.StartSeconds(duration));

    [Fact]
    public async Task DamageIsToldOnceInPlainWordsAndWithoutThePath()
    {
        await TrackAsync();
        await RipAsync(12, Ripped);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await RunAsync();
        await _damage.CheckAgainAsync("jellyfin", "backend", (await CheckAsync()).Id, _administrator, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);

        await using var db = _factory.CreateDbContext();
        var told = Assert.Single(await db.AuditEvents.AsNoTracking().Where(item => item.Category == "library-file-check").ToArrayAsync());
        Assert.Equal(_listener, told.ActorUserId);
        using var details = JsonDocument.Parse(told.DetailsJson);
        Assert.Equal("The file of “Song” by Artist can't be read from 0:12 to 0:20. Some apps stop there and go to the next song. " +
            "Nothing was changed; a fresh copy of the file fixes it.", details.RootElement.GetProperty("message").GetString());
        Assert.DoesNotContain("/media/music", told.DetailsJson, StringComparison.Ordinal);
        Assert.Equal(2, (await CheckAsync()).Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileOutsideAllstarrsFoldersIsReadThroughTheMediaServer(bool jellyfin)
    {
        var item = jellyfin ? Song : "tr-101";
        await TrackAsync(item, "/srv/elsewhere/Song.wav", jellyfin ? "jellyfin" : "subsonic");
        _server.File = (AudioDamageCheckTests.Wave(20, 12), new DateTimeOffset(Ripped));
        var player = jellyfin ? _listener : _other;
        // What a stop in the middle of an earlier check left in the data folder.
        Directory.CreateDirectory(Workspace);
        await File.WriteAllTextAsync(Path.Combine(Workspace, "left.audio"), "half a song");

        await _damage.QueuePlayedAsync(player, item, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);

        await using var db = _factory.CreateDbContext();
        var check = Assert.Single(await db.LibraryFileChecks.AsNoTracking().ToArrayAsync());
        Assert.Equal(LibraryFileCheckRecord.Damaged, check.State);
        Assert.Contains("\"startMs\":12000", check.RangesJson, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Workspace));
        Assert.All(_server.Requests, request =>
        {
            Assert.Equal(jellyfin ? "GET /Items/" + Song + "/File" : "POST /rest/download.view", request.Route);
            if (jellyfin) Assert.Contains("server-key", request.Authorization, StringComparison.Ordinal);
            // The listener's own sign-in travels in the body, never in the address.
            else Assert.Equal("u=principal-dov&s=salt&id=tr-101", request.Body);
        });
        // Only the check itself fetched the whole file.
        Assert.Single(_server.Requests, request => request.Range == null);
        var asked = _server.Requests.Count;
        await _damage.QueuePlayedAsync(player, item, default);
        Assert.Null(await RunAsync());
        Assert.Equal(asked + 1, _server.Requests.Count);
    }

    [Fact]
    public async Task ASongTheMediaServerCannotOpenIsListedUntilItCan()
    {
        await TrackAsync();
        // Allstarr can read the file from its own folder all along.
        await RipAsync(20, Ripped);
        _server.File = (AudioDamageCheckTests.Wave(20, 20), new DateTimeOffset(Ripped));
        _server.Refuses = true;
        await _damage.QueueRefusedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);

        var listed = Assert.Single(await _damage.ListAsync("jellyfin", "backend", default));
        Assert.True(listed.Unopened);
        Assert.Empty(listed.Ranges);
        Assert.Empty(await ReadAsync(Song));
        await using (var db = _factory.CreateDbContext())
        {
            using var told = JsonDocument.Parse(Assert.Single(await db.AuditEvents.AsNoTracking()
                .Where(item => item.Category == "library-file-check").ToArrayAsync()).DetailsJson);
            Assert.Equal("Your media server can't open the file of “Song” by Artist, so it doesn't play. " +
                "It may not have permission to read the file.", told.RootElement.GetProperty("message").GetString());
        }

        // Some apps report a play even when nothing was sent.
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await RunAsync();
        await _damage.CheckAgainAsync("jellyfin", "backend", listed.Id, _administrator, default);
        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync())!.Kind);
        Assert.Single(await _damage.ListAsync("jellyfin", "backend", default));

        _server.Refuses = false;
        await _damage.CheckAgainAsync("jellyfin", "backend", listed.Id, _administrator, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Empty(await _damage.ListAsync("jellyfin", "backend", default));
    }

    [Fact]
    public async Task ARefusedPlayIsNotListedWhenTheFileOpensAfterAll()
    {
        await TrackAsync();
        await RipAsync(20, Ripped);
        _server.File = (AudioDamageCheckTests.Wave(20, 20), new DateTimeOffset(Ripped));
        await _damage.QueueRefusedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Empty(await _damage.ListAsync("jellyfin", "backend", default));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("message")]
    [InlineData("cut off")]
    public async Task AFileThatCannotBeHadIsNeitherRecordedNorTriedInALoop(string answer)
    {
        await TrackAsync(path: "/srv/elsewhere/Song.wav");
        if (answer != "missing") _server.File = (AudioDamageCheckTests.Wave(20, 20), new DateTimeOffset(Ripped));
        _server.Message = answer == "message";
        _server.CutOff = answer == "cut off";

        await _damage.QueuePlayedAsync(_listener, Song, default);
        var completion = await RunAsync();

        // A fetch that stops part-way is found out while the check runs; the others before there is anything to do.
        if (answer == "cut off") Assert.Equal(DurableJobCompletionKind.Cancelled, completion!.Kind);
        else Assert.Null(completion);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Null(await RunAsync());
        await using var db = _factory.CreateDbContext();
        Assert.Empty(await db.LibraryFileChecks.ToArrayAsync());
        Assert.True(!Directory.Exists(Workspace) || Directory.GetFiles(Workspace).Length == 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileOverTheLimitIsNotFetchedAgainForTheSameVersion(bool stated)
    {
        _damage = Create(_factory, _jobs, _clock, _access, _server, _directory, maximumBytes: 100_000);
        await TrackAsync(path: "/srv/elsewhere/Song.wav");
        _server.File = (AudioDamageCheckTests.Wave(20, 12), new DateTimeOffset(Ripped));
        _server.StatesSize = stated;

        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);

        // Refused by the size it states, or stopped on the way once it turns out to be larger.
        if (stated) Assert.Equal(0, _server.Sent);
        else Assert.InRange(_server.Sent, 100_001, _server.File.Value.Bytes.Length - 1);
        Assert.Empty(Directory.GetFiles(Workspace));
        Assert.Equal(LibraryFileCheckRecord.Unknown, (await CheckAsync()).State);
        Assert.Empty(await ReadAsync(Song));
        _clock.UtcNow = _clock.UtcNow.AddDays(3);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await _damage.QueuePlayedAsync(_administrator, Song, default);
        Assert.Null(await RunAsync());
        Assert.Single(_server.Requests, request => request.Range == null);

        // A smaller file in its place is another version, and is read.
        _server.File = (AudioDamageCheckTests.Wave(4, 2), new DateTimeOffset(Ripped.AddDays(1)));
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Equal(new AudioDamageRange(2000, 4000), Assert.Single(Assert.Single(await ReadAsync(Song)).Value.Ranges));
        Assert.Empty(Directory.GetFiles(Workspace));
    }

    [Fact]
    public async Task AMountedFileHasNoLimitAndItsMarkOutlivesACheckThatCannotReadIt()
    {
        _damage = Create(_factory, _jobs, _clock, _access, _server, _directory, maximumBytes: 100_000);
        await TrackAsync();
        await RipAsync(12, Ripped);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Single(await ReadAsync(Song));

        // The folder is no longer mounted, and the same file is too large to fetch.
        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.ExecuteUpdateAsync(update => update.SetProperty(track => track.FilePath, "/srv/elsewhere/Song.wav"));
        _server.File = (AudioDamageCheckTests.Wave(20, 12), new DateTimeOffset(Ripped));
        await _damage.CheckAgainAsync("jellyfin", "backend", (await CheckAsync()).Id, _administrator, default);
        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync())!.Kind);
        Assert.Single(await ReadAsync(Song));
    }

    [Fact]
    public async Task AFetchStopsWhenTheDiskFillsUpAndIsTriedAgainAnotherDay()
    {
        var asked = 0;
        var full = true;
        // Room enough when the fetch starts, and none after its first block.
        _damage = Create(_factory, _jobs, _clock, _access, _server, _directory, freeBytes: () => full && asked++ > 1 ? 0 : long.MaxValue);
        await TrackAsync(path: "/srv/elsewhere/Song.wav");
        _server.File = (AudioDamageCheckTests.Wave(20, 12), new DateTimeOffset(Ripped));

        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Cancelled, (await RunAsync())!.Kind);
        Assert.InRange(_server.Sent, 1, _server.File.Value.Bytes.Length);
        Assert.Empty(Directory.GetFiles(Workspace));
        await using (var db = _factory.CreateDbContext())
            Assert.Empty(await db.LibraryFileChecks.ToArrayAsync());

        full = false;
        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Single(await ReadAsync(Song));
    }

    [Fact]
    public async Task OnlySongsTheListenerMayOpenAreChecked()
    {
        await TrackAsync();
        await RipAsync(12, Ripped);

        await _damage.QueuePlayedAsync(_outsider, Song, default);
        await _damage.QueuePlayedAsync(_listener, "ext-deezer-song-1", default);
        await _damage.QueuePlayedAsync(_listener, "0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b02", default);
        await using (var db = _factory.CreateDbContext())
            await db.Users.Where(user => user.Id == _administrator).ExecuteUpdateAsync(update => update.SetProperty(user => user.IsSynthetic, true));
        await _damage.QueuePlayedAsync(_administrator, Song, default);

        Assert.Null(await RunAsync());
    }

    [Fact]
    public async Task ACheckWaitsWhilePlaybackIsConverting()
    {
        await TrackAsync();
        await RipAsync(12, Ripped);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        using (await _conversions.EnterAsync(default))
        using (await _conversions.EnterAsync(default))
        {
            var waiting = await RunAsync();
            Assert.Equal(DurableJobCompletionKind.Deferred, waiting!.Kind);
            Assert.Equal(_clock.UtcNow.AddMinutes(1), waiting.WaitingUntil);
        }
        Assert.Empty(await ReadAsync(Song));

        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Single(await ReadAsync(Song));
    }

    [Fact]
    public async Task AdministratorsListCheckAgainAndHideDamagedFiles()
    {
        await TrackAsync();
        await RipAsync(12, Ripped);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await RunAsync();
        var admin = Controller(_administrator, administrator: true);

        var list = Body(Assert.IsType<OkObjectResult>(await admin.List(default)).Value);
        var file = Assert.Single(list.GetProperty("files").EnumerateArray());
        Assert.Equal(["id", "libraryTrackId", "title", "artist", "album", "filePath", "ranges", "checkedAt", "unopened", "hidden"], file.EnumerateObject().Select(field => field.Name));
        Assert.Equal("/media/music/Artist/Album/01 Song.wav", file.GetProperty("filePath").GetString());
        Assert.Equal("""[{"startMs":12000,"endMs":20000}]""", file.GetProperty("ranges").GetRawText());
        Assert.False(file.GetProperty("hidden").GetBoolean());
        Assert.False(list.TryGetProperty("hidden", out _));
        Assert.Equal("csrf-fixture", list.GetProperty("csrfToken").GetString());
        var id = file.GetProperty("id").GetGuid();

        var again = Assert.IsType<AcceptedResult>(await admin.Check(id, default));
        Assert.NotEqual(Guid.Empty, Body(again.Value).GetProperty("jobId").GetGuid());
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync())!.Kind);
        Assert.Single(Body(Assert.IsType<OkObjectResult>(await admin.List(default)).Value).GetProperty("files").EnumerateArray());

        // Hidden, the file stays in the list and says so, even after another check of the same file; an app that plays
        // the song still needs to know.
        Assert.True(Body(Assert.IsType<OkObjectResult>(await admin.Hide(id, default)).Value).GetProperty("hidden").GetBoolean());
        await admin.Check(id, default);
        await RunAsync();
        Assert.True((await ListedAsync()).GetProperty("hidden").GetBoolean());
        Assert.Single(await ReadAsync(Song));
        Assert.False(Body(Assert.IsType<OkObjectResult>(await admin.Show(id, default)).Value).GetProperty("hidden").GetBoolean());
        Assert.False((await ListedAsync()).GetProperty("hidden").GetBoolean());
        await admin.Hide(id, default);

        // Another broken file in its place is news again.
        await RipAsync(10, Ripped.AddDays(1));
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await RunAsync();
        file = await ListedAsync();
        Assert.Equal(10000, file.GetProperty("ranges")[0].GetProperty("startMs").GetInt64());
        Assert.False(file.GetProperty("hidden").GetBoolean());

        Assert.IsType<NotFoundObjectResult>(await admin.Check(Guid.NewGuid(), default));
        Assert.IsType<NotFoundObjectResult>(await admin.Hide(Guid.NewGuid(), default));
        Assert.IsType<NotFoundObjectResult>(await admin.Show(Guid.NewGuid(), default));
        // A good copy in its place ends the mark, so there is nothing left to show.
        await admin.Hide(id, default);
        await RipAsync(20, Ripped.AddDays(2));
        await _damage.QueuePlayedAsync(_listener, Song, default);
        Assert.IsType<NotFoundObjectResult>(await admin.Show(id, default));

        async Task<JsonElement> ListedAsync() =>
            Assert.Single(Body(Assert.IsType<OkObjectResult>(await admin.List(default)).Value).GetProperty("files").EnumerateArray());
    }

    [Fact]
    public async Task ListenersCannotReachTheDamagedFilesList()
    {
        await TrackAsync();
        await RipAsync(12, Ripped);
        await _damage.QueuePlayedAsync(_listener, Song, default);
        await RunAsync();
        var id = (await CheckAsync()).Id;
        await Controller(_administrator, administrator: true).Hide(id, default);
        var listener = Controller(_listener, administrator: false);

        foreach (var answer in new[] { await listener.List(default), await listener.Check(id, default), await listener.Hide(id, default), await listener.Show(id, default) })
        {
            var refused = Assert.IsType<ObjectResult>(answer);
            Assert.Equal(403, refused.StatusCode);
            Assert.DoesNotContain("/media/music", JsonSerializer.Serialize(refused.Value), StringComparison.Ordinal);
        }
        // An administrator of another media server, whose library doesn't hold the file, sees none of it either.
        var elsewhere = Body(Assert.IsType<OkObjectResult>(await Controller(_other, administrator: true).List(default)).Value);
        Assert.Empty(elsewhere.GetProperty("files").EnumerateArray());
        // One whose own account can't open the song is told so instead of having it read for them.
        Assert.IsType<ConflictObjectResult>(await Controller(_outsider, administrator: true).Check(id, default));
        // Without the page's form token nothing changes: the file stays hidden here, and can't be hidden either.
        var forged = Controller(_administrator, administrator: true, validToken: false);
        foreach (var answer in new[] { await forged.Show(id, default), await forged.Hide(id, default), await forged.Check(id, default) })
            Assert.IsType<BadRequestObjectResult>(answer);
        Assert.NotNull((await CheckAsync()).HiddenAt);
    }

    [Fact]
    public void ManyUnreadablePartsAreCountedInsteadOfListed()
    {
        var track = new LibraryTrackRecord { Title = "Song", Artist = "" };
        Assert.StartsWith("The file of “Song” can't be read from 1:05 to 61:00, and in 1 more place. ",
            LibraryFileDamage.Sentence(track, [new(65000, 3660000), new(3700000, 3701000)]), StringComparison.Ordinal);
        Assert.Contains(", and in 2 more places. ",
            LibraryFileDamage.Sentence(track, [new(0, 1000), new(5000, 6000), new(9000, 9900)]), StringComparison.Ordinal);
    }

    /// <summary>The owner with a music folder at <c>/media/music</c> and a media server that answers from a test.</summary>
    internal static LibraryFileDamage Create(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs, IPlatformClock clock,
        IBackendLibraryAccessResolver access, IHttpClientFactory server, string directory, MediaConversionGate? conversions = null,
        long maximumBytes = LibraryFileSource.MaximumFetched, Func<long>? freeBytes = null)
        => new(factory, access, Files(factory, server, directory, maximumBytes, freeBytes), new AudioDamageCheck(), jobs, conversions ?? new(), clock);

    /// <summary>Reads library files from the directory's music folder, else from the given media server.</summary>
    internal static LibraryFileSource Files(IDbContextFactory<AllstarrDbContext> factory, IHttpClientFactory server, string directory,
        long maximumBytes = LibraryFileSource.MaximumFetched, Func<long>? freeBytes = null)
    {
        var music = Path.Combine(directory, "music");
        var settings = new Mock<IDurableRuntimeSettings>();
        var value = JsonSerializer.Serialize(new[] { new PromotionRoot(Guid.CreateVersion7(), "Music", music, "/media/music", "music") });
        settings.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        var roots = new PromotionRoots(settings.Object, factory, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Promotion:AllowedBase"] = directory }).Build());
        var signIn = new Mock<IBackendPlaylistAuthenticationResolver>();
        signIn.Setup(item => item.ResolveAsync(It.IsAny<BackendPlaylistTargetContext>(), It.IsAny<CancellationToken>()))
            .Returns((BackendPlaylistTargetContext context, CancellationToken _) => ValueTask.FromResult(new BackendPlaylistAuthentication(
                new Dictionary<string, string>(), [new("u", context.VerifiedPrincipalId), new("s", "salt")])));
        return new(new LibraryFileLyrics(roots), server,
            Options.Create(new JellyfinSettings { Url = "http://jellyfin.example.com", ApiKey = "server-key" }),
            Options.Create(new SubsonicSettings { Url = "http://subsonic.example.com" }), signIn.Object, new StorageOptions { DataDirectory = directory })
        { MaximumBytes = maximumBytes, FreeBytes = _ => freeBytes?.Invoke() ?? long.MaxValue };
    }

    private async Task TrackAsync(string item = Song, string path = "/media/music/Artist/Album/01 Song.wav", string protocol = "jellyfin")
    {
        await using var db = _factory.CreateDbContext();
        db.LibraryTracks.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = protocol == "subsonic" ? _other : _administrator,
            Protocol = protocol,
            BackendInstanceId = "backend",
            BackendLibraryId = "music",
            BackendItemId = item,
            FilePath = path,
            Title = "Song",
            Artist = "Artist",
            Album = "Album",
            ProviderIdsJson = "{}",
            IndexedAt = _clock.UtcNow,
            SourceModifiedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
            Revision = 1
        });
        await db.SaveChangesAsync();
    }

    private async Task RipAsync(int seconds, DateTime modified)
    {
        await File.WriteAllBytesAsync(Mounted, AudioDamageCheckTests.Wave(20, seconds));
        File.SetLastWriteTimeUtc(Mounted, modified);
    }

    private async Task<DurableJobCompletion?> RunAsync()
    {
        if (await _jobs.ClaimNextAsync("worker", [LibraryFileCheckJobHandler.Type]) is not { } claim) return null;
        var completion = await new LibraryFileCheckJobHandler(_damage).ExecuteAsync(new(claim, null!), default);
        await _jobs.CompleteAsync(claim, completion);
        return completion;
    }

    private Task<IReadOnlyDictionary<string, LibraryFileDamageMark>> ReadAsync(string item) => _damage.ReadAsync(
        new(ProtocolKind.Jellyfin, "backend", "principal-ben", null, "correlation", _clock.UtcNow.AddMinutes(1), default), [item], default);

    private async Task<LibraryFileCheckRecord> CheckAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.LibraryFileChecks.AsNoTracking().SingleAsync();
    }

    private LibraryDamagedFilesController Controller(Guid user, bool administrator, bool validToken = true)
    {
        var context = new DefaultHttpContext();
        context.SignIn(user, administrator, userId: user.ToString("N"), name: "Fixture", token: "");
        var antiforgery = new Mock<IAntiforgery>();
        antiforgery.Setup(item => item.GetAndStoreTokens(It.IsAny<HttpContext>()))
            .Returns(new AntiforgeryTokenSet("csrf-fixture", "cookie-fixture", "field", "X-Allstarr-CSRF"));
        antiforgery.Setup(item => item.IsRequestValidAsync(It.IsAny<HttpContext>())).ReturnsAsync(validToken);
        return new(_damage, _factory, antiforgery.Object) { ControllerContext = new() { HttpContext = context } };
    }

    private static JsonElement Body(object? value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    internal sealed record MediaServerRequest(string Route, string? Range, string Authorization, string Body);

    /// <summary>A media server that holds one file, or none.</summary>
    internal sealed class MediaServer : HttpMessageHandler, IHttpClientFactory
    {
        public (byte[] Bytes, DateTimeOffset Modified)? File { get; set; }
        public bool Message { get; set; }
        /// <summary>True for a server that isn't allowed to read the file, and says so with an error.</summary>
        public bool Refuses { get; set; }
        public bool CutOff { get; set; }
        /// <summary>False for a server that sends files in chunks and never says how large they are.</summary>
        public bool StatesSize { get; set; } = true;
        /// <summary>How much of any whole file was read from it.</summary>
        public long Sent { get; private set; }
        public List<MediaServerRequest> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new($"{request.Method} {request.RequestUri!.PathAndQuery}", request.Headers.Range?.ToString(),
                request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : "",
                request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (File is not { } file) return new(HttpStatusCode.NotFound);
            if (Refuses) return new(HttpStatusCode.InternalServerError);
            if (Message) return new(HttpStatusCode.OK) { Content = new StringContent("{}", null, "application/json") };
            var partial = request.Headers.Range != null;
            HttpContent content = partial ? new ByteArrayContent(file.Bytes[..1]) : new StreamContent(new Sending(this, file.Bytes));
            content.Headers.ContentType = new("audio/wav");
            content.Headers.LastModified = file.Modified;
            var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content };
            if (partial) content.Headers.ContentRange = StatesSize ? new ContentRangeHeaderValue(0, 0, file.Bytes.Length) : new ContentRangeHeaderValue(0, 0);
            else if (StatesSize) content.Headers.ContentLength = file.Bytes.Length;
            else response.Headers.TransferEncodingChunked = true;
            return response;
        }

        // The file as it comes off the network: its size isn't known from the stream, and it may drop half-way.
        private sealed class Sending(MediaServer server, byte[] bytes) : MemoryStream(bytes, 0, server.CutOff ? bytes.Length / 2 : bytes.Length)
        {
            public override bool CanSeek => false;
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var read = await base.ReadAsync(buffer, cancellationToken);
                server.Sent += read;
                return read > 0 || !server.CutOff ? read : throw new HttpIOException(HttpRequestError.ResponseEnded);
            }
        }
    }
}
