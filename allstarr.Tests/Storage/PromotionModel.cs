using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

// What a listener, a worker or the host can do to an album addition while it runs.
internal enum Op
{
    Start, StartAgain, StartNewKey, Pass, Download, Drain, Source, Advance, Cancel, Resume, Skip, TryNext, AddAnyway,
    ReplayGain, Restart, CrashPass, CrashDownload, CancelDuringPass, SkipDuringPass, ResumeDuringPass, Settle,
    // Only in fixed lists: a pass ends in an error, and a week goes by and the hourly cleanup of finished downloads runs.
    Fail, WeekPasses
}

// How a download service answers from now on.
internal enum SourceMode { Succeed, Fail, Timeout, RateLimited, Padded }

/// <summary>One action. A is a track, service or clock choice; B a source answer or the hook a crash stops at.</summary>
internal sealed record ModelStep(Op Op, int A = 0, int B = 0)
{
    public override string ToString() => A == 0 && B == 0 ? $"new(Op.{Op})" : B == 0 ? $"new(Op.{Op}, {A})" : $"new(Op.{Op}, {A}, {B})";
}

/// <param name="QualityCheck">The fake-lossless screen; it needs ffmpeg, as ReplayGain does.</param>
internal sealed record ModelConfig(int Songs, bool QualityCheck, bool ReplayGain, SourceMode Deezer, SourceMode Qobuz)
{
    public override string ToString() =>
        $"new({Songs}, {(QualityCheck ? "true" : "false")}, {(ReplayGain ? "true" : "false")}, SourceMode.{Deezer}, SourceMode.{Qobuz})";
}

internal sealed class ModelViolation(string message, Exception? inner = null) : Exception(message, inner);

internal static class PromotionModelGenerator
{
    internal static readonly int[] Advances = [5, 31, 120, 900, 3600, 6 * 3600];

    private static readonly (Op Op, int Weight)[] Weights =
    [
        (Op.Pass, 18), (Op.Download, 18), (Op.Drain, 6), (Op.Source, 12), (Op.Advance, 10), (Op.Cancel, 3), (Op.Resume, 5),
        (Op.Skip, 5), (Op.TryNext, 3), (Op.AddAnyway, 3), (Op.ReplayGain, 3), (Op.Restart, 4), (Op.CrashPass, 4),
        (Op.CrashDownload, 2), (Op.CancelDuringPass, 2), (Op.SkipDuringPass, 3), (Op.ResumeDuringPass, 2),
        (Op.StartAgain, 2), (Op.StartNewKey, 2)
    ];

    public static (ModelConfig Config, List<ModelStep> Steps) Generate(int seed, bool mediaTools)
    {
        var random = new Random(seed);
        var quality = mediaTools && random.Next(4) == 0;
        var config = new ModelConfig(random.Next(2, 6), quality, mediaTools && random.Next(3) == 0, Mode(random, quality), Mode(random, quality));
        var steps = new List<ModelStep> { new(Op.Start) };
        var total = Weights.Where(item => mediaTools || item.Op != Op.ReplayGain).Sum(item => item.Weight);
        var length = random.Next(6, 26);
        for (var index = 0; index < length; index++)
        {
            var pick = random.Next(total);
            var op = Weights.Where(item => mediaTools || item.Op != Op.ReplayGain).First(item => (pick -= item.Weight) < 0).Op;
            steps.Add(op switch
            {
                Op.Source => new(op, random.Next(2), (int)Mode(random, quality)),
                Op.Advance => new(op, random.Next(Advances.Length)),
                Op.Skip or Op.TryNext or Op.AddAnyway or Op.SkipDuringPass => new(op, random.Next(5)),
                Op.CrashPass => new(op, 0, random.Next(1, 7)),
                Op.CrashDownload => new(op, 0, random.Next(1, 3)),
                _ => new(op)
            });
        }
        // At the end the services settle on an answer and the addition is left to finish by itself.
        steps.Add(new(Op.Settle, random.Next(2), random.Next(2)));
        return (config, steps);
    }

    private static SourceMode Mode(Random random, bool quality) => random.Next(10) switch
    {
        < 5 => SourceMode.Succeed,
        5 or 6 => SourceMode.Fail,
        7 => SourceMode.Timeout,
        8 => SourceMode.RateLimited,
        _ => quality ? SourceMode.Padded : SourceMode.Succeed
    };

    public static bool MediaToolsAvailable { get; } = (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(folder => File.Exists(Path.Combine(folder, "ffmpeg")) && File.Exists(Path.Combine(folder, "ffprobe")));
}

/// <summary>
/// One album addition on a real database, with the real addition, download, pacing and job code; only the catalog, the
/// download services and the clock are made up. Actions run one at a time, as one worker would run them, except the
/// *DuringPass actions, which act while a pass of the addition is held at a tag write.
/// </summary>
internal sealed class PromotionModelWorld : IAsyncDisposable
{
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);
    private static readonly string[] Providers = ["deezer", "qobuz"];
    private static readonly string[] Live = [nameof(DurableJobState.Pending), nameof(DurableJobState.RetryScheduled), nameof(DurableJobState.Running)];
    private static readonly string[] PromotionTypes = [LibraryPromotionService.JobType];
    private static readonly string[] DownloadTypes = [PromotionAcquisition.JobType];
    private static readonly string[] AllTypes = [LibraryPromotionService.JobType, PromotionAcquisition.JobType];

