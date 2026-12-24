using allstarr.Core.Providers;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using allstarr.Models.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace allstarr.Tests;

public sealed partial class AdminUiActivityTests
{
    [Fact]
    public async Task HomeActivity_SelectsPastRoutineFloodsAndCollapsesHealthWithoutChangingHistory()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        Guid visibleId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            for (var index = 0; index < 600; index++)
                db.AuditEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ActorUserId = owner,
                    Category = "history",
                    Action = "history-resolution",
                    Outcome = "running",
                    CreatedAt = now
                });
            for (var index = 0; index < 12; index++)
                db.AuditEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ActorUserId = owner,
                    Category = "health-check",
                    Action = "completed",
                    Outcome = "success",
                    CreatedAt = now.AddMinutes(-index - 1),
                    DetailsJson = JsonSerializer.Serialize(new { message = index == 11 ? "1 failed" : "4 passed, 3 not checked" })
                });
            var visible = HistoryJob(owner, "favorite.process", DurableJobState.Succeeded, "succeeded", now.AddHours(-1));
            visibleId = visible.Id;
            db.Jobs.Add(visible);
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var controller = Controller(factory, matches, owner);
        var home = Assert.IsType<AdminUiActivityPage>(await controller.ReadHomeActivityAsync());
        Assert.Equal(3, home.Items.Length);
        Assert.Contains(home.Items, item => item.Id == visibleId.ToString("N"));
        Assert.Equal(2, home.Items.Count(item => item.Label == "Health check"));
        Assert.Equal(now.AddMinutes(-1), home.Items.First().OccurredAt);
        Assert.All(home.Items, item => Assert.False(item.IsRoutine));

        await using var services = new ServiceCollection().AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<AllstarrDbContext>>(factory)
            .AddSingleton(new DurablePlaylistProjectionReader(factory, null!)).BuildServiceProvider();
        var configuration = new ConfigurationBuilder().Build();
        var status = new ProviderStatusManager(configuration, null!, NullLogger<ProviderStatusManager>.Instance,
            Options.Create(new SpotifyApiSettings()), Options.Create(new AppleDownloadSettings()),
            Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()));
        var overview = new AdminUiController(configuration,
            Options.Create(new SpotifyApiSettings()), Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()),
            Options.Create(new AppleDownloadSettings()), Options.Create(new MusicBrainzSettings()), null!, status,
            new ProviderAccountOptions(), matches)
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { RequestServices = services } } };
        overview.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "fixture",
            UserId = owner.ToString("N"),
            UserName = "Listener",
            AllstarrUserId = owner,
            IsAdministrator = false,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        using var response = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await overview.GetHome()).Value));
        Assert.Equal(3, response.RootElement.GetProperty("activity").GetProperty("items").GetArrayLength());

        var history = new List<AdminUiActivityItem>();
        AdminUiActivityPage page;
        DateTimeOffset? before = null;
        Guid? beforeId = null;
        do
        {
            page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(
                await controller.GetDashboardActivity(100, before, beforeId)).Value);
            history.AddRange(page.Items);
            before = page.NextCursor;
            beforeId = page.NextCursorId == null ? null : Guid.Parse(page.NextCursorId);
        } while (page.HasMore && page.Items.Length > 0);
        Assert.Equal(613, history.Count);
        Assert.Equal(600, history.Count(item => item.IsRoutine));
        Assert.Equal(12, history.Count(item => item.Label == "Health check"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Home_TellsAdministratorsAboutANewVersionInTheSameAnswer(bool administrator)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Somebody", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            await db.SaveChangesAsync();
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Library:DownloadPath"] = Path.GetDirectoryName(database.DatabasePath)
        }).Build();
        var settings = new allstarr.Core.Settings.DurableRuntimeSettingsService(factory, configuration, new SystemPlatformClock(), new allstarr.Core.Settings.RuntimeSettingsChangeSignal());
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        await using var services = new ServiceCollection().AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<AllstarrDbContext>>(factory)
            .AddSingleton(new DurablePlaylistProjectionReader(factory, null!))
            .AddSingleton(new NewVersionCheck(Mock.Of<IHttpClientFactory>(), settings, NullLogger<NewVersionCheck>.Instance) { RunningVersion = "3.0.0" })
            .BuildServiceProvider();
        var status = new ProviderStatusManager(configuration, null!, NullLogger<ProviderStatusManager>.Instance,
            Options.Create(new SpotifyApiSettings()), Options.Create(new AppleDownloadSettings()),
            Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()));
        var overview = new AdminUiController(configuration,
            Options.Create(new SpotifyApiSettings()), Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()),
            Options.Create(new AppleDownloadSettings()), Options.Create(new MusicBrainzSettings()), null!, status,
            new ProviderAccountOptions(), matches)
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { RequestServices = services } } };
        overview.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "fixture",
            UserId = owner.ToString("N"),
            UserName = "Somebody",
            AllstarrUserId = owner,
            IsAdministrator = administrator,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };

        using var answer = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await overview.GetHome()).Value));

        var told = answer.RootElement.GetProperty("newVersion");
        if (administrator) Assert.Equal("3.0.0", told.GetProperty("Running").GetString());
        else Assert.Equal(JsonValueKind.Null, told.ValueKind);
    }

    [Fact]
    public async Task Activity_TheVersion2ImportOpensItsReport_AndASubsonicIndexWaitingForAccessSaysWhatFixesIt()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Owner", BackendType = "subsonic", BackendInstanceId = "fixture", BackendPrincipalId = "owner", IsAdmin = true });
            // An import made by itself on Subsonic belongs to no administrator; every administrator sees it.
            db.AuditEvents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = null,
                Category = "configuration-migration",
                Action = "legacy-env.apply",
                Outcome = "succeeded",
                CreatedAt = now,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    settingsImported = 30,
                    accountsSwitchedOn = 1,
                    accountsLeftOff = 2,
                    playlistLinksCreated = 0,
                    automatic = true,
                    waitingForAdministrator = 1,
                    importId = Guid.CreateVersion7().ToString("N")
                })
            });
            db.AuditEvents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = owner,
                Category = "library-index",
                Action = LibraryIndexDiagnostics.WaitingForSubsonicAccessAction,
                Outcome = "skipped",
                CreatedAt = now.AddMinutes(-1),
                DetailsJson = JsonSerializer.Serialize(new
                {
                    errorCode = LibraryIndexDiagnostics.CredentialUnavailableCode,
                    reason = SubsonicLibraryAccessStatus.NotGranted,
                    message = LibraryIndexDiagnostics.SubsonicAccessMessage
                })
            });
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());

        var page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(
            await Controller(factory, matches, owner).GetDashboardActivity(20)).Value);

        var import = Assert.Single(page.Items, item => item.Action == "legacy-env.apply");
        Assert.Equal("Allstarr 2 settings imported", import.Label);
        Assert.Equal("#/settings/setup?step=legacy-environment", import.ActionHref);
        Assert.Equal("Open the import report", import.ActionLabel);
        Assert.StartsWith("Imported by itself on the first start of version 3: 30 settings, 3 service accounts (1 switched on, 2 left off).", import.Detail);
        Assert.Contains("wait for an administrator", import.Detail);
        Assert.Equal("30", import.TechnicalDetails!["settingsImported"]);
        var waiting = Assert.Single(page.Items, item => item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction);
        Assert.Equal("Library index waiting for Subsonic access", waiting.Label);
        Assert.Equal(LibraryIndexDiagnostics.SubsonicAccessMessage, waiting.Detail);
        Assert.Equal("#/sources/accounts", waiting.ActionHref);
        Assert.Equal("Allow Subsonic access", waiting.ActionLabel);

        // Home keeps the waiting row while it is current, and drops it once a scan has completed after it.
        var controller = Controller(factory, matches, owner);
        Assert.Contains((await controller.ReadHomeActivityAsync())!.Items, item => item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.AuditEvents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = owner,
                Category = "library-index",
                Action = "scan.completed",
                Outcome = "succeeded",
                CreatedAt = now.AddSeconds(30),
                DetailsJson = JsonSerializer.Serialize(new { indexed = 1481, seen = 1481 })
            });
            await db.SaveChangesAsync();
        }
        var home = (await controller.ReadHomeActivityAsync())!;
        Assert.DoesNotContain(home.Items, item => item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction);
        Assert.Contains(home.Items, item => item.Action == "scan.completed" && item.Detail == "1,481 indexed, 1,481 seen.");
        // The full history keeps it.
        page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(await controller.GetDashboardActivity(20)).Value);
        Assert.Contains(page.Items, item => item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction);
    }

    [Fact]
    public async Task Activity_MatchingUpkeepAndPlaybackTestsReadInPlainWords_AndALaterImportShowsItsCounts()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        AuditEventRecord Audit(Guid? actor, string category, string action, string outcome, object details, int minutes) => new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = actor,
            Category = category,
            Action = action,
            Outcome = outcome,
            DetailsJson = JsonSerializer.Serialize(details),
            CreatedAt = now.AddMinutes(-minutes)
        };
        var merged = new { recordingId = Guid.NewGuid() };
        var playbackTest = new { ProviderId = "monochrome", Succeeded = false, Stage = "resolve", ReasonCode = "probe_failed" };
        // An administrator's import after the household one: one listener's two accounts, no settings.
        var laterImport = new { settingsImported = 0, accountsSwitchedOn = 0, accountsLeftOff = 2, playlistLinksCreated = 0, automatic = false };
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", Enabled = true, IsAdmin = true, BackendType = "subsonic", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            db.AuditEvents.Add(Audit(owner, "track-identity", "canonical-recording.merge", "merged", merged, 1));
            db.AuditEvents.Add(Audit(null, CatalogIdentityMaintenance.Category, CatalogIdentityMaintenance.CompletionAction, "completed", new { }, 2));
            db.AuditEvents.Add(Audit(null, "provider-cts", "scheduled.measure", "recorded", playbackTest, 3));
            db.AuditEvents.Add(Audit(owner, "configuration-migration", "legacy-env.apply", "succeeded", laterImport, 4));
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());

        var page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(
            await Controller(factory, matches, owner).GetDashboardActivity(limit: 20, scope: "everyone")).Value);

        var merge = Assert.Single(page.Items, item => item.Action == "canonical-recording.merge");
        Assert.Equal(("Recordings joined", "Matching"), (merge.Label, merge.Source));
        Assert.True(merge.IsRoutine);
        var equivalence = Assert.Single(page.Items, item => item.Action == CatalogIdentityMaintenance.CompletionAction);
        Assert.Equal(("Duplicate recordings checked", "Matching"), (equivalence.Label, equivalence.Source));
        var test = Assert.Single(page.Items, item => item.Action == "scheduled.measure");
        Assert.Equal("Scheduled playback test", test.Label);
        Assert.Equal("The test song did not start (probe_failed).", test.Detail);
        var import = Assert.Single(page.Items, item => item.Action == "legacy-env.apply");
        Assert.Equal("2 service accounts (0 switched on, 2 left off).", import.Detail);
        Assert.DoesNotContain(page.Items, item => item.Label.Contains("Canonical", StringComparison.Ordinal) ||
            item.Label.Contains("Measure", StringComparison.Ordinal) || item.Label.Contains("Equivalence", StringComparison.Ordinal) ||
            item.Detail.Contains("Provider Cts", StringComparison.Ordinal) || item.Detail.Contains("Catalog Identity", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Activity_SetupEventsReadAsWhatHappenedInsteadOfTheirInternalNames()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Owner", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            var actions = new[] { "onboarding.step", "onboarding.complete", "onboarding.reopen", "backend.configure", "backend.service-access" };
            for (var index = 0; index < actions.Length; index++)
                db.AuditEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ActorUserId = owner,
                    Category = "onboarding",
                    Action = actions[index],
                    Outcome = "succeeded",
                    CreatedAt = now.AddMinutes(-index),
                    DetailsJson = actions[index] == "backend.service-access" ? "{\"enabled\":true}" : "{\"schemaVersion\":\"1\",\"revision\":3}"
                });
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(
            await Controller(factory, matches, owner).GetDashboardActivity(20)).Value);
        var setup = page.Items.OrderByDescending(item => item.OccurredAt).ToArray();
        Assert.Equal(["Setup progress saved", "Setup finished", "Setup guide reopened", "Media server connected", "Media-server access turned on"],
            setup.Select(item => item.Label));
        Assert.All(setup, item =>
        {
            Assert.Equal("Setup", item.Source);
            Assert.DoesNotContain("Onboarding", item.Label);
            Assert.DoesNotContain("Onboarding", item.Detail);
        });
    }

    [Fact]
    public async Task HomeActivity_CurrentProgressSnapshotsCannotHideAnOlderNotableAudit()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var notableId = Guid.CreateVersion7();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            for (var index = 0; index < 600; index++)
            {
                var job = HistoryJob(owner, "listening-history.resolve", DurableJobState.Succeeded, "succeeded", now);
                db.Jobs.Add(job);
                db.AuditEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ActorUserId = owner,
                    Category = "job-progress",
                    Action = "history-resolution-current",
                    Outcome = "running",
                    CreatedAt = now.AddSeconds(-1),
                    SubjectType = "job",
                    SubjectId = job.Id.ToString("D")
                });
            }
            db.AuditEvents.Add(new()
            {
                Id = notableId,
                ActorUserId = owner,
                Category = "playlist",
                Action = "refreshed",
                Outcome = "success",
                CreatedAt = now.AddHours(-1)
            });
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var home = Assert.IsType<AdminUiActivityPage>(await Controller(factory, matches, owner).ReadHomeActivityAsync());
        Assert.Equal(notableId.ToString("N"), Assert.Single(home.Items).Id);
    }

    [Fact]
    public async Task HomeActivity_ReturnsHeadroomAfterFilteringAndKeepsProblems()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            for (var index = 0; index < 30; index++)
                db.Jobs.Add(HistoryJob(owner, index == 0 ? "listening-history.resolve" : "favorite.process",
                    index == 0 ? DurableJobState.Failed : DurableJobState.Succeeded,
                    index == 0 ? "failed" : "succeeded", now.AddMinutes(-index)));
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var home = Assert.IsType<AdminUiActivityPage>(await Controller(factory, matches, owner).ReadHomeActivityAsync());
        Assert.Equal(24, home.Items.Length);
        Assert.Equal("failed", home.Items[0].State);
        Assert.True(home.HasMore);
    }

    [Fact]
    public async Task HomeActivity_WorkWaitingForABusyMusicBrainzNeedsNoAttentionUntilALongOutage()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var waiting = HistoryJob(owner, "recording.tags.refresh", DurableJobState.RetryScheduled, "deferred", now.AddMinutes(-1));
        waiting.LastErrorCode = BusySourceWait.Code;
        waiting.LastErrorMessage = "MusicBrainz is busy; Allstarr will try again later.";
        var identify = HistoryJob(owner, "recording.musicbrainz.enrich", DurableJobState.RetryScheduled, "deferred", now.AddMinutes(-2));
        identify.LastErrorCode = BusySourceWait.Code;
        identify.LastErrorMessage = "MusicBrainz is busy; Allstarr will try again later.";
        // A day later the same work retries in the ordinary way and shows.
        var longOutage = HistoryJob(owner, "recording.musicbrainz.enrich", DurableJobState.RetryScheduled, "retry_scheduled", now.AddMinutes(-3));
        longOutage.LastErrorCode = "catalog_source_busy";
        longOutage.LastErrorMessage = "MusicBrainz has been busy or unreachable for more than a day. Allstarr will try again later.";
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            db.Jobs.AddRange(waiting, identify, longOutage);
            foreach (var job in new[] { waiting, identify })
                db.AuditEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ActorUserId = owner,
                    Category = "job-attempt",
                    Action = "attempt-completed",
                    Outcome = "deferred",
                    SubjectType = "job",
                    SubjectId = job.Id.ToString("D"),
                    CreatedAt = job.UpdatedAt,
                    DetailsJson = JsonSerializer.Serialize(new
                    {
                        jobId = job.Id,
                        jobType = job.Type,
                        attemptNumber = 1,
                        startedAtTicks = job.UpdatedAt.UtcTicks,
                        outcome = "deferred",
                        errorCode = job.LastErrorCode,
                        errorMessage = job.LastErrorMessage
                    })
                });
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var controller = Controller(factory, matches, owner);

        var home = Assert.IsType<AdminUiActivityPage>(await controller.ReadHomeActivityAsync());
        var shown = Assert.Single(home.Items);
        Assert.Equal(longOutage.Id.ToString("N"), shown.Id);
        Assert.Equal("warning", shown.Severity);

        var history = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(
            await controller.GetDashboardActivity(100, null, null)).Value);
        Assert.DoesNotContain(history.Items, item => item.Id == waiting.Id.ToString("N") || item.Id == identify.Id.ToString("N"));
        Assert.DoesNotContain(history.Items, item => item.Severity is "warning" or "error" && item.Id != longOutage.Id.ToString("N"));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var display = (await ActivityJobPresentation.ResolveAsync(db, [waiting]))[waiting.Id];
            Assert.Equal("info", display.Severity);
            Assert.Equal("MusicBrainz is busy; Allstarr will try again later.", display.Summary);
        }
    }

    [Fact]
    public async Task Activity_AJobWaitingForItsNextRunIsNamedAndNeedsNoAttention_WhileAFailedAttemptStillDoes()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        // The wanted-song job looks again later by continuing: a planned wait, with no error.
        var planned = HistoryJob(owner, allstarr.Core.Wanted.WantedSongs.JobType, DurableJobState.RetryScheduled, "deferred", now);
        var failed = HistoryJob(owner, allstarr.Core.Wanted.WantedSongs.JobType, DurableJobState.RetryScheduled, "retry_scheduled", now.AddMinutes(-1));
        failed.LastErrorCode = "source_unavailable";
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            db.Jobs.AddRange(planned, failed);
            await db.SaveChangesAsync();
        }
        await using (var db = await factory.CreateDbContextAsync())
        {
            var shown = await ActivityJobPresentation.ResolveAsync(db, [planned, failed]);
            Assert.Equal("info", shown[planned.Id].Severity);
            Assert.Equal("Look for wanted songs", shown[planned.Id].DisplayName);
            Assert.Equal("warning", shown[failed.Id].Severity);
        }
    }

    [Fact]
    public async Task Activity_HistoryResolutionUsesOneUpdatingRowAndRetainsEarlierEvents()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        Guid jobId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            var job = HistoryJob(owner, "listening-history.resolve", DurableJobState.RetryScheduled, "deferred", DateTimeOffset.UtcNow);
            job.PayloadJson = JsonSerializer.Serialize(new { Cursor = 20, Total = 100 });
            jobId = job.Id;
            db.Jobs.Add(job);
            foreach (var action in new[] { "history-resolution", "history-resolution-current" })
                db.AuditEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ActorUserId = owner,
                    Category = "job-progress",
                    Action = action,
                    Outcome = "running",
                    SubjectType = "job",
                    SubjectId = job.Id.ToString("D"),
                    CreatedAt = job.UpdatedAt,
                    DetailsJson = "{}"
                });
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var controller = Controller(factory, matches, owner);
        var page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(await controller.GetDashboardActivity()).Value);
        Assert.Equal(2, page.Items.Length);
        var row = Assert.Single(page.Items, item => item.Id == jobId.ToString("N"));
        Assert.Equal("Find imported songs", row.Label);
        Assert.Equal("20 of 100 songs checked; 80 remaining.", row.Detail);
        Assert.True(row.IsRoutine);
        Assert.Contains(page.Items, item => item.Action == "history-resolution");
        await using (var db = await factory.CreateDbContextAsync())
        {
            var job = await db.Jobs.FindAsync(jobId);
            job!.PayloadJson = JsonSerializer.Serialize(new { Cursor = 40, Total = 100 });
            await db.SaveChangesAsync();
        }
        page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(await controller.GetDashboardActivity()).Value);
        Assert.Equal("40 of 100 songs checked; 60 remaining.", Assert.Single(page.Items, item => item.Id == jobId.ToString("N")).Detail);
    }

    [Fact]
    public async Task Activity_ShowsAHistoryResolutionThatHasNotCountedItsSongsYet()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var owner = Guid.CreateVersion7();
        Guid jobId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = owner, DisplayName = "Listener", BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString("N") });
            // The job waits for the listener's library before it counts, so its payload keeps a null total.
            var job = HistoryJob(owner, "listening-history.resolve", DurableJobState.RetryScheduled, "deferred", DateTimeOffset.UtcNow);
            job.PayloadJson = """{"Cursor":0,"RetryOffset":0,"Summary":null,"ThroughputPerSecond":null,"Total":null}""";
            job.LastErrorCode = "history_resolution_library_unavailable";
            job.LastErrorMessage = "Waiting for the listener's library access.";
            jobId = job.Id;
            db.Jobs.Add(job);
            await db.SaveChangesAsync();
        }
        var matches = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory), new SystemPlatformClock(), Mock.Of<IBackendLibraryAccessResolver>());
        var controller = Controller(factory, matches, owner);
        var page = Assert.IsType<AdminUiActivityPage>(Assert.IsType<OkObjectResult>(await controller.GetDashboardActivity()).Value);
        var row = Assert.Single(page.Items, item => item.Id == jobId.ToString("N"));
        Assert.Equal("Find imported songs", row.Label);
        Assert.DoesNotContain("songs checked", row.Detail, StringComparison.Ordinal);
        Assert.NotNull(await controller.ReadHomeActivityAsync());
    }

    [Theory]
    [InlineData("Background task", "succeeded", "info", true)]
    [InlineData("History Resolution", "running", "info", true)]
    [InlineData("Record a listen", "succeeded", "info", true)]
    [InlineData("Update playlist", "waiting", "info", true)]
    [InlineData("Background task", "deferred", "warning", false)]
    [InlineData("Background task", "RetryScheduled", "error", false)]
    [InlineData("Background task", "failed", "info", false)]
    [InlineData("Background task", "unhealthy", "info", false)]
    [InlineData("Health check", "passed", "info", false)]
    public void HomeActivity_RoutineFlagPreservesProblems(string label, string state, string severity, bool expected)
    {
        var item = new AdminUiActivityItem("one", "job", "System", label, state, "Result", DateTimeOffset.UtcNow, Severity: severity);
        Assert.Equal(expected, item.IsRoutine);
    }
    [Theory]
    [InlineData("track-match.rematch", "succeeded", "info", true)]
    [InlineData("automatic.review", "rematched", "info", true)]
    [InlineData("recording.odesli.enrich", "succeeded", "info", true)]
    [InlineData("track-match.rematch", "failed", "error", false)]
    [InlineData("automatic.review", "unresolved", "info", false)]
    [InlineData("recording.odesli.enrich", "retryscheduled", "warning", false)]
    public void Activity_RoutineMaintenanceRetainsProblems(string action, string state, string severity, bool expected)
    {
        var item = new AdminUiActivityItem("one", "job", "System", "Maintenance", state, "Result",
            DateTimeOffset.UtcNow, Severity: severity, Action: action);
        Assert.Equal(expected, item.IsRoutine);
    }

}
