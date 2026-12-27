using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Providers.ListenBrainz;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/playlist-links")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed partial class PlaylistLinksController(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IPlaylistPersistenceService playlists,
    DurablePlaylistProjectionReader projections,
    ITrackMatchRepository matches,
    PlaylistOrchestrationService orchestration,
    DurableJobQueue jobs,
    ProviderPlaylistUpdateService providerUpdates,
    IProviderRegistry providerRegistry,
    IProviderRouter providerRouter,
    IBackendPlaylistTargetResolver targetResolver,
    IMediaAssetResolver mediaAssets,
    IApplicationCache applicationCache,
    IPlatformClock clock,
    PlaylistRematchService rematches,
    AdminProtocolExecutionContextFactory protocolContexts,
    IPlaylistVirtualizationService virtualization,
    IPlaylistTrackRetentionQueue retentionQueue,
    IConfiguration configuration,
    ApplicationCacheRequestCoalescer requestCoalescer,
    IEffectiveProviderPolicyResolver? effectivePolicies = null) : ControllerBase
{
    [HttpGet("/api/admin/playlist-sources")]
    public async Task<IActionResult> ListPlaylistSources(CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var supportedProviders = providerRegistry
                .FindByCapability(ProviderCapabilityKind.Playlist, includeNonOperational: false)
                .Where(provider => provider.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Playlist).SupportsPlaylistDiscovery)
                .ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var accounts = await db.ProviderAccounts.AsNoTracking()
                .Where(item => item.Enabled &&
                               (item.OwnerUserId == null || item.OwnerUserId == session.AllstarrUserId))
                .OrderBy(item => item.ProviderId)
                .ThenBy(item => item.DisplayName)
                .ToListAsync(cancellationToken);
            var ownerIds = accounts
                .Select(item => item.OwnerUserId)
                .Where(item => item.HasValue)
                .Select(item => item!.Value)
                .Distinct()
                .ToArray();
            var ownerNames = await db.Users.AsNoTracking()
                .Where(item => ownerIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.DisplayName, cancellationToken);
            var capableAccounts = accounts.Where(item =>
            {
                if (!supportedProviders.TryGetValue(item.ProviderId, out var provider)) return false;
                var capability = provider.Capabilities.Single(value => value.Capability == ProviderCapabilityKind.Playlist);
                return capability.AllowedAccountScopes.Contains(item.Scope) &&
                    (item.ProviderId != "listenbrainz" || item.OwnerUserId == session.AllstarrUserId);
            }).ToArray();
            var availableAccounts = capableAccounts;
            ProviderAccountRecord[] blockedAccounts = [];
            var effectivePolicy = effectivePolicies == null
                ? null
                : await effectivePolicies.ResolveForUserAsync(session.AllstarrUserId!.Value, cancellationToken);
            var playlistOrderDefinition = ProviderOrderPolicyCatalog.Find(ProviderCapabilityKind.Playlist)!;
            var bootstrapOrder = (configuration[playlistOrderDefinition.SettingKey] ??
                                  configuration[playlistOrderDefinition.BootstrapKey] ??
                                  playlistOrderDefinition.DefaultValue)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Concat(supportedProviders.Keys.Order(StringComparer.Ordinal))
                .Where(supportedProviders.ContainsKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var configuredProviderOrder = (effectivePolicy?.ApplyProviderAvailability(
                                               ProviderCapabilityKind.Playlist,
                                               supportedProviders.Keys) ??
                                           bootstrapOrder)
                .Select((id, index) => (id: id.ToLowerInvariant(), index))
                .GroupBy(item => item.id)
                .ToDictionary(group => group.Key, group => group.First().index);
            return Ok(new
            {
                accounts = availableAccounts.Select(item => ToPlaylistSourceAccountDto(
                    item,
                    true,
                    null,
                    item.OwnerUserId is { } ownerId
                        ? ownerNames.GetValueOrDefault(ownerId)
                        : null,
                    false)),
                blockedAccounts = blockedAccounts.Select(item => ToPlaylistSourceAccountDto(
                    item,
                    false,
                    "shared-playlist-credentials-disabled",
                    item.OwnerUserId is { } ownerId
                        ? ownerNames.GetValueOrDefault(ownerId)
                        : null)),
                providers = supportedProviders.Values
                    .OrderBy(provider => configuredProviderOrder.GetValueOrDefault(provider.Id, int.MaxValue))
                    .ThenBy(provider => provider.Id, StringComparer.Ordinal)
                    .Select(provider =>
                    {
                        var capability = provider.Capabilities.Single(value => value.Capability == ProviderCapabilityKind.Playlist);
                        return new
                        {
                            id = provider.Id,
                            displayName = provider.DisplayName,
                            origin = provider.Origin.ToString().ToLowerInvariant(),
                            accountRequirement = capability.AccountRequirement.ToString().ToLowerInvariant(),
                            supportsPublicRead = PersistenceGuard.IsPublicPlaylistSource(providerRegistry, provider.Id)
                        };
                    }),
                policy = new
                {
                    allowSharedPlaylistCredentials = true,
                    administratorCanUseSharedPlaylistCredentials = session.IsAdministrator
                }
            });
        });
    }

    [HttpGet("/api/admin/playlist-sources/{accountId:guid}/playlists")]
    public async Task<IActionResult> BrowseSourcePlaylists(
        Guid accountId,
        [FromQuery] string? query,
        [FromQuery] string? cursor,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        return await Execute(async session =>
        {
            limit = Math.Clamp(limit, 1, 100);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == accountId && item.Enabled &&
                        (item.OwnerUserId == null || item.OwnerUserId == session.AllstarrUserId),
                cancellationToken) ?? throw new KeyNotFoundException();
            if (!CanDiscoverPlaylists(account.ProviderId))
                return Conflict(new { error = "This source supports playlist links only." });
            var execution = await CreateExecutionAsync(session, cancellationToken);
            var actor = execution.RequireActor();
            var providerId = account.ProviderId.Trim().ToLowerInvariant();
            var policy = new ProviderExecutionPolicy(
                new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, allowTranscode: false),
                ProviderExplicitContentPolicy.Allow,
                allowFallback: false,
                allowSharedAccount: true,
                allowManagedDownloads: false,
                allowedProviderIds: [providerId]);
            var plan = await providerRouter.PlanAsync<IProviderPlaylistCapability>(new ProviderRouteRequest(
                ProviderCapabilityKind.Playlist,
                actor,
                policy,
                "playlist-source-discovery",
                HttpContext.TraceIdentifier,
                clock.UtcNow.AddMinutes(2),
                [providerId],
                [new ProviderRouteProviderState(providerId, requestedAccountId: account.Id, expectedAccountRevision: account.Revision)],
                cancellationToken: cancellationToken));
            var candidate = plan.Candidates.FirstOrDefault();
            if (candidate == null)
                return Conflict(new { error = "The selected account cannot currently browse playlists", reasonCode = plan.Decision.Candidates.FirstOrDefault()?.ReasonCode });

            var requestedCursor = cursor;
            var currentCursor = cursor;
            var items = new List<PlaylistDiscoveryItemCacheEntry>();
            var seenPlaylistIds = new HashSet<string>(StringComparer.Ordinal);
            string? nextCursor = null;
            string? snapshotVersion = null;
            var isPartial = false;
            const int maximumPages = 40;

            for (var pageNumber = 0; pageNumber < maximumPages; pageNumber++)
            {
                var pageRequest = new ProviderPageRequest(limit, currentCursor);
                var cacheKey = CacheKeyBuilder.BuildProviderPlaylistDiscoveryKey(
                    session.AllstarrUserId,
                    account.Id,
                    account.Revision,
                    providerId,
                    query,
                    currentCursor,
                    limit);
                var page = await applicationCache.GetAsync<PlaylistDiscoveryPageCacheEntry>(cacheKey);
                if (page == null)
                {
                    var outcome = await requestCoalescer.RunAsync(
                        cacheKey,
                        async () =>
                        {
                            var fetched = string.IsNullOrWhiteSpace(query)
                                ? await candidate.Implementation.GetUserPlaylistsAsync(
                                    candidate.Context,
                                    new ProviderUserPlaylistsRequest(pageRequest))
                                : await candidate.Implementation.SearchPlaylistsAsync(
                                    candidate.Context,
                                    new ProviderPlaylistSearchRequest(query.Trim(), pageRequest));
                            if (fetched.IsSuccess)
                            {
                                await applicationCache.SetAsync(
                                    cacheKey,
                                    ToDiscoveryCacheEntry(fetched.RequireValue()));
                            }
                            return fetched;
                        },
                        cancellationToken);
                    if (!outcome.IsSuccess)
                        return DiscoveryFailure(outcome.Error!, providerId, account.Id);
                    page = ToDiscoveryCacheEntry(outcome.RequireValue());
                }

                foreach (var item in page.Items)
                {
                    if (seenPlaylistIds.Add(item.Id))
                    {
                        items.Add(item);
                    }
                }

                nextCursor = page.NextCursor;
                snapshotVersion = page.SnapshotVersion ?? snapshotVersion;
                isPartial = page.IsPartial;
                if (requestedCursor != null || !page.IsPartial || string.IsNullOrWhiteSpace(nextCursor))
                {
                    break;
                }
                currentCursor = nextCursor;
            }

            return Ok(new
            {
                providerId,
                accountId = account.Id,
                items = items.Select(item => ToPlaylistSummaryDto(item, account.Id)),
                nextCursor,
                isPartial,
                snapshotVersion
            });
        });
    }

    [HttpGet("/api/admin/playlist-sources/public/{providerId}/playlists")]
    [ListenerAccess]
    public Task<IActionResult> BrowsePublicUserPlaylists(string providerId,
        [FromQuery] string sourceUserId, [FromQuery] string? cursor, [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default) => Execute(async _ =>
    {
        providerId = Required(providerId, nameof(providerId)).ToLowerInvariant();
        PersistenceGuard.RequirePublicPlaylistSource(providerRegistry, providerId);
        if (!CanDiscoverPlaylists(providerId))
            return Conflict(new { error = "This source supports playlist links only." });
        var request = new ProviderUserPlaylistsRequest(new(Math.Clamp(limit, 1, 100), cursor),
            Required(sourceUserId, nameof(sourceUserId)));
        var candidate = await PlanPublicPlaylistSourceAsync(providerId, "public-user-playlist-discovery", cancellationToken);
        if (candidate == null) return Conflict(new { error = "Public profile discovery is unavailable." });
        var outcome = await candidate.Implementation.GetUserPlaylistsAsync(candidate.Context, request);
        if (!outcome.IsSuccess) return DiscoveryFailure(outcome.Error!, providerId, null);
        var page = ToDiscoveryCacheEntry(outcome.RequireValue());
        return Ok(new
        {
            providerId,
            accountId = (Guid?)null,
            items = page.Items.Select(item => ToPlaylistSummaryDto(item, null)),
            page.NextCursor,
            page.IsPartial,
            page.SnapshotVersion
        });
    });

    private IActionResult DiscoveryFailure(ProviderError failure, string providerId, Guid? accountId)
    {
        var status = failure.Kind switch
        {
            ProviderErrorKind.AccountNeedsConfiguration => StatusCodes.Status409Conflict,
            ProviderErrorKind.AccountNeedsReauthentication or ProviderErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ProviderErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ProviderErrorKind.RateLimited => StatusCodes.Status429TooManyRequests,
            ProviderErrorKind.NotFound => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status502BadGateway
        };
        var retryAfterSeconds = failure.RetryAfter is { } retryAfter
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : (int?)null;
        if (status == StatusCodes.Status429TooManyRequests && retryAfterSeconds.HasValue)
        {
            Response.Headers.RetryAfter = retryAfterSeconds.Value.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        }
        return StatusCode(status, new
        {
            error = failure.SafeMessage,
            reasonCode = failure.Code,
            providerId,
            accountId,
            retryAfterSeconds
        });
    }

    [HttpGet("/api/admin/playlist-sources/{accountId:guid}/playlists/{playlistId}/artwork")]
    public async Task<IActionResult> SourcePlaylistArtwork(
        Guid accountId,
        string playlistId,
        [FromQuery] string? revision,
        CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == accountId && item.Enabled &&
                        (item.OwnerUserId == null || item.OwnerUserId == session.AllstarrUserId),
                cancellationToken) ?? throw new KeyNotFoundException();
            var candidate = await PlanPlaylistSourceAsync(session, account, "playlist-artwork", cancellationToken);
            if (candidate == null)
                return Conflict(new { error = "The selected account cannot currently load playlist artwork" });
            var providerId = account.ProviderId.Trim().ToLowerInvariant();
            return await RenderSourcePlaylistArtworkAsync(candidate, session.AllstarrUserId, account.Id,
                providerId, playlistId, revision, cancellationToken);
        });
    }

    [HttpGet("/api/admin/playlist-sources/public/{providerId}/playlists/{playlistId}/artwork")]
    [ListenerAccess]
    public Task<IActionResult> PublicSourcePlaylistArtwork(string providerId, string playlistId,
        [FromQuery] string? revision, CancellationToken cancellationToken) => Execute(async session =>
    {
        providerId = Required(providerId, nameof(providerId)).ToLowerInvariant();
        PersistenceGuard.RequirePublicPlaylistSource(providerRegistry, providerId);
        var candidate = await PlanPublicPlaylistSourceAsync(providerId, "playlist-artwork", cancellationToken);
        if (candidate == null) return Conflict(new { error = "Public playlist artwork is unavailable." });
        return await RenderSourcePlaylistArtworkAsync(candidate, session.AllstarrUserId, null,
            providerId, playlistId, revision, cancellationToken);
    });

    private async Task<IActionResult> RenderSourcePlaylistArtworkAsync(ProviderRouteCandidate<IProviderPlaylistCapability> candidate,
        Guid? ownerUserId, Guid? accountId, string providerId, string playlistId, string? revision, CancellationToken cancellationToken)
    {
        var reference = new ProviderArtworkReference(
            new ProviderExternalResourceId(providerId, ProviderResourceKind.Playlist, Required(playlistId, nameof(playlistId))),
            revision: revision);
        ProviderError? failure = null;
        var asset = await mediaAssets.ResolveAsync(
            new MediaAssetIdentity(
                ownerUserId,
                accountId,
                providerId,
                "playlist",
                playlistId,
                revision,
                Width: 512),
            async token =>
            {
                var outcome = await candidate.Implementation.ResolveArtworkAsync(
                    candidate.Context,
                    new ProviderPlaylistArtworkRequest(reference, maximumBytes: 4 * 1024 * 1024));
                if (!outcome.IsSuccess)
                {
                    failure = outcome.Error;
                    return null;
                }
                var artwork = outcome.RequireValue();
                return new MediaAssetSource(artwork.Bytes, artwork.ContentType);
            },
            4 * 1024 * 1024,
            cancellationToken);
        if (asset == null)
            return NotFound(new { error = "Playlist artwork is unavailable", reasonCode = failure?.Code });
        Response.Headers.CacheControl = "private, max-age=300";
        var etag = ImageConditionalRequestHelper.ComputeStrongETag(asset.Bytes);
        Response.Headers.ETag = etag;
        if (ImageConditionalRequestHelper.MatchesIfNoneMatch(Request.Headers, etag))
            return StatusCode(StatusCodes.Status304NotModified);
        return File(asset.Bytes, asset.ContentType);
    }

    [HttpGet("/api/admin/media-targets")]
    public async Task<IActionResult> ListMediaTargets(CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var identities = await db.Users.AsNoTracking()
                .Where(item => item.Id == session.AllstarrUserId && item.Enabled &&
                               item.BackendType == session.BackendType.Trim().ToLowerInvariant() &&
                               item.BackendInstanceId == session.BackendInstanceId &&
                               item.BackendPrincipalId == session.UserId &&
                               item.IsAdmin == session.IsAdministrator)
                .OrderByDescending(item => item.LastSeenAt)
                .ToListAsync(cancellationToken);
            var subsonicCredentialRows = await db.SecretReferences.AsNoTracking()
                .Where(item => item.UserId == session.AllstarrUserId &&
                    item.Purpose == BackendCredentialScope.SubsonicPurpose && item.RevokedAt == null)
                .OrderByDescending(item => item.UpdatedAt).ToListAsync(cancellationToken);
            var subsonicCredentials = subsonicCredentialRows.GroupBy(item => item.UserId!.Value)
                .ToDictionary(group => group.Key, group => (Guid?)group.First().Id);
            return Ok(new
            {
                targets = identities.Select(item => new
                {
                    id = item.Id,
                    protocol = NormalizeTargetProtocol(item.BackendType),
                    backendInstanceId = item.BackendInstanceId,
                    displayName = item.DisplayName,
                    principalId = item.BackendPrincipalId,
                    credentialReferenceId = NormalizeTargetProtocol(item.BackendType) == "subsonic"
                        ? subsonicCredentials.GetValueOrDefault(item.Id)
                        : null,
                    lastSeenAt = item.LastSeenAt
                })
            });
        });
    }

    [HttpGet("/api/admin/media-targets/{identityId:guid}/playlists")]
    public async Task<IActionResult> BrowseTargetPlaylists(
        Guid identityId,
        [FromQuery] string? query,
        [FromQuery] string? cursor,
        [FromQuery] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        return await Execute(async session =>
        {
            limit = Math.Clamp(limit, 1, 100);
            var offset = DecodeOffsetCursor(cursor);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var identity = await db.Users.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == identityId && item.Id == session.AllstarrUserId && item.Enabled &&
                        item.BackendType == session.BackendType.Trim().ToLowerInvariant() &&
                        item.BackendInstanceId == session.BackendInstanceId &&
                        item.BackendPrincipalId == session.UserId &&
                        item.IsAdmin == session.IsAdministrator,
                cancellationToken) ?? throw new KeyNotFoundException();
            var protocol = NormalizeTargetProtocol(identity.BackendType);
            var context = new BackendPlaylistTargetContext(
                identity.BackendInstanceId,
                identity.BackendPrincipalId);
            var result = await targetResolver.Resolve(protocol).ListPageAsync(context, query, offset, limit + 1, cancellationToken);
            if (!result.IsSuccess)
                return StatusCode(StatusCodes.Status502BadGateway, new { error = "The media server could not return playlists", reasonCode = result.ErrorCode });
            var values = result.Value!;
            var page = values.Take(limit).ToArray();
            return Ok(new
            {
                targetId = identity.Id,
                protocol,
                items = page.Select(item => new
                {
                    id = item.BackendPlaylistId,
                    name = item.Name,
                    description = item.Description,
                    trackCount = item.TrackCount,
                    artworkReference = item.ArtworkReference,
                    artworkUrl = string.IsNullOrWhiteSpace(item.ArtworkReference)
                        ? null
                        : $"/api/admin/media-targets/{identity.Id}/playlists/{Uri.EscapeDataString(item.BackendPlaylistId)}/artwork?artworkReference={Uri.EscapeDataString(item.ArtworkReference)}",
                    writable = item.Writable
                }),
                nextCursor = values.Count > limit ? EncodeOffsetCursor(offset + limit) : null
            });
        });
    }

    [HttpGet("/api/admin/media-targets/{identityId:guid}/playlists/{playlistId}/artwork")]
    public async Task<IActionResult> TargetPlaylistArtwork(
        Guid identityId,
        string playlistId,
        [FromQuery] string? artworkReference,
        CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var identity = await db.Users.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == identityId && item.Id == session.AllstarrUserId && item.Enabled &&
                        item.BackendType == session.BackendType.Trim().ToLowerInvariant() &&
                        item.BackendInstanceId == session.BackendInstanceId &&
                        item.BackendPrincipalId == session.UserId &&
                        item.IsAdmin == session.IsAdministrator,
                cancellationToken) ?? throw new KeyNotFoundException();
            var protocol = NormalizeTargetProtocol(identity.BackendType);
            var context = new BackendPlaylistTargetContext(identity.BackendInstanceId, identity.BackendPrincipalId);
            var backendPlaylistId = Required(playlistId, nameof(playlistId));
            var asset = await mediaAssets.ResolveAsync(
                new MediaAssetIdentity(
                    session.AllstarrUserId,
                    null,
                    protocol,
                    "playlist",
                    $"{identity.BackendInstanceId}:{backendPlaylistId}",
                    artworkReference,
                    Width: 512),
                async token =>
                {
                    var result = await targetResolver.Resolve(protocol).ReadArtworkAsync(
                        context,
                        backendPlaylistId,
                        artworkReference,
                        token);
                    return result.IsSuccess && result.Value != null
                        ? new MediaAssetSource(result.Value.Bytes, result.Value.ContentType)
                        : null;
                },
                4 * 1024 * 1024,
                cancellationToken);
            if (asset == null) return NotFound();
            Response.Headers.CacheControl = "private, max-age=300";
            return File(asset.Bytes, asset.ContentType);
        });
    }
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var context = await CreateExecutionAsync(session, cancellationToken);
            var links = await playlists.ListLinksAsync(context, cancellationToken);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var removed = await PlaylistAppRemoval.Rows(db).AsNoTracking()
                .Where(item => item.OwnerUserId == session.AllstarrUserId || session.IsAdministrator)
                .Select(item => item.ExternalIdHash).ToArrayAsync(cancellationToken);
            var removedKeys = removed.ToHashSet(StringComparer.Ordinal);
            // An unlinked playlist is an ordinary media-server playlist now, so it leaves this list.
            var unlinked = (await PlaylistUnlink.Rows(db).AsNoTracking()
                .Where(item => item.OwnerUserId == session.AllstarrUserId || session.IsAdministrator)
                .Select(item => item.ExternalIdHash).ToArrayAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            links = links.Where(link => !unlinked.Contains(PlaylistAppRemoval.Key(link.Id))).ToArray();
            var sharedIds = (await PlaylistAppRemoval.SharedDestinations(db).Select(item => item.Id)
                .ToArrayAsync(cancellationToken)).ToHashSet();
            var summariesByLink = await projections.ReadSummariesByLinkIdsAsync(
                session.IsAdministrator ? null : session.AllstarrUserId,
                links.Select(item => item.Id).ToArray(),
                cancellationToken, session.AllstarrUserId);
            var kinds = await PlaylistSourceKinds.LatestAsync(db, links.Select(item => item.Id).ToArray(), cancellationToken);
            var firstSyncs = await PlaylistFirstSync.ReadAsync(db,
                links.Where(link => !summariesByLink.ContainsKey(link.Id)).ToArray(), cancellationToken);
            return Ok(new
            {
                playlistLinks = links.Select(link =>
                    ToListDto(link, summariesByLink.GetValueOrDefault(link.Id),
                        !removedKeys.Contains(PlaylistAppRemoval.Key(link.Id)),
                        link.OwnerUserId == session.AllstarrUserId && !sharedIds.Contains(link.Id),
                        kinds.GetValueOrDefault(link.Id), firstSyncs.GetValueOrDefault(link.Id)))
            });
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Details(
        Guid id,
        [FromQuery] string? projectionMode,
        CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var link = await LoadScopedLink(session, id, cancellationToken);
            var projection = await projections.ReadByLinkIdAsync(
                session.IsAdministrator ? null : session.AllstarrUserId,
                id,
                cancellationToken, session.AllstarrUserId);
            var selectedMode = link.ProjectionMode;
            if (!string.IsNullOrWhiteSpace(projectionMode) &&
                !TryProjectionMode(projectionMode, out selectedMode, out var error))
                return BadRequest(new { error });
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var schedule = link.ScheduleId is { } scheduleId
                ? await db.JobSchedules.AsNoTracking().SingleOrDefaultAsync(
                    item => item.Id == scheduleId && item.OwnerUserId == link.OwnerUserId,
                    cancellationToken)
                : null;
            // Until the first sync publishes a snapshot the link still answers, with its sync state and unknown counts.
            if (projection == null)
                return Ok(ToFirstSyncDetailsDto(link,
                    (await PlaylistFirstSync.ReadAsync(db, [link], cancellationToken))[link.Id], schedule));
            var execution = await CreateExecutionAsync(session, cancellationToken);
            var clientProjection = await virtualization.ReadAsync(
                execution,
                PlaylistVirtualizationService.CreateProtocolId(link.Id),
                selectedMode,
                cancellationToken);
            var preview = link.OwnerUserId == session.AllstarrUserId
                ? await playlists.ReadPreviewAsync(
                    execution, link.Id, projection.SnapshotId, cancellationToken)
                : null;
            var previewByPosition = preview?.Entries.ToDictionary(item => item.Position);
            // A match the playlist's plan holds back for a person is shown for review here as well.
            if (previewByPosition != null)
                projection = projection with
                {
                    Entries = projection.Entries.Select(item => item.MatchState == TrackMatchState.Accepted &&
                        previewByPosition.GetValueOrDefault(item.Position) is
                        { Status: PlaylistPreviewEntryStatus.Suggested, DuplicateOfSourceEntryId: not null }
                            ? item with { MatchState = TrackMatchState.Suggested } : item).ToArray()
                };
            return Ok(ToProjectionDto(
                projection,
                schedule,
                clientProjection,
                previewByPosition,
                PersonalMixService.IsExternalLink(link) ? MixArtworkUrl(link.Id, projection.SnapshotVersion) : null));
        });
    }

    [HttpGet("{id:guid}/missing-songs")]
    public Task<IActionResult> ExportMissingSongs(Guid id, [FromQuery] string format = "json",
        CancellationToken cancellationToken = default) => Execute(async session =>
    {
        await LoadScopedLink(session, id, cancellationToken);
        var projection = await projections.ReadByLinkIdAsync(session.IsAdministrator ? null : session.AllstarrUserId,
            id, cancellationToken, session.AllstarrUserId);
        if (projection == null)
            return Conflict(new
            {
                error = "This playlist has not finished its first sync, so its missing songs are not known yet. Try again after the sync finishes.",
                code = "playlist_not_synced"
            });
        var export = PlaylistMissingSongsExport.Create(projection, format);
        Response.Headers.CacheControl = "no-store";
        return File(export.Content, export.ContentType, export.FileName);
    });

    [HttpGet("{id:guid}/export")]
    [ListenerAccess]
    public Task<IActionResult> Export(Guid id, [FromQuery] string format = "m3u8",
        CancellationToken cancellationToken = default) => Execute(async session =>
    {
        if (!PlaylistExport.Formats.Contains(format?.Trim().ToLowerInvariant()))
            return BadRequest(new { error = "Export format must be m3u8, csv or json.", code = "export_format" });
        await LoadScopedLink(session, id, cancellationToken);
        var projection = await projections.ReadByLinkIdAsync(session.IsAdministrator ? null : session.AllstarrUserId,
            id, cancellationToken, session.AllstarrUserId);
        if (projection == null)
            return Conflict(new
            {
                error = "This playlist has not finished its first sync, so its songs are not known yet. Try again after the sync finishes.",
                code = "playlist_not_synced"
            });
        var export = PlaylistExport.Create(projection, format!);
        Response.Headers.CacheControl = "no-store";
        return File(export.Content, export.ContentType, export.FileName);
    });

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreatePlaylistLinkRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (!TryEnums(request.Mode, request.MaterializationMode, out var mode, out var materialization, out var error) ||
                !TryProjectionMode(request.ProjectionMode, out var projectionMode, out error) ||
                !TryPlaylistPolicies(request.ImportMode, request.TrackRetention, out var importMode, out var trackRetention, out error))
                return BadRequest(new { error });
            var source = Required(request.SourcePlaylistId, nameof(request.SourcePlaylistId));
            var sourceProvider = Required(request.SourceProviderId, nameof(request.SourceProviderId)).ToLowerInvariant();
            if (sourceProvider == "spotify")
            {
                if (!allstarr.Core.Providers.Spotify.SpotifyPlaylistReference.TryNormalize(source, out var normalizedSource))
                    return BadRequest(new { error = "Enter a Spotify playlist link, URI, or ID." });
                source = normalizedSource;
            }
            if (PlaylistSourceKinds.Classify(sourceProvider, source, null, null) == PlaylistSourceKinds.Feed ||
                request.FollowNewest && sourceProvider == "listenbrainz")
                mode = PlaylistLinkMode.Virtual;
            if (!IsSupportedPlaylistWorkflow(mode, materialization, projectionMode,
                    request.MirrorStaleEntries, request.PreserveManualEntries))
                return BadRequest(new { error = "The playlist workflow requires a mapped backend playlist with preservation of manual songs and removal of stale synchronized songs." });
            if (importMode == PlaylistImportMode.OneTime && request.ScheduleId.HasValue)
                return BadRequest(new { error = "A one-time import cannot have an update schedule" });
            if (request.FollowNewest && (request.SourceProviderId != "listenbrainz" ||
                    importMode != PlaylistImportMode.Linked || !request.ProviderAccountId.HasValue))
                return BadRequest(new { error = "Follow newest requires a linked playlist and your personal ListenBrainz account." });
            if (!ValidTargetProtocol(request.TargetProtocol)) return BadRequest(new { error = "TargetProtocol must be jellyfin or subsonic" });
            var context = await CreateExecutionAsync(session, cancellationToken);
            if (request.TargetProtocol.Equals("subsonic", StringComparison.OrdinalIgnoreCase) && mode != PlaylistLinkMode.Virtual)
            {
                var grant = await CurrentPlaylistCredentialAsync(
                    context, session.AllstarrUserId!.Value, request.TargetBackendInstanceId, cancellationToken);
                if (!grant.HasValue) return Conflict(new { error = "Choose Allow Subsonic access in Sources › Accounts before creating a playlist on your media server." });
                if (request.TargetCredentialReferenceId.HasValue && request.TargetCredentialReferenceId != grant)
                    return BadRequest(new { error = "The playlist credential is no longer current." });
                request = request with { TargetCredentialReferenceId = grant };
            }
            if (!await CredentialReferenceAllowed(context, request.TargetProtocol, request.TargetBackendInstanceId,
                    session.AllstarrUserId!.Value, request.TargetCredentialReferenceId, cancellationToken))
                return BadRequest(new { error = "TargetCredentialReferenceId is unavailable for this backend identity" });
            if (!await TargetIdentityAllowed(context, session.AllstarrUserId!.Value,
                    request.TargetProtocol, request.TargetBackendInstanceId, cancellationToken))
                return BadRequest(new { error = "The target backend identity is not linked to this user" });
            if (!await TargetPlaylistAllowed(context, request.TargetProtocol, request.TargetBackendInstanceId,
                    request.TargetPlaylistId, request.TargetCredentialReferenceId, cancellationToken))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = TargetPlaylistRefusal });
            if (!await ScheduleAllowed(context, session.AllstarrUserId!.Value, request.ScheduleId, cancellationToken))
                return BadRequest(new { error = "ScheduleId is unavailable for this owner" });
            if (sourceProvider == "listenbrainz")
            {
                if (!ListenBrainzPlaylistCapabilityAdapter.TryNormalize(source, out var normalizedSource))
                    return BadRequest(new { error = "Enter a ListenBrainz playlist link or MBID." });
                source = normalizedSource;
                if (request.FollowNewest)
                {
                    await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
                    var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
                        item.Id == request.ProviderAccountId && item.ProviderId == sourceProvider && item.Enabled &&
                        item.OwnerUserId == session.AllstarrUserId, cancellationToken);
                    if (account == null) return BadRequest(new { error = "Select your personal ListenBrainz account." });
                    var candidate = await PlanPlaylistSourceAsync(session, account, "playlist-follow-newest", cancellationToken);
                    if (candidate == null || !providerRegistry.TryGetCapability<ListenBrainzPlaylistCapabilityAdapter>(
                            sourceProvider, ProviderCapabilityKind.Playlist, out var listenBrainz))
                        return Conflict(new { error = "The selected account cannot currently read playlists." });
                    var followed = await listenBrainz!.FollowNewestAsync(candidate.Context, new(sourceProvider, ProviderResourceKind.Playlist, source));
                    if (!followed.IsSuccess) return DiscoveryFailure(followed.Error!, sourceProvider, account.Id);
                    source = followed.RequireValue().Value;
                }
            }
            var record = await playlists.CreateLinkAsync(context, new PlaylistLinkInput(
                request.ProviderAccountId, sourceProvider, source,
                Hash(source), request.TargetProtocol.Trim().ToLowerInvariant(),
                Required(request.TargetBackendInstanceId, nameof(request.TargetBackendInstanceId)), mode, materialization,
                "playlist-rules-v1", "playlist-policy-v1", request.ScheduleId, request.TargetPlaylistId,
                request.TargetCredentialReferenceId, request.MirrorStaleEntries, request.PreserveManualEntries,
                request.SyncName, request.SyncDescription, request.SyncArtwork, projectionMode, importMode,
                trackRetention, Name: request.Name), cancellationToken);
            int relinked;
            await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
            {
                if (await PlaylistAppRemoval.FindAsync(db, record, cancellationToken) != null)
                {
                    var restored = await orchestration.RestoreToAppsAsync(context, record.Id, record.Revision, cancellationToken);
                    return Ok(ToDto(restored.Link, restored.JobId, skippedItemCount: restored.SkippedItemCount, restoredToApps: true));
                }
                relinked = await PlaylistUnlink.RelinkCountAsync(db, record, cancellationToken);
            }
            var generation = relinked == 0 ? Math.Max(1, record.CreatedAt.UtcTicks) : Math.Max(record.CreatedAt.UtcTicks, record.UpdatedAt.UtcTicks);
            var initial = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
                "playlist.materialize", relinked == 0 ? $"initial-import:{record.Id:N}" : $"initial-import:{record.Id:N}:{relinked}",
                new PlaylistMaterializationJobPayload(record.Id, generation),
                record.OwnerUserId, ProviderAccountId: record.ProviderAccountId, Capability: "playlist",
                CorrelationId: HttpContext.TraceIdentifier), cancellationToken);
            return CreatedAtAction(nameof(List),
                ToDto(record, initial.JobId));
        });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdatePlaylistLinkRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (!TryEnums(request.Mode, request.MaterializationMode, out var mode, out var materialization, out var error)) return BadRequest(new { error });
            var existing = await LoadScopedLink(session, id, cancellationToken);
            if (!TryProjectionMode(request.ProjectionMode ?? existing.ProjectionMode.ToString(), out var projectionMode, out error)) return BadRequest(new { error });
            if (!TryPlaylistPolicies(request.ImportMode ?? existing.ImportMode.ToString(),
                    request.TrackRetention ?? existing.TrackRetention.ToString(), out var importMode,
                    out var trackRetention, out error)) return BadRequest(new { error });
            if (importMode != existing.ImportMode)
                return Conflict(new { error = "Import behavior cannot be changed after creation. Remove its link and import the playlist again instead." });
            if (!IsSupportedPlaylistWorkflow(mode, materialization, projectionMode,
                    request.MirrorStaleEntries, request.PreserveManualEntries))
                return BadRequest(new { error = "The playlist workflow requires a mapped backend playlist with preservation of manual songs and removal of stale synchronized songs." });
            if (importMode == PlaylistImportMode.OneTime && request.ScheduleId.HasValue)
                return BadRequest(new { error = "Remove the update schedule before changing this to a one-time import" });
            var context = await CreateExecutionAsync(session, cancellationToken);
            if (existing.TargetProtocol == "subsonic" && mode != PlaylistLinkMode.Virtual)
            {
                var grant = await CurrentPlaylistCredentialAsync(
                    context, existing.OwnerUserId, existing.TargetBackendInstanceId, cancellationToken);
                if (!grant.HasValue) return Conflict(new { error = "Choose Allow Subsonic access in Sources › Accounts before updating a playlist on your media server." });
                if (request.TargetCredentialReferenceId.HasValue && request.TargetCredentialReferenceId != grant)
                    return BadRequest(new { error = "The playlist credential is no longer current." });
                request = request with { TargetCredentialReferenceId = grant };
            }
            if (!await CredentialReferenceAllowed(context, existing.TargetProtocol, existing.TargetBackendInstanceId,
                    existing.OwnerUserId, request.TargetCredentialReferenceId, cancellationToken))
                return BadRequest(new { error = "TargetCredentialReferenceId is unavailable for this backend identity" });
            if (!await ScheduleAllowed(context, existing.OwnerUserId, request.ScheduleId, cancellationToken))
                return BadRequest(new { error = "ScheduleId is unavailable for this owner" });
            if (!string.Equals(request.TargetPlaylistId?.Trim(), existing.TargetPlaylistId, StringComparison.OrdinalIgnoreCase) &&
                !await TargetPlaylistAllowed(context, existing.TargetProtocol, existing.TargetBackendInstanceId,
                    request.TargetPlaylistId, request.TargetCredentialReferenceId ?? existing.TargetCredentialReferenceId, cancellationToken))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = TargetPlaylistRefusal });
            var updated = await playlists.UpdateLinkAsync(context, id, new PlaylistLinkUpdate(
                request.ExpectedRevision, mode, materialization, request.RuleVersion ?? existing.RuleVersion,
                request.PolicyVersion ?? existing.PolicyVersion, request.ScheduleId, request.TargetPlaylistId,
                request.MirrorStaleEntries, request.PreserveManualEntries, request.SyncName,
                request.SyncDescription, request.SyncArtwork, request.TargetCredentialReferenceId, projectionMode,
                importMode, trackRetention), cancellationToken);
            var retentionQueued = existing.TrackRetention != PlaylistTrackRetention.KeepAll &&
                                  updated.TrackRetention == PlaylistTrackRetention.KeepAll
                ? await retentionQueue.EnqueuePublishedAsync(
                    updated, HttpContext.TraceIdentifier, cancellationToken)
                : (int?)null;
            return Ok(ToDto(updated, retentionQueued: retentionQueued));
        });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromBody] DeletePlaylistLinkRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var existing = await LoadScopedLink(session, id, cancellationToken);
            var context = await CreateExecutionAsync(session, cancellationToken);
            await playlists.DeleteLinkAsync(context, id, request.ExpectedRevision, cancellationToken);
            return NoContent();
        });
    }

    [HttpPost("{id:guid}/refresh")]
    public async Task<IActionResult> Refresh(Guid id, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var link = await LoadScopedLink(session, id, cancellationToken);
            if (link.ImportMode == PlaylistImportMode.OneTime)
                return Conflict(new { error = "This was imported once and does not refresh from the source." });
            var context = await CreateExecutionAsync(session, cancellationToken);
            var refreshed = await orchestration.RefreshAsync(context, id, cancellationToken: cancellationToken);
            var preview = await playlists.ReadPreviewAsync(context, id, refreshed.SnapshotId, cancellationToken);
            return Ok(new { snapshot = new { snapshotId = refreshed.SnapshotId, snapshotVersion = refreshed.SnapshotVersion, sourceRevision = refreshed.SourceRevision }, preview = ToPreviewDto(preview), jobId = refreshed.JobId });
        });
    }

    [HttpPatch("{id:guid}/state")]
    public async Task<IActionResult> SetState(Guid id, [FromBody] SetPlaylistLinkStateRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var existing = await LoadScopedLink(session, id, cancellationToken);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var tracked = await db.PlaylistLinks.SingleAsync(item =>
                item.Id == id && item.OwnerUserId == existing.OwnerUserId, cancellationToken);
            if (await PlaylistAppRemoval.FindAsync(db, tracked, cancellationToken) != null)
                return Conflict(new { error = "Add this playlist back to your apps before changing its sync settings." });
            if (await PlaylistUnlink.FindAsync(db, tracked, cancellationToken) != null)
                return Conflict(new { error = "This playlist is no longer linked. Link its source again to sync it." });
            if (tracked.Revision != request.ExpectedRevision)
                throw new DbUpdateConcurrencyException("The playlist changed before its state could be updated.");
            tracked.Enabled = request.Enabled;
            tracked.UpdatedAt = clock.UtcNow;
            tracked.Revision++;
            if (tracked.ScheduleId is { } scheduleId)
            {
                var schedule = await db.JobSchedules.SingleOrDefaultAsync(item =>
                    item.Id == scheduleId && item.OwnerUserId == tracked.OwnerUserId, cancellationToken);
                if (schedule != null)
                {
                    schedule.Enabled = request.Enabled;
                    // A playlist that has never synced, such as one imported paused, runs now instead of waiting
                    // for its schedule to come round.
                    schedule.NextRunAt = !request.Enabled
                        ? null
                        : !await db.PlaylistSyncRuns.AnyAsync(item => item.PlaylistLinkId == tracked.Id, cancellationToken)
                            ? clock.UtcNow
                            : DurableScheduleEngine.GetNextOccurrence(schedule.CronExpression, schedule.TimeZoneId, clock.UtcNow);
                    schedule.UpdatedAt = clock.UtcNow;
                    schedule.Revision++;
                }
            }
            await db.SaveChangesAsync(cancellationToken);
            return Ok(ToDto(tracked));
        });
    }

    // Whether the playlist's songs fill the listener's Albums, Songs and Artists lists. It stays a playlist either way.
    [HttpPatch("{id:guid}/library")]
    public async Task<IActionResult> SetLibrary(Guid id, [FromBody] SetPlaylistLinkLibraryRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var existing = await LoadScopedLink(session, id, cancellationToken);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var tracked = await db.PlaylistLinks.SingleAsync(item =>
                item.Id == id && item.OwnerUserId == existing.OwnerUserId, cancellationToken);
            if (tracked.Revision != request.ExpectedRevision)
                throw new DbUpdateConcurrencyException("The playlist changed before its library setting could be saved.");
            var kind = (await PlaylistSourceKinds.LatestAsync(db, [id], cancellationToken)).GetValueOrDefault(id);
            tracked.CountsTowardLibrary = request.CountsTowardLibrary;
            tracked.UpdatedAt = clock.UtcNow;
            tracked.Revision++;
            await db.SaveChangesAsync(cancellationToken);
            return Ok(new
            {
                id = tracked.Id,
                revision = tracked.Revision,
                playlistKind = PlaylistSourceKinds.Label(kind).ToLowerInvariant(),
                countsTowardLibrary = PlaylistSourceKinds.CountsTowardLibrary(tracked.CountsTowardLibrary, kind)
            });
        });
    }

    [HttpGet("{id:guid}/preview")]
    public async Task<IActionResult> Preview(Guid id, [FromQuery] Guid snapshotId, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var link = await LoadScopedLink(session, id, cancellationToken);
            var context = await CreateExecutionAsync(session, cancellationToken);
            return Ok(ToPreviewDto(await playlists.ReadPreviewAsync(context, id, snapshotId, cancellationToken)));
        });
    }

    [HttpPost("{id:guid}/run")]
    public async Task<IActionResult> Run(Guid id, [FromBody] RunPlaylistLinkRequest? request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var link = await LoadScopedLink(session, id, cancellationToken);
            if (!link.Enabled) return Conflict(new { error = "The playlist is paused. Resume it before running." });
            var generation = request?.Generation ?? clock.UtcNow.UtcTicks;
            if (generation <= 0) return BadRequest(new { error = "Generation must be positive" });
            if (link.ImportMode == PlaylistImportMode.OneTime && request?.SnapshotId is { } requestedSnapshot)
            {
                await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
                var frozenSnapshot = await db.PlaylistSourceSnapshots.AsNoTracking()
                    .Where(item => item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id &&
                                   item.PublishedAt.HasValue)
                    .OrderBy(item => item.PublishedAt)
                    .ThenBy(item => item.SnapshotVersion)
                    .Select(item => (Guid?)item.Id)
                    .FirstOrDefaultAsync(cancellationToken);
                if (frozenSnapshot.HasValue && frozenSnapshot != requestedSnapshot)
                    return Conflict(new { error = "A one-time import is frozen to its first published snapshot." });
            }
            var result = await jobs.EnqueueManualPlaylistMaterializationAsync(
                link, generation, request?.SnapshotId, HttpContext.TraceIdentifier, cancellationToken);
            return Accepted(new { jobId = result.JobId, created = result.Created, generation });
        });
    }

    [HttpGet("rematch/preview")]
    public async Task<IActionResult> PreviewRematch(
        [FromQuery] Guid? playlistLinkId = null,
        CancellationToken cancellationToken = default)
    {
        return await Execute(async session =>
        {
            var preview = await rematches.PreviewAsync(
                session.AllstarrUserId!.Value,
                cancellationToken,
                playlistLinkId);
            return Ok(ToRematchPreviewDto(preview));
        });
    }

    [HttpPost("rematch/apply")]
    public async Task<IActionResult> ApplyRematch(
        [FromBody] ApplyPlaylistRematchRequest? request,
        CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (request?.ConfirmationId is not { Length: 64 } ||
                request.ConfirmationId.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                return BadRequest(new { error = "Review the rematch preview again before applying it." });
            var preview = await rematches.PreviewAsync(
                session.AllstarrUserId!.Value,
                cancellationToken,
                request.PlaylistLinkId);
            if (!preview.ConfirmationId.Equals(request.ConfirmationId, StringComparison.Ordinal))
                return Conflict(new { error = "The playlist or match state changed. Review the rematch preview again." });
            if (!preview.CanApply)
                return Conflict(new { error = "No missing or stale track decisions need rematching." });
            var queued = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistRematchJobPayload>(
                TrackRematchJobHandler.Type,
                $"playlist-rematch:{session.AllstarrUserId:N}:{preview.ConfirmationId}",
                new(preview.ConfirmationId, preview.ScopeFingerprint, preview.Targets, request.PlaylistLinkId),
                session.AllstarrUserId,
                CorrelationId: HttpContext.TraceIdentifier), cancellationToken);
            return Accepted(new { jobId = queued.JobId, created = queued.Created });
        });
    }

    [HttpGet("{id:guid}/source-update/preview")]
    public async Task<IActionResult> PreviewSourceUpdate(Guid id, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (!session.IsAdministrator)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only an administrator can update a source playlist." });
            var link = await LoadScopedLink(session, id, cancellationToken);
            if (link.ImportMode == PlaylistImportMode.OneTime)
                return Conflict(new { error = "A one-time import never writes changes back to its source." });
            if (session.AllstarrUserId != link.OwnerUserId)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the playlist owner can update its source playlist." });
            var execution = await CreateExecutionAsync(session, cancellationToken);
            var preview = await providerUpdates.PreviewAsync(
                execution.RequireActor(),
                link.Id,
                HttpContext.TraceIdentifier,
                cancellationToken);
            const int visibleLimit = 500;
            return Ok(new
            {
                providerId = preview.ProviderId,
                providerName = preview.ProviderName,
                sourcePlaylistName = preview.SourcePlaylistName,
                backendPlaylistName = preview.BackendPlaylistName,
                backendProtocol = preview.BackendProtocol,
                sourceVersion = preview.SourceVersion,
                expectedRevision = preview.LinkRevision,
                confirmationId = preview.ConfirmationId,
                currentCount = preview.CurrentCount,
                includedCount = preview.IncludedCount,
                skippedCount = preview.Skipped.Count,
                addedCount = preview.AddedCount,
                removedCount = preview.RemovedCount,
                movedCount = preview.MovedCount,
                duplicateCount = preview.DuplicateCount,
                canApply = preview.CanApply,
                message = preview.Message,
                changes = preview.Changes.Take(visibleLimit).Select(item => new
                {
                    item.Kind,
                    fromPosition = item.FromPosition + 1,
                    toPosition = item.ToPosition + 1,
                    item.Title,
                    item.Artist
                }),
                skipped = preview.Skipped.Take(visibleLimit).Select(item => new
                {
                    position = item.Position + 1,
                    item.Title,
                    item.Artist,
                    item.Reason
                }),
                unshownChangeCount = Math.Max(0, preview.Changes.Count - visibleLimit),
                unshownSkippedCount = Math.Max(0, preview.Skipped.Count - visibleLimit)
            });
        });
    }

    [HttpPost("{id:guid}/source-update/apply")]
    public async Task<IActionResult> ApplySourceUpdate(
        Guid id,
        [FromBody] ApplyProviderPlaylistUpdateRequest? request,
        CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (!session.IsAdministrator)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only an administrator can update a source playlist." });
            if (request == null || request.ExpectedRevision < 0 ||
                request.ConfirmationId is not { Length: 64 } ||
                request.ConfirmationId.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                return BadRequest(new { error = "Review the source update again before applying it." });
            var link = await LoadScopedLink(session, id, cancellationToken);
            if (link.ImportMode == PlaylistImportMode.OneTime)
                return Conflict(new { error = "A one-time import never writes changes back to its source." });
            if (session.AllstarrUserId != link.OwnerUserId)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the playlist owner can update its source playlist." });
            if (link.Revision != request.ExpectedRevision)
                return Conflict(new { error = "The playlist settings changed. Preview the source update again." });
            var execution = await CreateExecutionAsync(session, cancellationToken);
            var preview = await providerUpdates.PreviewAsync(
                execution.RequireActor(),
                link.Id,
                HttpContext.TraceIdentifier,
                cancellationToken);
            if (!preview.CanApply)
                return Conflict(new { error = preview.Message });
            if (!preview.ConfirmationId.Equals(request.ConfirmationId, StringComparison.Ordinal))
                return Conflict(new { error = "One of the playlists changed. Review the changes again before updating the source playlist." });
            var queued = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<ProviderPlaylistUpdateJobPayload>(
                "playlist.provider-source-update",
                $"provider-source-update:{link.Id:N}:{preview.ConfirmationId}",
                new ProviderPlaylistUpdateJobPayload(
                    link.Id,
                    link.Revision,
                    preview.ConfirmationId,
                    preview.TargetFingerprint,
                    preview.DesiredFingerprint),
                link.OwnerUserId,
                ProviderAccountId: link.ProviderAccountId,
                Capability: "playlist",
                CorrelationId: HttpContext.TraceIdentifier), cancellationToken);
            return Accepted(new { jobId = queued.JobId, created = queued.Created });
        });
    }

    [HttpPost("matches/{externalSnapshotId:guid}/override")]
    public async Task<IActionResult> SetOverride(Guid externalSnapshotId, [FromBody] SetMatchOverrideRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (!Enum.TryParse<ManualOverrideDecision>(request.Decision, true, out var decision)) return BadRequest(new { error = "Decision must be pin or reject" });
            var snapshot = await matches.FindSnapshotAsync(
                externalSnapshotId,
                cancellationToken) ?? throw new KeyNotFoundException("External snapshot not found.");
            EnsureSessionScope(session, snapshot.OwnerUserId);
            var context = await CreateExecutionAsync(session, cancellationToken);
            var value = await matches.SetOverrideAsync(context, new ManualOverrideInput(externalSnapshotId,
                decision, request.LibraryTrackId, Required(request.Reason, nameof(request.Reason)), request.ExpectedAuthority), cancellationToken);
            return Ok(value);
        });
    }

    [HttpDelete("matches/overrides/{overrideId:guid}")]
    public async Task<IActionResult> ClearOverride(Guid overrideId, [FromQuery] long? expectedRevision,
        [FromBody] ClearMatchOverrideRequest? request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var revision = expectedRevision ?? request?.ExpectedRevision;
            if (!revision.HasValue) return BadRequest(new { error = "ExpectedRevision is required" });
            var value = await matches.FindOverrideAsync(
                overrideId,
                cancellationToken) ?? throw new KeyNotFoundException("Override not found.");
            if (value.OwnerUserId != session.AllstarrUserId) throw new UnauthorizedAccessException("Only the owner may clear a personal choice here.");
            var context = await CreateExecutionAsync(session, cancellationToken);
            await matches.RevokeOverrideAsync(context, overrideId, revision.Value, cancellationToken);
            return NoContent();
        });
    }

    [HttpPost("{id:guid}/schedules")]
    public async Task<IActionResult> CreateSchedule(Guid id, [FromBody] ScheduleRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            var link = await LoadScopedLink(session, id, cancellationToken);
            if (link.ImportMode == PlaylistImportMode.OneTime)
                return Conflict(new { error = "A one-time import cannot have an update schedule." });
            if (!TryScheduleEnums(request, out var overlap, out var misfire, out var error)) return BadRequest(new { error });
            DurableScheduleEngine.Validate(request.CronExpression, request.TimeZoneId);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var now = clock.UtcNow;
            var schedule = new JobScheduleRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = link.OwnerUserId,
                JobType = DurableScheduleEngine.PlaylistSyncJobType,
                CronExpression = request.CronExpression.Trim(),
                TimeZoneId = request.TimeZoneId.Trim(),
                OverlapPolicy = overlap,
                MisfirePolicy = misfire,
                RetryPolicyJson = "{}",
                PayloadTemplateJson = "{}",
                Enabled = request.Enabled,
                NextRunAt = request.Enabled ? DurableScheduleEngine.GetNextOccurrence(request.CronExpression, request.TimeZoneId, now) : null,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.JobSchedules.Add(schedule);
            var tracked = await db.PlaylistLinks.SingleAsync(item =>
                item.Id == link.Id && item.OwnerUserId == link.OwnerUserId, cancellationToken);
            if (tracked.ScheduleId.HasValue) return Conflict(new { error = "The playlist link already has a schedule" });
            tracked.ScheduleId = schedule.Id; tracked.UpdatedAt = now; tracked.Revision++;
            await db.SaveChangesAsync(cancellationToken);
            return Created($"/api/admin/playlist-links/schedules/{schedule.Id}", ToScheduleDto(schedule));
        });
    }

    [HttpPut("schedules/{scheduleId:guid}")]
    public async Task<IActionResult> UpdateSchedule(Guid scheduleId, [FromBody] ScheduleRequest request, CancellationToken cancellationToken)
    {
        return await Execute(async session =>
        {
            if (!request.ExpectedRevision.HasValue) return BadRequest(new { error = "ExpectedRevision is required" });
            if (!TryScheduleEnums(request, out var overlap, out var misfire, out var error)) return BadRequest(new { error });
            DurableScheduleEngine.Validate(request.CronExpression, request.TimeZoneId);
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var schedule = await db.JobSchedules.SingleOrDefaultAsync(item => item.Id == scheduleId, cancellationToken) ?? throw new KeyNotFoundException("Schedule not found.");
            if (schedule.OwnerUserId is not { } owner || schedule.JobType != DurableScheduleEngine.PlaylistSyncJobType)
                throw new KeyNotFoundException("Schedule not found.");
            EnsureSessionScope(session, owner);
            var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item =>
                item.OwnerUserId == schedule.OwnerUserId && item.ScheduleId == schedule.Id, cancellationToken);
            if (link?.ImportMode == PlaylistImportMode.OneTime)
                return Conflict(new { error = "A one-time import cannot have an update schedule." });
            if (schedule.Revision != request.ExpectedRevision) throw new DbUpdateConcurrencyException("The schedule changed before this update.");
            schedule.CronExpression = request.CronExpression.Trim(); schedule.TimeZoneId = request.TimeZoneId.Trim();
            schedule.OverlapPolicy = overlap; schedule.MisfirePolicy = misfire; schedule.Enabled = request.Enabled;
            schedule.NextRunAt = request.Enabled ? DurableScheduleEngine.GetNextOccurrence(request.CronExpression, request.TimeZoneId, clock.UtcNow) : null;
            schedule.UpdatedAt = clock.UtcNow; schedule.Revision++;
            await db.SaveChangesAsync(cancellationToken);
            return Ok(ToScheduleDto(schedule));
        });
    }

    private async Task<IActionResult> Execute(Func<AdminAuthSession, Task<IActionResult>> action)
    {
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) || value is not AdminAuthSession session)
            return Unauthorized(new { error = "Authentication required" });
        if (!session.AllstarrUserId.HasValue)
            return StatusCode(403, new { error = "The backend identity is not linked to an Allstarr user" });
        try { return await action(session); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (UnauthorizedAccessException) { return StatusCode(403, new { error = "The resource is outside the authenticated scope" }); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { error = "The resource changed before this update" }); }
        catch (PlaylistSourceEmptyException exception)
        { return Conflict(new { error = exception.Message, code = PlaylistSourceEmptyException.Code }); }
        catch (PlaylistSourceUnavailableException exception) when (exception.Error != null)
        { return DiscoveryFailure(exception.Error, exception.ProviderId ?? "unknown", null); }
        catch (ProviderPlaylistUpdateException exception)
        {
            var status = exception.Forbidden
                ? StatusCodes.Status403Forbidden
                : exception.Retryable
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status409Conflict;
            return StatusCode(status, new
            {
                error = exception.Message,
                code = exception.Code,
                retryAfterSeconds = exception.RetryAfter?.TotalSeconds
            });
        }
        catch (ArgumentException exception) { return BadRequest(new { error = exception.Message }); }
    }

    private async Task<ProtocolExecutionContext> CreateExecutionAsync(
        AdminAuthSession session, CancellationToken cancellationToken)
        => await protocolContexts.CreateAsync(
            session, HttpContext.TraceIdentifier, cancellationToken);

    private async Task<PlaylistLinkRecord> LoadScopedLink(AdminAuthSession session, Guid id, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, cancellationToken) ?? throw new KeyNotFoundException();
        EnsureSessionScope(session, link.OwnerUserId); return link;
    }

    private static void EnsureSessionScope(AdminAuthSession session, Guid ownerUserId)
    { if (!session.IsAdministrator && session.AllstarrUserId != ownerUserId) throw new UnauthorizedAccessException(); }

    private async Task<ProviderRouteCandidate<IProviderPlaylistCapability>?> PlanPublicPlaylistSourceAsync(
        string providerId, string operationId, CancellationToken cancellationToken)
    {
        var policy = new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any,
                ProviderAudioQuality.HighResolution, false), ProviderExplicitContentPolicy.Allow,
            allowFallback: false, allowSharedAccount: false, allowManagedDownloads: false, allowedProviderIds: [providerId]);
        var plan = await providerRouter.PlanAsync<IProviderPlaylistCapability>(new ProviderRouteRequest(
            ProviderCapabilityKind.Playlist, new ProviderActorContext(ProviderActorKind.PublicRead, null), policy,
            operationId, HttpContext.TraceIdentifier, clock.UtcNow.AddMinutes(2), [providerId], cancellationToken: cancellationToken, purpose: ProviderRoutePurpose.ManualSelection));
        return plan.Candidates.FirstOrDefault();
    }

    private async Task<ProviderRouteCandidate<IProviderPlaylistCapability>?> PlanPlaylistSourceAsync(
        AdminAuthSession session,
        ProviderAccountRecord account,
        string operationId,
        CancellationToken cancellationToken)
    {
        var execution = await CreateExecutionAsync(session, cancellationToken);
        var actor = execution.RequireActor();
        var providerId = account.ProviderId.Trim().ToLowerInvariant();
        var policy = new ProviderExecutionPolicy(
            new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, allowTranscode: false),
            ProviderExplicitContentPolicy.Allow,
            allowFallback: false,
            allowSharedAccount: true,
            allowManagedDownloads: false,
            allowedProviderIds: [providerId]);
        var plan = await providerRouter.PlanAsync<IProviderPlaylistCapability>(new ProviderRouteRequest(
            ProviderCapabilityKind.Playlist,
            actor,
            policy,
            operationId,
            HttpContext.TraceIdentifier,
            clock.UtcNow.AddMinutes(2),
            [providerId],
            [new ProviderRouteProviderState(providerId, requestedAccountId: account.Id, expectedAccountRevision: account.Revision)],
            cancellationToken: cancellationToken, purpose: ProviderRoutePurpose.ManualSelection));
        return plan.Candidates.FirstOrDefault();
    }

    private static object ToPlaylistSourceAccountDto(
        ProviderAccountRecord account,
        bool available,
        string? reasonCode,
        string? ownerDisplayName,
        bool administratorAccess = false) => new
        {
            id = account.Id,
            providerId = account.ProviderId,
            displayName = account.DisplayName is "Legacy .env import" or "Legacy .env import (current user)"
                ? account.ProviderId.ToLowerInvariant() switch
                {
                    "spotify" => "Spotify",
                    ProviderIds.AppleMusicKit => "Apple Music",
                    "deezer" => "Deezer",
                    "qobuz" => "Qobuz",
                    _ => account.ProviderId
                }
                : account.DisplayName,
            ownerDisplayName,
            scope = account.Scope.ToString().ToLowerInvariant(),
            accessLabel = account.Scope switch
            {
                ProviderAccountScope.Personal => "Personal account",
                _ => "Shared account"
            },
            revision = account.Revision,
            capability = "playlist",
            enabled = account.Enabled,
            available,
            reasonCode
        };

    private async Task<Guid?> CurrentPlaylistCredentialAsync(
        ProtocolExecutionContext context, Guid ownerUserId, string backendInstanceId,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var actor = context.RequireActor();
        if (actor.EffectiveUserId != ownerUserId && actor.Kind != ProviderActorKind.Administrator)
            throw new UnauthorizedAccessException();
        var subsonicProtocols = new[] { "subsonic", "navidrome", "opensubsonic" };
        return await db.SecretReferences.AsNoTracking().Where(secret =>
                secret.UserId == ownerUserId &&
                secret.Purpose == BackendCredentialScope.SubsonicPurpose && secret.RevokedAt == null &&
                db.Users.Any(user => user.Id == secret.UserId && user.Enabled &&
                    subsonicProtocols.Contains(user.BackendType) && user.BackendInstanceId == backendInstanceId &&
                    (ownerUserId != actor.EffectiveUserId ||
                     user.BackendPrincipalId == context.VerifiedBackendPrincipalId)))
            .OrderByDescending(item => item.UpdatedAt).Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<bool> CredentialReferenceAllowed(
        ProtocolExecutionContext context, string protocol, string backendInstanceId,
        Guid ownerUserId, Guid? id, CancellationToken cancellationToken)
    {
        if (!id.HasValue) return true;
        if (NormalizeTargetProtocol(protocol) != "subsonic") return false;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var actor = context.RequireActor();
        if (actor.EffectiveUserId != ownerUserId && actor.Kind != ProviderActorKind.Administrator)
            return false;
        var protocols = TargetProtocols(protocol);
        var userId = await db.Users.AsNoTracking().Where(item => item.Id == ownerUserId && item.Enabled &&
                protocols.Contains(item.BackendType) &&
                item.BackendInstanceId == backendInstanceId.Trim() &&
                (ownerUserId != actor.EffectiveUserId ||
                 item.BackendPrincipalId == context.VerifiedBackendPrincipalId))
            .Select(item => (Guid?)item.Id).SingleOrDefaultAsync(cancellationToken);
        return userId.HasValue && await db.SecretReferences.AsNoTracking().AnyAsync(item => item.Id == id &&
            item.RevokedAt == null && item.UserId == userId &&
            item.Purpose == BackendCredentialScope.SubsonicPurpose, cancellationToken);
    }

    private async Task<bool> TargetIdentityAllowed(
        ProtocolExecutionContext context, Guid ownerUserId, string targetProtocol,
        string backendInstanceId, CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        if (actor.EffectiveUserId != ownerUserId && actor.Kind != ProviderActorKind.Administrator)
            return false;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var protocols = TargetProtocols(targetProtocol);
        return await db.Users.AsNoTracking().AnyAsync(item => item.Id == ownerUserId && item.Enabled &&
            protocols.Contains(item.BackendType) &&
            item.BackendInstanceId == backendInstanceId.Trim() &&
            (ownerUserId != actor.EffectiveUserId ||
             item.BackendPrincipalId == context.VerifiedBackendPrincipalId), cancellationToken);
    }

    private const string TargetPlaylistRefusal =
        "Allstarr couldn't confirm that you can edit that playlist on your media server. Choose one of your own playlists, or try again.";

    // Everyone who can open the playlist sees the linked songs in it, so only somebody who may edit it can link to it.
    private async Task<bool> TargetPlaylistAllowed(ProtocolExecutionContext context, string targetProtocol, string backendInstanceId,
        string? playlistId, Guid? credentialReferenceId, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(playlistId) || context.RequireActor().Kind == ProviderActorKind.Administrator ||
        await targetResolver.Resolve(NormalizeTargetProtocol(targetProtocol)).CanWriteAsync(
            new BackendPlaylistTargetContext(backendInstanceId, context.VerifiedBackendPrincipalId, credentialReferenceId?.ToString()),
            playlistId.Trim(), cancellationToken);

    private async Task<bool> ScheduleAllowed(
        ProtocolExecutionContext context, Guid ownerUserId, Guid? id,
        CancellationToken cancellationToken)
    {
        if (!id.HasValue) return true;
        var actor = context.RequireActor();
        if (actor.EffectiveUserId != ownerUserId && actor.Kind != ProviderActorKind.Administrator)
            return false;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.JobSchedules.AsNoTracking().AnyAsync(item => item.Id == id &&
            item.OwnerUserId == ownerUserId, cancellationToken);
    }

    private static bool IsSupportedPlaylistWorkflow(PlaylistLinkMode mode,
        PlaylistMaterializationMode materialization, PlaylistProjectionMode projection,
        bool mirrorStaleEntries, bool preserveManualEntries) =>
        materialization == PlaylistMaterializationMode.Reconcile && projection == PlaylistProjectionMode.Resolved &&
        (mode == PlaylistLinkMode.Virtual || mode == PlaylistLinkMode.Hybrid && mirrorStaleEntries && preserveManualEntries);

    private static bool TryEnums(string modeValue, string materializationValue, out PlaylistLinkMode mode, out PlaylistMaterializationMode materialization, out string? error)
    { error = null; if (!Enum.TryParse(modeValue, true, out mode) || !Enum.IsDefined(mode)) { materialization = default; error = "Mode must be virtual, materialized, or hybrid"; return false; } if (!Enum.TryParse(materializationValue, true, out materialization) || !Enum.IsDefined(materialization)) { error = "MaterializationMode must be reconcile or recreate"; return false; } return true; }
    private static bool TryProjectionMode(string value, out PlaylistProjectionMode mode, out string? error)
    { error = null; if (Enum.TryParse(value, true, out mode) && Enum.IsDefined(mode)) return true; error = "ProjectionMode must be resolved, source, or target"; return false; }
    private static bool TryPlaylistPolicies(string importValue, string retentionValue,
        out PlaylistImportMode importMode, out PlaylistTrackRetention trackRetention, out string? error)
    {
        error = null;
        if (!Enum.TryParse(importValue, true, out importMode) || !Enum.IsDefined(importMode))
        {
            trackRetention = default;
            error = "ImportMode must be oneTime or linked";
            return false;
        }
        if (!Enum.TryParse(retentionValue, true, out trackRetention) || !Enum.IsDefined(trackRetention))
        {
            error = "TrackRetention must be onDemand or keepAll";
            return false;
        }
        return true;
    }
    private static bool TryScheduleEnums(ScheduleRequest request, out ScheduleOverlapPolicy overlap, out ScheduleMisfirePolicy misfire, out string? error)
    { error = null; if (!Enum.TryParse(request.OverlapPolicy, true, out overlap) || !Enum.IsDefined(overlap)) { misfire = default; error = "OverlapPolicy must be skip or queue"; return false; } if (!Enum.TryParse(request.MisfirePolicy, true, out misfire) || !Enum.IsDefined(misfire)) { error = "MisfirePolicy must be skip or runOnce"; return false; } return true; }
    private static bool ValidTargetProtocol(string value) => value?.Trim().ToLowerInvariant() is "jellyfin" or "subsonic";
    private static string[] TargetProtocols(string value) => NormalizeTargetProtocol(value) switch
    {
        "jellyfin" => ["jellyfin"],
        "subsonic" => ["subsonic", "navidrome", "opensubsonic"],
        _ => []
    };
    private static string NormalizeTargetProtocol(string value) => value.Trim().ToLowerInvariant() switch
    {
        "jellyfin" => "jellyfin",
        "subsonic" or "navidrome" or "opensubsonic" => "subsonic",
        _ => throw new UnauthorizedAccessException("Unsupported media target protocol")
    };
    private static PlaylistDiscoveryPageCacheEntry ToDiscoveryCacheEntry(
        ProviderPage<ProviderPlaylistSummary> page) => new(
        page.Items.Select(value => new PlaylistDiscoveryItemCacheEntry(
            value.Id.Value,
            value.Id.ProviderId,
            value.Id.Catalog,
            value.Name,
            value.Description,
            value.Owner.DisplayName ?? value.Owner.ProviderUserId,
            value.TrackCount,
            value.SourceRevision,
            value.SourceETag,
            value.Artwork != null,
            value.Artwork?.ResourceId?.ProviderId,
            value.Artwork?.ResourceId?.Value,
            value.Artwork?.Revision)).ToArray(),
        page.NextCursor,
        page.IsPartial,
        page.SnapshotVersion);

    private static object ToPlaylistSummaryDto(PlaylistDiscoveryItemCacheEntry value, Guid? accountId) => new
    {
        id = value.Id,
        providerId = value.ProviderId,
        catalog = value.Catalog,
        name = PlaylistVirtualizationService.DisplayName(value.ProviderId, value.Name),
        description = value.Description,
        owner = value.Owner,
        trackCount = value.TrackCount,
        sourceRevision = value.SourceRevision,
        sourceETag = value.SourceETag,
        artworkUrl = !value.HasArtwork
            ? null
            : SourceArtworkUrl(accountId, value.ProviderId, value.Id) + $"?revision={Uri.EscapeDataString(value.ArtworkRevision ?? value.SourceRevision)}",
        artworkReference = value.ArtworkResourceId == null ? null : new
        {
            providerId = value.ArtworkProviderId,
            id = value.ArtworkResourceId,
            revision = value.ArtworkRevision
        }
    };
    private static string Required(string? value, string name) => !string.IsNullOrWhiteSpace(value) ? value.Trim() : throw new ArgumentException($"{name} is required");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static int DecodeOffsetCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return 0;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return int.TryParse(text, out var offset) && offset is >= 0 and <= 1_000_000
                ? offset
                : throw new ArgumentException("The playlist cursor is invalid.");
        }
        catch (FormatException)
        {
            throw new ArgumentException("The playlist cursor is invalid.");
        }
    }
    private static string EncodeOffsetCursor(int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    private static string SourceArtworkUrl(Guid? accountId, string providerId, string playlistId) => accountId.HasValue
        ? $"/api/admin/playlist-sources/{accountId}/playlists/{Uri.EscapeDataString(playlistId)}/artwork"
        : $"/api/admin/playlist-sources/public/{Uri.EscapeDataString(providerId)}/playlists/{Uri.EscapeDataString(playlistId)}/artwork";

    private static object ToDto(PlaylistLinkRecord value, Guid? initialJobId = null, int? retentionQueued = null, int skippedItemCount = 0, bool restoredToApps = false) => new { id = value.Id, enabled = value.Enabled, providerAccountId = value.ProviderAccountId, sourceProviderId = value.SourceProviderId, sourcePlaylistId = value.SourcePlaylistId, followNewest = value.SourceProviderId == "listenbrainz" && value.SourcePlaylistId.StartsWith("createdfor:", StringComparison.Ordinal), targetProtocol = value.TargetProtocol, targetBackendInstanceId = value.TargetBackendInstanceId, mode = value.Mode.ToString().ToLowerInvariant(), projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(), materializationMode = value.MaterializationMode.ToString().ToLowerInvariant(), importMode = LowerCamel(value.ImportMode.ToString()), trackRetention = LowerCamel(value.TrackRetention.ToString()), scheduleId = value.ScheduleId, targetPlaylistId = value.TargetPlaylistId, targetCredentialReferenceId = value.TargetCredentialReferenceId, mirrorStaleEntries = value.MirrorStaleEntries, preserveManualEntries = value.PreserveManualEntries, syncName = value.SyncName, syncDescription = value.SyncDescription, syncArtwork = value.SyncArtwork, ruleVersion = value.RuleVersion, policyVersion = value.PolicyVersion, revision = value.Revision, virtualPlaylistId = PlaylistVirtualizationService.CreateProtocolId(value.Id), initialJobId, retentionQueued, skippedItemCount, restoredToApps };
    private static string MixArtworkUrl(Guid id, int generation) => $"/api/admin/mixes/{id}/cover?v={generation}";

    private object ToListDto(PlaylistLinkRecord value, DurablePlaylistSummary? summary, bool inApps, bool ownCopy, string? kind = null, PlaylistFirstSyncStatus? firstSync = null) => new
    {
        id = value.Id,
        enabled = value.Enabled,
        playlistKind = PlaylistSourceKinds.Label(kind).ToLowerInvariant(),
        countsTowardLibrary = PlaylistSourceKinds.CountsTowardLibrary(value.CountsTowardLibrary, kind),
        inApps,
        canRemoveFromApps = ownCopy && inApps && PlaylistAppRemoval.CanRemove(value),
        name = PlaylistVirtualizationService.DisplayName(value.SourceProviderId, summary?.Name ?? firstSync?.Name ?? "Playlist"),
        description = summary?.Description,
        artworkUrl = PersonalMixService.IsExternalLink(value) ? MixArtworkUrl(value.Id, summary?.SnapshotVersion ?? 0) :
            summary?.ArtworkReferenceKey == null ? null :
            SourceArtworkUrl(value.ProviderAccountId, value.SourceProviderId, value.SourcePlaylistId),
        providerAccountId = value.ProviderAccountId,
        sourceProviderId = value.SourceProviderId,
        sourcePlaylistId = value.SourcePlaylistId,
        followNewest = value.SourceProviderId == "listenbrainz" && value.SourcePlaylistId.StartsWith("createdfor:", StringComparison.Ordinal),
        sourceUpdateAvailable = value.ProviderAccountId.HasValue && value.ImportMode == PlaylistImportMode.Linked && value.TargetPlaylistId != null && providerUpdates.CanReplaceSource(value.SourceProviderId),
        targetProtocol = value.TargetProtocol,
        targetBackendInstanceId = value.TargetBackendInstanceId,
        mode = value.Mode.ToString().ToLowerInvariant(),
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        materializationMode = value.MaterializationMode.ToString().ToLowerInvariant(),
        importMode = LowerCamel(value.ImportMode.ToString()),
        trackRetention = LowerCamel(value.TrackRetention.ToString()),
        scheduleId = value.ScheduleId,
        targetPlaylistId = value.TargetPlaylistId,
        targetCredentialReferenceId = value.TargetCredentialReferenceId,
        mirrorStaleEntries = value.MirrorStaleEntries,
        preserveManualEntries = value.PreserveManualEntries,
        syncName = value.SyncName,
        syncDescription = value.SyncDescription,
        syncArtwork = value.SyncArtwork,
        ruleVersion = value.RuleVersion,
        policyVersion = value.PolicyVersion,
        revision = value.Revision,
        lastRunAt = summary?.CompletedAt,
        lastRunState = summary?.SyncState?.ToString().ToLowerInvariant(),
        lastRunCode = summary?.SyncFailureCode,
        materializationVerification = summary?.VerificationCode == null ? null : new
        {
            code = summary.VerificationCode,
            plannedTrackCount = summary.PlannedTargetTrackCount,
            plannedDurationMs = summary.PlannedTargetDurationMilliseconds,
            reportedTrackCount = summary.VerifiedTargetTrackCount,
            reportedDurationMs = summary.VerifiedTargetDurationMilliseconds,
            verifiedAt = summary.VerifiedAt
        },
        trackCount = summary?.Counts.Total ?? 0,
        matchedCount = summary?.Counts.Matched ?? 0,
        unmatchedCount = summary?.Counts.Missing ?? 0,
        playableCount = summary?.Counts.Playable ?? 0,
        materializedCount = summary?.MaterializedCount ?? 0,
        routeCoverage = summary?.Counts.RouteCounts.Select(item => new
        {
            providerId = item.Key,
            count = item.Value
        }).ToArray() ?? [],
        metrics = new
        {
            total = summary?.Counts.Total ?? 0,
            matched = summary?.Counts.Matched ?? 0,
            unresolved = summary?.Counts.Missing ?? 0,
            review = summary?.Counts.Review ?? 0,
            rejected = summary?.Counts.Rejected ?? 0,
            playable = summary?.Counts.Playable ?? 0,
            materialized = summary?.MaterializedCount ?? 0,
            snapshotId = summary?.SnapshotId,
            snapshotVersion = summary?.SnapshotVersion,
            runId = summary?.RunId,
            generation = summary?.Generation
        },
        virtualPlaylistId = PlaylistVirtualizationService.CreateProtocolId(value.Id),
        // Set only while no snapshot is published; the counts above are then unknown, not zero.
        firstSync = ToFirstSyncDto(summary == null ? firstSync : null)
    };
    private static object? ToFirstSyncDto(PlaylistFirstSyncStatus? value) => value == null ? null : new
    {
        state = value.State,
        scheduledAt = value.ScheduledAt,
        startedAt = value.StartedAt,
        failureCode = value.FailureCode,
        failedAt = value.FailedAt
    };
    private static object ToFirstSyncDetailsDto(PlaylistLinkRecord link, PlaylistFirstSyncStatus firstSync, JobScheduleRecord? schedule) => new
    {
        id = link.Id,
        snapshotId = (Guid?)null,
        snapshotVersion = (int?)null,
        latestSourceSnapshotVersion = (int?)null,
        hasNewerSourceGeneration = false,
        name = PlaylistVirtualizationService.DisplayName(link.SourceProviderId, firstSync.Name ?? "Playlist"),
        sourceProviderId = link.SourceProviderId,
        projectionMode = link.ProjectionMode.ToString().ToLowerInvariant(),
        targetProtocol = link.TargetProtocol,
        targetPlaylistId = link.TargetPlaylistId,
        artworkUrl = PersonalMixService.IsExternalLink(link) ? MixArtworkUrl(link.Id, 0) : null,
        retrievedAt = (DateTimeOffset?)null,
        lastRematchedAt = (DateTimeOffset?)null,
        completedAt = (DateTimeOffset?)null,
        syncState = (string?)null,
        lastRunCode = (string?)null,
        trackCount = (int?)null,
        localCount = (int?)null,
        externalCount = (int?)null,
        unresolvedCount = (int?)null,
        matchedCount = (int?)null,
        reviewCount = (int?)null,
        rejectedCount = (int?)null,
        playableCount = (int?)null,
        routeCoverage = Array.Empty<object>(),
        durationMs = (long?)null,
        unknownDurationCount = (int?)null,
        reconciliation = (object?)null,
        schedule = schedule == null ? null : ToScheduleDto(schedule),
        materializationVerification = (object?)null,
        clientProjection = (object?)null,
        tracks = Array.Empty<object>(),
        firstSync = ToFirstSyncDto(firstSync)
    };
    private static object ToProjectionDto(DurablePlaylistProjection value, JobScheduleRecord? schedule = null, VirtualPlaylistReadModel? clientProjection = null, IReadOnlyDictionary<int, PersistedPlaylistPreviewEntry>? previewByPosition = null, string? mixArtworkUrl = null) => new
    {
        id = value.LinkId,
        snapshotId = value.SnapshotId,
        snapshotVersion = value.SnapshotVersion,
        latestSourceSnapshotVersion = value.LatestSourceSnapshotVersion,
        hasNewerSourceGeneration = value.HasNewerSourceGeneration,
        name = PlaylistVirtualizationService.DisplayName(value.SourceProviderId, value.Name),
        sourceProviderId = value.SourceProviderId,
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        targetProtocol = value.TargetProtocol,
        targetPlaylistId = value.TargetPlaylistId,
        artworkUrl = mixArtworkUrl ?? (value.ArtworkReferenceKey == null ? null :
            SourceArtworkUrl(value.ProviderAccountId, value.SourceProviderId, value.SourcePlaylistId)),
        retrievedAt = value.RetrievedAt,
        lastRematchedAt = value.LastMatchedAt,
        completedAt = value.CompletedAt,
        syncState = value.SyncState?.ToString().ToLowerInvariant(),
        lastRunCode = value.SyncFailureCode,
        trackCount = value.TotalCount,
        localCount = value.LocalCount,
        externalCount = value.ExternalCount,
        unresolvedCount = value.MissingCount,
        matchedCount = value.MatchedCount,
        reviewCount = value.ReviewCount,
        rejectedCount = value.RejectedCount,
        playableCount = value.PlayableCount,
        routeCoverage = value.RouteCounts.Select(item => new
        {
            providerId = item.Key,
            count = item.Value
        }),
        durationMs = value.DurationMilliseconds,
        unknownDurationCount = value.UnknownDurationCount,
        reconciliation = value.Reconciliation == null ? null : new
        {
            providerAdvertisedRows = value.Reconciliation.ProviderAdvertisedRows,
            rawRows = value.Reconciliation.RawRows,
            mappedRows = value.Reconciliation.MappedRows,
            persistedSourceRows = value.Reconciliation.PersistedSourceRows,
            publishedRows = value.Reconciliation.PublishedRows,
            accepted = value.Reconciliation.Accepted,
            tentative = value.Reconciliation.Tentative,
            rejected = value.Reconciliation.Rejected,
            unresolved = value.Reconciliation.Unresolved,
            playableRoutes = value.Reconciliation.PlayableRoutes,
            materializedTargetRows = value.Reconciliation.MaterializedTargetRows,
            protocolVisibleRows = value.Reconciliation.ProtocolVisibleRows,
            addedPositions = value.Reconciliation.AddedPositions,
            removedPositions = value.Reconciliation.RemovedPositions,
            movedPositions = value.Reconciliation.MovedPositions,
            duplicatedPositions = value.Reconciliation.DuplicatedPositions,
            changedPositions = value.Reconciliation.ChangedPositions
        },
        schedule = schedule == null ? null : ToScheduleDto(schedule),
        materializationVerification = value.VerificationCode == null ? null : new
        {
            code = value.VerificationCode,
            plannedTrackCount = value.PlannedTargetTrackCount,
            plannedDurationMs = value.PlannedTargetDurationMilliseconds,
            reportedTrackCount = value.VerifiedTargetTrackCount,
            reportedDurationMs = value.VerifiedTargetDurationMilliseconds,
            verifiedAt = value.VerifiedAt
        },
        clientProjection = ToClientProjectionDto(clientProjection),
        tracks = value.Entries.Select(item => new
        {
            sourcePosition = item.Position,
            position = item.Position + 1,
            externalSnapshotId = item.ExternalSnapshotId,
            title = item.Title,
            artists = item.Artists,
            album = item.Album,
            isrc = item.Isrc,
            durationMs = item.DurationMilliseconds,
            durationProvenance = item.DurationProvenance,
            durationRetrievedAt = item.DurationRetrievedAt,
            artworkUrl = item.BackendItemId != null
                ? $"/api/admin/downloads/artwork/{Uri.EscapeDataString(item.BackendItemId)}"
                : item.RouteKind == "external" && item.RouteProviderId != null
                    ? $"/api/admin/downloads/artwork/{Uri.EscapeDataString($"ext-{item.RouteProviderId}-song-{item.ExternalId}")}"
                    : null,
            backendItemId = item.BackendItemId,
            routeKind = item.RouteKind,
            routeProviderId = item.RouteProviderId,
            matchState = item.MatchState?.ToString().ToLowerInvariant(),
            targetEligible = previewByPosition?.GetValueOrDefault(item.Position)?.TargetEligible ?? false,
            outcomeCode = previewByPosition?.GetValueOrDefault(item.Position)?.OutcomeCode,
            targetStatus = previewByPosition?.GetValueOrDefault(item.Position)?.Status.ToString().ToLowerInvariant(),
            providerRoutes = item.ProviderRoutes.Select(route => new
            {
                providerId = route.ProviderId,
                externalId = route.ExternalId,
                pinned = route.IsManual
            })
        }),
        firstSync = (object?)null
    };
    internal static object? ToClientProjectionDto(VirtualPlaylistReadModel? value) => value == null ? null : new
    {
        protocolId = value.ProtocolId,
        projectionMode = value.ProjectionMode.ToString().ToLowerInvariant(),
        trackCount = value.Tracks.Count,
        tracks = value.Tracks.Select((track, index) => new
        {
            position = index + 1,
            sourcePosition = track.SourcePosition,
            itemId = track.BackendItemId,
            playlistEntryId = track.NativePlaylistEntryId,
            title = track.SourceMetadata?.Title ?? track.Title,
            artists = track.SourceMetadata?.Artists ?? [track.Artist],
            album = track.SourceMetadata?.Album ?? track.Album,
            durationMs = track.SourceMetadata?.DurationMilliseconds ?? track.DurationMilliseconds,
            routeKind = track.RouteKind.ToString().ToLowerInvariant(),
            routeProviderId = track.RouteProviderId
        })
    };
    private sealed record PlaylistDiscoveryPageCacheEntry(
        IReadOnlyList<PlaylistDiscoveryItemCacheEntry> Items,
        string? NextCursor,
        bool IsPartial,
        string? SnapshotVersion);
    private sealed record PlaylistDiscoveryItemCacheEntry(
        string Id,
        string ProviderId,
        string? Catalog,
        string Name,
        string? Description,
        string Owner,
        int? TrackCount,
        string SourceRevision,
        string? SourceETag,
        bool HasArtwork,
        string? ArtworkProviderId,
        string? ArtworkResourceId,
        string? ArtworkRevision);
    private static object ToScheduleDto(JobScheduleRecord value) => new { id = value.Id, cronExpression = value.CronExpression, timeZoneId = value.TimeZoneId, overlapPolicy = value.OverlapPolicy.ToString().ToLowerInvariant(), misfirePolicy = LowerCamel(value.MisfirePolicy.ToString()), enabled = value.Enabled, nextRunAt = value.NextRunAt, revision = value.Revision };
    private static object ToPreviewDto(PlaylistPreview value) => new
    {
        linkId = value.LinkId,
        snapshotId = value.SnapshotId,
        sourceRevision = value.SourceRevision,
        name = value.Name,
        description = value.Description,
        artworkReferenceKey = value.ArtworkReferenceKey,
        target = new
        {
            protocol = value.TargetProtocol,
            backendInstanceId = value.TargetBackendInstanceId
        },
        entries = value.Entries.Select(item => new
        {
            sourceEntryId = item.SourceEntryId,
            sourceTrackReference = item.SourceTrackReference,
            sourcePosition = item.Position,
            position = item.Position + 1,
            externalSnapshotId = item.ExternalSnapshotId,
            state = item.State.ToString().ToLowerInvariant(),
            libraryTrackId = item.LibraryTrackId,
            @override = item.Override?.ToString().ToLowerInvariant(),
            sourceIdentity = item.SourceIdentity == null ? null : new
            {
                providerId = item.SourceIdentity.ProviderId,
                providerAccountId = item.SourceIdentity.ProviderAccountId,
                externalIdHash = item.SourceIdentity.ExternalIdHash,
                externalId = item.SourceIdentity.ExternalId,
                sourceRevision = item.SourceIdentity.SourceRevision,
                snapshotVersion = item.SourceIdentity.SnapshotVersion
            },
            sourceMetadata = item.SourceMetadata == null ? null : new
            {
                title = item.SourceMetadata.Title,
                artists = item.SourceMetadata.Artists ?? [],
                album = item.SourceMetadata.Album,
                durationMilliseconds = item.SourceMetadata.DurationMilliseconds,
                durationProvenance = item.SourceMetadata.DurationProvenance,
                isrc = item.SourceMetadata.Isrc,
                isExplicit = item.SourceMetadata.IsExplicit,
                artworkUrl = item.SourceMetadata.ArtworkUrl ?? (item.SourceIdentity?.ProviderId is { } provider
                    ? ProviderArtworkFallback.CoverPath(provider) : null),
                canonicalRecordingId = item.SourceMetadata.CanonicalRecordingId,
                musicBrainzRecordingId = item.SourceMetadata.MusicBrainzRecordingId
            },
            resolvedRoute = item.ResolvedRoute == null ? null : new
            {
                kind = item.ResolvedRoute.Kind.ToString().ToLowerInvariant(),
                providerId = item.ResolvedRoute.ProviderId,
                externalId = item.ResolvedRoute.ExternalId,
                libraryTrackId = item.ResolvedRoute.LibraryTrackId,
                backendItemId = item.ResolvedRoute.BackendItemId,
                backendInstanceId = item.ResolvedRoute.BackendInstanceId,
                protocol = item.ResolvedRoute.Protocol,
                backendLibraryId = item.ResolvedRoute.BackendLibraryId,
                canonicalRecordingId = item.ResolvedRoute.CanonicalRecordingId
            },
            targetEligible = item.TargetEligible,
            outcomeCode = item.OutcomeCode,
            status = item.Status.ToString().ToLowerInvariant(),
            targetPosition = item.TargetPosition,
            duplicateOfSourceEntryId = item.DuplicateOfSourceEntryId
        })
    };
    private static object ToRematchPreviewDto(PlaylistRematchPreview value) => new
    {
        value.ConfirmationId,
        value.PlaylistCount,
        value.LibraryCount,
        value.TotalRows,
        value.LocalRows,
        value.ExactProviderRows,
        value.GenericExternalRows,
        value.UnresolvedRows,
        value.ConfirmedManualRows,
        value.StaleRevisionRows,
        value.ConflictingRows,
        value.RowsToRematch,
        value.UniqueTracksToRematch,
        value.CanApply
    };
    private static string LowerCamel(string value) => char.ToLowerInvariant(value[0]) + value[1..];
}

