using System.Globalization;
using System.Net;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Enrichment;

public sealed record BackendLibraryRefreshRequest(string BackendLibraryId, Guid? CredentialReferenceId = null)
{
    /// <summary>Every new file, as a path inside the library's folder. Empty when not all of them are known.</summary>
    public IReadOnlyCollection<string> Placed { get; init; } = [];
    /// <summary>The library item whose file is another one now, under the same name.</summary>
    public string? ReplacedItemId { get; init; }
}
public sealed record BackendLibraryRefreshResult(bool Accepted, string? NativeScanId = null);

public interface IBackendLibraryRefresher
{
    ProtocolKind Protocol { get; }
    Task<BackendLibraryRefreshResult> RefreshAsync(ProtocolExecutionContext context,
        BackendLibraryRefreshRequest request, CancellationToken cancellationToken);
}

public sealed class BackendLibraryRefresherResolver(IEnumerable<IBackendLibraryRefresher> refreshers)
{
    private readonly IReadOnlyDictionary<ProtocolKind, IBackendLibraryRefresher> _refreshers = refreshers.ToDictionary(item => item.Protocol);
    public IBackendLibraryRefresher Resolve(ProtocolKind protocol) => _refreshers.TryGetValue(protocol, out var refresher)
        ? refresher : throw new NotSupportedException("The backend library refresh protocol is unsupported.");
}

public static class BackendRefreshValidation
{
    public static void Validate(ProtocolExecutionContext context, BackendLibraryRefreshRequest request, ProtocolKind protocol)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        if (context.Protocol != protocol || context.Principal == null || string.IsNullOrWhiteSpace(request.BackendLibraryId))
            throw new ArgumentException("The backend refresh scope is invalid.", nameof(request));
    }
}

public sealed partial class JellyfinLibraryRefresher : IBackendLibraryRefresher
{
    public const string HttpClientName = "JellyfinLibraryRefresh";
    private readonly HttpClient _http;
    private readonly JellyfinSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    public JellyfinLibraryRefresher(IHttpClientFactory clients, IOptions<JellyfinSettings> settings, TimeProvider? time = null,
        ILogger<JellyfinLibraryRefresher>? logger = null) : this(clients.CreateClient(HttpClientName), settings.Value, time, logger) { }
    public JellyfinLibraryRefresher(HttpClient http, JellyfinSettings settings, TimeProvider? time = null, ILogger? logger = null) =>
        (_http, _settings, _time, _logger) = (http, settings, time ?? TimeProvider.System, logger);
    public ProtocolKind Protocol => ProtocolKind.Jellyfin;

    public async Task<BackendLibraryRefreshResult> RefreshAsync(ProtocolExecutionContext context,
        BackendLibraryRefreshRequest request, CancellationToken cancellationToken)
    {
        BackendRefreshValidation.Validate(context, request, Protocol);
        if (string.IsNullOrWhiteSpace(_settings.Url) || string.IsNullOrWhiteSpace(_settings.ApiKey))
            throw new InvalidOperationException("Jellyfin library refresh is not configured.");
        // For a file it knows, Jellyfin keeps the lyrics it once read, however new the file is, until it reads all of it again.
        if (request.ReplacedItemId is { Length: > 0 } replaced)
        {
            using var whole = Post("Items/" + Uri.EscapeDataString(replaced) +
                "/Refresh?Recursive=false&MetadataRefreshMode=FullRefresh&ImageRefreshMode=Default&ReplaceAllMetadata=true&ReplaceAllImages=false");
            using var read = await _http.SendAsync(whole, cancellationToken);
            if (read.IsSuccessStatusCode) return new(true);
            if (read.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.BadRequest)) read.EnsureSuccessStatusCode();
        }
        // A scan reads every folder of the library before it reads the new songs' tags, so it takes longer the more music
        // there is. A folder Jellyfin already knows is refreshed on its own in well under a second. Telling Jellyfin that
        // a folder changed is slower than either: by default it waits a minute before it looks.
        if (request.Placed.Count > 0 && await RefreshFoldersAsync(request.BackendLibraryId, request.Placed, cancellationToken)) return new(true);
        // Otherwise only the library the songs went into is scanned, as the dashboard's "Scan library files" does. Scanning
        // every library also goes through any films and shows, and restarts the server's folder watchers.
        using (var library = Post(RefreshPath(request.BackendLibraryId)))
        using (var response = await _http.SendAsync(library, cancellationToken))
        {
            if (response.IsSuccessStatusCode) return new(true);
            // A library the server doesn't know by that id is found by scanning them all.
            if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.BadRequest)) response.EnsureSuccessStatusCode();
        }
        using var message = Post("Library/Refresh");
        using var all = await _http.SendAsync(message, cancellationToken);
        all.EnsureSuccessStatusCode();
        return new(true);
    }

    private static string RefreshPath(string itemId) => "Items/" + Uri.EscapeDataString(itemId) +
        "/Refresh?Recursive=true&MetadataRefreshMode=Default&ImageRefreshMode=Default&ReplaceAllMetadata=false&ReplaceAllImages=false";

    private HttpRequestMessage Post(string path) => Request(HttpMethod.Post, path);

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var message = new HttpRequestMessage(method, new Uri(new Uri(_settings.Url!.TrimEnd('/') + "/"), path));
        message.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey!, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        return message;
    }
}

