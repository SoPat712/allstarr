using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Core.Intelligence;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests.Storage;

public sealed class SongReplacementsTests : IAsyncLifetime
{
    private const string OldIsrc = "QZAAA2600001", NewIsrc = "QZAAA2600002";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "allstarr-replacements", Guid.NewGuid().ToString("N"));
    private readonly Guid _admin = Guid.CreateVersion7(), _listener = Guid.CreateVersion7(), _rootId = Guid.CreateVersion7();
    private readonly Guid _track = Guid.CreateVersion7(), _oldRecording = Guid.CreateVersion7(), _newRecording = Guid.CreateVersion7();
    private readonly DateTimeOffset _now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeDownloads _downloads = new();
    private readonly CutFiles _files = new();
    private readonly Log _log = new();
    private readonly Mock<ISongPlaylists> _playlists = new();
    private readonly Mock<IProtocolProviderGateway> _providers = new();
    private readonly Song _offer = new()
    {
        Title = "Paper Lanterns",
        Artist = "Mara Quill",
        Album = "Harbour Lights",
        Isrc = NewIsrc,
        Duration = 200,
        ExternalProvider = "service",
        ExternalId = "explicit-1",
        ExplicitContentLyrics = 1
    };
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private DurableJobQueue _jobs = null!;
    private SongReplacements _replacements = null!;
    private string _music = null!;

    public async Task InitializeAsync()
    {
        _music = Path.Combine(_directory, "library", "music");
        Directory.CreateDirectory(_music);
        _downloads.Folder = Directory.CreateDirectory(Path.Combine(_directory, "downloads")).FullName;
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = _factory.CreateDbContext())
        {
            db.Users.AddRange(User(_admin, true), User(_listener, false));
            db.CanonicalRecordings.AddRange(Recording(_oldRecording), Recording(_newRecording));
            await db.SaveChangesAsync();
        }
        var settings = new Mock<IDurableRuntimeSettings>();
        var value = JsonSerializer.Serialize(new[] { new PromotionRoot(_rootId, "Music", _music, "/media/music", "music") });
        settings.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        var roots = new PromotionRoots(settings.Object, _factory, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Promotion:AllowedBase"] = Path.Combine(_directory, "library") }).Build());
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        var providers = _providers;
        providers.Setup(item => item.GetExactSongAsync(It.IsAny<ProtocolExecutionContext>(), "service", "explicit-1")).ReturnsAsync(_offer);
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), "ext-service-song-explicit-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CanonicalRecordingIdentity(_newRecording, _admin, NewIsrc, null, 1));
        var clock = new Clock(_now);
        var options = new DurableJobOptions();
        _jobs = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), clock);
        _replacements = new SongReplacements(_factory, _jobs, roots, new LibraryFileLyrics(roots), new PromotionProfiles(_factory, roots, access.Object),
            access.Object, providers.Object, identities.Object, new FakeAudio(), _downloads,
            new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_directory, "workspaces") }, _files, clock, logger: _log, playlists: _playlists.Object);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task TheOldSongStaysUntilTheNewOneIsApprovedAndCanComeBack()
    {
        var path = await SongAsync("flac");
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".lrc"), "[00:01.00]Old words");
        var before = await File.ReadAllBytesAsync(path);

        var started = await _replacements.StartAsync(Context(), Request(SongReplacements.Clean), default);
        Assert.True(started.Working);
        await SucceedAsync();

        var ready = await _replacements.GetAsync(Context(), started.Id, default);
        Assert.Equal("ready", ready.State);
        Assert.Equal((OldIsrc, null), (ready.Old!.Isrc, ready.Old.Rating));
        Assert.Equal((NewIsrc, "explicit"), (ready.New!.Isrc, ready.New.Rating));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, await _replacements.AudioAsync(Context(), ready.Id, old: true, default));
        var fresh = (await _replacements.AudioAsync(Context(), ready.Id, old: false, default))!;
        Assert.DoesNotContain(_music, fresh, StringComparison.Ordinal);
        Assert.Equal("Old words", Assert.Single((await _replacements.LyricsAsync(Context(), ready.Id, old: true, default)).Lines).Text);

        await _replacements.ApproveAsync(Context(), ready.Id, default);
        await SucceedAsync();

        var replaced = await _replacements.GetAsync(Context(), ready.Id, default);
        Assert.True(replaced is { State: "replaced", CanUndo: true, CanDeleteOld: true, CanDiscard: false });
        using (var file = TagLib.File.Create(path))
            Assert.Equal(("Paper Lanterns", "Harbour Lights", 3u, NewIsrc), (file.Tag.Title, file.Tag.Album, file.Tag.Track, file.Tag.ISRC));
        var held = (await _replacements.AudioAsync(Context(), ready.Id, old: true, default))!;
        Assert.StartsWith(Path.Combine(_music, LibraryDuplicates.HoldingFolder), held, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(held));
        Assert.True(File.Exists(Path.ChangeExtension(held, ".lrc")));
        // Playlists that matched the clean version go on playing this song.
        await AssertRecordsAsync(_oldRecording, scans: 1);

        await _replacements.UndoAsync(Context(), ready.Id, default);
        await SucceedAsync();

        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Equal("[00:01.00]Old words", await File.ReadAllTextAsync(Path.ChangeExtension(path, ".lrc")));
        Assert.Equal("ready", (await _replacements.GetAsync(Context(), ready.Id, default)).State);
        await AssertRecordsAsync(_oldRecording, scans: 2);

        // The choice stays open: the same new file can go in again, and the old one be deleted then.
        await _replacements.ApproveAsync(Context(), ready.Id, default);
        await SucceedAsync();
        var final = await _replacements.DeleteOldAsync(Context(), ready.Id, default);
        Assert.True(final is { State: "replaced", CanUndo: false, CanDeleteOld: false, OldDeletedAt: not null });
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(held));
        Assert.Null(await _replacements.AudioAsync(Context(), ready.Id, old: true, default));
        await Assert.ThrowsAsync<SongReplacementException>(() => _replacements.UndoAsync(Context(), ready.Id, default));
    }

    // Allstarr stops dead at any of the moves, as in a power cut; the next run finishes the swap with both files whole.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ASwapCutShortGoesOnFromWhereItStopped(int step)
    {
        var (path, id, before) = await ReadyAsync("flac", withLyricsFile: true);
        await _replacements.ApproveAsync(Context(), id, default);
        var claim = await ClaimAsync();
        _files.FailAt(step, () => new InvalidOperationException("power cut"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _replacements.ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default));
        _files.FailAt(0, null);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await _replacements.ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default)).Kind);

        var held = (await _replacements.AudioAsync(Context(), id, old: true, default))!;
        Assert.Equal(before, await File.ReadAllBytesAsync(held));
        using (var file = TagLib.File.Create(path)) Assert.Equal(NewIsrc, file.Tag.ISRC);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.partial*"));
        // Another version is another recording, and nothing read from the old file says otherwise.
        await AssertRecordsAsync(_newRecording, scans: 1);
        await using var db = _factory.CreateDbContext();
        Assert.Equal((null, null, null), await db.LibraryTracks.Select(item => new ValueTuple<string?, string?, string?>(item.Isrc, item.FileIsrc,
            item.MusicBrainzRecordingId)).SingleAsync());
    }

    // The disk refuses one of the moves: the old song is back in its place and the choice stays open.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ASwapThatFailsPutsTheOldSongBack(int step)
    {
        var (path, id, before) = await ReadyAsync("flac", withLyricsFile: true);
        await _replacements.ApproveAsync(Context(), id, default);
        _files.FailAt(step, () => new IOException("disk"));

        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync()).Kind);

        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.True(File.Exists(Path.ChangeExtension(path, ".lrc")));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
        var row = await _replacements.GetAsync(Context(), id, default);
        Assert.True(row is { State: "ready", CanReplace: true, CanDiscard: true });
        await AssertRecordsAsync(_oldRecording, scans: 0);
    }

    [Fact]
    public async Task AFileThatChangedSinceTheComparisonIsNotReplaced()
    {
        var (path, id, _) = await ReadyAsync("flac");
        using (var file = TagLib.File.Create(path)) { file.Tag.Comment = "edited since"; file.Save(); }
        var edited = await File.ReadAllBytesAsync(path);
        await _replacements.ApproveAsync(Context(), id, default);

        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync()).Kind);

        Assert.Equal(edited, await File.ReadAllBytesAsync(path));
        Assert.Contains("changed since", (await _replacements.GetAsync(Context(), id, default)).Message);
    }

    [Fact]
    public async Task AnotherFormatGetsItsOwnEndingAndNeverTakesAnotherFilesPlace()
    {
        var (path, id, before) = await ReadyAsync("mp3");
        var place = Path.ChangeExtension(path, ".flac");
        await File.WriteAllTextAsync(place, "somebody else's file");
        await _replacements.ApproveAsync(Context(), id, default);
        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync()).Kind);
        Assert.Equal("somebody else's file", await File.ReadAllTextAsync(place));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));

        File.Delete(place);
        await _replacements.ApproveAsync(Context(), id, default);
        await SucceedAsync();

        Assert.False(File.Exists(path));
        using (var file = TagLib.File.Create(place)) Assert.Equal(("Harbour Lights", NewIsrc), (file.Tag.Album, file.Tag.ISRC));
        await using var db = _factory.CreateDbContext();
        var scan = await db.Jobs.SingleAsync(item => item.Type == "library.refresh");
        Assert.Contains("Mara Quill/Harbour Lights/03 Paper Lanterns.flac", scan.PayloadJson);
        // Under another name it is another item to the media server.
        Assert.Contains("\"ReplacedItemId\":null", scan.PayloadJson);
    }

    [Fact]
    public async Task AnotherFormatGoesBackIntoTheSongsPlaylists()
    {
        var (path, id, _) = await ReadyAsync("mp3");
        var place = Path.ChangeExtension(path, ".flac");
        _playlists.Setup(item => item.FindAsync("item-1", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("away"));
        await _replacements.ApproveAsync(Context(), id, default);
        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync()).Kind);
        Assert.True(File.Exists(path) && !File.Exists(place));
        Assert.Contains("which playlists", (await _replacements.GetAsync(Context(), id, default)).Message);

        _playlists.Setup(item => item.FindAsync("item-1", It.IsAny<CancellationToken>())).ReturnsAsync([new("mix", ["listener"], [4])]);
        await _replacements.ApproveAsync(Context(), id, default);
        await SucceedAsync();
        Assert.Equal([place + " mix 4"], await PlacesAsync());

        // The new file is an item of its own by now, which somebody put in a second playlist. The first one is still waiting.
        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.ExecuteUpdateAsync(update => update.SetProperty(item => item.BackendItemId, "item-2")
                .SetProperty(item => item.FilePath, "/media/music/Mara Quill/Harbour Lights/03 Paper Lanterns.flac"));
        _playlists.Setup(item => item.FindAsync("item-2", It.IsAny<CancellationToken>())).ReturnsAsync([new("later", ["listener"], [0])]);
        await _replacements.UndoAsync(Context(), id, default);
        await SucceedAsync();

        Assert.Equal([place + " mix 4", path + " later 0,mix 4"], await PlacesAsync());
        await AssertRecordsAsync(_oldRecording, scans: 2);

        async Task<string[]> PlacesAsync()
        {
            await using var db = _factory.CreateDbContext();
            var scans = await db.Jobs.Where(item => item.Type == "library.refresh").OrderBy(item => item.Id).Select(item => item.PayloadJson).ToArrayAsync();
            return [.. scans.Select(json => JsonSerializer.Deserialize<BackendLibraryRefreshJobPayload>(json)!.Replaced!)
                .Select(file => $"{file.Path} {string.Join(',', file.Playlists!.Select(item => $"{item.PlaylistId} {item.Positions.Single()}"))}")];
        }
    }

    [Fact]
    public async Task AnUndoFollowsARecordingThatWasMergedMeanwhile()
    {
        var (_, id, _) = await ReadyAsync("flac");
        await _replacements.ApproveAsync(Context(), id, default);
        await SucceedAsync();
        var kept = Guid.CreateVersion7();
        await using (var db = _factory.CreateDbContext())
        {
            db.CanonicalRecordings.Add(Recording(kept));
            await db.SaveChangesAsync();
            (await db.CanonicalRecordings.SingleAsync(item => item.Id == _oldRecording)).MergedIntoId = kept;
            await db.SaveChangesAsync();
        }

        await _replacements.UndoAsync(Context(), id, default);
        await SucceedAsync();

        await AssertRecordsAsync(kept, scans: 2);
    }

    [Fact]
    public async Task ADamagedSongKeepsItsRecording()
    {
        await SongAsync("flac");
        var id = (await _replacements.StartAsync(Context(), Request(SongReplacements.Damaged), default)).Id;
        await RunAsync();
        await _replacements.ApproveAsync(Context(), id, default);
        await SucceedAsync();
        await AssertRecordsAsync(_oldRecording, scans: 1);
        await using var db = _factory.CreateDbContext();
        // The same item under the same name: the media server reads it again, and nothing is handed over to another one.
        var scan = (await db.Jobs.SingleAsync(job => job.Type == "library.refresh")).PayloadJson;
        Assert.Contains("\"ReplacedItemId\":\"item-1\"", scan);
        Assert.Contains("\"RecordingIds\":null", scan);
    }

    [Fact]
    public async Task AVersionThatCannotBeFetchedChangesNothingAndCanBeTriedAgain()
    {
        var path = await SongAsync("flac");
        var before = await File.ReadAllBytesAsync(path);
        _downloads.Fail = true;
        var id = (await _replacements.StartAsync(Context(), Request(SongReplacements.Version), default)).Id;
        Assert.Equal(DurableJobCompletionKind.Failed, (await RunAsync()).Kind);
        var failed = await _replacements.GetAsync(Context(), id, default);
        Assert.True(failed is { State: "failed", CanRetry: true, CanDiscard: true, CanReplace: false });
        Assert.EndsWith("Nothing was changed.", failed.Message);

        _downloads.Fail = false;
        await _replacements.RetryAsync(Context(), id, default);
        await SucceedAsync();
        Assert.Equal("ready", (await _replacements.GetAsync(Context(), id, default)).State);

        await _replacements.DiscardAsync(Context(), id, default);
        Assert.Empty(await _replacements.ListAsync(Context(), default));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.False(Directory.Exists(Path.Combine(_directory, "workspaces", "replacements", id.ToString("N"))));
    }

    // The next try put "Getting the new version" over the reason the last one failed, so the page hardly ever told it.
    [Fact]
    public async Task ASongTheServiceDoesNotSendYetSaysSoUntilItComes()
    {
        await SongAsync("flac");
        var id = (await _replacements.StartAsync(Context(), Request(SongReplacements.Damaged), default)).Id;
        var claim = await ClaimAsync();
        var said = new List<string?>();
        _downloads.Asked = async () => said.Add((await _replacements.GetAsync(Context(), id, default)).Message);
        _downloads.Wait = "The service didn't send the song this time.";
        Assert.Equal(DurableJobCompletionKind.Deferred, (await _replacements.ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default)).Kind);
        await _replacements.ExecuteAsync(new(claim with { AttemptNumber = 2 }, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(["Getting the new version.", "The service didn't send the song this time. You can also stop and pick another version."], said);

        _downloads.Wait = null;
        Assert.Equal(DurableJobCompletionKind.Succeeded,
            (await _replacements.ExecuteAsync(new(claim with { AttemptNumber = 3 }, Mock.Of<IServiceProvider>()), default)).Kind);
        Assert.Equal("ready", (await _replacements.GetAsync(Context(), id, default)).State);
    }

    [Fact]
    public async Task OnlyAnAdministratorReplacesASongAndOnlyOnceAtATime()
    {
        await SongAsync("flac");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _replacements.StartAsync(Context(admin: false), Request(SongReplacements.Clean), default));
        var elsewhere = await Assert.ThrowsAsync<SongReplacementException>(() =>
            _replacements.StartAsync(Context(protocol: ProtocolKind.Subsonic), Request(SongReplacements.Clean), default));
        Assert.Contains("Jellyfin only", elsewhere.Message);
        var id = (await _replacements.StartAsync(Context(), Request(SongReplacements.Clean), default)).Id;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _replacements.GetAsync(Context(admin: false), id, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _replacements.ListAsync(Context(admin: false), default));
        Assert.Equal(409, (await Assert.ThrowsAsync<SongReplacementException>(() =>
            _replacements.StartAsync(Context(), Request(SongReplacements.Clean), default))).Status);
        // Nothing is swapped before somebody approved it.
        await Assert.ThrowsAsync<SongReplacementException>(() => _replacements.ApproveAsync(Context(), id, default));
    }

    [Fact]
    public async Task ThePageKnowsBothFilesBeforeAnythingIsFetched()
    {
        var path = await SongAsync("flac");
        var mine = await _replacements.FileAsync(Context(), _track, default);
        Assert.Equal(("flac", 16, OldIsrc, new FileInfo(path).Length), (mine.Codec, mine.BitDepth, mine.Isrc, mine.Size));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _replacements.FileAsync(Context(admin: false), _track, default));
        Assert.Equal(404, (await Assert.ThrowsAsync<SongReplacementException>(() => _replacements.FileAsync(Context(), Guid.NewGuid(), default))).Status);

        Serve("service", "explicit-1");
        var offered = await _replacements.SoundAsync(Context(), "service", "explicit-1", default);
        Assert.Equal(new SongVersionSound("flac", 24, 48_000, null, null, 1_234), offered);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _replacements.SoundAsync(Context(admin: false), "service", "explicit-1", default));
        // Asking plays nothing and keeps nothing.
        _providers.Verify(item => item.OpenStreamAsync(It.Is<ProtocolExecutionContext>(context => context.IsReadOnly && context.IsOriginalDownload),
            "service", "explicit-1", ProviderAudioQuality.HighResolution, null, false), Times.Once);

        // Another copy that would play instead says nothing about this version, and neither does a service that fails.
        Serve("service", "clean-1");
        Assert.Null(await _replacements.SoundAsync(Context(), "service", "explicit-1", default));
        Serve("other", "explicit-1");
        Assert.Null(await _replacements.SoundAsync(Context(), "service", "explicit-1", default));
        _providers.Setup(item => item.OpenStreamAsync(It.IsAny<ProtocolExecutionContext>(), "service", "explicit-1",
            It.IsAny<ProviderAudioQuality>(), null, false)).ThrowsAsync(new HttpRequestException("away"));
        Assert.Null(await _replacements.SoundAsync(Context(), "service", "explicit-1", default));

        void Serve(string provider, string song) => _providers.Setup(item => item.OpenStreamAsync(It.IsAny<ProtocolExecutionContext>(), "service", "explicit-1",
            It.IsAny<ProviderAudioQuality>(), null, false)).ReturnsAsync(() => new ProtocolProviderStream(
                new HttpResponseMessage { Content = new ByteArrayContent(new byte[1_234]) },
                new("lease", new("https://media.example.test/audio"), DateTimeOffset.UtcNow.AddMinutes(5), true, true,
                    new("audio/flac", "flac", "flac", sampleRate: 48_000, bitDepth: 24), ProviderStreamRetryBehavior.DoNotRetry), provider, song));
    }

    private async Task<(string Path, Guid Id, byte[] Before)> ReadyAsync(string type, bool withLyricsFile = false)
    {
        var path = await SongAsync(type);
        if (withLyricsFile) await File.WriteAllTextAsync(Path.ChangeExtension(path, ".lrc"), "[00:01.00]Old words");
        var before = await File.ReadAllBytesAsync(path);
        var id = (await _replacements.StartAsync(Context(), Request(SongReplacements.Version), default)).Id;
        await SucceedAsync();
        return (path, id, before);
    }

    private async Task AssertRecordsAsync(Guid recording, int scans)
    {
        await using var db = _factory.CreateDbContext();
        Assert.Equal(recording, (await db.LibraryTracks.SingleAsync()).CanonicalRecordingId);
        Assert.Equal(recording, (await db.ListeningEvents.SingleAsync()).CanonicalRecordingId);
        Assert.Equal(scans, await db.Jobs.CountAsync(item => item.Type == "library.refresh"));
    }

    private async Task<DurableJobClaim> ClaimAsync()
    {
        var claim = await _jobs.ClaimNextAsync("test", [SongReplacements.JobType]);
        Assert.NotNull(claim);
        return claim!;
    }

    private async Task<DurableJobCompletion> RunAsync() =>
        await _replacements.ExecuteAsync(new(await ClaimAsync(), Mock.Of<IServiceProvider>()), default);

    private async Task SucceedAsync()
    {
        var result = await RunAsync();
        if (result.Kind == DurableJobCompletionKind.Succeeded) return;
        await using var db = _factory.CreateDbContext();
        Assert.Fail($"{result.Kind} {result.ErrorCode}: {(await db.SongReplacements.SingleAsync()).Message} {string.Join(" / ", _log.Lines)}");
    }

    private sealed class Log : ILogger<SongReplacements>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) => Lines.Add(format(state, error));
    }

    private StartSongReplacement Request(string reason) => new(_track, "service", "explicit-1", reason);

    private ProtocolExecutionContext Context(bool admin = true, ProtocolKind protocol = ProtocolKind.Jellyfin)
    {
        var user = admin ? _admin : _listener;
        return new(protocol, "backend", user.ToString("N"),
            new AllstarrPrincipal(user, protocol.ToString().ToLowerInvariant(), "backend", user.ToString("N"), "User", admin), "replacement", DateTimeOffset.UtcNow.AddMinutes(5), default);
    }

    private async Task<string> SongAsync(string type)
    {
        const string relative = "Mara Quill/Harbour Lights/03 Paper Lanterns";
        var path = Path.Combine(_music, relative + "." + type);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, Audio(type));
        using (var file = TagLib.File.Create(path))
        {
            foreach (var tag in TagLibManagedTagFileMutator.Components(file.Tag)) tag.Clear();
            (file.Tag.Title, file.Tag.Album, file.Tag.Track, file.Tag.ISRC) = ("Paper Lanterns", "Harbour Lights", 3, OldIsrc);
            file.Tag.Performers = ["Mara Quill"];
            file.Save();
        }
        await using var db = _factory.CreateDbContext();
        db.LibraryTracks.Add(new LibraryTrackRecord
        {
            Id = _track,
            OwnerUserId = _admin,
            CanonicalRecordingId = _oldRecording,
            BackendLibraryId = "music",
            Protocol = "jellyfin",
            BackendInstanceId = "backend",
            BackendItemId = "item-1",
            FilePath = $"/media/music/{relative}.{type}",
            Title = "Paper Lanterns",
            Artist = "Mara Quill",
            Album = "Harbour Lights",
            Isrc = OldIsrc,
            FileIsrc = OldIsrc,
            MusicBrainzRecordingId = "6f9619ff-8b86-4d01-b42d-00cf4fc964ff",
            DurationMilliseconds = 200_000,
            IndexedAt = _now,
            SourceModifiedAt = _now,
            UpdatedAt = _now
        });
        await db.SaveChangesAsync();
        db.ListeningEvents.Add(new ListeningEventRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _listener,
            Protocol = "jellyfin",
            BackendInstanceId = "backend",
            OccurrenceKey = "play-1",
            CanonicalRecordingId = _oldRecording,
            LibraryTrackId = _track,
            TrackReference = "item-1",
            UpdatedAt = _now
        });
        await db.SaveChangesAsync();
        return path;
    }

    private static byte[] Audio(string type) => type == "mp3" ? ManagedTrackCacheServiceTests.ConstantBitrateMp3()
        : File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AppleProgressive", "alac-16-44100.flac"));

    private CanonicalRecordingRecord Recording(Guid id) => new()
    {
        Id = id,
        CreatedByUserId = _admin,
        Title = "Paper Lanterns",
        PublicId = CanonicalRecordingRecord.DefaultPublicId(id),
        DurationMilliseconds = 200_000,
        CreatedAt = _now,
        UpdatedAt = _now
    };

    private UserRecord User(Guid id, bool admin) => new()
    {
        Id = id,
        DisplayName = admin ? "Admin" : "Listener",
        Enabled = true,
        IsAdmin = admin,
        BackendType = "jellyfin",
        BackendInstanceId = "backend",
        BackendPrincipalId = id.ToString("N"),
        CreatedAt = _now,
        UpdatedAt = _now
    };

    private sealed class FakeAudio : ILibraryBetterCopyAudio
    {
        public Task<LibraryBetterCopyFacts?> ReadAsync(string path, CancellationToken token) =>
            Task.FromResult<LibraryBetterCopyFacts?>(Facts(Path.GetExtension(path).TrimStart('.')));

        public Task<LibraryBetterCopyCheck> VerifyAsync(string path, CancellationToken token) =>
            Task.FromResult(new LibraryBetterCopyCheck(Facts("flac"), "standard"));

        public Task CopyTagsAsync(string from, string to, CancellationToken token) => throw new NotSupportedException();

        private static LibraryBetterCopyFacts Facts(string type) => new(type, type, type == "flac" ? 16 : null, 44_100, null, 200);
    }

    private sealed class FakeDownloads : ILibraryBetterCopyDownloads
    {
        public string Folder { get; set; } = "";
        public bool Fail { get; set; }
        public string? Wait { get; set; }
        public Func<Task>? Asked { get; set; }

        public async Task<LibraryBetterCopyDownload> DownloadAsync(LibraryBetterCopyDownloadRequest request, CancellationToken token)
        {
            if (Asked != null) await Asked();
            if (Wait != null) return new(null, DurableJobCompletion.WaitUntil("waiting", Wait, DateTimeOffset.UtcNow), Error: Wait);
            if (Fail) return new(null, Error: "The service did not supply the song.");
            Assert.True(request.AnyQuality);
            var path = Path.Combine(Folder, request.ExternalId + ".flac");
            await File.WriteAllBytesAsync(path, Audio("flac"), token);
            return new(path);
        }
    }

    // The real file operations, stopping at the copy (1) or one of the moves after it.
    private sealed class CutFiles : IManagedFileOperations
    {
        private readonly PhysicalManagedFileOperations _real = new();
        private int _step, _failAt;
        private Func<Exception>? _error;

        public void FailAt(int step, Func<Exception>? error) => (_step, _failAt, _error) = (0, step, error);

        public bool TryCreateHardLink(string linkPath, string existingPath) => _real.TryCreateHardLink(linkPath, existingPath);
        public bool TryCreateReflink(string destinationPath, string sourcePath) => _real.TryCreateReflink(destinationPath, sourcePath);
        public bool TryGetFileIdentity(string path, out ManagedFileSystemIdentity identity) => _real.TryGetFileIdentity(path, out identity);

        public Task CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
        {
            Step();
            return _real.CopyAsync(sourcePath, destinationPath, cancellationToken);
        }

        public void MoveNoReplace(string sourcePath, string destinationPath)
        {
            Step();
            _real.MoveNoReplace(sourcePath, destinationPath);
        }

        private void Step()
        {
            if (++_step == _failAt && _error != null) throw _error();
        }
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