public sealed record CreatePlaylistLinkRequest(Guid? ProviderAccountId, string SourceProviderId, string SourcePlaylistId,
    string TargetProtocol, string TargetBackendInstanceId, string Mode, string MaterializationMode,
    Guid? ScheduleId = null, string? TargetPlaylistId = null, Guid? TargetCredentialReferenceId = null,
    bool MirrorStaleEntries = true, bool PreserveManualEntries = true, bool SyncName = true,
    bool SyncDescription = true, bool SyncArtwork = true, string ProjectionMode = "resolved",
    string ImportMode = "linked", string TrackRetention = "onDemand", bool FollowNewest = false, string? Name = null);
public sealed record UpdatePlaylistLinkRequest(long ExpectedRevision, string Mode, string MaterializationMode,
    Guid? ScheduleId, string? TargetPlaylistId, Guid? TargetCredentialReferenceId, bool MirrorStaleEntries,
    bool PreserveManualEntries, bool SyncName, bool SyncDescription, bool SyncArtwork,
    string? RuleVersion = null, string? PolicyVersion = null, string? ProjectionMode = null,
    string? ImportMode = null, string? TrackRetention = null);
public sealed record DeletePlaylistLinkRequest(long ExpectedRevision);
public sealed record SetPlaylistLinkStateRequest(long ExpectedRevision, bool Enabled);
public sealed record SetPlaylistLinkLibraryRequest(long ExpectedRevision, bool CountsTowardLibrary);
public sealed record RunPlaylistLinkRequest(long? Generation = null, Guid? SnapshotId = null);
public sealed record ApplyProviderPlaylistUpdateRequest(long ExpectedRevision, string ConfirmationId);
public sealed record ApplyPlaylistRematchRequest(string ConfirmationId, Guid? PlaylistLinkId = null);
public sealed record SetMatchOverrideRequest(string Decision, Guid? LibraryTrackId, string Reason, ManualAuthorityRevision? ExpectedAuthority = null);
public sealed record ClearMatchOverrideRequest(long ExpectedRevision);
public sealed record ScheduleRequest(string CronExpression, string TimeZoneId, string OverlapPolicy,
    string MisfirePolicy, bool Enabled = true, long? ExpectedRevision = null);