public sealed class SubsonicLibraryRefresher : IBackendLibraryRefresher
{
    public const string HttpClientName = "SubsonicLibraryRefresh";
    private readonly HttpClient _http;
    private readonly SubsonicSettings _settings;
    private readonly IBackendPlaylistAuthenticationResolver _authentication;
    public SubsonicLibraryRefresher(IHttpClientFactory clients, IOptions<SubsonicSettings> settings,
        IBackendPlaylistAuthenticationResolver authentication)
        : this(clients.CreateClient(HttpClientName), settings.Value, authentication) { }
    public SubsonicLibraryRefresher(HttpClient http, SubsonicSettings settings,
        IBackendPlaylistAuthenticationResolver authentication) => (_http, _settings, _authentication) = (http, settings, authentication);
    public ProtocolKind Protocol => ProtocolKind.Subsonic;

    public async Task<BackendLibraryRefreshResult> RefreshAsync(ProtocolExecutionContext context,
        BackendLibraryRefreshRequest request, CancellationToken cancellationToken)
    {
        BackendRefreshValidation.Validate(context, request, Protocol);
        if (string.IsNullOrWhiteSpace(_settings.Url) || !request.CredentialReferenceId.HasValue)
            throw new InvalidOperationException("Subsonic library refresh requires a user-owned encrypted credential reference.");
        var authentication = await _authentication.ResolveAsync(new(context.BackendInstanceId,
            context.VerifiedBackendPrincipalId, request.CredentialReferenceId.Value.ToString()), cancellationToken);
        var form = new List<KeyValuePair<string, string>>(authentication.FormParameters) { new("f", "json") };
        using var message = new HttpRequestMessage(HttpMethod.Post,
            new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), "rest/startScan.view"))
        { Content = new FormUrlEncodedContent(form) };
        foreach (var header in authentication.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await _http.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var envelope = document.RootElement.TryGetProperty("subsonic-response", out var root) ? root : document.RootElement;
        if (envelope.TryGetProperty("status", out var status) && status.GetString() == "failed")
            throw new HttpRequestException("The Subsonic scan request failed.");
        string? scanId = null;
        if (envelope.TryGetProperty("scanStatus", out var scan) && scan.TryGetProperty("count", out var count) && count.TryGetInt64(out var number))
            scanId = number.ToString(CultureInfo.InvariantCulture);
        return new(true, scanId);
    }
}

public sealed record BackendLibraryRefreshJobPayload(string BackendLibraryId, string BackendInstanceId,
    string BackendPrincipalId, Guid? CredentialReferenceId = null)
{
    public Guid[]? RecordingIds { get; init; }
    public bool RemoveKeptCopy { get; init; }
    /// <summary>Where each recording's new file was put, as a path inside the library's folder.</summary>
    public Dictionary<Guid, string>? Placed { get; init; }
    /// <summary>The library item whose file was replaced by another under the same name, by the media server's id.</summary>
    public string? ReplacedItemId { get; init; }
    /// <summary>The library item each recording was found to be already, by the media server's id.</summary>
    public Dictionary<Guid, string>? Known { get; init; }
}

public sealed class BackendLibraryRefreshOrchestrator(DurableJobQueue queue)
{
    public Task<DurableJobEnqueueResult> EnqueueAsync(Guid ownerUserId,
        BackendLibraryRefreshJobPayload payload, string lineageIdempotencyKey, string correlationId,
        CancellationToken cancellationToken = default) => queue.EnqueueAsync(new DurableJobEnqueueRequest<BackendLibraryRefreshJobPayload>(
            "library.refresh", $"refresh:{payload.BackendInstanceId}:{payload.BackendLibraryId}:{lineageIdempotencyKey}", payload,
            ownerUserId, CorrelationId: correlationId), cancellationToken);
}

