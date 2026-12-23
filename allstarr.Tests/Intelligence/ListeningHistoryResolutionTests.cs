using System.Collections.Immutable;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.Intelligence;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests;

public sealed partial class ListeningHistoryResolutionTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private DurableJobQueue jobs = null!;
    private readonly Clock clock = new();
    private readonly Guid owner = Guid.NewGuid(), importId = Guid.NewGuid();
    private readonly Mock<IProtocolProviderGateway> gateway = new();
    private readonly Mock<IBackendLibraryAccessResolver> access = new();
    private readonly Mock<ITrackIdentityService> identities = new();
    private readonly Mock<IEffectiveProviderPolicyResolver> matchingPolicies = new();
    private readonly ServiceProvider services = new ServiceCollection().BuildServiceProvider();
    private readonly ManualTimeProvider time = new();
    private IntelligenceScope Scope => new(owner, "jellyfin", "fixture");

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        var options = new DurableJobOptions();
        jobs = new(factory, options, new(options), clock);
        await using var db = factory.CreateDbContext();
        db.Users.Add(new() { Id = owner, BackendType = Scope.Protocol, BackendInstanceId = Scope.BackendInstanceId, BackendPrincipalId = "listener" });
        db.ListeningHistoryImports.Add(new()
        {
            Id = importId,
            OwnerUserId = owner,
            Protocol = Scope.Protocol,
            BackendInstanceId = Scope.BackendInstanceId,
            SizeBytes = 1,
            ContentSha256 = new string('a', 64),
            PreviewRevision = new string('b', 64),
            State = ListeningHistoryImportState.Completed,
            ExpiresAt = clock.UtcNow.AddDays(1)
        });
        await db.SaveChangesAsync();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["deezer"]);
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15)).ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        matchingPolicies.Setup(item => item.ResolveForUserAsync(owner, It.IsAny<CancellationToken>())).ReturnsAsync(new EffectiveProviderPolicySnapshot(
            ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty, ImmutableHashSet.Create("spotify"), "Lossless", .07));
    }

    private ListeningHistoryResolution Handler(bool collectTags = false, ILogger<ListeningHistoryResolution>? logger = null, TimeProvider? pacing = null) => new(factory, jobs,
        new(gateway.Object, new(), NullLogger<TrackMatchPlayableSearch>.Instance, matchingPolicies.Object), new(), gateway.Object,
        access.Object, identities.Object, Mixes(), clock, new(new DurableJobOptions()), pacing ?? time, collectTags ? new(factory, jobs, clock) : null, logger: logger);

    private PersonalMixService Mixes()
    {
        var tags = new SharedTagStore(factory, clock);
        return new(factory, clock, tags, new(factory, tags, clock), new(gateway.Object), gateway.Object,
            new NewReleasesService(factory, clock, new Mock<IProviderRouter>().Object, new Mock<IDurableRuntimeSettings>().Object),
            new Mock<IDurableRuntimeSettings>().Object, new Mock<IEffectiveProviderPolicyResolver>().Object, access.Object);
    }

    private async Task Add(string title, int plays = 1, string source = "import", Guid? listener = null, string? providerReference = null)
    {
        await using var db = factory.CreateDbContext();
        for (var index = 0; index < plays; index++) db.ListeningEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            OwnerUserId = listener ?? owner,
            Protocol = Scope.Protocol,
            BackendInstanceId = Scope.BackendInstanceId,
            OccurrenceKey = Guid.NewGuid().ToString(),
            State = ListeningEventState.Completed,
            Title = title,
            Artist = "Artist",
            Album = "Album",
            TrackReference = "history:" + title,
            SourceKind = source,
            ProviderId = "spotify",
            ProviderTrackReference = providerReference,
            ImportProvenance = $"history-import:{importId:N}:spotify:1",
            ListenedAt = clock.UtcNow.AddDays(-1),
            UpdatedAt = clock.UtcNow.AddDays(-1)
        });
        var import = await db.ListeningHistoryImports.SingleAsync();
        if (source == "import" && listener == null) { import.ImportedRows += plays; import.UnresolvedRows += plays; }
        await db.SaveChangesAsync();
    }

    private async Task<LibraryTrackRecord> Library(string title, string library = "music")
    {
        await using var db = factory.CreateDbContext();
        var recording = new CanonicalRecordingRecord { Id = Guid.NewGuid(), CreatedByUserId = owner };
        db.CanonicalRecordings.Add(recording);
        var track = new LibraryTrackRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            Protocol = Scope.Protocol,
            BackendInstanceId = Scope.BackendInstanceId,
            BackendLibraryId = library,
            BackendItemId = Guid.NewGuid().ToString(),
            CanonicalRecordingId = recording.Id,
            Title = title,
            Artist = "Artist",
            Album = "Album",
            DurationMilliseconds = 180000
        };
        db.LibraryTracks.Add(track);
        await db.SaveChangesAsync();
        return track;
    }

    private async Task<DurableJobCompletion> Run(TimeSpan? firstDelay = null, bool collectTags = false, bool realTime = false)
    {
        var claim = await jobs.ClaimNextAsync("history-test", [ListeningHistoryResolution.JobTypeName]);
        Assert.NotNull(claim);
        var running = Handler(collectTags, pacing: realTime ? TimeProvider.System : null).ExecuteAsync(new(claim, services), default);
        if (firstDelay != null) Assert.Equal(firstDelay.Value, await time.NextTimerAsync());
        while (!running.IsCompleted) { time.Advance(TimeSpan.FromSeconds(2)); await Task.Delay(1); }
        var result = await running;
        await jobs.CompleteAsync(claim, result);
        return result;
    }

    [Fact]
    public async Task LibraryFirst_ResolvesAllOccurrencesAndCountersWithoutTouchingOtherEvents()
    {
        var track = await Library("Song");
        await Add("SONG", 3, providerReference: "spotify:track:1111111111111111111111");
        await Add("Song", source: "protocol");
        var secondImportId = Guid.NewGuid();
        await using (var write = factory.CreateDbContext())
        {
            var firstImport = await write.ListeningHistoryImports.SingleAsync();
            firstImport.ImportedRows--;
            firstImport.UnresolvedRows--;
            write.ListeningHistoryImports.Add(new()
            {
                Id = secondImportId,
                OwnerUserId = owner,
                Protocol = Scope.Protocol,
                BackendInstanceId = Scope.BackendInstanceId,
                SizeBytes = 1,
                ContentSha256 = new string('c', 64),
                PreviewRevision = new string('d', 64),
                State = ListeningHistoryImportState.Completed,
                ImportedRows = 1,
                UnresolvedRows = 1
            });
            var skipped = await write.ListeningEvents.FirstAsync(item => item.SourceKind == "import");
            skipped.State = ListeningEventState.Skipped;
            skipped.ListenedAt = null;
            skipped.ImportProvenance = $"history-import:{secondImportId:N}:spotify:1";
            await write.SaveChangesAsync();
        }
        await ListeningHistoryResolution.EnqueueAsync(factory, jobs, Scope, clock.UtcNow, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await Run()).Kind);
        await using var db = factory.CreateDbContext();
        Assert.All(await db.ListeningEvents.Where(item => item.SourceKind == "import").ToArrayAsync(), item =>
        {
            Assert.Equal(track.CanonicalRecordingId, item.CanonicalRecordingId);
            Assert.Equal(track.Id, item.LibraryTrackId);
            Assert.Equal(track.BackendItemId, item.TrackReference);
        });
        Assert.Single(await db.ListeningEvents.Where(item => item.State == ListeningEventState.Skipped).ToArrayAsync());
        var live = await db.ListeningEvents.SingleAsync(item => item.SourceKind == "protocol");
        Assert.Equal(track.CanonicalRecordingId, live.CanonicalRecordingId);
        Assert.Equal(track.BackendItemId, live.TrackReference);
        Assert.Equal(1, live.Revision);
        var import = await db.ListeningHistoryImports.SingleAsync(item => item.Id == importId);
        Assert.Equal(2, import.ResolvedRows);
        Assert.Equal(0, import.UnresolvedRows);
        var second = await db.ListeningHistoryImports.SingleAsync(item => item.Id == secondImportId);
        Assert.Equal(1, second.ResolvedRows);
        Assert.Equal(0, second.UnresolvedRows);
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.Never);
        Assert.Empty(await db.FavoriteStates.ToArrayAsync());
        Assert.Empty(await db.PlaylistLinks.ToArrayAsync());
        Assert.Empty(await db.ManualTrackOverrides.ToArrayAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderMatch_UsesExistingSearchAndPersistsPlayableIdentityForEveryOccurrence(bool sharedAccount)
    {
        await Add("Song", 3);
        var song = new Song
        {
            Id = "ext-deezer-song-found",
            ExternalProvider = "deezer",
            ExternalId = "found",
            Title = "Song",
            Artist = "Artist",
            Album = "Album",
            Duration = 180
        };
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15)).ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([song]));
        gateway.Setup(item => item.RememberTrackAsync(It.IsAny<ProtocolExecutionContext>(), song.Id)).Returns(async () =>
        {
            await using var db = factory.CreateDbContext();
            Guid? accountId = sharedAccount ? Guid.NewGuid() : null;
            if (accountId != null) db.ProviderAccounts.Add(new() { Id = accountId.Value, ProviderId = "deezer", Enabled = true });
            song.CanonicalRecordingId = Guid.NewGuid();
            db.CanonicalRecordings.Add(new() { Id = song.CanonicalRecordingId.Value, CreatedByUserId = owner });
            db.ProviderTrackIdentities.Add(new()
            {
                Id = Guid.NewGuid(),
                CanonicalRecordingId = song.CanonicalRecordingId.Value,
                ProviderId = "deezer",
                ResourceKind = ProviderResourceKind.Track,
                ExternalId = "found",
                ExternalIdHash = ListeningHistoryImportService.Hash("found"),
                Scope = sharedAccount ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog,
                ProviderAccountId = accountId,
                Verification = ProviderIdentityVerification.Verified,
                VerificationMethod = "source-use",
                DecisionVersion = 1
            });
            await db.SaveChangesAsync();
        });
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "found")).ReturnsAsync(() => song);
        await ListeningHistoryResolution.EnqueueAsync(factory, jobs, Scope, clock.UtcNow, default);
        await Run();
        await using var read = factory.CreateDbContext();
        Assert.All(await read.ListeningEvents.ToArrayAsync(), item =>
        {
            Assert.Equal(song.CanonicalRecordingId, item.CanonicalRecordingId);
            Assert.Equal(song.Id, item.TrackReference);
            Assert.NotNull(item.ProviderTrackIdentityId);
            Assert.Equal("deezer", item.ProviderId);
            Assert.Equal(sharedAccount, item.ProviderAccountId != null);
        });
        gateway.Verify(item => item.RememberTrackAsync(It.IsAny<ProtocolExecutionContext>(), song.Id), Times.Once);
    }

    [Theory]
    [InlineData("Song (Live)")]
    [InlineData("Song (Remix)")]
    [InlineData("Song (Clean)")]
    public async Task EditionMismatch_RemainsUnresolved(string edition)
    {
        await Library("Song");
        await Add(edition);
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([new Song { ExternalProvider = "deezer", ExternalId = "studio", Title = "Song", Artist = "Artist", Album = "Album", Duration = 180 }]));
        await ListeningHistoryResolution.EnqueueAsync(factory, jobs, Scope, clock.UtcNow, default);
        await Run();
        await using var db = factory.CreateDbContext();
        Assert.Null((await db.ListeningEvents.SingleAsync()).CanonicalRecordingId);
    }

    [Fact]
    public async Task Recheck_ListsADisagreeingTitleAndUnmatchedPlaysStayUnmatched()
    {
        var track = await Library("Lonely Is a Man Without Love");
        await Add("A Man Without Love", 2);
        await using (var write = factory.CreateDbContext())
        {
            foreach (var play in await write.ListeningEvents.ToArrayAsync())
            {
                play.CanonicalRecordingId = track.CanonicalRecordingId;
                play.LibraryTrackId = track.Id;
                play.TrackReference = track.BackendItemId;
            }
            var import = await write.ListeningHistoryImports.SingleAsync();
            import.ResolvedRows += 2;
            import.UnresolvedRows -= 2;
            await write.SaveChangesAsync();
        }
        var doubtful = Assert.Single((await Handler().RecheckAsync(Scope, default)).Examples);
        Assert.Equal(("A Man Without Love", "Lonely Is a Man Without Love", 2), (doubtful.Title, doubtful.MatchedTitle, doubtful.Plays));
        Assert.Equal(2, await Handler().UnmatchAsync(Scope, new(doubtful.RecordingId, doubtful.Title, doubtful.Artist), default));
        Assert.Empty((await Handler().RecheckAsync(Scope, default)).Examples);
        await ListeningHistoryResolution.EnqueueAsync(factory, jobs, Scope, clock.UtcNow, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await Run()).Kind);
        await using var db = factory.CreateDbContext();
        Assert.All(await db.ListeningEvents.ToArrayAsync(), play => Assert.Null(play.CanonicalRecordingId));
        var counts = await db.ListeningHistoryImports.SingleAsync();
        Assert.Equal((0, 2), (counts.ResolvedRows, counts.UnresolvedRows));
    }

    [Fact]
    public async Task UnmatchedSong_IsRecordedAndRetriedOnlyAfterOneWeek()
    {
        await Add("Missing");
        await ListeningHistoryResolution.EnqueueAsync(factory, jobs, Scope, clock.UtcNow, default);
        await Run();
        gateway.Invocations.Clear();
        clock.UtcNow += TimeSpan.FromDays(6);
        await Handler().RecoverAsync(default);
        await using (var db = factory.CreateDbContext())
        {
            var receipt = Assert.Single(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "history-resolution").ToArrayAsync());
            using var payload = JsonDocument.Parse(receipt.PayloadJson);
            Assert.Equal(2, payload.RootElement.GetProperty("version").GetInt32());
            Assert.Single(await db.Jobs.Where(item => item.Type == ListeningHistoryResolution.JobTypeName).ToArrayAsync());
        }
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.Never);
        await jobs.EnqueueAsync(new DurableJobEnqueueRequest<ListeningHistoryResolutionPayload>(
            ListeningHistoryResolution.JobTypeName, "receipt-recheck", new(Scope), owner));
        await Run();
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.Never);
        clock.UtcNow += TimeSpan.FromDays(1);
        await Handler().RecoverAsync(default);
        await Run();
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.AtLeastOnce);
    }

    [Fact]
    public async Task OldFormatReceipt_IsIgnoredAndSongRetried()
    {
        await Add("Missing");
        await using (var db = factory.CreateDbContext())
        {
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = owner,
                Protocol = Scope.Protocol,
                BackendInstanceId = Scope.BackendInstanceId,
                BackendPrincipalId = "listener",
                ProviderId = "allstarr",
                ResourceKind = "history-resolution",
                ExternalIdHash = ListeningHistoryImportService.Hash(
                    FuzzyMatcher.NormalizeTitleForMatching("Missing", "Artist") + ":" + FuzzyMatcher.NormalizeForMatching("Artist")),
                SnapshotVersion = 1,
                RetrievedAt = clock.UtcNow,
                PayloadJson = "{}",
                PayloadSha256 = ListeningHistoryImportService.Hash("{}")
            });
            await db.SaveChangesAsync();
        }

        await Handler().RecoverAsync(default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await Run()).Kind);

        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.AtLeastOnce);
        await using var read = factory.CreateDbContext();
        Assert.Equal(2, await read.ExternalMetadataSnapshots.CountAsync());
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("transport")]
    [InlineData("rate-limit")]
    public async Task InterruptedProviderSearch_DefersWithoutNegativeReceiptAndRetriesNextRun(string failure)
    {
        await Add("Song");
        await Add("Song", source: "protocol");
        var search = gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(
            It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15));
        if (failure == "transport") search.ThrowsAsync(new HttpRequestException("Transport unavailable."));
        else search.ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Failure(new(
            failure == "rate-limit" ? ProviderErrorKind.RateLimited : ProviderErrorKind.TransientFailure,
            TimeSpan.FromMinutes(5))));
        await Handler().RecoverAsync(default);
        var result = await Run();
        Assert.Equal(DurableJobCompletionKind.Deferred, result.Kind);
        Assert.True(result.RetryDelay >= TimeSpan.FromMinutes(1));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "history-resolution").ToArrayAsync());
            Assert.All(await db.ListeningEvents.ToArrayAsync(), item =>
            {
                Assert.Null(item.CanonicalRecordingId);
                Assert.Equal(0, item.Revision);
            });
            using var payload = JsonDocument.Parse((await db.Jobs.SingleAsync()).PayloadJson);
            Assert.Equal(0, payload.RootElement.GetProperty("Cursor").GetInt32());
        }
        gateway.Invocations.Clear();
        search.ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        clock.UtcNow += TimeSpan.FromMinutes(6);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await Run()).Kind);
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(
            It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.AtLeastOnce);
        await using var read = factory.CreateDbContext();
        Assert.Single(await read.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "history-resolution").ToArrayAsync());
        Assert.Equal(0, (await read.ListeningEvents.SingleAsync(item => item.SourceKind == "protocol")).Revision);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unavailable")]
    [InlineData("interrupted")]
    public async Task ProviderSearch_FollowsListenerStreamingPriorityAndStopsAtFirstConfidentMatch(string firstResult)
    {
        await Add("Song");
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["deezer", "qobuz", "tidal"]);
        matchingPolicies.Setup(item => item.ResolveForUserAsync(owner, It.IsAny<CancellationToken>())).ReturnsAsync(new EffectiveProviderPolicySnapshot(
            ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty.Add(ProviderCapabilityKind.Streaming, ["qobuz", "deezer", "tidal"]),
            ImmutableHashSet.Create("spotify"), "Lossless", .07));
        var searched = new List<string>();
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(
                It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(), 15))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string query, int limit) =>
            {
                searched.Add(provider);
                if (provider == "qobuz" && firstResult == "interrupted") throw new OperationCanceledException();
                if (provider == "qobuz" && firstResult == "unavailable")
                    return ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.TransientFailure));
                return ProviderOutcome<IReadOnlyList<Song>>.Success(provider == "deezer"
                    ? [new Song { ExternalProvider = provider, ExternalId = "found", Title = "Song", Artist = "Artist", Album = "Album", Duration = 180 }]
                    : []);
            });
        await Handler().RecoverAsync(default);
        await Run();
        Assert.Equal(new[] { "qobuz", "deezer" }, searched.Distinct());
        Assert.Equal(1, searched.Count(item => item == "deezer"));
        gateway.Verify(item => item.SearchAutomaticSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 15), Times.Never);
    }

    [Fact]
    public async Task ProviderTrackReadFailure_DefersWithoutNegativeReceipt()
    {
        await Add("Song");
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([
                new Song { ExternalProvider = "deezer", ExternalId = "found", Title = "Song", Artist = "Artist", Album = "Album", Duration = 180 }]));
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "found"))
            .ThrowsAsync(new HttpRequestException("Transport unavailable."));
        await Handler().RecoverAsync(default);
        Assert.Equal(DurableJobCompletionKind.Deferred, (await Run()).Kind);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "history-resolution").ToArrayAsync());
        Assert.Null((await db.ListeningEvents.SingleAsync()).CanonicalRecordingId);
    }

    [Fact]
    public async Task ContinuousRunSavesEverySongAndKeepsMostPlayedFirst()
    {
        for (var index = 0; index < 101; index++) await Add("Missing " + index, index == 100 ? 3 : 1);
        await ListeningHistoryResolution.EnqueueAsync(factory, jobs, Scope, clock.UtcNow, default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await Run()).Kind);
        await using (var db = factory.CreateDbContext())
        {
            var job = await db.Jobs.SingleAsync();
            Assert.Equal(101, JsonDocument.Parse(job.PayloadJson).RootElement.GetProperty("Cursor").GetInt32());
        }
        Assert.Contains("Missing 100", gateway.Invocations.First(item => item.Method.Name == "SearchAutomaticProviderSongsAsync").Arguments[2].ToString());
        gateway.Invocations.Clear();
        await Handler().RecoverAsync(default);
        Assert.DoesNotContain(gateway.Invocations, item => item.Method.Name == "SearchAutomaticProviderSongsAsync");
    }

    [Fact]
    public async Task StartupBackfill_QueuesCurrentListenersWithUnresolvedPlaysOnce()
    {
        await Add("Missing");
        await using (var db = factory.CreateDbContext())
        {
            foreach (var kind in new[] { "live", "resolved", "wrong-backend", "disabled", "empty" })
            {
                var user = new UserRecord
                {
                    Id = Guid.NewGuid(),
                    BackendType = Scope.Protocol,
                    BackendInstanceId = Scope.BackendInstanceId,
                    BackendPrincipalId = kind,
                    Enabled = kind != "disabled"
                };
                db.Users.Add(user);
                if (kind == "empty") continue;
                Guid? recording = null;
                if (kind == "resolved")
                {
                    recording = Guid.NewGuid();
                    db.CanonicalRecordings.Add(new() { Id = recording.Value, CreatedByUserId = user.Id });
                }
                db.ListeningEvents.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = user.Id,
                    Protocol = Scope.Protocol,
                    BackendInstanceId = kind == "wrong-backend" ? "other" : Scope.BackendInstanceId,
                    SourceKind = kind == "live" ? "protocol" : "import",
                    CanonicalRecordingId = recording,
                    State = ListeningEventState.Completed,
                    Title = "Song",
                    Artist = "Artist",
                    TrackReference = "history:song",
                    OccurrenceKey = Guid.NewGuid().ToString()
                });
            }
            await db.SaveChangesAsync();
        }
        await Handler().RecoverAsync(default);
        await Handler().RecoverAsync(default);
        await using var read = factory.CreateDbContext();
        var queued = await read.Jobs.ToArrayAsync();
        Assert.Equal(3, queued.Length);
        Assert.Contains(queued, job => job.OwnerUserId == owner);
        Assert.All(queued, job =>
        {
            Assert.Equal(ListeningHistoryResolution.JobTypeName, job.Type);
            Assert.Equal(-100, job.Priority);
        });
    }

    [Fact]
    public async Task ProviderFailureDisablesBrokenRouteWithoutNegativeReceipt()
    {
        await Add("First");
        await Add("Second");
        await Add("Third");
        await Add("Fourth");
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.TransientFailure)));
        await Handler().RecoverAsync(default);
        Assert.Equal(DurableJobCompletionKind.Deferred, (await Run()).Kind);
        var firstQuery = gateway.Invocations.First(item => item.Method.Name == nameof(IProtocolProviderGateway.SearchAutomaticProviderSongsAsync)).Arguments[2];
        gateway.Invocations.Clear();
        clock.UtcNow += TimeSpan.FromMinutes(2);
        Assert.Equal(DurableJobCompletionKind.Deferred, (await Run()).Kind);
        var nextQuery = gateway.Invocations.First(item => item.Method.Name == nameof(IProtocolProviderGateway.SearchAutomaticProviderSongsAsync)).Arguments[2];
        Assert.Equal(firstQuery, nextQuery);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "history-resolution").ToArrayAsync());
    }

    [Fact]
    public async Task ProviderOutageNeverUsesUpSongRetries()
    {
        await Add("Broken");
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.TransientFailure)));
        await Handler().RecoverAsync(default);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.Equal(DurableJobCompletionKind.Deferred, (await Run()).Kind);
            clock.UtcNow += TimeSpan.FromMinutes(2);
        }
        await using var read = factory.CreateDbContext();
        Assert.Empty(await read.ExternalMetadataSnapshots.Where(item => item.ResourceKind.StartsWith("history-resolution")).ToArrayAsync());
        Assert.Null((await read.ListeningEvents.SingleAsync()).CanonicalRecordingId);
    }

    [Fact]
    public async Task ResolvedHistory_QueuesTagsAndFeedsUsuallyAfterCollection()
    {
        var track = await Library("Song");
        const string mbid = "31e68c1d-31f9-432c-a3a4-13aef4a53833";
        await using (var db = factory.CreateDbContext())
        {
            db.RecordingIdentifiers.Add(new()
            {
                Id = Guid.NewGuid(),
                RecordingId = track.CanonicalRecordingId!.Value,
                Kind = RecordingIdentifierKinds.MusicBrainz,
                Value = mbid
            });
            await db.SaveChangesAsync();
        }
        await Add("Song");
        var tags = new SharedTagStore(factory, clock);
        var taste = new TasteService(factory, tags, clock);
        await tags.SaveAsync(SharedTagStore.RecordingKey(track.CanonicalRecordingId!.Value), [], [], true, default, capturedAt: clock.UtcNow);
        Assert.Empty((await taste.GetAsync(owner)).Usually.Tags);
        await Handler().RecoverAsync(default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await Run(collectTags: true)).Kind);
        var claim = Assert.IsType<DurableJobClaim>(await jobs.ClaimNextAsync("history-tags", [SharedTagQueue.JobType]));
        var catalog = new Mock<allstarr.Services.MusicBrainz.IMusicBrainzCatalogClient>(MockBehavior.Strict);
        catalog.Setup(item => item.LookupByMbidAsync(mbid, It.IsAny<CancellationToken>())).ReturnsAsync(
            new allstarr.Services.MusicBrainz.MusicBrainzRecording { Id = mbid, Genres = [new() { Name = "Pop", Count = 1 }] });
        var settings = new Mock<Microsoft.Extensions.Options.IOptionsMonitor<allstarr.Models.Settings.ScrobblingSettings>>();
        settings.SetupGet(item => item.CurrentValue).Returns(new allstarr.Models.Settings.ScrobblingSettings());
        await using (var db = factory.CreateDbContext())
        {
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                Protocol = Scope.Protocol,
                BackendInstanceId = Scope.BackendInstanceId,
                BackendPrincipalId = "listener",
                ProviderId = "allstarr",
                ResourceKind = "personal-mixes",
                ExternalIdHash = ListeningHistoryImportService.Hash("mixes"),
                SnapshotVersion = 1,
                RetrievedAt = clock.UtcNow,
                PayloadJson = "{}",
                PayloadSha256 = ListeningHistoryImportService.Hash("{}")
            });
            await db.SaveChangesAsync();
        }
        var handler = new SharedTagJobHandler(factory, tags, new(catalog.Object, Mock.Of<IHttpClientFactory>(MockBehavior.Strict), settings.Object, clock), clock,
            new SharedTagQueue(factory, jobs, clock));
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await handler.ExecuteAsync(new(claim, services), default)).Kind);
        // The song's first tags have the mixes made again; looking at it again later, as after every play, doesn't.
        clock.UtcNow += TimeSpan.FromMinutes(15);
        var rebuild = Assert.IsType<DurableJobClaim>(await jobs.ClaimNextAsync("mixes", [allstarr.Core.Music.PersonalMixService.JobType]));
        await jobs.CompleteAsync(rebuild, DurableJobCompletion.Success());
        clock.UtcNow += TimeSpan.FromMinutes(15);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await handler.ExecuteAsync(new(claim, services), default)).Kind);
        await using (var db = factory.CreateDbContext())
            Assert.Single(await db.Jobs.Where(item => item.Type == allstarr.Core.Music.PersonalMixService.JobType).ToArrayAsync());
        clock.UtcNow -= TimeSpan.FromMinutes(30);
        catalog.Verify(item => item.LookupByMbidAsync(mbid, It.IsAny<CancellationToken>()), Times.Once);
        var profile = await taste.GetAsync(owner);
        Assert.Equal("pop", Assert.Single(profile.Usually.Tags).Name);
        Assert.Empty(profile.Lately.Tags);
        Assert.Equal(TasteService.Decay(1, TimeSpan.FromDays(1), TasteService.ImportedHistoryHalfLife), profile.Usually.Tags[0].Value, 6);
    }

    [Fact]
    public async Task InaccessibleLibrarySong_IsNotUsedForResolution()
    {
        await Library("Song", "private");
        await Add("Song");
        await Handler().RecoverAsync(default);
        await Run();
        await using var db = factory.CreateDbContext();
        Assert.Null((await db.ListeningEvents.SingleAsync()).LibraryTrackId);
        Assert.Null((await db.ListeningEvents.SingleAsync()).CanonicalRecordingId);
    }

    [Fact]
    public async Task UnavailableLibraryAccess_DefersWithoutProviderWorkOrNegativeReceipt()
    {
        await Library("Song");
        await Add("Song");
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendLibraryAccess.Unavailable);
        await Handler().RecoverAsync(default);
        Assert.Equal(DurableJobCompletionKind.Deferred, (await Run()).Kind);
        await using var db = factory.CreateDbContext();
        Assert.Null((await db.ListeningEvents.SingleAsync()).CanonicalRecordingId);
        Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "history-resolution").ToArrayAsync());
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15), Times.Never);
    }

    [Fact]
    public async Task LibraryWithoutCanonicalRecording_UsesExistingIdentityCreationAndKeepsOneRecording()
    {
        var track = await Library("Song");
        await using (var db = factory.CreateDbContext())
        {
            (await db.LibraryTracks.SingleAsync()).CanonicalRecordingId = null;
            await db.SaveChangesAsync();
        }
        var storage = new DurableStorageState(database.StorageOptions);
        storage.Set(DurableStorageReadiness.Ready, "fixture");
        var real = new TrackIdentityService(factory, storage, clock);
        identities.Setup(item => item.CreateRecordingAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderActorContext actor, string correlation, string? isrc, string? mbid, CancellationToken token) =>
                real.CreateRecordingAsync(actor, correlation, isrc, mbid, token));
        await Add("Song", providerReference: "spotify:track:1111111111111111111111");
        await Handler().RecoverAsync(default);
        await Run();
        await Add("Song", providerReference: "spotify:track:2222222222222222222222");
        await Handler().RecoverAsync(default);
        await Run();
        await using var read = factory.CreateDbContext();
        var plays = await read.ListeningEvents.ToArrayAsync();
        Assert.All(plays, item => Assert.Equal(track.Id, item.LibraryTrackId));
        Assert.NotNull(plays[0].CanonicalRecordingId);
        Assert.Single(plays.Select(item => item.CanonicalRecordingId).Distinct());
    }

    public async Task DisposeAsync() { services.Dispose(); await database.DisposeAsync(); }
    private sealed class Clock : IPlatformClock { public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.Parse("2026-10-29T12:00:00Z"); }
    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
