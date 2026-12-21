using allstarr.Controllers;
using allstarr.Core.Intelligence;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Core.Capabilities;
using System.Collections.Immutable;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed class ListeningStatsTests : IAsyncLifetime
{
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private ListeningStatsService stats = null!;
    private readonly Clock clock = new() { UtcNow = DateTimeOffset.Parse("2026-10-28T16:00:00Z") };
    private readonly Guid owner = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        // Visits here wait for every read, so each sees the plays just added.
        stats = new(factory, clock) { FreshWait = TimeSpan.FromMinutes(1) };
        await using var db = factory.CreateDbContext();
        db.Users.Add(new()
        {
            Id = owner,
            BackendType = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = "listener",
            DisplayName = "Listener",
            Enabled = true,
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow,
            LastSeenAt = clock.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task CleanOnlyRecapRechecksPolicyBeforeReturningCachedHistory()
    {
        var filter = "All";
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "lossless", .07)
            { Preferences = new(filter), PreferenceRevision = filter });
        stats.Dispose();
        stats = new(factory, clock, policies: policies.Object) { FreshWait = TimeSpan.FromMinutes(1) };
        foreach (var rating in new bool?[] { false, true, null })
        {
            var play = Play("2026-10-01T12:00:00Z");
            play.CanonicalRecordingId = Guid.NewGuid();
            play.Title = rating == false ? "Clean" : rating == true ? "Explicit" : "Unknown";
            play.Artist = play.Title + " artist";
            play.Album = play.Title + " album";
            await using var db = factory.CreateDbContext();
            db.CanonicalRecordings.Add(new() { Id = play.CanonicalRecordingId.Value, CreatedByUserId = owner, Title = play.Title, IsExplicit = rating, Revision = 1 });
            db.ListeningEvents.Add(play);
            await db.SaveChangesAsync();
        }
        Assert.Equal(3, (await stats.GetAsync(Session(), "all", null, default)).PlayCount);
        filter = "CleanOnly";
        var clean = await stats.GetAsync(Session(), "all", null, default);
        Assert.Equal(1, clean.PlayCount);
        Assert.Equal("Clean", Assert.Single(clean.TopSongs).Title);
        Assert.Equal("Clean artist", Assert.Single(clean.TopArtists).Artist);
        Assert.Equal("Clean album", Assert.Single(clean.TopAlbums).Album);
        await stats.WarmAsync(default);
        Assert.Equal(1, (await stats.GetAsync(Session(), "all", null, default)).PlayCount);
        await using (var db = factory.CreateDbContext())
        {
            (await db.CanonicalRecordings.SingleAsync(item => item.Title == "Clean")).IsExplicit = true;
            await db.SaveChangesAsync();
        }
        Assert.Empty((await stats.GetAsync(Session(), "all", null, default)).TopSongs);
        filter = "All";
        Assert.Equal(3, (await stats.GetAsync(Session(), "all", null, default)).PlayCount);
    }

    [Fact]
    public async Task RecapsOfOtherPeriodsShareOneArtistCreditsReadUntilThePlaysChange()
    {
        var credits = new CreditReads();
        var options = new DbContextOptionsBuilder<AllstarrDbContext>(database.Options).AddInterceptors(credits).Options;
        using var counted = new ListeningStatsService(new Factory(options), clock) { FreshWait = TimeSpan.FromMinutes(1) };
        await Add(Play("2026-10-25T12:00:00Z"));

        foreach (var period in new[] { "30d", "all", "year", "7d" })
            Assert.Equal("Artist", Assert.Single((await counted.GetAsync(Session(), period, null, default)).TopArtists).Artist);
        Assert.Equal(1, credits.Reads);

        await Add(Play("2026-10-27T12:00:00Z"));
        Assert.Equal(2, Assert.Single((await counted.GetAsync(Session(), "30d", null, default)).TopArtists).PlayCount);
        Assert.Equal(2, credits.Reads);
    }

    // Counts the artist-credit reads, the one recap read that selects every play's MusicBrainz facts.
    private sealed class CreditReads : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int reads;
        public int Reads => reads;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"MusicBrainzFactsJson\"", StringComparison.Ordinal)) Interlocked.Increment(ref reads);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task ALibraryDuetTaggedAsOneArtistCountsForEachArtistKnownElsewhere()
    {
        (string Item, string Artist)[] songs = [("duet", "Beyoncé & Dolly Parton"), ("solo", "Beyoncé"), ("band", "Simon & Garfunkel"),
            ("half", "Beyoncé & Unknown Guest"), ("list", "Tyler, The Creator & Dolly Parton"), ("tyler", "Tyler, The Creator")];
        await using (var db = factory.CreateDbContext())
        {
            db.LibraryTracks.AddRange(songs.Append(("unplayed", "Dolly Parton")).Append(("hidden", "Unknown Guest")).Select(song => new LibraryTrackRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = owner,
                Protocol = "jellyfin",
                BackendInstanceId = "backend",
                BackendLibraryId = song.Item1 == "hidden" ? "private" : "music",
                BackendItemId = song.Item1,
                Title = song.Item1,
                Artist = song.Item2,
                IndexedAt = clock.UtcNow
            }));
            await db.SaveChangesAsync();
        }
        await Add(songs.Select(song =>
        {
            var play = Play("2025-01-01T12:00:00Z");
            (play.TrackReference, play.Title, play.Artist) = (song.Item, song.Item, song.Artist);
            return play;
        }).ToArray());
        var permitted = new Mock<allstarr.Core.Protocols.IBackendLibraryAccessResolver>();
        permitted.Setup(item => item.ResolveUserAsync(owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new allstarr.Core.Protocols.BackendLibraryAccessContext(Execution(), new(true, ["music"])));
        var body = System.Text.Json.JsonSerializer.Serialize(new
        {
            Items = songs.Select(song => new { Id = song.Item, ArtistItems = new[] { new { Name = song.Artist, Id = "artist-" + song.Item } } })
        });
        using var jellyfin = Jellyfin(new Answer(body));
        stats.Dispose();
        stats = new(factory, clock, jellyfin: jellyfin, libraryAccess: permitted.Object, http: new HttpContextAccessor { HttpContext = new DefaultHttpContext() })
        { FreshWait = TimeSpan.FromMinutes(1) };

        var top = (await stats.GetAsync(Execution(), null, 2025, default)).TopArtists.ToDictionary(item => item.Artist, item => item.PlayCount);

        // The duet and the "Tyler, The Creator" song count for both of their artists; a name only a hidden library has
        // splits nothing, and the band is one artist.
        Assert.Equal(new Dictionary<string, long>
        {
            ["Beyoncé"] = 2,
            ["Dolly Parton"] = 2,
            ["Tyler, The Creator"] = 2,
            ["Simon & Garfunkel"] = 1,
            ["Beyoncé & Unknown Guest"] = 1
        }.OrderBy(item => item.Key, StringComparer.Ordinal), top.OrderBy(item => item.Key, StringComparer.Ordinal));
    }

    private sealed class Answer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task EmptyHistoryReturnsCoverageAndEmptyTops()
    {
        var result = await stats.GetAsync(Session(), "all", null, default);
        Assert.Equal(0, result.PlayCount);
        Assert.Equal(0, result.ActiveDays);
        Assert.Equal(0, result.ImportedCount);
        Assert.Equal(0, result.EstimatedTimeFromSongLengthsMilliseconds);
        Assert.Null(result.ObservedSince);
        Assert.Equal(0, result.Coverage.UnknownSongIdentityCount);
        Assert.Equal(0, result.Coverage.UnknownDurationCount);
        Assert.Empty(result.TopSongs);
        Assert.Empty(result.TopArtists);
        Assert.Empty(result.TopAlbums);
        Assert.Equal(TimeZoneInfo.Local.Id, result.Period.TimeZoneId);
    }

    [Fact]
    public async Task ImportsContributeToTotalsAndTopsAlongsideObservedPlays()
    {
        var first = Play("2026-10-01T12:00:00Z");
        var repeat = Play("2026-10-02T12:00:00Z");
        var unknown = Play("2026-10-03T12:00:00Z");
        unknown.Title = null;
        unknown.Artist = null;
        unknown.Album = null;
        unknown.DurationMilliseconds = null;
        unknown.SourceKind = "listenbrainz-api";
        var import = Play("2020-01-01T12:00:00Z");
        import.SourceKind = "import";
        import.ImportProvenance = "fixture";
        import.TrackReference = "imported-track";
        import.Title = "Imported song";
        import.Artist = "Imported artist";
        import.Album = "Imported album";
        var provenance = Play("2026-10-04T12:00:00Z");
        provenance.ImportProvenance = "fixture";
        await Add(first, repeat, unknown, import, provenance);

        var result = await stats.GetAsync(Session(), "all", null, default);

        Assert.Equal(5, result.PlayCount);
        Assert.Equal(5, result.ActiveDays);
        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(first.ListenedAt, result.ObservedSince);
        Assert.Equal(480000, result.EstimatedTimeFromSongLengthsMilliseconds);
        Assert.Equal(1, result.Coverage.UnknownSongIdentityCount);
        Assert.Equal(1, result.Coverage.UnknownDurationCount);
        Assert.Collection(result.TopSongs,
            song => { Assert.Equal("Song", song.Title); Assert.Equal(3, song.PlayCount); },
            song => { Assert.Equal("Imported song", song.Title); Assert.Equal(1, song.PlayCount); });
        Assert.Collection(result.TopArtists,
            artist => { Assert.Equal("Artist", artist.Artist); Assert.Equal(3, artist.PlayCount); },
            artist => { Assert.Equal("Imported artist", artist.Artist); Assert.Equal(1, artist.PlayCount); });
        Assert.Collection(result.TopAlbums,
            album => { Assert.Equal("Album", album.Album); Assert.Equal(3, album.PlayCount); },
            album => { Assert.Equal("Imported album", album.Album); Assert.Equal(1, album.PlayCount); });
    }

    [Fact]
    public async Task ImportedPlaysUseOriginalDatesAndDisappearAfterRemovalAndCacheExpiry()
    {
        var import = Play("2020-01-01T12:00:00Z");
        import.SourceKind = "import";
        import.TrackReference = "imported-track";
        import.Title = "Imported song";
        import.Artist = "Imported artist";
        import.Album = "Imported album";
        var observed = Play("2026-10-01T12:00:00Z");
        await Add(import, observed);

        var historical = await stats.GetAsync(Session(), null, 2020, default);
        Assert.Equal(1, historical.PlayCount);
        Assert.Equal(1, historical.ActiveDays);
        Assert.Equal(1, historical.ImportedCount);
        Assert.Equal("Imported song", Assert.Single(historical.TopSongs).Title);
        Assert.Equal("Imported artist", Assert.Single(historical.TopArtists).Artist);
        Assert.Equal(observed.ListenedAt, historical.ObservedSince);
        var current = await stats.GetAsync(Session(), "year", null, default);
        Assert.Equal(1, current.PlayCount);
        Assert.Equal(0, current.ImportedCount);
        Assert.Equal("Song", Assert.Single(current.TopSongs).Title);
        Assert.Equal(2, (await stats.GetAsync(Session(), "all", null, default)).PlayCount);

        await using (var db = factory.CreateDbContext())
        {
            db.ListeningEvents.Remove(await db.ListeningEvents.SingleAsync(item => item.Id == import.Id));
            await db.SaveChangesAsync();
        }
        clock.UtcNow = clock.UtcNow.AddSeconds(31);

        var removed = await stats.GetAsync(Session(), null, 2020, default);
        Assert.Equal(0, removed.PlayCount);
        Assert.Equal(0, removed.ActiveDays);
        Assert.Equal(0, removed.ImportedCount);
        Assert.Equal(0, removed.EstimatedTimeFromSongLengthsMilliseconds);
        Assert.Empty(removed.TopSongs);
        Assert.Empty(removed.TopArtists);
        Assert.Empty(removed.TopAlbums);
        var remaining = await stats.GetAsync(Session(), "all", null, default);
        Assert.Equal(1, remaining.PlayCount);
        Assert.Equal("Song", Assert.Single(remaining.TopSongs).Title);
        Assert.Equal("Artist", Assert.Single(remaining.TopArtists).Artist);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListenerAndAdministratorGetOnlyTheirExactScope(bool administrator)
    {
        var own = Play("2026-10-01T12:00:00Z");
        var other = Play("2026-10-01T12:00:00Z");
        other.OwnerUserId = Guid.CreateVersion7();
        var protocol = Play("2026-10-01T12:00:00Z");
        protocol.Protocol = "subsonic";
        var backend = Play("2026-10-01T12:00:00Z");
        backend.BackendInstanceId = "other";
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new()
            {
                Id = other.OwnerUserId,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "other",
                DisplayName = "Other",
                Enabled = true,
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow,
                LastSeenAt = clock.UtcNow
            });
            (await db.Users.SingleAsync(user => user.Id == owner)).IsAdmin = administrator;
            await db.SaveChangesAsync();
        }
        await Add(own, other, protocol, backend);

        var result = await stats.GetAsync(Session(administrator), "all", null, default);
        Assert.Equal(1, result.PlayCount);
        var otherSession = new AdminAuthSession
        {
            SessionId = "other-fixture",
            UserId = "other",
            UserName = "Other",
            IsAdministrator = false,
            BackendType = "Jellyfin",
            BackendInstanceId = "backend",
            AllstarrUserId = other.OwnerUserId,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = clock.UtcNow.AddHours(1).UtcDateTime
        };
        Assert.Equal(1, (await stats.GetAsync(otherSession, "all", null, default)).PlayCount);

        var http = new DefaultHttpContext();
        http.Items[AdminAuthSessionService.HttpContextSessionItemKey] = Session(administrator);
        http.Request.QueryString = new("?period=all&ownerUserId=" + other.OwnerUserId);
        var controller = new ListeningStatsController(stats) { ControllerContext = new() { HttpContext = http } };
        var response = Assert.IsType<OkObjectResult>(await controller.Get("all", null, default));
        Assert.Equal(1, Assert.IsType<ListeningStats>(response.Value).PlayCount);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Single(typeof(ListeningStatsController).GetCustomAttributes(typeof(ServiceFilterAttribute), false)
            .Cast<ServiceFilterAttribute>(), attribute => attribute.ServiceType == typeof(AdminPortFilter));
    }

    [Fact]
    public async Task PlaysCountOnceTheyReachThirtySeconds()
    {
        // Only finished plays carry a listen date; the importer and live playback leave it empty on the rest.
        static ListeningEventRecord Partial(ListeningEventRecord play, ListeningEventState state, int seconds)
        {
            play.StartedAt = play.ListenedAt;
            play.ListenedAt = null;
            play.State = state;
            play.PositionTicks = seconds * TimeSpan.TicksPerSecond;
            play.DurationMilliseconds = null;
            return play;
        }
        await Add(Play("2026-10-01T12:03:00Z"),
            Partial(Play("2026-10-01T12:00:00Z"), ListeningEventState.Abandoned, 30),
            Partial(Play("2026-10-01T12:01:00Z"), ListeningEventState.Skipped, 120),
            Partial(Play("2026-10-01T12:02:00Z"), ListeningEventState.Abandoned, 29));
        var result = await stats.GetAsync(Session(), "all", null, default);
        Assert.Equal(3, result.PlayCount);
        Assert.Equal(1, result.ShortPlayCount);
        Assert.Equal(120_000 + 30_000 + 120_000, result.EstimatedTimeFromSongLengthsMilliseconds);
        Assert.Equal(1, result.ActiveDays);
    }

    [Fact]
    public async Task PartialPlaysFallInThePeriodTheyStarted()
    {
        var old = Play("2020-03-01T12:00:00Z");
        old.StartedAt = old.ListenedAt;
        old.ListenedAt = null;
        old.State = ListeningEventState.Abandoned;
        old.PositionTicks = 60 * TimeSpan.TicksPerSecond;
        await Add(old);
        Assert.Equal(1, (await stats.GetAsync(Session(), null, 2020, default)).PlayCount);
        Assert.Equal(old.StartedAt, (await stats.GetAsync(Session(), "all", null, default)).FirstPlayAt);
        Assert.Equal(0, (await stats.GetAsync(Session(), null, 2021, default)).PlayCount);
    }

    [Fact]
    public async Task SyntheticAndUnqualifiedHistoricalRowsDoNotCount()
    {
        var playing = Play("2026-10-01T12:00:00Z");
        playing.State = ListeningEventState.Playing;
        var skipped = Play("2026-10-01T12:00:00Z");
        skipped.State = ListeningEventState.Skipped;
        var abandoned = Play("2026-10-01T12:00:00Z");
        abandoned.State = ListeningEventState.Abandoned;
        var undated = Play("2026-10-01T12:00:00Z");
        undated.ListenedAt = null;
        await Add(playing, skipped, abandoned, undated);
        Assert.Equal(0, (await stats.GetAsync(Session(), "all", null, default)).PlayCount);
        await Add(Play("2026-10-02T12:00:00Z"));
        await using (var db = factory.CreateDbContext())
        {
            (await db.Users.SingleAsync()).IsSynthetic = true;
            await db.SaveChangesAsync();
        }
        var result = await stats.GetAsync(Session(), "all", null, default);
        Assert.Equal(0, result.PlayCount);
        Assert.Null(result.ObservedSince);
    }

    [Fact]
    public async Task CachedRecapFollowsNewPlaysAndRechecksTheSessionBeforeReturning()
    {
        await Add(Play("2025-01-01T12:00:00Z"));
        var first = await stats.GetAsync(Session(), null, 2025, default);
        Assert.Same(first, await stats.GetAsync(Session(), null, 2025, default));
        await Add(Play("2025-02-01T12:00:00Z"));
        var second = await stats.GetAsync(Session(), null, 2025, default);
        Assert.Equal(2, second.PlayCount);
        clock.UtcNow = clock.UtcNow.AddMinutes(11);
        Assert.NotSame(second, await stats.GetAsync(Session(), null, 2025, default));
        await using (var db = factory.CreateDbContext())
        {
            (await db.Users.SingleAsync()).Enabled = false;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stats.GetAsync(Session(), null, 2025, default));
    }

    [Fact]
    public async Task OpenedRecapsAreReadAgainInTheBackgroundAfterNewPlaysAndBeforeTheyExpire()
    {
        await Add(Play("2025-01-01T12:00:00Z"));
        await stats.GetAsync(Session(), null, 2025, default);
        await Add(Play("2025-02-01T12:00:00Z"));
        await stats.WarmAsync(default);
        // A rename leaves the play counts alone, so a visit answers from what the background read.
        await Rename("Renamed");
        var visit = await stats.GetAsync(Session(), null, 2025, default);
        Assert.Equal(2, visit.PlayCount);
        Assert.Equal("Song", Assert.Single(visit.TopSongs).Title);
        Assert.Same(visit, await stats.GetAsync(Session(), null, 2025, default));

        clock.UtcNow = clock.UtcNow.AddMinutes(9);
        await stats.WarmAsync(default);
        var refreshed = await stats.GetAsync(Session(), null, 2025, default);
        Assert.Equal(2, refreshed.PlayCount);
        Assert.Equal("Renamed", Assert.Single(refreshed.TopSongs).Title);
    }

    [Fact]
    public async Task AVisitDuringASlowReadAfterNewPlaysShowsTheLastRecapAndTheReadIsKeptForTheNext()
    {
        stats.Dispose();
        stats = new(factory, clock) { FreshWait = TimeSpan.FromMilliseconds(50) };
        Factory.Visiting.Value = true;
        await Add(Play("2025-01-01T12:00:00Z"));
        var first = await stats.GetAsync(Session(), null, 2025, default);
        await Add(Play("2025-02-01T12:00:00Z"));
        factory.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.Same(first, await stats.GetAsync(Session(), null, 2025, default));
        Assert.Same(first, await stats.GetAsync(Session(), null, 2025, default));
        factory.Hold.SetResult();
        await stats.WarmAsync(default);

        Assert.Equal(2, (await stats.GetAsync(Session(), null, 2025, default)).PlayCount);
        Assert.Equal(2, factory.Reads);
    }

    [Fact]
    public async Task ARecapReadWithNoSignInIsOnlyShownWhileTheSignedInReadFinishes()
    {
        var requests = new HttpContextAccessor();
        stats.Dispose();
        using var jellyfin = Jellyfin();
        stats = new(factory, clock, jellyfin: jellyfin, libraryAccess: Mock.Of<allstarr.Core.Protocols.IBackendLibraryAccessResolver>(), http: requests)
        { FreshWait = TimeSpan.FromMilliseconds(50) };
        Factory.Visiting.Value = true;
        await Add(Play("2025-01-01T12:00:00Z"));

        // With no request and no stored credentials, the recap is read without a sign-in.
        var unsigned = await stats.GetAsync(Execution(), null, 2025, default);
        Assert.Equal(1, factory.Reads);

        var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stats.Rebuilt = _ => rebuilt.TrySetResult();
        requests.HttpContext = new DefaultHttpContext();
        requests.HttpContext.Request.Headers["X-Emby-Token"] = "fixture-token";
        factory.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Same(unsigned, await stats.GetAsync(Execution(), null, 2025, default));
        factory.Hold.SetResult();
        await rebuilt.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var signed = await stats.GetAsync(Execution(), null, 2025, default);
        Assert.NotSame(unsigned, signed);
        Assert.Same(signed, await stats.GetAsync(Execution(), null, 2025, default));
        requests.HttpContext = null;
        Assert.Same(unsigned, await stats.GetAsync(Execution(), null, 2025, default));
        Assert.Equal(2, factory.Reads);
    }

    [Fact]
    public async Task AWarmUpReadsWithTheStoredSignInSoTheListenersVisitUsesItsRecap()
    {
        var permissions = new Mock<allstarr.Core.Protocols.IBackendLibraryPermissionSource>();
        permissions.Setup(source => source.CreateRequestAsync(It.IsAny<allstarr.Core.Protocols.ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "http://media.test/UserViews");
                request.Headers.TryAddWithoutValidation("Authorization", "MediaBrowser Token=\"server-key\"");
                return request;
            });
        var requests = new HttpContextAccessor();
        stats.Dispose();
        using var jellyfin = Jellyfin();
        stats = new(factory, clock, jellyfin: jellyfin, libraryAccess: Mock.Of<allstarr.Core.Protocols.IBackendLibraryAccessResolver>(), http: requests,
            permissions: permissions.Object)
        { FreshWait = TimeSpan.FromMinutes(1) };
        Factory.Visiting.Value = true;
        await Add(Play("2025-01-01T12:00:00Z"));

        var warmed = await stats.GetAsync(Execution(), null, 2025, default);
        permissions.Verify(source => source.CreateRequestAsync(It.Is<allstarr.Core.Protocols.ProtocolExecutionContext>(context =>
            context.UseStoredBackendCredentials && context.VerifiedBackendPrincipalId == "listener"), It.IsAny<CancellationToken>()), Times.Once());

        requests.HttpContext = new DefaultHttpContext();
        requests.HttpContext.Request.Headers["X-Emby-Token"] = "fixture-token";
        Assert.Same(warmed, await stats.GetAsync(Execution(), null, 2025, default));
        Assert.Equal(1, factory.Reads);
        // A visit with its own sign-in does not use the stored one.
        permissions.Verify(source => source.CreateRequestAsync(It.IsAny<allstarr.Core.Protocols.ProtocolExecutionContext>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    // The recaps here read no library tracks, so the media server is never called.
    private static allstarr.Services.Jellyfin.JellyfinProxyService Jellyfin(HttpMessageHandler? answers = null)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => answers == null ? new HttpClient() : new HttpClient(answers, disposeHandler: false));
        var cache = new DisabledApplicationCache();
        return new(clients.Object, Microsoft.Extensions.Options.Options.Create(new allstarr.Models.Settings.JellyfinSettings { Url = "http://media.test" }),
            new HttpContextAccessor(), Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Services.Jellyfin.JellyfinProxyService>.Instance, cache,
            new allstarr.Core.Artwork.MediaAssetResolver(cache, Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Core.Artwork.MediaAssetResolver>.Instance),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    }

    // A listener's own app request, or the warm-up that reads on its behalf.
    private allstarr.Core.Protocols.ProtocolExecutionContext Execution() => new(allstarr.Core.Protocols.ProtocolKind.Jellyfin, "backend", "listener",
        new(owner, "jellyfin", "backend", "listener", "Listener", false), "stats-test", clock.UtcNow.AddMinutes(1), default);

    [Fact]
    public async Task TheTimeZoneAnAppAsksInIsKeptSoRecapsCanBeWarmedForItAfterARestart()
    {
        Assert.Null(await stats.SavedTimeZoneAsync(owner, default));
        await stats.GetAsync(Session(), "30d", null, default, "America/New_York");
        await stats.GetAsync(Session(), "7d", null, default, "America/New_York");
        // No zone sent leaves the saved one alone.
        await stats.GetAsync(Session(), "7d", null, default);

        stats.Dispose();
        stats = new(factory, clock);
        Assert.Equal("America/New_York", await stats.SavedTimeZoneAsync(owner, default));
        await stats.GetAsync(Session(), "7d", null, default, "Europe/London");
        stats.Dispose();
        stats = new(factory, clock);
        Assert.Equal("Europe/London", await stats.SavedTimeZoneAsync(owner, default));
        await using var db = factory.CreateDbContext();
        Assert.Equal(2, await db.ExternalMetadataSnapshots.CountAsync(item => item.ResourceKind == "listening-stats-zone"));
    }

    [Fact]
    public async Task AVisitThatGivesUpLeavesItsReadForTheNextVisit()
    {
        Factory.Visiting.Value = true;
        await Add(Play("2025-01-01T12:00:00Z"));
        factory.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gaveUp = new CancellationTokenSource();

        var visit = stats.GetAsync(Session(), null, 2025, gaveUp.Token);
        await factory.Reached.Task;
        gaveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => visit);
        factory.Hold.SetResult();

        Assert.Equal(1, (await stats.GetAsync(Session(), null, 2025, default)).PlayCount);
        Assert.Equal(1, factory.Reads);
    }

    [Fact]
    public async Task RecapsNotOpenedForADayOrPushedOutByNewerOnesAreNotReadAgain()
    {
        await Add(Play("2025-01-01T12:00:00Z"));
        await stats.GetAsync(Session(), null, 2025, default);
        clock.UtcNow = clock.UtcNow.AddDays(1);
        await Add(Play("2025-02-01T12:00:00Z"));
        await stats.WarmAsync(default);
        await Rename("Renamed");
        Assert.Equal("Renamed", Assert.Single((await stats.GetAsync(Session(), null, 2025, default)).TopSongs).Title);

        foreach (var year in Enumerable.Range(2000, 24))
        {
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
            await stats.GetAsync(Session(), null, year, default);
        }
        await Add(Play("2025-03-01T12:00:00Z"));
        await stats.WarmAsync(default);
        await Rename("Again");
        var visit = await stats.GetAsync(Session(), null, 2025, default);
        Assert.Equal(3, visit.PlayCount);
        Assert.Equal("Again", Assert.Single(visit.TopSongs).Title);
    }

    [Fact]
    public async Task RecapDescribesWhenAndHowOftenInTheListenersTimeZone()
    {
        await Add(Play("2025-03-01T02:30:00Z"), Play("2025-03-01T03:30:00Z"), Play("2025-03-01T15:00:00Z"), Play("2025-05-10T15:00:00Z"));

        var result = await stats.GetAsync(Session(), null, 2025, default, "America/New_York");

        Assert.Equal("month", result.TimelineUnit);
        Assert.Equal(12, result.Timeline.Count);
        Assert.Equal("2025-02", result.Timeline[1].Key);
        Assert.Equal(2, result.Timeline[1].Plays);
        Assert.Equal(0, result.Timeline[3].Plays);
        Assert.Equal(2, result.ByHour[21] + result.ByHour[22]);
        Assert.Equal(1, result.ByHour[10]);
        Assert.Equal(1, result.ByHour[11]);
        Assert.Equal(2, result.LongestStreakDays);
        Assert.Equal(new ListeningStatsPoint("2025-02-28", 2), result.BiggestDay);
        await Assert.ThrowsAsync<ArgumentException>(() => stats.GetAsync(Session(), null, 2025, default, "Nowhere/Invalid"));
    }

    [Fact]
    public async Task RecapNamesArtistsFirstHeardInThePeriod()
    {
        await Add(Play("2024-06-01T12:00:00Z"), Play("2025-06-01T12:00:00Z"));
        var fresh = Play("2025-07-01T12:00:00Z");
        fresh.Artist = "Someone New";
        await Add(fresh);

        var result = await stats.GetAsync(Session(), null, 2025, default);

        Assert.Equal(1, result.NewArtistCount);
        Assert.Equal("Someone New", Assert.Single(result.NewArtists).Artist);
        Assert.Equal("/api/admin/stats/art?artist=Someone%20New&v=" + RecapArtworkReader.AddressVersion,
            result.TopArtists.Single(item => item.Artist == "Someone New").ArtworkUrl);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("principal")]
    [InlineData("backend")]
    [InlineData("protocol")]
    [InlineData("unlinked")]
    public async Task InvalidSessionsCannotReadStats(string mismatch)
    {
        var session = Session(mismatch: mismatch);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stats.GetAsync(session, "all", null, default));
        var controller = new ListeningStatsController(stats) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        Assert.IsType<UnauthorizedResult>(await controller.Get(null, null, default));
    }

    [Theory]
    [InlineData("2026-03-08T16:00:00Z", "2026-03-02T05:00:00Z", "2026-03-09T04:00:00Z", 167)]
    [InlineData("2026-11-01T16:00:00Z", "2026-10-26T04:00:00Z", "2026-11-02T05:00:00Z", 169)]
    public async Task LocalCalendarWindowsUseHalfOpenDstBoundaries(string now, string from, string to, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var period = ListeningStatsService.CreatePeriod("7d", null, DateTimeOffset.Parse(now), zone);
        Assert.Equal(DateTimeOffset.Parse(from), period.From);
        Assert.Equal(DateTimeOffset.Parse(to), period.To);
        Assert.Equal(hours, (period.To - period.From!.Value).TotalHours);
        await Add(Play(from), Play(DateTimeOffset.Parse(to).AddTicks(-1).ToString("O")), Play(to),
            Play(DateTimeOffset.Parse(from).AddTicks(-1).ToString("O")));
        await using var db = factory.CreateDbContext();
        var result = await ListeningStatsService.ReadAsync(db, new(owner, "jellyfin", "backend"), period, zone, default);
        Assert.Equal(2, result.PlayCount);
        Assert.Equal(2, result.ActiveDays);
    }

    [Fact]
    public async Task RecapUsesLocalYearAndAllTimeObservedSince()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var period = ListeningStatsService.CreatePeriod(null, 2025, clock.UtcNow, zone);
        Assert.Equal(DateTimeOffset.Parse("2025-01-01T05:00:00Z"), period.From);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T05:00:00Z"), period.To);
        await Add(Play("2024-01-01T12:00:00Z"), Play("2025-01-01T04:59:59Z"), Play("2025-01-01T05:00:00Z"),
            Play("2026-01-01T04:59:59Z"), Play("2026-01-01T05:00:00Z"));
        await using var db = factory.CreateDbContext();
        var result = await ListeningStatsService.ReadAsync(db, new(owner, "jellyfin", "backend"), period, zone, default);
        Assert.Equal(2, result.PlayCount);
        Assert.Equal(DateTimeOffset.Parse("2024-01-01T12:00:00Z"), result.ObservedSince);
        var thirty = ListeningStatsService.CreatePeriod("30d", null, clock.UtcNow, zone);
        Assert.Equal(DateTimeOffset.Parse("2026-09-29T04:00:00Z"), thirty.From);
        Assert.Equal(ListeningStatsService.CreatePeriod("year", null, clock.UtcNow, zone),
            ListeningStatsService.CreatePeriod(null, 2026, clock.UtcNow, zone));
    }

    [Fact]
    public async Task TopsAreLimitedAndKeepDistinctSongAndAlbumIdentities()
    {
        var plays = Enumerable.Range(0, 52).Select(index =>
        {
            var play = Play("2026-10-01T12:00:00Z");
            play.Title = "Song";
            play.TrackReference = $"track-{index}";
            play.Artist = $"Artist {index:00}";
            play.AlbumArtist = play.Artist;
            return play;
        }).ToArray();
        await Add(plays);
        var result = await stats.GetAsync(Session(), "all", null, default);
        Assert.Equal(50, result.TopSongs.Count);
        Assert.Equal(50, result.TopArtists.Count);
        Assert.Equal(50, result.TopAlbums.Count);
        Assert.Equal("Artist 00", result.TopSongs[0].Artist);
    }

    [Theory]
    [InlineData("bad", null)]
    [InlineData("7d", 2025)]
    [InlineData(null, 0)]
    [InlineData(null, 9999)]
    public async Task InvalidPeriodsReturnBadRequest(string? period, int? year)
    {
        var http = new DefaultHttpContext();
        http.Items[AdminAuthSessionService.HttpContextSessionItemKey] = Session();
        var controller = new ListeningStatsController(stats) { ControllerContext = new() { HttpContext = http } };
        Assert.IsType<BadRequestObjectResult>(await controller.Get(period, year, default));
    }

    private ListeningEventRecord Play(string at) => new()
    {
        Id = Guid.CreateVersion7(),
        OwnerUserId = owner,
        Protocol = "jellyfin",
        BackendInstanceId = "backend",
        OccurrenceKey = Guid.NewGuid().ToString("N"),
        State = ListeningEventState.Completed,
        ListenedAt = DateTimeOffset.Parse(at),
        UpdatedAt = clock.UtcNow,
        SourceKind = "protocol",
        TrackReference = "track",
        Title = "Song",
        Artist = "Artist",
        Album = "Album",
        DurationMilliseconds = 120000
    };

    private async Task Add(params ListeningEventRecord[] plays)
    {
        await using var db = factory.CreateDbContext();
        db.ListeningEvents.AddRange(plays);
        await db.SaveChangesAsync();
    }

    private async Task Rename(string title)
    {
        await using var db = factory.CreateDbContext();
        foreach (var play in await db.ListeningEvents.ToListAsync()) play.Title = title;
        await db.SaveChangesAsync();
    }

    private AdminAuthSession Session(bool administrator = false, string? mismatch = null) => new()
    {
        SessionId = "fixture",
        UserId = mismatch == "principal" ? "other" : "listener",
        UserName = "Listener",
        IsAdministrator = administrator,
        BackendType = mismatch == "protocol" ? "Subsonic" : "Jellyfin",
        BackendInstanceId = mismatch == "backend" ? "other" : "backend",
        AllstarrUserId = mismatch == "unlinked" ? null : owner,
        JellyfinAccessToken = "fixture",
        ExpiresAtUtc = clock.UtcNow.AddHours(mismatch == "expired" ? -1 : 1).UtcDateTime
    };

    public async Task DisposeAsync()
    {
        stats.Dispose();
        await database.DisposeAsync();
    }

    private sealed class Clock : IPlatformClock { public DateTimeOffset UtcNow { get; set; } }
    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        // Recap reads run apart from the visit that asked, so a test marks its visits and can hold the reads.
        public static readonly AsyncLocal<bool> Visiting = new();
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;
        public int Reads => reads;
        public AllstarrDbContext CreateDbContext() => new(options);

        public async Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            if (!Visiting.Value)
            {
                Interlocked.Increment(ref reads);
                Reached.TrySetResult();
                if (Hold is { } hold) await hold.Task.WaitAsync(cancellationToken);
            }
            return new(options);
        }
    }
}
