using System.Text;
using allstarr.Core.Configuration;
using allstarr.Core.Settings;

namespace allstarr.Tests;

public sealed class LegacyEnvParserTests
{
    [Theory]
    [InlineData("SPOTIFY_API_ENABLED")]
    [InlineData("SpotifyApi__Enabled")]
    [InlineData("MUSICBRAINZ_ENABLED")]
    [InlineData("MusicBrainz__Enabled")]
    public void SourceAvailabilitySwitchIsLeftForReview(string key)
    {
        var entry = Assert.Single(Parse(key + "=false").Entries);
        Assert.Equal(LegacyEnvDisposition.IgnoredDeprecated, entry.Disposition);
        Assert.Null(entry.DurableKey);
        Assert.Contains("source", entry.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("lrclib,binilyrics,lyricsplus")]
    [InlineData("lrclib,BiniLyrics,lyricsplus")]
    public void LegacyLyricsOrderOmitsRemovedSourceAndPreservesRemainingOrder(string order)
    {
        var entry = Assert.Single(Parse("MULTI_PROVIDER_LYRICS_ORDER=" + order).Entries);
        Assert.Equal("Providers:LyricsOrder", entry.DurableKey);
        Assert.Equal("lrclib,lyricsplus", entry.Value);
    }

    [Theory]
    [InlineData("CORS__ALLOWED_ORIGINS", "https://player.example.test", "Cors:AllowedOrigins")]
    [InlineData("CORS_ALLOW_CREDENTIALS", "false", "Cors:AllowCredentials")]
    [InlineData("BACKEND_MUSIC_LIBRARY_IDS", "Library-A", "Backend:MusicLibraryIds")]
    [InlineData("DEBUG_LOG_ALL_REQUESTS", "true", "Debug:LogAllRequests")]
    [InlineData("MUSICBRAINZ_BASE_URL", "https://musicbrainz.org", "MusicBrainz:BaseUrl")]
    public void OperatorValuesAreImportedOnceInsteadOfRemainingInTheEnvironment(string key, string value, string target)
    {
        var entry = Assert.Single(Parse(key + "=" + value).Entries);
        Assert.Equal(LegacyEnvDisposition.DurableSetting, entry.Disposition);
        Assert.Equal(target, entry.DurableKey);
    }

    [Theory]
    [InlineData("MUSICBRAINZ_USERNAME", "retired-fixture")]
    [InlineData("MUSICBRAINZ_PASSWORD", "private-fixture")]
    [InlineData("JELLYFIN_CLIENT_USERNAME", "retired-fixture")]
    [InlineData("DEBUG_REDACT_SENSITIVE_REQUEST_VALUES", "false")]
    [InlineData("ADMIN_OIDC_CLIENT_SECRET", "private-fixture")]
    public void RetiredCredentialsAndUnsafeLoggingAreExplicitlyLeftForReview(string key, string value)
    {
        var entry = Assert.Single(Parse(key + "=" + value).Entries);
        Assert.Equal(LegacyEnvDisposition.IgnoredDeprecated, entry.Disposition);
        Assert.Null(entry.DurableKey);
        Assert.NotEmpty(entry.Reason);
    }

    [Fact]
    public void Parse_ClassifiesEveryKeyAndKeepsSecretsOutOfPreviewMetadata()
    {
        var document = Parse("""
            DEEZER_ARL=deezer-secret
            DEEZER_QUALITY=FLAC
            QOBUZ_USER_AUTH_TOKEN=qobuz-secret
            QOBUZ_USER_ID=42
            SPOTIFY_API_SESSION_COOKIE=spotify-secret
            SPOTIFY_API_SESSION_COOKIE_SET_DATE=2026-01-01T00:00:00Z
            JELLYFIN_URL=http://jellyfin:8096
            JELLYFIN_API_KEY=backend-secret
            SCROBBLING_LASTFM_SESSION_KEY=personal-secret
            MUSIC_SERVICE=Deezer
            UNKNOWN_TOKEN=unknown-secret
            """);

        Assert.Equal(11, document.Entries.Count);
        AssertEntry(document, "DEEZER_ARL", LegacyEnvDisposition.ProviderAccount, "create_disabled_if_missing", true);
        AssertEntry(document, "DEEZER_QUALITY", LegacyEnvDisposition.DurableSetting, "import_if_absent", false);
        AssertEntry(document, "JELLYFIN_URL", LegacyEnvDisposition.DeploymentChecklist, "retain_in_deployment", false);
        AssertEntry(document, "JELLYFIN_API_KEY", LegacyEnvDisposition.DeploymentChecklist, "retain_in_deployment", true);
        AssertEntry(document, "SCROBBLING_LASTFM_SESSION_KEY", LegacyEnvDisposition.PerUserManual, "per_user_manual", true);
        AssertEntry(document, "MUSIC_SERVICE", LegacyEnvDisposition.DurableSetting, "import_if_absent", false);
        AssertEntry(document, "UNKNOWN_TOKEN", LegacyEnvDisposition.Unknown, "manual_review", true);
        Assert.DoesNotContain("deezer-secret", document.SourceSha256, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_RetiresSpotifySidecarEndpointAndImportsAppleEndpoint()
    {
        var document = Parse("""
            SPOTIFY_LYRICS_API_URL=http://spotify-lyrics:8080
            APPLE_DOWNLOAD_URL=http://apple-gateway:8000
            """);

        AssertEntry(document, "SPOTIFY_LYRICS_API_URL", LegacyEnvDisposition.IgnoredDeprecated,
            "deprecated_manual_review", false);
        AssertEntry(document, "APPLE_DOWNLOAD_URL", LegacyEnvDisposition.DurableSetting,
            "import_if_absent", false);
        Assert.Null(document.Entries.Single(item => item.Key == "SPOTIFY_LYRICS_API_URL").DurableKey);
        Assert.Equal("AppleDownload:BaseUrl",
            document.Entries.Single(item => item.Key == "APPLE_DOWNLOAD_URL").DurableKey);
    }

    [Fact]
    public void EveryDurableAliasTargetsARegisteredRuntimeSetting()
    {
        Assert.All(LegacyEnvParser.DurableAliasTargets, key =>
            Assert.True(RuntimeSettingCatalog.Definitions.ContainsKey(key),
                $"Legacy migration targets unsupported runtime setting '{key}'."));
    }

    [Fact]
    public void Parse_RejectsIncompleteProviderBundlesAndIgnoresEmptyValues()
    {
        var document = Parse("""
            DEEZER_ARL=
            DEEZER_ARL_FALLBACK=fallback-only
            QOBUZ_USER_AUTH_TOKEN=token-only
            SPOTIFY_API_SESSION_COOKIE=
            SPOTIFY_API_SESSION_COOKIE_SET_DATE=2026-01-01
            """);

        AssertEntry(document, "DEEZER_ARL", LegacyEnvDisposition.ProviderAccount, "ignore_empty", true);
        AssertEntry(document, "DEEZER_ARL_FALLBACK", LegacyEnvDisposition.ProviderAccount, "conflict_incomplete", true);
        AssertEntry(document, "QOBUZ_USER_AUTH_TOKEN", LegacyEnvDisposition.ProviderAccount, "conflict_incomplete", true);
        AssertEntry(document, "SPOTIFY_API_SESSION_COOKIE", LegacyEnvDisposition.ProviderAccount, "ignore_empty", true);
        AssertEntry(document, "SPOTIFY_API_SESSION_COOKIE_SET_DATE", LegacyEnvDisposition.ProviderAccount, "conflict_incomplete", true);
    }

    [Fact]
    public void Parse_PreservesPlaylistHandoffWithoutDiscardingIdentifiers()
    {
        var document = Parse("""
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","spotify-source-id","jellyfin-target-id","last","0 6 * * 1","legacy-user"]]
            """);

        var playlist = Assert.Single(document.Playlists);
        AssertEntry(document, "SPOTIFY_IMPORT_PLAYLISTS", LegacyEnvDisposition.PlaylistHandoff,
            "requires_target_selection", true);
        Assert.Equal("Discover Weekly", playlist.Name);
        Assert.Equal("spotify-source-id", playlist.SourcePlaylistId);
        Assert.Equal("jellyfin-target-id", playlist.JellyfinTargetPlaylistId);
        Assert.Equal("last", playlist.LocalTracksPosition);
        Assert.Equal("0 6 * * 1", playlist.SyncSchedule);
        Assert.True(playlist.HasLegacyOwner);
        Assert.Equal("requires_target_selection", playlist.Action);
    }

    [Fact]
    public void Parse_AcceptsTwoFieldAndCompactFirstLastPlaylistHandoffs()
    {
        var document = Parse("""
            SPOTIFY_IMPORT_PLAYLISTS=[["Two fields","source-1"],["Compact","source-2","last"],["Compact schedule","source-3","first","0 7 * * *","legacy-owner"]]
            """);

        Assert.Collection(document.Playlists,
            item =>
            {
                Assert.Equal("source-1", item.SourcePlaylistId);
                Assert.Equal(string.Empty, item.JellyfinTargetPlaylistId);
                Assert.Equal("first", item.LocalTracksPosition);
                Assert.False(item.HasLegacyOwner);
            },
            item =>
            {
                Assert.Equal("source-2", item.SourcePlaylistId);
                Assert.Equal(string.Empty, item.JellyfinTargetPlaylistId);
                Assert.Equal("last", item.LocalTracksPosition);
            },
            item =>
            {
                Assert.Equal("first", item.LocalTracksPosition);
                Assert.Equal("0 7 * * *", item.SyncSchedule);
                Assert.True(item.HasLegacyOwner);
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData("SPOTIFY_IMPORT_PLAYLISTS=[]")]
    public void Parse_ConvertsTheOlderIdAndNameListsLikeVersionTwoWhenThePlaylistListIsEmpty(string newerList)
    {
        var document = Parse($"""
            {newerList}
            SPOTIFY_IMPORT_PLAYLIST_IDS=source-a, source-b,,source-c
            SPOTIFY_IMPORT_PLAYLIST_NAMES=Discover Weekly,Release Radar
            SPOTIFY_IMPORT_PLAYLIST_LOCAL_TRACKS_POSITIONS=last,first
            """);

        Assert.Equal(
            new[] { ("Discover Weekly", "source-a", "last"), ("Release Radar", "source-b", "first"), ("source-c", "source-c", "first") },
            document.Playlists.Select(item => (item.Name, item.SourcePlaylistId, item.LocalTracksPosition)).ToArray());
        Assert.All(document.Playlists, item =>
        {
            Assert.Equal(string.Empty, item.JellyfinTargetPlaylistId);
            Assert.Equal("0 8 * * *", item.SyncSchedule);
            Assert.False(item.HasLegacyOwner);
        });
        AssertEntry(document, "SPOTIFY_IMPORT_PLAYLIST_IDS", LegacyEnvDisposition.PlaylistHandoff, "requires_target_selection", false);
        AssertEntry(document, "SPOTIFY_IMPORT_PLAYLIST_NAMES", LegacyEnvDisposition.IgnoredDeprecated, "read_with_playlist_ids", false);
        AssertEntry(document, "SPOTIFY_IMPORT_PLAYLIST_LOCAL_TRACKS_POSITIONS", LegacyEnvDisposition.IgnoredDeprecated,
            "read_with_playlist_ids", false);
    }

    [Fact]
    public void Parse_IgnoresTheOlderListsWhenThePlaylistListHasEntries()
    {
        var document = Parse("""
            SPOTIFY_IMPORT_PLAYLISTS=[["Current","current-source"]]
            SPOTIFY_IMPORT_PLAYLIST_IDS=old-source
            SPOTIFY_IMPORT_PLAYLIST_NAMES=Old
            """);

        Assert.Equal("current-source", Assert.Single(document.Playlists).SourcePlaylistId);
        AssertEntry(document, "SPOTIFY_IMPORT_PLAYLIST_IDS", LegacyEnvDisposition.IgnoredDeprecated, "deprecated_manual_review", false);
        AssertEntry(document, "SPOTIFY_IMPORT_PLAYLIST_NAMES", LegacyEnvDisposition.IgnoredDeprecated, "deprecated_manual_review", false);
    }

    [Fact]
    public void Parse_UsesEveryDocumentedClassificationBucket()
    {
        var document = Parse("""
            POSTGRES_DB=allstarr
            ADMIN__ENABLE_ENV_EXPORT=false
            CORS__ALLOWED_ORIGINS=https://example.test
            VALKEY_MAX_MEMORY=512mb
            SPOTIFY_API_SESSION_COOKIES={"legacy-user":"secret"}
            EXTENSION_REPOSITORIES=https://example.test/registry.json
            SPOTIFY_IMPORT_SYNC_WINDOW_HOURS=2
            REDIS_DATA_PATH=./redis-data
            UNKNOWN_SETTING=value
            """);

        foreach (var key in new[] { "POSTGRES_DB", "ADMIN__ENABLE_ENV_EXPORT" })
            AssertEntry(document, key, LegacyEnvDisposition.DeploymentChecklist, "retain_in_deployment", false);
        AssertEntry(document, "CORS__ALLOWED_ORIGINS", LegacyEnvDisposition.DurableSetting, "import_if_absent", false);
        AssertEntry(document, "SPOTIFY_API_SESSION_COOKIES", LegacyEnvDisposition.PerUserManual, "per_user_manual", true);
        foreach (var key in new[] { "SPOTIFY_IMPORT_SYNC_WINDOW_HOURS", "VALKEY_MAX_MEMORY", "REDIS_DATA_PATH" })
            AssertEntry(document, key, LegacyEnvDisposition.IgnoredDeprecated, "deprecated_manual_review", false);
        AssertEntry(document, "EXTENSION_REPOSITORIES", LegacyEnvDisposition.ExtensionRegistry, "import_registry", true);
        AssertEntry(document, "UNKNOWN_SETTING", LegacyEnvDisposition.Unknown, "manual_review", false);
    }

    [Fact]
    public void Parse_FlagsInvalidSpotifyCookieDate()
    {
        var document = Parse("""
            SPOTIFY_API_SESSION_COOKIE=shared-cookie
            SPOTIFY_API_SESSION_COOKIE_SET_DATE=not-a-date
            """);

        AssertEntry(document, "SPOTIFY_API_SESSION_COOKIE_SET_DATE", LegacyEnvDisposition.ProviderAccount,
            "conflict_invalid_value", true);
    }

    [Theory]
    [InlineData("BACKEND_TYPE=unsupported", "BACKEND_TYPE")]
    [InlineData("Backend__Type=", "Backend__Type")]
    [InlineData("JELLYFIN_URL=jellyfin:8096", "JELLYFIN_URL")]
    [InlineData("SUBSONIC_URL=https://user:password@example.test", "SUBSONIC_URL")]
    public void Parse_FlagsInvalidBackendConfiguration(string source, string key)
    {
        var document = Parse(source);

        AssertEntry(document, key, LegacyEnvDisposition.DeploymentChecklist,
            "conflict_invalid_value", false);
    }

    [Theory]
    [InlineData("NOT AN ASSIGNMENT", "KEY=VALUE")]
    [InlineData("SPOTIFY_IMPORT_PLAYLISTS=not-json", "invalid JSON")]
    [InlineData("SPOTIFY_IMPORT_PLAYLISTS=[[\"name\",\"\",\"target\"]]", "are required")]
    [InlineData("SPOTIFY_IMPORT_PLAYLISTS=[[\"name\",\"source\",\"target\",\"first\",\"not-a-cron\"]]", "sync schedule")]
    public void Parse_RejectsAmbiguousOrInvalidInput(string source, string expected)
    {
        var error = Assert.Throws<LegacyEnvParseException>(() => Parse(source));
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_ATolerantReadKeepsEveryPlaylistItCanRead()
    {
        const string source = "CACHE_LYRICS_DAYS=\"21\" # three weeks\nstray words\n" +
            "SPOTIFY_IMPORT_PLAYLISTS=[[\"Good\",\"one\",\"target\"],[\"Nameless\",\"\"],[\"Number\",5],[\"Odd time\",\"two\",\"target-2\",\"first\",\"whenever\"]]";

        var document = LegacyEnvParser.Parse(System.Text.Encoding.UTF8.GetBytes(source), tolerant: true);

        Assert.Equal("21", document.Entries.Single(item => item.Key == "CACHE_LYRICS_DAYS").Value);
        Assert.Equal(["one", "two"], document.Playlists.Select(item => item.SourcePlaylistId));
        Assert.Equal("0 8 * * *", document.Playlists[1].SyncSchedule);
        Assert.Equal(4, document.Skipped.Count);
        Assert.DoesNotContain(document.Skipped, item => item.Contains("stray", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_DuplicateAssignmentsUseTheLastActiveValueAndRecordSourceLines()
    {
        var document = Parse("""
            CACHE_LYRICS_DAYS=7
            SPOTIFY_IMPORT_PLAYLISTS=[["Old","old-source"]]
            # SPOTIFY_IMPORT_PLAYLISTS=[["Commented","ignored-source"]]
            CACHE_LYRICS_DAYS=30
            SPOTIFY_IMPORT_PLAYLISTS=[["Current","current-source"]]
            """);

        Assert.Equal(2, document.Entries.Count);
        var cache = Assert.Single(document.Entries, entry => entry.Key == "CACHE_LYRICS_DAYS");
        Assert.Equal("30", cache.Value);
        Assert.Equal(4, cache.LineNumber);
        Assert.Equal([1], cache.OverriddenLineNumbers);
        var playlistEntry = Assert.Single(document.Entries, entry => entry.Key == "SPOTIFY_IMPORT_PLAYLISTS");
        Assert.Equal(5, playlistEntry.LineNumber);
        Assert.Equal([2], playlistEntry.OverriddenLineNumbers);
        var playlist = Assert.Single(document.Playlists);
        Assert.Equal("Current", playlist.Name);
        Assert.Equal("current-source", playlist.SourcePlaylistId);
    }

    [Fact]
    public void Parse_AcceptsAnExactOneMegabyteDecodedSource()
    {
        var prefix = Encoding.UTF8.GetBytes("CACHE_LYRICS_DAYS=30\n");
        var source = new byte[LegacyEnvParser.MaxBytes];
        prefix.CopyTo(source, 0);
        source[prefix.Length] = (byte)'#';
        Array.Fill(source, (byte)'x', prefix.Length + 1, source.Length - prefix.Length - 1);

        var document = LegacyEnvParser.Parse(source);

        Assert.Single(document.Entries);
        Assert.Equal(64, document.SourceSha256.Length);
    }

    private static LegacyEnvDocument Parse(string source) =>
        LegacyEnvParser.Parse(Encoding.UTF8.GetBytes(source));

    private static void AssertEntry(
        LegacyEnvDocument document,
        string key,
        LegacyEnvDisposition disposition,
        string action,
        bool sensitive)
    {
        var entry = Assert.Single(document.Entries, item => item.Key == key);
        Assert.Equal(disposition, entry.Disposition);
        Assert.Equal(action, entry.Action);
        Assert.Equal(sensitive, entry.Sensitive);
    }
}
