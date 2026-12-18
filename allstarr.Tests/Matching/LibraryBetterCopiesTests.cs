using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed class LibraryBetterCopiesTests : IAsyncLifetime
{
    private const string Isrc = "USX9P2600001";
    private const string AdditionReference = "promotion:fixture";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "allstarr-better-copies", Guid.NewGuid().ToString("N"));
    private readonly Guid _listener = Guid.CreateVersion7();
    private readonly Guid _admin = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();
    private readonly Guid _rootId = Guid.CreateVersion7();
    private readonly Guid _recording = Guid.CreateVersion7();
    private readonly DateTimeOffset _now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private readonly Dictionary<Guid, List<Song>> _offers = [];
    private readonly FakeAudio _audio = new();
    private readonly FakeDownloads _downloads = new();
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private DurableJobQueue _jobs = null!;
    private LibraryBetterCopies _copies = null!;
    private ServiceProvider _services = null!;
    private string _music = null!;

    public async Task InitializeAsync()
    {
        _music = Path.Combine(_directory, "library", "music");
        Directory.CreateDirectory(_music);
        _downloads.Folder = Path.Combine(_directory, "downloads");
        Directory.CreateDirectory(_downloads.Folder);
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = _factory.CreateDbContext())
        {
            db.Users.Add(User(_listener, "Listener A", false, "principal-a"));
            db.Users.Add(User(_admin, "Admin B", true, "principal-b"));
            db.Users.Add(User(_other, "Listener C", false, "principal-c"));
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
        var duplicates = new LibraryDuplicates(_factory, roots, index, clock);
        var options = new DurableJobOptions();
        _jobs = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), clock);
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderActorContext _, string id, CancellationToken _) =>
                _offers.TryGetValue(Guid.Parse(id), out var songs) ? songs.Select(song => song.Copy()).ToArray() : []);
        var services = new ServiceCollection();
        services.AddScoped(_ => new AllstarrDbContext(_database.Options));
        services.AddManagedFilePlacement();
        _services = services.BuildServiceProvider();
        _copies = new LibraryBetterCopies(_factory, _jobs, duplicates, roots, identities.Object, _audio, _downloads,
            new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_directory, "workspaces") },
            _services.GetRequiredService<IServiceScopeFactory>(), clock);
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public void WhileFrozenEveryBetterCopiesRouteAnswersNotFound()
    {
        Assert.False(LibraryBetterCopies.Offered);
        var controller = new allstarr.Controllers.LibraryBetterCopiesController(null!, null!, null!);
        var context = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            new Microsoft.AspNetCore.Mvc.ActionContext(new Microsoft.AspNetCore.Http.DefaultHttpContext(),
                new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()),
            [], new Dictionary<string, object?>(), controller);

        ((Microsoft.AspNetCore.Mvc.Filters.IActionFilter)controller).OnActionExecuting(context);

        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(context.Result);
    }

    [Fact]
    public async Task AScanOnlyProposesAndChangesNothing()
    {
        var track = await TrackAsync("item-1", "Artist/Album/01 Song.mp3", 200_000);
        var file = await PlacedFileAsync("Artist/Album/01 Song.mp3", _listener);
        Offer(Flac("1", 16, 44_100), Flac("2", 24, 96_000, title: "Song (Live)"), Flac("3", 24, 192_000, seconds: 212),
            new Song { Title = "Song", Artist = "Artist", Album = "Album", Duration = 200, ExternalProvider = "lossy", ExternalId = "4", Codec = "mp3", Bitrate = 320_000 });
        var before = await File.ReadAllBytesAsync(file);

        var result = await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);

        Assert.Equal(1, result.Proposed);
        var mine = Assert.Single(await _copies.ListAsync(Viewer(_listener), false, default));
        Assert.Equal(track, mine.LibraryTrackId);
        Assert.Equal("proposed", mine.State);
        Assert.Equal("lossless", mine.Reason);
        Assert.Equal("1", (await ReadRowAsync()).ProposedExternalId);
        Assert.Equal(["identity", "isrc", "duration"], mine.Evidence);
        Assert.True(mine.Replaceable);
        Assert.True(mine.CanApprove);
        Assert.Equal("you", mine.ApprovalFrom);
        Assert.Equal("MP3 320 kbps", mine.Current.Label);
        Assert.Equal("FLAC 16-bit/44.1 kHz", mine.Proposed.Label);
        // An administrator sees the household's proposals but cannot approve a listener's song for them.
        var seen = Assert.Single(await _copies.ListAsync(Viewer(_admin, admin: true), false, default));
        Assert.False(seen.CanApprove);
        Assert.Equal("listener", seen.ApprovalFrom);
        Assert.Equal("not_yours", Assert.Single(await _copies.ApproveAsync(Viewer(_admin, admin: true), [mine.Id], default)).Code);
        Assert.Empty(await _copies.ListAsync(Viewer(_other), false, default));
        Assert.Equal("not_found", Assert.Single(await _copies.ApproveAsync(Viewer(_other), [mine.Id], default)).Code);

        Assert.Equal(before, await File.ReadAllBytesAsync(file));
        await using var db = _factory.CreateDbContext();
        Assert.Null((await db.ManagedFiles.SingleAsync()).RemovedAt);
        Assert.Empty(await db.LibraryQuarantine.ToArrayAsync());
        Assert.False(await db.Jobs.AnyAsync(item => item.Type == LibraryBetterCopies.ReplaceJobType));
        Assert.False(Directory.Exists(Path.Combine(_music, LibraryDuplicates.HoldingFolder)));
    }

    [Fact]
    public async Task TheMediaServersOwnFilesAreProposedButNeverReplaceable()
    {
        await TrackAsync("item-1", "Artist/Album/01 Song.flac", 200_000);
        _audio.Files[Path.Combine(_music, "Artist", "Album", "01 Song.flac")] = new("flac", "flac", 16, 44_100, null, 200);
        Offer(Flac("1", 24, 96_000));

        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);

        var copy = Assert.Single(await _copies.ListAsync(Viewer(_admin, admin: true), false, default));
        Assert.Equal("bit-depth", copy.Reason);
        Assert.Null(copy.OwnerUserId);
        Assert.False(copy.Replaceable);
        Assert.Equal("media-server-file", copy.NotReplaceableReason);
        Assert.Contains("/media/music/Artist/Album/01 Song.flac", copy.NotReplaceableText);
        Assert.Empty(await _copies.ListAsync(Viewer(_listener), false, default));
        var refused = Assert.Single(await _copies.ApproveAsync(Viewer(_admin, admin: true), [copy.Id], default));
        Assert.Equal("not_replaceable", refused.Code);
        await using var db = _factory.CreateDbContext();
        Assert.False(await db.Jobs.AnyAsync(item => item.Type == LibraryBetterCopies.ReplaceJobType));
    }

    [Fact]
    public async Task ADismissedProposalComesBackOnlyForABetterQuality()
    {
        await TrackAsync("item-1", "Artist/Album/01 Song.mp3", 200_000);
        await PlacedFileAsync("Artist/Album/01 Song.mp3", _listener);
        Offer(Flac("1", 16, 44_100));
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);
        var id = Assert.Single(await _copies.ListAsync(Viewer(_listener), false, default)).Id;

        Assert.True(Assert.Single(await _copies.DismissAsync(Viewer(_listener), [id], default)).Done);
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);
        Assert.Empty(await _copies.ListAsync(Viewer(_listener), false, default));
        Assert.Equal("dismissed", Assert.Single(await _copies.ListAsync(Viewer(_listener), true, default)).State);

        Offer(Flac("1", 16, 44_100), Flac("5", 24, 96_000));
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);

        var back = Assert.Single(await _copies.ListAsync(Viewer(_listener), false, default));
        Assert.Equal(id, back.Id);
        Assert.Equal("proposed", back.State);
        Assert.Equal(24, back.Proposed.BitDepth);
    }

    [Fact]
    public async Task ApprovalSwapsTheBetterCopyInAndTheOriginalCanBePutBack()
    {
        await TrackAsync("item-1", "Artist/Album/01 Song.mp3", 200_000);
        var original = await PlacedFileAsync("Artist/Album/01 Song.mp3", _listener);
        await File.WriteAllTextAsync(Path.ChangeExtension(original, ".lrc"), "[00:01.00] words");
        var before = await File.ReadAllBytesAsync(original);
        Offer(Flac("1", 16, 44_100));
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);
        var id = Assert.Single(await _copies.ListAsync(Viewer(_listener), false, default)).Id;
        _audio.Check = new(new("flac", "flac", 16, 44_100, null, 200.4), "standard");

        var approved = Assert.Single(await _copies.ApproveAsync(Viewer(_listener), [id], default));
        Assert.True(approved.Done);
        Assert.Equal("approved", approved.Copy!.State);
        Assert.True(File.Exists(original));

        var completion = await RunReplaceAsync();

        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        var placed = Path.Combine(_music, "Artist", "Album", "01 Song.flac");
        Assert.True(File.Exists(placed));
        Assert.Equal("better flac 1", await File.ReadAllTextAsync(placed));
        Assert.True(File.Exists(Path.ChangeExtension(placed, ".lrc")));
        Assert.False(File.Exists(original));
        Assert.Equal(original, _audio.TagsFrom);
        await using (var db = _factory.CreateDbContext())
        {
            var row = await db.LibraryBetterCopies.SingleAsync();
            Assert.Equal("replaced", row.State);
            var held = await db.LibraryQuarantine.SingleAsync(item => item.Id == row.QuarantineId);
            Assert.Equal(before, await File.ReadAllBytesAsync(held.QuarantinePath));
            Assert.NotNull((await db.ManagedFiles.SingleAsync(item => item.CanonicalPath == original)).RemovedAt);
            var copy = await db.ManagedFiles.SingleAsync(item => item.Id == row.NewManagedFileId);
            Assert.Equal(placed, copy.CanonicalPath);
            Assert.Equal(_listener, copy.OwnerUserId);
            var refresh = await db.Jobs.SingleAsync(item => item.Type == "library.refresh");
            Assert.Contains("01 Song.flac", refresh.PayloadJson);
            // What kept the original (its addition) keeps the better copy now.
            Assert.Equal(["better-copy:" + id.ToString("N"), AdditionReference], (await ActiveReferencesAsync(db, copy.Id)).Order());
            Assert.Empty(await ActiveReferencesAsync(db, row.ManagedFileId!.Value));
        }

        Assert.Equal("not_found", (await _copies.RestoreAsync(Viewer(_other), id, default)).Code);
        Assert.Equal("not_yours", (await _copies.RestoreAsync(Viewer(_admin, admin: true), id, default)).Code);
        var restored = await _copies.RestoreAsync(Viewer(_listener), id, default);

        Assert.True(restored.Done, restored.Code + ": " + restored.Error);
        Assert.Equal("restored", restored.Copy!.State);
        Assert.Equal(before, await File.ReadAllBytesAsync(original));
        Assert.True(File.Exists(Path.ChangeExtension(original, ".lrc")));
        Assert.False(File.Exists(placed));
        await using var verify = _factory.CreateDbContext();
        var originalFile = await verify.ManagedFiles.SingleAsync(item => item.CanonicalPath == original);
        var heldCopy = await verify.ManagedFiles.SingleAsync(item => item.CanonicalPath == placed);
        Assert.Null(originalFile.RemovedAt);
        Assert.NotNull(heldCopy.RemovedAt);
        Assert.Equal([AdditionReference], await ActiveReferencesAsync(verify, originalFile.Id));
        Assert.Empty(await ActiveReferencesAsync(verify, heldCopy.Id));
        Assert.Equal(2, await verify.LibraryQuarantine.CountAsync());
    }

    [Theory]
    [InlineData("transcode")]
    [InlineData("short")]
    [InlineData("not-better")]
    [InlineData("download")]
    public async Task AFailedCheckLeavesTheLibraryUntouched(string failure)
    {
        await TrackAsync("item-1", "Artist/Album/01 Song.mp3", 200_000);
        var original = await PlacedFileAsync("Artist/Album/01 Song.mp3", _listener);
        var before = await File.ReadAllBytesAsync(original);
        Offer(Flac("1", 16, 44_100));
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);
        var id = Assert.Single(await _copies.ListAsync(Viewer(_listener), false, default)).Id;
        _audio.Check = failure switch
        {
            "transcode" => new(new("flac", "flac", 16, 44_100, null, 200), "lossy-transcode-suspected"),
            "short" => new(new("flac", "flac", 16, 44_100, null, 30), "standard"),
            "not-better" => new(new("mp3", "mp3", null, 44_100, 128_000, 200), "unknown"),
            _ => new(new("flac", "flac", 16, 44_100, null, 200), "standard")
        };
        _downloads.Fail = failure == "download";
        Assert.True(Assert.Single(await _copies.ApproveAsync(Viewer(_listener), [id], default)).Done);

        var completion = await RunReplaceAsync();

        Assert.Equal(DurableJobCompletionKind.Failed, completion.Kind);
        Assert.Equal(before, await File.ReadAllBytesAsync(original));
        Assert.Single(Directory.GetFiles(Path.Combine(_music, "Artist", "Album")));
        Assert.False(Directory.Exists(Path.Combine(_music, LibraryDuplicates.HoldingFolder)));
        Assert.Null(_audio.TagsFrom);
        await using var db = _factory.CreateDbContext();
        var row = await db.LibraryBetterCopies.SingleAsync();
        Assert.Equal("failed", row.State);
        Assert.EndsWith("Nothing was changed.", row.Outcome);
        Assert.Null((await db.ManagedFiles.SingleAsync()).RemovedAt);
        Assert.Empty(await db.LibraryQuarantine.ToArrayAsync());
        Assert.False(await db.Jobs.AnyAsync(item => item.Type == "library.refresh"));
        // A failed proposal stays the listener's to approve again or dismiss.
        Assert.True((await _copies.GetAsync(Viewer(_listener), id, default))!.CanApprove);
    }

    [Fact]
    public async Task AReplaceJobWithoutApprovalDoesNothing()
    {
        await TrackAsync("item-1", "Artist/Album/01 Song.mp3", 200_000);
        var original = await PlacedFileAsync("Artist/Album/01 Song.mp3", _listener);
        Offer(Flac("1", 16, 44_100));
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);
        var id = Assert.Single(await _copies.ListAsync(Viewer(_listener), false, default)).Id;
        await _jobs.EnqueueAsync(new DurableJobEnqueueRequest<LibraryBetterCopyReplacePayload>(LibraryBetterCopies.ReplaceJobType,
            "unapproved", new(id), _listener));

        var completion = await RunReplaceAsync();

        Assert.Equal(DurableJobCompletionKind.Cancelled, completion.Kind);
        Assert.Equal(0, _downloads.Calls);
        Assert.True(File.Exists(original));
        await using var db = _factory.CreateDbContext();
        Assert.Equal("proposed", (await db.LibraryBetterCopies.SingleAsync()).State);
        Assert.Empty(await db.LibraryQuarantine.ToArrayAsync());
    }

    [Fact]
    public async Task ThereIsNoAutomaticApproval()
    {
        await TrackAsync("item-1", "Artist/Album/01 Song.mp3", 200_000);
        await PlacedFileAsync("Artist/Album/01 Song.mp3", _listener);
        Offer(Flac("1", 16, 44_100));

        // The weekly scan is queued for an administrator and only looks; scans in a row leave the proposal waiting.
        Assert.NotNull(await _copies.QueueWeeklyScanAsync(default));
        Assert.Null(await _copies.QueueWeeklyScanAsync(default));
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);
        await _copies.ScanAsync(_admin, Guid.CreateVersion7(), default);

        await using var db = _factory.CreateDbContext();
        Assert.Equal("proposed", (await db.LibraryBetterCopies.SingleAsync()).State);
        Assert.Equal(_admin, (await db.Jobs.SingleAsync(item => item.Type == LibraryBetterCopies.ScanJobType)).OwnerUserId);
        Assert.False(await db.Jobs.AnyAsync(item => item.Type == LibraryBetterCopies.ReplaceJobType));
    }

    [Theory]
    [InlineData("mp3", null, null, "flac", 16, 44_100, "lossless")]
    [InlineData("flac", 16, 44_100, "flac", 24, 44_100, "bit-depth")]
    [InlineData("flac", 16, 44_100, "flac", 16, 96_000, "sample-rate")]
    [InlineData("flac", 24, 44_100, "flac", 16, 96_000, null)]
    [InlineData("flac", 16, 44_100, "flac", 16, 44_100, null)]
    [InlineData("flac", null, null, "flac", 24, 96_000, null)]
    [InlineData("mp3", null, null, "aac", null, 44_100, null)]
    [InlineData("flac", 16, 44_100, "flac", null, null, null)]
    public void OnlyAStrictlyBetterCopyCounts(string format, int? bits, int? rate, string codec, int? offeredBits, int? offeredRate, string? reason) =>
        Assert.Equal(reason, LibraryBetterCopies.Better(new(format, null, bits, rate, null, 200), codec, offeredBits, offeredRate));

    private async Task<DurableJobCompletion> RunReplaceAsync()
    {
        var claim = await _jobs.ClaimNextAsync("test", [LibraryBetterCopies.ReplaceJobType]);
        Assert.NotNull(claim);
        return await _copies.ReplaceAsync(new DurableJobExecutionContext(claim!, _services), default);
    }

    private void Offer(params Song[] songs) => _offers[_recording] = songs.ToList();

    private static Song Flac(string id, int bits, int rate, string title = "Song", int seconds = 200) => new()
    {
        Title = title,
        Artist = "Artist",
        Album = "Album",
        Duration = seconds,
        ExternalProvider = "service",
        ExternalId = id,
        Codec = "flac",
        BitDepth = bits,
        SampleRate = rate,
        Isrc = Isrc
    };

    private LibraryBetterCopyViewer Viewer(Guid user, bool admin = false) => new(user, admin, "jellyfin", "backend");

    private async Task<LibraryBetterCopyRecord> ReadRowAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.LibraryBetterCopies.SingleAsync();
    }

    private async Task<Guid> TrackAsync(string item, string relative, long duration)
    {
        var id = Guid.CreateVersion7();
        await using var db = _factory.CreateDbContext();
        if (!await db.CanonicalRecordings.AnyAsync(value => value.Id == _recording))
            db.CanonicalRecordings.Add(new CanonicalRecordingRecord
            {
                Id = _recording,
                CreatedByUserId = _admin,
                Title = "Song",
                PublicId = CanonicalRecordingRecord.DefaultPublicId(_recording),
                DurationMilliseconds = duration,
                CreatedAt = _now,
                UpdatedAt = _now
            });
        db.LibraryTracks.Add(new LibraryTrackRecord
        {
            Id = id,
            OwnerUserId = _admin,
            CanonicalRecordingId = _recording,
            BackendLibraryId = "music",
            Protocol = "jellyfin",
            BackendInstanceId = "backend",
            BackendItemId = item,
            FilePath = "/media/music/" + relative,
            Title = "Song",
            Artist = "Artist",
            Album = "Album",
            Isrc = Isrc,
            DurationMilliseconds = duration,
            IndexedAt = _now,
            SourceModifiedAt = _now,
            UpdatedAt = _now
        });
        await db.SaveChangesAsync();
        var local = Path.Combine(_music, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, "original audio " + item);
        return id;
    }

    private async Task<string> PlacedFileAsync(string relative, Guid owner)
    {
        var path = Path.Combine(_music, relative);
        var length = new FileInfo(path).Length;
        var id = Guid.CreateVersion7();
        var scope = ManagedFileScopeKey.Create(owner, _rootId);
        await using var db = _factory.CreateDbContext();
        db.ManagedFiles.Add(new ManagedFileOwnershipEntity
        {
            Id = id,
            RootId = _rootId,
            TargetRootPath = _music,
            CanonicalPath = path,
            ContentSha256 = new string('a', 64),
            Length = length,
            PlacementMethod = ManagedFilePlacementMethod.Copy,
            OwnerUserId = owner,
            ScopeKey = scope,
            ReferenceCount = 1,
            IsManaged = true,
            CreatedAt = _now,
            Revision = 1
        });
        await db.SaveChangesAsync();
        // As an addition leaves it: kept by the addition's own reference.
        db.ManagedFileReferences.Add(new ManagedFileReferenceEntity
        {
            Id = Guid.CreateVersion7(),
            ManagedFileId = id,
            OwnerUserId = owner,
            ScopeKey = scope,
            ReferenceKey = AdditionReference,
            CreatedAt = _now
        });
        await db.SaveChangesAsync();
        return path;
    }

    private static async Task<string[]> ActiveReferencesAsync(AllstarrDbContext db, Guid file) => await db.ManagedFileReferences.AsNoTracking()
        .Where(item => item.ManagedFileId == file && item.ReleasedAt == null).Select(item => item.ReferenceKey).ToArrayAsync();

    private UserRecord User(Guid id, string name, bool admin, string principal) => new()
    {
        Id = id,
        DisplayName = name,
        Enabled = true,
        IsAdmin = admin,
        BackendType = "jellyfin",
        BackendInstanceId = "backend",
        BackendPrincipalId = principal,
        CreatedAt = _now,
        UpdatedAt = _now
    };

    private sealed class FakeAudio : ILibraryBetterCopyAudio
    {
        public Dictionary<string, LibraryBetterCopyFacts> Files { get; } = [];
        public LibraryBetterCopyCheck Check { get; set; } = new(new("flac", "flac", 16, 44_100, null, 200), "standard");
        public string? TagsFrom { get; private set; }

        public Task<LibraryBetterCopyFacts?> ReadAsync(string path, CancellationToken token) => Task.FromResult(
            Files.TryGetValue(path, out var facts) ? facts :
            path.EndsWith(".mp3", StringComparison.Ordinal) ? new LibraryBetterCopyFacts("mp3", "mp3", null, 44_100, 320_000, 200) : null);

        public Task<LibraryBetterCopyCheck> VerifyAsync(string path, CancellationToken token) => Task.FromResult(Check);

        public Task CopyTagsAsync(string from, string to, CancellationToken token)
        {
            TagsFrom = from;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDownloads : ILibraryBetterCopyDownloads
    {
        public string Folder { get; set; } = "";
        public bool Fail { get; set; }
        public int Calls { get; private set; }

        public async Task<LibraryBetterCopyDownload> DownloadAsync(LibraryBetterCopyDownloadRequest request, CancellationToken token)
        {
            Calls++;
            if (Fail) return new(null, Error: "The service did not supply the better copy.");
            var path = Path.Combine(Folder, $"{request.ExternalId}.flac");
            await File.WriteAllTextAsync(path, "better flac " + request.ExternalId, token);
            return new(path);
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
