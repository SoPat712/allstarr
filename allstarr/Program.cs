using allstarr.Providers.Lrclib;
using allstarr.Core.ListeningHistory;
using allstarr.Controllers;
using allstarr.Controllers.ClientApiV2;
using allstarr.Core.Artwork;
using allstarr.Core.AudioMuse;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using allstarr.Core.ClientEvents;
using allstarr.Core.Configuration;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Providers.Extensions;
using allstarr.Core.Favorites;
using allstarr.Core.Health;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Migrations;
using allstarr.Core.Music;
using allstarr.Core.Notifications;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Core.Providers;
using allstarr.Providers.Apple;
using allstarr.Providers.ArtistGrid;
using allstarr.Providers.Charts;
using allstarr.Providers.Deezer;
using allstarr.Providers.LastFm;
using allstarr.Providers.ListenBrainz;
using allstarr.Core.Providers.Lyrics;
using allstarr.Providers.Monochrome;
using allstarr.Providers.Qobuz;
using allstarr.Providers.Spotify;
using allstarr.Providers.Tidal;
using allstarr.Core.NewReleases;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Core.Storage.Invariants;
using allstarr.Core.Wanted;
using allstarr.Filters;
using allstarr.Middleware;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using allstarr.Services.Lyrics;
using allstarr.Providers.MusicBrainz;
using allstarr.Services.Scrobbling;
using allstarr.Services.Subsonic;
using allstarr.Services.Validation;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Http;
using Microsoft.OpenApi;
using System.Net;

// The pool adds only about one thread a second once it runs short, which turns a burst of blocking work into seconds of
// waiting for every request. Idle threads cost little and retire on their own.
ThreadPool.GetMinThreads(out var minimumWorkers, out var minimumIo);
ThreadPool.SetMinThreads(Math.Max(minimumWorkers, 64), minimumIo);

var builder = WebApplication.CreateBuilder(args);
RuntimeEnvConfiguration.AddBootstrapOverrides(builder.Configuration, builder.Environment);
var containerized = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
ContainerStorageLayout.Configure(builder.Configuration, containerized,
    OperatingSystem.IsLinux() && File.Exists("/proc/self/mountinfo")
        ? ContainerStorageLayout.PersistentMounts(File.ReadAllText("/proc/self/mountinfo")) : []);
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new RedactingConsoleLoggerProvider(builder.Configuration, recent: RecentLogLines.Shared));
builder.Services.AddSingleton(RecentLogLines.Shared);
var preparedStorage = await StartupConfiguration.PrepareAsync(builder.Configuration, builder.Environment);
builder.Services.AddDurableStorage(
    builder.Configuration,
    builder.Environment,
    preparedStorage,
    initializeOnStart: false);
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TMPDIR")) &&
    ContainerStorageLayout.PrepareTemporaryDirectory(builder.Configuration, containerized) is { } temporary)
    Environment.SetEnvironmentVariable("TMPDIR", temporary);
builder.Services.AddDurableRuntimeSettings();
builder.Services.AddEncryptedSecretStore(builder.Configuration);
builder.Services.AddSingleton<ILegacyAccountVerifier, LegacyAccountVerifier>();
builder.Services.AddSingleton<allstarr.Core.Configuration.LegacyEnvMigrationService>();
builder.Services.AddSingleton<OnboardingStateService>();
builder.Services.AddSingleton<MountedLegacyEnvironment>();
builder.Services.AddSingleton<IBackendConnectionVerifier, BackendConnectionVerifier>();
builder.Services.AddSingleton<BackendSetupService>();
builder.Services.AddSingleton<BackendDiscovery>();
builder.Services.AddSingleton<AdminOidcSettingsService>();
builder.Services.AddSingleton<LinkServiceKeySettingsService>();
builder.Services.AddSingleton<AudioMuseSettings>();
builder.Services.AddSingleton<AudioMuseClient>();
builder.Services.AddSingleton<AudioMuseDiscovery>();
builder.Services.AddSingleton<SoundProfileService>();
builder.Services.AddPlatformIdentity(builder.Configuration);
builder.Services.AddSingleton<TrackMatchPolicy>();
builder.Services.AddProtocolExecution(builder.Configuration);
builder.Services.AddScoped<ProtocolExecutionContextFilter>();
builder.Services.AddScoped<CleanOnlyProtocolFilter>();
builder.Services.AddSingleton<CleanOnlyProtocolContent>();
builder.Services.AddSingleton<ManagedStorageRecovery>();
builder.Services.AddHostedService<ManagedStorageRecoveryStartup>();
builder.Services.AddSingleton<IDurableJobHandler, ManagedStorageRecoveryJobHandler>();
builder.Services.AddDurableJobs(builder.Configuration);
builder.Services.AddSingleton<IDurableJobHandler, DurableBackupJobHandler>();
builder.Services.AddProviderRuntimeHealth(builder.Configuration);
builder.Services.AddProviderCapabilities();
builder.Services.AddTrackIdentity();
builder.Services.AddBackendLibraryIndexing();
builder.Services.AddMetadataEnrichment();
builder.Services.AddManagedFilePlacement();
builder.Services.AddSingleton<LegacyMediaInventory>();
builder.Services.AddSingleton<LegacyMediaImport>();
builder.Services.AddSingleton<IDurableJobHandler, LegacyMediaImportJobHandler>();
builder.Services.AddProviderDownloadArtifacts(builder.Configuration);
builder.Services.AddSingleton<PromotionRoots>();
builder.Services.AddSingleton<LibraryDuplicates>();
builder.Services.AddSingleton<LibraryFileLyrics>();
builder.Services.AddLibraryFileDamage();
builder.Services.AddSingleton<JellyfinItemLyrics>();
builder.Services.AddSingleton<AddedSongLyrics>();
builder.Services.AddSingleton<ChosenLyricsFiles>();
builder.Services.AddSingleton<IDurableJobHandler>(provider => provider.GetRequiredService<ChosenLyricsFiles>());
// Songs without lyrics and albums without a cover are only listed and suggested for; approved lyrics go through the line above.
builder.Services.AddSingleton<LibraryMissingLyrics>();
builder.Services.AddSingleton<LibraryMissingCovers>();
builder.Services.AddSingleton<PromotionLibraryFolders>();
builder.Services.AddSingleton<PromotionProfiles>();
builder.Services.AddSingleton<PromotionNamingPreviewService>();
builder.Services.AddSingleton<PromotionNamingDetectionService>();
builder.Services.AddSingleton<LibraryPromotionService>();
builder.Services.AddSingleton<IPromotionCatalog, PromotionCatalog>();
builder.Services.AddSingleton<IPromotionAcquisition, PromotionAcquisition>();
builder.Services.AddSingleton<PromotionReplayGain>();
builder.Services.AddSingleton<IDurableJobHandler, PromotionDownloadJobHandler>();
builder.Services.AddSingleton<IDurableJobHandler>(provider => provider.GetRequiredService<LibraryPromotionService>());
builder.Services.AddSingleton<ISongReplacementAudio, SongReplacementAudio>();
builder.Services.AddSingleton<ISongReplacementDownloads, SongReplacementDownloads>();
builder.Services.AddSingleton<SongReplacements>();
builder.Services.AddSingleton<IDurableJobHandler>(provider => provider.GetRequiredService<SongReplacements>());
builder.Services.AddSingleton<IWantedPlaylistSource, ProjectedWantedPlaylists>();
builder.Services.AddSingleton<WantedSongs>();
builder.Services.AddSingleton<IDurableJobHandler, WantedSongsJobHandler>();
builder.Services.AddUpkeepTask<WantedSongsUpkeep>();
builder.Services.AddFavoriteActions();
builder.Services.AddSingleton<NewReleasesService>();
builder.Services.AddSingleton<IDurableJobHandler, NewReleasesJobHandler>();
// Release announcements go nowhere until a notifications feature replaces this registration.
builder.Services.AddSingleton<IReleaseNotifications, ReleaseNotifications>();
builder.Services.AddSingleton<IDurableJobHandler, ReleaseAdditionJob>();
builder.Services.AddSingleton<IScopedRecommendationAccountAccessor, ScopedRecommendationAccountAccessor>();
builder.Services.AddListeningHistoryImport(builder.Configuration);
builder.Services.AddSingleton<ProviderUserDataStore>();
builder.Services.AddDurablePlaybackSignals();
builder.Services.AddPlaylistOrchestration();
builder.Services.AddSingleton<CollectionMigrationService>();
builder.Services.AddSingleton<IDurableJobHandler>(provider => provider.GetRequiredService<CollectionMigrationService>());
builder.Services.AddExtensionControlPlane();
builder.Services.AddHostedService<ProviderAccountNameNormalizer>();
builder.Services.AddPlatformOperations(builder.Configuration);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ProviderCtsTrackSelector>();
builder.Services.AddSingleton<ProviderCtsDiagnosticRunner>();
builder.Services.AddSingleton<ProviderDiagnosticExecutionFactory>();
builder.Services.AddSingleton<ProviderTryOperations>();
builder.Services.AddSingleton<ProviderTryMediaStore>();
builder.Services.AddSingleton<ProviderTryService>();
builder.Services.AddHostedService<AuditEventRetentionService>();
builder.Services.AddSingleton<ProblemAlertService>();
builder.Services.AddSingleton<IProblemDiskSampler, ProblemDiskSampler>();
builder.Services.AddHostedService<ProblemAlertMonitor>();
builder.Services.AddSingleton<ListenerNotificationService>();
builder.Services.AddSingleton<IListenerNotifications>(provider =>
    provider.GetRequiredService<ListenerNotificationService>());
