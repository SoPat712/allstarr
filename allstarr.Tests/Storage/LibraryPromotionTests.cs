using allstarr.Core.Playback;
using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "allstarr-promotion", Guid.NewGuid().ToString("N"));
    private readonly Guid owner = Guid.CreateVersion7();
    private readonly Guid rootId = Guid.CreateVersion7();
    private readonly Guid artifactId = Guid.CreateVersion7();
    private readonly Guid recordingId = Guid.CreateVersion7();
    private SqliteTestDatabase database = null!;
    private TestDbContextFactory factory = null!;
    private DurableJobQueue queue = null!;
    private ServiceProvider services = null!;
    private LibraryPromotionService service = null!;
    private TestBackendLibraryAccess libraryAccess = null!;
    private PromotionRoots roots = null!;
    private readonly Mock<IDurableRuntimeSettings> settings = new();
    private readonly Mutator mutator = new();
    private readonly List<IDisposable> caches = [];
    private ProtocolExecutionContext Context => new(ProtocolKind.Jellyfin, "backend", "principal",
        new AllstarrPrincipal(owner, "jellyfin", "backend", "principal", "Owner", false), "promotion-test",
        DateTimeOffset.UtcNow.AddMinutes(10), default);
    private PromoteSongRequest Request(string key = "request") => new(recordingId, artifactId, rootId, "music", key);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Promotion:AllowedBase"] = Path.Combine(directory, "library")
        }).Build();
        Directory.CreateDirectory(Path.Combine(directory, "library", "music"));
        var value = JsonSerializer.Serialize(new[] { new PromotionRoot(rootId, "Music", Path.Combine(directory, "library", "music"), BackendLibraryId: "music") });
        settings.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value,
                RuntimeSettingOrigin.Durable, 1, "test", null, null));
        roots = new(settings.Object, factory, configuration);
        var options = new DurableJobOptions();
        queue = new(factory, options, new JobPayloadPolicy(options), new SystemPlatformClock());
        await using var db = factory.CreateDbContext();
        db.Users.Add(new UserRecord
        {
            Id = owner,
            Enabled = true,
            BackendType = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = "principal",
            DisplayName = "Owner",
            IsTrustedListener = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.PromotionProfiles.Add(new()
        {
            Key = "household",
            PayloadJson = JsonSerializer.Serialize(new HouseholdPromotionProfile(new()
            // These tests add whole albums unless a test asks for one song.
            { NamingConfirmed = true, NamingScript = "%artist%/%album%/%title%.%_extension%", DefaultUnit = "album" }))
        });
        db.CanonicalRecordings.Add(new() { Id = recordingId, CreatedByUserId = owner, PublicId = "song", Title = "Song" });
        await db.SaveChangesAsync();
        var sourceJob = (await queue.EnqueueAsync(new DurableJobEnqueueRequest<object>("recording.keep", "source", new { }, owner))).JobId;
        var sourceDirectory = Path.Combine(directory, "workspaces", "source");
        Directory.CreateDirectory(sourceDirectory);
        var sourcePath = Path.Combine(sourceDirectory, "song.flac");
        await File.WriteAllTextAsync(sourcePath, "complete original");
        var workspace = new ProviderDownloadWorkspaceEntity
        {
            Id = Guid.CreateVersion7(),
            WorkspaceId = "source",
            OwnerUserId = owner,
            DurableJobId = sourceJob,
            ProviderId = "deezer",
            IdempotencyKey = "source"
        };
        db.Set<ProviderDownloadWorkspaceEntity>().Add(workspace);
        db.Set<ProviderDownloadArtifactEntity>().Add(new()
        {
            Id = artifactId,
            WorkspaceRecordId = workspace.Id,
            WorkspaceId = "source",
            OwnerUserId = owner,
            DurableJobId = sourceJob,
            ProviderId = "deezer",
            SourceExternalTrackId = "track",
            ProviderArtifactId = "song.flac",
            RelativePath = "song.flac",
            State = ProviderDownloadArtifactState.Verified,
            VerifiedAt = DateTimeOffset.UtcNow,
            ContentSha256 = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(sourcePath))),
            Length = 17,
            QualityCheckJson = JsonSerializer.Serialize(new AudioQualityCheck(44100, 16, 21000, "standard", .9))
        });
        db.ProviderTrackIdentities.Add(new()
        {
            Id = Guid.CreateVersion7(),
            CanonicalRecordingId = recordingId,
            ProviderId = "deezer",
            ExternalId = "track",
            ExternalIdHash = new string('a', 64),
            ResourceKind = ProviderResourceKind.Track,
            Verification = ProviderIdentityVerification.Verified,
            VerificationMethod = "fixture",
            DecisionVersion = 1,
            Scope = ProviderIdentityScope.Catalog
        });
        await db.SaveChangesAsync();
        var collection = new ServiceCollection();
        collection.AddDbContext<AllstarrDbContext>(builder => builder.UseSqlite(database.ConnectionString));
        collection.AddManagedFilePlacement();
        services = collection.BuildServiceProvider();
        libraryAccess = new(factory, "music");
        service = SongService();
    }

    // Adds the one song its catalog knows, from the given file.
    private LibraryPromotionService SongService(VerifiedProviderDownloadArtifact? source = null, string title = "Song")
    {
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new() { CanonicalRecordingId = recordingId, Title = title, Artist = "Artist", Album = "Album",
                ExternalProvider = "deezer", ExternalId = "track", Codec = "flac", Container = "flac", BitDepth = 16, SampleRate = 44100 }]);
        var acquisition = new Mock<IPromotionAcquisition>();
        if (source != null) acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(),
                It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PromotionAcquisitionResult(source, false, "Verified source."));
        return BatchService(catalog.Object, acquisition.Object);
    }

    [Fact]
    public async Task ProfileNaming_IsUsedForPreviewAndFrozenForPlacement()
    {
        var profiles = new PromotionProfiles(factory);
        var mine = new PromotionProfile { NamingConfirmed = true, NamingScript = "Custom/\u2460-%title%.%_extension%", ReplayGain = false, CoverMode = "none", LyricsMode = "off" };
        await profiles.SaveMineAsync(Context, mine);
        var adding = SongService(await WaveSourceAsync());
        Assert.EndsWith("Custom/\u2460-Song.flac", (await adding.PreviewAsync(Context, Request())).DestinationPath.Replace('\\', '/'));
        var run = await adding.StartAsync(Context, Request());
        await profiles.SaveMineAsync(Context, mine with { NamingScript = "Changed/%title%.%_extension%" });
        await ExecuteBatchAsync(adding);
        var placed = await adding.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        Assert.EndsWith("Custom/\u2460-Song.wav", placed.Tracks[0].DestinationPath!.Replace('\\', '/'));
    }

    [Fact]
    public async Task HouseholdNaming_IsUsedWhenTheCallerHasNoProfile()
    {
        await using (var db = factory.CreateDbContext())
        {
            (await db.Users.SingleAsync()).IsAdmin = true;
            await db.SaveChangesAsync();
        }
        await new PromotionProfiles(factory).SaveHouseholdAsync(Context,
            new(new() { NamingConfirmed = true, NamingScript = "Household/%title%.%_extension%" }));
        Assert.EndsWith("Household/Song.flac", (await service.PreviewAsync(Context, Request())).DestinationPath.Replace('\\', '/'));
    }

    [Fact]
    public async Task Request_IsIdempotentAndRejectsDifferentInputForSameKey()
    {
        var first = await service.StartAsync(Context, Request());
        Assert.Equal(first.Id, (await service.StartAsync(Context, Request())).Id);
        await Assert.ThrowsAsync<PromotionException>(() => service.StartAsync(Context, Request() with { RootId = Guid.NewGuid() }));
        await using var db = factory.CreateDbContext();
        Assert.Single(await db.Set<PromotionRunRecord>().ToArrayAsync());
        Assert.Single(await db.Jobs.Where(item => item.Type == LibraryPromotionService.JobType).ToArrayAsync());
    }

    [Fact]
    public async Task Roots_RejectEscapesSymlinksAndNonAdministratorWrites()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => roots.SaveAsync(owner,
            [new(rootId, "Music", Path.Combine(directory, "outside"))]));
        await using (var db = factory.CreateDbContext())
        {
            (await db.Users.SingleAsync()).IsAdmin = true;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => roots.SaveAsync(owner,
            [new(rootId, "Music", Path.Combine(directory, "library-other"))]));
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateSymbolicLink(Path.Combine(directory, "library", "linked"), Path.Combine(directory, "workspaces"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => roots.SaveAsync(owner,
            [new(rootId, "Music", Path.Combine(directory, "library", "linked"))]));
    }

    [Fact]
    public async Task AudioTheScreenCouldNotJudge_IsPlacedWithoutApproval()
    {
        await SaveBatchProfileAsync(fakeLosslessCheck: true);
        var adding = SongService(await WaveSourceAsync(96000, 24));
        var run = await adding.StartAsync(Context, Request());
        await ExecuteBatchAsync(adding);
        var placed = await adding.GetAsync(Context, run.Id);
        Assert.Equal("Placed", placed.Outcome);
        Assert.Equal("unknown", placed.Tracks[0].QualityCheck!.Verdict);
        Assert.Null(placed.Tracks[0].ApprovedByUserId);
    }

    [Fact]
    public async Task AMediaServerThatIsAway_HoldsTheAdditionInsteadOfFailingIt()
    {
        await SaveBatchProfileAsync();
        var adding = SongService(await WaveSourceAsync());
        var run = await adding.StartAsync(Context, Request());
        libraryAccess.Permissions[owner] = BackendLibraryAccess.Unavailable;
        var claim = await queue.ClaimNextAsync("promotion-test", [LibraryPromotionService.JobType]);

        var waiting = await adding.ExecuteAsync(new(claim!, services), default);

        Assert.Equal(DurableJobCompletionKind.Deferred, waiting.Kind);
        Assert.NotEqual("Failed", (await adding.GetAsync(Context, run.Id)).Outcome);
        var refused = await Assert.ThrowsAsync<BackendLibraryAccessException>(() => adding.PreviewAsync(Context, Request()));
        Assert.True(refused.Retryable);

        libraryAccess.Permissions.Remove(owner);
        await adding.ExecuteAsync(new(claim!, services), default);
        Assert.Equal("Placed", (await adding.GetAsync(Context, run.Id)).Outcome);
    }

    [Fact]
    public async Task Preview_RefusesADestinationBehindALink()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateSymbolicLink(Path.Combine(directory, "library", "music", "Artist"), Path.Combine(directory, "workspaces"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PreviewAsync(Context, Request()));
    }

    [Fact]
    public async Task Approval_OfAFileThatChangedSinceItWasCheckedPlacesNothing()
    {
        await SaveBatchProfileAsync(fakeLosslessCheck: true);
        var adding = SongService(await WaveSourceAsync(44100, 24, padded: true));
        var run = await adding.StartAsync(Context, Request());
        await ExecuteBatchAsync(adding);
        Assert.Equal("Needs review", (await adding.GetAsync(Context, run.Id)).Outcome);
        await File.AppendAllTextAsync(Path.Combine(directory, "workspaces", "promotions", run.Id.ToString("N"), $"{recordingId:N}-0", "song.wav"), "changed");
        await adding.ApproveAsync(Context, run.Id, "Reviewed");
        await ExecuteBatchAsync(adding);
        Assert.Equal("Failed", (await adding.GetAsync(Context, run.Id)).Outcome);
        await using var verify = factory.CreateDbContext();
        Assert.Empty(await verify.ManagedFiles.ToArrayAsync());
    }

    [Fact]
    public async Task PlacedSong_BelongsToItsListenerAndStaysWhenCancelledLater()
    {
        await SaveBatchProfileAsync();
        var adding = SongService(await WaveSourceAsync());
        var run = await adding.StartAsync(Context, Request());
        await ExecuteBatchAsync(adding);
        Assert.Equal("Placed", (await adding.CancelAsync(Context, run.Id)).Outcome);
        await using var db = factory.CreateDbContext();
        var file = await db.ManagedFiles.SingleAsync();
        Assert.True(File.Exists(file.CanonicalPath));
        Assert.NotEqual(ManagedFilePlacementMethod.HardLink, file.PlacementMethod);
        Assert.Equal(owner, file.OwnerUserId);
        Assert.Equal(run.JobId, file.SourceJobId);
        Assert.Equal(ManagedFileScopeKey.Create(owner, rootId), file.ScopeKey);
        var reference = await db.ManagedFileReferences.SingleAsync();
        Assert.StartsWith("promotion:", reference.ReferenceKey);
        Assert.Equal(owner, reference.OwnerUserId);
        Assert.Null(reference.ReleasedAt);
        // The library file does not depend on a heart, as a kept copy does.
        Assert.Empty(await db.Set<RecordingKeptRouteEntity>().ToArrayAsync());
    }

    [Fact]
    public async Task Cancel_RefusesWorkspaceSymlinkWithoutDeletingSource()
    {
        if (OperatingSystem.IsWindows()) return;
        var run = await service.StartAsync(Context, Request());
        var privateRoot = Path.Combine(directory, "workspaces", "promotions");
        Directory.CreateDirectory(privateRoot);
        Directory.CreateSymbolicLink(Path.Combine(privateRoot, run.Id.ToString("N")), Path.Combine(directory, "workspaces", "source"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CancelAsync(Context, run.Id));
        Assert.Equal("complete original", await File.ReadAllTextAsync(Path.Combine(directory, "workspaces", "source", "song.flac")));
    }

    [Fact]
    public async Task Preview_SanitizesMetadataBeforeBuildingDestination()
    {
        var preview = await SongService(title: "../../outside").PreviewAsync(Context, Request());
        Assert.StartsWith(Path.Combine(directory, "library", "music") + Path.DirectorySeparatorChar, preview.DestinationPath);
        Assert.EndsWith("/.._.._outside.flac", preview.DestinationPath.Replace('\\', '/'));
    }

    [Fact]
    public void TagWriter_EmbedsExistingCoverAndClearsUnsupportedIdentity()
    {
        var tag = new Mock<TagLib.Tag>();
        tag.SetupAllProperties();
        tag.Object.MusicBrainzReleaseId = Guid.NewGuid().ToString("D");
        var cover = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a2ioAAAAASUVORK5CYII=");
        TagLibManagedTagFileMutator.ApplyTags(tag.Object, new Dictionary<string, string>
        { ["cover"] = Convert.ToBase64String(cover), ["musicbrainz_releaseid"] = "" });
        Assert.Equal("", tag.Object.MusicBrainzReleaseId);
        Assert.Equal(cover, Assert.Single(tag.Object.Pictures).Data.Data);
        Assert.Equal(TagLib.PictureType.FrontCover, tag.Object.Pictures[0].Type);
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await database.DisposeAsync();
        // A cache still writes for a moment after its last use; closing it waits for that.
        foreach (var cache in caches) cache.Dispose();
        Directory.Delete(directory, true);
    }

    private sealed class Mutator : IManagedTagFileMutator
    {
        public int Writes;
        public bool Interrupt;
        public IReadOnlyDictionary<string, string>? Tags;
        public void Apply(string path, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken)
        {
            Writes++;
            Tags = tags;
            File.AppendAllText(path, " tagged");
        }
        public bool Matches(string path, IReadOnlyDictionary<string, string> tags)
        {
            return File.ReadAllText(path).EndsWith(" tagged", StringComparison.Ordinal);
        }
    }

    private sealed class InterruptingWriter(IManagedMetadataWriter inner, Mutator mutator) : IManagedMetadataWriter
    {
        public async Task<ManagedMetadataWriteResult> WriteAsync(ManagedMetadataArtifact artifact,
            IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken)
        {
            var result = await inner.WriteAsync(artifact, tags, cancellationToken);
            if (mutator.Interrupt)
            {
                mutator.Interrupt = false;
                if (result.Lease != null) await result.Lease.DisposeAsync();
                throw new OperationCanceledException();
            }
            return result;
        }
    }
}