    private readonly ModelConfig config;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "allstarr-promotion-model", Guid.NewGuid().ToString("N"));
    private readonly Guid owner = Guid.CreateVersion7();
    private readonly Guid rootId = Guid.CreateVersion7();
    private readonly Guid[] recordings;
    private readonly Dictionary<string, SourceMode> modes;
    private readonly ModelClock clock = new(DateTimeOffset.UtcNow);
    private readonly Faults faults = new();
    private readonly DurableJobOptions options = new();
    private SqliteTestDatabase database = null!;
    private string connection = "";
    private ModelDbFactory factory = null!;
    private ServiceProvider services = null!;
    private HookedFiles files = null!;
    private HookedWriter writer = null!;
    private PromotionRoots roots = null!;
    private ProviderDownloadArtifactResolver artifacts = null!;
    private DurableJobQueue queue = null!;
    private DownloadPacing pacing = null!;
    private LibraryPromotionService promotions = null!;
    private PromotionDownloadJobHandler downloads = null!;
    private Guid? runId;
    private bool replayGain;
    private int keys;
    private int served;

    public List<string> Log { get; } = [];

    private PromotionModelWorld(ModelConfig config)
    {
        this.config = config;
        recordings = Enumerable.Range(0, config.Songs).Select(_ => Guid.CreateVersion7()).ToArray();
        modes = new() { ["deezer"] = config.Deezer, ["qobuz"] = config.Qobuz };
        replayGain = config.ReplayGain;
    }

    private string Library => Path.Combine(directory, "library", "music");
    private ProtocolExecutionContext Context => new(ProtocolKind.Jellyfin, "backend", "principal",
        new AllstarrPrincipal(owner, "jellyfin", "backend", "principal", "Owner", true), "promotion-model",
        DateTimeOffset.UtcNow.AddMinutes(10), default);
    private PromoteSongRequest Request(string key) => new(recordings[0], Guid.Empty, rootId, "music", key) { Unit = "album" };
    private PromotionProfile Profile => new()
    {
        NamingConfirmed = true,
        NamingScript = "%album%/%title%.%_extension%",
        DefaultUnit = "album",
        FakeLosslessCheck = config.QualityCheck,
        ReplayGain = replayGain,
        MusicBrainzTags = false,
        CoverMode = "none",
        LyricsMode = "off",
        RemoveKeptCopy = false
    };

    public static async Task<PromotionModelWorld> CreateAsync(ModelConfig config)
    {
        var world = new PromotionModelWorld(config);
        var watch = Stopwatch.StartNew();
        await world.InitializeAsync();
        Time("setup", watch);
        return world;
    }

    private async Task InitializeAsync()
    {
        var watch = Stopwatch.StartNew();
        Directory.CreateDirectory(Library);
        database = await SqliteTestDatabase.CreateAsync();
        Time("setup.database", watch);
        watch.Restart();
        // The code opens a context for nearly every read; reusing connections keeps hundreds of lists affordable.
        connection = new SqliteConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ToString();
        factory = new(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite(connection).AddInterceptors(new SqlitePragmaInterceptor()).Options);
        var settings = new Mock<IDurableRuntimeSettings>();
        var value = JsonSerializer.Serialize(new[] { new PromotionRoot(rootId, "Music", Library, BackendLibraryId: "music") });
        settings.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        roots = new(settings.Object, factory, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Promotion:AllowedBase"] = Path.Combine(directory, "library"),
            ["Promotion:MinimumFreeBytes"] = "0"
        }).Build());
        files = new(faults);
        writer = new(new TagLibManagedMetadataWriter(new TagLibManagedTagFileMutator(), files), faults);
        var collection = new ServiceCollection();
        collection.AddDbContext<AllstarrDbContext>(builder => builder.UseSqlite(connection).AddInterceptors(new SqlitePragmaInterceptor()));
        collection.AddManagedFilePlacement();
        collection.AddSingleton<IManagedFileOperations>(files);
        services = collection.BuildServiceProvider();
        var workspaces = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(directory, "workspaces") };
        artifacts = new(new EfProviderDownloadArtifactStore(factory), workspaces, FixtureAudioVerifier.Instance);
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new UserRecord
            {
                Id = owner,
                Enabled = true,
                IsAdmin = true,
                IsTrustedListener = true,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal",
                DisplayName = "Owner",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.PromotionProfiles.Add(new() { Key = "household", PayloadJson = JsonSerializer.Serialize(new HouseholdPromotionProfile(Profile)) });
            await db.SaveChangesAsync();
        }
        Time("setup.seed", watch);
        watch.Restart();
        Boot();
        Time("setup.boot", watch);
    }

    // Everything a process holds in memory is made anew; only the database and the folders carry over.
    private void Boot()
    {
        queue = new(factory, options, new JobPayloadPolicy(options), clock);
        pacing = new(factory, clock);
        Song[] Songs() => recordings.Select((id, index) => new Song
        {
            CanonicalRecordingId = id,
            Title = $"Song {index + 1}",
            Artist = "Artist",
            AlbumArtist = "Artist",
            Album = "Album",
            Track = index + 1,
            TotalTracks = recordings.Length,
            ExternalProvider = "deezer",
            ExternalId = $"dz-{index + 1}",
            Codec = "flac",
            BitDepth = 16,
            SampleRate = 44100
        }).ToArray();
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordings[0], "album", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Songs());
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Song>());
        var registry = new Mock<IProviderRegistry>();
        registry.Setup(item => item.FindByCapability(ProviderCapabilityKind.Download, true)).Returns(Providers.Select(Descriptor).ToArray());
        registry.Setup(item => item.ResolveProviderId(It.IsAny<string>())).Returns<string>(id => id);
        var capabilities = Providers.ToDictionary(id => id, id => (IProviderDownloadCapability)new ModelDownloads(this, id));
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderDownloadCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, capabilities));
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderDownloadCapability>>(), It.IsAny<int>(), It.IsAny<ProviderError>()))
            .Returns(new ProviderFallbackDecision<IProviderDownloadCapability>(ProviderFallbackDisposition.Exhausted, "exhausted", null));
        var download = new ManagedTrackDownloadService(router.Object, registry.Object, artifacts, clock,
            NullLogger<ManagedTrackDownloadService>.Instance, pacing: pacing);
        downloads = new(factory, download);
        var acquisition = new PromotionAcquisition(factory, queue, identities.Object, artifacts, registry: registry.Object);
        var cache = new allstarr.Core.Caching.FileMediaApplicationCache(new allstarr.Core.Caching.FileMediaCacheOptions(Path.Combine(directory, "cache")),
            new SystemPlatformClock(), NullLogger<allstarr.Core.Caching.FileMediaApplicationCache>.Instance);
        promotions = new(factory, queue, roots, artifacts, new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(directory, "workspaces") },
            services.GetRequiredService<IServiceScopeFactory>(), writer, new allstarr.Core.Playback.AudioQualityAnalyzer(cache),
            new TestBackendLibraryAccess(factory, "music"), promotionCatalog: catalog.Object, promotionAcquisition: acquisition, time: clock)
        {
            // A cancel waits this long only for another addition's pass; this model has one addition, so a cancel that
            // waits it out did not stop its own pass.
            CancelWait = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>Time spent per action kind and on the checks, across all worlds, to keep the lists within budget.</summary>
    public static ConcurrentDictionary<string, (int Count, long Milliseconds)> Timings { get; } = new();

    private static void Time(string name, Stopwatch watch) =>
        Timings.AddOrUpdate(name, (1, watch.ElapsedMilliseconds), (_, value) => (value.Count + 1, value.Milliseconds + watch.ElapsedMilliseconds));

    public async Task StepAsync(ModelStep step)
    {
        var watch = Stopwatch.StartNew();
        var note = step.Op switch
        {
            Op.Start => await StartAsync(),
            Op.StartAgain => await StartAgainAsync(),
            Op.StartNewKey => await StartNewKeyAsync(),
            Op.Pass => await RunNextAsync(PromotionTypes),
            Op.Download => await RunNextAsync(DownloadTypes),
            Op.Drain => await DrainAsync(),
            Op.Source => SetSource(step),
            Op.Advance => Advance(PromotionModelGenerator.Advances[step.A % PromotionModelGenerator.Advances.Length]),
            Op.Cancel => await CancelAsync(),
            Op.Resume => await ResumeAsync(),
            Op.Skip => await ReviewAsync("skip", step.A),
            Op.TryNext => await ReviewAsync("try-next-source", step.A),
            Op.AddAnyway => await ReviewAsync("add-anyway", step.A),
            Op.ReplayGain => await ToggleReplayGainAsync(),
            Op.Restart => await RestartAsync(),
            Op.CrashPass => await RunNextAsync(PromotionTypes, step.B),
            Op.CrashDownload => await RunNextAsync(DownloadTypes, step.B),
            Op.CancelDuringPass => await DuringPassAsync("a cancel", CancelAsync),
            Op.SkipDuringPass => await DuringPassAsync("a skip", () => ReviewAsync("skip", step.A)),
            Op.ResumeDuringPass => await DuringPassAsync("a resume", ResumeAsync),
            Op.Settle => await SettleAsync(step),
            Op.Fail => await FailAsync(),
            Op.WeekPasses => await WeekPassesAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        Time(step.Op.ToString(), watch);
        Log.Add($"{step} -> {note}");
        watch.Restart();
        await CheckAsync();
        Log.Add("   " + await DescribeAsync());
        Time("checks", watch);
    }

    private async Task<string> StartAsync()
    {
        // A double click: both answers name one addition.
        var first = promotions.StartAsync(Context, Request("model"));
        var second = promotions.StartAsync(Context, Request("model"));
        var runs = await Task.WhenAll(first, second);
        Expect(runs[0].Id == runs[1].Id, "two starts of one request created two additions");
        runId = runs[0].Id;
        await ExpectSingleRunAsync("start");
        return $"run {runs[0].Outcome}";
    }

    private async Task<string> StartAgainAsync()
    {
        var run = await promotions.StartAsync(Context, Request("model"));
        Expect(run.Id == runId, "repeating the start request created a second addition");
        await ExpectSingleRunAsync("a repeated start");
        return "same run";
    }

    private async Task<string> StartNewKeyAsync()
    {
        var before = await GetAsync();
        if (before.Outcome is not ("Queued" or "Running" or "Needs review")) return "skipped: nothing active to cover";
        var run = await promotions.StartAsync(Context, Request($"model-{++keys}"));
        Expect(run.Id == runId, "adding the album again while its addition runs created a second addition");
        await ExpectSingleRunAsync("a second add of the album");
        return "covered by the running addition";
    }

    private async Task<string> CancelAsync()
    {
        var before = await GetAsync();
        var cancelled = await promotions.CancelAsync(Context, runId!.Value);
        var after = await GetAsync();
        var expected = before.Outcome == "Placed" ? "Placed" : "Cancelled";
        Expect(cancelled.Outcome == expected && after.Outcome == expected, $"a cancel of a {before.Outcome} addition left it {after.Outcome}");
        return after.Outcome;
    }

    private async Task<string> ResumeAsync()
    {
        var before = await GetAsync();
        try
        {
            var resumed = await promotions.ResumeAsync(Context, runId!.Value);
            Expect(before.Outcome != "Placed", "a placed addition with nothing to confirm was resumed");
            await using var db = factory.CreateDbContext();
            var run = await db.Set<PromotionRunRecord>().AsNoTracking().SingleAsync(item => item.Id == runId);
            var album = LibraryPromotionService.ReadAlbum(run)!;
            Expect(album.Profile.ReplayGain == replayGain, "a resume kept the ReplayGain setting from when the addition started");
            if (resumed.Outcome == "Queued")
                Expect(await db.Jobs.AnyAsync(item => item.Id == run.JobId && item.State == DurableJobState.Pending),
                    "a resumed addition has no queued pass");
            return $"resumed {resumed.Outcome}";
        }
        catch (PromotionException error) when (error.Failure == PromotionFailure.NotResumable)
        {
            Expect(before.Outcome is not ("Cancelled" or "Failed"), $"a {before.Outcome} addition could not be resumed");
            return "not resumable";
        }
    }

    private async Task<string> ReviewAsync(string action, int choice)
    {
        await using var db = factory.CreateDbContext();
        var raw = await db.Set<PromotionRunRecord>().AsNoTracking().SingleAsync(item => item.Id == runId);
        var tracks = LibraryPromotionService.ReadAlbum(raw)!.Tracks;
        var held = tracks.Where(item => item.Outcome == "Needs review").ToArray();
        var track = held.Length > 0 ? held[choice % held.Length] : tracks[choice % tracks.Count];
        var legal = raw.Outcome != "Cancelled" && track.Outcome == "Needs review" && (action != "add-anyway" ||
            track.ArtifactId != null && track.Step == "Quality" && track.QualityCheck != null && track.QualityCheck.Verdict is not ("standard" or "true-hi-res"));
        var name = $"{action} of {track.Song.Title} ({track.Outcome} at {track.Step})";
        try
        {
            var reviewed = await promotions.ReviewAsync(Context, runId!.Value, track.RecordingId, action, action == "add-anyway" ? "Checked by ear." : null);
            Expect(legal, $"{name} was accepted");
            var after = reviewed.Tracks.Single(item => item.RecordingId == track.RecordingId);
            Expect(action != "skip" || after.Outcome == "Skipped", $"{name} left the song {after.Outcome}");
            Expect(action == "skip" || after.Outcome == "Queued", $"{name} left the song {after.Outcome}");
            Expect(reviewed.Outcome == "Queued", $"{name} left the addition {reviewed.Outcome}");
            return $"{name}: accepted";
        }
        catch (PromotionException error) when (error.Failure is PromotionFailure.PromotionChanged or PromotionFailure.InvalidRequest)
        {
            Expect(!legal, $"{name} was refused ({error.Failure})");
            return $"{name}: refused";
        }
    }

    private async Task<string> ToggleReplayGainAsync()
    {
        replayGain = !replayGain;
        await new PromotionProfiles(factory).SaveHouseholdAsync(Context, new HouseholdPromotionProfile(Profile));
        return $"ReplayGain {(replayGain ? "on" : "off")}";
    }

    private string SetSource(ModelStep step)
    {
        var provider = Providers[step.A % Providers.Length];
        var mode = (SourceMode)step.B;
        modes[provider] = mode == SourceMode.Padded && !config.QualityCheck ? SourceMode.Succeed : mode;
        return $"{provider} {modes[provider]}";
    }

    private string Advance(int seconds)
    {
        clock.Advance(TimeSpan.FromSeconds(seconds));
        return $"+{seconds}s";
    }

    private string PrivateCopies => Path.Combine(directory, "workspaces", "promotions", runId!.Value.ToString("N"));

    // What a pass leaves that stopped at a full disk, for example: the addition failed, and its private copies are there.
    private async Task<string> FailAsync()
    {
        await using var db = factory.CreateDbContext();
        var run = await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == runId);
        var job = await db.Jobs.SingleAsync(item => item.Id == run.JobId);
        (run.Outcome, run.Reason) = ("Failed", "The disk is full.");
        (job.State, job.CompletedAt) = (DurableJobState.Failed, clock.UtcNow);
        await db.SaveChangesAsync();
        Expect(Directory.Exists(PrivateCopies), "the failed addition has no private copies to keep");
        return "failed";
    }

    // A download goes once its song is in the library or its addition ended, and stays while its song waits for it.
    private async Task<string> WeekPassesAsync()
    {
        clock.Advance(TimeSpan.FromDays(8));
        var held = Directory.Exists(PrivateCopies);
        var copies = await promotions.DeleteEndedCopiesAsync(clock.UtcNow.AddDays(-7));
        var result = await artifacts.DeleteFinishedWorkspacesAsync(clock.UtcNow);
        Expect(result.Failed + copies.Failed == 0, $"{result.Failed + copies.Failed} finished downloads could not be removed");
        var run = await GetAsync();
        Expect(Directory.Exists(PrivateCopies) == (held && run.Outcome is "Queued" or "Running" or "Needs review"),
            $"the private copies of a {run.Outcome} addition are {(Directory.Exists(PrivateCopies) ? "still there" : "gone")}");
        await using var db = factory.CreateDbContext();
        foreach (var file in await db.ProviderDownloadArtifacts.AsNoTracking().ToListAsync())
        {
            var song = run.Tracks.SingleOrDefault(item => item.AcquisitionJobId == file.DurableJobId);
            var needed = run.Outcome is "Queued" or "Running" or "Needs review" && song is { Outcome: not ("Placed" or "Skipped") };
            var there = Directory.Exists(Path.Combine(directory, "workspaces", file.WorkspaceId));
            Expect(there == needed, $"the download of {song?.Song.Title ?? "an earlier try"} ({song?.Outcome}) is {(there ? "still there" : "gone")}");
        }
        return $"{result.Removed} finished downloads removed";
    }

    public async Task ExpectOutcomeAsync(string outcome)
    {
        var run = await GetAsync();
        Expect(run.Outcome == outcome, $"the addition ended {run.Outcome} ({run.Reason}), not {outcome}");
    }

    private async Task<string> RestartAsync()
    {
        Boot();
        var recovered = await queue.RecoverInterruptedAsync();
        return $"restarted, {recovered} interrupted";
    }

    private async Task<string> DrainAsync()
    {
        var notes = new List<string>();
        for (var index = 0; index < 12; index++)
        {
            var note = await RunNextAsync(AllTypes);
            if (note == "nothing due") break;
            notes.Add(note);
        }
        return notes.Count == 0 ? "nothing due" : string.Join("; ", notes);
    }

    // As the worker does: claim, run, record the completion. A crash ends the pass at a hook without recording anything,
    // and the host comes back up.
    private async Task<string> RunNextAsync(string[] types, int crashAt = 0)
    {
        var claim = await queue.ClaimNextAsync("model", types);
        if (claim == null) return "nothing due";
        using var worker = new CancellationTokenSource();
        faults.Arm(crashAt, worker);
        DurableJobCompletion? completion;
        try
        {
            completion = await ExecuteAsync(claim, worker.Token).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            throw new ModelViolation($"a {claim.Type} run did not end within a minute");
        }
        finally { faults.Disarm(); }
        var kind = Short(claim.Type);
        if (completion == null) return $"{kind} crashed; " + await RestartAsync();
        try { await queue.CompleteAsync(claim, completion); }
        catch (DurableJobExecutionChangedException) { }
        return $"{kind} {completion.Kind}{(completion.ErrorCode == null ? "" : $" ({completion.ErrorCode})")}" +
            (completion.WaitingUntil is { } until ? $" until +{(until - (clock.UtcNow - clock.Elapsed)).TotalSeconds:0.000}s" : "");
    }

    private async Task<DurableJobCompletion?> ExecuteAsync(DurableJobClaim claim, CancellationToken token)
    {
        IDurableJobHandler handler = claim.Type == LibraryPromotionService.JobType ? promotions : downloads;
        try
        {
            return await handler.ExecuteAsync(new(claim, services)
            {
                ReportProgressAsync = (update, cancellation) => queue.ReportProgressAsync(claim, update, cancellation)
            }, token);
        }
        catch (OperationCanceledException) when (faults.Crashed) { return null; }
        catch (OperationCanceledException) { return DurableJobCompletion.Cancelled(); }
        catch (Exception error) when (error is not ModelViolation)
        {
            throw new ModelViolation($"the {Short(claim.Type)} handler threw {error.GetType().Name}: {error.Message}", error);
        }
    }

    // A listener acts while the addition's pass is under way, held at its next tag write. The worker watches the job as it
    // does in the host, stopping the pass once the job is no longer its own; the action must answer without waiting for
    // the pass to end.
    private async Task<string> DuringPassAsync(string what, Func<Task<string>> action)
    {
        var claim = await queue.ClaimNextAsync("model", PromotionTypes);
        if (claim == null) return "no pass due; " + await TimedAsync(what, action);
        using var worker = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.Hold(entered, release);
        var pass = Task.Run(() => ExecuteAsync(claim, worker.Token));
        var monitor = Task.Run(async () =>
        {
            while (!pass.IsCompleted)
            {
                await Task.Delay(20);
                if (!pass.IsCompleted && !await queue.IsExecutionCurrentAsync(claim)) worker.Cancel();
            }
        });
        string note;
        try
        {
            await Task.WhenAny(entered.Task, pass).WaitAsync(TimeSpan.FromSeconds(30));
            note = (entered.Task.IsCompleted ? "pass held; " : "pass ended first; ") + await TimedAsync(what, action);
        }
        finally
        {
            release.TrySetResult();
            writer.Hold(null, null);
        }
        DurableJobCompletion? completion;
        try { completion = await pass.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { throw new ModelViolation($"the pass did not end within 30 seconds after {what}"); }
        await monitor;
        if (completion != null)
        {
            try { await queue.CompleteAsync(claim, completion); }
            catch (DurableJobExecutionChangedException) { }
        }
        return $"{note}; pass {completion?.Kind}";
    }

    private static async Task<string> TimedAsync(string what, Func<Task<string>> action)
    {
        var watch = Stopwatch.StartNew();
        var task = action();
        if (await Task.WhenAny(task, Task.Delay(Prompt)) != task)
            throw new ModelViolation($"{what} did not answer within {Prompt.TotalSeconds:0} seconds while a pass of the addition was under way");
        return $"{await task} in {watch.ElapsedMilliseconds} ms";
    }

    // The services give one answer from now on; the addition then runs by itself until nothing of it is left to do.
    private async Task<string> SettleAsync(ModelStep step)
    {
        modes["deezer"] = step.A == 1 ? SourceMode.Succeed : SourceMode.Fail;
        modes["qobuz"] = step.B == 1 ? SourceMode.Succeed : SourceMode.Fail;
        var runs = 0;
        var notes = new List<string>();
        for (var index = 0; index < 200; index++)
        {
            var note = await RunNextAsync(AllTypes);
            if (note != "nothing due")
            {
                runs++;
                notes.Add($"+{clock.Elapsed.TotalSeconds:0.000}s {note}");
                continue;
            }
            var next = await NextDueAsync();
            if (next == null) break;
            clock.AdvanceTo(next.Value.AddSeconds(1));
        }
        var run = await GetAsync();
        if (run.Outcome is "Queued" or "Running")
        {
            await using var db = factory.CreateDbContext();
            var prefix = $"promotion:{runId:N}";
            var jobs = await db.Jobs.AsNoTracking().Where(item => item.IdempotencyKey.StartsWith(prefix)).ToListAsync();
            Log.Add("   settle runs: " + string.Join(" | ", notes.Take(12).Concat(["..."]).Concat(notes.TakeLast(6))));
            Log.Add("   jobs: " + string.Join(" | ", jobs.OrderBy(item => item.CreatedAt).Select(item =>
                $"{Short(item.Type)} {item.IdempotencyKey[prefix.Length..]} {item.State} due +{(item.AvailableAt - (clock.UtcNow - clock.Elapsed)).TotalSeconds:0.000}s " +
                $"tries {item.AttemptCount} fails {item.FailureCount} defers {item.DeferralCount} {item.LastErrorCode} {item.LastErrorMessage}")));
            Log.Add("   tracks: " + string.Join(" | ", run.Tracks.Select(item =>
                $"{item.Song.Title} {item.Outcome}@{item.Step} job {item.AcquisitionJobId} waits +{((item.WaitingUntil ?? clock.UtcNow) - (clock.UtcNow - clock.Elapsed)).TotalSeconds:0.000}s {item.Reason}")));
            Log.Add("   " + await DescribeAsync());
        }
        Expect(run.Outcome is not ("Queued" or "Running"),
            $"the addition never finished: still {run.Outcome} ({run.Reason}) after {runs} job runs with the services answering");
        return $"{runs} job runs, {run.Outcome}";
    }

    private async Task<DateTimeOffset?> NextDueAsync()
    {
        await using var db = factory.CreateDbContext();
        var prefix = $"promotion:{runId:N}";
        var due = await db.Jobs.AsNoTracking().Where(item => (item.Type == LibraryPromotionService.JobType || item.Type == PromotionAcquisition.JobType) &&
                item.IdempotencyKey.StartsWith(prefix) && (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled))
            .Select(item => item.AvailableAt).ToListAsync();
        return due.Count == 0 ? null : due.Min();
    }

    private async Task<PromotionRunRecord> GetAsync() => await promotions.GetAsync(Context, runId!.Value);

    private async Task ExpectSingleRunAsync(string after)
    {
        await using var db = factory.CreateDbContext();
        var runs = await db.Set<PromotionRunRecord>().CountAsync();
        Expect(runs == 1, $"{after} left {runs} additions");
    }

    // What must hold between any two actions.
    private async Task CheckAsync()
    {
        if (runId is not { } id) return;
        var run = await GetAsync();
        await using var db = factory.CreateDbContext();
        var prefix = $"promotion:{id:N}";
        var jobs = await db.Jobs.AsNoTracking().Where(item => item.IdempotencyKey.StartsWith(prefix) &&
            (item.Type == LibraryPromotionService.JobType || item.Type == PromotionAcquisition.JobType)).ToListAsync();
        var live = jobs.Where(item => Live.Contains(item.State.ToString())).ToList();
        var job = jobs.Single(item => item.Id == run.JobId);
        var outcomes = string.Join(", ", run.Tracks.Select(item => item.Outcome));

        Expect(run.Outcome is "Queued" or "Running" or "Placed" or "Needs review" or "Failed" or "Cancelled", $"the addition is {run.Outcome}");
        foreach (var track in run.Tracks)
            Expect(track.Outcome is "Queued" or "Ready" or "Placed" or "Skipped" or "Needs review" or "Cancelled",
                $"{track.Song.Title} is {track.Outcome}");
        Expect(live.All(item => item.State != DurableJobState.Running), "a job is still running between actions");
        if (run.Outcome is "Queued" or "Running")
            Expect(job.State is DurableJobState.Pending or DurableJobState.RetryScheduled,
                $"the addition is {run.Outcome} while its job is {job.State}");
        else
            Expect(job.State is not (DurableJobState.Pending or DurableJobState.RetryScheduled),
                $"the addition is {run.Outcome} while its job is still {job.State}");
        if (run.Outcome == "Cancelled")
        {
            Expect(live.Count == 0, $"a cancelled addition still has {Describe(live)} waiting");
            Expect(run.Tracks.All(item => item.Outcome is "Placed" or "Skipped" or "Cancelled"), $"a cancelled addition has songs {outcomes}");
        }
        if (run.Outcome == "Placed")
        {
            Expect(run.Tracks.All(item => item.Outcome is "Placed" or "Skipped"), $"a placed addition has songs {outcomes}");
            Expect(!live.Any(item => item.Type == PromotionAcquisition.JobType), $"a placed addition still has {Describe(live)} waiting");
        }
        if (run.Outcome == "Needs review")
        {
            Expect(run.Tracks.Any(item => item.Outcome == "Needs review"), $"an addition that needs review has songs {outcomes}");
            Expect(run.Tracks.All(item => item.Outcome is "Placed" or "Skipped" or "Needs review"), $"an addition that needs review has songs {outcomes}");
        }
        // A download still under way is the current download of a song that waits for it, never one left behind.
        foreach (var download in live.Where(item => item.Type == PromotionAcquisition.JobType))
            Expect(run.Tracks.Any(item => item.AcquisitionJobId == download.Id && item.Outcome == "Queued"),
                $"a download is still {download.State} for no song that waits for it ({download.IdempotencyKey})");
        foreach (var track in run.Tracks.Where(item => item.Outcome is "Needs review" or "Skipped" or "Cancelled"))
            Expect(!string.IsNullOrWhiteSpace(track.Reason), $"{track.Song.Title} is {track.Outcome} without a reason");
        if (run.Outcome is "Placed" or "Cancelled")
            Expect(!Directory.Exists(Path.Combine(directory, "workspaces", "promotions", id.ToString("N"))),
                $"a {run.Outcome} addition left its private working folder");

        // The library folder: each song at most once, every file accounted for by a song of the addition.
        var audio = Directory.Exists(Library) ? Directory.EnumerateFiles(Library, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(".allstarr-staging", StringComparison.Ordinal) && Path.GetExtension(path) is ".wav" or ".flac")
            .ToList() : [];
        var numbered = audio.Where(path => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(path), @" \(\d+\)$")).ToList();
        Expect(numbered.Count == 0, $"the library holds a numbered copy: {string.Join(", ", numbered.Select(Path.GetFileName))}");
        Expect(audio.Count <= recordings.Length, $"the library holds {audio.Count} files for {recordings.Length} songs");
        var managed = await db.ManagedFiles.AsNoTracking().Where(item => item.RemovedAt == null && item.RootId == rootId).ToListAsync();
        // A file moved into place just before the host stopped has no record yet; its placement journal lets the next
        // pass take it over. An addition that will not place again must not leave one.
        var staging = Path.Combine(Library, ".allstarr-staging");
        var journaled = Directory.Exists(staging) ? Directory.EnumerateFiles(staging, "*.placement.json")
            .Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("TargetPath").GetString()).ToHashSet() : [];
        foreach (var path in audio)
        {
            var file = managed.SingleOrDefault(item => item.CanonicalPath == path);
            if (file == null && journaled.Contains(path) && run.Outcome is not ("Placed" or "Cancelled")) continue;
            Expect(file != null, $"{Path.GetFileName(path)} is in the library without a record of it{(journaled.Contains(path) ? " (its placement was cut short)" : "")}");
            Expect(run.Tracks.Count(item => item.ManagedFileId == file!.Id) == 1,
                $"{Path.GetFileName(path)} is in the library but {run.Tracks.Count(item => item.ManagedFileId == file!.Id)} songs name it");
        }
        foreach (var track in run.Tracks.Where(item => item.Outcome == "Placed"))
            Expect(track.ManagedFileId != null && track.DestinationPath != null && File.Exists(track.DestinationPath),
                $"{track.Song.Title} is placed but its library file is missing");

        // Turns reserved on a paced account belong to downloads that still wait for them.
        await pacing.StatusAsync(default);
        var reserved = await db.Set<DownloadPacingSlotRecord>().AsNoTracking().Where(item => item.StartedAt == null).ToListAsync();
        var waiting = (await db.Jobs.AsNoTracking().Where(item => item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled)
            .Select(item => item.Id).ToListAsync()).ToHashSet();
        foreach (var slot in reserved)
            Expect(waiting.Contains(slot.DurableJobId), $"a turn on {slot.ProviderId} is still reserved for a download that no longer waits");
    }

    private async Task<string> DescribeAsync()
    {
        if (runId == null) return "no addition";
        var run = await GetAsync();
        await using var db = factory.CreateDbContext();
        var job = await db.Jobs.AsNoTracking().SingleAsync(item => item.Id == run.JobId);
        return $"run {run.Outcome} (job {job.State}) [{string.Join(", ", run.Tracks.Select(item => $"{item.Outcome}@{item.Step}#{item.SourceAttempt}"))}] at +{clock.Elapsed.TotalSeconds:0}s";
    }

    private static string Describe(IEnumerable<DurableJobRecord> jobs) =>
        string.Join(", ", jobs.Select(item => $"{Short(item.Type)} {item.State} ({item.IdempotencyKey})"));

    private static string Short(string type) => type == LibraryPromotionService.JobType ? "pass" : "download";

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new ModelViolation(message);
    }

    private static ProviderDescriptor Descriptor(string id) => new(id, id, "Model download service.", ProviderOrigin.BuiltIn, "1", "1.0",
        [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Download, ProviderCapabilitySupportState.Supported,
            ProviderAccountRequirement.None, "1.0", ["checkAvailability", "download"])],
        new ProviderPermissionDescriptor());

    // The router finds the song on the one service it is asked for: the stored copy, or the recording's own song there.
    private static ProviderRoutePlan<IProviderDownloadCapability> Plan(ProviderRouteRequest request,
        IReadOnlyDictionary<string, IProviderDownloadCapability> capabilities)
    {
        var provider = request.ProviderPriority[0];
        var source = request.SourceTrackId!;
        var track = source.ProviderId == provider ? source : new ProviderExternalResourceId(provider, ProviderResourceKind.Track, "rec-" + source.Value);
        var descriptor = Descriptor(provider);
        var context = new ProviderExecutionContext(request.Actor, provider, null, request.Policy, request.OperationId, request.CorrelationId,
            request.Deadline, request.CancellationToken, request.IdempotencyKey);
        return new(request, [new(0, descriptor, descriptor.Capabilities.Single(), capabilities[provider], context, track)],
            new ProviderRouteDecisionRecord(request.CorrelationId, request.Capability, provider, null,
                [new ProviderRouteCandidateDecision(provider, null, ProviderRouteDecisionStatus.Accepted, "selected", 0)]));
    }

    // One second of a tone, different for every download so no two files share their bytes. A padded file claims 24 bits
    // and holds 16, which the quality screen flags.
    private static byte[] Wave(int tone, bool padded)
    {
        const int rate = 44100;
        var bits = padded ? 24 : 16;
        using var stream = new MemoryStream();
        using (var wave = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            var length = rate * bits / 8;
            wave.Write("RIFF"u8.ToArray()); wave.Write(36 + length);
            wave.Write("WAVEfmt "u8.ToArray()); wave.Write(16); wave.Write((short)1);
            wave.Write((short)1); wave.Write(rate); wave.Write(rate * bits / 8); wave.Write((short)(bits / 8)); wave.Write((short)bits);
            wave.Write("data"u8.ToArray()); wave.Write(length);
            for (var index = 0; index < rate; index++)
            {
                var sample = (int)((padded ? 2000000 : 10000) * Math.Sin(2 * Math.PI * (220 + tone) * index / rate));
                if (padded) sample &= ~0xFF;
                if (bits == 16) wave.Write((short)sample);
                else { wave.Write((byte)sample); wave.Write((byte)(sample >> 8)); wave.Write((byte)(sample >> 16)); }
            }
        }
        return stream.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        using (var pooled = new SqliteConnection(connection)) SqliteConnection.ClearPool(pooled);
        await database.DisposeAsync();
        try { Directory.Delete(directory, true); }
        catch (IOException) { }
    }

    private sealed class ModelDownloads(PromotionModelWorld world, string provider) : IProviderDownloadCapability
    {
        public string ProviderId => provider;
        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Download;

        public Task<ProviderOutcome<ProviderDownloadAvailability>> CheckAvailabilityAsync(ProviderExecutionContext context,
            ProviderDownloadAvailabilityRequest request) =>
            Task.FromResult(ProviderOutcome<ProviderDownloadAvailability>.Success(new ProviderDownloadAvailability(ProviderDownloadAvailabilityState.Available)));

        public async Task<ProviderOutcome<ProviderDownloadedArtifact>> DownloadAsync(ProviderExecutionContext context,
            ProviderDownloadRequest request, IProgress<ProviderDownloadProgress>? progress = null)
        {
            world.faults.Hit();
            var mode = world.modes[provider];
            switch (mode)
            {
                case SourceMode.Fail: return ProviderOutcome<ProviderDownloadedArtifact>.Failure(ProviderError.TrackUnavailable());
                case SourceMode.Timeout: throw new TimeoutException("The service did not answer in time.");
                case SourceMode.RateLimited:
                    return ProviderOutcome<ProviderDownloadedArtifact>.Failure(new ProviderError(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(5)));
            }
            var padded = mode == SourceMode.Padded;
            await using var content = new MemoryStream(Wave(Interlocked.Increment(ref world.served), padded), writable: false);
            var write = await world.artifacts.WriteAsync(new ProviderDownloadArtifactWriteRequest(request.Workspace, request.DurableJobId,
                provider, "track.wav", content, 16 * 1024 * 1024), context.CancellationToken);
            world.faults.Hit();
            return ProviderOutcome<ProviderDownloadedArtifact>.Success(new ProviderDownloadedArtifact(write.ArtifactId, write.Sha256, write.SizeBytes,
                new ProviderMediaFormat("audio/wav", "wav", padded ? "pcm_s24le" : "pcm_s16le", padded ? 1_058_400 : 705_600, 44_100, padded ? 24 : 16, 1),
                verified: true));
        }
    }

    // Stops the host at the n-th hook it passes: before a tag write, before a copy into the library, after a file is
    // moved into place, or inside a download.
    private sealed class Faults
    {
        private int countdown;
        private CancellationTokenSource? worker;
        public bool Crashed { get; private set; }

        public void Arm(int at, CancellationTokenSource source)
        {
            countdown = at;
            worker = at > 0 ? source : null;
            Crashed = false;
        }

        public void Disarm()
        {
            countdown = 0;
            worker = null;
        }

        public void Hit()
        {
            if (worker == null || countdown <= 0 || --countdown > 0) return;
            Crashed = true;
            var source = worker;
            worker = null;
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        }
    }

    private sealed class HookedWriter(IManagedMetadataWriter inner, Faults faults) : IManagedMetadataWriter
    {
        private TaskCompletionSource? entered;
        private TaskCompletionSource? release;

        public void Hold(TaskCompletionSource? enteredSignal, TaskCompletionSource? releaseSignal)
        {
            entered = enteredSignal;
            release = releaseSignal;
        }

        public async Task<ManagedMetadataWriteResult> WriteAsync(ManagedMetadataArtifact artifact, IReadOnlyDictionary<string, string> tags,
            CancellationToken cancellationToken)
        {
            faults.Hit();
            if (Interlocked.Exchange(ref entered, null) is { } signal && release is { } held)
            {
                signal.TrySetResult();
                await held.Task.WaitAsync(cancellationToken);
            }
            return await inner.WriteAsync(artifact, tags, cancellationToken);
        }
    }

    private sealed class HookedFiles(Faults faults) : IManagedFileOperations
    {
        private readonly PhysicalManagedFileOperations inner = new();
        private IManagedFileOperations Inner => inner;

        public Stream OpenRead(string path, bool sequential = false) => Inner.OpenRead(path, sequential);
        public bool TryCreateHardLink(string linkPath, string existingPath) => inner.TryCreateHardLink(linkPath, existingPath);
        public bool TryCreateReflink(string destinationPath, string sourcePath) => inner.TryCreateReflink(destinationPath, sourcePath);
        public bool TryGetFileIdentity(string path, out ManagedFileSystemIdentity identity) => inner.TryGetFileIdentity(path, out identity);
        public bool TryOpenDirectory(string path, out Microsoft.Win32.SafeHandles.SafeFileHandle handle, out ManagedFileSystemIdentity identity) =>
            Inner.TryOpenDirectory(path, out handle, out identity);
        public bool TryGetFileIdentity(Stream stream, out ManagedFileSystemIdentity identity) => Inner.TryGetFileIdentity(stream, out identity);

        public Task CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
        {
            faults.Hit();
            return inner.CopyAsync(sourcePath, destinationPath, cancellationToken);
        }

        public void MoveNoReplace(string sourcePath, string destinationPath)
        {
            inner.MoveNoReplace(sourcePath, destinationPath);
            faults.Hit();
        }
    }

    private sealed class ModelClock(DateTimeOffset start) : TimeProvider, IPlatformClock
    {
        private long ticks = start.UtcTicks;
        public DateTimeOffset UtcNow => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public TimeSpan Elapsed => UtcNow - start;
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        public void AdvanceTo(DateTimeOffset at)
        {
            if (at > UtcNow) Interlocked.Exchange(ref ticks, at.UtcTicks);
        }
    }

    private sealed class ModelDbFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}