builder.Services.AddSingleton<IDurableJobHandler, ProblemAlertDeliveryHandler>();
builder.Services.AddHttpClient("problem-alerts", client => client.Timeout = TimeSpan.FromSeconds(10))
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, MaxResponseHeadersLength = 16 });
builder.Services.AddSingleton<HealthSmokeService>();
builder.Services.AddHttpClient<HealthSmokeProtocolProbe>(client =>
{
    client.BaseAddress = new Uri("http://127.0.0.1:8080");
    client.Timeout = TimeSpan.FromSeconds(60);
}).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<HealthSmokeServerProbe>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
}).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("health-webhook", client => client.Timeout = TimeSpan.FromSeconds(10))
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IDurableJobHandler, HealthSmokeJobHandler>();
builder.Services.AddSingleton<IDurableJobHandler, HealthSmokeCleanupJobHandler>();
builder.Services.AddSingleton<IDurableJobHandler, HealthSmokeAlertJobHandler>();

// Trust forwarded headers only from proxies or networks named in deployment config.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                             | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
                             | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost;

    // Bound the chain unless a multi-hop deployment explicitly raises the limit.
    options.ForwardLimit = builder.Configuration.GetValue<int?>("ForwardedHeaders:ForwardLimit") ?? 2;

    // Explicit trust lists replace the framework's loopback defaults.
    var configuredProxies = ParseCsv(builder.Configuration.GetValue<string>("ForwardedHeaders:KnownProxies"));
    var configuredNetworks = ParseCsv(builder.Configuration.GetValue<string>("ForwardedHeaders:KnownNetworks"));

    if (configuredProxies.Count > 0 || configuredNetworks.Count > 0)
    {
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();

        foreach (var proxy in configuredProxies)
        {
            if (IPAddress.TryParse(proxy, out var ip))
            {
                options.KnownProxies.Add(ip);
            }
            else
            {
                throw new InvalidOperationException(
                    "ForwardedHeaders:KnownProxies contains an invalid IP address.");
            }
        }

        foreach (var network in configuredNetworks)
        {
            if (IPNetwork.TryParse(network, out var parsedNetwork))
            {
                options.KnownIPNetworks.Add(parsedNetwork);
            }
            else
            {
                throw new InvalidOperationException(
                    "ForwardedHeaders:KnownNetworks contains an invalid network.");
            }
        }
    }
});

static List<string> ParseCsv(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw))
    {
        return new List<string>();
    }

    return raw
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}

static string? GetConfiguredValue(IConfiguration configuration, params string[] keys)
{
    foreach (var key in keys)
    {
        var value = configuration.GetValue<string>(key);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }
    }

    return null;
}

// Select one protocol after restoring and loading the saved media-server connection.
var backendSelection = RuntimeEnvConfiguration.ResolveBackendSelection(
    builder.Configuration,
    builder.Environment);
var backendType = backendSelection.Type;
builder.Services.AddSingleton(backendSelection);

