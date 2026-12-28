using allstarr.Core.Caching;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Providers;
using System.Diagnostics;
using allstarr.Core.Health;
using allstarr.Core.Configuration;
using allstarr.Core.Extensions;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Filters;
using allstarr.Core.Identity;
using allstarr.Core.Capabilities;
using allstarr.Core.Intelligence;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Models.Admin;
using allstarr.Models.Settings;
using allstarr.Services.Common;
using allstarr.Services.Admin;
using allstarr.Services.Spotify;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Globalization;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/ui")]
[ServiceFilter(typeof(AdminPortFilter))]
public class AdminUiController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly SpotifyApiSettings _spotifyApiSettings;
    private readonly DeezerSettings _deezerSettings;
    private readonly QobuzSettings _qobuzSettings;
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
        IOptions<AppleDownloadSettings> appleMusicSettings,
        IOptions<MusicBrainzSettings> musicBrainzSettings,
        ExtensionManager extensionManager,
        ProviderStatusManager providerStatusManager,
        ProviderAccountOptions providerAccountManagementOptions,
        ITrackMatchRepository trackMatches,
        IProviderRegistry? providerRegistry = null,
        IProtocolProviderGateway? providerGateway = null,
        IEffectiveProviderPolicyResolver? effectivePolicies = null)
    {
        _configuration = configuration;
        _spotifyApiSettings = spotifyApiSettings.Value;
        _deezerSettings = deezerSettings.Value;
        _qobuzSettings = qobuzSettings.Value;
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
        var disabledProviders = policy?.DisabledProviders;
        var originNames = await ExtensionOriginNamesAsync(cancellationToken);
        if (!IsAdministratorSession())
        {
            return Ok(new AdminUiSchemaResponse
            {
                ActiveBackend = activeBackend,
                ListenersCanConnectOwnAccounts = _providerAccountOptions.ListenersCanConnectOwnAccounts,
                Providers = BuildProviders(disabledProviders, originNames, policy).Select(item => new AdminUiProvider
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

        var providers = BuildProviders(disabledProviders, originNames, policy);
        var schema = new AdminUiSchemaResponse
        {
            ActiveBackend = activeBackend,
            ListenersCanConnectOwnAccounts = _providerAccountOptions.ListenersCanConnectOwnAccounts,
            Routes = BuildRoutes(),
            Backends = BuildBackends(),
            Providers = providers,
            ProviderSupportMatrix = CurrentProviderSupportCatalog.All.ToList(),
            MultiProviderCategories = ["metadata", "streaming", "download", "playlist", "lyrics", "enrichment"],
            PriorityGroups = BuildPriorityGroups(policy, providers.Select(provider => provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)),
            ConfigSections = BuildConfigSections(),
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
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession { IsAdministrator: true } session)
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
            !HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession { AllstarrUserId: { } userId })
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
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var sessionValue) ||
            sessionValue is not AdminAuthSession { IsAdministrator: true, AllstarrUserId: not null } session)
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
        // Each source's checked capabilities, with the key and revision their stored check history is kept under.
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
            var failing = items.Where(item => item.Status.Health == allstarr.Core.Providers.ProviderHealthState.Degraded).ToList();
            if (failing.Count == 0 || history == null) continue;
            var recent = await history.ReadRecentAsync(failing.Select(item => item.Target).ToArray(), 12, cancellationToken);
            failureRuns[providerId] = recent.GroupBy(item => item.Result.Key)
                .Select(group => group.TakeWhile(item => item.Result.Status.Health != allstarr.Core.Providers.ProviderHealthState.Healthy)
                    .Count(item => item.Result.Status.Health == allstarr.Core.Providers.ProviderHealthState.Degraded))
                .DefaultIfEmpty(0).Max();
        }
        var summaries = providerIds.Select(providerId =>
            {
                var group = accounts.Where(item => item.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase)).ToList();
                var enabled = group.Where(item => item.Enabled).ToList();
                var samples = checkedByProvider[providerId].Select(item => item.Status).ToList();
                // Home shows no account count for a source that works fully without one. The status
                // table also covers scrobbling, which provider descriptors don't declare.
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
                    healthyCapabilityCount = samples.Count(item => item.Health == allstarr.Core.Providers.ProviderHealthState.Healthy),
                    failedCapabilityCount = samples.Count(item => item.Health == allstarr.Core.Providers.ProviderHealthState.Degraded),
                    lastCheckedAt = samples.Max(item => item.TestedAt),
                    successRate = (double?)null,
                    p95LatencyMilliseconds = (long?)null,
                    lastFailureCode = samples.Where(item => item.Health == allstarr.Core.Providers.ProviderHealthState.Degraded)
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
    public async Task<IActionResult> GetHome(CancellationToken cancellationToken = default)
    {
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession { AllstarrUserId: not null } session ||
            !session.IsAdministrator && session.AllstarrUserId is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "A linked Allstarr user is required" });
        }

        // The parts of Home read different tables and services, so they run side by side: a cold start waits for the
        // slowest part rather than for all of them in turn.
        var steps = new System.Collections.Concurrent.ConcurrentQueue<(string Step, TimeSpan Took)>();
        // Each part yields before it starts, so it continues on its own while the next one starts; Home awaits them all.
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
        var countsViewer = session.AllstarrUserId.Value;
        var schemaRead = Timed("schema", async () => (await GetSchema(cancellationToken) as OkObjectResult)?.Value as AdminUiSchemaResponse);
        var jobsRead = Timed("jobs", () => ReadRecentHomeValueAsync(services, $"home-jobs:{countsOwner}", TimeSpan.FromSeconds(15),
            token => ReadHomeJobSummaryAsync(contextFactory, countsOwner, token), cancellationToken));
        var listeningRead = Timed("listening", () => ReadRecentHomeValueAsync(services, $"home-listening:{countsOwner}", TimeSpan.FromSeconds(15),
            token => ReadHomeListeningSummaryAsync(contextFactory, countsOwner, token), cancellationToken));
        Task<(int?, int?)> storageRead = Task.FromResult<(int?, int?)>((null, null));
        if (session.IsAdministrator)
        {
            var downloadRoot = Path.GetFullPath(_configuration["Library:DownloadPath"] ?? "./downloads");
            var keptRoot = services.GetService<allstarr.Core.Downloads.ManagedTrackPlacementOptions>()?.RootPath ??
                _configuration["Library:KeptPath"] ?? Path.Combine(downloadRoot, "kept");
            var cacheRoot = ContainerStorageLayout.AudioCacheRoot(_configuration);
            storageRead = Timed<(int?, int?)>("storage", async () => await ReadRecentHomeValueAsync(services, $"home-storage:{downloadRoot}:{keptRoot}", TimeSpan.FromMinutes(1),
                async token =>
                {
                    await using var db = await contextFactory.CreateDbContextAsync(token);
                    return await ReadExistingStorageCountsAsync(db, downloadRoot, keptRoot, cacheRoot, token);
                }, cancellationToken));
        }
        var summariesRead = session.IsAdministrator
            ? Timed("sources", async () => (await GetProviderSummaries(cancellationToken) as OkObjectResult)?.Value)
            : Task.FromResult<object?>(null);
        var activityRead = Timed("activity", () => ReadHomeActivityAsync(cancellationToken));

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linksQuery = context.PlaylistLinks.AsNoTracking();
        if (!session.IsAdministrator && session.AllstarrUserId is { } ownerUserId)
        {
            linksQuery = linksQuery.Where(item => item.OwnerUserId == ownerUserId);
        }

        var links = await linksQuery.Select(item => new { item.Id, item.Enabled }).ToArrayAsync(cancellationToken);
        var linkIds = links.Select(item => item.Id).ToArray();
        // These walk every song of every playlist, and Home stays open and refreshing.
        var playlistsRead = Timed("playlists", () => services.GetService<RecentValues>() is { } recentValues && services.GetService<IServiceScopeFactory>() is { } scopes
            ? recentValues.GetAsync($"home-playlists:{countsOwner}:{countsViewer}:{string.Join(',', linkIds)}", TimeSpan.FromMinutes(1), async token =>
            {
                await using var scope = scopes.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<DurablePlaylistProjectionReader>().ReadHomeCountsAsync(countsOwner, linkIds, countsViewer, token);
            }, cancellationToken)
            : services.GetRequiredService<DurablePlaylistProjectionReader>().ReadHomeCountsAsync(countsOwner, linkIds, countsViewer, cancellationToken));
        var storage = services.GetService<DurableStorageState>()?.GetSnapshot();
        var signInExpiredAccounts = SignInExpiredAccounts(await context.ProviderAccounts.AsNoTracking()
            .Where(account => session.IsAdministrator ? account.OwnerUserId == null :
                account.OwnerUserId == session.AllstarrUserId)
            .ToListAsync(cancellationToken), session);

        await Task.WhenAll(schemaRead, jobsRead, listeningRead, storageRead, summariesRead, activityRead, playlistsRead);
        var schema = await schemaRead;
        if (schema == null) return StatusCode(StatusCodes.Status500InternalServerError);
        var playlistCounts = await playlistsRead;
        var jobSummary = await jobsRead;
        var activeJobs = jobSummary.Active;
        var jobCounts = jobSummary.Counts;
        var listening = await listeningRead;
        var completedListens = listening.Completed;
        var currentWeekListens = listening.CurrentWeek;
        var previousWeekListens = listening.PreviousWeek;
        var scrobbleCounts = listening.Scrobbles;
        var topArtist = listening.TopArtist;
        var (cacheTracks, keptTracks) = await storageRead;
        var providerHealth = session.IsAdministrator
            ? await summariesRead
            : new { providers = Array.Empty<object>(), signInExpiredAccounts };
        var activity = await activityRead;
        // Part of this answer, so opening Home asks no separate question for its new-version notice.
        var newVersion = session.IsAdministrator && services.GetService<allstarr.Core.Operations.NewVersionCheck>() is { } versions
            ? await versions.StatusAsync(cancellationToken) : null;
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
                activeJobs,
                waitingJobs = jobCounts.WaitingJobs,
                completedJobsToday = jobCounts.CompletedJobsToday,
                failedJobsToday = jobCounts.FailedJobsToday,
                completedListens,
                currentWeekListens,
                previousWeekListens,
                scrobbleDeliveries = scrobbleCounts.LastDay,
                scrobblesToday = scrobbleCounts.Today,
                cacheTracks,
                keptTracks,
                topArtist
            },
            providerHealth,
            signInExpiredAccounts,
            activity,
            newVersion
        });
    }

    private sealed record HomeJobSummary(int Active, (int WaitingJobs, int CompletedJobsToday, int FailedJobsToday) Counts);
    // The dashboard reads these exact JSON names.
    private sealed record HomeArtist([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("listens")] int Listens);
    private sealed record HomeListeningSummary(int Completed, int CurrentWeek, int PreviousWeek,
        (int LastDay, int Today) Scrobbles, HomeArtist? TopArtist);

    private static Task<T> ReadRecentHomeValueAsync<T>(IServiceProvider services, string key, TimeSpan lifetime,
        Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) where T : notnull =>
        services.GetService<RecentValues>() is { } recent
            ? recent.GetAsync(key, lifetime, read, cancellationToken)
            : read(cancellationToken);

    private static async Task<HomeJobSummary> ReadHomeJobSummaryAsync(IDbContextFactory<AllstarrDbContext> factory,
        Guid? owner, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var jobs = db.Jobs.AsNoTracking();
        if (owner.HasValue) jobs = jobs.Where(item => item.OwnerUserId == owner.Value);
        var active = await jobs.CountAsync(item => item.State == DurableJobState.Pending ||
            item.State == DurableJobState.Running || item.State == DurableJobState.RetryScheduled, cancellationToken);
        return new(active, await ReadHomeJobCountsAsync(jobs, DateTimeOffset.UtcNow, cancellationToken));
    }

    private static async Task<HomeListeningSummary> ReadHomeListeningSummaryAsync(IDbContextFactory<AllstarrDbContext> factory,
        Guid? owner, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var listens = db.ListeningEvents.AsNoTracking();
        var deliveries = db.PlaybackDeliveryCheckpoints.AsNoTracking();
        if (owner.HasValue)
        {
            listens = listens.Where(item => item.OwnerUserId == owner.Value);
            deliveries = deliveries.Where(item => item.OwnerUserId == owner.Value);
        }
        var now = DateTimeOffset.UtcNow;
        var lastDay = now.AddDays(-1);
        var currentWeekStart = now.AddDays(-7);
        var previousWeekStart = now.AddDays(-14);
        var lastMonth = now.AddDays(-30);
        var counts = await listens.Where(item => item.State == ListeningEventState.Completed && item.ListenedAt >= previousWeekStart)
            .GroupBy(item => 1).Select(group => new
            {
                Completed = group.Count(item => item.ListenedAt >= lastDay),
                CurrentWeek = group.Count(item => item.ListenedAt >= currentWeekStart),
                PreviousWeek = group.Count(item => item.ListenedAt < currentWeekStart)
            }).SingleOrDefaultAsync(cancellationToken);
        var artist = await listens.Where(item => item.State == ListeningEventState.Completed && item.ListenedAt >= lastMonth && item.Artist != null)
            .GroupBy(item => item.Artist).Select(group => new { Name = group.Key, Listens = group.Count() })
            .OrderByDescending(item => item.Listens).ThenBy(item => item.Name).FirstOrDefaultAsync(cancellationToken);
        return new(counts?.Completed ?? 0, counts?.CurrentWeek ?? 0, counts?.PreviousWeek ?? 0,
            await ReadHomeScrobbleCountsAsync(deliveries, now, cancellationToken),
            artist == null ? null : new(artist.Name, artist.Listens));
    }

    internal static async Task<(int LastDay, int Today)> ReadHomeScrobbleCountsAsync(
        IQueryable<PlaybackDeliveryCheckpointEntity> deliveries, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var lastDay = now.AddHours(-24);
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);
        var counts = await deliveries.Where(item => item.Kind == PlaybackScrobbleDeliveryKind.Completed &&
            item.UpdatedAt >= lastDay && item.UpdatedAt < dayEnd &&
            (item.State == ScopedPlaybackScrobbleOutcome.Delivered ||
             item.State == ScopedPlaybackScrobbleOutcome.Ignored &&
             item.ProviderCode != "listen-incomplete" && item.ProviderCode != "listen-not-completed" && item.ProviderCode != "dismissed"))
            .GroupBy(item => 1)
            .Select(group => new { LastDay = group.Count(), Today = group.Count(item => item.UpdatedAt >= dayStart) })
            .SingleOrDefaultAsync(cancellationToken);
        return (counts?.LastDay ?? 0, counts?.Today ?? 0);
    }

    internal static async Task<(int WaitingJobs, int CompletedJobsToday, int FailedJobsToday)> ReadHomeJobCountsAsync(
        IQueryable<DurableJobRecord> jobs, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);
        var waiting = await jobs.CountAsync(item => item.State == DurableJobState.Pending ||
            item.State == DurableJobState.RetryScheduled, cancellationToken);
        var completed = await jobs.CountAsync(item => item.State == DurableJobState.Succeeded &&
            item.CompletedAt >= dayStart && item.CompletedAt < dayEnd, cancellationToken);
        var failed = await jobs.CountAsync(item => item.State == DurableJobState.Failed &&
            item.CompletedAt >= dayStart && item.CompletedAt < dayEnd, cancellationToken);
        return (waiting, completed, failed);
    }

    internal static async Task<(int CacheTracks, int KeptTracks)> ReadExistingStorageCountsAsync(
        AllstarrDbContext context, string downloadRoot, string keptRoot, string? cacheRoot = null,
        CancellationToken cancellationToken = default)
    {
        var paths = await context.DownloadedSongMappings.AsNoTracking().Select(item => item.LocalPath).ToArrayAsync(cancellationToken);
        var managed = await context.ManagedFiles.AsNoTracking().Where(item => item.RemovedAt == null)
            .Select(item => item.CanonicalPath).ToArrayAsync(cancellationToken);
        // Songs version 2 kept or downloaded stay where they were, outside these folders; the Kept page lists them, so
        // they count as kept here too.
        var imported = await (from adoption in context.Set<LegacyMediaAdoptionRecord>().AsNoTracking()
                              join file in context.ManagedFiles.AsNoTracking() on adoption.ManagedFileId equals file.Id
                              where file.RemovedAt == null
                              select file.CanonicalPath).ToArrayAsync(cancellationToken);
        return CountExistingStorageMappings(paths.Concat(managed), downloadRoot, keptRoot, cacheRoot, imported);
    }

    private static bool IsStoredUnder(string path, string root)
    {
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
            return relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                   !Path.IsPathRooted(relative);
        }
        catch
        {
            return false;
        }
    }

    internal static (int CacheTracks, int KeptTracks) CountExistingStorageMappings(
        IEnumerable<string> paths,
        string downloadRoot,
        string? keptRoot = null,
        string? cacheRoot = null,
        IEnumerable<string>? imported = null)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var cacheTracks = 0;
        var keptTracks = 0;
        var importedPaths = new HashSet<string>(seen.Comparer);
        foreach (var path in imported ?? [])
            try { importedPaths.Add(Path.GetFullPath(path)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        foreach (var path in paths)
        {
            if (importedPaths.Contains(Path.GetFullPath(path)))
            {
                if (System.IO.File.Exists(path) && seen.Add(Path.GetFullPath(path))) keptTracks++;
                continue;
            }
            if (!System.IO.File.Exists(path) || !seen.Add(Path.GetFullPath(path))) continue;
            if (IsStoredUnder(path, cacheRoot ?? Path.Combine(downloadRoot, "cache")) ||
                IsStoredUnder(path, Path.Combine(downloadRoot, "transcoded")))
            {
                cacheTracks++;
            }
            else if (IsStoredUnder(path, Path.Combine(downloadRoot, "permanent")) ||
                     IsStoredUnder(path, Path.Combine(downloadRoot, "kept")) ||
                     keptRoot != null && IsStoredUnder(path, keptRoot))
            {
                keptTracks++;
            }
        }
        return (cacheTracks, keptTracks);
    }

    [HttpGet("activity")]
    public async Task<IActionResult> GetDashboardActivity(
        [FromQuery] int limit = 20,
        [FromQuery] DateTimeOffset? before = null,
        [FromQuery] Guid? beforeId = null,
        CancellationToken cancellationToken = default,
        [FromQuery] string scope = "mine")
        => await ReadActivityAsync(limit, before, beforeId, cancellationToken, scope, home: false);

    private async Task<IActionResult> ReadActivityAsync(int limit, DateTimeOffset? before, Guid? beforeId,
        CancellationToken cancellationToken, string scope, bool home)
    {
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var sessionValue) ||
            sessionValue is not AdminAuthSession { AllstarrUserId: { } userId } session)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "A linked Allstarr user is required" });
        }

        if (scope is not ("mine" or "everyone")) return BadRequest(new { error = "Unknown activity scope" });
        if (scope == "everyone" && !session.IsAdministrator) return Forbid();
        var everyone = session.IsAdministrator && scope == "everyone";

        limit = Math.Clamp(limit, 1, 100);
        var scanLimit = home ? limit + 1 : Math.Min(500, limit * 5);
        var contextFactory = HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        var activityTimings = new List<(string Step, long At)> { ("start", Stopwatch.GetTimestamp()) };
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await context.ProviderAccounts.AsNoTracking()
            .Where(item => session.IsAdministrator || item.OwnerUserId == userId || item.OwnerUserId == null)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        activityTimings.Add(("accounts", Stopwatch.GetTimestamp()));
        // The owner is compared through a default so SQLite walks the newest-first index and stops at the limit,
        // instead of reading every row of a listener with a long history and sorting them all.
        var jobSource = home
            ? context.Jobs.FromSqlRaw(HomeActivityPolicy.JobQuery).AsNoTracking()
            : ActivityJobPresentation.HistoryJobs(context.Jobs.AsNoTracking());
        jobSource = home ? jobSource.Where(item => item.OwnerUserId == userId)
            : jobSource.Where(item => everyone || (item.OwnerUserId ?? Guid.Empty) == userId);
        if (home)
            jobSource = jobSource.Where(item => (item.Type != TrackRematchJobHandler.Type ||
                item.State != DurableJobState.RetryScheduled || item.LastAttemptOutcome != "deferred" ||
                item.LastErrorCode != null && item.LastErrorCode != "track_rematch_batch_pending") &&
                // Work waiting for a busy MusicBrainz or Last.fm is not news; a long outage turns into retries that are.
                (item.State != DurableJobState.RetryScheduled || item.LastAttemptOutcome != "deferred" ||
                 item.LastErrorCode != BusySourceWait.Code));
        var jobs = await jobSource
            .Where(item => !before.HasValue || item.UpdatedAt < before.Value ||
                (item.UpdatedAt == before.Value && beforeId.HasValue && item.Id.CompareTo(beforeId.Value) < 0))
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id)
            .Take(scanLimit)
            .ToListAsync(cancellationToken);
        activityTimings.Add(("jobs", Stopwatch.GetTimestamp()));
        var playlistRuns = await context.PlaylistSyncRuns.AsNoTracking()
            .Where(item => !home || item.State != PlaylistSyncState.Pending)
            .Where(item => (everyone || item.OwnerUserId == userId) &&
                (!before.HasValue || (item.CompletedAt ?? item.StartedAt) < before.Value ||
                ((item.CompletedAt ?? item.StartedAt) == before.Value && beforeId.HasValue && item.Id.CompareTo(beforeId.Value) < 0)))
            .OrderByDescending(item => item.CompletedAt ?? item.StartedAt).ThenByDescending(item => item.Id)
            .Take(scanLimit)
            .ToListAsync(cancellationToken);
        var playlistLinkIds = playlistRuns.Select(item => item.PlaylistLinkId).Distinct().ToArray();
        var playlistLinks = playlistLinkIds.Length == 0
            ? new Dictionary<Guid, PlaylistLinkRecord>()
            : await context.PlaylistLinks.AsNoTracking()
                .Where(item => playlistLinkIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, cancellationToken);
        var playlistSnapshots = playlistLinkIds.Length == 0
            ? new Dictionary<(Guid OwnerUserId, Guid PlaylistLinkId), PlaylistSourceSnapshotRecord>()
            : (await context.PlaylistSourceSnapshots.AsNoTracking()
                .Where(item =>
                    playlistLinkIds.Contains(item.PlaylistLinkId) &&
                    item.PublishedAt.HasValue && context.PlaylistLinks.Any(link => link.Id == item.PlaylistLinkId && link.OwnerUserId == item.OwnerUserId))
                .GroupBy(item => new { item.OwnerUserId, item.PlaylistLinkId })
                .Select(group => group.OrderByDescending(item => item.SnapshotVersion)
                    .ThenByDescending(item => item.RetrievedAt).First())
                .ToListAsync(cancellationToken))
                .ToDictionary(item => (item.OwnerUserId, item.PlaylistLinkId));
        activityTimings.Add(("playlists", Stopwatch.GetTimestamp()));
        var matchActivity = await _trackMatches.GetActivityDataAsync(
            new TrackMatchActor(userId, everyone),
            before,
            beforeId,
            scanLimit,
            cancellationToken);
        var matches = matchActivity.Decisions;
        var externalSnapshots = matchActivity.Snapshots.ToDictionary(item => item.Id);
        var providerIdentities = matchActivity.ProviderIdentities;
        var providerIdentityById = providerIdentities.ToDictionary(item => item.Id);
        var providerIdentitiesByHash = providerIdentities
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var providerIdentitiesByCanonical = providerIdentities
            .GroupBy(item => item.CanonicalRecordingId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var libraryTracks = matchActivity.LibraryTracks;
        activityTimings.Add(("matches", Stopwatch.GetTimestamp()));
        var auditSource = home
            ? context.AuditEvents.FromSqlRaw(HomeActivityPolicy.AuditQuery).AsNoTracking()
            : ActivityJobPresentation.HistoryAudits(context);
        auditSource = home ? auditSource.Where(item => item.ActorUserId == userId)
            : auditSource.Where(item => everyone || (item.ActorUserId ?? Guid.Empty) == userId);
        var audits = await auditSource
            .Where(item => item.Category != allstarr.Core.Playback.PlaybackStartTimingStore.Category)
            // Per-song upkeep that earlier versions recorded one event at a time (a first index wrote two per song); the
            // scan's own summary stands for it, and the rows would otherwise fill every page before older events.
            .Where(item => !(item.Category == "library-index" && (item.Action == "track.create" || item.Action == "track.update")) &&
                !(item.Category == "track-identity" &&
                  (item.Action == "canonical-recording.create" || item.Action == "canonical-recording.enrich")))
            .Where(item => !before.HasValue || item.CreatedAt < before.Value ||
                (item.CreatedAt == before.Value && beforeId.HasValue && item.Id.CompareTo(beforeId.Value) < 0))
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Take(scanLimit)
            .ToListAsync(cancellationToken);
        if (session.IsAdministrator && !everyone)
        {
            // An import made by itself on a Subsonic server has no administrator to belong to, and neither has an update an
            // extension made by itself; every administrator sees them.
            var householdEvents = await context.AuditEvents.AsNoTracking()
                .Where(item => item.ActorUserId == null &&
                    (item.Category == "configuration-migration" && item.Action == "legacy-env.apply" ||
                     item.Category == ExtensionControlPlaneService.UpdateActivityCategory) &&
                    (!before.HasValue || item.CreatedAt < before.Value ||
                     (item.CreatedAt == before.Value && beforeId.HasValue && item.Id.CompareTo(beforeId.Value) < 0)))
                .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
                .Take(scanLimit)
                .ToListAsync(cancellationToken);
            if (householdEvents.Count > 0)
                audits = audits.Concat(householdEvents).OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
                    .Take(scanLimit).ToList();
        }
        activityTimings.Add(("audits", Stopwatch.GetTimestamp()));
        var extensionLogs = await context.ExtensionLogs.AsNoTracking()
            .Where(item => everyone && (!before.HasValue || item.CreatedAt < before.Value ||
                (item.CreatedAt == before.Value && beforeId.HasValue && item.Id.CompareTo(beforeId.Value) < 0)))
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
            .Take(scanLimit)
            .ToListAsync(cancellationToken);
        activityTimings.Add(("extension logs", Stopwatch.GetTimestamp()));
        var downloadArtifacts = await context.ProviderDownloadArtifacts.AsNoTracking()
            .Where(item => (everyone || item.OwnerUserId == userId) &&
                (!before.HasValue || item.VerifiedAt < before.Value ||
                (item.VerifiedAt == before.Value && beforeId.HasValue && item.Id.CompareTo(beforeId.Value) < 0)))
            .OrderByDescending(item => item.VerifiedAt).ThenByDescending(item => item.Id)
            .Take(scanLimit)
            .ToListAsync(cancellationToken);
        activityTimings.Add(("downloads", Stopwatch.GetTimestamp()));
        var auditJobIds = audits.Select(AuditJobReference).OfType<Guid>();
        var knownJobIds = jobs.Select(item => item.Id).ToHashSet();
        var relatedIds = auditJobIds.Concat(downloadArtifacts.Select(item => item.DurableJobId)).Concat(playlistRuns.Select(item => item.JobId).OfType<Guid>())
            .Where(id => !knownJobIds.Contains(id)).Distinct().ToArray();
        var relatedJobs = relatedIds.Length == 0 ? [] : await context.Jobs.AsNoTracking()
            .Where(item => relatedIds.Contains(item.Id) && (everyone || item.OwnerUserId == userId))
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id)
            .Take(scanLimit * 3).ToArrayAsync(cancellationToken);
        var activityJobs = jobs.Concat(relatedJobs).ToDictionary(item => item.Id);
        activityTimings.Add(("related jobs", Stopwatch.GetTimestamp()));
        var jobDisplays = await ActivityJobPresentation.ResolveAsync(context, activityJobs.Values.ToArray(), cancellationToken, session.IsAdministrator);
        activityTimings.Add(("job names", Stopwatch.GetTimestamp()));
        var artifactAccountIds = downloadArtifacts.Select(item => item.ProviderAccountId).OfType<Guid>().Distinct().ToArray();
        var artifactProviderIds = downloadArtifacts.Select(item => item.ProviderId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var artifactExternalIds = downloadArtifacts.Select(item => item.SourceExternalTrackId).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var downloadMappings = artifactAccountIds.Length == 0 || artifactExternalIds.Length == 0
            ? []
            : await context.DownloadedSongMappings.AsNoTracking()
                .Where(item => item.ProviderAccountId.HasValue && artifactAccountIds.Contains(item.ProviderAccountId.Value) &&
                    artifactProviderIds.Contains(item.ProviderId) && artifactExternalIds.Contains(item.ExternalId))
                .ToArrayAsync(cancellationToken);
        activityTimings.Add(("download mappings", Stopwatch.GetTimestamp()));
        var mappingByArtifact = new Dictionary<Guid, (string? Title, string? Artist)>();
        foreach (var artifact in downloadArtifacts)
        {
            if (artifact.ProviderAccountId is not { } accountId || artifact.SourceExternalTrackId is not { } externalId ||
                !accounts.TryGetValue(accountId, out var account) ||
                account.OwnerUserId is { } accountOwner && accountOwner != artifact.OwnerUserId ||
                artifact.SourceAccountRevision is { } sourceRevision && sourceRevision != account.Revision) continue;
            var mapping = downloadMappings.FirstOrDefault(item => item.ProviderAccountId == accountId &&
                item.ProviderId.Equals(artifact.ProviderId, StringComparison.OrdinalIgnoreCase) && item.ExternalId == externalId);
            if (mapping != null)
                mappingByArtifact[artifact.Id] = (ActivityPresentation.SafeText(mapping.Title, 500), ActivityPresentation.SafeText(mapping.Artist, 500));
        }
        activityTimings.Add(("download names", Stopwatch.GetTimestamp()));

        var activity = new List<AdminUiActivityItem>();
        activity.AddRange(jobs.Select(item =>
        {
            var display = jobDisplays[item.Id];
            var providerAccount = item.ProviderAccountId.HasValue && accounts.TryGetValue(item.ProviderAccountId.Value, out var account) &&
                (account.OwnerUserId == null || account.OwnerUserId == item.OwnerUserId) ? account : null;
            return new AdminUiActivityItem(
                item.Id.ToString("N"),
                "job",
                ActivityPresentation.SafeText(providerAccount?.DisplayName) ?? ActivityPresentation.JobSource(item.Type, null),
                display.DisplayName,
                display.ActivityState,
                display.Summary,
                item.UpdatedAt,
                item.CorrelationId,
                display.Severity,
                ProviderId: providerAccount?.ProviderId,
                TargetTitle: display.TargetName,
                ActorUserId: item.OwnerUserId?.ToString("N"),
                JobId: item.Id.ToString("N"),
                Action: item.Type,
                Recovery: display.Recovery,
                ActionHref: display.ActionHref,
                ActionLabel: display.ActionLabel,
                TechnicalDetails: display.TechnicalDetails);
        }));
        activityTimings.Add(("job rows", Stopwatch.GetTimestamp()));
        activity.AddRange(playlistRuns.Select(item =>
        {
            playlistLinks.TryGetValue(item.PlaylistLinkId, out var link);
            if (link?.OwnerUserId != item.OwnerUserId) link = null;
            playlistSnapshots.TryGetValue((item.OwnerUserId, item.PlaylistLinkId), out var snapshot);
            var job = item.JobId.HasValue ? activityJobs.GetValueOrDefault(item.JobId.Value) : null;
            if (job?.OwnerUserId != item.OwnerUserId) job = null;
            return new AdminUiActivityItem(
                item.Id.ToString("N"),
                "playlist",
                "playlists",
                "Playlist sync",
                item.State.ToString().ToLowerInvariant(),
                item.State switch
                {
                    PlaylistSyncState.Succeeded => "Playlist update completed.",
                    PlaylistSyncState.PartiallySucceeded => "Some songs could not be updated. Review this sync before trying again.",
                    PlaylistSyncState.Conflicted => "The playlist changed during this sync. Review the current playlist before trying again.",
                    PlaylistSyncState.Failed => "Playlist update failed. Review the related work for its reason.",
                    PlaylistSyncState.Cancelled => "Playlist update cancelled.",
                    PlaylistSyncState.Running => "Playlist update is running.",
                    _ => "Playlist update is queued."
                },
                item.CompletedAt ?? item.StartedAt,
                Severity: SeverityForState(item.State.ToString()),
                ActorUserId: item.OwnerUserId.ToString("N"),
                PlaylistLinkId: item.PlaylistLinkId.ToString("N"),
                PlaylistName: link == null ? "Playlist" : ActivityPresentation.SafeText(snapshot?.Name, 500) ?? "Playlist",
                JobId: job?.Id.ToString("N"),
                ActionHref: job == null ? null : $"#/activity?view=jobs&job={job.Id:N}",
                ActionLabel: job == null ? null : "View task",
                TechnicalDetails: new Dictionary<string, string> { ["generation"] = item.Generation.ToString(CultureInfo.InvariantCulture), ["conflictCode"] = ActivityPresentation.SafeText(item.ConflictCode) ?? "none" },
                ArtworkUrl: snapshot?.ArtworkReferenceKey == null || link == null
                    ? null
                    : PlaylistArtworkUrl(link));
        }));
        activityTimings.Add(("playlist rows", Stopwatch.GetTimestamp()));
        var effectivePolicy = _effectivePolicies == null
            ? null
            : await _effectivePolicies.ResolveAsync(cancellationToken);
        activityTimings.Add(("policy", Stopwatch.GetTimestamp()));
        var routeProviderPriority = _providerGateway == null
            ? null
            : ProviderOrder(ProviderCapabilityKind.Streaming)
                .Concat(ProviderOrder(ProviderCapabilityKind.Download))
                .Select(ExternalTrackPlaybackPolicy.Normalize)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        IReadOnlyList<string> ProviderOrder(ProviderCapabilityKind capability)
        {
            var available = _providerGateway.GetProviderOrder(capability);
            activityTimings.Add(($"{capability.ToString().ToLowerInvariant()} order", Stopwatch.GetTimestamp()));
            return effectivePolicy?.ApplyProviderAvailability(capability, available) ?? available;
        }
        activityTimings.Add(("provider priority", Stopwatch.GetTimestamp()));
        var routeLibrary = new TrackRouteLibrary(libraryTracks);
        activityTimings.Add(("library projection", Stopwatch.GetTimestamp()));
        activity.AddRange(matches.Select(item =>
        {
            externalSnapshots.TryGetValue(item.ExternalSnapshotId, out var snapshot);
            var identity = snapshot?.ProviderTrackIdentityId is { } identityId
                ? providerIdentityById.GetValueOrDefault(identityId)
                : null;
            identity ??= snapshot == null
                ? null
                : providerIdentitiesByHash.GetValueOrDefault(snapshot.ExternalIdHash)?
                    .FirstOrDefault(candidate => MatchesActivitySourceIdentity(snapshot, candidate));
            var routeCanonicalId = item.CanonicalRecordingId ?? identity?.CanonicalRecordingId;
            var routeIdentities = routeCanonicalId.HasValue &&
                                  providerIdentitiesByCanonical.TryGetValue(
                                      routeCanonicalId.Value,
                                      out var canonicalIdentities)
                ? canonicalIdentities
                : [];
            return MatchActivityItem(
                item,
                snapshot,
                identity,
                routeIdentities,
                routeLibrary,
                routeProviderPriority);
        }));
        activityTimings.Add(("match rows", Stopwatch.GetTimestamp()));
        activity.AddRange(audits.Where(item =>
            AuditJobReference(item) is not { } jobId || !activityJobs.TryGetValue(jobId, out var boundJob) ||
            boundJob.OwnerUserId != item.ActorUserId || ActivityJobPresentation.ShowAuditInHistory(item, boundJob)).Select(item =>
        {
            var projected = AuditActivity(item);
            if (projected.JobId is { } jobText && Guid.TryParse(jobText, out var jobId) &&
                activityJobs.TryGetValue(jobId, out var boundJob) && boundJob.OwnerUserId == item.ActorUserId &&
                jobDisplays.TryGetValue(jobId, out var display))
            {
                if (item.Category == "job-attempt")
                {
                    var attempt = DurableJobHistory.Read(item, boundJob.Id);
                    var currentHealth = boundJob.Type == HealthSmokeService.JobType && attempt != null &&
                        attempt.AttemptNumber == boundJob.AttemptCount && attempt.Outcome == boundJob.LastAttemptOutcome;
                    return projected with
                    {
                        Kind = "job",
                        Source = ActivityPresentation.JobSource(boundJob.Type, null),
                        Label = display.DisplayName,
                        State = currentHealth ? display.ActivityState : projected.State,
                        Severity = currentHealth ? display.Severity : projected.Severity,
                        Detail = currentHealth ? display.Summary : AttemptDetail(attempt, display),
                        TargetTitle = display.TargetName,
                        Action = boundJob.Type,
                        Recovery = "Open related work for the current result and retained attempt history.",
                        ActionHref = display.ActionHref,
                        ActionLabel = display.ActionLabel,
                        DurationMilliseconds = attempt?.CompletedAt is { } end && end > attempt.StartedAt
                            ? (long)(end - attempt.StartedAt).TotalMilliseconds : null
                    };
                }
                return projected with
                {
                    Kind = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) ? "health" : projected.Kind,
                    Action = item.Category == "job-progress" && boundJob.Type is TrackRematchJobHandler.Type or LibraryRecordingLinkQueue.JobType
                        ? boundJob.Type : projected.Action,
                    Source = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) ? "Health" : projected.Source,
                    Label = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) ? display.DisplayName : projected.Label,
                    State = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) && item.Action == "completed" ? display.ActivityState : projected.State,
                    Detail = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) && item.Action == "completed" ? display.Summary : projected.Detail,
                    Severity = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) && item.Action == "completed" ? display.Severity : projected.Severity,
                    TargetTitle = item.Category.Equals("health-check", StringComparison.OrdinalIgnoreCase) ? display.TargetName : projected.TargetTitle,
                    Recovery = display.Recovery,
                    ActionHref = display.ActionHref,
                    ActionLabel = display.ActionLabel,
                    TechnicalDetails = display.TechnicalDetails
                };
            }
            return projected with
            {
                JobId = null,
                ActionHref = item.Category == "health-check" && item.Action == "configured" && session.IsAdministrator ? "#/settings/health" : projected.ActionHref,
                ActionLabel = item.Category == "health-check" && item.Action == "configured" && session.IsAdministrator ? "Open Health" : projected.ActionLabel
            };
        }));
        activityTimings.Add(("audit rows", Stopwatch.GetTimestamp()));
        activity.AddRange(extensionLogs.Select(item => new AdminUiActivityItem(
            item.Id.ToString("N"),
            "extension",
            item.ExtensionId,
            HumanizeAuditCategory(item.EventCode),
            item.Level,
            ExtensionControlPlaneService.SanitizeExtensionDiagnostic(item.Message),
            item.CreatedAt,
            item.CorrelationId,
            SeverityForState(item.Level),
            ProviderId: item.ExtensionId,
            Action: item.EventCode,
            TechnicalDetails: new Dictionary<string, string>
            {
                ["extensionPackageId"] = item.ExtensionPackageId.ToString("N"),
                ["eventCode"] = item.EventCode
            })));
        activityTimings.Add(("extension rows", Stopwatch.GetTimestamp()));
        activity.AddRange(downloadArtifacts.Select(item =>
        {
            mappingByArtifact.TryGetValue(item.Id, out var mapping);
            return new AdminUiActivityItem(
                item.Id.ToString("N"),
                "caching",
                item.ProviderId,
                item.State == Core.Downloads.ProviderDownloadArtifactState.Placed
                    ? "Download placed"
                    : "Track cached",
                item.State.ToString().ToLowerInvariant(),
                $"{FormatBytes(item.Length)} verified",
                item.PlacedAt ?? item.VerifiedAt,
                item.DurableJobId.ToString("N"),
                SeverityForState(item.State.ToString()),
                ProviderId: item.ProviderId,
                ActorUserId: item.OwnerUserId?.ToString("N"),
                JobId: activityJobs.TryGetValue(item.DurableJobId, out var sourceJob) && sourceJob.OwnerUserId == item.OwnerUserId ? item.DurableJobId.ToString("N") : null,
                SourceTitle: mapping.Title,
                SourceArtist: mapping.Artist,
                SourceProviderTrackId: item.ProviderArtifactId,
                BackendItemId: item.ManagedFileId?.ToString("N"),
                Action: item.State == Core.Downloads.ProviderDownloadArtifactState.Placed
                    ? "download-artifact.placed"
                    : "download-artifact.verified",
                TechnicalDetails: new Dictionary<string, string>
                {
                    ["artifactId"] = item.Id.ToString("N"),
                    ["providerArtifactId"] = item.ProviderArtifactId,
                    ["durableJobId"] = item.DurableJobId.ToString("N"),
                    ["sizeBytes"] = item.Length.ToString(CultureInfo.InvariantCulture),
                    ["sha256"] = item.ContentSha256,
                    ["mimeType"] = item.MimeType ?? "unknown",
                    ["container"] = item.Container ?? "unknown",
                    ["codec"] = item.Codec ?? "unknown",
                    ["bitrate"] = item.Bitrate?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                    ["sampleRate"] = item.SampleRate?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                    ["bitDepth"] = item.BitDepth?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                    ["channels"] = item.Channels?.ToString(CultureInfo.InvariantCulture) ?? "unknown"
                });
        }));

        activityTimings.Add(("download rows", Stopwatch.GetTimestamp()));
        activity = activity.Select(item => item with { State = ActivityPresentation.NormalizeState(item.State) }).ToList();
        var currentRematchStates = activity.Where(item => item.Kind == "job" && item.Action == TrackRematchJobHandler.Type && item.Id == item.JobId)
            .Select(item => (item.Id, item.State, item.OccurredAt)).ToHashSet();
        activity.RemoveAll(item => item.Kind == "job" && item.Action == TrackRematchJobHandler.Type &&
            item.JobId != null && item.Id != item.JobId &&
            currentRematchStates.Contains((item.JobId, item.State, item.OccurredAt)));
        if (home)
        {
            var healthResults = new HashSet<string>(StringComparer.Ordinal);
            activity = activity.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id)
                .Where(item => !item.IsRoutine &&
                    (!(item.Action == "health.smoke" || item.Label.Equals("Health check", StringComparison.OrdinalIgnoreCase)) ||
                     healthResults.Add(JsonSerializer.Serialize(new[] { item.ActorUserId, item.ProviderId, item.Source, item.Label, item.State, item.Detail }))))
                .ToList();
            // Once a scan has completed, an earlier "waiting for Subsonic access" row is past: Home is for what is current.
            var lastScan = activity.Where(item => item.Action == "scan.completed").Select(item => (DateTimeOffset?)item.OccurredAt).Max();
            if (lastScan is { } scanned)
                activity.RemoveAll(item => item.Action == allstarr.Core.Matching.LibraryIndexDiagnostics.WaitingForSubsonicAccessAction &&
                    item.OccurredAt < scanned);
        }
        var ordered = activity.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id).Take(limit + 1).ToArray();
        var actorIds = ordered.Select(item => Guid.TryParse(item.ActorUserId, out var id) ? id : (Guid?)null)
            .OfType<Guid>().Distinct().ToArray();
        activityTimings.Add(("ordering", Stopwatch.GetTimestamp()));
        var actors = await context.Users.AsNoTracking().Where(item => actorIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        activityTimings.Add(("actors", Stopwatch.GetTimestamp()));
        var items = ordered.Take(limit).Select(item =>
        {
            var actor = Guid.TryParse(item.ActorUserId, out var actorId) ? actors.GetValueOrDefault(actorId) : null;
            var library = item.Label == "library.index" || item.Action == "library.index" || item.Kind == "library";
            var jobType = item.Kind == "job" ? item.Action ?? item.Label : item.Label;
            // Library refreshes and health checks run for the whole household, so they are Allstarr's work, not the job owner's.
            var maintenance = library || jobType == HealthSmokeService.JobType;
            return item with
            {
                ActorDisplayName = item.ActorUserId == null ? "Household" : maintenance ? "Allstarr" : ActivityPresentation.UserName(actor?.DisplayName),
                Source = library ? ActivityPresentation.LibraryName(actor?.BackendType) : item.Kind == "job" && item.ProviderId == null
                    ? ActivityPresentation.JobSource(jobType, actor?.BackendType) : item.Source,
                ProviderId = library ? "library" : item.ProviderId
            };
        }).ToArray();
        activityTimings.Add(("assembly", Stopwatch.GetTimestamp()));
        HttpContext.RequestServices.GetService<ILogger<AdminUiController>>()?.LogInformation("Activity timing: {Steps}", string.Join(", ",
            activityTimings.Skip(1).Select((item, index) => $"{item.Step} {(int)Stopwatch.GetElapsedTime(activityTimings[index].At, item.At).TotalMilliseconds} ms")));
        return Ok(new AdminUiActivityPage(
            items,
            ordered.Length > limit || jobs.Count == scanLimit ||
                playlistRuns.Count == scanLimit || matches.Count == scanLimit || audits.Count == scanLimit ||
                extensionLogs.Count == scanLimit || downloadArtifacts.Count == scanLimit,
            items.LastOrDefault()?.OccurredAt,
            items.LastOrDefault()?.Id));
    }

    internal async Task<AdminUiActivityPage?> ReadHomeActivityAsync(CancellationToken cancellationToken = default) =>
        await ReadActivityAsync(24, null, null, cancellationToken, "mine", home: true)
            is OkObjectResult { Value: AdminUiActivityPage page } ? page : null;

    private static string FormatBytes(long length)
    {
        if (length >= 1024L * 1024L * 1024L) return $"{length / (1024d * 1024d * 1024d):0.##} GiB";
        if (length >= 1024L * 1024L) return $"{length / (1024d * 1024d):0.##} MiB";
        if (length >= 1024L) return $"{length / 1024d:0.##} KiB";
        return $"{length} B";
    }

    internal static AdminUiActivityItem MatchActivityItem(
        TrackMatchRecord match,
        ExternalMetadataSnapshotRecord? snapshot,
        ProviderTrackIdentityRecord? sourceIdentity,
        IReadOnlyCollection<ProviderTrackIdentityRecord> providerIdentities,
        IReadOnlyCollection<LibraryTrackRecord> libraryTracks,
        IReadOnlyCollection<string>? providerPriority = null) =>
        MatchActivityItem(match, snapshot, sourceIdentity, providerIdentities,
            new TrackRouteLibrary(libraryTracks.Where(item => item.BackendInstanceId == snapshot?.BackendInstanceId)), providerPriority);

    private static AdminUiActivityItem MatchActivityItem(
        TrackMatchRecord match,
        ExternalMetadataSnapshotRecord? snapshot,
        ProviderTrackIdentityRecord? sourceIdentity,
        IReadOnlyCollection<ProviderTrackIdentityRecord> providerIdentities,
        TrackRouteLibrary library,
        IReadOnlyCollection<string>? providerPriority)
    {
        var route = snapshot == null
            ? null
            : TrackRouteProjector.Project(
                snapshot,
                match,
                manual: null,
                sourceIdentity,
                library,
                providerIdentities,
                providerPriority);
        var libraryTrack = route?.LibraryTrack;
        var providerRoute = route?.PrimaryProviderRoute;
        var providerCandidate = providerRoute == null
            ? null
            : MatchCandidateForRoute(match.CandidateResultsJson, providerRoute);
        var providerId = sourceIdentity?.ProviderId ?? snapshot?.ProviderId ?? "matching";
        var sourceTitle = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "title");
        var sourceArtist = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "artist");
        var sourceAlbum = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "album");
        var targetTitle = libraryTrack?.Title ?? providerCandidate?.Title ??
            (providerRoute == null ? null : sourceTitle);
        var targetArtist = libraryTrack?.Artist ?? providerCandidate?.Artist ??
            (providerRoute == null ? null : sourceArtist);
        var artworkUrl = sourceIdentity != null
            ? ExternalArtworkUrl(providerId, sourceIdentity.ExternalId)
            : libraryTrack?.CoverArtReference == null
                ? null
                : LocalArtworkUrl(libraryTrack.BackendItemId);
        var technicalDetails = new Dictionary<string, string>
        {
            ["decisionId"] = match.Id.ToString("N"),
            ["decisionVersion"] = match.DecisionVersion.ToString(CultureInfo.InvariantCulture),
            ["policyVersion"] = match.PolicyVersion
        };
        foreach (var component in MatchScoreComponents(match.CandidateResultsJson, match.LibraryTrackId))
            technicalDetails[$"score.{component.Key}"] = component.Value.ToString(
                "0.###",
                System.Globalization.CultureInfo.InvariantCulture);
        return new AdminUiActivityItem(
            match.Id.ToString("N"),
            "matching",
            providerId,
            MatchActivityLabel(match.State),
            match.State.ToString().ToLowerInvariant(),
            MatchActivityDetail(
                match,
                snapshot,
                sourceIdentity,
                targetTitle,
                targetArtist,
                libraryTrack?.BackendItemId ?? providerRoute?.ExternalId),
            match.DecidedAt,
            match.CorrelationId,
            SeverityForState(match.State.ToString()),
            ProviderId: providerId,
            ArtworkUrl: artworkUrl,
            SourceTitle: sourceTitle,
            SourceArtist: sourceArtist,
            SourceAlbum: sourceAlbum,
            TargetProviderId: libraryTrack != null ? "library" : providerRoute?.ProviderId,
            TargetTitle: targetTitle,
            TargetArtist: targetArtist,
            ConfidenceLabel: $"{Math.Round(match.Confidence * 100, 1)}%",
            DurationMilliseconds: libraryTrack?.DurationMilliseconds ??
                (snapshot == null ? null : AuditDurationMilliseconds(snapshot.PayloadJson)),
            Isrc: snapshot == null
                ? libraryTrack?.Isrc
                : AuditDetail(snapshot.PayloadJson, "isrc") ?? libraryTrack?.Isrc,
            SourceProviderTrackId: sourceIdentity?.ExternalId,
            TargetProviderTrackId: providerRoute?.ExternalId,
            BackendItemId: libraryTrack?.BackendItemId,
            ActorUserId: match.OwnerUserId.ToString("N"),
            Action: match.PolicyVersion is TrackRematchAllService.RolloutPolicyVersion or TrackRematchAllService.RolloutFallbackPolicyVersion
                ? "automatic.review" : "track-match.evaluate",
            TechnicalDetails: technicalDetails);
    }

    private static IReadOnlyDictionary<string, double> MatchScoreComponents(
        string json,
        Guid? selectedLibraryTrackId)
    {
        try
        {
            var candidates = JsonSerializer.Deserialize<TrackMatchCandidateScore[]>(json);
            return candidates?.FirstOrDefault(item =>
                item.LibraryTrackId == selectedLibraryTrackId)?.Components ??
                candidates?.FirstOrDefault()?.Components ??
                new Dictionary<string, double>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, double>();
        }
    }

    private static TrackMatchCandidateScore? MatchCandidateForRoute(
        string json,
        DurableProviderRoute route)
    {
        try
        {
            return JsonSerializer.Deserialize<TrackMatchCandidateScore[]>(json)?
                .FirstOrDefault(candidate => candidate.ProviderTrackIds?.Any(item =>
                    ExternalTrackPlaybackPolicy.Normalize(item.Key) ==
                        ExternalTrackPlaybackPolicy.Normalize(route.ProviderId) &&
                    item.Value == route.ExternalId) == true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool MatchesActivitySourceIdentity(
        ExternalMetadataSnapshotRecord snapshot,
        ProviderTrackIdentityRecord identity) =>
        identity.ProviderId.Equals(snapshot.ProviderId, StringComparison.OrdinalIgnoreCase) &&
        (identity.ProviderAccountId == snapshot.ProviderAccountId ||
         identity.Scope == ProviderIdentityScope.Catalog && !identity.ProviderAccountId.HasValue) &&
        identity.ResourceKind == ProviderResourceKind.Track &&
        identity.ExternalIdHash == snapshot.ExternalIdHash;

    private static Guid? AuditJobReference(AuditEventRecord item)
    {
        if (item.Category == "health-check" && item.Action == "configured") return null;
        if ((item.SubjectType == "job" || item.Category == "health-check" && item.SubjectType == "health-run" && item.Action is "started" or "completed" or "artifacts") &&
            Guid.TryParse(item.SubjectId, out var subject)) return subject;
        return Guid.TryParse(AuditDetail(item.DetailsJson, "jobId"), out var id) ? id : null;
    }

    private static string AttemptDetail(DurableJobAttemptHistory? attempt, ActivityJobDisplay display)
    {
        var outcome = (attempt?.Outcome is { } state ? ActivityPresentation.NormalizeState(state) : null) switch
        {
            "succeeded" or "success" => "completed",
            "failed" => "failed",
            "cancelled" => "cancelled",
            "deferred" => "waiting for a retry",
            "retry_scheduled" => "retry scheduled",
            "interrupted" => "interrupted",
            _ => "finished"
        };
        var target = display.TargetName ?? display.DisplayName;
        var reason = ActivityPresentation.SafeText(attempt?.ErrorMessage) is { } text ? $" {text}" : string.Empty;
        // A first try that worked needs no attempt number; retries and failures keep it.
        if (attempt?.AttemptNumber == 1 && outcome == "completed") return $"{target}: completed.{reason}";
        var number = attempt == null ? "Attempt" : $"Attempt {attempt.AttemptNumber}";
        return $"{target}: {number.ToLowerInvariant()} {outcome}.{reason}";
    }

    private static string LibraryScanDetail(string json)
    {
        long? Count(string key) => long.TryParse(AuditDetail(json, key), out var value) && value >= 0 ? value : null;
        var indexed = Count("indexed"); var seen = Count("seen");
        if (!indexed.HasValue || !seen.HasValue) return "Library scan completed; item counts were not retained.";
        var skippedPathless = Count("skippedPathless"); var skippedMalformed = Count("skippedMalformed");
        var withoutArtist = Count("indexedWithoutArtist") is > 0 and var none ? $" ({none:N0} without an artist tag)" : string.Empty;
        var skipped = string.Empty;
        if (skippedPathless.HasValue && skippedMalformed.HasValue && skippedPathless <= long.MaxValue - skippedMalformed &&
            skippedPathless + skippedMalformed is > 0 and var total)
        {
            var reasons = new[]
            {
                skippedPathless > 0 ? $"{skippedPathless:N0} with no file path" : null,
                skippedMalformed > 0 ? $"{skippedMalformed:N0} with no title, id or date from the media server" : null
            }.OfType<string>();
            skipped = $", {total:N0} skipped ({string.Join(", ", reasons)}); the next refresh checks them again";
        }
        return $"{indexed:N0} indexed{withoutArtist}, {seen:N0} seen{skipped}.";
    }

    private static AdminUiActivityItem AuditActivity(AuditEventRecord item)
    {
        var category = item.Category.Trim().ToLowerInvariant();
        var kind = category switch
        {
            "lyrics" when item.Action == "automatic.upgraded" => "job",
            "health-check" => "health",
            "background-task" => "job",
            "scrobble" => "scrobble",
            "provider-route" => "streaming",
            "track-identity" or "track-match" or "matching-rollout" => "matching",
            "library-index" or "library-promotion" or "library-file-check" => "library",
            ExtensionControlPlaneService.UpdateActivityCategory => "extension",
            _ => "administration"
        };
        var providerId = ActivityPresentation.SafeText(AuditDetail(item.DetailsJson, "providerId") ?? AuditDetail(item.DetailsJson, "selectedProviderId"), 200);
        var source = providerId ?? (category == "health-check" ? "Health" : category == "background-task" ? "Maintenance" :
            category == "lyrics" ? "Lyrics" : category == "matching-rollout" || MatchingUpkeepCategories.Contains(category) ? "Matching" :
            category == "onboarding" ? "Setup" : category == "library-file-check" ? "Library" : item.Category);
        (string Label, string Detail) setup = category == "onboarding" ? SetupActivity(item.Action, item.DetailsJson) : ("", "");
        var upkeep = MatchingUpkeepActivity(category, item.Action, item.DetailsJson);
        var detail = category switch
        {
            "onboarding" => setup.Detail,
            _ when upkeep.HasValue => upkeep.Value.Detail,
            "provider-cts" => PlaybackTestDetail(item.DetailsJson),
            "background-task" => item.Outcome is "success" or "succeeded" ? "Completed as scheduled."
                : "The task failed. A detailed reason was not retained; the next automatic check will try again.",
            "health-check" when item.Action == "configured" => "Health monitoring settings were saved.",
            "health-check" when item.Action == "started" => "The Health check started.",
            "library-index" when item.Action == "scan.completed" => LibraryScanDetail(item.DetailsJson),
            "configuration-migration" when item.Action == "legacy-env.apply" => LegacyImportDetail(item.DetailsJson),
            "scrobble" => AuditDetail(item.DetailsJson, "message") ?? TrackDetail(item.DetailsJson),
            "provider-route" => RouteDetail(item.DetailsJson),
            _ => AuditDetail(item.DetailsJson, "message") ?? HumanizeAuditCategory(item.Category)
        };
        detail = ActivityPresentation.SafeText(detail) ?? HumanizeAuditCategory(item.Action);
        var label = category switch
        {
            "onboarding" => setup.Label,
            _ when upkeep.HasValue => upkeep.Value.Label,
            "provider-cts" => item.Action == "scheduled.measure" ? "Scheduled playback test" : "Playback test",
            "matching-rollout" when item.Action == "checking-matches" => "Checking matches",
            "lyrics" when item.Action == "automatic.upgraded" => LyricsUpgradeLabel(item.DetailsJson),
            "background-task" => ActivityPresentation.SafeText(AuditDetail(item.DetailsJson, "name"), 200) ?? "Background maintenance",
            "health-check" when item.Action == "configured" => "Health monitoring updated",
            "health-check" => "Health check",
            "library-file-check" => "Damaged library file",
            ExtensionControlPlaneService.UpdateActivityCategory => item.Action switch
            {
                ExtensionControlPlaneService.UpdateInstalled => "Extension updated itself",
                ExtensionControlPlaneService.UpdateNeedsReview => "Extension update needs your review",
                _ => "Extension update didn't work"
            },
            "scrobble" => "Scrobble recorded",
            "configuration-migration" when item.Action == "legacy-env.apply" => "Allstarr 2 settings imported",
            "library-index" when item.Action == allstarr.Core.Matching.LibraryIndexDiagnostics.WaitingForSubsonicAccessAction =>
                "Library index waiting for Subsonic access",
            "provider-route" when item.Action == "plan" => "Playback route selected",
            "provider-route" => "Provider request completed",
            "library-promotion" => item.Action switch
            {
                "request-approved" => "Library request approved",
                "request-declined" => "Library request declined",
                "request-added" => "Added to your library",
                "request-waiting" => "Waiting for your allowance",
                "request-started" => "Library addition started",
                "request-pending" => "Library request sent",
                _ => "Library request failed"
            },
            _ => HumanizeAuditCategory(item.Action)
        };
        var details = SafeAuditDetails(item.DetailsJson);
        var sourceTrackId = Detail(details, "sourceProviderTrackId", "sourceExternalId", "externalId");
        var backendItemId = Detail(details, "backendItemId", "targetBackendItemId");
        var activityJobId = AuditJobReference(item)?.ToString("N");
        return new AdminUiActivityItem(
            item.Id.ToString("N"), kind, source, label, item.Outcome, detail, item.CreatedAt,
            item.CorrelationId, item.Outcome == ExtensionControlPlaneService.UpdateNeedsReview ? "warning" : SeverityForState(item.Outcome), providerId,
            AuditDetail(item.DetailsJson, "playlistLinkId"),
            AuditDetail(item.DetailsJson, "playlistName"),
            ArtworkUrl: sourceTrackId == null
                ? backendItemId == null ? null : LocalArtworkUrl(backendItemId)
                : ExternalArtworkUrl(source, sourceTrackId),
            Isrc: Detail(details, "isrc"),
            SourceProviderTrackId: sourceTrackId,
            TargetProviderTrackId: Detail(details, "targetProviderTrackId", "targetExternalId"),
            BackendItemId: backendItemId,
            RouteDecisionId: Detail(details, "routeDecisionId"),
            ActorUserId: item.ActorUserId?.ToString("N"),
            Action: item.Action,
            DurationMilliseconds: LongDetail(details, "durationMilliseconds", "durationMs"),
            TechnicalDetails: details,
            JobId: activityJobId,
            ActionHref: category switch
            {
                "background-task" => "#/activity?view=tasks",
                "configuration-migration" when item.Action == "legacy-env.apply" => LegacyImportReportHref,
                "library-index" when item.Action == allstarr.Core.Matching.LibraryIndexDiagnostics.WaitingForSubsonicAccessAction =>
                    allstarr.Core.Matching.LibraryIndexDiagnostics.SubsonicAccessHref,
                _ => null
            },
            ActionLabel: category switch
            {
                "background-task" => "Open Tasks",
                "configuration-migration" when item.Action == "legacy-env.apply" => "Open the import report",
                "library-index" when item.Action == allstarr.Core.Matching.LibraryIndexDiagnostics.WaitingForSubsonicAccessAction =>
                    "Allow Subsonic access",
                _ => null
            });
    }

    // The report of what the version 2 import did lives in the setup guide's import step; the dashboard reads its counts
    // from the migration status (lastResult) and opens it from this event.
    internal const string LegacyImportReportHref = "#/settings/setup?step=" + OnboardingStateService.LegacyEnvironmentStep;

    private static string LegacyImportDetail(string json)
    {
        int Count(string key) => int.TryParse(AuditDetail(json, key), out var value) && value > 0 ? value : 0;
        string Counted(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";
        var parts = new List<string>();
        var settings = Count("settingsImported");
        if (settings > 0) parts.Add(Counted(settings, "setting", "settings"));
        var on = Count("accountsSwitchedOn");
        var off = Count("accountsLeftOff");
        if (on + off > 0) parts.Add($"{Counted(on + off, "service account", "service accounts")} ({on} switched on, {off} left off)");
        var linked = Count("playlistLinksCreated");
        var paused = Count("playlistLinksPaused");
        if (linked > 0) parts.Add(paused > 0 ? $"{Counted(linked, "playlist", "playlists")} linked ({paused} paused)" : $"{Counted(linked, "playlist", "playlists")} linked");
        // An administrator's later import on Subsonic brings over only one listener's accounts and playlists: it is
        // counted by what it brought, not as "0 settings".
        var text = parts.Count == 0 ? "Nothing new was imported." : string.Join(", ", parts) + ".";
        if (string.Equals(AuditDetail(json, "automatic"), "true", StringComparison.OrdinalIgnoreCase))
            text = "Imported by itself on the first start of version 3: " + text;
        if (Count("waitingForAdministrator") > 0)
            text += " Some of the old settings belong to one listener and wait for an administrator to import them.";
        return text;
    }

    // Matching's bookkeeping, named for what it did instead of its internal names ("Canonical Recording Create").
    private static readonly HashSet<string> MatchingUpkeepCategories = new(StringComparer.Ordinal)
    {
        "track-identity", allstarr.Core.Matching.CatalogIdentityMaintenance.Category, allstarr.Core.Matching.IsrcRecordingMergeQueue.Category,
        "library-recording-link"
    };

    private static (string Label, string Detail)? MatchingUpkeepActivity(string category, string action, string json)
    {
        if (!MatchingUpkeepCategories.Contains(category)) return null;
        string? Count(string key) => long.TryParse(AuditDetail(json, key), out var value) && value >= 0 ? value.ToString(CultureInfo.InvariantCulture) : null;
        return action switch
        {
            "canonical-recording.create" => ("Recording added", "A song was recorded under its own recording."),
            "canonical-recording.enrich" => ("Recording details added", "A recording got another identifier, such as an ISRC."),
            "canonical-recording.merge" => ("Recordings joined", "Two entries for the same recording became one."),
            "canonical-recording.library-link" => ("Library song linked", "A library song was linked to its recording."),
            "track-identity.link" => ("Song linked to a recording", "A service's song was linked to its recording."),
            allstarr.Core.Matching.CatalogIdentityMaintenance.CompletionAction or allstarr.Core.Matching.CatalogIdentityMaintenance.LegacyCompletionAction =>
                ("Duplicate recordings checked", "Recordings that are the same song were joined."),
            allstarr.Core.Matching.IsrcRecordingMergeQueue.CompletionAction => ("Recordings with the same ISRC joined",
                Count("recordingsMerged") is { } merged ? $"{merged} recordings joined." : "Recordings that share an ISRC were joined."),
            allstarr.Core.Matching.LibraryRecordingLinkQueue.CompletionAction or allstarr.Core.Matching.LibraryRecordingLinkQueue.LegacyCompletionAction => ("Library songs linked to their recordings",
                Count("linked") is { } linked && Count("scanned") is { } scanned ? $"{linked} of {scanned} songs linked." :
                    "Library songs were linked to their recordings."),
            _ => ("Matching updated", HumanizeAuditCategory(action))
        };
    }

    // A playback test plays a few seconds of a song from the service to see whether and how fast it starts.
    private static string PlaybackTestDetail(string json)
    {
        if (!bool.TryParse(AuditDetail(json, "succeeded"), out var succeeded))
            return "A test song was played from this service.";
        if (!succeeded)
        {
            var reason = AuditDetail(json, "reasonCode") ?? AuditDetail(json, "stage");
            return reason == null ? "The test song did not start." : $"The test song did not start ({reason}).";
        }
        return double.TryParse(AuditDetail(json, "clickToStreamMilliseconds"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0
            ? $"The test song started in {milliseconds / 1000:0.0} s."
            : "The test song started.";
    }

    /// <summary>Setup's own events read as what happened, not as their internal names ("Onboarding Step").</summary>
    private static (string Label, string Detail) SetupActivity(string action, string json) => action switch
    {
        "onboarding.step" => ("Setup progress saved", "A step of the setup guide was reviewed or skipped."),
        "onboarding.complete" => ("Setup finished", "The setup guide was finished. It can be opened again from Settings."),
        "onboarding.reopen" => ("Setup guide reopened", "Nothing was reset; setup continues where it was left."),
        "backend.configure" => ("Media server connected", "An administrator was verified and the media-server connection was saved."),
        "backend.service-access" when string.Equals(AuditDetail(json, "enabled"), "true", StringComparison.OrdinalIgnoreCase) =>
            ("Media-server access turned on", "Playlist sync and library scans can use the saved access."),
        "backend.service-access" => ("Media-server access turned off", "Playlist sync and library scans stop until access is restored."),
        _ => ("Setup changed", HumanizeAuditCategory(action))
    };

    private static string LyricsUpgradeLabel(string json)
    {
        var wordSynced = AuditDetail(json, "wordSynced");
        var changed = AuditDetail(json, "changed");
        return int.TryParse(wordSynced, out var words) && words > 0
            ? $"Found word-synced lyrics for {words} {(words == 1 ? "song" : "songs")}"
            : $"Found better lyrics for {changed ?? "0"} {(changed == "1" ? "song" : "songs")}";
    }

    private static long? AuditDurationMilliseconds(string json)
    {
        var milliseconds = AuditDetail(json, "durationMilliseconds") ?? AuditDetail(json, "durationMs");
        if (long.TryParse(milliseconds, out var value) && value > 0) return value;
        return double.TryParse(AuditDetail(json, "durationSeconds"), out var seconds) && seconds > 0
            ? checked((long)Math.Round(seconds * 1000d))
            : null;
    }

    private static long? LongDetail(IReadOnlyDictionary<string, string> details, params string[] names)
    {
        var value = Detail(details, names);
        return long.TryParse(value, out var parsed) && parsed > 0 ? parsed : null;
    }

    private static string PlaylistArtworkUrl(PlaylistLinkRecord link) => link.ProviderAccountId.HasValue
        ? $"/api/admin/playlist-sources/{link.ProviderAccountId}/playlists/{Uri.EscapeDataString(link.SourcePlaylistId)}/artwork"
        : $"/api/admin/playlist-sources/public/{Uri.EscapeDataString(link.SourceProviderId)}/playlists/{Uri.EscapeDataString(link.SourcePlaylistId)}/artwork";

    private static string LocalArtworkUrl(string backendItemId) =>
        $"/api/admin/downloads/artwork/{Uri.EscapeDataString(backendItemId)}";

    private static string ExternalArtworkUrl(string providerId, string externalId) =>
        LocalArtworkUrl($"ext-{providerId}-song-{externalId}");

    private static IReadOnlyDictionary<string, string> SafeAuditDetails(string json)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (result.Count >= 24) break;
                var key = property.Name.Trim();
                if (key.Length == 0 || IsSensitiveAuditKey(key)) continue;
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False =>
                        property.Value.GetRawText(),
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(value)) continue;
                var safe = allstarr.Core.Operations.SafeOperationalText.Sanitize(value, 500);
                if (!string.IsNullOrWhiteSpace(safe)) result[key] = safe;
            }
        }
        catch (JsonException)
        {
            // Invalid legacy details remain represented by the readable event text.
        }
        return result;
    }

    private static bool IsSensitiveAuditKey(string key)
    {
        var normalized = key.ToLowerInvariant();
        return normalized is "rawpayload" or "rawresponse" or "body" or "requestbody" or "responsebody" or "headers" or "stacktrace" or "exception" ||
               normalized.Contains("secret", StringComparison.Ordinal) ||
               normalized.Contains("token", StringComparison.Ordinal) ||
               normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("cookie", StringComparison.Ordinal) ||
               normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("authorization", StringComparison.Ordinal);
    }

    private static string? Detail(IReadOnlyDictionary<string, string> details, params string[] keys)
    {
        foreach (var key in keys)
            if (details.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }

    private static string SeverityForState(string? state)
    {
        var normalized = state?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Contains("fail", StringComparison.Ordinal) || normalized.Contains("error", StringComparison.Ordinal) ||
            normalized.Contains("reject", StringComparison.Ordinal) || normalized.Contains("unhealthy", StringComparison.Ordinal)) return "error";
        if (normalized.Contains("warn", StringComparison.Ordinal) || normalized.Contains("degrad", StringComparison.Ordinal) ||
            normalized.Contains("conflict", StringComparison.Ordinal) || normalized.Contains("retry", StringComparison.Ordinal) ||
            normalized.Contains("ambiguous", StringComparison.Ordinal) || normalized.Contains("partial", StringComparison.Ordinal)) return "warning";
        return "info";
    }

    private static string MatchActivityLabel(TrackMatchState state) => state switch
    {
        TrackMatchState.Accepted or TrackMatchState.Pinned => "Track matched",
        TrackMatchState.Suggested => "Track match suggested",
        TrackMatchState.Ambiguous => "Track match needs review",
        TrackMatchState.Rejected => "Track match rejected",
        _ => "Track remains unmatched"
    };

    private static string MatchActivityDetail(
        TrackMatchRecord match,
        ExternalMetadataSnapshotRecord? snapshot,
        ProviderTrackIdentityRecord? identity,
        string? targetTitle,
        string? targetArtist,
        string? targetId)
    {
        var sourceTitle = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "title");
        var sourceArtist = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "artist");
        var source = TrackLabel(sourceTitle, sourceArtist)
            ?? (identity == null ? null : $"{identity.ProviderId}:{identity.ExternalId}")
            ?? "External track";
        var target = TrackLabel(targetTitle, targetArtist) ?? targetId ?? "no playable match";
        var isrc = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "isrc");
        var parts = new List<string> { $"{source} matched to {target}" };
        if (!string.IsNullOrWhiteSpace(isrc)) parts.Add($"ISRC {isrc}");
        parts.Add($"{Math.Round(match.Confidence * 100, 1)}% confidence");
        return string.Join(" · ", parts);
    }

    private static string? TrackLabel(string? title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        return string.IsNullOrWhiteSpace(artist) ? title.Trim() : $"{artist.Trim()} - {title.Trim()}";
    }

    private static string TrackDetail(string json)
    {
        var title = AuditDetail(json, "Title") ?? "Unknown track";
        var artist = AuditDetail(json, "Artist");
        return string.IsNullOrWhiteSpace(artist) ? title : $"{title} · {artist}";
    }

    private static string RouteDetail(string json)
    {
        var capability = AuditDetail(json, "capability");
        var stage = AuditDetail(json, "Stage");
        var reason = AuditDetail(json, "ReasonCode");
        return string.Join(" · ", new[] { capability, stage, reason }.Where(value => !string.IsNullOrWhiteSpace(value))) is { Length: > 0 } detail
            ? detail
            : "Provider route evaluated";
    }

    private static string? AuditDetail(string json, string property)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            foreach (var candidate in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase)) continue;
                return candidate.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? candidate.Value.GetString()
                    : candidate.Value.ToString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Older audit records may contain malformed details. Keep the event visible without exposing raw JSON.
        }
        return null;
    }

    private static string HumanizeAuditCategory(string value) =>
        string.Join(' ', value.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private bool IsAdministratorSession() =>
        ControllerContext.HttpContext?.Items.TryGetValue(
            AdminAuthSessionService.HttpContextSessionItemKey,
            out var value) == true &&
        value is AdminAuthSession { IsAdministrator: true };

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

    private static List<AdminUiBackend> BuildBackends() =>
    [
        new()
        {
            Id = "Subsonic",
            Name = "Subsonic",
            Icon = "subsonic",
            ConfigSchema =
            [
                Field("SUBSONIC_URL", "Server URL", "url", "subsonic.url"),
                Field("ENABLE_EXTERNAL_PLAYLISTS", "External playlists", "toggle", "enableExternalPlaylists")
            ]
        },
        new()
        {
            Id = "Jellyfin",
            Name = "Jellyfin",
            Icon = "jellyfin",
            ConfigSchema =
            [
                Field("JELLYFIN_URL", "Server URL", "url", "jellyfin.url"),
                Field("JELLYFIN_API_KEY", "API key", "password", "jellyfin.apiKey", sensitive: true),
                Field("JELLYFIN_USER_ID", "User ID", "text", "jellyfin.userId"),
                Field("JELLYFIN_LIBRARY_ID", "Music library ID", "text", "jellyfin.libraryId")
            ]
        }
    ];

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

    private List<AdminUiProvider> BuildProviders(IReadOnlySet<string>? disabledProviders = null,
        IReadOnlyDictionary<string, string>? originNames = null,
        EffectiveProviderPolicySnapshot? usePolicy = null)
    {
        List<AdminUiProvider> providers =
        [
        new()
        {
            Id = "spotify",
            Name = "Spotify",
            Icon = "spotify",
            Status = ProviderStatus("spotify", !string.IsNullOrWhiteSpace(_spotifyApiSettings.SessionCookie)
                ? "configured" : "needs_config", disabledProviders),
            Categories = ["playlist", "lyrics"],
            ConfigSchema =
            [
                Field("SPOTIFY_API_CACHE_DURATION_MINUTES", "Cache minutes", "number", "spotifyApi.cacheDurationMinutes", min: 1),
                Field("SPOTIFY_API_PREFER_ISRC_MATCHING", "Prefer ISRC matching", "toggle", "spotifyApi.preferIsrcMatching"),
                Field("SPOTIFY_PATHFINDER_ENDPOINT", "Pathfinder endpoint", "text", "spotifyApi.pathfinderEndpoint", advanced: true, defaultValue: SpotifyApiSettings.DefaultPathfinderEndpoint),
                Field("SPOTIFY_LIBRARY_QUERY_HASH", "Library query hash", "text", "spotifyApi.libraryQueryHash", advanced: true, defaultValue: SpotifyApiSettings.DefaultLibraryQueryHash),
                Field("SPOTIFY_PLAYLIST_QUERY_HASH", "Playlist query hash", "text", "spotifyApi.playlistQueryHash", advanced: true, defaultValue: SpotifyApiSettings.DefaultPlaylistQueryHash),
                Field("SPOTIFY_LIKED_SONGS_QUERY_HASH", "Liked Songs query hash", "text", "spotifyApi.likedSongsQueryHash", advanced: true, defaultValue: SpotifyApiSettings.DefaultLikedSongsQueryHash),
                Field("SPOTIFY_TOTP_SECRETS_URL", "Public TOTP secrets URL", "text", "spotifyApi.totpSecretsUrl", advanced: true, defaultValue: SpotifyApiSettings.DefaultTotpSecretsUrl),
                Field("SPOTIFY_TOKEN_ENDPOINT", "Token endpoint", "text", "spotifyApi.tokenEndpoint", advanced: true, defaultValue: SpotifyApiSettings.DefaultTokenEndpoint)
            ]
        },
        new()
        {
            Id = ProviderIds.AppleMusicKit,
            Name = "Apple Music",
            Icon = "applemusic",
            Status = "available",
            Categories = ["metadata", "playlist", "streaming", "download", "lyrics"],
            Notes = ["Public catalog", "Personal library and playlists", "Optional GAMDL downloads"],
            ConfigSchema = [Field("APPLE_DOWNLOAD_URL", "Optional download gateway URL", "url", "appleDownload.baseUrl")],
            AccountSettings =
            [
                new AdminUiConfigField
                {
                    Key = "musicUserToken", Label = "Media User Token", Type = "password", Sensitive = true,
                    Required = true, Ownership = "provider-account",
                    HelpText = "Your Apple Music media-user-token. Used only for your library, playlists and optional downloads."
                },
                new AdminUiConfigField
                {
                    Key = "storefront", Label = "Storefront", Type = "text", Required = true,
                    DefaultValueJson = "\"us\"", Ownership = "provider-account",
                    HelpText = "Two-letter country code for your Apple Music account, such as us."
                }
            ]
        },
        new()
        {
            Id = "deezer",
            Name = "Deezer",
            Icon = "deezer",
            Status = ProviderStatus("deezer", string.IsNullOrWhiteSpace(_deezerSettings.Arl) ? "needs_config" : "configured", disabledProviders),
            Categories = ["metadata", "download", "streaming", "playlist"],
            ConfigSchema =
            [
                Field("DEEZER_MIN_REQUEST_INTERVAL_MS", "Minimum request interval", "number", "deezer.minRequestIntervalMs", min: 0)
            ]
        },
        new()
        {
            Id = "qobuz",
            Name = "Qobuz",
            Icon = "qobuz",
            LogoUrl = "/images/providers/qobuz.webp",
            Status = ProviderStatus("qobuz", string.IsNullOrWhiteSpace(_qobuzSettings.UserAuthToken) ? "needs_config" : "configured", disabledProviders),
            Categories = ["metadata", "download", "streaming", "playlist"],
            Notes = ["A Qobuz account is required for metadata search and playback."],
            ConfigSchema =
            [
                Field("QOBUZ_MIN_REQUEST_INTERVAL_MS", "Minimum request interval", "number", "qobuz.minRequestIntervalMs", min: 0)
            ]
        },
        new()
        {
            Id = "musicbrainz",
            Name = "MusicBrainz enrichment",
            Icon = "musicbrainz",
            Status = "available",
            Categories = ["enrichment"],
            Notes = ["Genres only", "Optional enrichment"],
            ConfigSchema =
            [
                Field("MUSICBRAINZ_SOURCE_ID", "Metadata source identifier", "text", "musicBrainz.sourceId", requiresRestart: true),
                Field("MUSICBRAINZ_BASE_URL", "Metadata service URL", "url", "musicBrainz.baseUrl", requiresRestart: true),
                Field("MUSICBRAINZ_SECOND_BASE_URL", "Second metadata service URL", "url", "musicBrainz.secondBaseUrl", requiresRestart: true,
                    helpText: "A copy of MusicBrainz, VideoLAN's by default. Allstarr asks whichever of the two is free sooner, each at most once a second. Leave blank to ask only the first one."),
                Field("MUSICBRAINZ_RATE_LIMIT_MS", "Request interval (ms)", "number", "musicBrainz.rateLimitMs", requiresRestart: true, min: 1000, max: 60000),
                Field("MUSICBRAINZ_AUTHORIZED_USER_AGENT_OVERRIDE", "Authorized user agent override", "text", "musicBrainz.authorizedUserAgentOverride", requiresRestart: true,
                    helpText: "Leave blank for the standard application identity. Use an override only with the metadata service operator's permission.")
            ]
        },
        new()
        {
            Id = "amll",
            Name = "AMLL TTML DB",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Community word-synced TTML; ISRC and platform identifiers"]
        },
        new()
        {
            Id = "zarzlrc",
            Name = "Zarz-LRC",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Apple Music word-synced lyrics; no account required"]
        },
        new()
        {
            Id = "paxsenix",
            Name = "Paxsenix",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Apple Music word-synced lyrics; no account required"]
        },
        new()
        {
            Id = "neteaselyrics",
            Name = "NetEase Lyrics",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public word-synced YRC; strict recording matching"]
        },
        new()
        {
            Id = "qqlyrics",
            Name = "QQ Music Lyrics",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public word-synced QRC; strict recording matching"]
        },
        new()
        {
            Id = "kugoulyrics",
            Name = "Kugou Lyrics",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public word-synced KRC; strict recording matching"]
        },
        new()
        {
            Id = "lrcmux",
            Name = "LRCMux",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public lyrics with word timing; strict recording matching"]
        },
        new()
        {
            Id = "lrcred",
            Name = "lrc.red",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public word-synced TTML; no account required"]
        },
        new()
        {
            Id = "unison",
            Name = "Unison",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Lyrics from Unison (https://unison.boidu.dev)"]
        },
        new()
        {
            Id = "lyricsplus",
            Name = "LyricsPlus",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public instances with fallback; optional self-hosted service"],
            ConfigSchema = [Field("LYRICSPLUS_URL", "Optional self-hosted URL", "url", "lyricsPlus.baseUrl",
                helpText: "Leave blank to use public instances with fallback. A configured service is used exclusively.")]
        },
        new()
        {
            Id = "lrclib",
            Name = "LRCLib",
            Icon = "lyrics",
            Status = "available",
            Categories = ["lyrics"]
        },
        new()
        {
            Id = "genius",
            Name = "Genius",
            Icon = "genius",
            Status = "available",
            Categories = ["lyrics"],
            Notes = ["Public plain lyrics; no account required"]
        },
        new()
        {
            Id = "spicylyrics",
            Name = "SpicyLyrics",
            Icon = "spicylyrics",
            LogoUrl = "/images/providers/spicylyrics.ico",
            Status = "needs_config",
            Categories = ["lyrics"],
            Notes = ["Free server API key; known Spotify track required"]
        }
        ];

        providers.AddRange(CurrentProviderSupportCatalog.All
            .Where(item => item.Id is "lastfm" or "listenbrainz" or "multi-scrobbler" or "koito")
            .Select(item => new AdminUiProvider
            {
                Id = item.Id,
                Name = item.Name,
                Icon = item.Id,
                Status = "available",
                Categories = ["scrobbling"]
            }));

        foreach (var provider in providers)
        {
            provider.ConnectionKind ??= provider.ConfigSchema.Count > 0
                ? "operator_managed"
                : "built_in";
            provider.ImplementationOrigin ??= "built_in";
            provider.OriginName ??= "Built-in";
            provider.RouteId ??= $"builtin:{provider.Id}";
            provider.CapabilityRoutes.Add(new AdminUiProviderCapabilityRoute
            {
                RouteId = provider.RouteId,
                Name = provider.Name,
                Origin = provider.ImplementationOrigin,
                Capabilities = provider.Categories.ToList()
            });
        }

        var runtimeStatuses = _providerStatusManager.GetAllAccountFreeStatuses()
            .Concat(_providerStatusManager.GetAppleDownloadEndpointStatuses()).ToList();
        if (_providerRegistry != null)
        {
            foreach (var item in _providerRegistry.Providers)
            {
                var categories = item.Capabilities
                    .Where(capability =>
                        capability.SupportState != ProviderCapabilitySupportState.Unavailable)
                    .Select(capability => capability.Capability.ToString().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var accountSettings = item.Settings.Select(setting => new AdminUiConfigField
                {
                    Key = setting.Key,
                    Label = setting.Label,
                    Type = setting.ValueKind switch
                    {
                        ProviderSettingValueKind.Secret => "password",
                        ProviderSettingValueKind.Boolean => "toggle",
                        ProviderSettingValueKind.Integer => "number",
                        ProviderSettingValueKind.Choice => "select",
                        _ => "text"
                    },
                    Sensitive = setting.ValueKind == ProviderSettingValueKind.Secret,
                    Multiline = setting.Multiline,
                    Required = setting.Required,
                    Options = setting.Choices.ToList(),
                    HelpText = setting.HelpText,
                    DefaultValueJson = setting.DefaultJson,
                    Ownership = "provider-account"
                }).ToList();
                var route = new AdminUiProviderCapabilityRoute
                {
                    RouteId = $"{item.Origin.ToString().ToLowerInvariant()}:{item.Id}",
                    Name = item.Origin == ProviderOrigin.Extension
                        ? $"{item.DisplayName} · Extension SDK {item.SdkVersion}"
                        : item.DisplayName,
                    Origin = item.Origin.ToString().ToLowerInvariant(),
                    Capabilities = categories
                };
                var existing = providers.SingleOrDefault(provider =>
                    provider.Id.Equals(item.Id, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.Description ??= item.Description;
                    existing.Categories = existing.Categories
                        .Concat(categories)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    existing.AccountSettings = existing.AccountSettings
                        .Concat(accountSettings)
                        .GroupBy(setting => setting.Key, StringComparer.Ordinal)
                        .Select(group => group.First())
                        .ToList();
                    if (existing.CapabilityRoutes.All(existingRoute =>
                            existingRoute.RouteId != route.RouteId))
                    {
                        existing.CapabilityRoutes.Add(route);
                    }
                    continue;
                }

                providers.Add(new AdminUiProvider
                {
                    Id = item.Id,
                    Name = item.DisplayName,
                    Description = item.Description,
                    Icon = item.Id is "monochrome" or "tidal" ? item.Id : "extension",
                    LogoUrl = item.Origin == ProviderOrigin.Extension && item.Branding != null
                        ? $"/api/admin/extensions/providers/{Uri.EscapeDataString(item.Id)}/icon"
                        : null,
                    Status = "unknown",
                    Categories = categories,
                    Notes = item.Origin == ProviderOrigin.Extension
                        ? [$"Extension SDK {item.SdkVersion}"]
                        : [],
                    ConnectionKind = item.Origin == ProviderOrigin.Extension
                        ? "extension"
                        : "built_in",
                    UsesSignedSession = item.UsesSignedSession,
                    OriginName = item.Origin == ProviderOrigin.Extension
                        ? originNames?.GetValueOrDefault(item.Id) ?? "Extension"
                        : "Built-in",
                    ImplementationOrigin = item.Origin.ToString().ToLowerInvariant(),
                    RouteId = route.RouteId,
                    AccountSettings = accountSettings,
                    CapabilityRoutes = [route]
                });
            }
        }
        foreach (var provider in providers)
        {
            var registered = _providerRegistry?.TryGet(provider.Id, out var useDescriptor) == true
                ? useDescriptor : null;
            var useMode = usePolicy?.GetProviderMode(provider.Id) ?? (registered == null
                ? ProviderUseMode.Automatic : ProviderUsePolicy.DefaultMode(registered));
            provider.UseMode = ProviderUsePolicy.Name(useMode);
            provider.SupportedAudiences = allstarr.Core.Identity.ProviderAccountAudiences.Supported(_providerRegistry, provider.Id)
                .Select(scope => scope.ToString()).ToList();
            provider.SharingDescription = allstarr.Core.Identity.ProviderAccountAudiences.Description(_providerRegistry, provider.Id);
            var statuses = runtimeStatuses
                .Where(status => status.Provider.Equals(provider.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (statuses.Count > 0)
            {
                provider.RuntimeCapabilities = statuses.Select(ToAdminRuntimeCapability).ToList();
                provider.Status = AggregateProviderStatus(statuses);
            }
            else if (_providerRegistry?.TryGet(provider.Id, out var descriptor) == true &&
                     descriptor!.Origin == ProviderOrigin.BuiltIn &&
                     descriptor.Capabilities.Any(capability => capability.HasUsableImplementation) &&
                     descriptor.Capabilities.Where(capability => capability.HasUsableImplementation)
                         .All(capability => capability.AccountRequirement == ProviderAccountRequirement.Required))
            {
                provider.Status = "needs_config";
            }
            if (disabledProviders?.Contains(provider.Id) == true || useMode == ProviderUseMode.Off)
                provider.Status = "disabled";
        }

        return providers;
    }

    private AdminUiProviderRuntimeCapability ToAdminRuntimeCapability(ProviderRuntimeStatus status) =>
        new()
        {
            Id = status.Capability,
            Supported = status.IsSupported,
            Configuration = !status.IsSupported ? "unsupported" : status.Configuration switch
            {
                ProviderConfigurationState.NotRequired => "not_required",
                ProviderConfigurationState.Configured => "configured",
                _ => "needs_configuration"
            },
            Health = status.Health.ToString().ToLowerInvariant(),
            Ready = status.IsReady,
            CanAttempt = status.CanAttempt,
            CanTest = _providerStatusManager.CanTestCapability(status.Provider, status.Capability),
            TestedAt = status.TestedAt,
            LatencyMilliseconds = status.LatencyMilliseconds,
            VerificationMeasurementId = status.VerificationMeasurementId,
            VerificationMethod = status.VerificationMethod,
            ReasonCode = status.ReasonCode
        };

    internal static string AggregateProviderStatus(IReadOnlyList<ProviderRuntimeStatus> statuses)
    {
        if (statuses.All(status => !status.IsSupported))
        {
            return "unsupported";
        }

        if (statuses.All(status => !status.IsEnabled))
        {
            return "disabled";
        }

        if (statuses.Any(status => status.Health == allstarr.Core.Providers.ProviderHealthState.Testing))
        {
            return "testing";
        }

        var enabledSupported = statuses.Where(status => status.IsEnabled && status.IsSupported).ToList();
        if (enabledSupported.All(status =>
                status.Configuration == ProviderConfigurationState.NeedsConfiguration))
        {
            return "needs_config";
        }

        if (enabledSupported.Any(status =>
                status.Configuration == ProviderConfigurationState.NeedsConfiguration))
        {
            return "partial_config";
        }

        if (enabledSupported.Any(status => status.Health == allstarr.Core.Providers.ProviderHealthState.Degraded))
        {
            return "degraded";
        }

        if (enabledSupported.Any(status => status.IsReady))
        {
            return "healthy";
        }

        return "available";
    }

    private List<AdminUiPriorityGroup> BuildPriorityGroups(EffectiveProviderPolicySnapshot? policy, IReadOnlySet<string> known)
    {
        var activeBackend = _configuration.GetValue<string>("Backend:Type") ?? "Jellyfin";
        var pinnedLocalProvider = BuildPinnedLocalProvider(activeBackend);
        return
        [
            Priority(
                ProviderCapabilityKind.Metadata,
                "metadata",
                "Metadata search order",
                "Orders sources among similarly relevant search results. Title, artist, and requested versions determine relevance. Playback uses Streaming and Download order below.",
                "MULTI_PROVIDER_ENABLED_SEARCH",
                pinnedProvider: null,
                policy: policy,
                known: known),
            Priority(
                ProviderCapabilityKind.Download,
                "download",
                "Download priority",
                "Download routes after the local library. Drag to change which source fills a missing track.",
                null,
                pinnedProvider: pinnedLocalProvider,
                policy: policy,
                known: known),
            Priority(
                ProviderCapabilityKind.Streaming,
                "streaming",
                "Streaming priority",
                "Stream routes after the local library. Drag to change which source plays a missing track.",
                null,
                pinnedProvider: pinnedLocalProvider,
                policy: policy,
                known: known),
            Priority(
                ProviderCapabilityKind.Playlist,
                "playlist",
                "Playlist discovery priority",
                "Order used when fetching playlists and playlist tracks from each source.",
                "MULTI_PROVIDER_ENABLED_PLAYLIST",
                pinnedProvider: null,
                policy: policy,
                known: known),
            Priority(
                ProviderCapabilityKind.Lyrics,
                "lyrics",
                "Lyrics priority",
                "Saved choices take precedence. Otherwise, word timing wins over line timing, then plain text. This order breaks ties.",
                null,
                pinnedProvider: null,
                policy: policy,
                known: known)
        ];
    }

    private AdminUiPinnedProvider? BuildPinnedLocalProvider(string activeBackend)
    {
        if (string.Equals(activeBackend, "Subsonic", StringComparison.OrdinalIgnoreCase))
        {
            return new AdminUiPinnedProvider
            {
                Id = "subsonic-local",
                Name = "Subsonic",
                Icon = "subsonic",
                Reason = "Local library is always checked first. This entry is fixed."
            };
        }

        return new AdminUiPinnedProvider
        {
            Id = "jellyfin-local",
            Name = "Jellyfin",
            Icon = "jellyfin",
            Reason = "Local library is always checked first. This entry is fixed."
        };
    }

    private AdminUiPriorityGroup Priority(
        ProviderCapabilityKind capability,
        string id,
        string label,
        string description,
        string? enabledEnvKey,
        AdminUiPinnedProvider? pinnedProvider,
        EffectiveProviderPolicySnapshot? policy,
        IReadOnlySet<string> known)
    {
        var definition = ProviderOrderPolicyCatalog.Find(capability)!;
        var providers = (policy?.GetProviderOrder(capability) ??
                (_configuration[definition.BootstrapKey] ?? definition.DefaultValue)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            // A saved order can still name a source that was removed; there is nothing left to order there.
            .Where(providerId => known.Contains(providerId) || capability == ProviderCapabilityKind.Lyrics && providerId is "backend" or "kept")
            .ToList();
        if (_providerRegistry != null)
        {
            var available = _providerRegistry.FindByCapability(capability, includeNonOperational: true);
            providers.AddRange(available.Select(provider => provider.Id)
                .Where(providerId => !providers.Contains(providerId, StringComparer.OrdinalIgnoreCase))
                .OrderBy(providerId => providerId, StringComparer.Ordinal));
            if (capability == ProviderCapabilityKind.Metadata)
            {
                var lookupOnly = available.Where(provider => !provider.Capabilities
                        .Single(item => item.Capability == capability).Hooks.Any(hook => hook is "searchTracks" or "searchAlbums" or "searchArtists"))
                    .Select(provider => provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                providers.RemoveAll(lookupOnly.Contains);
            }
        }
        if (capability == ProviderCapabilityKind.Lyrics)
            foreach (var source in new[] { "backend", "kept" })
                if (!providers.Contains(source, StringComparer.Ordinal)) providers.Add(source);
        return new AdminUiPriorityGroup
        {
            Id = id,
            Label = label,
            Description = description,
            EnvKey = definition.BootstrapKey,
            EnabledEnvKey = enabledEnvKey,
            Providers = providers,
            PinnedProvider = pinnedProvider
        };
    }

    private string ProviderStatus(
        string id,
        string configuredStatus,
        IReadOnlySet<string>? disabledProviders)
    {
        var disabled = disabledProviders?.Contains(id) ??
            (_configuration["MULTI_PROVIDER_DISABLED_PROVIDERS"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(id, StringComparer.OrdinalIgnoreCase);
        return disabled ? "disabled" : configuredStatus;
    }

    private static List<AdminUiConfigSection> BuildConfigSections() =>
    [
        Section("operator", "Library and retention", OperatorSettingPolicy.Definitions
            .Where(item => !item.Key.StartsWith("MusicBrainz:", StringComparison.Ordinal) && !item.Key.StartsWith("Lyrics:", StringComparison.Ordinal) && item.Key is not ("Debug:LogAllRequests" or "Gateway:PublicListenerUrl"))
            .Select(item => Field(
                LegacyEnvParser.DurableAliasKeys.First(key => LegacyEnvParser.TryGetDurableAlias(key, out var target) && target == item.Key),
                OperatorSettingLabel(item.Key),
                item.ValueType == RuntimeSettingValueType.Boolean ? "toggle" : item.ValueType == RuntimeSettingValueType.Integer ? "number" : "text",
                "operatorSettings." + item.Key, requiresRestart: item.RequiresRestart, min: item.Minimum, max: item.Maximum,
                placeholder: item.Key == "ChallengeSolver:Url" ? "http://flaresolverr:8191" : null,
                helpText: item.Key == "ChallengeSolver:Url"
                    ? "Optional. Your FlareSolverr or Byparr address, for example http://flaresolverr:8191. Used only for sources that sit behind Cloudflare checks."
                    : item.Key == "ChallengeSolver:TimeoutSeconds" ? "Seconds to wait for the solver. Default: 60."
                    : item.Key == "Cors:AllowedOrigins" ? "For web apps at another address, such as https://music.example.com; separate addresses with commas. With Jellyfin, empty lets any web app connect, as Jellyfin does, and a list allows only those. With Subsonic, each one must be listed."
                    : "Saved in the data folder. Allstarr restarts after saving this setting."))
            .Append(Field("ODESLI_API_KEY", "Optional song.link API key", "password", "operatorSettings.Odesli:ApiKey",
                sensitive: true, requiresRestart: true,
                helpText: "Stored encrypted. Optional; blank clears a saved key. Allstarr restarts after saving."))
            .Append(Field("MUSICLINK_API_KEY", "Optional MusicLink API key", "password", "operatorSettings.MusicLink:ApiKey",
                sensitive: true, requiresRestart: true,
                helpText: "Stored encrypted. A free key from musiclink.one finds songs by ISRC on Apple Music, Spotify, YouTube Music and more. Blank clears it; Allstarr restarts after saving."))
            .Append(Field("SONGPORT_API_KEY", "Optional SongPort API key", "password", "operatorSettings.SongPort:ApiKey",
                sensitive: true, requiresRestart: true,
                helpText: "Stored encrypted. A key from songport.link. Its monthly allowance is small, so it is asked only when the other link services found nothing. Blank clears it; Allstarr restarts after saving."))
            .ToList()),
        Section("general", "Defaults for everyone",
        [
            Field("CLIENT_API_ENABLED", "Apps built for Allstarr", "toggle", "clientApi.enabled",
                helpText: "Lets apps signed in with a music account use Allstarr's extra features (song details, synced lyrics, mixes). Off unless you turn it on."),
            Field(
                "AUDIO_QUALITY",
                "Audio quality",
                "audio-quality",
                "audio.quality",
                AudioQualityPolicy.Steps.ToList(),
                helpText: "Sets the maximum quality Allstarr uses for playback and downloads. A listener's bandwidth limit can lower playback quality."),
            Field("LISTENERS_CAN_CONNECT_OWN_ACCOUNTS", "Listeners can connect their own accounts", "boolean",
                "providerAccounts.listenersCanConnectOwnAccounts",
                helpText: "Allows listeners to add Personal provider accounts. Existing accounts remain usable and removable when turned off."),
            DeploymentField("BACKEND_TYPE", "Music server", "select", "backendType", ["Jellyfin", "Subsonic"]),
            Field("STORAGE_MODE", "Storage mode", "select", "library.storageMode", ["Permanent", "Cache"]),
            Field("DOWNLOAD_MODE", "Downloads", "select", "library.downloadMode", ["Track", "Album"],
                helpText: "What a download saves: just the song, or the whole album it is on."),
            Field("EXPLICIT_FILTER", "Explicit songs", "select", "explicitFilter", ["All", "ExplicitOnly", "CleanOnly"]),
            Field(
                "MATCHING_LOCAL_PREFERENCE_PERCENT",
                "Prefer your own music when unsure",
                "number",
                "matching.localPreferencePercent",
                helpText: "When no version is a clear match, prefer your own copy over a service's if it scores within this many points.",
                min: 0,
                max: 20),
            Field("PLAYBACK_START_PREFERENCE", "Playback start", "select", "playback.startPreference",
                ["FastStart", "Balanced", "BestQuality"],
                helpText: "Default for listeners. Fast start prefers the quickest lossless source; Balanced waits for better quality when it usually starts within three seconds; Best quality always prefers the highest quality."),
            Field(
                "PLAYBACK_LASTFM_SIMILAR_ENABLED",
                "Last.fm similar-song fallback",
                "toggle",
                "playback.lastFmSimilarEnabled",
                helpText: "Uses a connected Last.fm account for similar-song, Instant Mix and tag chart suggestions when the provider has none. Since December 2026 Last.fm answers these reads only for keys whose owner has Last.fm Pro. Default: on."),
            Field(
                "PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED",
                "ListenBrainz similar-song fallback",
                "toggle",
                "playback.listenBrainzSimilarEnabled",
                helpText: "Uses ListenBrainz's public similar recordings and tag radio when the provider and Last.fm have none. A listener's connected ListenBrainz token goes with the reads. Default: on."),
            Field(
                "PLAYBACK_DEEZER_SIMILAR_ENABLED",
                "Deezer similar-song fallback",
                "toggle",
                "playback.deezerSimilarEnabled",
                helpText: "Uses Deezer's public catalog, which needs no account, for artist radio and genre charts when the other sources have none. Default: on."),
            Field(
                "SCROBBLING_LOCAL_TRACKS_ENABLED",
                "Scrobble songs from your own library",
                "toggle",
                "scrobbling.localTracksEnabled",
                helpText: "Off by default. Leave off when your server already scrobbles them (for example Jellyfin's Last.fm or ListenBrainz plugin), so each play counts once. Songs streamed through Allstarr are always scrobbled.")
        ]),
        Section("lyrics", "Lyrics",
        [
            Field("LYRICS_TRANSLATION_ENABLED", "Translate lyrics for apps", "toggle", "operatorSettings.Lyrics:Translation:Enabled",
                helpText: "Translates lyrics on request and shares the result with everyone. Default: on."),
            Field("LYRICS_TRANSLATION_LIBRETRANSLATE_URL", "Optional LibreTranslate URL", "url", "operatorSettings.Lyrics:Translation:LibreTranslateUrl",
                helpText: "Optional HTTP or HTTPS address. Used when Google and MyMemory cannot translate the lyrics."),
            Field("LYRICS_WRITE_CHOSEN_TO_FILE", "Save a chosen lyrics version to the song's file", "toggle", "operatorSettings.Lyrics:WriteChosenToFile",
                helpText: "When an administrator picks another lyrics version for a library song, Allstarr writes it into the file's lyrics tags and hands it to the media server, so everyone gets it. The earlier lyrics are kept in Allstarr's data folder. Default: off.")
        ]),
        Section("paths", "Library paths",
        [
            DeploymentField("LIBRARY_DOWNLOAD_PATH", "Download path", "text", "library.downloadPath"),
            DeploymentField("LIBRARY_KEPT_PATH", "Kept downloads path", "text", "library.keptPath"),
            Field("PLAYLISTS_DIRECTORY", "Playlists directory", "text", "playlistsDirectory")
        ]),
        Section("audio-limits", "Audio limits",
        [
            Field("CACHE_AUDIO_MAXIMUM_GIB", "Maximum audio cache (GiB)", "number", "cache.audioMaximumGiB", min: 1, max: 1024,
                helpText: "Applies to disposable managed audio and temporary read-ahead. Active readers and protected files are preserved. Default: 2 GiB."),
            Field("PROVIDER_STREAMS_PER_LISTENER", "Provider streams per listener", "number", "playback.providerStreamsPerListener", min: 1, max: 64,
                helpText: "Includes opening and active external streams and original downloads. Native backend streams are unaffected. Default: 6."),
            Field("MEDIA_MAXIMUM_CONCURRENT_CONVERSIONS", "Concurrent media conversions", "number", "media.maximumConcurrentConversions", min: 1, max: 16,
                helpText: "Maximum simultaneous core media conversions. New requests use the saved limit without restarting. Default: 2.")
        ]),
        Section("cache", "Cache",
        [
            Field("CACHE_DURATION_HOURS", "Track cache hours", "number", "library.cacheDurationHours", min: 1),
            Field("CACHE_SEARCH_RESULTS_MINUTES", "Search results minutes", "number", "cache.searchResultsMinutes", min: 1),
            Field("CACHE_SEARCH_BUDGET_MILLISECONDS", "Search wait for music services (ms)", "number", "cache.searchBudgetMilliseconds", min: 100, max: 30000,
                helpText: "How long searches that aren't an app's search box (artist pages, mixes, matching) wait for music services. Services that answer later still fill the cache for the next search. Default: 3500."),
            Field("CACHE_SEARCH_APP_WAIT_MILLISECONDS", "App search wait after the library (ms)", "number", "cache.searchAppWaitMilliseconds", min: 0, max: 30000,
                helpText: "How long a search from a Jellyfin or Subsonic app waits for music services once your library has answered. It answers with the services that replied; the others fill the cache, so the same search shows them next time. Default: 300."),
            Field("CACHE_SEARCH_FIRST_ANSWER_MILLISECONDS", "Answer early after (ms)", "number", "cache.searchFirstAnswerMilliseconds", min: 100, max: 30000,
                helpText: "After this long, a search answers once your preferred service and two others have replied. Set it to the search wait or higher to always wait the full time. Default: 1200."),
            Field("CACHE_LYRICS_DAYS", "Lyrics days", "number", "cache.lyricsDays", min: 1),
            Field("CACHE_METADATA_DAYS", "Metadata days", "number", "cache.metadataDays", min: 1),
            Field("CACHE_PROXY_IMAGES_DAYS", "Proxy images days", "number", "cache.proxyImagesDays", min: 1),
            Field("CACHE_TRANSCODE_MINUTES", "Transcode cache minutes", "number", "cache.transcodeCacheMinutes", min: 1),
            Field("CACHE_MEDIA_MAXIMUM_MEGABYTES", "Media cache total MiB", "number", "cache.mediaMaximumMegabytes"),
            Field("CACHE_MEDIA_MAXIMUM_ENTRY_MEGABYTES", "Media cache entry MiB", "number", "cache.mediaMaximumEntryMegabytes"),
            Field("CACHE_MEDIA_CLEANUP_FILE_LIMIT", "Cleanup scan file limit", "number", "cache.mediaCleanupFileLimit")
        ]),
        Section("client-address", "Music-client address",
        [
            Field("PUBLIC_LISTENER_URL", "Music-client address", "text", "operatorSettings.Gateway:PublicListenerUrl",
                helpText: "The address listeners enter in their music apps: this server's address with port 5274, such as http://192.0.2.10:5274, or your HTTPS address with any path prefix. Everyone sees it under Connect a music app. Changes apply immediately.")
        ]),
        Section("network", "Network and security",
        [
            DeploymentField("ADMIN_BIND_ANY_IP", "Bind admin on all interfaces", "toggle", "admin.bindAnyIp"),
            DeploymentField("ADMIN_TRUSTED_SUBNETS", "Trusted admin subnets", "text", "admin.trustedSubnets"),
            Field("DEBUG_LOG_ALL_REQUESTS", "Request usage logging", "toggle", "debug.logAllRequests", requiresRestart: true)
        ]),
        Section("spotify-import", "Imported playlist matching",
        [
            Field("SPOTIFY_IMPORT_ENABLED", "Enabled", "toggle", "spotifyImport.enabled"),
            Field("SPOTIFY_IMPORT_MATCHING_INTERVAL_HOURS", "Matching interval hours", "number", "spotifyImport.matchingIntervalHours", min: 0)
        ])
    ];

    private static string OperatorSettingLabel(string key) => key switch
    {
        "ChallengeSolver:Url" => "Challenge solver URL",
        "ChallengeSolver:TimeoutSeconds" => "Solver timeout",
        "Backend:MusicLibraryIds" => "Libraries to use (empty uses every library the server allows)",
        "Extensions:AllowRemoteInstall" => "Allow remote extension installation",
        "Odesli:Enabled" => "Enable cross-service song links",
        "Odesli:RateLimitMs" => "Wait between song.link requests (ms)",
        "Cors:AllowedOrigins" => "Websites that may use the API",
        "Cors:AllowedMethods" => "Browser HTTP methods (blank uses defaults)",
        "Cors:AllowedHeaders" => "Browser request headers (blank uses defaults)",
        "Cors:AllowCredentials" => "Allow browser credentials for explicit origins",
        allstarr.Core.Operations.NewVersionCheck.EnabledKey => "Check for new versions",
        "Storage:BackupRetentionCount" => "Automatic backup copies to retain",
        "Operations:EventLog:RetentionDays" => "Activity retention days",
        "Operations:EventLog:MaximumRows" => "Maximum activity rows",
        "Operations:EventLog:CleanupIntervalMinutes" => "Activity cleanup interval (minutes)",
        "Operations:EventLog:CleanupBatchSize" => "Activity cleanup batch size",
        "Operations:EventLog:JobHistoryRetentionDays" => "Job history retention days",
        _ => key
    };

    private static AdminUiConfigSection Section(string id, string label, List<AdminUiConfigField> fields) =>
        new() { Id = id, Label = label, Fields = fields };

    private static AdminUiConfigField Field(
        string key,
        string label,
        string type,
        string? valuePath,
        List<string>? options = null,
        string? placeholder = null,
        bool sensitive = false,
        bool requiresRestart = false,
        string ownership = "durable",
        bool readOnly = false,
        string? helpText = null,
        int? min = null,
        int? max = null,
        bool advanced = false,
        string? defaultValue = null) =>
        new()
        {
            Key = key,
            Label = label,
            Type = type,
            ValuePath = valuePath,
            Options = options ?? [],
            Placeholder = placeholder,
            Sensitive = sensitive,
            RequiresRestart = requiresRestart || (LegacyEnvParser.TryGetDurableAlias(key, out var target) && RuntimeSettingCatalog.Require(target).RequiresRestart),
            Ownership = ownership,
            ReadOnly = readOnly,
            HelpText = helpText,
            Advanced = advanced,
            DefaultValueJson = defaultValue == null ? null : JsonSerializer.Serialize(defaultValue),
            Min = min,
            Max = max
        };

    private static AdminUiConfigField DeploymentField(
        string key,
        string label,
        string type,
        string? valuePath,
        List<string>? options = null) =>
        Field(
            key,
            label,
            type,
            valuePath,
            options,
            ownership: "deployment",
            readOnly: true,
            helpText: "Edit in Compose/.env and recreate the container to apply this deployment-owned value.");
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
    [property: System.Text.Json.Serialization.JsonPropertyName("items")] AdminUiActivityItem[] Items,
    [property: System.Text.Json.Serialization.JsonPropertyName("hasMore")] bool HasMore,
    [property: System.Text.Json.Serialization.JsonPropertyName("nextCursor")] DateTimeOffset? NextCursor,
    [property: System.Text.Json.Serialization.JsonPropertyName("nextCursorId")] string? NextCursorId);
