using System.Net;
using allstarr.Core.ClientApi;
using System.Collections.Immutable;
using allstarr.Core.Settings;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Models.Settings;
using Microsoft.Extensions.DependencyInjection;
using Moq.Protected;
using allstarr.Core.Identity;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryIndexServiceTests : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private LibraryIndexService _service = null!;
    private Guid _userA;
    private Guid _userB;
    private FakeClock _clock = null!;
    private TrackIdentityService _identities = null!;
    private readonly Mock<IBackendLibraryAccessResolver> _libraryAccess = new(MockBehavior.Strict);

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        var options = new StorageOptions
        {
            DataDirectory = _database.StorageOptions.DataDirectory,
            DatabaseFileName = _database.StorageOptions.DatabaseFileName
        };
        _factory = new TestDbContextFactory(_database.Options);
        var now = new DateTimeOffset(2026, 7, 12, 2, 0, 0, TimeSpan.Zero);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            _userA = Guid.CreateVersion7();
            _userB = Guid.CreateVersion7();
            db.Users.AddRange(User(_userA, "A", now), User(_userB, "B", now));
            await db.SaveChangesAsync();
        }

        var state = new DurableStorageState(options);
        state.Set(DurableStorageReadiness.Ready, "fixture");
        _clock = new FakeClock(now);
        _identities = new TrackIdentityService(_factory, state, _clock);
        _libraryAccess.Setup(service => service.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext context, CancellationToken _) =>
                new BackendLibraryAccess(true, context.Principal!.UserId == _userA ? ["music"] : []));
        _service = new LibraryIndexService(_factory, state, _clock, _identities, _libraryAccess.Object);
    }

    [Fact]
    public async Task LibraryIndex_LyricsNotificationsFollowMeaningfulTrackChanges()
    {
        var state = new DurableStorageState(_database.StorageOptions);
        state.Set(DurableStorageReadiness.Ready, "fixture");
        var changes = new LyricsSearchChanges();
        var service = new LibraryIndexService(_factory, state, _clock, _identities, _libraryAccess.Object, lyricsChanges: changes);
        var context = Context(_userA, "principal-a");
        var first = await service.UpsertAsync(context, Input());
        Assert.True(changes.Reader.TryRead(out var created));
        Assert.Equal(first.Id, created!.LibraryTrackId);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await service.UpsertAsync(context, Input());
        Assert.False(changes.Reader.TryRead(out _));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await service.UpsertAsync(context, Input() with { SourceModifiedAt = Input().SourceModifiedAt.AddMinutes(2) });
        Assert.True(changes.Reader.TryRead(out var changed));
        Assert.Equal(first.Id, changed!.LibraryTrackId);
        Assert.False(changes.Reader.TryRead(out _));
    }

    [Fact]
    public async Task IndexingSongsWritesNoActivityEventPerSong()
    {
        var context = Context(_userA, "principal-a");
        // A new song with an ISRC creates its recording too; a changed one is updated.
        await _service.UpsertAsync(context, Input() with { MusicBrainzRecordingId = "16ba7915-2acf-42b2-8c87-ed67090dca91" });
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _service.UpsertAsync(context, Input() with
        {
            MusicBrainzRecordingId = "16ba7915-2acf-42b2-8c87-ed67090dca91",
            SourceModifiedAt = Input().SourceModifiedAt.AddMinutes(2)
        });

        await using var db = await _factory.CreateDbContextAsync();
        Assert.NotNull((await db.LibraryTracks.SingleAsync()).CanonicalRecordingId);
        // The scan's summary event says how many songs were indexed; one event per song buried everything else.
        Assert.Empty(await db.AuditEvents.Where(item => item.Category == "library-index" || item.Category == "track-identity").ToArrayAsync());
    }

    [Fact]
    public async Task RuleFactsAreStoredWithoutMarkingTheSongChanged()
    {
        var context = Context(_userA, "principal-a");
        var first = await _service.UpsertAsync(context, Input());
        await using var db = await _factory.CreateDbContextAsync();
        var stored = await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id);
        Assert.Equal(Input().SourceModifiedAt, stored.AddedAt);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        var added = Input().SourceModifiedAt.AddDays(-3);

        await _service.UpsertAsync(context, Input() with { Genres = ["Rock", " rock ", "Post-punk; Goth"], Year = 1979, AddedAt = added });

        var updated = await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id);
        Assert.Equal("Rock; Post-punk, Goth", updated.Genres);
        Assert.Equal((1979, added), (updated.Year, updated.AddedAt));
        Assert.Equal(stored.UpdatedAt, updated.UpdatedAt);
        await _service.UpsertAsync(context, Input());
        Assert.Equal("Rock; Post-punk, Goth", (await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id)).Genres);
    }

    [Fact]
    public async Task WhetherASongHasLyricsIsStoredWithoutMarkingItChanged()
    {
        var context = Context(_userA, "principal-a");
        var first = await _service.UpsertAsync(context, Input());
        await using var db = await _factory.CreateDbContextAsync();
        var stored = await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id);
        Assert.Null(stored.HasLyrics);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        await _service.UpsertAsync(context, Input() with { HasLyrics = false });

        var updated = await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id);
        Assert.False(updated.HasLyrics);
        Assert.Equal(stored.UpdatedAt, updated.UpdatedAt);
        // A scan that doesn't say keeps what an earlier one read.
        await _service.UpsertAsync(context, Input());
        Assert.False((await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id)).HasLyrics);
        await _service.UpsertAsync(context, Input() with { HasLyrics = true });
        Assert.True((await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == first.Id)).HasLyrics);
    }

    [Fact]
    public async Task ExactNativeReadUsesTheCurrentLibraryAndUserBoundaryWithoutWriting()
    {
        var viewer = Context(_userA, "principal-a");
        var indexed = await _service.UpsertAsync(viewer, Input() with
        { ProviderTrackIds = new Dictionary<string, string> { ["spotify"] = "exact-source" } });
        await using var db = await _factory.CreateDbContextAsync();
        var before = await db.AuditEvents.CountAsync();
        var found = await _service.FindByBackendItemAsync(viewer, "local-item");
        Assert.Equal(indexed.Id, found?.Id);
        Assert.Equal("exact-source", found?.ProviderTrackIds["spotify"]);
        Assert.Null(await _service.FindByBackendItemAsync(viewer, "other-item"));
        Assert.Null(await _service.FindByBackendItemAsync(Context(_userB, "principal-b"), "local-item"));
        Assert.Null(await _service.FindByBackendItemAsync(UnlinkedContext(), "local-item"));
        _libraryAccess.Setup(item => item.ResolveAsync(viewer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, []));
        Assert.Null(await _service.FindByBackendItemAsync(viewer, "local-item"));
        Assert.Equal(before, await db.AuditEvents.CountAsync());
    }

    [Fact]
    public async Task ExactNativeReadRejectsDisabledUsersAndConflictingIndexedIdentities()
    {
        var viewer = Context(_userA, "principal-a");
        await _service.UpsertAsync(viewer, Input() with
        { ProviderTrackIds = new Dictionary<string, string> { ["spotify"] = "first-source" } });
        await using var db = await _factory.CreateDbContextAsync();
        var original = await db.LibraryTracks.SingleAsync();
        db.LibraryTracks.Add(new LibraryTrackRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _userB,
            BackendLibraryId = original.BackendLibraryId,
            BackendInstanceId = original.BackendInstanceId,
            BackendItemId = original.BackendItemId,
            Protocol = original.Protocol,
            FilePath = original.FilePath,
            Title = original.Title,
            Artist = original.Artist,
            ProviderIdsJson = "{\"spotify\":\"conflicting-source\"}",
            SourceModifiedAt = original.SourceModifiedAt,
            IndexedAt = original.IndexedAt,
            UpdatedAt = original.UpdatedAt
        });
        await db.SaveChangesAsync();
        Assert.Null(await _service.FindByBackendItemAsync(viewer, "local-item"));
        db.LibraryTracks.Remove(await db.LibraryTracks.SingleAsync(item => item.OwnerUserId == _userB));
        (await db.Users.SingleAsync(item => item.Id == _userA)).Enabled = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.FindByBackendItemAsync(viewer, "local-item"));
    }

    [Fact]
    public async Task ExactNativeReadObservesCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.FindByBackendItemAsync(Context(_userA, "principal-a"), "local-item", cancellation.Token));
    }

    [Fact]
    public async Task KnownNativeLookupFailureLeavesExternalPlaybackAvailable()
    {
        var viewer = Context(_userA, "principal-a");
        var recording = await _identities.CreateRecordingAsync(viewer.RequireActor(), "lookup",
            "USRC17607839", null, publicId: "ext-deezer-song-source");
        _libraryAccess.Setup(item => item.ResolveAsync(viewer, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Backend unavailable"));

        Assert.Null(await _service.ResolveKnownTrackAsync(viewer, recording.Recording.PublicId));
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer,
            [new(recording.Recording.PublicId, recording.Recording.Id, "USRC17607839", "deezer", "source")]));
    }

    [Fact]
    public async Task UnchangedScanJob_WritesOnlyOneCompletionAudit()
    {
        var http = new Mock<HttpMessageHandler>();
        http.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/UserViews"
                    ? """{"Items":[{"Id":"music","CollectionType":"music"}]}"""
                    : """{"Items":[{"Id":"local-item","Name":"Song","Artists":["Artist"],"Path":"/music/song.flac","DateCreated":"2026-07-12T01:00:00Z","RunTimeTicks":2400000000}],"TotalRecordCount":1}""")
            });
        using var client = new HttpClient(http.Object);
        var scanner = new JellyfinLibraryCatalogScanner(client,
            new JellyfinSettings { Url = "https://backend.test", ApiKey = "test-key" }, _service, _clock);
        var handler = new LibraryIndexJobHandler(_factory, new BackendLibraryCatalogScannerResolver([scanner]), _clock);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new LibraryIndexJobPayload("music", "backend", "principal-a")));
        using var policy = JsonDocument.Parse("{}");
        async Task Scan()
        {
            var claim = new DurableJobClaim(Guid.CreateVersion7(), 1, "library.index",
                payload.RootElement.Clone(), _userA, null, null, policy.RootElement.Clone(),
                "unchanged-scan");
            Assert.Equal(DurableJobCompletionKind.Succeeded,
                (await handler.ExecuteAsync(new DurableJobExecutionContext(claim, services), default)).Kind);
        }

        await Scan();
        await using var db = await _factory.CreateDbContextAsync();
        var before = await db.AuditEvents.Select(item => item.Id).ToArrayAsync();
        _clock.UtcNow = _clock.UtcNow.AddMinutes(15);
        await Scan();

        var audit = Assert.Single(await db.AuditEvents.Where(item => !before.Contains(item.Id)).ToListAsync());
        Assert.Equal("library-index", audit.Category);
        Assert.Equal("scan.completed", audit.Action);
        using var details = JsonDocument.Parse(audit.DetailsJson);
        Assert.Equal("music", details.RootElement.GetProperty("BackendLibraryId").GetString());
        Assert.Equal(1, details.RootElement.GetProperty("Seen").GetInt32());
        Assert.Equal(1, await db.LibraryTracks.CountAsync());
    }

    [Fact]
    public async Task ScanJob_IndexesASongBeforeItsTagsAreReadAndTheNextScanFillsThemIn()
    {
        // A media server still reading tags lists the song by its file name with no artists.
        var listing = """{"Items":[{"Id":"local-item","Name":"01 Song","Artists":[],"Path":"/music/01 Song.flac","DateCreated":"2026-07-12T01:00:00Z"}],"TotalRecordCount":1}""";
        var http = new Mock<HttpMessageHandler>();
        http.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/UserViews"
                    ? """{"Items":[{"Id":"music","CollectionType":"music"}]}""" : listing)
            });
        using var client = new HttpClient(http.Object);
        var scanner = new JellyfinLibraryCatalogScanner(client,
            new JellyfinSettings { Url = "https://backend.test", ApiKey = "test-key" }, _service, _clock);
        var handler = new LibraryIndexJobHandler(_factory, new BackendLibraryCatalogScannerResolver([scanner]), _clock);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new LibraryIndexJobPayload("music", "backend", "principal-a")));
        using var policy = JsonDocument.Parse("{}");
        async Task Scan()
        {
            var claim = new DurableJobClaim(Guid.CreateVersion7(), 1, "library.index",
                payload.RootElement.Clone(), _userA, null, null, policy.RootElement.Clone(), "untagged-scan");
            Assert.Equal(DurableJobCompletionKind.Succeeded,
                (await handler.ExecuteAsync(new DurableJobExecutionContext(claim, services), default)).Kind);
        }

        await Scan();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var waiting = await db.LibraryTracks.AsNoTracking().SingleAsync();
            Assert.Equal("01 Song", waiting.Title);
            Assert.Equal(string.Empty, waiting.Artist);
            Assert.Equal("/music/01 Song.flac", waiting.FilePath);
            var scan = await db.AuditEvents.AsNoTracking().SingleAsync(item => item.Action == "scan.completed");
            using var details = JsonDocument.Parse(scan.DetailsJson);
            Assert.Equal(1, details.RootElement.GetProperty("Indexed").GetInt32());
            Assert.Equal(1, details.RootElement.GetProperty("IndexedWithoutArtist").GetInt32());
            Assert.Equal(0, details.RootElement.GetProperty("SkippedMalformed").GetInt32());
        }

        listing = """{"Items":[{"Id":"local-item","Name":"Song","Artists":["Artist"],"AlbumArtist":"Artist","Album":"Album","Path":"/music/01 Song.flac","DateCreated":"2026-07-12T01:00:00Z","RunTimeTicks":2400000000}],"TotalRecordCount":1}""";
        _clock.UtcNow = _clock.UtcNow.AddMinutes(15);
        await Scan();

        await using var after = await _factory.CreateDbContextAsync();
        var track = await after.LibraryTracks.AsNoTracking().SingleAsync();
        Assert.Equal("Song", track.Title);
        Assert.Equal("Artist", track.Artist);
        Assert.Equal(240_000, track.DurationMilliseconds);
    }

    [Fact]
    public async Task ASongWithoutAnArtistTagIsIndexedWithAnEmptyArtist()
    {
        var indexed = await _service.UpsertAsync(Context(_userA, "principal-a"), Input() with { Artist = string.Empty, AlbumArtist = null });

        Assert.Equal(string.Empty, indexed.Artist);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(string.Empty, (await db.LibraryTracks.AsNoTracking().SingleAsync()).Artist);
    }

    [Fact]
    public async Task ReindexingAnUnchangedSongDoesNotMarkItChanged()
    {
        var viewer = Context(_userA, "principal-a");
        await _service.UpsertAsync(viewer, Input());
        await using var db = await _factory.CreateDbContextAsync();
        var first = await db.LibraryTracks.AsNoTracking().SingleAsync();

        _clock.UtcNow = _clock.UtcNow.AddMinutes(30);
        await _service.UpsertAsync(viewer, Input());
        var repeated = await db.LibraryTracks.AsNoTracking().SingleAsync();

        Assert.Equal(first.UpdatedAt, repeated.UpdatedAt);
        Assert.Equal(_clock.UtcNow, repeated.IndexedAt);

        _clock.UtcNow = _clock.UtcNow.AddMinutes(30);
        await _service.UpsertAsync(viewer, Input() with { Title = "Renamed" });

        Assert.Equal(_clock.UtcNow, (await db.LibraryTracks.AsNoTracking().SingleAsync()).UpdatedAt);
    }

    [Theory]
    [InlineData(ProviderUseMode.ManualOnly)]
    [InlineData(ProviderUseMode.Off)]
    public async Task RestrictedProviderResultKeepsItsSourceInsteadOfSubstitutingAnOwnedRecording(ProviderUseMode mode)
    {
        var viewer = Context(_userA, "principal-a");
        await _service.UpsertAsync(viewer, Input());
        viewer = viewer with
        {
            Policy = new EffectiveProviderPolicySnapshot(
                ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "High", 0.07)
            {
                UserId = _userA,
                ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("deezer", mode)
            }
        };
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer,
            [new("ext-deezer-song-remote", null, "USRC17607839", "deezer", "remote")]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeLookupUsesTheBestScopedLibraryCopyWithoutReplacingAPersonalProviderPin(bool pinned)
    {
        var viewer = Context(_userA, "principal-a");
        var recording = await _identities.CreateRecordingAsync(viewer.RequireActor(), "lookup", null, null, publicId: "ext-deezer-song-source");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("source"))).ToLowerInvariant();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var snapshot = new ExternalMetadataSnapshotRecord
            {
                Id = Guid.NewGuid(),
                OwnerUserId = _userA,
                ProviderId = "deezer",
                ResourceKind = "track",
                Protocol = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal-a",
                ExternalIdHash = hash,
                PayloadSha256 = new string('a', 64),
                SnapshotVersion = 1,
                RetrievedAt = _clock.UtcNow,
                PayloadJson = """{"Title":"Song","Artist":"Artist","Album":"Album","DurationMilliseconds":240000}"""
            };
            db.ExternalMetadataSnapshots.Add(snapshot);
            for (var index = 0; index < 3; index++)
            {
                var canonical = Guid.NewGuid();
                db.CanonicalRecordings.Add(new CanonicalRecordingRecord { Id = canonical, CreatedByUserId = _userA });
                db.LibraryTracks.Add(new LibraryTrackRecord
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = _userA,
                    CanonicalRecordingId = canonical,
                    BackendInstanceId = "backend",
                    BackendLibraryId = "music",
                    Protocol = "jellyfin",
                    BackendItemId = $"copy-{index}",
                    FilePath = index == 0 ? "/music/0.mp3" : $"/music/{index}.flac",
                    Title = "Song",
                    Artist = "Artist",
                    Album = "Album",
                    DurationMilliseconds = 240_000,
                    SourceModifiedAt = _clock.UtcNow.AddDays(index)
                });
            }
            if (pinned) db.ManualTrackOverrides.Add(new ManualTrackOverrideRecord
            {
                Id = Guid.NewGuid(),
                OwnerUserId = _userA,
                ExternalSnapshotId = snapshot.Id,
                SourceProviderId = "deezer",
                SourceExternalIdHash = hash,
                Decision = ManualOverrideDecision.Pin,
                TargetProviderId = "deezer",
                TargetExternalId = "personal-choice",
                DecisionVersion = 1
            });
            await db.SaveChangesAsync();
        }
        LibraryRecordingLookup[] lookups = [new("ext-deezer-song-source", recording.Recording.Id, null, "deezer", "source")];
        await using var saved = await _factory.CreateDbContextAsync();
        var before = (await saved.AuditEvents.CountAsync(), await saved.TrackMatches.CountAsync(), await saved.Jobs.CountAsync());

        var matches = await _service.FindKnownRecordingTracksAsync(viewer, lookups);

        if (pinned) Assert.Empty(matches);
        else Assert.Equal("copy-2", Assert.Single(matches).Value);
        Assert.Equal(pinned ? null : "copy-2", await _service.ResolveKnownTrackAsync(viewer, "ext-deezer-song-source"));
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(Context(_userB, "principal-b"), lookups));
        Assert.Equal(before, (await saved.AuditEvents.CountAsync(), await saved.TrackMatches.CountAsync(), await saved.Jobs.CountAsync()));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            foreach (var copy in await db.LibraryTracks.ToArrayAsync()) copy.Isrc = "USAAA2600002";
            await db.SaveChangesAsync();
        }
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer, [lookups[0] with { Isrc = "USAAA2600001" }]));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            foreach (var copy in await db.LibraryTracks.ToArrayAsync()) copy.BackendLibraryId = "unavailable";
            await db.SaveChangesAsync();
        }
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer, lookups));
    }

    [Fact]
    public async Task KnownRecordingReads_UseOnlyProvenIdentityAndCurrentLibraryAccessWithoutWrites()
    {
        var viewer = Context(_userA, "principal-a");
        await _service.UpsertAsync(viewer, Input());
        var lookups = new LibraryRecordingLookup[]
        {
            new("ext-deezer-song-same", null, "USRC17607839", "deezer", "same"),
            new("ext-deezer-song-lookalike", null, null, "deezer", "lookalike")
        };
        await using var db = await _factory.CreateDbContextAsync();
        var before = (await db.CanonicalRecordings.CountAsync(), await db.ProviderTrackIdentities.CountAsync(),
            await db.AuditEvents.CountAsync(), await db.Jobs.CountAsync());
        var matches = await _service.FindKnownRecordingTracksAsync(viewer, lookups);
        Assert.Equal("local-item", Assert.Single(matches).Value);
        Assert.Equal("ext-deezer-song-same", Assert.Single(matches).Key);
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(Context(_userB, "principal-b"), lookups));
        _libraryAccess.Setup(item => item.ResolveAsync(viewer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendLibraryAccess.Unavailable);
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer, lookups));
        Assert.Equal(before, (await db.CanonicalRecordings.CountAsync(), await db.ProviderTrackIdentities.CountAsync(),
            await db.AuditEvents.CountAsync(), await db.Jobs.CountAsync()));
    }

    [Fact]
    public async Task NativeRecordingChoice_PreservesPersonalAuthorityOverHouseholdPins()
    {
        var viewer = Context(_userA, "principal-a");
        var track = await _service.UpsertAsync(viewer, Input());
        var sourceHash = CanonicalCatalogKeys.Hash("remote");
        await using var db = await _factory.CreateDbContextAsync();
        var accountId = Guid.CreateVersion7();
        var snapshotId = Guid.CreateVersion7();
        db.ProviderAccounts.Add(new ProviderAccountRecord
        {
            Id = accountId,
            ProviderId = "deezer",
            DisplayName = "Fixture",
            OwnerUserId = null,
            Enabled = true,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        });
        db.ExternalMetadataSnapshots.Add(new ExternalMetadataSnapshotRecord
        {
            Id = snapshotId,
            OwnerUserId = _userA,
            ProviderAccountId = accountId,
            ProviderId = "deezer",
            ResourceKind = "track",
            ExternalIdHash = sourceHash,
            SnapshotVersion = 1,
            ProviderRevision = "1",
            PayloadJson = "{}",
            PayloadSha256 = CanonicalCatalogKeys.Hash("{}"),
            BackendInstanceId = "backend",
            BackendPrincipalId = "principal-a",
            Protocol = "jellyfin",
            CorrelationId = "fixture",
            RetrievedAt = _clock.UtcNow
        });
        db.ManualTrackOverrides.Add(new ManualTrackOverrideRecord
        {
            Id = Guid.CreateVersion7(),
            ExternalSnapshotId = snapshotId,
            SourceProviderId = "deezer",
            SourceExternalIdHash = sourceHash,
            Decision = ManualOverrideDecision.Pin,
            LibraryTrackId = track.Id,
            Reason = "Fixture",
            DecisionVersion = 1,
            CreatedAt = _clock.UtcNow
        });
        await db.SaveChangesAsync();
        LibraryRecordingLookup[] lookups = [new("ext-deezer-song-remote", null, null, "deezer", "remote")];
        Assert.Equal("local-item", Assert.Single(await _service.FindKnownRecordingTracksAsync(viewer, lookups)).Value);
        db.ManualTrackOverrides.Add(new ManualTrackOverrideRecord
        {
            Id = Guid.CreateVersion7(),
            ExternalSnapshotId = snapshotId,
            OwnerUserId = _userA,
            SourceProviderId = "deezer",
            SourceExternalIdHash = sourceHash,
            Decision = ManualOverrideDecision.Reject,
            LibraryTrackId = track.Id,
            Reason = "Fixture",
            DecisionVersion = 1,
            CreatedAt = _clock.UtcNow
        });
        await db.SaveChangesAsync();
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer, lookups));
        var other = Context(_userB, "principal-b");
        _libraryAccess.Setup(item => item.ResolveAsync(other, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        Assert.Equal("local-item", Assert.Single(await _service.FindKnownRecordingTracksAsync(other, lookups)).Value);
    }

    [Fact]
    public async Task Upsert_IsScopedIdempotentAndReturnsMatchCandidatesWithoutMediaPayloads()
    {
        var context = Context(_userA, "principal-a");
        var input = Input() with
        {
            ProviderTrackIds = new Dictionary<string, string>
            {
                ["spotify"] = "spotify-track",
                ["deezer"] = "deezer-track"
            }
        };

        var created = await _service.UpsertAsync(context, input);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(15);
        var updated = await _service.UpsertAsync(context, input with { Title = "Updated title" });
        var listed = await _service.ListAsync(context, "music");
        var candidates = await _service.GetMatchCandidatesAsync(context, "music");

        Assert.Equal(created.Id, updated.Id);
        Assert.Equal(_clock.UtcNow, updated.IndexedAt);
        var item = Assert.Single(listed);
        Assert.Equal("Updated title", item.Title);
        Assert.Equal("/media/music/artist/song.flac", item.FilePath);
        Assert.Equal("deezer-track", item.ProviderTrackIds["deezer"]);
        Assert.Equal("jellyfin", item.DurationProvenance);
        Assert.Equal(input.DurationRetrievedAt, item.DurationRetrievedAt);
        var candidate = Assert.Single(candidates);
        Assert.Equal("local-item", candidate.BackendItemId);
        Assert.Equal(240_000, candidate.DurationMilliseconds);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.LibraryTracks.ToListAsync());
        // Indexing a song is logged, not recorded as Activity; the scan's summary stands for it.
        Assert.Equal(0, await db.AuditEvents.CountAsync());
        Assert.DoesNotContain(
            db.Model.FindEntityType(typeof(LibraryTrackRecord))!.GetProperties(),
            property => property.ClrType == typeof(byte[]));
    }

    [Fact]
    public async Task IndexReads_RequireBackendLibraryAccessAndLinkedIdentity()
    {
        await _service.UpsertAsync(Context(_userA, "principal-a"), Input());

        Assert.Empty(await _service.ListAsync(Context(_userB, "principal-b"), "music"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.UpsertAsync(Context(_userA, "forged-principal"), Input()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.ListAsync(UnlinkedContext(), "music"));
    }

    [Fact]
    public async Task IndexReads_UseBackendAccessInsteadOfIndexProvenanceAndFailClosed()
    {
        var indexed = await _service.UpsertAsync(Context(_userA, "principal-a"), Input());
        var viewer = Context(_userB, "principal-b");
        _libraryAccess.Setup(service => service.ResolveAsync(viewer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        Assert.Equal(indexed.Id, Assert.Single(await _service.ListAsync(viewer, "music")).Id);

        _libraryAccess.Setup(service => service.ResolveAsync(viewer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendLibraryAccess.Unavailable);
        Assert.Empty(await _service.ListAsync(viewer, "music"));
        Assert.Empty(await _service.GetMatchCandidatesAsync(viewer, "music"));
    }

    [Fact]
    public async Task CanonicalTrack_ProjectsOneBackendAliasAcrossAuthorizedUsers()
    {
        var canonicalId = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new CanonicalRecordingRecord
            {
                Id = canonicalId,
                CreatedByUserId = _userA,
                Title = "Song",
                IsProvisional = true,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var input = Input() with
        {
            CanonicalRecordingId = canonicalId,
            AcceptedDecisionVersion = 1
        };
        await _service.UpsertAsync(Context(_userA, "principal-a"), input);
        _libraryAccess.Setup(service => service.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        await _service.UpsertAsync(Context(_userB, "principal-b"), input);
        var rescanned = await _service.UpsertAsync(Context(_userA, "principal-a"), Input() with
        {
            MusicBrainzRecordingId = "16ba7915-2acf-42b2-8c87-ed67090dca91"
        });
        Assert.Equal(canonicalId, rescanned.CanonicalRecordingId);

        await using var verification = await _factory.CreateDbContextAsync();
        Assert.Single(await verification.LibraryTracks.ToListAsync());
        Assert.Empty(await verification.RecordingIdentifiers.ToListAsync());
        Assert.All(await verification.LibraryTracks.ToListAsync(), track => Assert.Equal(1, track.AcceptedDecisionVersion));
        Assert.True((await verification.CanonicalRecordings.FindAsync(canonicalId))!.IsProvisional);
    }

    [Fact]
    public async Task LostAssignment_IsNotRecoveredWithoutExactSignals()
    {
        var context = Context(_userA, "principal-a");
        var canonical = await _identities.CreateRecordingAsync(context.RequireActor(), "existing-native");
        var indexed = await _service.UpsertAsync(context, Input() with { CanonicalRecordingId = canonical.Recording.Id });
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var track = await db.LibraryTracks.FindAsync(indexed.Id);
            track!.CanonicalRecordingId = null;
            await db.SaveChangesAsync();
        }

        var rescanned = await _service.UpsertAsync(context, Input());
        Assert.Null(rescanned.CanonicalRecordingId);
        await using var verification = await _factory.CreateDbContextAsync();
        Assert.Single(await verification.CanonicalRecordings.ToListAsync());
        Assert.Empty(await verification.RecordingIdentifiers.ToListAsync());
    }

    [Fact]
    public async Task NativeRecording_EnrichesProviderIdentityWithoutChangingNativeMetadata()
    {
        const string mbid = "16ba7915-2acf-42b2-8c87-ed67090dca91";
        var context = Context(_userA, "principal-a");
        var original = await _identities.CreateRecordingAsync(context.RequireActor(), "provider-first", Input().Isrc);

        var indexed = await _service.UpsertAsync(context, Input() with { MusicBrainzRecordingId = mbid });
        var rescanned = await _service.UpsertAsync(context, Input() with { MusicBrainzRecordingId = mbid });
        Assert.Equal(original.Recording.Id, indexed.CanonicalRecordingId);
        Assert.Equal(indexed.CanonicalRecordingId, rescanned.CanonicalRecordingId);
        Assert.Equal(Input().BackendItemId, indexed.BackendItemId);
        Assert.Equal(Input().Title, indexed.Title);
        Assert.Equal(Input().FilePath, indexed.FilePath);
        await using var db = await _factory.CreateDbContextAsync();
        var canonical = Assert.Single(await db.CanonicalRecordings.Include(item => item.Identifiers).ToListAsync());
        Assert.Equal(mbid, canonical.Identifiers.Single(item => item.Kind == RecordingIdentifierKinds.MusicBrainz).Value);
        Assert.False(canonical.IsProvisional);
        Assert.Equal(2, await db.RecordingIdentifiers.CountAsync());
        Assert.All(await db.RecordingIdentifiers.ToListAsync(), item => Assert.Equal(canonical.Id, item.RecordingId));
        Assert.Empty(await db.Jobs.ToListAsync());
    }

    [Fact]
    public async Task NativeRecording_ConflictingSignalsRemainIndexedWithoutMergingOrQueuing()
    {
        var context = Context(_userA, "principal-a");
        var first = await _identities.CreateRecordingAsync(context.RequireActor(), "isrc-first", Input().Isrc);
        var secondId = Guid.CreateVersion7();
        const string mbid = "16ba7915-2acf-42b2-8c87-ed67090dca91";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new CanonicalRecordingRecord
            {
                Id = secondId,
                CreatedByUserId = _userA,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow,
                Identifiers =
                [
                    new RecordingIdentifierRecord
                    {
                        Id = Guid.CreateVersion7(),
                        RecordingId = secondId,
                        Kind = RecordingIdentifierKinds.MusicBrainz,
                        Value = mbid,
                        Source = "fixture",
                        CreatedAt = _clock.UtcNow
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var indexed = await _service.UpsertAsync(context, Input() with { MusicBrainzRecordingId = mbid });
        Assert.Null(indexed.CanonicalRecordingId);
        Assert.Equal(mbid, indexed.MusicBrainzRecordingId);
        Assert.Single(await _service.GetMatchCandidatesAsync(context, "music"));
        await using var verification = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await verification.CanonicalRecordings.CountAsync());
        Assert.False(await verification.RecordingIdentifiers.AnyAsync(item =>
            item.RecordingId == first.Recording.Id && item.Kind == RecordingIdentifierKinds.MusicBrainz));
        // The deferred enrichment is logged at Debug; it is no longer an Activity event per song.
        Assert.False(await verification.AuditEvents.AnyAsync(item => item.Category == "library-index"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-mbid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task NativeRecording_WithoutValidMbidStillIndexes(string? mbid)
    {
        var indexed = await _service.UpsertAsync(Context(_userA, "principal-a"),
            Input() with { MusicBrainzRecordingId = mbid });
        Assert.Null(indexed.CanonicalRecordingId);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.CanonicalRecordings.ToListAsync());
        Assert.Single(await db.LibraryTracks.ToListAsync());
    }

    [Fact]
    public async Task IndexRejectsSignedUrlsAndSecretLikeProviderIds()
    {
        var context = Context(_userA, "principal-a");

        await Assert.ThrowsAsync<ArgumentException>(() => _service.UpsertAsync(
            context,
            Input() with { CoverArtReference = "https://signed.example/art?token=secret" }));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.UpsertAsync(
            context,
            Input() with
            {
                ProviderTrackIds = new Dictionary<string, string>
                {
                    ["spotify"] = "track?token=secret"
                }
            }));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.UpsertAsync(
            context,
            Input() with { DurationMilliseconds = null }));
        var unknown = await _service.UpsertAsync(
            context,
            Input() with
            {
                DurationMilliseconds = null,
                DurationProvenance = null,
                DurationRetrievedAt = null
            });
        Assert.Null(unknown.DurationMilliseconds);
        Assert.Null(unknown.DurationProvenance);
        Assert.Null(unknown.DurationRetrievedAt);
    }

    private ProtocolExecutionContext Context(Guid userId, string principalId) => new(
        ProtocolKind.Jellyfin,
        "backend",
        principalId,
        new AllstarrPrincipal(
            userId,
            "jellyfin",
            "backend",
            principalId,
            principalId,
            IsAdministrator: false),
        "correlation",
        DateTimeOffset.UtcNow.AddMinutes(1),
        CancellationToken.None);

    private ProtocolExecutionContext UnlinkedContext() => new(
        ProtocolKind.Jellyfin,
        "backend",
        "unlinked",
        null,
        "correlation",
        DateTimeOffset.UtcNow.AddMinutes(1),
        CancellationToken.None);

    private LibraryTrackIndexInput Input() => new(
        "music",
        "local-item",
        "/media/music/artist/song.flac",
        "Song",
        "Artist",
        "Album",
        "Artist",
        240_000,
        "jellyfin",
        new DateTimeOffset(2026, 7, 12, 1, 0, 0, TimeSpan.Zero),
        "US-RC1-76-07839",
        null,
        null,
        null,
        null,
        null,
        null,
        "backend:art-1",
        new DateTimeOffset(2026, 7, 12, 1, 0, 0, TimeSpan.Zero));

    private UserRecord User(Guid id, string name, DateTimeOffset now) => new()
    {
        Id = id,
        DisplayName = name,
        Enabled = true,
        BackendType = "jellyfin",
        BackendInstanceId = "backend",
        BackendPrincipalId = "principal-" + name.ToLowerInvariant(),
        CreatedAt = now,
        UpdatedAt = now,
        LastSeenAt = now
    };

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private sealed class FakeClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class TestDbContextFactory(DbContextOptions<AllstarrDbContext> options)
        : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);

        public Task<AllstarrDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default) => Task.FromResult(new AllstarrDbContext(options));
    }
}