var listenAdminAnyIp = AdminNetworkBindingPolicy.ShouldListenAdminAnyIp(builder.Configuration);
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Limits.MaxResponseBufferSize = null;
    // Each route's limit is set per request (RequestBodyLimitMiddleware), so uploads may declare larger ones.
    serverOptions.Limits.MaxRequestBodySize = null;
    serverOptions.Limits.MinResponseDataRate = null;
    // Subsonic apps save a playlist or a queue with every song id in the address. The default 8 KB ends at about 250
    // songs; this takes 2,000 with the longest ids in use.
    serverOptions.Limits.MaxRequestLineSize = 128 * 1024;

    serverOptions.ListenAnyIP(8080);

    // Remote admin binding requires the explicit Admin:BindAnyIp opt-in.
    if (listenAdminAnyIp)
    {
        serverOptions.ListenAnyIP(5275);
    }
    else
    {
        serverOptions.ListenLocalhost(5275);
    }
});

// Compress large JSON responses for constrained VPN links.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = new[] { "application/json", "text/json", "application/x-ndjson" };
});

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Jellyfin clients require the protocol's original PascalCase names.
        options.JsonSerializerOptions.PropertyNamingPolicy = null;
        options.JsonSerializerOptions.DictionaryKeyPolicy = null;
    })
    .ConfigureApplicationPartManager(manager =>
    {
        var defaultProvider = manager.FeatureProviders
            .OfType<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider>()
            .FirstOrDefault();
        if (defaultProvider != null)
        {
            manager.FeatureProviders.Remove(defaultProvider);
        }
        manager.FeatureProviders.Add(new BackendControllerFeatureProvider(backendType));
    });
builder.Services.AddAdminSignInRateLimiting();
// A media server that never answers must not hold a sign-in for HttpClient's own 100 seconds.
builder.Services.AddHttpClient(AdminAuthController.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));

builder.Services.AddHttpClient();
builder.Services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(http =>
    http.AdditionalHandlers.Add(new RequestTimingHandler(http.Name is "JellyfinBackend" or "SubsonicBackend" or "BackendLibraryAccess" or
        "JellyfinLibraryCatalog" or "SubsonicLibraryCatalog" or "MatchLibrary" or "JellyfinLibraryRefresh" or "SubsonicLibraryRefresh" or
        LibraryBackendBrandResolver.HttpClientName or BackendConnectionVerifier.HttpClientName))));
builder.Services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler(() => new HistoryRequestBudgetHandler())
    .AddHttpMessageHandler(services => new ListeningServicePacingHandler(services.GetRequiredService<ListeningServicePace>())));
builder.Services.AddSingleton<ListeningServicePace>();
builder.Services.Configure<OdesliSettings>(builder.Configuration.GetSection("Odesli"));
builder.Services.Configure<MusicLinkSettings>(builder.Configuration.GetSection("MusicLink"));
builder.Services.Configure<SongPortSettings>(builder.Configuration.GetSection("SongPort"));
builder.Services.AddHttpClient("Odesli", client => client.Timeout = TimeSpan.FromSeconds(6)).RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false });
builder.Services.AddHttpClient("Lrclib", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateServiceHandler);
builder.Services.AddHttpClient(LyricsTranslation.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
}).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateServiceHandler);
builder.Services.AddHttpClient(ProtocolProviderGateway.StreamingClientName)
    .ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateServiceHandler);
builder.Services.AddHttpClient("ExtensionSdkV1").ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateServiceHandler);
builder.Services.AddHttpClient("AppleMusic")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxConnectionsPerServer = 4,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });
builder.Services.AddHttpClient("AppleDownloadDiscovery", client =>
    client.Timeout = TimeSpan.FromSeconds(5))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxConnectionsPerServer = 4,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });
// The default transport for clients that choose none. It runs before each client's own configuration, so clients that
// refuse redirects or check addresses keep theirs.
builder.Services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = true,
    MaxAutomaticRedirections = 5
}));
builder.Services.ConfigureAll<HttpClientFactoryOptions>(options => options.SuppressHandlerScope = true);
// A registry is someone else's server and its downloads are often redirected, so every hop connects only to public
// addresses: neither a redirect nor a name can point a fetch into the local network.
builder.Services.AddHttpClient(ExtensionManager.PackageHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateMetadataHandler);

builder.Services.AddHttpClient("AudioMuse", client => client.Timeout = TimeSpan.FromSeconds(3)).RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

builder.Services.AddHttpClient(BackendConnectionVerifier.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.MaxResponseContentBufferSize = 1024 * 1024;
}).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
    new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

// Cover art and other addresses from provider and extension metadata connect only to public addresses, on every hop.
builder.Services.AddHttpClient(OutboundRequestGuard.MetadataHttpClientName).RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateMetadataHandler);

// Preserve pooled connections across scoped Jellyfin proxy instances.
builder.Services.AddHttpClient(JellyfinProxyService.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 20,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
        EnableMultipleHttp2Connections = true,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.NumberHandling = ClientApiContract.JsonOptions.NumberHandling);
