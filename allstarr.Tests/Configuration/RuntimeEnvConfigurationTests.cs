using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Models.Settings;
using allstarr.Providers.Spotify;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace allstarr.Tests;

[Collection(nameof(EnvironmentVariableCollection))]
public sealed class RuntimeEnvConfigurationTests : IDisposable
{
    private readonly string _envFilePath = Path.Combine(
        Path.GetTempPath(),
        $"allstarr-runtime-{Guid.NewGuid():N}.env");

    [Theory]
    [InlineData("SPOTIFY_LYRICS_API_URL")]
    [InlineData("SpotifyApi__LyricsApiUrl")]
    public void MapEnvVarToConfiguration_IgnoresRetiredSpotifySidecar(string key) =>
        Assert.Empty(RuntimeEnvConfiguration.MapEnvVarToConfiguration(key, "http://obsolete.example.test"));

    [Theory]
    [InlineData("SPOTIFY_API_ENABLED")]
    [InlineData("SpotifyApi__Enabled")]
    [InlineData("MUSICBRAINZ_ENABLED")]
    [InlineData("MusicBrainz__Enabled")]
    public void MapEnvVarToConfiguration_IgnoresDuplicateSourceSwitch(string key) =>
        Assert.Empty(RuntimeEnvConfiguration.MapEnvVarToConfiguration(key, "false"));

    [Fact]
    public void MapEnvVarToConfiguration_MapsFlatKeyToNestedConfigKey()
    {
        var mappings = RuntimeEnvConfiguration
            .MapEnvVarToConfiguration("CACHE_LYRICS_DAYS", "7")
            .ToList();

        var mapping = Assert.Single(mappings);
        Assert.Equal("Cache:LyricsDays", mapping.Key);
        Assert.Equal("7", mapping.Value);
    }

    [Theory]
    [InlineData("PLAYBACK_LASTFM_SIMILAR_ENABLED", "Playback:LastFmSimilarEnabled")]
    [InlineData("PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED", "Playback:ListenBrainzSimilarEnabled")]
    [InlineData("PLAYBACK_DEEZER_SIMILAR_ENABLED", "Playback:DeezerSimilarEnabled")]
    public void MapEnvVarToConfiguration_MapsSimilarFallbackSettings(
        string environmentKey,
        string configurationKey)
    {
        var mapping = Assert.Single(RuntimeEnvConfiguration.MapEnvVarToConfiguration(environmentKey, "false"));
        Assert.Equal(configurationKey, mapping.Key);
        Assert.Equal("false", mapping.Value);
    }

    [Theory]
    [InlineData("BACKEND_MUSIC_LIBRARY_IDS", "Backend:MusicLibraryIds")]
    [InlineData("ADMIN_BASE_PATH", "Admin:BasePath")]
    [InlineData("ADMIN_OIDC_ENABLED", "Admin:Oidc:Enabled")]
    [InlineData("ADMIN_OIDC_AUTHORITY", "Admin:Oidc:Authority")]
    [InlineData("ADMIN_OIDC_CLIENT_ID", "Admin:Oidc:ClientId")]
    [InlineData("ADMIN_OIDC_CLIENT_SECRET", "Admin:Oidc:ClientSecret")]
    [InlineData("ADMIN_OIDC_PUBLIC_URL", "Admin:Oidc:PublicUrl")]
    [InlineData("ADMIN_OIDC_DISPLAY_NAME", "Admin:Oidc:DisplayName")]
    public void MapEnvVarToConfiguration_MapsAdminBootstrap(string environmentKey, string configurationKey)
    {
        var mapping = Assert.Single(RuntimeEnvConfiguration.MapEnvVarToConfiguration(environmentKey, "value"));
        Assert.Equal(configurationKey, mapping.Key);
        Assert.Equal("value", mapping.Value);
    }

