using allstarr.Core.Playback;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Settings;

public enum RuntimeSettingValueType { Boolean, Integer, String, StringList }
public enum RuntimeSettingOrigin { Bootstrap, Durable }

public sealed class RuntimeSettingRecord
{
    public Guid Id { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string Key { get; set; } = string.Empty;
    public RuntimeSettingValueType ValueType { get; set; }
    public string ValueJson { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public Guid? UpdatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; }
}

public sealed record RuntimeSettingWrite(string Key, string RawValue, long? ExpectedRevision = null);

public sealed record EffectiveRuntimeSetting(
    string Key,
    RuntimeSettingValueType ValueType,
    object Value,
    string NormalizedValue,
    RuntimeSettingOrigin Origin,
    long? Revision,
    string? Source,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record RuntimeSettingBatchResult(
    IReadOnlyList<EffectiveRuntimeSetting> Settings,
    long ChangeVersion);

public interface IDurableRuntimeSettings
{
    Task<EffectiveRuntimeSetting> GetAsync(string key, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, EffectiveRuntimeSetting>> GetManyAsync(
        IEnumerable<string> keys, CancellationToken cancellationToken = default);
    Task<RuntimeSettingBatchResult> ApplyBatchAsync(
        IReadOnlyList<RuntimeSettingWrite> writes, string source,
        Guid? actorUserId = null, CancellationToken cancellationToken = default);
    Task<PersonalListeningPreferences> GetPreferencesAsync(
        Guid? userId, CancellationToken cancellationToken = default);
    Task<PersonalListeningPreferences> UpdatePreferencesAsync(
        Guid userId, ListeningPreferences? overrides, string expectedRevision,
        CancellationToken cancellationToken = default);
    Task UpdateHeartActionAsync(Guid userId, string heartAction, CancellationToken cancellationToken = default);
    /// <summary>The music libraries this listener chose, or null for every library they can open, with how often the choice changed.</summary>
    Task<MyLibrariesSetting> GetMyLibrariesAsync(Guid userId, CancellationToken cancellationToken = default);
    Task UpdateMyLibrariesAsync(Guid userId, IReadOnlyList<string>? libraries, CancellationToken cancellationToken = default);
    /// <summary>The artists this listener picked to seed their mixes until they have listening history.</summary>
    Task<StartingArtistsSetting> GetStartingArtistsAsync(Guid userId, CancellationToken cancellationToken = default);
    Task UpdateStartingArtistsAsync(Guid userId, IReadOnlyList<string> names, CancellationToken cancellationToken = default);
    Task<PersonalListeningPreferences> GetManagedPreferencesAsync(
        Guid userId, Guid actorUserId, CancellationToken cancellationToken = default);
    Task<PersonalListeningPreferences> UpdateCleanOnlyLockAsync(
        Guid userId, bool locked, string expectedRevision, Guid actorUserId,
        CancellationToken cancellationToken = default);
    Task UpdateProviderModeAsync(Guid? ownerUserId, string providerId, string? mode,
        string expectedRevision, Guid actorUserId, CancellationToken cancellationToken = default);
}

public interface IRuntimeSettingsChangeSignal
{
    long Version { get; }
    event Action<long>? Changed;
}

public sealed class RuntimeSettingsChangeSignal : IRuntimeSettingsChangeSignal
{
    private long _version;
    public long Version => Interlocked.Read(ref _version);
    public event Action<long>? Changed;

    public long Publish()
    {
        var version = Interlocked.Increment(ref _version);
        if (Changed != null)
        {
            foreach (Action<long> subscriber in Changed.GetInvocationList())
            {
                try { subscriber(version); }
                catch { /* A refresh observer cannot roll back an already committed setting. */ }
            }
        }
        return version;
    }
}

public sealed record RuntimeSettingDefinition(
    string Key, RuntimeSettingValueType ValueType, string BootstrapKey,
    int? Minimum = null, int? Maximum = null, IReadOnlySet<string>? Choices = null,
    bool AllowEmpty = false, int MaximumLength = 500, string? DefaultValue = null, bool RequiresRestart = false);

public static class RuntimeSettingCatalog
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<string, RuntimeSettingDefinition> DefinitionsInternal = Build();
    public static IReadOnlyDictionary<string, RuntimeSettingDefinition> Definitions { get; } =
        new ReadOnlyDictionary<string, RuntimeSettingDefinition>(DefinitionsInternal);

    /// <summary>Whether this version has the setting. A database can hold ones it doesn't: from an earlier version that
    /// still had them, or a later one that was tried and left again.</summary>
    public static bool IsKnown(string key) => !string.IsNullOrWhiteSpace(key) &&
        (CleanOnlyLockKeys.IsLockKey(key.Trim()) || DefinitionsInternal.ContainsKey(key.Trim()));

    public static RuntimeSettingDefinition Require(string key)
    {
        if (!string.IsNullOrWhiteSpace(key) && CleanOnlyLockKeys.IsLockKey(key.Trim()))
            return new(key.Trim(), RuntimeSettingValueType.Boolean, key.Trim(), DefaultValue: "false");
        if (string.IsNullOrWhiteSpace(key) || !DefinitionsInternal.TryGetValue(key.Trim(), out var definition))
            throw new ArgumentException($"Runtime setting '{key}' is not supported.", nameof(key));
        return definition;
    }

    private static Dictionary<string, RuntimeSettingDefinition> Build()
    {
        var items = new List<RuntimeSettingDefinition>();
        void Bool(string key, string? bootstrap = null) => items.Add(new(key, RuntimeSettingValueType.Boolean, bootstrap ?? key));
        void Int(string key, int min, int max, string? bootstrap = null) => items.Add(new(key, RuntimeSettingValueType.Integer, bootstrap ?? key, min, max));
        void Text(string key, string[] choices, bool allowEmpty = false) =>
            items.Add(new(key, RuntimeSettingValueType.String, key,
                Choices: choices.ToHashSet(Comparer), AllowEmpty: allowEmpty));
        items.AddRange(OperatorSettingPolicy.Definitions);
        items.Add(new(allstarr.Core.ClientApi.ClientApiAvailability.SettingKey, RuntimeSettingValueType.Boolean,
            allstarr.Core.ClientApi.ClientApiAvailability.SettingKey, DefaultValue: "false"));
        items.Add(new("Mixes:PublishToApps", RuntimeSettingValueType.Boolean, "Mixes:PublishToApps", DefaultValue: "true"));
        // An extension runs with access to the household's accounts, so new code arrives by itself only when somebody asks for it.
        items.Add(new(allstarr.Core.Extensions.ExtensionControlPlaneService.UpdateNewExtensionsKey, RuntimeSettingValueType.Boolean,
            allstarr.Core.Extensions.ExtensionControlPlaneService.UpdateNewExtensionsKey, DefaultValue: "false"));
        // New releases leaves live, remix and compilation releases out unless the household switches them on.
        foreach (var key in new[] { allstarr.Core.Releases.ReleaseSettingKeys.IncludeLive, allstarr.Core.Releases.ReleaseSettingKeys.IncludeRemixes,
                     allstarr.Core.Releases.ReleaseSettingKeys.IncludeCompilations })
            items.Add(new(key, RuntimeSettingValueType.Boolean, key, DefaultValue: "false"));
        // Follows only list new releases unless someone chooses to add them, so nothing arrives that nobody asked for.
        items.Add(new(allstarr.Core.Releases.ReleaseSettingKeys.NewReleaseAction, RuntimeSettingValueType.String,
            allstarr.Core.Releases.ReleaseSettingKeys.NewReleaseAction, DefaultValue: allstarr.Core.Releases.ReleaseFollowRule.Notify,
            Choices: new HashSet<string>([allstarr.Core.Releases.ReleaseFollowRule.Notify, allstarr.Core.Releases.ReleaseFollowRule.AddToLibrary], StringComparer.Ordinal)));
        items.Add(new(allstarr.Core.Releases.ReleaseSettingKeys.AddTypes, RuntimeSettingValueType.StringList,
            allstarr.Core.Releases.ReleaseSettingKeys.AddTypes, DefaultValue: "album,ep,single"));
        // What the daily check for a new version last heard, and the version an administrator said "Not now" to.
        items.Add(new(NewVersionCheck.PublishedKey, RuntimeSettingValueType.String, NewVersionCheck.PublishedKey,
            MaximumLength: NewVersionCheck.PublishedMaximumLength, DefaultValue: "[]"));
        items.Add(new(NewVersionCheck.HiddenKey, RuntimeSettingValueType.String, NewVersionCheck.HiddenKey,
            AllowEmpty: true, MaximumLength: 100, DefaultValue: ""));
        items.Add(new("Promotion:Roots", RuntimeSettingValueType.String, "Promotion:Roots", MaximumLength: 4000, DefaultValue: "[]"));
        items.Add(new("Storage:BackupEnabled", RuntimeSettingValueType.Boolean, "Storage:BackupEnabled", DefaultValue: "true"));
        items.Add(new("Storage:BackupTimeUtc", RuntimeSettingValueType.String, "Storage:BackupTimeUtc", MaximumLength: 5, DefaultValue: "03:00"));
        items.Add(new("Storage:BackupDirectory", RuntimeSettingValueType.String, "Storage:BackupDirectory", AllowEmpty: true, MaximumLength: 2000, DefaultValue: ""));
        items.Add(new("Storage:BackupDailyRetentionCount", RuntimeSettingValueType.Integer, "Storage:BackupDailyRetentionCount", 1, 90, DefaultValue: "14"));
        items.Add(new("Storage:BackupWeeklyRetentionCount", RuntimeSettingValueType.Integer, "Storage:BackupWeeklyRetentionCount", 0, 52, DefaultValue: "8"));
        items.Add(new("Storage:BackupRetentionCount", RuntimeSettingValueType.Integer, "Storage:BackupRetentionCount", 1, 1000, DefaultValue: "10"));
        foreach (var field in new[] { "BaseUrl", "KeyReference" })
            items.Add(new("AudioMuse:" + field, RuntimeSettingValueType.String, "AudioMuse:" + field,
                AllowEmpty: true, MaximumLength: field == "BaseUrl" ? 2048 : 36, DefaultValue: ""));
        foreach (var reference in new[] { "Odesli:ApiKeyReference", "MusicLink:ApiKeyReference", "SongPort:ApiKeyReference" })
            items.Add(new(reference, RuntimeSettingValueType.String, reference,
                AllowEmpty: true, MaximumLength: 36, DefaultValue: "", RequiresRestart: true));
        items.Add(new("Admin:Oidc:Enabled", RuntimeSettingValueType.Boolean, "Admin:Oidc:Enabled", DefaultValue: "false", RequiresRestart: true));
        foreach (var field in new[] { "Authority", "ClientId", "PublicUrl", "DisplayName", "ClientSecretReference" })
            items.Add(new("Admin:Oidc:" + field, RuntimeSettingValueType.String, "Admin:Oidc:" + field,
                AllowEmpty: true, MaximumLength: field is "Authority" or "PublicUrl" ? 2048 : 500,
                DefaultValue: field == "DisplayName" ? "Single sign-on" : "", RequiresRestart: true));
        // Only the dashboard's own sign-in service writes this, after checking nobody is locked out.
        items.Add(new(allstarr.Services.Admin.AdminPasswordSignInPolicy.SettingKey, RuntimeSettingValueType.Boolean,
            allstarr.Services.Admin.AdminPasswordSignInPolicy.SettingKey, DefaultValue: "true"));
        Text("Backend:Type", ["Jellyfin", "Subsonic"]);
        items.Add(new("Backend:Url", RuntimeSettingValueType.String, "Backend:Url", AllowEmpty: true, MaximumLength: 2048));
        items.Add(new("Backend:ServiceCredentialReference", RuntimeSettingValueType.String, "Backend:ServiceCredentialReference", AllowEmpty: true, MaximumLength: 40));
        Text("Backend:ServiceCredentialKind", ["user-token", "api-key"], allowEmpty: true);
        items.Add(new("Backend:ServiceUserId", RuntimeSettingValueType.String, "Backend:ServiceUserId", AllowEmpty: true, MaximumLength: 200));
        items.Add(new("Identity:BackendInstanceId", RuntimeSettingValueType.String, "Identity:BackendInstanceId", DefaultValue: "primary", MaximumLength: 200));
        Int("Cache:SearchResultsMinutes", 1, 1440); Int("Cache:PlaylistImagesHours", 1, 8760);
        items.Add(new("Cache:SearchBudgetMilliseconds", RuntimeSettingValueType.Integer, "Cache:SearchBudgetMilliseconds",
            Minimum: 100, Maximum: 30000, DefaultValue: "3500"));
        items.Add(new("Cache:SearchAppWaitMilliseconds", RuntimeSettingValueType.Integer, "Cache:SearchAppWaitMilliseconds",
            Minimum: 0, Maximum: 30000, DefaultValue: "300"));
        items.Add(new("Cache:SearchFirstAnswerMilliseconds", RuntimeSettingValueType.Integer, "Cache:SearchFirstAnswerMilliseconds",
            Minimum: 100, Maximum: 30000, DefaultValue: "1200"));
        items.Add(new("Cache:SearchBackgroundSeconds", RuntimeSettingValueType.Integer, "Cache:SearchBackgroundSeconds",
            Minimum: 1, Maximum: 120, DefaultValue: "30"));
        items.Add(new("Cache:SearchFailureCooldownSeconds", RuntimeSettingValueType.Integer, "Cache:SearchFailureCooldownSeconds",
            Minimum: 1, Maximum: 3600, DefaultValue: "300"));
        Int("Cache:LyricsDays", 1, 3650); Int("Cache:GenreDays", 1, 3650); Int("Cache:MetadataDays", 1, 3650);
        Int("Cache:OdesliLookupDays", 1, 3650); Int("Cache:ProxyImagesDays", 1, 3650);
        Int("Cache:TranscodeCacheMinutes", 1, 10080);
        Int("Cache:MediaMaximumMegabytes", 1, 1048576);
        Int("Cache:MediaMaximumEntryMegabytes", 1, 1024);
        Int("Cache:MediaCleanupFileLimit", 100, 1000000);
        items.Add(new(MediaCapacityLimits.AudioKey, RuntimeSettingValueType.Integer, MediaCapacityLimits.AudioKey, 1, 1024, DefaultValue: "2"));
        items.Add(new(MediaCapacityLimits.StreamsKey, RuntimeSettingValueType.Integer, MediaCapacityLimits.StreamsKey, 1, 64, DefaultValue: "6"));
        items.Add(new(MediaCapacityLimits.ConversionsKey, RuntimeSettingValueType.Integer, MediaCapacityLimits.ConversionsKey, 1, 16, DefaultValue: "2"));
        Text(AudioQualityPolicy.SettingKey, AudioQualityPolicy.Steps.ToArray());
        Text("Deezer:Quality", ["FLAC", "MP3_320", "MP3_128"], allowEmpty: true); Int("Deezer:MinRequestIntervalMs", 0, 60000);
        Text("Qobuz:Quality", ["FLAC", "FLAC_24_HIGH", "FLAC_24_LOW", "FLAC_16", "MP3_320"], allowEmpty: true);
        Int("Qobuz:MinRequestIntervalMs", 0, 60000);
        items.Add(new("LyricsPlus:BaseUrl", RuntimeSettingValueType.String, "LyricsPlus:BaseUrl", AllowEmpty: true));
        items.Add(new("AppleDownload:BaseUrl", RuntimeSettingValueType.String, "AppleDownload:BaseUrl", AllowEmpty: true));
        items.Add(new("AppleDownload:Quality", RuntimeSettingValueType.String, "AppleDownload:Quality", AllowEmpty: true));
        items.AddRange(ProviderOrderPolicyCatalog.Definitions.Select(item => new RuntimeSettingDefinition(
            item.SettingKey,
            RuntimeSettingValueType.StringList,
            item.BootstrapKey,
            DefaultValue: item.DefaultValue)));
        items.Add(new("Providers:EnabledSearch", RuntimeSettingValueType.StringList, "MULTI_PROVIDER_ENABLED_SEARCH"));
        items.Add(new("Providers:EnabledPlaylist", RuntimeSettingValueType.StringList, "MULTI_PROVIDER_ENABLED_PLAYLIST"));
        items.Add(new("Providers:Disabled", RuntimeSettingValueType.StringList, "MULTI_PROVIDER_DISABLED_PROVIDERS"));
        items.Add(new(ProviderUsePolicy.SettingKey, RuntimeSettingValueType.String,
            ProviderUsePolicy.SettingKey, MaximumLength: 32768, DefaultValue: "{}"));
        items.Add(new(allstarr.Core.Downloads.DownloadPacingSettings.SettingKey, RuntimeSettingValueType.String,
            allstarr.Core.Downloads.DownloadPacingSettings.SettingKey, MaximumLength: 8192, DefaultValue: "{}"));
        Bool("Library:EnableExternalPlaylists", "Jellyfin:EnableExternalPlaylists");
        Int("Matching:LocalPreferencePercent", 0, 20);
        items.Add(new("Library:PlaylistsDirectory", RuntimeSettingValueType.String, "Jellyfin:PlaylistsDirectory"));
        items.Add(new("Library:ExplicitFilter", RuntimeSettingValueType.String, "Jellyfin:ExplicitFilter",
            Choices: new HashSet<string>(["All", "ExplicitOnly", "CleanOnly"], Comparer), DefaultValue: "All"));
        items.Add(new("Playback:ShowExternalLabel", RuntimeSettingValueType.Boolean,
            "Playback:ShowExternalLabel", DefaultValue: "true"));
        items.Add(new("Playback:ShowExplicitLabel", RuntimeSettingValueType.Boolean,
            "Playback:ShowExplicitLabel", DefaultValue: "true"));
        items.Add(new(ListeningPreferenceKeys.PlaybackStart, RuntimeSettingValueType.String,
            ListeningPreferenceKeys.PlaybackStart, DefaultValue: "Balanced",
            Choices: new HashSet<string>(["FastStart", "Balanced", "BestQuality"], Comparer)));
        items.Add(new(ListeningPreferenceKeys.QualityLimit, RuntimeSettingValueType.String,
            ListeningPreferenceKeys.QualityLimit, AllowEmpty: true, DefaultValue: "",
            Choices: new HashSet<string>(AudioQualityPolicy.Steps, Comparer)));
        items.Add(new(ListeningPreferenceKeys.HeartAction, RuntimeSettingValueType.String,
            ListeningPreferenceKeys.HeartAction, DefaultValue: "keep",
            Choices: new HashSet<string>(["heart", "keep", "addToLibrary"], StringComparer.Ordinal)));
        items.Add(new(ListeningPreferenceKeys.MyLibraries, RuntimeSettingValueType.String,
            ListeningPreferenceKeys.MyLibraries, AllowEmpty: true, MaximumLength: 4000, DefaultValue: ""));
        items.Add(new(ListeningPreferenceKeys.StartingArtists, RuntimeSettingValueType.String,
            ListeningPreferenceKeys.StartingArtists, AllowEmpty: true, MaximumLength: 2100, DefaultValue: ""));
        items.Add(new("Playback:LastFmSimilarEnabled", RuntimeSettingValueType.Boolean,
            "Playback:LastFmSimilarEnabled", DefaultValue: "true"));
        items.Add(new("Playback:ListenBrainzSimilarEnabled", RuntimeSettingValueType.Boolean,
            "Playback:ListenBrainzSimilarEnabled", DefaultValue: "true"));
        items.Add(new("Playback:DeezerSimilarEnabled", RuntimeSettingValueType.Boolean,
            "Playback:DeezerSimilarEnabled", DefaultValue: "true"));
        items.Add(new("Lyrics:JellyfinWordGap", RuntimeSettingValueType.Boolean,
            "Lyrics:JellyfinWordGap", DefaultValue: "true"));
        items.Add(new("Library:DownloadMode", RuntimeSettingValueType.String, "Jellyfin:DownloadMode", Choices: new HashSet<string>(["Track", "Album"], Comparer)));
        items.Add(new("Library:StorageMode", RuntimeSettingValueType.String, "Jellyfin:StorageMode",
            Choices: new HashSet<string>(["Cache", "Permanent"], Comparer), DefaultValue: "Cache"));
        items.Add(new("Library:CacheDurationHours", RuntimeSettingValueType.Integer, "Jellyfin:CacheDurationHours",
            Minimum: 1, Maximum: 8760, DefaultValue: "72"));
        items.Add(new("ProviderAccounts:ListenersCanConnectOwnAccounts", RuntimeSettingValueType.Boolean,
            "ProviderAccounts:ListenersCanConnectOwnAccounts", DefaultValue: "true"));
        Int("SpotifyApi:CacheDurationMinutes", 1, 10080); Int("SpotifyApi:RateLimitDelayMs", 0, 60000);
        items.Add(new("SpotifyApi:PathfinderEndpoint", RuntimeSettingValueType.String, "SpotifyApi:PathfinderEndpoint", DefaultValue: SpotifyApiSettings.DefaultPathfinderEndpoint, Choices: new HashSet<string>([SpotifyApiSettings.DefaultPathfinderEndpoint, "https://api-partner.spotify.com/pathfinder/v2/query"], Comparer)));
        items.Add(new("SpotifyApi:LibraryQueryHash", RuntimeSettingValueType.String, "SpotifyApi:LibraryQueryHash", DefaultValue: SpotifyApiSettings.DefaultLibraryQueryHash));
        items.Add(new("SpotifyApi:PlaylistQueryHash", RuntimeSettingValueType.String, "SpotifyApi:PlaylistQueryHash", DefaultValue: SpotifyApiSettings.DefaultPlaylistQueryHash));
        items.Add(new("SpotifyApi:LikedSongsQueryHash", RuntimeSettingValueType.String, "SpotifyApi:LikedSongsQueryHash", DefaultValue: SpotifyApiSettings.DefaultLikedSongsQueryHash));
        items.Add(new("SpotifyApi:HomeQueryHash", RuntimeSettingValueType.String, "SpotifyApi:HomeQueryHash", DefaultValue: SpotifyApiSettings.DefaultHomeQueryHash));
        items.Add(new("SpotifyApi:HomeEndUserIntegration", RuntimeSettingValueType.String, "SpotifyApi:HomeEndUserIntegration", DefaultValue: SpotifyApiSettings.DefaultHomeEndUserIntegration));
        items.Add(new("SpotifyApi:TotpSecretsUrl", RuntimeSettingValueType.String, "SpotifyApi:TotpSecretsUrl", DefaultValue: SpotifyApiSettings.DefaultTotpSecretsUrl));
        items.Add(new("SpotifyApi:TokenEndpoint", RuntimeSettingValueType.String, "SpotifyApi:TokenEndpoint", DefaultValue: SpotifyApiSettings.DefaultTokenEndpoint, Choices: new HashSet<string>([SpotifyApiSettings.DefaultTokenEndpoint, "https://api-partner.spotify.com/api/token"], Comparer)));
        Bool("SpotifyApi:PreferIsrcMatching"); Bool("SpotifyImport:Enabled");
        Int("SpotifyImport:MatchingIntervalHours", 0, 8760);
        items.Add(new("SpotifyImport:Playlists", RuntimeSettingValueType.String,
            "SpotifyImport:Playlists", MaximumLength: 65536, AllowEmpty: true));
        Bool("Scrobbling:Enabled"); Bool("Scrobbling:LocalTracksEnabled");
        Bool("Scrobbling:SyntheticLocalPlayedSignalEnabled"); Bool("Scrobbling:LastFm:Enabled");
        Bool("Scrobbling:ListenBrainz:Enabled");
        // This is application state rather than deployment configuration. Keeping it in the
        // settings store makes first-run completion survive browsers and app restarts.
        Bool("WebUi:SetupCompleted");
        return items.Select(item => item.Key is "Cache:MediaMaximumMegabytes" or "Cache:MediaMaximumEntryMegabytes" or "Cache:MediaCleanupFileLimit"
            ? item with
            {
                RequiresRestart = true,
                DefaultValue = item.Key switch
                {
                    "Cache:MediaMaximumMegabytes" => "512",
                    "Cache:MediaMaximumEntryMegabytes" => "16",
                    _ => "10000"
                }
            } : item).ToDictionary(item => item.Key, Comparer);
    }
}

public sealed partial class DurableRuntimeSettingsService : BackgroundService, IDurableRuntimeSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDbContextFactory<AllstarrDbContext> _factory;
    private readonly IConfiguration _configuration;
    private readonly IPlatformClock _clock;
    private readonly RuntimeSettingsChangeSignal _signal;
    private readonly RuntimeSettingsLiveOptions? _liveOptions;
    private readonly ILogger<DurableRuntimeSettingsService>? _logger;
    private readonly SemaphoreSlim _refresh = new(0, 1);

    public DurableRuntimeSettingsService(IDbContextFactory<AllstarrDbContext> factory, IConfiguration configuration,
        IPlatformClock clock, RuntimeSettingsChangeSignal signal,
        RuntimeSettingsLiveOptions? liveOptions = null,
        ILogger<DurableRuntimeSettingsService>? logger = null) =>
        (_factory, _configuration, _clock, _signal, _liveOptions, _logger) =
        (factory, configuration, clock, signal, liveOptions, logger);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_liveOptions != null)
        {
            _signal.Changed += OnSettingsChanged;
            await ProjectLiveOptionsAsync(cancellationToken);
        }
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _signal.Changed -= OnSettingsChanged;
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_liveOptions == null) return;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _refresh.WaitAsync(stoppingToken);
                await ProjectLiveOptionsAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void OnSettingsChanged(long _)
    {
        try { _refresh.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task ProjectLiveOptionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _liveOptions!.ProjectAsync(this, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError(ex, "Failed to project durable runtime settings");
        }
    }

    public async Task<EffectiveRuntimeSetting> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var definition = RuntimeSettingCatalog.Require(key);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var record = await SavedOrAsync(null, () => db.RuntimeSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OwnerUserId == null && item.Key == definition.Key, cancellationToken));
        return record == null ? FromBootstrap(definition) : FromRecord(record, definition);
    }

    // A first start on a full disk leaves a database without tables. Nothing can be saved in it, so the values Allstarr
    // started with apply, and music apps still reach their media server.
    private static async Task<T> SavedOrAsync<T>(T nothing, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception) when (exception.Message.Contains("no such table", StringComparison.Ordinal))
        {
            return nothing;
        }
    }

    public async Task<IReadOnlyDictionary<string, EffectiveRuntimeSetting>> GetManyAsync(
        IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        var definitions = keys.Select(RuntimeSettingCatalog.Require).DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var canonical = definitions.Select(item => item.Key).ToArray();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var records = await SavedOrAsync([], () => db.RuntimeSettings.AsNoTracking()
            .Where(item => item.OwnerUserId == null && canonical.Contains(item.Key))
            .ToListAsync(cancellationToken));
        var byKey = records.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
        return definitions.ToDictionary(item => item.Key,
            item => byKey.TryGetValue(item.Key, out var record) ? FromRecord(record, item) : FromBootstrap(item),
            StringComparer.OrdinalIgnoreCase);
    }

    public async Task<RuntimeSettingBatchResult> ApplyBatchAsync(IReadOnlyList<RuntimeSettingWrite> writes,
        string source, Guid? actorUserId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var staged = await StageBatchAsync(db, writes, source, actorUserId, cancellationToken);
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = actorUserId,
            Category = "runtime-settings",
            Action = "runtime-settings.batch-apply",
            Outcome = "succeeded",
            CorrelationId = $"runtime-settings:{Guid.NewGuid():N}",
            DetailsJson = JsonSerializer.Serialize(new
            {
                source = source.Trim(),
                settings = staged.Select(item => new { item.Record.Key, item.Record.Revision }).ToArray()
            }, JsonOptions),
            CreatedAt = _clock.UtcNow
        });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (Exception ex) when (IsWriteConflict(ex))
        { throw new RuntimeSettingConflictException("A runtime setting changed during the update.", ex); }
        await transaction.CommitAsync(cancellationToken);
        var settings = staged.Select(item => FromRecord(item.Record, item.Definition)).ToArray();
        _liveOptions?.ApplyCommitted(settings);
        var version = _signal.Publish();
        return new(settings, version);
    }

    public async Task<IReadOnlyList<StagedRuntimeSetting>> StageBatchAsync(AllstarrDbContext db,
        IReadOnlyList<RuntimeSettingWrite> writes, string source, Guid? actorUserId = null,
        CancellationToken cancellationToken = default)
        => await StageScopedBatchAsync(db, null, writes, source, actorUserId, cancellationToken);

    private async Task<IReadOnlyList<StagedRuntimeSetting>> StageScopedBatchAsync(
        AllstarrDbContext db, Guid? ownerUserId,
        IReadOnlyList<RuntimeSettingWrite> writes, string source, Guid? actorUserId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db); ArgumentNullException.ThrowIfNull(writes);
        if (string.IsNullOrWhiteSpace(source) || source.Trim().Length > 100 ||
            !source.Trim().All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':'))
            throw new ArgumentException("A bounded source identifier is required.", nameof(source));
        if (writes.Count == 0) throw new ArgumentException("At least one setting is required.", nameof(writes));
        if (writes.Any(item => !string.IsNullOrWhiteSpace(item.Key) && CleanOnlyLockKeys.IsLockKey(item.Key.Trim())))
            throw new ArgumentException("Clean-only locks require the dedicated administrator operation.", nameof(writes));
        var duplicate = writes.GroupBy(item => RuntimeSettingCatalog.Require(item.Key).Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate != null) throw new ArgumentException($"Runtime setting '{duplicate.Key}' appears more than once.", nameof(writes));
        if (actorUserId is { } actor && !await db.Users.AnyAsync(
                item => item.Id == actor && item.Enabled, cancellationToken))
            throw new ArgumentException("The actor is not an active user.", nameof(actorUserId));

        var definitions = writes.ToDictionary(item => RuntimeSettingCatalog.Require(item.Key).Key,
            item => (Write: item, Definition: RuntimeSettingCatalog.Require(item.Key)), StringComparer.OrdinalIgnoreCase);
        if (actorUserId is { } solverActor && definitions.Keys.Any(key => key.StartsWith("ChallengeSolver:", StringComparison.Ordinal)) &&
            !await db.Users.AnyAsync(item => item.Id == solverActor && item.Enabled && item.IsAdmin, cancellationToken))
            throw new UnauthorizedAccessException("Administrator permissions required.");
        if (definitions.Keys.Any(key => DurableBackupService.PolicyKeys.Contains(key)))
        {
            if (Path.Exists(Path.Combine(Path.GetFullPath(_configuration["Storage:DataDirectory"] ?? "/app/data"), "restore-pending")))
                throw new RestorePendingException();
            if (actorUserId is { } backupActor && !await db.Users.AnyAsync(item => item.Id == backupActor && item.Enabled && item.IsAdmin, cancellationToken))
                throw new UnauthorizedAccessException("Administrator permissions required.");
        }
        var normalizedWrites = definitions.ToDictionary(item => item.Key,
            item => Normalize(item.Value.Definition, item.Value.Write.RawValue), StringComparer.OrdinalIgnoreCase);
        if (ownerUserId.HasValue && definitions.Keys.Any(key => !ListeningPreferenceKeys.Personal.Contains(key)))
            throw new ArgumentException("Personal runtime settings contain an unsupported key.", nameof(writes));
        if (definitions.Keys.Any(key => key.StartsWith("Cors:", StringComparison.Ordinal)))
        {
            var savedCors = await db.RuntimeSettings.AsNoTracking()
                .Where(item => item.OwnerUserId == null && (item.Key == "Cors:AllowedOrigins" || item.Key == "Cors:AllowCredentials"))
                .ToDictionaryAsync(item => item.Key, cancellationToken);
            string Effective(string key) => normalizedWrites.TryGetValue(key, out var write) ? write.Display :
                savedCors.TryGetValue(key, out var saved) ? ProjectStoredRecord(saved).NormalizedValue :
                _configuration[key] ?? RuntimeSettingCatalog.Require(key).DefaultValue ?? "";
            OperatorSettingPolicy.ValidateCors(Effective("Cors:AllowedOrigins"), Effective("Cors:AllowCredentials"));
        }
        var keys = definitions.Keys.ToArray();
        var existing = await db.RuntimeSettings
            .Where(item => item.OwnerUserId == ownerUserId && keys.Contains(item.Key))
            .ToDictionaryAsync(item => item.Key, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var now = _clock.UtcNow;
        var result = new List<StagedRuntimeSetting>(writes.Count);
        foreach (var (key, pair) in definitions)
        {
            var normalized = normalizedWrites[key];
            if (!existing.TryGetValue(key, out var record))
            {
                if (pair.Write.ExpectedRevision is not null) throw new RuntimeSettingConflictException($"Runtime setting '{key}' does not exist at the expected revision.");
                record = new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = ownerUserId,
                    Key = key,
                    CreatedAt = now,
                    Revision = 1
                };
                db.RuntimeSettings.Add(record);
            }
            else
            {
                if (pair.Write.ExpectedRevision is null || pair.Write.ExpectedRevision != record.Revision)
                    throw new RuntimeSettingConflictException($"Runtime setting '{key}' already exists or has a different revision.");
                db.Entry(record).Property(item => item.Revision).OriginalValue = pair.Write.ExpectedRevision.Value;
                record.Revision++;
            }
            record.ValueType = pair.Definition.ValueType; record.ValueJson = normalized.Json;
            record.Source = source.Trim(); record.UpdatedByUserId = actorUserId; record.UpdatedAt = now;
            result.Add(new(record, pair.Definition));
        }
        return result;
    }

    public async Task<PersonalListeningPreferences> GetPreferencesAsync(
        Guid? userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await RequirePreferenceScopeAsync(db, userId, cancellationToken);
        return await ReadPreferencesAsync(db, userId, cancellationToken);
    }

    public async Task UpdateHeartActionAsync(Guid userId, string heartAction, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequirePreferenceScopeAsync(db, userId, cancellationToken);
        var revision = await db.RuntimeSettings.AsNoTracking().Where(item => item.OwnerUserId == userId && item.Key == ListeningPreferenceKeys.HeartAction)
            .Select(item => (long?)item.Revision).SingleOrDefaultAsync(cancellationToken);
        await StageScopedBatchAsync(db, userId, [new(ListeningPreferenceKeys.HeartAction, heartAction, revision)], "personal-preferences", userId, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception error) when (IsWriteConflict(error))
        { throw new RuntimeSettingConflictException("Listening preferences changed during the update.", error); }
        _signal.Publish();
    }

    public async Task<MyLibrariesSetting> GetMyLibrariesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.RuntimeSettings.AsNoTracking().Where(item => item.OwnerUserId == userId && item.Key == ListeningPreferenceKeys.MyLibraries)
            .Select(item => new { item.ValueJson, item.Revision }).SingleOrDefaultAsync(cancellationToken);
        var ids = row == null ? [] : (JsonSerializer.Deserialize<string>(row.ValueJson) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        return new(ids.Length == 0 ? null : ids, row?.Revision ?? 0);
    }

    public async Task UpdateMyLibrariesAsync(Guid userId, IReadOnlyList<string>? libraries, CancellationToken cancellationToken = default)
    {
        if (libraries?.Any(id => string.IsNullOrWhiteSpace(id) || id.Contains(',')) == true)
            throw new ArgumentException("Library ids must be non-empty and contain no commas.", nameof(libraries));
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequirePreferenceScopeAsync(db, userId, cancellationToken);
        var revision = await db.RuntimeSettings.AsNoTracking().Where(item => item.OwnerUserId == userId && item.Key == ListeningPreferenceKeys.MyLibraries)
            .Select(item => (long?)item.Revision).SingleOrDefaultAsync(cancellationToken);
        var value = libraries == null ? "" : string.Join(',', libraries.Distinct(StringComparer.Ordinal));
        await StageScopedBatchAsync(db, userId, [new(ListeningPreferenceKeys.MyLibraries, value, revision)], "personal-preferences", userId, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception error) when (IsWriteConflict(error))
        { throw new RuntimeSettingConflictException("Listening preferences changed during the update.", error); }
        _signal.Publish();
    }

    public async Task<StartingArtistsSetting> GetStartingArtistsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.RuntimeSettings.AsNoTracking().Where(item => item.OwnerUserId == userId && item.Key == ListeningPreferenceKeys.StartingArtists)
            .Select(item => new { item.ValueJson, item.Revision }).SingleOrDefaultAsync(cancellationToken);
        var names = row == null ? [] : (JsonSerializer.Deserialize<string>(row.ValueJson) ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToArray();
        return new(names, row?.Revision ?? 0);
    }

    // Names are kept one per line, in the listener's order, without repeats.
    public async Task UpdateStartingArtistsAsync(Guid userId, IReadOnlyList<string> names, CancellationToken cancellationToken = default)
    {
        var cleaned = names.Select(name => name?.Trim() ?? "").ToArray();
        if (cleaned.Length > StartingArtistsSetting.Maximum || cleaned.Any(name => name.Length is 0 or > StartingArtistsSetting.MaximumNameLength ||
                name.Any(char.IsControl)))
            throw new ArgumentException($"Pick up to {StartingArtistsSetting.Maximum} artist names of 1 to {StartingArtistsSetting.MaximumNameLength} characters.", nameof(names));
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequirePreferenceScopeAsync(db, userId, cancellationToken);
        var revision = await db.RuntimeSettings.AsNoTracking().Where(item => item.OwnerUserId == userId && item.Key == ListeningPreferenceKeys.StartingArtists)
            .Select(item => (long?)item.Revision).SingleOrDefaultAsync(cancellationToken);
        var value = string.Join('\n', cleaned.Distinct(StringComparer.OrdinalIgnoreCase));
        await StageScopedBatchAsync(db, userId, [new(ListeningPreferenceKeys.StartingArtists, value, revision)], "personal-preferences", userId, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception error) when (IsWriteConflict(error))
        { throw new RuntimeSettingConflictException("Listening preferences changed during the update.", error); }
        _signal.Publish();
    }

    public async Task<PersonalListeningPreferences> UpdatePreferencesAsync(
        Guid userId, ListeningPreferences? overrides, string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty) throw new ArgumentException("A user is required.", nameof(userId));
        if (string.IsNullOrWhiteSpace(expectedRevision))
            throw new ArgumentException("An expected preferences revision is required.", nameof(expectedRevision));

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequirePreferenceScopeAsync(db, userId, cancellationToken);
        var current = await ReadPreferencesAsync(db, userId, cancellationToken);
        if (!string.Equals(current.Revision, expectedRevision, StringComparison.Ordinal))
            throw new RuntimeSettingConflictException("Listening preferences changed during the update.");

        var action = overrides == null ? "runtime-settings.personal-reset" : "runtime-settings.personal-update";
        if (overrides == null)
        {
            var personalRows = await db.RuntimeSettings
                .Where(item => item.OwnerUserId == userId && ListeningPreferenceKeys.All.Contains(item.Key))
                .ToListAsync(cancellationToken);
            db.RuntimeSettings.RemoveRange(personalRows);
        }
        else
        {
            var existingRevisions = await db.RuntimeSettings.AsNoTracking()
                .Where(item => item.OwnerUserId == userId && ListeningPreferenceKeys.All.Contains(item.Key))
                .ToDictionaryAsync(item => item.Key, item => (long?)item.Revision,
                    StringComparer.OrdinalIgnoreCase, cancellationToken);
            var writes = new List<RuntimeSettingWrite>
            {
                new RuntimeSettingWrite(ListeningPreferenceKeys.ExplicitFilter, overrides.ExplicitFilter,
                    existingRevisions.GetValueOrDefault(ListeningPreferenceKeys.ExplicitFilter)),
                new RuntimeSettingWrite(ListeningPreferenceKeys.ShowExternalLabel,
                    overrides.ShowExternalLabel.ToString(CultureInfo.InvariantCulture),
                    existingRevisions.GetValueOrDefault(ListeningPreferenceKeys.ShowExternalLabel)),
                new RuntimeSettingWrite(ListeningPreferenceKeys.ShowExplicitLabel,
                    overrides.ShowExplicitLabel.ToString(CultureInfo.InvariantCulture),
                    existingRevisions.GetValueOrDefault(ListeningPreferenceKeys.ShowExplicitLabel))
            };
            if (overrides.PlaybackStart != null)
                writes.Add(new(ListeningPreferenceKeys.PlaybackStart, overrides.PlaybackStart,
                    existingRevisions.GetValueOrDefault(ListeningPreferenceKeys.PlaybackStart)));
            if (overrides.HeartAction != null)
                writes.Add(new(ListeningPreferenceKeys.HeartAction, overrides.HeartAction,
                    existingRevisions.GetValueOrDefault(ListeningPreferenceKeys.HeartAction)));
            if (overrides.QualityLimit != null)
                writes.Add(new(ListeningPreferenceKeys.QualityLimit, overrides.QualityLimit,
                    existingRevisions.GetValueOrDefault(ListeningPreferenceKeys.QualityLimit)));
            if (overrides.ProviderModes != null)
                writes.Add(new(ProviderUsePolicy.SettingKey,
                    ProviderUsePolicy.SerializeModes(overrides.ProviderModes.Select(item =>
                        new KeyValuePair<string, ProviderUseMode>(item.Key, ProviderUsePolicy.ParseMode(item.Value)))),
                    existingRevisions.GetValueOrDefault(ProviderUsePolicy.SettingKey)));
            _ = await StageScopedBatchAsync(db, userId, writes, "personal-preferences", userId,
                cancellationToken);
        }

        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = userId,
            Category = "runtime-settings",
            Action = action,
            Outcome = "succeeded",
            CorrelationId = $"runtime-settings:{Guid.NewGuid():N}",
            DetailsJson = JsonSerializer.Serialize(new
            {
                scope = "personal",
                settings = ListeningPreferenceKeys.All.OrderBy(key => key, StringComparer.Ordinal).ToArray()
            }, JsonOptions),
            CreatedAt = _clock.UtcNow
        });

        PersonalListeningPreferences updated;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            updated = await ReadPreferencesAsync(db, userId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (IsWriteConflict(ex))
        { throw new RuntimeSettingConflictException("Listening preferences changed during the update.", ex); }
        _signal.Publish();
        return updated;
    }

    public async Task UpdateProviderModeAsync(Guid? ownerUserId, string providerId, string? mode,
        string expectedRevision, Guid actorUserId, CancellationToken cancellationToken = default)
    {
        providerId = allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(
            ProviderContractValidation.ProviderId(providerId, nameof(providerId)));
        if (mode != null) _ = ProviderUsePolicy.ParseMode(mode);
        if (string.IsNullOrWhiteSpace(expectedRevision))
            throw new ArgumentException("An expected preferences revision is required.");
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequirePreferenceScopeAsync(db, actorUserId, cancellationToken);
        await RequirePreferenceScopeAsync(db, ownerUserId, cancellationToken);
        if (ownerUserId != actorUserId && (ownerUserId.HasValue ||
            !await db.Users.AsNoTracking().AnyAsync(item => item.Id == actorUserId && item.IsAdmin && item.Enabled, cancellationToken)))
            throw new UnauthorizedAccessException("Only an administrator may change household source use.");
        var current = await ReadPreferencesAsync(db, ownerUserId, cancellationToken);
        if (current.Revision != expectedRevision)
            throw new RuntimeSettingConflictException("Source preferences changed during the update.");
        var row = await db.RuntimeSettings.SingleOrDefaultAsync(item =>
            item.OwnerUserId == ownerUserId && item.Key == ProviderUsePolicy.SettingKey, cancellationToken);
        var raw = row == null ? "{}" : (string)FromRecord(row,
            RuntimeSettingCatalog.Require(ProviderUsePolicy.SettingKey)).Value;
        var modes = ProviderUsePolicy.ParseModes(raw).ToBuilder();
        if (mode == null) modes.Remove(providerId);
        else modes[providerId] = ProviderUsePolicy.ParseMode(mode);
        var writes = new List<RuntimeSettingWrite>();
        if (ownerUserId.HasValue && modes.Count == 0)
        {
            if (row != null) db.RuntimeSettings.Remove(row);
        }
        else writes.Add(new(ProviderUsePolicy.SettingKey, ProviderUsePolicy.SerializeModes(modes), row?.Revision));
        if (ownerUserId == null && mode is not (null or "off"))
        {
            var disabledRow = await db.RuntimeSettings.SingleOrDefaultAsync(item =>
                item.OwnerUserId == null && item.Key == "Providers:Disabled", cancellationToken);
            var definition = RuntimeSettingCatalog.Require("Providers:Disabled");
            var disabled = (string[])(disabledRow == null ? FromBootstrap(definition) : FromRecord(disabledRow, definition)).Value;
            writes.Add(new("Providers:Disabled", string.Join(',', disabled.Where(item =>
                allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(item) != providerId)), disabledRow?.Revision));
        }
        if (writes.Count > 0)
            _ = await StageScopedBatchAsync(db, ownerUserId, writes, "source-use", actorUserId, cancellationToken);
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = actorUserId,
            Category = "runtime-settings",
            Action = "runtime-settings.source-use",
            Outcome = "succeeded",
            CorrelationId = $"runtime-settings:{Guid.NewGuid():N}",
            CreatedAt = _clock.UtcNow,
            DetailsJson = JsonSerializer.Serialize(new { providerId, scope = ownerUserId.HasValue ? "personal" : "household", mode }, JsonOptions)
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (IsWriteConflict(exception))
        { throw new RuntimeSettingConflictException("Source preferences changed during the update.", exception); }
        _signal.Publish();
    }

    private static async Task RequirePreferenceScopeAsync(
        AllstarrDbContext db, Guid? userId, CancellationToken cancellationToken)
    {
        if (userId.HasValue && !await db.Users.AsNoTracking().AnyAsync(
                item => item.Id == userId.Value && item.Enabled, cancellationToken))
            throw new UnauthorizedAccessException("An active user is required.");
    }

    private async Task<PersonalListeningPreferences> ReadPreferencesAsync(
        AllstarrDbContext db, Guid? userId, CancellationToken cancellationToken)
    {
        var lockKey = userId.HasValue ? CleanOnlyLockKeys.ForUser(userId.Value) : null;
        var rows = await SavedOrAsync([], () => db.RuntimeSettings.AsNoTracking()
            .Where(item => (item.OwnerUserId == null || userId.HasValue && item.OwnerUserId == userId) &&
                           (ListeningPreferenceKeys.All.Contains(item.Key) || item.OwnerUserId == null && item.Key == lockKey))
            .ToListAsync(cancellationToken));
        var lockRow = rows.SingleOrDefault(item => item.Key == lockKey);
        var cleanOnlyLocked = lockRow != null && (bool)FromRecord(lockRow, RuntimeSettingCatalog.Require(lockRow.Key)).Value;
        var householdRows = rows.Where(item => item.OwnerUserId == null && item.Key != lockKey)
            .ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
        // The lyrics order is the household's alone; a personal one saved by an earlier version no longer applies.
        var personalRows = rows.Where(item => item.OwnerUserId == userId && userId.HasValue && item.Key != ListeningPreferenceKeys.LyricsOrder)
            .ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
        var householdSettings = ListeningPreferenceKeys.All.ToDictionary(
            key => key,
            key => householdRows.TryGetValue(key, out var row)
                ? FromRecord(row, RuntimeSettingCatalog.Require(key))
                : FromBootstrap(RuntimeSettingCatalog.Require(key)),
            StringComparer.OrdinalIgnoreCase);
        var household = ToListeningPreferences(householdSettings);
        var effectiveSettings = ListeningPreferenceKeys.All.ToDictionary(
            key => key,
            key => personalRows.TryGetValue(key, out var row)
                ? FromRecord(row, RuntimeSettingCatalog.Require(key))
                : householdSettings[key],
            StringComparer.OrdinalIgnoreCase);
        var effective = ToListeningPreferences(effectiveSettings);
        if (personalRows.ContainsKey(ProviderUsePolicy.SettingKey))
            effective = effective with
            {
                ProviderModes = (household.ProviderModes ?? new Dictionary<string, string>())
                    .Concat(effective.ProviderModes ?? new Dictionary<string, string>())
                    .GroupBy(item => item.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal)
            };
        if (cleanOnlyLocked || household.ExplicitFilter == "CleanOnly") effective = effective with { ExplicitFilter = "CleanOnly" };
        return new(effective, household, personalRows.Count == 0 && !cleanOnlyLocked,
            ComputePreferencesRevision(userId, householdSettings, personalRows, lockRow))
        {
            HouseholdQuality = (string)(await GetManyAsync([AudioQualityPolicy.SettingKey], cancellationToken))[AudioQualityPolicy.SettingKey].Value,
            CleanOnlyLocked = cleanOnlyLocked,
            ProviderModeOverrides = personalRows.TryGetValue(ProviderUsePolicy.SettingKey, out var modeRow)
                ? ProviderUsePolicy.ParseModes((string)FromRecord(modeRow,
                    RuntimeSettingCatalog.Require(ProviderUsePolicy.SettingKey)).Value).ToDictionary(item => item.Key,
                    item => ProviderUsePolicy.Name(item.Value), StringComparer.Ordinal)
                : null
        };
    }

    private static ListeningPreferences ToListeningPreferences(
        IReadOnlyDictionary<string, EffectiveRuntimeSetting> settings)
    {
        var modes = ProviderUsePolicy.ParseModes((string)settings[ProviderUsePolicy.SettingKey].Value);
        return new((string)settings[ListeningPreferenceKeys.ExplicitFilter].Value,
            (bool)settings[ListeningPreferenceKeys.ShowExternalLabel].Value,
            (bool)settings[ListeningPreferenceKeys.ShowExplicitLabel].Value,
            settings[ListeningPreferenceKeys.LyricsOrder].NormalizedValue,
            modes.Count == 0 ? null : modes.ToDictionary(item => item.Key,
                item => ProviderUsePolicy.Name(item.Value), StringComparer.Ordinal),
            (string)settings[ListeningPreferenceKeys.PlaybackStart].Value,
            settings[ListeningPreferenceKeys.QualityLimit].Value is string { Length: > 0 } limit ? limit : null,
            (string)settings[ListeningPreferenceKeys.HeartAction].Value);
    }

    private static string ComputePreferencesRevision(
        Guid? userId,
        IReadOnlyDictionary<string, EffectiveRuntimeSetting> household,
        IReadOnlyDictionary<string, RuntimeSettingRecord> personal,
        RuntimeSettingRecord? cleanOnlyLock)
    {
        var input = new StringBuilder()
            .Append("user=").Append(userId?.ToString("N", CultureInfo.InvariantCulture) ?? "household");
        foreach (var key in ListeningPreferenceKeys.All.OrderBy(key => key, StringComparer.Ordinal))
        {
            var setting = household[key];
            input.Append(";h:").Append(key).Append(':').Append(setting.ValueType).Append(':')
                .Append(setting.NormalizedValue).Append(':').Append(setting.Revision?.ToString(CultureInfo.InvariantCulture) ?? "bootstrap");
            if (personal.TryGetValue(key, out var row))
                input.Append(";p:").Append(key).Append(':').Append(row.Id.ToString("N", CultureInfo.InvariantCulture))
                    .Append(':').Append(row.Revision.ToString(CultureInfo.InvariantCulture));
        }
        if (cleanOnlyLock != null)
            input.Append(";lock:").Append(cleanOnlyLock.Id.ToString("N", CultureInfo.InvariantCulture))
                .Append(':').Append(cleanOnlyLock.Revision.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(cleanOnlyLock.ValueJson);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString()))).ToLowerInvariant();
    }

    private static bool IsWriteConflict(Exception exception) =>
        DbErrors.IsTransientConflict(exception) || DbErrors.IsUniqueViolation(exception);

    public long PublishExternalCommit() => _signal.Publish();

    public long PublishExternalCommit(IReadOnlyList<EffectiveRuntimeSetting> committed)
    {
        _liveOptions?.ApplyCommitted(committed);
        return _signal.Publish();
    }

    internal static EffectiveRuntimeSetting ProjectStoredRecord(RuntimeSettingRecord record) =>
        FromRecord(record, RuntimeSettingCatalog.Require(record.Key));

    private EffectiveRuntimeSetting FromBootstrap(RuntimeSettingDefinition definition)
    {
        var bootstrapKey = ResolveBootstrapKey(definition);
        var raw = _configuration[bootstrapKey] ?? DefaultRaw(definition);
        var normalized = Normalize(definition, raw);
        return new(definition.Key, definition.ValueType, normalized.Value, normalized.Display,
            RuntimeSettingOrigin.Bootstrap, null, null, null, null);
    }

    private string ResolveBootstrapKey(RuntimeSettingDefinition definition)
    {
        if (!definition.Key.StartsWith("Library:", StringComparison.Ordinal)) return definition.BootstrapKey;
        var backend = _configuration["Backend:Type"] ?? "Jellyfin";
        return $"{(backend.Equals("Subsonic", StringComparison.OrdinalIgnoreCase) ? "Subsonic" : "Jellyfin")}:{definition.Key[8..]}";
    }

    private static EffectiveRuntimeSetting FromRecord(RuntimeSettingRecord record, RuntimeSettingDefinition definition)
    {
        if (record.ValueType != definition.ValueType) throw new InvalidOperationException($"Runtime setting '{record.Key}' has an invalid stored type.");
        var normalized = ParseStored(definition, record.ValueJson);
        return new(record.Key, record.ValueType, normalized.Value, normalized.Display, RuntimeSettingOrigin.Durable,
            record.Revision, record.Source, record.CreatedAt, record.UpdatedAt);
    }

    internal static void ValidateRawValue(string key, string raw) => Normalize(RuntimeSettingCatalog.Require(key), raw);

    /// <summary>
    /// A value typed into the dashboard is taken as written: a number with padding, a sign or a trailing control
    /// character is refused, although the stored value would have come out clean.
    /// </summary>
    internal static void ValidateTypedValue(string key, string raw)
    {
        var definition = RuntimeSettingCatalog.Require(key);
        if (definition.ValueType == RuntimeSettingValueType.Integer && !IsPlainInteger(raw))
            throw RefusedValue(definition);
        Normalize(definition, raw);
    }

    private static bool IsPlainInteger(string? raw) =>
        !string.IsNullOrEmpty(raw) && raw.Length <= 11 &&
        (raw[0] == '-' ? raw.Length > 1 && raw.Skip(1).All(char.IsAsciiDigit) : raw.All(char.IsAsciiDigit));

    /// <summary>The key under which a refused value's exception names its setting, for the caller to point at the field.</summary>
    internal const string RefusedSettingKey = "setting";

    private static ArgumentException RefusedValue(RuntimeSettingDefinition definition)
    {
        var refused = new ArgumentException(Allowed(definition));
        refused.Data[RefusedSettingKey] = definition.Key;
        return refused;
    }

    // What a refused value should have been, in words a person can act on; the internal key stays out of it.
    private static string Allowed(RuntimeSettingDefinition definition) => definition.ValueType switch
    {
        RuntimeSettingValueType.Integer => (definition.Minimum, definition.Maximum) switch
        {
            ({ } minimum, { } maximum) => $"The value must be a whole number from {minimum} to {maximum}.",
            ({ } minimum, null) => $"The value must be a whole number of at least {minimum}.",
            (null, { } maximum) => $"The value must be a whole number of at most {maximum}.",
            _ => "The value must be a whole number."
        },
        RuntimeSettingValueType.Boolean => "The value must be true or false.",
        _ when definition.Choices is { Count: > 0 } choices => $"The value must be one of: {string.Join(", ", choices.Order(StringComparer.Ordinal))}.",
        _ => $"The value must be between 1 and {definition.MaximumLength} characters long."
    };

    private static (object Value, string Display, string Json) Normalize(RuntimeSettingDefinition definition, string raw)
    {
        raw ??= string.Empty;
        return definition.ValueType switch
        {
            RuntimeSettingValueType.Boolean when bool.TryParse(raw.Trim(), out var value) => (value, value ? "true" : "false", JsonSerializer.Serialize(value, JsonOptions)),
            RuntimeSettingValueType.Integer when int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
                value >= definition.Minimum && value <= definition.Maximum => (value, value.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(value, JsonOptions)),
            RuntimeSettingValueType.StringList => NormalizeList(definition, raw),
            RuntimeSettingValueType.String => NormalizeString(definition, raw),
            _ => throw RefusedValue(definition)
        };
    }

    private static (object Value, string Display, string Json) NormalizeString(RuntimeSettingDefinition definition, string raw)
    {
        var value = definition.Key == PublicListenerAddress.Key ? PublicListenerAddress.Normalize(raw) : raw.Trim();
        if (definition.Key == ListeningPreferenceKeys.PlaybackStart)
            value = definition.Choices!.FirstOrDefault(choice => choice.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value;
        if (definition.Key == ProviderUsePolicy.SettingKey)
        {
            if (value.Length > definition.MaximumLength) throw new ArgumentException("Too many source use modes.");
            value = ProviderUsePolicy.SerializeModes(ProviderUsePolicy.ParseModes(value));
        }
        OperatorSettingPolicy.Validate(definition.Key, value);
        if (value.Length == 0 && definition.AllowEmpty)
            return (string.Empty, string.Empty, JsonSerializer.Serialize(string.Empty, JsonOptions));
        if (value.Length == 0 || value.Length > definition.MaximumLength ||
            definition.Choices is { Count: > 0 } && !definition.Choices.Contains(value))
            throw RefusedValue(definition);
        if (definition.Key is "Backend:ServiceCredentialReference" or "Admin:Oidc:ClientSecretReference" && (!Guid.TryParseExact(value, "D", out var reference) || reference == Guid.Empty))
            throw new ArgumentException("The backend credential reference must identify an encrypted service credential.");
        if (definition.Key is "LyricsPlus:BaseUrl" or "Backend:Url" &&
            !allstarr.Core.Operations.OutboundRequestGuard.TryCreateConfiguredServiceUri(value, out _, out _))
            throw new ArgumentException($"The {(definition.Key == "Backend:Url" ? "media-server" : "LyricsPlus")} URL must be an HTTP or HTTPS service URL without credentials, query or fragment.");
        if (definition.Key == "Library:PlaylistsDirectory" &&
            (value is "." or ".." || value.Contains('/') || value.Contains('\\') || value.Contains('\0')))
            throw new ArgumentException("Library:PlaylistsDirectory must be a single safe directory name.");
        if (definition.Key.StartsWith("SpotifyApi:", StringComparison.Ordinal) && definition.Key.EndsWith("QueryHash", StringComparison.Ordinal) &&
            (value.Length != 64 || !value.All(Uri.IsHexDigit)))
            throw new ArgumentException("Spotify query hashes must contain exactly 64 hexadecimal characters.");
        if (definition.Key == "SpotifyApi:TotpSecretsUrl" &&
            (!Uri.TryCreate(value, UriKind.Absolute, out var secretsUri) || secretsUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(secretsUri.UserInfo)))
            throw new ArgumentException("The public TOTP secrets URL must use HTTPS without credentials.");
        var canonical = definition.Choices?.FirstOrDefault(item => item.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value;
        return (canonical, canonical, JsonSerializer.Serialize(canonical, JsonOptions));
    }

    private static (object Value, string Display, string Json) NormalizeList(
        RuntimeSettingDefinition definition,
        string raw)
    {
        string[] parts;
        if (raw.TrimStart().StartsWith('[')) parts = JsonSerializer.Deserialize<string[]>(raw, JsonOptions) ?? [];
        else parts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var values = parts.Select(item => item.Trim().ToLowerInvariant())
            .Where(item => item.Length > 0 && !RetiredProviderSettings.IsRetired(item))
            .ToArray();
        if (values.Length > 64 || values.Any(item => item.Length > 100 || !item.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')) ||
            values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
            throw new ArgumentException("A provider list contains an invalid or duplicate provider ID.");
        var json = JsonSerializer.Serialize(values, JsonOptions);
        if (json.Length > 4096) throw new ArgumentException("A provider list exceeds the durable setting size limit.");
        return (values, string.Join(',', values), json);
    }

    private static (object Value, string Display, string Json) ParseStored(RuntimeSettingDefinition definition, string json)
    {
        try
        {
            return definition.ValueType switch
            {
                RuntimeSettingValueType.Boolean => Normalize(definition, JsonSerializer.Deserialize<bool>(json, JsonOptions).ToString()),
                RuntimeSettingValueType.Integer => Normalize(definition, JsonSerializer.Deserialize<int>(json, JsonOptions).ToString(CultureInfo.InvariantCulture)),
                RuntimeSettingValueType.String => Normalize(definition, JsonSerializer.Deserialize<string>(json, JsonOptions) ?? string.Empty),
                RuntimeSettingValueType.StringList => NormalizeList(definition, json),
                _ => throw new InvalidOperationException()
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { throw new InvalidOperationException($"Runtime setting '{definition.Key}' has an invalid stored value.", ex); }
    }

    private static string DefaultRaw(RuntimeSettingDefinition definition) => definition.DefaultValue ?? definition.ValueType switch
    {
        RuntimeSettingValueType.String when definition.Key == AudioQualityPolicy.SettingKey => AudioQualityPolicy.DefaultStep,
        RuntimeSettingValueType.Boolean => "false",
        RuntimeSettingValueType.Integer => definition.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "0",
        RuntimeSettingValueType.StringList => string.Empty,
        RuntimeSettingValueType.String when definition.AllowEmpty => string.Empty,
        RuntimeSettingValueType.String when definition.Choices?.Count > 0 => definition.Choices.First(),
        _ => "default"
    };
}

public sealed record StagedRuntimeSetting(RuntimeSettingRecord Record, RuntimeSettingDefinition Definition);
public sealed class RuntimeSettingConflictException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

public sealed class RuntimeSettingsLiveOptions
{
    private readonly ProviderAccountOptions _providerAccounts;
    private readonly IConfiguration _configuration;
    private readonly CacheSettings _cache;
    private readonly DeezerSettings _deezer;
    private readonly QobuzSettings _qobuz;
    private readonly AppleDownloadSettings _apple;
    private readonly SpotifyApiSettings _spotifyApi;
    private readonly SpotifyImportSettings _spotifyImport;
    private readonly ScrobblingSettings _scrobbling;
    private readonly PlaybackSettings _playback;
    private readonly JellyfinSettings _jellyfin;
    private readonly SubsonicSettings _subsonic;
    private readonly string? _bootstrapAppleBaseUrl;
    private readonly MediaCapacityLimits _capacity;
    private readonly Lock _applying = new();
    private long _committed;

    public RuntimeSettingsLiveOptions(
        IConfiguration configuration, IOptions<CacheSettings> cache, IOptions<DeezerSettings> deezer,
        IOptions<QobuzSettings> qobuz, IOptions<AppleDownloadSettings> apple,
        IOptions<SpotifyApiSettings> spotifyApi, IOptions<SpotifyImportSettings> spotifyImport,
        IOptions<MusicBrainzSettings> musicBrainz, IOptions<ScrobblingSettings> scrobbling,
        IOptions<JellyfinSettings> jellyfin, IOptions<SubsonicSettings> subsonic,
        ProviderAccountOptions providerAccounts, IOptions<PlaybackSettings>? playback = null, MediaCapacityLimits? capacity = null)
    {
        (_configuration, _providerAccounts) = (configuration, providerAccounts);
        _capacity = capacity ?? new(configuration);
        _bootstrapAppleBaseUrl = configuration["AppleDownload:BaseUrl"];
        (_cache, _deezer, _qobuz, _apple) = (cache.Value, deezer.Value, qobuz.Value, apple.Value);
        (_spotifyApi, _spotifyImport, _scrobbling) = (spotifyApi.Value, spotifyImport.Value, scrobbling.Value);
        (_jellyfin, _subsonic) = (jellyfin.Value, subsonic.Value);
        _playback = playback?.Value ?? new();
    }

    public async Task ProjectAsync(IDurableRuntimeSettings settings, CancellationToken cancellationToken)
    {
        var committed = Interlocked.Read(ref _committed);
        var values = await settings.GetManyAsync(RuntimeSettingCatalog.Definitions.Keys, cancellationToken);
        lock (_applying)
        {
            // Something was saved while these were read, so they may be old. Every save asks for another read.
            if (committed != _committed) return;
            foreach (var setting in values.Values.Where(item =>
                         item.Origin == RuntimeSettingOrigin.Durable && item.Key != AudioQualityPolicy.SettingKey))
                Apply(setting);
        }

        var audio = values[AudioQualityPolicy.SettingKey];
        if (audio.Origin != RuntimeSettingOrigin.Durable &&
            _configuration[AudioQualityPolicy.SettingKey] == null &&
            LegacyQualityIsDurable(values))
        {
            var migrated = AudioQualityPolicy.FromProviderCeilings(
                LegacyQuality(values, "AppleDownload:Quality", _apple.Quality),
                LegacyQuality(values, "Deezer:Quality", _deezer.Quality),
                LegacyQuality(values, "Qobuz:Quality", _qobuz.Quality));
            await settings.ApplyBatchAsync(
                [new RuntimeSettingWrite(AudioQualityPolicy.SettingKey, migrated)],
                "audio-quality-migration",
                cancellationToken: cancellationToken);
        }
    }

    internal void ApplyCommitted(IEnumerable<EffectiveRuntimeSetting> settings)
    {
        lock (_applying)
        {
            Interlocked.Increment(ref _committed);
            foreach (var setting in settings) Apply(setting);
        }
    }

    private static bool LegacyQualityIsDurable(IReadOnlyDictionary<string, EffectiveRuntimeSetting> values) =>
        values["AppleDownload:Quality"].Origin == RuntimeSettingOrigin.Durable ||
        values["Deezer:Quality"].Origin == RuntimeSettingOrigin.Durable ||
        values["Qobuz:Quality"].Origin == RuntimeSettingOrigin.Durable;

    private static string? LegacyQuality(
        IReadOnlyDictionary<string, EffectiveRuntimeSetting> values,
        string key,
        string? bootstrap) =>
        values[key].Origin == RuntimeSettingOrigin.Durable ? values[key].NormalizedValue : bootstrap;

    private void Apply(EffectiveRuntimeSetting setting)
    {
        var value = setting.Value;
        switch (setting.Key)
        {
            case MediaCapacityLimits.AudioKey:
            case MediaCapacityLimits.StreamsKey:
            case MediaCapacityLimits.ConversionsKey: _capacity.Apply(setting.Key, (int)value); break;
            case ProviderAccountOptions.ListenerConnectionsKey: _providerAccounts.ListenersCanConnectOwnAccounts = (bool)value; break;
            case "Cache:SearchResultsMinutes": _cache.SearchResultsMinutes = (int)value; break;
            case "Cache:SearchBudgetMilliseconds": _cache.SearchBudgetMilliseconds = (int)value; break;
            case "Cache:SearchAppWaitMilliseconds": _cache.SearchAppWaitMilliseconds = (int)value; break;
            case "Cache:SearchFirstAnswerMilliseconds": _cache.SearchFirstAnswerMilliseconds = (int)value; break;
            case "Cache:SearchBackgroundSeconds": _cache.SearchBackgroundSeconds = (int)value; break;
            case "Cache:SearchFailureCooldownSeconds": _cache.SearchFailureCooldownSeconds = (int)value; break;
            case "Cache:PlaylistImagesHours": _cache.PlaylistImagesHours = (int)value; break;
            case "Cache:LyricsDays": _cache.LyricsDays = (int)value; break;
            case "Cache:GenreDays": _cache.GenreDays = (int)value; break;
            case "Cache:MetadataDays": _cache.MetadataDays = (int)value; break;
            case "Cache:OdesliLookupDays": _cache.OdesliLookupDays = (int)value; break;
            case "Cache:ProxyImagesDays": _cache.ProxyImagesDays = (int)value; break;
            case "Cache:TranscodeCacheMinutes": _cache.TranscodeCacheMinutes = (int)value; break;
            case "Deezer:MinRequestIntervalMs": _deezer.MinRequestIntervalMs = (int)value; break;
            case "Qobuz:MinRequestIntervalMs": _qobuz.MinRequestIntervalMs = (int)value; break;
            case "AppleDownload:BaseUrl":
                if (string.IsNullOrWhiteSpace(_bootstrapAppleBaseUrl)) _apple.BaseUrl = (string)value;
                break;
            case "SpotifyApi:PathfinderEndpoint": _spotifyApi.PathfinderEndpoint = (string)value; break;
            case "SpotifyApi:LibraryQueryHash": _spotifyApi.LibraryQueryHash = (string)value; break;
            case "SpotifyApi:PlaylistQueryHash": _spotifyApi.PlaylistQueryHash = (string)value; break;
            case "SpotifyApi:LikedSongsQueryHash": _spotifyApi.LikedSongsQueryHash = (string)value; break;
            case "SpotifyApi:HomeQueryHash": _spotifyApi.HomeQueryHash = (string)value; break;
            case "SpotifyApi:HomeEndUserIntegration": _spotifyApi.HomeEndUserIntegration = (string)value; break;
            case "SpotifyApi:TotpSecretsUrl": _spotifyApi.TotpSecretsUrl = (string)value; break;
            case "SpotifyApi:TokenEndpoint": _spotifyApi.TokenEndpoint = (string)value; break;
            case "SpotifyApi:CacheDurationMinutes": _spotifyApi.CacheDurationMinutes = (int)value; break;
            case "SpotifyApi:RateLimitDelayMs": _spotifyApi.RateLimitDelayMs = (int)value; break;
            case "SpotifyApi:PreferIsrcMatching": _spotifyApi.PreferIsrcMatching = (bool)value; break;
            case "SpotifyImport:Enabled": _spotifyImport.Enabled = (bool)value; break;
            case "SpotifyImport:MatchingIntervalHours": _spotifyImport.MatchingIntervalHours = (int)value; break;
            case "SpotifyImport:Playlists": _spotifyImport.Playlists = SpotifyPlaylistConfigParser.Parse((string)value); break;
            case "Scrobbling:Enabled": _scrobbling.Enabled = (bool)value; break;
            case "Scrobbling:LocalTracksEnabled": _scrobbling.LocalTracksEnabled = (bool)value; break;
            case "Scrobbling:SyntheticLocalPlayedSignalEnabled": _scrobbling.SyntheticLocalPlayedSignalEnabled = (bool)value; break;
            case "Scrobbling:LastFm:Enabled": _scrobbling.LastFm.Enabled = (bool)value; break;
            case "Scrobbling:ListenBrainz:Enabled": _scrobbling.ListenBrainz.Enabled = (bool)value; break;
            case "Playback:LastFmSimilarEnabled": _playback.LastFmSimilarEnabled = (bool)value; break;
            case "Playback:ListenBrainzSimilarEnabled": _playback.ListenBrainzSimilarEnabled = (bool)value; break;
            case "Playback:DeezerSimilarEnabled": _playback.DeezerSimilarEnabled = (bool)value; break;
            case "Library:EnableExternalPlaylists": SetBoth(item => item.EnableExternalPlaylists = (bool)value, item => item.EnableExternalPlaylists = (bool)value); break;
            case "Library:PlaylistsDirectory": SetBoth(item => item.PlaylistsDirectory = (string)value, item => item.PlaylistsDirectory = (string)value); break;
            case "Library:DownloadMode": SetBoth(item => item.DownloadMode = Enum.Parse<DownloadMode>((string)value), item => item.DownloadMode = Enum.Parse<DownloadMode>((string)value)); break;
            case "Library:StorageMode": SetBoth(item => item.StorageMode = Enum.Parse<StorageMode>((string)value), item => item.StorageMode = Enum.Parse<StorageMode>((string)value)); break;
            case "Library:CacheDurationHours": SetBoth(item => item.CacheDurationHours = (int)value, item => item.CacheDurationHours = (int)value); break;
            // Library reads take the choice from configuration on every request, so it applies without a restart.
            case "Backend:MusicLibraryIds": _configuration["Backend:MusicLibraryIds"] = (string)value; break;
        }
    }

    private void SetBoth(Action<JellyfinSettings> jellyfin, Action<SubsonicSettings> subsonic)
    {
        jellyfin(_jellyfin);
        subsonic(_subsonic);
    }
}

public static class DurableRuntimeSettingsRegistration
{
    public static IServiceCollection AddDurableRuntimeSettings(this IServiceCollection services)
    {
        services.AddSingleton<RuntimeSettingsChangeSignal>();
        services.AddSingleton<IRuntimeSettingsChangeSignal>(sp => sp.GetRequiredService<RuntimeSettingsChangeSignal>());
        services.AddSingleton<RuntimeSettingsLiveOptions>();
        services.AddSingleton<DurableRuntimeSettingsService>();
        services.AddSingleton<IDurableRuntimeSettings>(sp => sp.GetRequiredService<DurableRuntimeSettingsService>());
        services.AddHostedService<DurableRuntimeSettingsService>(sp =>
            sp.GetRequiredService<DurableRuntimeSettingsService>());
        services.AddSingleton<IEffectiveProviderPolicyResolver, EffectiveProviderPolicyResolver>();
        return services;
    }
}