builder.Services.AddOpenApi("v1", options =>
{
    options.ShouldInclude = description => description.GroupName == V2Contract.GroupName;
    options.AddDocumentTransformer<ClientApiSchemaTransformer>();
    options.AddDocumentTransformer<ClientEventDocumentTransformer>();
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Info.Title = "Allstarr Client API";
        document.Info.Version = "1";
        document.Servers = [];
        return Task.CompletedTask;
    });
    options.AddOperationTransformer((operation, context, cancellationToken) =>
    {
        if (context.Description.RelativePath is "allstarr/v1/mixes/{id}/cover" or "allstarr/v1/releases/{id}/cover" or
            "allstarr/v1/models/karaoke/{version}/file" or "allstarr/v1/providers/{id}/icon" or
            "allstarr/v1/search/lyrics/services/art/{key}")
            if (operation.Responses?.TryGetValue("200", out var image) == true && image.Content != null)
            {
                image.Content.Remove("application/json");
                foreach (var content in image.Content.Values)
                    content.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            }
        if (operation.Responses?.ContainsKey("304") != true) return Task.CompletedTask;
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = "If-None-Match",
            In = ParameterLocation.Header,
            Description = "The stored ETag; a matching representation returns 304 without a body.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });
        foreach (var status in new[] { "200", "304" })
            if (operation.Responses.TryGetValue(status, out var value) && value is OpenApiResponse response)
            {
                response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                response.Headers["ETag"] = new OpenApiHeader
                {
                    Description = "Representation validator, also returned by the batch entry.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
                if (status == "304") response.Content?.Clear();
            }
        return Task.CompletedTask;
    });
});
builder.Services.AddHttpContextAccessor();
var dataProtectionKeysDirectory = new DirectoryInfo((builder.Configuration.GetSection(StorageOptions.SectionName)
    .Get<StorageOptions>() ?? new StorageOptions()).DataProtectionKeysDirectory);
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("allstarr-admin");
// Storage says what is wrong with a data folder that can't be written. Music apps still reach their media server
// meanwhile, so the start goes on; these keys then last until the next one.
try
{
    dataProtectionKeysDirectory.Create();
    dataProtection.PersistKeysToFileSystem(dataProtectionKeysDirectory);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
builder.Services.AddSingleton<DashboardAccess>();

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.AddScoped<AdminPortFilter>();
builder.Services.AddScoped<MusicPortFilter>();
builder.Services.AddScoped<ClientApiListenerFilter>();
builder.Services.AddScoped<ClientApiResultFilter>();
builder.Services.AddSingleton<ClientApiAvailability>();
builder.Services.AddSingleton<ClientEventOptions>();
builder.Services.AddSingleton<ClientEventHub>();
builder.Services.AddSingleton<IClientEventPublisher>(services => services.GetRequiredService<ClientEventHub>());
builder.Services.AddSingleton<IClientEventChanges, ClientEventChanges>();
builder.Services.AddSingleton<ClientLyricsUpdates>();
builder.Services.AddSingleton<ProviderIconRenderer>(_ => new());
builder.Services.AddHttpClient(LibraryBackendBrandResolver.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
    client.MaxResponseContentBufferSize = 1024 * 1024;
});
builder.Services.AddScoped<LibraryBackendBrandResolver>();
builder.Services.AddScoped<LibraryProviderResolver>();
builder.Services.AddScoped<ItemDetailsReader>();
builder.Services.AddScoped<ILibraryItemAccess, LibraryItemAccess>();
builder.Services.AddSingleton<V2LibraryArtists>();
builder.Services.AddSingleton<V2LibraryAlbums>();
builder.Services.AddScoped<V2TrackReader>();
builder.Services.AddSingleton<V2EventStream>();
builder.Services.AddHostedService(services => services.GetRequiredService<V2EventStream>());
builder.Services.AddScoped<V2AutoplayReader>();
builder.Services.AddScoped<V2PlaybackReader>();
builder.Services.AddSingleton<V2PlaybackTokens>();
builder.Services.AddSingleton<V2ConvertedDownloads>();
builder.Services.AddSingleton<V2LibrarySizeReader>();
// A converted download is read from this server's own stream route into a file; the read lasts as long as a conversion.
builder.Services.AddHttpClient(V2ConvertedDownloads.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();
builder.Services.AddScoped<V2TrackViewReader>();
builder.Services.AddScoped<V2TrackCredits>();
builder.Services.AddScoped<V2TrackEndpoints>();
builder.Services.AddScoped<V2TrackResources>();
builder.Services.AddScoped<V2TrackShare>();
builder.Services.AddScoped<V2TrackFeedbackEndpoints>();
builder.Services.AddScoped<V2SessionReader>();
builder.Services.AddScoped<V2AlbumEndpoints>();
builder.Services.AddScoped<V2ArtistEndpoints>();
builder.Services.AddScoped<V2LibraryEndpoints>();
builder.Services.AddScoped<V2WantedEndpoints>();
builder.Services.AddScoped<V2LibraryAllowanceReader>();
builder.Services.AddScoped<V2SmartPlaylistEndpoints>();
builder.Services.AddScoped<V2RowIds>();
builder.Services.AddSingleton<V2RowRefs>();
builder.Services.AddSingleton<V2RowIdMemo>();
builder.Services.AddSingleton<V2StatsSongMemo>();
builder.Services.AddScoped<V2MixRowsReader>();
builder.Services.AddSingleton<V2ServingStreams>();
builder.Services.AddScoped<V2PlaybackStatusReader>();
builder.Services.AddScoped<LyricsTranslation>();
builder.Services.AddScoped<V2ArtistLinkEndpoints>();
builder.Services.AddScoped<V2AlbumLinkEndpoints>();
builder.Services.AddScoped<LibraryAlbumReview>();
builder.Services.AddSingleton<LibraryAlbumReviewJob>();
builder.Services.AddSingleton<IDurableJobHandler>(services => services.GetRequiredService<LibraryAlbumReviewJob>());
builder.Services.AddScoped<V2BatchDispatcher>();
builder.Services.AddScoped<V2MeEndpoints>();
builder.Services.AddScoped<V2NotificationEndpoints>();
builder.Services.AddScoped<V2LabelEndpoints>();
builder.Services.AddScoped<V2TogetherEndpoints>();
builder.Services.AddScoped<V2DatedPlays>();
builder.Services.AddScoped<V2StatsWarmUp>();
builder.Services.AddSingleton<V2StatsRowsWarmer>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<V2StatsRowsWarmer>());
builder.Services.AddScoped<V2SearchStream>();
builder.Services.AddScoped<V2SearchEndpoints>();
builder.Services.AddScoped<V2ServiceLyricsSearch>();
builder.Services.AddSingleton<V2ServiceLyricsArtwork>();
builder.Services.AddScoped<ClientListeningHistory>();
builder.Services.AddSingleton<ClientLibraryAdditions>();
builder.Services.AddSingleton<PlaylistLibraryAdditions>();
builder.Services.AddSingleton<IDurableJobHandler>(services => services.GetRequiredService<PlaylistLibraryAdditions>());
builder.Services.AddScoped<ItemLyricsReader>();
builder.Services.AddSingleton<LyricsSearchOrder>();
builder.Services.AddScoped<LyricsSearchReader>();
builder.Services.AddSingleton<LyricsSearchIndex>();
builder.Services.AddSingleton<LyricsSearchChanges>();
builder.Services.AddSingleton<IApplicationCacheWriteObserver>(provider => provider.GetRequiredService<LyricsSearchChanges>());
builder.Services.AddHostedService<LibraryLyricsIndexer>();
builder.Services.AddSingleton<KaraokeModelService>();
builder.Services.AddSingleton<IKaraokeModelService>(provider => provider.GetRequiredService<KaraokeModelService>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<KaraokeModelService>());
builder.Services.AddScoped<ItemMatchReader>();
builder.Services.AddScoped<PlaybackReader>();
builder.Services.AddScoped<MixReader>();
builder.Services.AddScoped<ItemAppearancesReader>();
builder.Services.AddScoped<SimilarAlbumsReader>();
builder.Services.AddScoped<ReleaseReader>();
builder.Services.AddScoped(provider => new ReleaseArtworkReader(
    provider.GetRequiredService<IProtocolProviderGateway>(), provider.GetRequiredService<IMediaAssetResolver>(),
    provider.GetRequiredService<IHttpClientFactory>(), provider.GetRequiredService<ILogger<ReleaseArtworkReader>>()));