/// <summary>Runs one action list against a fresh world and reports the first broken rule with the actions that led to it.</summary>
internal static class PromotionModel
{
    public static async Task<string?> RunAsync(ModelConfig config, IReadOnlyList<ModelStep> steps, string? outcome = null)
    {
        await using var world = await PromotionModelWorld.CreateAsync(config);
        for (var index = 0; index < steps.Count; index++)
        {
            try
            {
                await world.StepAsync(steps[index]);
                if (outcome != null && index == steps.Count - 1) await world.ExpectOutcomeAsync(outcome);
            }
            catch (Exception error)
            {
                var kind = error is ModelViolation ? "Broken rule" : $"Unexpected {error.GetType().Name}";
                return $"{kind} after step {index + 1} ({steps[index]}): {error.Message}\n" +
                    $"Replay: await PromotionModel.ReplayAsync({config}, [{string.Join(", ", steps.Take(index + 1))}]);\n" +
                    "Log:\n  " + string.Join("\n  ", world.Log.TakeLast(60)) +
                    (error is ModelViolation { InnerException: { } inner } ? $"\nCause: {inner}" : error is ModelViolation ? "" : $"\n{error}");
            }
        }
        return null;
    }

    /// <summary>For a fixed regression: fails with the broken rule and the log when the actions break one.</summary>
    public static async Task ReplayAsync(ModelConfig config, ModelStep[] steps, string? outcome = null)
    {
        var failure = await RunAsync(config, steps, outcome);
        Assert.True(failure == null, failure);
    }
}
