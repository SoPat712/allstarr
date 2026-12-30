using System.Text.Json;
using allstarr.Core.Configuration;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upgrade_AccountsAreCheckedBeforeWriterAndOnlyHealthyAccountsEnable(bool healthy)
    {
        var verifier = new UpgradeVerifier(async () =>
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Empty(await db.ProviderAccounts.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("UPDATE users SET \"DisplayName\"='Verified admin'");
            return healthy;
        });
        var service = CreateService(verifier: verifier);
        var preview = await service.PreviewAsync(Source("DEEZER_ARL=fixture-private-arl"), Actor());
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        var replay = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(replay.AlreadyApplied);
        Assert.Equal(1, verifier.Calls);
        Assert.Equal(healthy, Assert.Single(result.AccountChecks).Enabled);
        Assert.DoesNotContain("fixture-private-arl", JsonSerializer.Serialize(result));
        await using var saved = await _factory.CreateDbContextAsync();
        var account = await saved.ProviderAccounts.SingleAsync();
        Assert.Equal(healthy, account.Enabled);
        Assert.Equal(_userId, account.CreatedByUserId);
        Assert.Equal(0, account.Revision);
        Assert.NotNull(account.SecretReferenceId);
    }

    private sealed class UpgradeVerifier(Func<Task<bool>> verify) : ILegacyAccountVerifier
    {
        public int Calls;
        public async Task<LegacyAccountVerification> VerifyAsync(string providerId, Guid accountId, ReadOnlyMemory<byte> credential, CancellationToken token)
        {
            Calls++;
            return new(await verify() ? LegacyAccountCheckOutcome.Verified : LegacyAccountCheckOutcome.NotConfirmed);
        }
    }

    [Fact]
    public void Upgrade_EmptyDuplicateNeverErasesAnEarlierCredential()
    {
        var document = LegacyEnvParser.Parse(Source("DEEZER_ARL=fixture-private-arl\nDEEZER_ARL=\n"));
        Assert.Equal("fixture-private-arl", Assert.Single(document.Entries).Value);
        Assert.Equal(1, document.Entries[0].LineNumber);
        Assert.Equal([2], document.Entries[0].OverriddenLineNumbers);
    }

    [Fact]
    public async Task Upgrade_LastOrderedPlaylistKeepsItsExistingTargetAndSourceOrder()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            SPOTIFY_IMPORT_PLAYLISTS=[["Playlist","source-id","target-id","last","0 8 * * *"]]
            """), Actor());
        Assert.Equal("import_playlist_link", Assert.Single(preview.PlaylistHandoffs).Action);
        Assert.Contains("in the order Spotify has it", Assert.Single(preview.PlaylistHandoffs).Reason);
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.Equal(1, result.PlaylistLinksCreated);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal("target-id", (await db.PlaylistLinks.SingleAsync()).TargetPlaylistId);
    }

    [Fact]
    public async Task Upgrade_BackendMismatchBlocksApply()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("BACKEND_TYPE=Subsonic"), Actor());
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Conflicts, item => item.Contains("backend", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Upgrade_VerificationCannotImportAfterAdministratorRevocation()
    {
        var verifier = new UpgradeVerifier(async () =>
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE users SET \"Enabled\"=0");
            return true;
        });
        var service = CreateService(verifier: verifier);
        var preview = await service.PreviewAsync(Source("DEEZER_ARL=fixture-private-arl"), Actor());
        await Assert.ThrowsAsync<LegacyEnvMigrationException>(() => service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor()));
        await using var saved = await _factory.CreateDbContextAsync();
        Assert.Empty(await saved.ProviderAccounts.ToListAsync());
        Assert.Empty(await saved.SecretReferences.ToListAsync());
        Assert.Empty(await saved.LegacyEnvImports.ToListAsync());
    }

    [Fact]
    public async Task Upgrade_RegistryIsReviewedImportedDisabledAndReplayedOnce()
    {
        var service = CreateService();
        var bytes = Source("EXTENSION_REPOSITORIES=https://registry.example.test/index.json");
        var preview = await service.PreviewAsync(bytes, Actor());
        Assert.Equal("import_registry", Assert.Single(preview.Items).Action);
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        var restart = CreateService();
        preview = await restart.PreviewAsync(bytes, Actor());
        var replay = await restart.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(replay.AlreadyApplied);
        await using var db = await _factory.CreateDbContextAsync();
        var registry = Assert.Single(await db.ExtensionRegistries.ToListAsync());
        Assert.Equal("https://registry.example.test/index.json", registry.RegistryUrl);
        Assert.False(registry.Enabled);
    }

    [Fact]
    public void Upgrade_RetiresOldAppleEndpointAndExplainsSquidWtf()
    {
        var document = LegacyEnvParser.Parse(Source("""
            APPLE_MUSIC_AIO_URL=http://old-apple:8000
            MUSIC_SERVICE=SquidWTF
            MULTI_PROVIDER_ENABLED_SEARCH=spotify,applemusic,deezer,qobuz,squidwtf
            CACHE_SPOTIFY_MATCHED_TRACKS_DAYS=30
            CACHE_SPOTIFY_PLAYLIST_ITEMS_HOURS=168
            SQUIDWTF_QUALITY=LOSSLESS
            SQUIDWTF_MIN_REQUEST_INTERVAL_MS=200
            MAX_CONCURRENT_DOWNLOADS=2
            COMPOSE_BAKE=true
            """));
        Assert.DoesNotContain(document.Entries, item => item.Disposition == LegacyEnvDisposition.Unknown);
        Assert.Equal("setup_apple", document.Entries.Single(item => item.Key == "APPLE_MUSIC_AIO_URL").Action);
        Assert.Null(document.Entries.Single(item => item.Key == "APPLE_MUSIC_AIO_URL").DurableKey);
        Assert.Equal("choose_source", document.Entries.Single(item => item.Key == "MUSIC_SERVICE").Action);
        Assert.DoesNotContain("squidwtf", document.Entries.Single(item => item.Key == "MULTI_PROVIDER_ENABLED_SEARCH").Value);
    }

    [Fact]
    public async Task Upgrade_SettingsThisVersionNoLongerHasAreIgnoredAndTheRestIsSaved()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("""
            SPOTIFY_API_RATE_LIMIT_DELAY_MS=100
            SPOTIFY_API_CACHE_DURATION_MINUTES=60
            SPOTIFY_API_PREFER_ISRC_MATCHING=true
            SPOTIFY_IMPORT_MATCHING_INTERVAL_HOURS=24
            DOWNLOAD_MODE=Album
            CACHE_PLAYLIST_IMAGES_HOURS=168
            DEBUG_REDACT_SENSITIVE_REQUEST_VALUES=false
            CACHE_LYRICS_DAYS=20
            """), Actor());
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        await using var db = await _factory.CreateDbContextAsync();
        var saved = Assert.Single(await db.RuntimeSettings.ToListAsync());
        Assert.Equal(("Cache:LyricsDays", "20"), (saved.Key, saved.ValueJson));
    }

    [Fact]
    public void Upgrade_PublicExampleHasNoUnclassifiedKeys()
    {
        var document = LegacyEnvParser.Parse(PublicExample());
        Assert.Empty(document.Entries.Where(item => item.Disposition == LegacyEnvDisposition.Unknown).Select(item => item.Key));
    }

    [Fact]
    public async Task Upgrade_UntouchedPublicExamplePlansNoAccount()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(PublicExample(), Actor());
        Assert.Empty(preview.ProviderAccounts);
        Assert.Equal(0, preview.ProviderAccountCount);
        Assert.DoesNotContain(preview.Items, item => item.Action is "create_disabled_if_missing" or "import_for_current_user");
        var arl = preview.Items.Single(item => item.Key == "DEEZER_ARL");
        Assert.Equal("ignore_empty", arl.Action);
        Assert.StartsWith(LegacyEnvParser.PlaceholderReason, arl.Reason);
        Assert.DoesNotContain(preview.Items, item => item.ValuePreview?.Contains("your-", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("DEEZER_ARL", "your-deezer-arl-token")]
    [InlineData("JELLYFIN_API_KEY", "your-api-key-here")]
    [InlineData("SCROBBLING_LASTFM_API_KEY", "your-api-key")]
    [InlineData("SCROBBLING_LASTFM_SHARED_SECRET", "your-shared-secret")]
    [InlineData("SCROBBLING_LASTFM_PASSWORD", "your-password")]
    [InlineData("SCROBBLING_LISTENBRAINZ_USER_TOKEN", "your-token-here")]
    public void Upgrade_ExamplePlaceholderCountsAsNotSet(string key, string placeholder)
    {
        var entry = Assert.Single(LegacyEnvParser.Parse(Source($"{key}=\"{placeholder}\"")).Entries);
        Assert.Equal("", entry.Value);
        Assert.True(entry.ExamplePlaceholder);
        Assert.StartsWith(LegacyEnvParser.PlaceholderReason, entry.Reason);
    }

    [Fact]
    public async Task Upgrade_PlaceholderNeitherCreatesAnAccountNorHidesAnEarlierRealValue()
    {
        var service = CreateService();
        var placeholderOnly = await service.PreviewAsync(Source("DEEZER_ARL=your-deezer-arl-token\nSCROBBLING_LISTENBRAINZ_USER_TOKEN=your-token-here"), Actor());
        Assert.Empty(placeholderOnly.ProviderAccounts);
        Assert.Equal("ignore_empty", placeholderOnly.Items.Single(item => item.Key == "SCROBBLING_LISTENBRAINZ_USER_TOKEN").Action);

        var document = LegacyEnvParser.Parse(Source("DEEZER_ARL=fixture-private-arl\nDEEZER_ARL=your-deezer-arl-token\n"));
        Assert.Equal("fixture-private-arl", Assert.Single(document.Entries).Value);
        Assert.Equal("your-deezer-arl-token-2", Assert.Single(LegacyEnvParser.Parse(Source("DEEZER_ARL=your-deezer-arl-token-2")).Entries).Value);
    }

    private static byte[] PublicExample() =>
        File.ReadAllBytes(RepositoryFiles.PathTo("allstarr.Tests", "Fixtures", "LegacyV2", "example.env"));
}