builder.Services.AddSingleton<IAdminAuthSessionStore, EfAdminAuthSessionStore>();
builder.Services.AddSingleton<AdminAuthSessionService>();
builder.Services.AddSingleton<AdminSetupSignIn>();
builder.Services.AddSingleton<AdminBasePath>();
builder.Services.AddAdminOidc(builder.Configuration);
builder.Services.AddSingleton<AdminProtocolExecutionContextFactory>();
builder.Services.AddSingleton<AdminUpdateFeed>();

builder.Services.Configure<SubsonicSettings>(
    builder.Configuration.GetSection("Subsonic"));
builder.Services.Configure<JellyfinSettings>(
    builder.Configuration.GetSection("Jellyfin"));
builder.Services.Configure<DeezerSettings>(
    builder.Configuration.GetSection("Deezer"));
builder.Services.Configure<QobuzSettings>(
    builder.Configuration.GetSection("Qobuz"));
builder.Services.Configure<AppleDownloadSettings>(
    builder.Configuration.GetSection("AppleDownload"));
builder.Services.Configure<CacheSettings>(
    builder.Configuration.GetSection("Cache"));
builder.Services.Configure<PlaybackSettings>(
    builder.Configuration.GetSection("Playback"));
builder.Services.Configure<SpotifyImportSettings>(options =>
{
    builder.Configuration.GetSection("SpotifyImport").Bind(options);
    var playlistJson = builder.Configuration.GetValue<string>("SpotifyImport:Playlists");
    if (!string.IsNullOrWhiteSpace(playlistJson) && playlistJson.TrimStart().StartsWith("[", StringComparison.Ordinal))
    {
        options.Playlists = SpotifyPlaylistConfigParser.Parse(playlistJson);
    }
});

builder.Services.AddSingleton<MemoryApplicationCache>();
builder.Services.AddSingleton<FileMediaApplicationCache>();
builder.Services.AddSingleton<ApplicationCacheActivityMetrics>();
builder.Services.AddSingleton<ApplicationCacheRequestCoalescer>();
builder.Services.AddSingleton<HybridApplicationCache>();
builder.Services.AddSingleton<IApplicationCache>(sp =>
    sp.GetRequiredService<HybridApplicationCache>());
builder.Services.AddSingleton<IMediaAssetResolver, MediaAssetResolver>();
builder.Services.AddHostedService<ApplicationCacheMaintenanceService>();
builder.Services.AddSingleton<OdesliService>();
builder.Services.AddSingleton<ICrossProviderLinkResolver, CrossProviderLinkResolver>();
builder.Services.AddSingleton<IDownloadedSongMappingStore, EfDownloadedSongMappingStore>();
builder.Services.AddSingleton<ILocalLibraryService, LocalLibraryService>();
builder.Services.AddSingleton<LrclibService>();
builder.Services.AddSingleton<ProtocolStreamingResponseAdapter>();
builder.Services.AddSingleton<MediaCapacityLimits>();
builder.Services.AddSingleton<ProviderStreamAdmission>();
builder.Services.AddSingleton<MediaConversionGate>();
builder.Services.AddSingleton<ManagedTrackCacheService>();
builder.Services.AddSingleton(builder.Configuration.GetSection("LyricsLookup").Get<LyricsLookupOptions>() ?? new LyricsLookupOptions());
builder.Services.AddSingleton<LyricsSourcePicks>();
builder.Services.AddSingleton<ProtocolLyricsResolver>();
builder.Services.AddSingleton<IProtocolLyricsResolver>(provider => provider.GetRequiredService<ProtocolLyricsResolver>());
builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<ProtocolLyricsResolver>());
builder.Services.AddSingleton<LyricsRefreshStore>();
builder.Services.AddSingleton(builder.Configuration.GetSection("LyricsRefresh").Get<LyricsRefreshOptions>() ?? new LyricsRefreshOptions());
builder.Services.AddSingleton<LyricsRefreshSidecars>();
builder.Services.AddSingleton<LyricsRefreshService>();
builder.Services.AddSingleton<IDurableJobHandler>(provider => provider.GetRequiredService<LyricsRefreshService>());
builder.Services.AddSingleton<LyricsRefreshSchedule>();
builder.Services.AddHostedService<LyricsRefreshTriggers>();
builder.Services.AddSingleton<IRecordingLyricsChoices, RecordingLyricsChoices>();
builder.Services.AddSingleton<IRecordingLyricsReview, RecordingLyricsReview>();
builder.Services.AddSingleton<IKeptLyricsReader, KeptLyricsReader>();
builder.Services.AddSingleton<JellyfinProxyService>();