    [Theory]
    [InlineData("MUSICBRAINZ_SOURCE_ID", "MusicBrainz:SourceId")]
    [InlineData("MUSICBRAINZ_BASE_URL", "MusicBrainz:BaseUrl")]
    [InlineData("MUSICBRAINZ_SECOND_BASE_URL", "MusicBrainz:SecondBaseUrl")]
    [InlineData("MUSICBRAINZ_RATE_LIMIT_MS", "MusicBrainz:RateLimitMs")]
    [InlineData("MUSICBRAINZ_AUTHORIZED_USER_AGENT_OVERRIDE", "MusicBrainz:AuthorizedUserAgentOverride")]
    public void MapEnvVarToConfiguration_MapsCanonicalCatalogSource(
        string environmentKey,
        string configurationKey)
    {
        var mapping = Assert.Single(RuntimeEnvConfiguration
            .MapEnvVarToConfiguration(environmentKey, "value"));

        Assert.Equal(configurationKey, mapping.Key);
        Assert.Equal("value", mapping.Value);
    }

    [Theory]
    [InlineData("MUSIC_SERVICE", "SquidWTF")]
    [InlineData("Jellyfin__MusicService", "SquidWTF")]
    [InlineData("Subsonic__MusicService", "SquidWTF")]
    [InlineData("SPOTIFY_API_RATE_LIMIT_DELAY_MS", "soon")]
    [InlineData("SpotifyApi__RateLimitDelayMs", "soon")]
    [InlineData("SPOTIFY_API_CACHE_DURATION_MINUTES", "an hour")]
    [InlineData("SPOTIFY_API_PREFER_ISRC_MATCHING", "maybe")]
    [InlineData("SPOTIFY_IMPORT_MATCHING_INTERVAL_HOURS", "a day")]
    [InlineData("DOWNLOAD_MODE", "Everything")]
    [InlineData("Jellyfin__DownloadMode", "Everything")]
    [InlineData("Subsonic__DownloadMode", "Everything")]
    [InlineData("CACHE_PLAYLIST_IMAGES_HOURS", "a week")]
    [InlineData("Cache__PlaylistImagesHours", "a week")]
    [InlineData("DEBUG_REDACT_SENSITIVE_REQUEST_VALUES", "false")]
    [InlineData("Debug__RedactSensitiveRequestValues", "false")]
    public void RetiredSetting_InAnOldEnvironmentChangesNothing(string key, string value)
    {
        File.WriteAllText(_envFilePath, $"{key}={value}\nCACHE_LYRICS_DAYS=20\n");
        var configuration = new ConfigurationManager();

        RuntimeEnvConfiguration.AddDotEnvOverrides(configuration, _envFilePath);

        AssertDefaults<JellyfinSettings>("Jellyfin");
        AssertDefaults<SubsonicSettings>("Subsonic");
        AssertDefaults<SpotifyApiSettings>("SpotifyApi");
        AssertDefaults<SpotifyImportSettings>("SpotifyImport");
        Assert.Equal(20, configuration.GetSection("Cache").Get<CacheSettings>()!.LyricsDays);

        void AssertDefaults<T>(string section) where T : new() => Assert.Equal(
            JsonSerializer.Serialize(new T()), JsonSerializer.Serialize(configuration.GetSection(section).Get<T>() ?? new T()));
    }

    [Fact]
    public void MapEnvVarToConfiguration_MapsSharedBackendKeysToBothSections()
    {
        var mappings = RuntimeEnvConfiguration
            .MapEnvVarToConfiguration("STORAGE_MODE", "Permanent")
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(2, mappings.Count);
        Assert.Equal("Jellyfin:StorageMode", mappings[0].Key);
        Assert.Equal("Permanent", mappings[0].Value);
        Assert.Equal("Subsonic:StorageMode", mappings[1].Key);
        Assert.Equal("Permanent", mappings[1].Value);
    }

    [Fact]
    public void MapEnvVarToConfiguration_IgnoresComposeOnlyMountKeys()
    {
        var mappings = RuntimeEnvConfiguration
            .MapEnvVarToConfiguration("DOWNLOAD_PATH", "./downloads")
            .ToList();

        Assert.Empty(mappings);
    }

