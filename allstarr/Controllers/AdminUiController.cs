using allstarr.Providers.Spotify;
using allstarr.Providers.Qobuz;
using allstarr.Providers.Deezer;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Downloads;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Providers;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Models.Admin;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/ui")]
[ServiceFilter(typeof(AdminPortFilter))]
public class AdminUiController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly AdminUiProviders _providers;
    private readonly ProviderStatusManager _providerStatusManager;
    private readonly ProviderAccountOptions _providerAccountOptions;
    private readonly IProviderRegistry? _providerRegistry;
    private readonly IProtocolProviderGateway? _providerGateway;
    private readonly IEffectiveProviderPolicyResolver? _effectivePolicies;
    private readonly ITrackMatchRepository _trackMatches;

    public AdminUiController(
        IConfiguration configuration,
        IOptions<SpotifyApiSettings> spotifyApiSettings,
        IOptions<DeezerSettings> deezerSettings,
        IOptions<QobuzSettings> qobuzSettings,
        ProviderStatusManager providerStatusManager,
        ProviderAccountOptions providerAccountManagementOptions,
        ITrackMatchRepository trackMatches,
        IProviderRegistry? providerRegistry = null,
        IProtocolProviderGateway? providerGateway = null,
        IEffectiveProviderPolicyResolver? effectivePolicies = null)
    {
        _configuration = configuration;
        _providers = new(configuration, spotifyApiSettings.Value, deezerSettings.Value, qobuzSettings.Value,
            providerStatusManager, providerRegistry);
        _providerStatusManager = providerStatusManager;
        _providerAccountOptions = providerAccountManagementOptions;
        _trackMatches = trackMatches;
        _providerRegistry = providerRegistry;
        _providerGateway = providerGateway;
        _effectivePolicies = effectivePolicies;
    }

    [HttpGet("schema")]
    public async Task<IActionResult> GetSchema(CancellationToken cancellationToken = default)
    {
        var activeBackend = _configuration.GetValue<string>("Backend:Type") ?? "Jellyfin";
        var policy = await TryEffectivePolicyAsync(cancellationToken);
        var originNames = await ExtensionOriginNamesAsync(cancellationToken);
        var providers = _providers.Build(originNames, policy);
        if (Session is not { IsAdministrator: true })
        {
            return Ok(new AdminUiSchemaResponse
            {
                ActiveBackend = activeBackend,
                ListenersCanConnectOwnAccounts = _providerAccountOptions.ListenersCanConnectOwnAccounts,
                Providers = providers.Select(item => new AdminUiProvider
                {
                    Id = item.Id,
                    Name = item.Name,
                    Description = item.Description,
                    Icon = item.Icon,
                    LogoUrl = item.LogoUrl,
                    Status = item.Status,
                    UseMode = item.UseMode,
                    Categories = item.Categories,
                    Notes = item.Notes,
                    AccountSettings = item.AccountSettings,
                    ConnectionKind = item.ConnectionKind,
                    UsesSignedSession = item.UsesSignedSession,
                    OriginName = item.OriginName,
                    Audience = item.Audience,
                    SupportedAudiences = item.SupportedAudiences,
                    SharingDescription = item.SharingDescription,
                    ImplementationOrigin = item.ImplementationOrigin,
                    RouteId = item.RouteId,
                    CapabilityRoutes = item.CapabilityRoutes
                }).ToList(),
                Routes =
                [
                    Route("home", "#/", "Home", "home"),
                    Route("playlists", "#/library/playlists", "Playlists", "library"),
                    Route("mappings", "#/library/matches", "Matches", "library"),
                    Route("sources", "#/sources/services", "Sources", "sources"),
                    Route("activity", "#/activity", "Activity", "activity"),
                    Route("preferences", "#/preferences", "Listening preferences", "system")
                ]
            });
        }

        var schema = new AdminUiSchemaResponse
        {
            ActiveBackend = activeBackend,
            ListenersCanConnectOwnAccounts = _providerAccountOptions.ListenersCanConnectOwnAccounts,
            Routes = BuildRoutes(),
            Backends = AdminUiConfigSections.Backends(),
            Providers = providers,
            ProviderSupportMatrix = CurrentProviderSupportCatalog.All.ToList(),
            MultiProviderCategories = ["metadata", "streaming", "download", "playlist", "lyrics", "enrichment"],
            PriorityGroups = _providers.PriorityGroups(activeBackend, policy, providers.Select(provider => provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)),
            ConfigSections = AdminUiConfigSections.Build(),
            ExtensionStore = new AdminUiExtensionStore
            {
                Repositories = [],
                RegistryEnvKey = "",
                StoreEndpoint = "/api/admin/extensions/store",
                InstalledEndpoint = "/api/admin/extensions/packages"
            },
            PluginCapabilities =
            [
                new()
                {
                    Id = "metadata",
                    Label = "Metadata and search",
                    Description = "Discovery only (titles, artists, albums, ISRCs). Playable selection always uses Streaming + Download order.",
                    Supported = true
                },
                new()
                {
                    Id = "playlist",
                    Label = "Playlist discovery",
                    Description = "Enabled playlist extensions use the same account-scoped provider contract as built-ins.",
                    Supported = true
                },
                new()
                {
                    Id = "download",
                    Label = "Download providers",
                    Description = "Enabled download extensions run as durable, idempotent jobs in a managed workspace.",
                    Supported = true
                },
                new()
                {
                    Id = "lyrics",
                    Label = "Lyrics providers",
                    Description = "Enabled lyrics extensions participate through the typed provider contract.",
                    Supported = true
                }
            ]
        };

        return Ok(schema);
    }

    [HttpGet("music-libraries")]
    public async Task<IActionResult> GetMusicLibraries(CancellationToken cancellationToken = default)
    {
        if (Session is not { IsAdministrator: true } session)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator permissions required" });
        }

        IActionResult Unavailable() => StatusCode(StatusCodes.Status502BadGateway, new
        {
            error = "Could not load music libraries from the media server. Check media-server access and try again."
        });

        if (session.AllstarrUserId is not { } userId ||
            string.IsNullOrWhiteSpace(session.BackendInstanceId) ||
            !Enum.TryParse<ProtocolKind>(session.BackendType, true, out var protocol) ||
            protocol is not (ProtocolKind.Jellyfin or ProtocolKind.Subsonic))
            return Unavailable();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(BackendLibraryAccessResolver.Lifetime);
        try
        {
            var context = new ProtocolExecutionContext(protocol, session.BackendInstanceId, session.UserId,
                new AllstarrPrincipal(userId, protocol.ToString().ToLowerInvariant(), session.BackendInstanceId,
                    session.UserId, session.UserName, true),
                "music-libraries", DateTimeOffset.UtcNow.Add(BackendLibraryAccessResolver.Lifetime), deadline.Token);
            var services = HttpContext.RequestServices;
            var source = services.GetRequiredService<IBackendLibraryPermissionSource>();
            using var request = await source.CreateRequestAsync(context, deadline.Token);
            if (request == null) return Unavailable();
            using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(BackendLibraryAccessResolver.HttpClientName);
            using var response = await client.SendAsync(request, deadline.Token);
            if (!response.IsSuccessStatusCode) return Unavailable();
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
            return Ok(BackendMusicLibraries.ReadNamed(protocol, document.RootElement));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            return Unavailable();
        }
    }

    private async Task<EffectiveProviderPolicySnapshot?> TryEffectivePolicyAsync(
        CancellationToken cancellationToken)
    {
        if (_effectivePolicies == null ||
            Session is not { AllstarrUserId: { } userId })
            return null;
        try
        {
            return await _effectivePolicies.ResolveForUserAsync(userId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    [HttpGet("provider-summaries")]
    public async Task<IActionResult> GetProviderSummaries(CancellationToken cancellationToken = default)
    {
        if (Session is not { IsAdministrator: true, AllstarrUserId: not null } session)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator permissions required" });
        }

        var contextFactory = HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await context.ProviderAccounts.AsNoTracking()
            .ToListAsync(cancellationToken);
        accounts = accounts.Where(item => !ProviderAccountSettings.IsRemoved(item)).ToList();
        var publicStatuses = _providerStatusManager.GetAllAccountFreeStatuses()
            .Concat(_providerStatusManager.GetAppleDownloadEndpointStatuses()).ToList();
        var providerIds = accounts.Select(item => item.ProviderId).Concat(publicStatuses.Select(item => item.Provider))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        List<(ProviderRuntimeStatus Status, ProviderCheckHistoryTarget Target)> Checked(string providerId)
        {
            var group = accounts.Where(item => item.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase)).ToList();
            var enabled = group.Where(item => item.Enabled).ToList();
            var statuses = enabled.Count > 0
                ? enabled.SelectMany(account => _providerStatusManager.GetAllManagedStatuses(
                        account.ProviderId, account.Id, new Dictionary<string, string>(), account.Revision)
                    .Select(status => (status, new ProviderCheckHistoryTarget(
                        ProviderRuntimeStatusKey.CreateManaged(status.Provider, status.Capability, account.Id), account.Revision, "", "")))).ToList()
                : group.Count > 0 ? [] : publicStatuses.Where(item => item.Provider == providerId)
                    .Select(status => (status, new ProviderCheckHistoryTarget(
                        ProviderRuntimeStatusKey.CreateAccountFree(status.Provider, status.Capability), (long?)null, "", ""))).ToList();
            return statuses.Where(item => item.status.HasCheckResult &&
                _providerStatusManager.CanTestCapability(item.status.Provider, item.status.Capability)).ToList();
        }
        var checkedByProvider = providerIds.ToDictionary(id => id, Checked, StringComparer.OrdinalIgnoreCase);
        // How many of a failing source's newest stored checks failed in a row, so Home can tell one hiccup from an outage.
        var failureRuns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var history = HttpContext.RequestServices.GetService<ProviderCheckHistory>();
        foreach (var (providerId, items) in checkedByProvider)
        {
            var failing = items.Where(item => item.Status.Health == ProviderHealthState.Degraded).ToList();
            if (failing.Count == 0 || history == null) continue;
            var recent = await history.ReadRecentAsync(failing.Select(item => item.Target).ToArray(), 12, cancellationToken);
            failureRuns[providerId] = recent.GroupBy(item => item.Result.Key)
                .Select(group => group.TakeWhile(item => item.Result.Status.Health != ProviderHealthState.Healthy)
                    .Count(item => item.Result.Status.Health == ProviderHealthState.Degraded))
                .DefaultIfEmpty(0).Max();
        }
        var summaries = providerIds.Select(providerId =>
            {
                var enabled = accounts.Where(item => item.Enabled &&
                    item.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase)).ToList();
                var samples = checkedByProvider[providerId].Select(item => item.Status).ToList();
                // The status table also covers scrobbling, which provider descriptors don't declare.
                var requirements = (_providerRegistry?.TryGet(providerId, out var descriptor) == true
                        ? descriptor!.Capabilities.Select(item => item.AccountRequirement)
                        : [])
                    .Concat(_providerStatusManager.GetAccountRequirements(providerId))
                    .ToList();
                bool? needsAccount = requirements.Count == 0
                    ? null
                    : requirements.Contains(ProviderAccountRequirement.Required);
                return new
                {
                    providerId,
                    needsAccount,
                    connectedAccountName = enabled
                        .Select(item => ProviderAccountNames.DisplayName(item, _providerRegistry)).FirstOrDefault(),
                    connectedAccounts = enabled.OrderBy(item => item.Id).Select(item => new
                    {
                        scope = item.Scope.ToString(),
                        customLabel = ProviderAccountNames.CustomLabel(item, _providerRegistry)
                    }).ToArray(),
                    enabledAccountCount = enabled.Count,
                    capabilityTotal = samples.Count,
                    healthyCapabilityCount = samples.Count(item => item.Health == ProviderHealthState.Healthy),
                    failedCapabilityCount = samples.Count(item => item.Health == ProviderHealthState.Degraded),
                    lastCheckedAt = samples.Max(item => item.TestedAt),
                    successRate = (double?)null,
                    p95LatencyMilliseconds = (long?)null,
                    lastFailureCode = samples.Where(item => item.Health == ProviderHealthState.Degraded)
                        .OrderByDescending(item => item.TestedAt).Select(item => item.ReasonCode).FirstOrDefault(),
                    consecutiveFailures = failureRuns.GetValueOrDefault(providerId)
                };
            })
            .OrderBy(item => item.providerId)
            .ToList();

        return Ok(new { providers = summaries, signInExpiredAccounts = SignInExpiredAccounts(accounts, session) });
    }

    private object[] SignInExpiredAccounts(IEnumerable<ProviderAccountRecord> accounts, AdminAuthSession session) =>
        accounts.Where(account => account.Enabled && !ProviderAccountSettings.IsRemoved(account) &&
                (session.IsAdministrator ? account.Scope == ProviderAccountScope.Shared :
                    account.Scope == ProviderAccountScope.Personal && account.OwnerUserId == session.AllstarrUserId) &&
                _providerStatusManager.GetAccountSignInStatus(account.ProviderId, account.Id, account.Revision).SignInExpired)
            .OrderBy(account => account.ProviderId).ThenBy(account => account.Id)
            .Select(account => (object)new
            {
                providerId = account.ProviderId,
                accountId = account.Id,
                accountName = ProviderAccountNames.DisplayName(account, _providerRegistry)
            }).ToArray();

    [HttpGet("home")]
    public async Task<IActionResult> GetHome(CancellationToken cancellationToken = default, [FromQuery] string? timeZoneId = null)
    {
        if (Session is not { AllstarrUserId: { } userId } session)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "A linked Allstarr user is required" });
        }

        // The parts of Home are read side by side, so a cold start waits only for the slowest one.
        var steps = new ConcurrentQueue<(string Step, TimeSpan Took)>();
        // Database reads run synchronously, so each part yields first and leaves the next one to start.
        async Task<T> Timed<T>(string step, Func<Task<T>> read)
        {
            await Task.Yield();
            var at = Stopwatch.GetTimestamp();
            try { return await read(); }
            finally { steps.Enqueue((step, Stopwatch.GetElapsedTime(at))); }
        }
        var services = HttpContext.RequestServices;
        var contextFactory = services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        var countsOwner = session.IsAdministrator ? null : session.AllstarrUserId;
        var dayStart = HomeCounts.DayStart(DateTimeOffset.UtcNow, timeZoneId);
        var schemaRead = Timed("schema", async () => (await GetSchema(cancellationToken) as OkObjectResult)?.Value as AdminUiSchemaResponse);
        var jobsRead = Timed("jobs", () => ReadRecentHomeValueAsync(services, $"home-jobs:{countsOwner}:{dayStart.UtcTicks}", TimeSpan.FromSeconds(15),
            token => HomeCounts.ReadJobSummaryAsync(contextFactory, countsOwner, dayStart, token), cancellationToken));
        var listeningRead = Timed("listening", () => ReadRecentHomeValueAsync(services, $"home-listening:{countsOwner}:{dayStart.UtcTicks}", TimeSpan.FromSeconds(15),
            token => HomeCounts.ReadListeningSummaryAsync(contextFactory, countsOwner, dayStart, token), cancellationToken));
        Task<(int?, int?)> storageRead = Task.FromResult<(int?, int?)>((null, null));
        if (session.IsAdministrator)
        {
            var downloadRoot = Path.GetFullPath(_configuration["Library:DownloadPath"] ?? "./downloads");
            var keptRoot = services.GetService<ManagedTrackPlacementOptions>()?.RootPath ??
                _configuration["Library:KeptPath"] ?? Path.Combine(downloadRoot, "kept");
            var cacheRoot = ContainerStorageLayout.AudioCacheRoot(_configuration);
            storageRead = Timed<(int?, int?)>("storage", async () => await ReadRecentHomeValueAsync(services, $"home-storage:{downloadRoot}:{keptRoot}", TimeSpan.FromMinutes(1),
                async token =>
                {
                    await using var db = await contextFactory.CreateDbContextAsync(token);
                    return await HomeCounts.ReadStorageCountsAsync(db, downloadRoot, keptRoot, cacheRoot, token);
                }, cancellationToken));
        }
        var summariesRead = session.IsAdministrator
            ? Timed("sources", async () => (await GetProviderSummaries(cancellationToken) as OkObjectResult)?.Value)
            : Task.FromResult<object?>(null);
        var activityRead = Timed("activity", () => ReadHomeActivityAsync(cancellationToken));

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linksQuery = context.PlaylistLinks.AsNoTracking();
        if (!session.IsAdministrator) linksQuery = linksQuery.Where(item => item.OwnerUserId == userId);
        var links = await linksQuery.Select(item => new { item.Id, item.Enabled }).ToArrayAsync(cancellationToken);
        var linkIds = links.Select(item => item.Id).ToArray();
        // These walk every song of every playlist, and Home stays open and refreshing.
        var playlistsRead = Timed("playlists", () => services.GetService<RecentValues>() is { } recentValues && services.GetService<IServiceScopeFactory>() is { } scopes
            ? recentValues.GetAsync($"home-playlists:{countsOwner}:{userId}:{string.Join(',', linkIds)}", TimeSpan.FromMinutes(1), async token =>
            {
                await using var scope = scopes.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<DurablePlaylistProjectionReader>().ReadHomeCountsAsync(countsOwner, linkIds, userId, token);
            }, cancellationToken)
            : services.GetRequiredService<DurablePlaylistProjectionReader>().ReadHomeCountsAsync(countsOwner, linkIds, userId, cancellationToken));
        var storage = services.GetService<DurableStorageState>()?.GetSnapshot();
        var signInExpiredAccounts = SignInExpiredAccounts(await context.ProviderAccounts.AsNoTracking()
            .Where(account => session.IsAdministrator ? account.OwnerUserId == null :
                account.OwnerUserId == session.AllstarrUserId)
            .ToListAsync(cancellationToken), session);

        await Task.WhenAll(schemaRead, jobsRead, listeningRead, storageRead, summariesRead, activityRead, playlistsRead);
        var schema = await schemaRead;
        if (schema == null) return StatusCode(StatusCodes.Status500InternalServerError);
        var playlistCounts = await playlistsRead;
        var jobs = await jobsRead;
        var listening = await listeningRead;
        var (cacheTracks, keptTracks) = await storageRead;
        var providerHealth = session.IsAdministrator
            ? await summariesRead
            : new { providers = Array.Empty<object>(), signInExpiredAccounts };
        var activity = await activityRead;
        var newVersion = session.IsAdministrator && services.GetService<NewVersionCheck>() is { } versions
            ? await versions.StatusAsync(cancellationToken) : null;
        var appsTurnedAway = session.IsAdministrator && services.GetService<ClientApiAvailability>() is { TurnedAway: true } clientApi &&
            !await clientApi.IsEnabledAsync(HttpContext);
        services.GetService<ILogger<AdminUiController>>()?.LogInformation("Home timing: {Steps}", string.Join(", ", steps.Select(item =>
            $"{item.Step} {(int)item.Took.TotalMilliseconds} ms")));

        return Ok(new
        {
            schema,
            status = new
            {
                version = AppVersion.Version,
                backendType = schema.ActiveBackend,
                durableStorage = storage == null ? null : new
                {
                    provider = storage.Provider.ToString(),
                    readiness = storage.Readiness.ToString(),
                    storage.ErrorCode,
                    storage.CheckedAt
                }
            },
            stats = new
            {
                linkedPlaylists = linkIds.Length,
                pausedPlaylists = links.Count(item => !item.Enabled),
                playableTracks = playlistCounts.PlayableTracks,
                unresolvedTracks = playlistCounts.UnresolvedTracks,
                activeJobs = jobs.Active,
                waitingJobs = jobs.Counts.WaitingJobs,
                completedJobsToday = jobs.Counts.CompletedJobsToday,
                failedJobsToday = jobs.Counts.FailedJobsToday,
                completedListens = listening.Completed,
                currentWeekListens = listening.CurrentWeek,
                previousWeekListens = listening.PreviousWeek,
                scrobbleDeliveries = listening.Scrobbles.LastDay,
                scrobblesToday = listening.Scrobbles.Today,
                cacheTracks,
                keptTracks,
                topArtist = listening.TopArtist
            },
            providerHealth,
            signInExpiredAccounts,
            activity,
            newVersion,
            appsTurnedAway
        });
    }

    private static Task<T> ReadRecentHomeValueAsync<T>(IServiceProvider services, string key, TimeSpan lifetime,
        Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) where T : notnull =>
        services.GetService<RecentValues>() is { } recent
            ? recent.GetAsync(key, lifetime, read, cancellationToken)
            : read(cancellationToken);

    [HttpGet("activity")]
    public async Task<IActionResult> GetDashboardActivity(
        [FromQuery] int limit = 20,
        [FromQuery] DateTimeOffset? before = null,
        [FromQuery] Guid? beforeId = null,
        CancellationToken cancellationToken = default,
        [FromQuery] string scope = "mine")
    {
        if (Session is not { AllstarrUserId: { } userId } session)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "A linked Allstarr user is required" });
        }

        if (scope is not ("mine" or "everyone")) return BadRequest(new { error = "Unknown activity scope" });
        if (scope == "everyone" && !session.IsAdministrator) return Forbid();
        var everyone = session.IsAdministrator && scope == "everyone";
        return Ok(await ReadActivityAsync(new(userId, session.IsAdministrator, everyone, Math.Clamp(limit, 1, 100), before, beforeId, Home: false), cancellationToken));
    }

    internal Task<AdminUiActivityPage> ReadHomeActivityAsync(CancellationToken cancellationToken = default)
    {
        var session = Session!;
        return ReadActivityAsync(new(session.AllstarrUserId!.Value, session.IsAdministrator, Everyone: false,
            Limit: 24, Before: null, BeforeId: null, Home: true), cancellationToken);
    }

    private async Task<AdminUiActivityPage> ReadActivityAsync(DashboardActivityRequest request, CancellationToken cancellationToken)
    {
        var services = HttpContext.RequestServices;
        var reader = new DashboardActivityReader(services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>(),
            _trackMatches, _effectivePolicies, _providerGateway, request, cancellationToken);
        var page = await reader.ReadAsync();
        services.GetService<ILogger<AdminUiController>>()?.LogInformation("Activity timing: {Steps}", reader.Timing);
        return page;
    }

    private AdminAuthSession? Session => ControllerContext.HttpContext?.AdminSession();

    private static List<AdminUiRoute> BuildRoutes() =>
    [
        Route("home", "#/home", "Home", "home"),
        Route("library", "#/library", "Library", "library"),
        Route("sources", "#/sources", "Sources", "sources"),
        Route("activity", "#/activity", "Event log", "activity"),
        Route("settings", "#/settings", "Settings", "settings")
    ];

    private static AdminUiRoute Route(string id, string path, string label, string zone) =>
        new() { Id = id, Path = path, Label = label, Zone = zone };

    // Extensions are labelled with the registry they came from; everything else is built in.
    private async Task<IReadOnlyDictionary<string, string>> ExtensionOriginNamesAsync(CancellationToken cancellationToken)
    {
        var factory = HttpContext?.RequestServices?.GetService<IDbContextFactory<AllstarrDbContext>>();
        if (factory == null) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await (from package in db.ExtensionPackages.AsNoTracking()
                          where package.State == ExtensionPackageState.Active && package.RegistryId != null
                          join registry in db.ExtensionRegistries.AsNoTracking() on package.RegistryId equals registry.Id
                          select new { package.ExtensionId, registry.Name }).ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.ExtensionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
    }
}