if (backendType == BackendType.Jellyfin)
{
    builder.Services.AddSingleton<JellyfinResponseBuilder>();
    builder.Services.AddSingleton<IJellyfinSearchProtocolAdapter, JellyfinSearchProtocolAdapter>();
    builder.Services.AddSingleton<IJellyfinItemProtocolAdapter, JellyfinItemProtocolAdapter>();
    builder.Services.AddSingleton<IJellyfinImageProtocolAdapter, JellyfinImageProtocolAdapter>();
    builder.Services.AddSingleton<IJellyfinLyricsProtocolAdapter, JellyfinLyricsProtocolAdapter>();
    builder.Services.AddSingleton<IJellyfinInteractionProtocolAdapter, JellyfinInteractionProtocolAdapter>();
    builder.Services.AddSingleton<JellyfinSessionManager>();
    builder.Services.AddSingleton<IPlaybackActivitySource, JellyfinPlaybackActivitySource>();
    builder.Services.AddSingleton<IPlaybackMetadataResolver, JellyfinPlaybackMetadataResolver>();
    builder.Services.AddScoped<JellyfinAuthFilter>();
    builder.Services.AddScoped<JellyfinItemResponseFilter>();

    builder.Services.AddScoped<JellyfinController>();
}
else if (backendType == BackendType.Subsonic)
{
    builder.Services.AddSingleton<SubsonicRequestParser>();
    builder.Services.AddSingleton<SubsonicVerificationCache>();
    builder.Services.AddSingleton<SubsonicResponseBuilder>();
    builder.Services.AddSingleton<SubsonicModelMapper>();
    builder.Services.AddSingleton<ISubsonicLyricsLookup, SubsonicLyricsLookup>();
    builder.Services.AddScoped<SubsonicProxyService>();
    builder.Services.AddScoped<SubsonicLyricsProtocolAdapter>();
    builder.Services.AddSingleton<SubsonicRelayProtocolAdapter>();
    builder.Services.AddSingleton<SubsonicSearchProtocolAdapter>();
    builder.Services.AddSingleton<SubsonicScrobbleProtocolAdapter>();
    builder.Services.AddSingleton<SubsonicPlayQueueStore>();
    builder.Services.AddSingleton<SubsonicPlaybackSessions>();
    builder.Services.AddScoped<SubsonicAuthFilter>();
    builder.Services.AddScoped<SubsonicExceptionFilter>();
    builder.Services.AddSingleton<SubsonicServerEnvelope>();
    builder.Services.AddScoped<SubsonicEnvelopeResultFilter>();
}
else
{
    throw new InvalidOperationException($"Unsupported backend type '{backendType}'.");
}


builder.Services.AddSingleton<IAppleDownloadEndpointDiscovery, AppleDownloadEndpointDiscovery>();
builder.Services.AddDeezerProvider();
builder.Services.AddQobuzProvider();
builder.Services.AddArtistGridProvider();
builder.Services.AddMonochromeProvider();
// Frozen for 3.0; see TidalProviderRegistration.Offered.
if (TidalProviderRegistration.Offered) builder.Services.AddTidalProvider();
builder.Services.AddSpotifyPlaylistCapability();
ListenBrainzPlaylistCapabilityRegistration.AddListenBrainzPlaylistCapability(builder.Services);
builder.Services.AddAppleMusicProvider();
builder.Services.AddLastFmPlaylistCapability();
builder.Services.AddHttpClient(PublicChartsPlaylistCapabilityAdapter.AppleClientName,
    client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<PublicChartsPlaylistCapabilityAdapter>();
builder.Services.AddSingleton<ProviderRegistration>(services => PublicChartsPlaylistCapabilityAdapter.CreateRegistration(
    services.GetRequiredService<PublicChartsPlaylistCapabilityAdapter>()));
builder.Services.AddBuiltInLyricsCapabilities();


builder.Services.AddSingleton<ExtensionManager>();
builder.Services.AddSingleton<ProviderStatusManager>();
builder.Services.AddSingleton<ProviderCheckHistory>();
builder.Services.AddSingleton<ProviderScoreService>();
builder.Services.AddSingleton<ProviderCoverageRunner>();
builder.Services.AddHostedService<ProviderCoverageService>();
builder.Services.AddHostedService<RuntimeStallMonitor>();
builder.Services.AddSingleton<RecentValues>();
builder.Services.AddSingleton<PlaybackStartTimingStore>();
builder.Services.AddSingleton<StorageInvariantChecker>();
builder.Services.AddSingleton<PlayTraceService>();
builder.Services.AddSingleton<ProviderCheckSessions>();
builder.Services.AddSingleton<IProviderCheckSessions>(services => services.GetRequiredService<ProviderCheckSessions>());
builder.Services.AddSingleton<IProviderSessionViews>(services => services.GetRequiredService<ProviderCheckSessions>());
builder.Services.AddSingleton<ProviderAccountOverviewReader>();
builder.Services.AddSingleton<IProviderCheckRunner, ProviderAccountCheckRunner>();
builder.Services.AddSingleton<ProviderCheckRequests>();
builder.Services.AddSingleton<IProviderCheckRequests>(services => services.GetRequiredService<ProviderCheckRequests>());
builder.Services.AddHostedService<ProviderCheckService>();
builder.Services.AddHostedService<PlaybackStartMemoryRestore>();
builder.Services.AddSingleton<IPlaybackMetadataResolver, ExternalPlaybackMetadataResolver>();
builder.Services.AddSingleton<IProtocolProviderGateway, ProtocolProviderGateway>();
builder.Services.AddSingleton<SearchLinkResolver>();
builder.Services.AddSingleton<PlaylistImports>();
builder.Services.AddSingleton<PlaylistFiles>();
builder.Services.AddSingleton<FilePlaylistCapability>();
builder.Services.AddSingleton(provider => FilePlaylistCapability.Registration(
    provider.GetRequiredService<FilePlaylistCapability>()));
builder.Services.AddSingleton<MusicSearchService>();
builder.Services.AddSingleton<ProviderStreamOpener>();
builder.Services.AddSingleton<ProviderHlsSessions>();
builder.Services.AddHttpClient(nameof(LastFmSimilarTracks));
builder.Services.AddSingleton<LastFmSimilarTracks>();
builder.Services.AddHttpClient(nameof(ListenBrainzSimilarTracks));
builder.Services.AddSingleton<ListenBrainzSimilarTracks>();
builder.Services.AddHttpClient(DeezerPublicCatalog.ClientName);
builder.Services.AddSingleton<DeezerPublicCatalog>();
builder.Services.AddSingleton<SimilarSourceStatus>();
builder.Services.AddSingleton<SimilarSongSources>();
builder.Services.AddSingleton<TasteService>();
builder.Services.AddHostedService<TasteWarmUp>();
builder.Services.AddHostedService<ListeningStatsWarmUp>();
builder.Services.AddSingleton<PersonalMixService>();
builder.Services.AddSingleton<MixCoverArtLoader>();
builder.Services.AddSingleton<PublicArtworkWarmer>();
builder.Services.AddSingleton<MixCoverImageService>();
builder.Services.AddSingleton<IDurableJobHandler, PersonalMixJobHandler>();
builder.Services.AddSingleton<SmartSongReader>();
builder.Services.AddSingleton<SmartPlaylistService>();
builder.Services.AddSingleton<IDurableJobHandler, SmartPlaylistJobHandler>();
builder.Services.AddSingleton<IDurableJobHandler, ServiceFeedPreparationJobHandler>();
builder.Services.AddSingleton<MusicMixService>();
builder.Services.AddSingleton<AutoplaySeedRoutes>();
builder.Services.AddSingleton<LibraryRadio>();
builder.Services.AddSingleton<MusicCatalogMerge>();
builder.Services.AddSingleton<StreamingArtistCatalog>();
builder.Services.AddSingleton<ArtistServicePages>();
builder.Services.AddSingleton<EmptyServiceArtists>();
builder.Services.AddSingleton<UnplayableSongs>();
builder.Services.AddSingleton<ILibrarySpellings, LibrarySpellings>();


if (backendType == BackendType.Jellyfin)
{
    builder.Services.AddSingleton<IStartupValidator, JellyfinStartupValidator>();
}
else
{
    builder.Services.AddSingleton<IStartupValidator, SubsonicStartupValidator>();
}

// Tests and local contract hosts must never call live providers during startup.
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<StartupValidationOrchestrator>();
}