    [Theory]
    [InlineData("MULTI_PROVIDER_METADATA_ORDER")]
    [InlineData("MULTI_PROVIDER_DOWNLOAD_ORDER")]
    [InlineData("MULTI_PROVIDER_STREAMING_ORDER")]
    [InlineData("MULTI_PROVIDER_PLAYLIST_ORDER")]
    [InlineData("MULTI_PROVIDER_LYRICS_ORDER")]
    [InlineData("MULTI_PROVIDER_ENABLED_SEARCH")]
    [InlineData("MULTI_PROVIDER_ENABLED_PLAYLIST")]
    [InlineData("MULTI_PROVIDER_DISABLED_PROVIDERS")]
    [InlineData("EXTENSION_REPOSITORIES")]
    public void MapEnvVarToConfiguration_MapsFlatPlatformKeys(string key)
    {
        var mappings = RuntimeEnvConfiguration
            .MapEnvVarToConfiguration(key, "value")
            .ToList();

        var mapping = Assert.Single(mappings);
        Assert.Equal(key, mapping.Key);
        Assert.Equal("value", mapping.Value);
    }

    [Fact]
    public void LoadDotEnvOverrides_StripsQuotesAndSupportsDoubleUnderscoreKeys()
    {
        File.WriteAllText(
            _envFilePath,
            """
            SPOTIFY_API_SESSION_COOKIE="secret-cookie"
            Admin__EnableEnvExport=true
            """);

        var overrides = RuntimeEnvConfiguration.LoadDotEnvOverrides(_envFilePath);

        Assert.Equal("secret-cookie", overrides["SpotifyApi:SessionCookie"]);
        Assert.Equal("true", overrides["Admin:EnableEnvExport"]);
    }

    [Fact]
    public void AddDotEnvOverrides_OverridesEarlierConfigurationValues()
    {
        File.WriteAllText(_envFilePath, "CACHE_LYRICS_DAYS=7\n");

        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:LyricsDays"] = "24"
        });

        RuntimeEnvConfiguration.AddDotEnvOverrides(configuration, _envFilePath);

        Assert.Equal(7, configuration.GetValue<int>("Cache:LyricsDays"));
    }

    [Fact]
    public void LoadDotEnvOverrides_DoesNotReplaceDeploymentOwnedAliasDestination()
    {
        File.WriteAllText(_envFilePath, "APPLE_DOWNLOAD_URL=http://legacy-gamdl:8000\n");

        var overrides = RuntimeEnvConfiguration.LoadDotEnvOverrides(
            _envFilePath,
            new HashSet<string>(["AppleDownload:BaseUrl"], StringComparer.OrdinalIgnoreCase));

        Assert.DoesNotContain("AppleDownload:BaseUrl", overrides);
    }

    [Fact]
    public void ResolveBackendSelection_reports_process_authority_and_dotenv_conflict()
    {
        var root = Path.Combine(Path.GetTempPath(), $"allstarr-backend-{Guid.NewGuid():N}");
        var contentRoot = Path.Combine(root, "app");
        Directory.CreateDirectory(contentRoot);
        File.WriteAllText(Path.Combine(root, ".env"), "BACKEND_TYPE=Subsonic\n");
        var priorNested = Environment.GetEnvironmentVariable("Backend__Type");
        var priorFlat = Environment.GetEnvironmentVariable("BACKEND_TYPE");
        try
        {
            Environment.SetEnvironmentVariable("Backend__Type", "Jellyfin");
            Environment.SetEnvironmentVariable("BACKEND_TYPE", null);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Backend:Type"] = "Jellyfin"
                })
                .Build();

            var selection = RuntimeEnvConfiguration.ResolveBackendSelection(
                configuration,
                new HostEnvironment(contentRoot));

            Assert.Equal("Jellyfin", selection.EffectiveValue);
            Assert.Equal("process-environment", selection.Source);
            Assert.True(selection.IsExplicitDeploymentValue);
            Assert.True(selection.HasConflictingDotEnvValue);
            Assert.Equal("Subsonic", selection.ConflictingDotEnvValue);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Backend__Type", priorNested);
            Environment.SetEnvironmentVariable("BACKEND_TYPE", priorFlat);
            Directory.Delete(root, recursive: true);
        }
    }

    public void Dispose()
    {
        if (File.Exists(_envFilePath))
        {
            File.Delete(_envFilePath);
        }
    }

    private sealed class HostEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "allstarr.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new PhysicalFileProvider(contentRoot);
    }
}

[CollectionDefinition(nameof(EnvironmentVariableCollection), DisableParallelization = true)]
public sealed class EnvironmentVariableCollection;