public sealed record AdminUiActivityItem(
    string Id,
    string Kind,
    string Source,
    string Label,
    string State,
    string Detail,
    DateTimeOffset OccurredAt,
    string? CorrelationId = null,
    string Severity = "info",
    string? ProviderId = null,
    string? PlaylistLinkId = null,
    string? PlaylistName = null,
    string? ArtworkUrl = null,
    string? SourceTitle = null,
    string? SourceArtist = null,
    string? SourceAlbum = null,
    string? TargetProviderId = null,
    string? TargetTitle = null,
    string? TargetArtist = null,
    string? ConfidenceLabel = null,
    string? Isrc = null,
    string? SourceProviderTrackId = null,
    string? TargetProviderTrackId = null,
    string? BackendItemId = null,
    string? RouteDecisionId = null,
    string? ActorUserId = null,
    string? Action = null,
    long? DurationMilliseconds = null,
    IReadOnlyDictionary<string, string>? TechnicalDetails = null,
    string? ActorDisplayName = null,
    string? JobId = null,
    string? Recovery = null,
    string? ActionHref = null,
    string? ActionLabel = null)
{
    public bool IsRoutine => ActivityPresentation.IsRoutine(Label, State, Severity, Action);
}

internal sealed record AdminUiActivityPage(
    [property: JsonPropertyName("items")] AdminUiActivityItem[] Items,
    [property: JsonPropertyName("hasMore")] bool HasMore,
    [property: JsonPropertyName("nextCursor")] DateTimeOffset? NextCursor,
    [property: JsonPropertyName("nextCursorId")] string? NextCursorId);
