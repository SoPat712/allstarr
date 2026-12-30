using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "allstarr-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.CreateVersion7();
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private readonly string _keyRingPath;

    public LegacyEnvMigrationServiceTests()
    {
        Directory.CreateDirectory(_root);
        _keyRingPath = Path.Combine(_root, "keyring.json");
        WriteKeyRing();
    }

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new TestDbContextFactory(_database.Options);
        await using var db = await _factory.CreateDbContextAsync();
        db.Users.Add(new UserRecord
        {
            Id = _userId,
            BackendType = "jellyfin",
            BackendInstanceId = "primary",
            BackendPrincipalId = "jellyfin-user-id",
            DisplayName = "Administrator",
            IsAdmin = true,
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task OperatorSettingsPreviewAndApplyShareValidationAndPersistOnce()
    {
        var service = CreateService();
        var invalid = await service.PreviewAsync(Source("CORS_ALLOWED_ORIGINS=*\nCORS_ALLOW_CREDENTIALS=true"), Actor());
        Assert.False(invalid.CanApply);
        var malformed = await service.PreviewAsync(Source("MUSICBRAINZ_BASE_URL=https://metadata.example.test/?token=private"), Actor());
        Assert.False(malformed.CanApply);
        var preview = await service.PreviewAsync(Source("CORS_ALLOWED_ORIGINS=https://player.example.test\nCORS_ALLOW_CREDENTIALS=true\nBACKEND_MUSIC_LIBRARY_IDS=Library-A\nMUSICBRAINZ_BASE_URL=https://metadata.example.test"), Actor());
        Assert.True(preview.CanApply);
        await using (var untouched = await _factory.CreateDbContextAsync()) Assert.Empty(await untouched.RuntimeSettings.ToListAsync());
        var applied = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(applied.RequiresRestart);
        Assert.Equal(4, applied.SettingsImported);
        var replay = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(replay.AlreadyApplied);
        Assert.False(replay.RequiresRestart);
        var settings = new DurableRuntimeSettingsService(_factory, new ConfigurationBuilder().Build(), new SystemPlatformClock(), new RuntimeSettingsChangeSignal());
        Assert.Equal("Library-A", (await settings.GetAsync("Backend:MusicLibraryIds")).Value);
        Assert.Equal("https://player.example.test", (await settings.GetAsync("Cors:AllowedOrigins")).Value);
    }

    [Fact]
    public async Task Preview_IsReadOnlyBoundedAndRedactsSensitiveValues()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            CACHE_LYRICS_DAYS=21
            DEEZER_ARL=never-return-this-arl
            JELLYFIN_API_KEY=never-return-this-key
            SCROBBLING_LASTFM_API_KEY=never-return-this-api-key
            SCROBBLING_LASTFM_SHARED_SECRET=never-return-this-shared-secret
            SCROBBLING_LASTFM_USERNAME=administrator
            SCROBBLING_LASTFM_SESSION_KEY=never-return-this-session
            SCROBBLING_LOCAL_TRACKS_ENABLED=true
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id","target-id","first","0 8 * * *"]]
            """), Actor());

        Assert.True(preview.CanApply);
        Assert.Equal(2, preview.ImportedSettingCount);
        Assert.Equal(2, preview.ProviderAccountCount);
        Assert.Equal(2, preview.ManualCount);
        Assert.Equal(64, preview.SourceSha256.Length);
        Assert.Equal(LegacyEnvParser.ParserVersion, preview.ParserVersion);
        Assert.Equal(64, preview.Revision.Length);
        Assert.True(preview.PreviewToken.Length >= 40);
        var deezer = Assert.Single(preview.Items, item => item.Key == "DEEZER_ARL");
        Assert.Equal(2, deezer.SourceLine);
        Assert.Null(deezer.ValuePreview);
        Assert.Equal("21", Assert.Single(preview.Items, item => item.Key == "CACHE_LYRICS_DAYS").ValuePreview);
        Assert.All(preview.Items.Where(item => item.Sensitive), item => Assert.Null(item.ValuePreview));
        Assert.Equal("retain_in_deployment", Assert.Single(preview.Items, item => item.Key == "JELLYFIN_API_KEY").Action);
        Assert.Equal("import_for_current_user", Assert.Single(preview.Items, item => item.Key == "SCROBBLING_LASTFM_SESSION_KEY").Action);
        Assert.Contains("duplicate", Assert.Single(preview.Items,
            item => item.Key == "SCROBBLING_LOCAL_TRACKS_ENABLED").Warning, StringComparison.OrdinalIgnoreCase);
        var playlist = Assert.Single(preview.PlaylistHandoffs);
        Assert.Equal("source-id", playlist.SourcePlaylistId);
        Assert.Equal("target-id", playlist.JellyfinTargetPlaylistId);
        var playlistSetting = Assert.Single(preview.Items, item => item.Key == "SPOTIFY_IMPORT_PLAYLISTS");
        Assert.Null(playlistSetting.DurableKey);
        Assert.Equal("requires_target_selection", playlistSetting.Action);

        var json = JsonSerializer.Serialize(preview);
        Assert.DoesNotContain("never-return-this-arl", json, StringComparison.Ordinal);
        Assert.DoesNotContain("never-return-this-session", json, StringComparison.Ordinal);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.RuntimeSettings.ToListAsync());
        Assert.Empty(await db.ProviderAccounts.ToListAsync());
        Assert.Empty(await db.SecretReferences.ToListAsync());
        Assert.Empty(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task Apply_V2ExplicitOnlyDefaultKeepsNaturallyCleanSongs()
    {
        var migration = CreateService();
        var preview = await migration.PreviewAsync(Source("EXPLICIT_FILTER=ExplicitOnly"), Actor());
        Assert.True(preview.CanApply);

        var result = await migration.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.Equal(1, result.SettingsImported);

        var settings = new DurableRuntimeSettingsService(_factory, new ConfigurationBuilder().Build(),
            new SystemPlatformClock(), new RuntimeSettingsChangeSignal());
        var preferences = await settings.GetPreferencesAsync(_userId);
        Assert.True(preferences.UsesHouseholdDefaults);
        Assert.Equal("ExplicitOnly", preferences.Values.ExplicitFilter);
        var filter = Enum.Parse<ExplicitFilter>(preferences.Values.ExplicitFilter);
        Assert.True(ExplicitContentFilter.ShouldIncludeSong(new Song { ExplicitContentLyrics = 0 }, filter));
        Assert.False(ExplicitContentFilter.ShouldIncludeSong(new Song { ExplicitContentLyrics = 3 }, filter));
    }

    [Fact]
    public async Task Apply_KeepsAmbiguousLegacyPlaylistsAsReviewHandoffs()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id","target-id","last","0 8 * * *"]]
            """), Actor());

        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        Assert.Equal(0, result.SettingsImported);
        Assert.Equal(1, result.PlaylistHandoffsPending);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.RuntimeSettings.ToListAsync());
        Assert.Empty(await db.PlaylistLinks.ToListAsync());
        Assert.Empty(await db.JobSchedules.ToListAsync());
    }

    [Fact]
    public async Task Apply_UsesVerifiedAdminIdentityForPlaylistLinkAndActiveScheduleWhenExplicit()
    {
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(true)));
        var preview = await service.PreviewAsync(Source("""
            BACKEND_TYPE=Jellyfin
            ALLSTARR_BACKEND_INSTANCE_ID=primary
            JELLYFIN_USER_ID=jellyfin-user-id
            SPOTIFY_API_SESSION_COOKIE=spotify-cookie
            MULTI_PROVIDER_PLAYLIST_ORDER=spotify,deezer
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id","target-id","first","0 8 * * *"]]
            """), Actor());

        Assert.True(preview.CanApply);
        Assert.Equal(0, preview.BackendIdentityCount);
        Assert.Equal(1, preview.PlaylistLinkCount);
        Assert.Equal(1, preview.ScheduleCount);
        Assert.Equal("import_playlist_link", Assert.Single(preview.PlaylistHandoffs).Action);
        Assert.Equal("retain_in_deployment",
            Assert.Single(preview.Items, item => item.Key == "JELLYFIN_USER_ID").Action);

        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        Assert.Equal(0, result.BackendIdentitiesCreated);
        Assert.Equal(1, result.PlaylistLinksCreated);
        Assert.Equal(1, result.SchedulesCreated);
        Assert.Equal(1, result.SettingsImported);
        Assert.Equal(0, result.PlaylistHandoffsPending);
        await using var db = await _factory.CreateDbContextAsync();
        var identity = Assert.Single(await db.Users.ToListAsync());
        Assert.Equal(_userId, identity.Id);
        Assert.Equal("jellyfin", identity.BackendType);
        Assert.Equal("primary", identity.BackendInstanceId);
        Assert.Equal("jellyfin-user-id", identity.BackendPrincipalId);
        Assert.True(identity.Enabled);
        Assert.True(identity.IsAdmin);
        var schedule = Assert.Single(await db.JobSchedules.ToListAsync());
        Assert.True(schedule.Enabled);
        Assert.True(schedule.NextRunAt > DateTimeOffset.UtcNow.AddMinutes(-1));
        // The first sync follows the import; it does not wait for the old schedule's next day.
        Assert.True(schedule.NextRunAt < DateTimeOffset.UtcNow.AddMinutes(20));
        Assert.Equal("0 8 * * *", schedule.CronExpression);
        var link = Assert.Single(await db.PlaylistLinks.ToListAsync());
        Assert.True(link.Enabled);
        // The listener's own playlist keeps its name, description and cover.
        Assert.False(link.SyncName);
        Assert.False(link.SyncDescription);
        Assert.False(link.SyncArtwork);
        Assert.Equal(PlaylistDestinationMode.Existing, link.DestinationMode);
        Assert.True(link.MirrorStaleEntries);
        var outcome = Assert.Single(result.PlaylistResults);
        Assert.Equal(("Discover Weekly", "linked", true), (outcome.Name, outcome.Outcome, outcome.Enabled));
        Assert.Equal(0, result.PlaylistLinksPaused);
        Assert.Equal(schedule.Id, link.ScheduleId);
        Assert.Equal("source-id", link.SourcePlaylistId);
        Assert.Equal("target-id", link.TargetPlaylistId);
        Assert.Equal("jellyfin", link.TargetProtocol);
        Assert.Equal("primary", link.TargetBackendInstanceId);
        // Before its first sync the imported link shows its version 2 name and when that sync is due.
        var firstSync = (await allstarr.Core.Playlists.PlaylistFirstSync.ReadAsync(db, [link], default))[link.Id];
        Assert.Equal("Discover Weekly", firstSync.Name);
        Assert.Equal(allstarr.Core.Playlists.PlaylistFirstSyncStates.Queued, firstSync.State);
        Assert.Equal(schedule.NextRunAt, firstSync.ScheduledAt);
        Assert.Null(firstSync.FailureCode);
        Assert.Equal("spotify", (await db.ProviderAccounts.SingleAsync()).ProviderId);
        Assert.Equal("[\"spotify\",\"deezer\"]",
            (await db.RuntimeSettings.SingleAsync()).ValueJson);
        using var provenance = JsonDocument.Parse((await db.LegacyEnvImports.SingleAsync()).ProvenanceJson);
        Assert.False(provenance.RootElement.TryGetProperty("backendIdentities", out _));
        Assert.Single(provenance.RootElement.GetProperty("playlistLinks").EnumerateArray());
        Assert.Single(provenance.RootElement.GetProperty("schedules").EnumerateArray());
        Assert.Equal(
            (await db.OnboardingStates.SingleAsync()).Id,
            provenance.RootElement.GetProperty("onboardingState")
                .GetProperty("recordId").GetGuid());
        var onboarding = await db.OnboardingStates.SingleAsync();
        Assert.Null(onboarding.CompletedAt);
        Assert.Contains(OnboardingStateService.BackendIdentityStep, onboarding.CompletedStepsJson);
        Assert.Contains(OnboardingStateService.LegacyEnvironmentStep, onboarding.CompletedStepsJson);

        var revised = await service.PreviewAsync(Source("""
            BACKEND_TYPE=Jellyfin
            ALLSTARR_BACKEND_INSTANCE_ID=primary
            JELLYFIN_USER_ID=jellyfin-user-id
            SPOTIFY_API_SESSION_COOKIE=spotify-cookie
            MULTI_PROVIDER_PLAYLIST_ORDER=spotify,deezer
            CACHE_LYRICS_DAYS=31
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id","target-id","first","0 8 * * *"]]
            """), Actor());
        Assert.Equal("conflict_existing", Assert.Single(revised.PlaylistHandoffs).Action);
        Assert.Equal(0, revised.PlaylistLinkCount);
        var revisedResult = await service.ApplyAsync(
            revised.PreviewToken, revised.Revision, true, Actor());
        Assert.Equal(0, revisedResult.PlaylistLinksCreated);
        Assert.Equal(0, revisedResult.PlaylistHandoffsPending);
        Assert.Single(await db.PlaylistLinks.ToListAsync());
        Assert.Single(await db.JobSchedules.ToListAsync());
        Assert.Equal(2, await db.LegacyEnvImports.CountAsync());
    }

    [Fact]
    public async Task Imported_backend_cannot_override_the_deployment_backend()
    {
        var service = CreateService(backend: BackendType.Jellyfin);
        var preview = await service.PreviewAsync(Source("""
            BACKEND_TYPE=Subsonic
            ALLSTARR_BACKEND_INSTANCE_ID=primary
            JELLYFIN_USER_ID=jellyfin-user-id
            """), Actor());

        var backend = Assert.Single(preview.Items, item => item.Key == "BACKEND_TYPE");
        Assert.Equal("conflict_invalid_value", backend.Action);
        Assert.Equal(0, preview.BackendIdentityCount);

        Assert.False(preview.CanApply);
        var error = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() => service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor()));
        Assert.Equal("preview_not_applicable", error.Code);

        await using var db = await _factory.CreateDbContextAsync();
        var identity = Assert.Single(await db.Users.ToListAsync());
        Assert.Equal("jellyfin", identity.BackendType);
        Assert.Equal("jellyfin-user-id", identity.BackendPrincipalId);
    }

    [Fact]
    public async Task Apply_revision_attaches_imported_schedule_to_existing_unscheduled_link()
    {
        var source = Source("""
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id","target-id","first","0 8 * * *"]]
            """);
        var spotifyAccountId = Guid.CreateVersion7();
        var linkId = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = spotifyAccountId,
                ProviderId = "spotify",
                DisplayName = "Spotify",
                OwnerUserId = _userId,
                Enabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            db.PlaylistLinks.Add(new PlaylistLinkRecord
            {
                Id = linkId,
                OwnerUserId = _userId,
                ProviderAccountId = spotifyAccountId,
                Enabled = true,
                SourceProviderId = "spotify",
                SourcePlaylistId = "source-id",
                SourcePlaylistIdHash = Sha256("source-id"),
                TargetProtocol = "jellyfin",
                TargetBackendInstanceId = "primary",
                TargetPlaylistId = "target-id",
                Mode = PlaylistLinkMode.Materialized,
                MaterializationMode = PlaylistMaterializationMode.Reconcile,
                RuleVersion = "playlist-rules-v1",
                PolicyVersion = "playlist-policy-v1",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            var auditId = Guid.CreateVersion7();
            db.AuditEvents.Add(MigrationAudit(auditId, _userId));
            db.LegacyEnvImports.Add(new LegacyEnvImportRecord
            {
                Id = Guid.CreateVersion7(),
                SourceSha256 = LegacyEnvParser.Parse(source).SourceSha256,
                SchemaVersion = "legacy-env-import-v1",
                ActorUserId = _userId,
                AuditEventId = auditId,
                AppliedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var preview = await service.PreviewAsync(source, Actor());
        Assert.Equal("attach_schedule", Assert.Single(preview.PlaylistHandoffs).Action);
        Assert.Equal(0, preview.PlaylistLinkCount);
        Assert.Equal(1, preview.ScheduleCount);

        var result = await service.ApplyAsync(
            preview.PreviewToken, preview.Revision, true, Actor());

        Assert.Equal(0, result.PlaylistLinksCreated);
        Assert.Equal(1, result.SchedulesCreated);
        await using var verification = await _factory.CreateDbContextAsync();
        var link = await verification.PlaylistLinks.SingleAsync(item => item.Id == linkId);
        var schedule = await verification.JobSchedules.SingleAsync();
        Assert.Equal(schedule.Id, link.ScheduleId);
        Assert.Equal("0 8 * * *", schedule.CronExpression);
        Assert.True(schedule.Enabled);
        Assert.Equal(2, await verification.LegacyEnvImports.CountAsync());
    }

    [Fact]
    public async Task PreviewAndApply_DuplicateAssignmentsUseLastValueAndOnlyWarnWithSourceLines()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            CACHE_LYRICS_DAYS=7
            DEEZER_ARL=first-private-value
            CACHE_LYRICS_DAYS=21
            DEEZER_ARL=second-private-value
            """), Actor());

        Assert.True(preview.CanApply);
        Assert.Equal(2, preview.Warnings.Count);
        Assert.All(preview.Warnings, warning => Assert.Contains("last active assignment", warning));
        Assert.Contains(preview.Warnings, warning => warning.Contains("CACHE_LYRICS_DAYS", StringComparison.Ordinal));
        Assert.Contains(preview.Warnings, warning => warning.Contains("DEEZER_ARL", StringComparison.Ordinal));
        var serializedPreview = JsonSerializer.Serialize(preview);
        Assert.DoesNotContain("first-private-value", serializedPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("second-private-value", serializedPreview, StringComparison.Ordinal);

        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal("21", Assert.Single(await db.RuntimeSettings.ToListAsync()).ValueJson);
        var deezer = Assert.Single(await db.ProviderAccounts.ToListAsync());
        Assert.Equal("Deezer", deezer.DisplayName);
        using var lease = await OpenSecretAsync(deezer.SecretReferenceId!.Value, null, allowShared: true);
        using var secret = JsonDocument.Parse(lease.Value);
        Assert.Equal("second-private-value", secret.RootElement.GetProperty("arl").GetString());
    }

    [Fact]
    public async Task Apply_AtomicallyCreatesSettingsDisabledAccountsAuditAndIdempotentReplay()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            CACHE_LYRICS_DAYS=30
            DEEZER_ARL=deezer-secret
            QOBUZ_USER_AUTH_TOKEN=qobuz-token
            QOBUZ_USER_ID=55
            SPOTIFY_API_SESSION_COOKIE=spotify-cookie
            SCROBBLING_LISTENBRAINZ_USER_TOKEN=personal-token
            """), Actor());

        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(result.Success);
        Assert.False(result.AlreadyApplied);
        Assert.Equal(1, result.SettingsImported);
        Assert.Equal(4, result.ProviderAccountsCreated);
        Assert.Equal(["deezer", "listenbrainz", "qobuz", "spotify"], result.CreatedProviders.Order().ToArray());
        Assert.Equal(0, result.ManualChecklistItems);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var setting = Assert.Single(await db.RuntimeSettings.ToListAsync());
            Assert.Equal("Cache:LyricsDays", setting.Key);
            Assert.Equal("30", setting.ValueJson);
            Assert.Equal("legacy-env-import", setting.Source);
            Assert.Null(setting.OwnerUserId);
            var accounts = await db.ProviderAccounts.OrderBy(item => item.ProviderId).ToListAsync();
            Assert.Equal(4, accounts.Count);
            Assert.All(accounts.Where(account => account.Scope == ProviderAccountScope.Shared), account => Assert.False(account.Enabled));
            var listenBrainz = Assert.Single(accounts, account => account.ProviderId == "listenbrainz");
            Assert.Equal("ListenBrainz", listenBrainz.DisplayName);
            Assert.Equal("Spotify", Assert.Single(accounts, account => account.ProviderId == "spotify").DisplayName);
            Assert.False(listenBrainz.Enabled);
            Assert.Equal(ProviderAccountScope.Personal, listenBrainz.Scope);
            Assert.Equal(_userId, listenBrainz.OwnerUserId);
            Assert.All(accounts, account => Assert.NotNull(account.SecretReferenceId));
            var secretReferences = await db.SecretReferences.ToDictionaryAsync(item => item.Id);
            Assert.Equal(4, secretReferences.Count);
            Assert.Equal(4, await db.SecretVersions.CountAsync());
            Assert.All(accounts.Where(account => account.Scope == ProviderAccountScope.Shared), account =>
                Assert.Null(secretReferences[account.SecretReferenceId!.Value].UserId));
            Assert.Equal(_userId, secretReferences[listenBrainz.SecretReferenceId!.Value].UserId);
            Assert.All(secretReferences.Values, reference =>
                Assert.StartsWith("provider-account:", reference.Purpose, StringComparison.Ordinal));
            var receipt = Assert.Single(await db.LegacyEnvImports.ToListAsync());
            Assert.Equal(result.SourceFingerprint, receipt.SourceSha256);
            Assert.Equal(LegacyEnvMigrationService.MigrationSchemaVersion, receipt.SchemaVersion);
            using var provenance = JsonDocument.Parse(receipt.ProvenanceJson);
            var settingProvenance = Assert.Single(
                provenance.RootElement.GetProperty("settings").EnumerateArray());
            Assert.Equal(setting.Id, settingProvenance.GetProperty("recordId").GetGuid());
            Assert.Equal(setting.Key, settingProvenance.GetProperty("key").GetString());
            var providerRecordIds = provenance.RootElement.GetProperty("providerAccounts")
                .EnumerateArray()
                .Select(item => item.GetProperty("recordId").GetGuid())
                .Order()
                .ToArray();
            Assert.Equal(accounts.Select(item => item.Id).Order().ToArray(), providerRecordIds);
            var audit = Assert.Single(await db.AuditEvents.ToListAsync());
            Assert.Equal(audit.Id, receipt.AuditEventId);
            Assert.Equal("legacy-env.apply", audit.Action);
            Assert.DoesNotContain("secret", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cookie", audit.DetailsJson, StringComparison.OrdinalIgnoreCase);

            var qobuz = Assert.Single(accounts, item => item.ProviderId == "qobuz");
            using var lease = await OpenSecretAsync(
                qobuz.SecretReferenceId!.Value, null, allowShared: true);
            using var secret = JsonDocument.Parse(lease.Value);
            Assert.Equal("qobuz-token", secret.RootElement.GetProperty("userAuthToken").GetString());
            Assert.Equal("55", secret.RootElement.GetProperty("userId").GetString());

            using var listenBrainzLease = await OpenSecretAsync(
                listenBrainz.SecretReferenceId!.Value, _userId);
            using var listenBrainzSecret = JsonDocument.Parse(listenBrainzLease.Value);
            Assert.Equal("personal-token", listenBrainzSecret.RootElement.GetProperty("token").GetString());
        }

        var replay = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(replay.AlreadyApplied);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(4, await verify.ProviderAccounts.CountAsync());
        Assert.Single(await verify.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task Apply_ImportsLastFmBundleIntoCurrentUsersEncryptedAccountOnly()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            SCROBBLING_LASTFM_API_KEY=lastfm-api
            SCROBBLING_LASTFM_SHARED_SECRET=lastfm-secret
            SCROBBLING_LASTFM_USERNAME=administrator
            SCROBBLING_LASTFM_PASSWORD=legacy-password
            SCROBBLING_LASTFM_SESSION_KEY=lastfm-session
            """), Actor());

        Assert.All(preview.Items, item => Assert.Equal("import_for_current_user", item.Action));
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        Assert.Equal(["lastfm"], result.CreatedProviders);
        Assert.DoesNotContain("lastfm-session", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        await using var db = await _factory.CreateDbContextAsync();
        var account = Assert.Single(await db.ProviderAccounts.ToListAsync());
        Assert.Equal(ProviderAccountScope.Personal, account.Scope);
        Assert.Equal(_userId, account.OwnerUserId);
        Assert.False(account.Enabled);
        Assert.Equal("Last.fm", account.DisplayName);
        using var lease = await OpenSecretAsync(account.SecretReferenceId!.Value, _userId);
        using var secret = JsonDocument.Parse(lease.Value);
        Assert.Equal("lastfm-api", secret.RootElement.GetProperty("apiKey").GetString());
        Assert.Equal("lastfm-secret", secret.RootElement.GetProperty("sharedSecret").GetString());
        Assert.Equal("administrator", secret.RootElement.GetProperty("username").GetString());
        Assert.Equal("legacy-password", secret.RootElement.GetProperty("password").GetString());
        Assert.Equal("lastfm-session", secret.RootElement.GetProperty("sessionKey").GetString());
    }

    [Theory]
    [InlineData("CACHE_LYRICS_DAYS=not-a-number")]
    [InlineData("QOBUZ_USER_AUTH_TOKEN=token-without-user-id")]
    [InlineData("SPOTIFY_API_SESSION_COOKIE=cookie\nSPOTIFY_API_SESSION_COOKIE_SET_DATE=not-a-date")]
    [InlineData("BACKEND_TYPE=unsupported")]
    [InlineData("JELLYFIN_URL=not-a-url")]
    public async Task Apply_ServerSideRejectsBlockedPreviews(string source)
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source(source), Actor());
        Assert.False(preview.CanApply);

        var error = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor()));
        Assert.Equal("preview_not_applicable", error.Code);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.RuntimeSettings.ToListAsync());
        Assert.Empty(await db.ProviderAccounts.ToListAsync());
        Assert.Empty(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task Apply_RequiresConfirmationAndExactSubmittedRevision()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("CACHE_LYRICS_DAYS=30"), Actor());

        var confirmation = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ApplyAsync(preview.PreviewToken, preview.Revision, false, Actor()));
        Assert.Equal("confirmation_required", confirmation.Code);
        var revision = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ApplyAsync(preview.PreviewToken, new string('0', 64), true, Actor()));
        Assert.Equal("revision_mismatch", revision.Code);
    }

    [Fact]
    public async Task Reset_DiscardsOnlyOwnedUnappliedPreview()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(
            Source("CACHE_LYRICS_DAYS=30"),
            Actor());

        var ownerError = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ResetPreviewAsync(
                preview.PreviewToken,
                Actor() with { SessionId = "other-session" }));
        Assert.Equal("preview_owner_mismatch", ownerError.Code);

        await service.ResetPreviewAsync(preview.PreviewToken, Actor());
        var reset = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ApplyAsync(
                preview.PreviewToken,
                preview.Revision,
                true,
                Actor()));
        Assert.Equal("preview_invalid", reset.Code);

        var appliedPreview = await service.PreviewAsync(
            Source("CACHE_LYRICS_DAYS=31"),
            Actor());
        await service.ApplyAsync(
            appliedPreview.PreviewToken,
            appliedPreview.Revision,
            true,
            Actor());
        var applied = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ResetPreviewAsync(appliedPreview.PreviewToken, Actor()));
        Assert.Equal("preview_applied", applied.Code);
    }

    [Fact]
    public async Task Apply_RejectsWrongSessionAndChangedRevisionWithoutWriting()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("CACHE_LYRICS_DAYS=30"), Actor());
        var wrongActor = Actor() with { SessionId = "different-session" };
        var ownerError = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ApplyAsync(preview.PreviewToken, preview.Revision, true, wrongActor));
        Assert.Equal("preview_owner_mismatch", ownerError.Code);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.RuntimeSettings.Add(new RuntimeSettingRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = null,
                Key = "Cache:SearchResultsMinutes",
                ValueType = RuntimeSettingValueType.Integer,
                ValueJson = "5",
                Source = "concurrent-change",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            await db.SaveChangesAsync();
        }

        var stateError = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() =>
            service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor()));
        Assert.Equal("state_changed", stateError.Code);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.DoesNotContain(await verify.RuntimeSettings.ToListAsync(), item => item.Key == "Cache:LyricsDays");
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task Apply_RollsBackStagedSettingsWhenSecretCannotBeStored()
    {
        var service = CreateService(maxSecretBytes: 16);
        var preview = await service.PreviewAsync(Source("""
            CACHE_LYRICS_DAYS=30
            DEEZER_ARL=this-secret-is-far-too-long-for-the-test-store
            """), Actor());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor()));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.RuntimeSettings.ToListAsync());
        Assert.Empty(await db.ProviderAccounts.ToListAsync());
        Assert.Empty(await db.SecretReferences.ToListAsync());
        Assert.Empty(await db.AuditEvents.ToListAsync());
        Assert.Empty(await db.LegacyEnvImports.ToListAsync());
    }

    [Fact]
    public async Task Preview_ExistingTargetsAreSkippedWithoutBlockingOtherImports()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = Guid.CreateVersion7(),
                ProviderId = "deezer",
                DisplayName = "Existing",
                Enabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            DEEZER_ARL=do-not-overwrite
            CACHE_LYRICS_DAYS=30
            """), Actor());

        Assert.True(preview.CanApply);
        Assert.Equal("kept_existing", Assert.Single(preview.ProviderAccounts).Action);
        Assert.Equal(1, preview.ImportedSettingCount);

        var result = await service.ApplyAsync(
            preview.PreviewToken,
            preview.Revision,
            true,
            Actor());
        Assert.Equal(1, result.SettingsImported);
        Assert.Equal(0, result.ProviderAccountsCreated);
        Assert.Equal(1, result.ProviderAccountsSkipped);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Contains(await verify.RuntimeSettings.ToListAsync(), item => item.Key == "Cache:LyricsDays");
        Assert.Single(await verify.ProviderAccounts.Where(item => item.ProviderId == "deezer").ToListAsync());
    }

    [Fact]
    public async Task Apply_IsIdempotentAcrossFreshServiceInstancesByAuditFingerprint()
    {
        const string source = "CACHE_LYRICS_DAYS=30";
        var firstService = CreateService();
        var firstPreview = await firstService.PreviewAsync(Source(source), Actor());
        await firstService.ApplyAsync(firstPreview.PreviewToken, firstPreview.Revision, true, Actor());

        var restarted = CreateService();
        var restartedPreview = await restarted.PreviewAsync(Source(source), Actor());
        Assert.True(restartedPreview.CanApply);
        var replay = await restarted.ApplyAsync(
            restartedPreview.PreviewToken,
            restartedPreview.Revision,
            true,
            Actor());
        Assert.True(replay.AlreadyApplied);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.RuntimeSettings.ToListAsync());
        Assert.Single(await db.AuditEvents.ToListAsync());
        Assert.Single(await db.LegacyEnvImports.ToListAsync());
    }

    [Fact]
    public async Task ChangedSourceGetsNewReviewRevisionWithoutDuplicatingDurableRecords()
    {
        var service = CreateService();
        var first = await service.PreviewAsync(Source("""
            CACHE_LYRICS_DAYS=30
            DEEZER_ARL=first-secret
            """), Actor());
        await service.ApplyAsync(first.PreviewToken, first.Revision, true, Actor());

        var changed = await service.PreviewAsync(Source("""
            CACHE_LYRICS_DAYS=45
            DEEZER_ARL=changed-secret
            """), Actor());

        Assert.NotEqual(first.Revision, changed.Revision);
        var kept = Assert.Single(changed.Items, item => item.Key == "CACHE_LYRICS_DAYS");
        Assert.Equal("kept_existing", kept.Action);
        Assert.Equal("Already saved in Allstarr. The saved value is kept, so this one is not used.", kept.Reason);
        Assert.Equal("kept_existing", Assert.Single(changed.ProviderAccounts).Action);
        // A value kept as it is needs nobody, so it is neither a conflict nor something the person must look at.
        Assert.Empty(changed.Conflicts);
        Assert.True(changed.CanApply);
        var result = await service.ApplyAsync(changed.PreviewToken, changed.Revision, true, Actor());
        Assert.Equal(0, result.SettingsImported);
        Assert.Equal(0, result.ProviderAccountsCreated);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.RuntimeSettings.ToListAsync());
        Assert.Single(await db.ProviderAccounts.ToListAsync());
        Assert.Equal(2, await db.LegacyEnvImports.CountAsync());
    }

    [Fact]
    public async Task Apply_ConcurrentServiceInstancesUseOneDurableSourceReceipt()
    {
        const string source = "CACHE_LYRICS_DAYS=30";
        var first = CreateService();
        var second = CreateService();
        var firstPreview = await first.PreviewAsync(Source(source), Actor());
        var secondPreview = await second.PreviewAsync(Source(source), Actor());

        var results = await Task.WhenAll(
            first.ApplyAsync(firstPreview.PreviewToken, firstPreview.Revision, true, Actor()),
            second.ApplyAsync(secondPreview.PreviewToken, secondPreview.Revision, true, Actor()));

        Assert.Single(results, result => !result.AlreadyApplied);
        Assert.Single(results, result => result.AlreadyApplied);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.RuntimeSettings.ToListAsync());
        Assert.Single(await db.LegacyEnvImports.ToListAsync());
        Assert.Single(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task Database_EnforcesReceiptSourceUniquenessAndActorForeignKey()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("CACHE_LYRICS_DAYS=30"), Actor());
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        await using (var duplicate = await _factory.CreateDbContextAsync())
        {
            var auditId = Guid.CreateVersion7();
            duplicate.AuditEvents.Add(MigrationAudit(auditId, _userId));
            duplicate.LegacyEnvImports.Add(new LegacyEnvImportRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = _userId,
                SourceSha256 = result.SourceFingerprint,
                SchemaVersion = LegacyEnvMigrationService.MigrationSchemaVersion,
                AuditEventId = auditId,
                ResultJson = JsonSerializer.Serialize(result),
                AppliedAt = DateTimeOffset.UtcNow
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
        }

        var unknownUserId = Guid.CreateVersion7();
        await using var crossed = await _factory.CreateDbContextAsync();
        var crossedAuditId = Guid.CreateVersion7();
        crossed.AuditEvents.Add(MigrationAudit(crossedAuditId, unknownUserId));
        crossed.LegacyEnvImports.Add(new LegacyEnvImportRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = unknownUserId,
            SourceSha256 = new string('b', 64),
            SchemaVersion = LegacyEnvMigrationService.MigrationSchemaVersion,
            AuditEventId = crossedAuditId,
            ResultJson = JsonSerializer.Serialize(result),
            AppliedAt = DateTimeOffset.UtcNow
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => crossed.SaveChangesAsync());
    }

    private LegacyEnvMigrationService CreateService(
        int maxSecretBytes = 65536,
        BackendType backend = BackendType.Jellyfin,
        ILegacyAccountVerifier? verifier = null,
        allstarr.Core.ManagedFiles.LegacyMediaInventory? mediaInventory = null,
        allstarr.Core.ManagedFiles.LegacyMediaImport? mediaImport = null,
        allstarr.Core.Playlists.IBackendPlaylistTargetResolver? playlistTargets = null,
        Microsoft.Extensions.Logging.ILogger<LegacyEnvMigrationService>? logger = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:LyricsDays"] = "14",
            ["Cache:SearchResultsMinutes"] = "1"
        }).Build();
        var clock = new SystemPlatformClock();
        var signal = new RuntimeSettingsChangeSignal();
        var settings = new DurableRuntimeSettingsService(_factory, configuration, clock, signal);
        var options = new SecretStoreOptions { KeyRingPath = _keyRingPath, MaxSecretBytes = maxSecretBytes };
        var secrets = new EncryptedSecretStore(
            _factory,
            new FileSecretKeyRingProvider(options),
            options,
            clock);
        return new LegacyEnvMigrationService(
            _factory,
            settings,
            secrets,
            clock,
            new BackendSelectionAuthority(
                backend,
                backend.ToString(),
                "test-deployment",
                true,
                false,
                null), accountVerifier: verifier, mediaInventory: mediaInventory, mediaImport: mediaImport,
            playlistTargets: playlistTargets, logger: logger);
    }

    private EncryptedSecretStore CreateSecretStore(int maxSecretBytes = 65536)
    {
        var options = new SecretStoreOptions { KeyRingPath = _keyRingPath, MaxSecretBytes = maxSecretBytes };
        return new EncryptedSecretStore(
            _factory,
            new FileSecretKeyRingProvider(options),
            options,
            new SystemPlatformClock());
    }

    private async Task<SecretLease> OpenSecretAsync(
        Guid referenceId, Guid? userId, bool allowShared = false)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var purpose = await db.SecretReferences.AsNoTracking()
            .Where(item => item.Id == referenceId)
            .Select(item => item.Purpose)
            .SingleAsync();
        return await CreateSecretStore().OpenAsync(
            referenceId,
            new SecretAccessContext(userId, purpose, allowShared));
    }

    private LegacyEnvMigrationActor Actor() => new(
        "admin-session",
        _userId,
        "migration-correlation");

    private static AuditEventRecord MigrationAudit(Guid id, Guid actorUserId) => new()
    {
        Id = id,
        ActorUserId = actorUserId,
        Category = "configuration-migration",
        Action = "legacy-env.apply",
        Outcome = "succeeded",
        CorrelationId = $"migration-{id:N}",
        DetailsJson = "{}",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static byte[] Source(string value) => Encoding.UTF8.GetBytes(value);
    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private void WriteKeyRing()
    {
        File.WriteAllText(_keyRingPath, JsonSerializer.Serialize(new
        {
            activeKeyId = "test-key",
            keys = new Dictionary<string, string>
            {
                ["test-key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        }));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_keyRingPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<AllstarrDbContext> options)
        : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AllstarrDbContext(options));
    }
}