builder.Services.AddHostedService<CacheCleanupService>();

builder.Services.Configure<SpotifyApiSettings>(builder.Configuration.GetSection("SpotifyApi"));
builder.Services.AddSingleton<SpotifySessionCookieService>();

builder.Services.AddSingleton<IKeptLyricsSidecarService, KeptLyricsSidecarService>();

builder.Services.Configure<ScrobblingSettings>(builder.Configuration.GetSection("Scrobbling"));

// Last.fm requires an identifying User-Agent.
builder.Services.AddHttpClient("LastFm", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd(allstarr.AppIdentity.UserAgent);
    client.Timeout = TimeSpan.FromSeconds(30);
}).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(ListenBrainzServiceEndpoint.CreateHttpHandler);

builder.Services.AddSingleton<ScrobblingHelper>();

// Registration stays unconditional so durable settings can enable lookups without rebuilding DI.
builder.Services.Configure<MusicBrainzSettings>(builder.Configuration.GetSection("MusicBrainz"));
builder.Services.AddHttpClient(MusicBrainzService.HttpClientName, client =>
{
    client.DefaultRequestHeaders.Accept.Add(
        new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
    client.Timeout = TimeSpan.FromSeconds(15);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<MusicBrainzService>();
builder.Services.AddSingleton<IMusicBrainzCatalogClient>(provider =>
    provider.GetRequiredService<MusicBrainzService>());

builder.Services.AddCors(options =>
{
    var corsAllowedOrigins = ParseCsv(GetConfiguredValue(
        builder.Configuration,
        "Cors:AllowedOrigins",
        "CORS_ALLOWED_ORIGINS",
        "CORS__ALLOWED_ORIGINS"));

    var corsAllowedMethods = ParseCsv(GetConfiguredValue(
        builder.Configuration,
        "Cors:AllowedMethods",
        "CORS_ALLOWED_METHODS",
        "CORS__ALLOWED_METHODS"));
    if (corsAllowedMethods.Count == 0)
    {
        corsAllowedMethods = new List<string> { "GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD" };
    }

    var corsAllowedHeaders = ParseCsv(GetConfiguredValue(
        builder.Configuration,
        "Cors:AllowedHeaders",
        "CORS_ALLOWED_HEADERS",
        "CORS__ALLOWED_HEADERS"));
    if (corsAllowedHeaders.Count == 0)
    {
        corsAllowedHeaders = new List<string>
        {
            "Accept",
            "Authorization",
            "Content-Type",
            "Range",
            "X-Requested-With",
            "X-Emby-Authorization",
            "X-Emby-Token",
            "X-MediaBrowser-Token"
        };
    }

    var corsAllowCredentials =
        builder.Configuration.GetValue<bool?>("Cors:AllowCredentials")
        ?? builder.Configuration.GetValue<bool?>("CORS_ALLOW_CREDENTIALS")
        ?? builder.Configuration.GetValue<bool?>("CORS__ALLOW_CREDENTIALS")
        ?? false;

    options.AddDefaultPolicy(policy =>
    {
        policy.WithMethods(corsAllowedMethods.ToArray())
            .WithHeaders(corsAllowedHeaders.ToArray())
            .WithExposedHeaders("X-Content-Duration", "X-Total-Count", "X-Nd-Authorization", "Server-Timing");

        if (corsAllowedOrigins.Count > 0)
        {
            policy.WithOrigins(corsAllowedOrigins.ToArray());

            if (corsAllowCredentials)
            {
                policy.AllowCredentials();
            }
        }
    });
});
builder.Services.AddSingleton<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider>(services =>
    ActivatorUtilities.CreateInstance<AllstarrCorsPolicyProvider>(services));
// Last of the hosted services: its first attempt runs once the others have started and before the ports open, so the
// restart an import may need never cuts off a music app (the web server is started after every hosted service).
builder.Services.AddHostedService<AutomaticLegacyImport>();
// By default .NET stops the whole program when one background service fails, which would also cut music apps off from
// their media server. The failure is logged and the rest keeps running.
builder.Services.Configure<HostOptions>(options => options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

var app = builder.Build();
if (AdminNetworkBindingPolicy.AnswersOnlyWithGuidance(builder.Configuration))
{
    // Setup happens in the dashboard, so the port answers a browser with the ways in instead of staying dead.
    app.Logger.LogWarning(
        "The dashboard on port 5275 is not open to other computers yet. Open it in a browser anyway: the page can " +
        "write a one-time access code to this log that lets that browser in. To open the dashboard to a whole " +
        "network instead, set ADMIN_BIND_ANY_IP=true and ADMIN_TRUSTED_SUBNETS to your network (for example " +
        "192.168.1.0/24) in the .env file beside your compose file, then restart the container. Music apps are " +
        "not affected.");
}
else if (!listenAdminAnyIp && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true")
{
    // A published port cannot reach a listener bound inside the container, and setup happens in the dashboard.
    app.Logger.LogWarning(
        "The dashboard on port 5275 only answers inside this container. To open it, set ADMIN_BIND_ANY_IP=true and " +
        "ADMIN_TRUSTED_SUBNETS to your network (for example 192.168.1.0/24) in the .env file beside your compose file, " +
        "then restart the container. Music apps are not affected.");
}
else if (SetupPendingMusicPortMiddleware.State(builder.Configuration) == SetupPendingMusicPortMiddleware.NotSetUpMessage)
{
    app.Logger.LogInformation("Allstarr isn't set up yet. Open http://localhost:5275 on this computer to start. From another " +
        "computer, run \"ssh -L 5275:127.0.0.1:5275 you@your-server\" there first and open the same address.");
}
// These keys sit unencrypted in the data folder on purpose: encrypting them would need another key in the same folder. Said
// once here instead of the framework's warning at every new key.
app.Logger.LogInformation("Dashboard sign-in cookies are protected with keys kept in {KeyDirectory} inside the data folder. " +
    "They are not encrypted there on purpose; stored passwords and tokens are encrypted with Allstarr's own key ring.",
    dataProtectionKeysDirectory.FullName);
app.Services.GetRequiredService<ProviderDownloadArtifactResolver>().DeleteAbandonedWorkspaces();
app.Services.GetRequiredService<ManagedTrackCacheService>().DeleteUnfinished();

CacheExtensions.InitializeCacheSettings(app.Services);

app.UseMiddleware<RequestLoggingMiddleware>();
// What a request asks the services for goes ahead of background work, until it is answered.
app.Use(async (_, next) =>
{
    using var waiting = ProviderRequestPriority.SomebodyWaits();
    await next();
});
// Before anything reads the path: a path that would mean another route to the media server is refused.
app.UseMiddleware<RequestPathGuardMiddleware>();
app.UseMiddleware<AdminResponseHeadersMiddleware>();

// Downstream policies must see only the forwarded identity accepted by the trust policy.
app.UseForwardedHeaders();
app.UseMiddleware<ClientApiMiddleware>();

// Drop high-confidence scanner paths before they hit the proxy.
app.UseMiddleware<BotProbeBlockMiddleware>();

app.UseExceptionHandler();

app.UseMiddleware<CorrelationMiddleware>();
app.UseMiddleware<PlaybackStartTimingMiddleware>();
// Until setup is finished a music app is told so in its own protocol, before any route expects a media server.
app.UseMiddleware<SetupPendingMusicPortMiddleware>();

app.UseWhen(context => !context.Request.Path.StartsWithSegments("/allstarr/v1/events", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseResponseCompression());

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(120)
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Redirect only when this process owns HTTPS; proxies often terminate it upstream.
if (builder.Configuration.GetValue<bool>("HttpsRedirection:Enabled"))
{
    app.UseHttpsRedirection();
}

// Keep admin assets and authentication on the admin listener.
app.UseMiddleware<AdminNetworkAllowlistMiddleware>();
app.UseMiddleware<AdminBasePathMiddleware>();
// Recheck the namespace after the dashboard prefix has been normalized.
app.UseMiddleware<ClientApiMiddleware>();
app.UseMiddleware<V2RequestMiddleware>();
if (backendType == BackendType.Jellyfin)
{
    app.Use((context, next) =>
    {
        if (JellyfinMusicEndpointPolicy.SongAddress(context.Request.Path.Value) is { } address) context.Request.Path = address;
        return next(context);
    });
}
// Select endpoints after stripping the admin prefix, before authentication.
app.UseRouting();
app.UseMiddleware<RequestBodyLimitMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<AdminStaticFilesMiddleware>();
app.UseMiddleware<AdminAuthenticationMiddleware>();

if (backendType == BackendType.Jellyfin)
{
    app.UseMiddleware<JellyfinMusicEndpointPolicyMiddleware>();
}

// Proxy Jellyfin sockets only after the public API policy classifies them as supported.
app.UseMiddleware<WebSocketProxyMiddleware>();

app.UseAuthorization();

app.UseCors();

app.MapControllers();
if (backendType == BackendType.Jellyfin)
{
    app.MapGet("/allstarr/v1/openapi.json", async (
        [FromKeyedServices("v1")] IOpenApiDocumentProvider documents, CancellationToken cancellationToken) =>
    {
        var document = await documents.GetOpenApiDocumentAsync(cancellationToken);
        return Results.Content(await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1, cancellationToken), "application/json");
    }).AllowAnonymous().ExcludeFromDescription();
}
app.Map("/allstarr/{**rest}", (HttpContext context) => ClientApiError.WriteAsync(context, 404))
    .WithOrder(99).ExcludeFromDescription();

app.MapGet("/health/live", () => Results.Ok(new
{
    status = "live",
    timestamp = DateTimeOffset.UtcNow
}));

static async Task<IResult> StorageReadinessResult(
    PlatformReadinessService readinessService,
    CancellationToken cancellationToken)
{
    var snapshot = await readinessService.CheckAsync(cancellationToken);
    return snapshot.Ready
        ? Results.Ok(snapshot)
        : Results.Json(snapshot, statusCode: StatusCodes.Status503ServiceUnavailable);
}

app.MapGet("/health/ready", StorageReadinessResult);
app.MapGet("/health", StorageReadinessResult);

var startAgain = false;
app.Lifetime.ApplicationStopping.Register(() => startAgain = app.Configuration["Setup:RestartPending"] == "true");
var closing = (Options: app.Services.GetRequiredService<StorageOptions>(), State: app.Services.GetRequiredService<DurableStorageState>());
app.Run();
if (closing.State is { IntegrityCheckedAt: { } checkedAt } && closing.State.GetSnapshot().Readiness == DurableStorageReadiness.Ready)
    DatabaseCleanStop.Record(closing.Options, checkedAt);
if (startAgain) ContainerRestart.StartAgain();

public partial class Program
{
}

// Only one protocol catch-all can be registered; Jellyfin and Subsonic routes conflict.
internal class BackendControllerFeatureProvider : Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider
{
    private readonly BackendType _backendType;

    public BackendControllerFeatureProvider(BackendType backendType)
    {
        _backendType = backendType;
    }

    protected override bool IsController(System.Reflection.TypeInfo typeInfo)
    {
        var isController = base.IsController(typeInfo);
        if (!isController) return false;

        // The client API signs listeners in with their Jellyfin token, so it exists only on a Jellyfin backend.
        if (typeof(ClientApiV2ControllerBase).IsAssignableFrom(typeInfo))
            return _backendType == BackendType.Jellyfin;
        if (typeInfo == typeof(SubsonicPicturesController)) return _backendType == BackendType.Subsonic;

        // Only protocol catch-alls are conditional; an allowlist would send
        // future controllers into the selected catch-all.
        if (typeInfo.Name != "JellyfinController" && typeInfo.Name != "SubsonicController")
        {
            return true;
        }

        return _backendType switch
        {
            BackendType.Jellyfin => typeInfo.Name == "JellyfinController",
            BackendType.Subsonic => typeInfo.Name == "SubsonicController",
            _ => false
        };
    }
}