public sealed class BackendLibraryRefreshJobHandler(IDbContextFactory<AllstarrDbContext> factory,
    BackendLibraryRefresherResolver refreshers, IPlatformClock clock,
    IBackendLibraryAccessResolver libraryAccess, DurableJobQueue? jobs = null) : IDurableJobHandler
{
    public string JobType => "library.refresh";
    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        BackendLibraryRefreshJobPayload? payload;
        try { payload = context.Claim.Payload.Deserialize<BackendLibraryRefreshJobPayload>(); } catch (JsonException) { payload = null; }
        if (payload == null || string.IsNullOrWhiteSpace(payload.BackendLibraryId) || string.IsNullOrWhiteSpace(payload.BackendInstanceId) ||
            string.IsNullOrWhiteSpace(payload.BackendPrincipalId) || context.Claim.OwnerUserId == null)
            return DurableJobCompletion.Failure("library_refresh_payload_invalid", "The backend library refresh payload is invalid.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == context.Claim.OwnerUserId && item.Enabled &&
            item.BackendInstanceId == payload.BackendInstanceId && item.BackendPrincipalId == payload.BackendPrincipalId, cancellationToken);
        if (user == null || user.BackendType is not ("jellyfin" or "subsonic"))
            return DurableJobCompletion.Failure("library_refresh_identity_unavailable", "The linked backend identity is unavailable.");
        var protocol = user.BackendType == "jellyfin" ? ProtocolKind.Jellyfin : ProtocolKind.Subsonic;
        var execution = new ProtocolExecutionContext(protocol, user.BackendInstanceId, user.BackendPrincipalId,
            new AllstarrPrincipal(user.Id, user.BackendType, user.BackendInstanceId,
                user.BackendPrincipalId, user.DisplayName, user.IsAdmin), context.Claim.CorrelationId, clock.UtcNow.AddMinutes(10),
            cancellationToken);
        if (!(await libraryAccess.ResolveAsync(execution, cancellationToken)).Allows(payload.BackendLibraryId))
            return DurableJobCompletion.Failure("library_refresh_access_unavailable", "The backend library is unavailable to this user.");
        try
        {
            var result = await refreshers.Resolve(protocol).RefreshAsync(execution,
                new(payload.BackendLibraryId, payload.CredentialReferenceId) { Placed = NewFiles(payload), ReplacedItemId = payload.ReplacedItemId }, cancellationToken);
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = user.Id,
                Category = "library-refresh",
                Action = "scan.requested",
                Outcome = result.Accepted ? "succeeded" : "failed",
                CorrelationId = context.Claim.CorrelationId,
                DetailsJson = JsonSerializer.Serialize(new { payload.BackendLibraryId, payload.BackendInstanceId, protocol, result.NativeScanId }),
                CreatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
            if (result.Accepted && payload.RecordingIds is { Length: > 0 } recordings && jobs != null)
                await jobs.EnqueueAsync(new DurableJobEnqueueRequest<LibraryRecordingLinkPayload>(LibraryRecordingLinkQueue.JobType,
                    $"promotion-refresh:{context.Claim.JobId:N}", new(user.Id)
                    {
                        RecordingIds = recordings,
                        RemoveKeptCopy = payload.RemoveKeptCopy,
                        Placed = payload.Placed,
                        Known = payload.Known,
                        BackendLibraryId = payload.BackendLibraryId,
                        ConfirmBy = clock.UtcNow.AddMinutes(10)
                    }, user.Id, Priority: 100, MaxAttempts: 3, MaxDeferrals: 24), cancellationToken);
            return result.Accepted ? DurableJobCompletion.Success() : DurableJobCompletion.Failure("library_refresh_rejected", "The backend rejected its library refresh request.");
        }
        catch (HttpRequestException) { return DurableJobCompletion.Retry("library_refresh_backend_unavailable", "The backend library refresh is temporarily unavailable."); }
        catch (InvalidOperationException) { return DurableJobCompletion.Failure("library_refresh_not_configured", "The backend library refresh is not configured."); }
    }

    // A song the library held already needs no scan. One whose file isn't named could be anywhere in the library.
    private static IReadOnlyCollection<string> NewFiles(BackendLibraryRefreshJobPayload payload) =>
        payload.Placed is { Count: > 0 } placed && (payload.RecordingIds ?? []).All(id =>
            placed.ContainsKey(id) || payload.Known?.ContainsKey(id) == true) ? placed.Values : [];
}

public static class MetadataEnrichmentRegistration
{
    public static IServiceCollection AddMetadataEnrichment(this IServiceCollection services)
    {
        services.AddSingleton<IMetadataEnrichmentPlanner, MetadataEnrichmentPlanner>();
        services.AddSingleton<IManagedTagFileMutator, TagLibManagedTagFileMutator>();
        services.AddSingleton<IManagedMetadataWriter, TagLibManagedMetadataWriter>();
        services.AddSingleton<ManagedMetadataPlanApplicator>();
        services.AddSingleton<DurableMetadataEnrichmentService>();
        services.AddHttpClient(JellyfinLibraryRefresher.HttpClientName);
        services.AddHttpClient(SubsonicLibraryRefresher.HttpClientName);
        services.AddSingleton<IBackendLibraryRefresher, JellyfinLibraryRefresher>();
        services.AddSingleton<IBackendLibraryRefresher, SubsonicLibraryRefresher>();
        services.AddSingleton<BackendLibraryRefresherResolver>();
        services.AddSingleton<BackendLibraryRefreshOrchestrator>();
        services.AddSingleton<IDurableJobHandler, BackendLibraryRefreshJobHandler>();
        return services;
    }
}
