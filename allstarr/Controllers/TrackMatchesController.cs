using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Filters;
using allstarr.Models.Domain;
using allstarr.Services.Admin;
using allstarr.Services.Spotify;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

/// <summary>
/// Provider-neutral review projection over durable match decisions.
/// The legacy Spotify mapping endpoints are compatibility-only and are not consulted here.
/// </summary>
[ApiController]
[Route("api/admin/track-matches")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class TrackMatchesController(
    ITrackMatchRepository trackMatchCommands,
    IProtocolProviderGateway providerGateway,
    AdminProtocolExecutionContextFactory protocolContexts,
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IHttpClientFactory httpClients,
    IMediaAssetResolver mediaAssets,
    TrackMatchDecisionEngine matcher,
    TrackRematchAllService bulkRematches,
    IEffectiveProviderPolicyResolver? effectivePolicies = null,
    IApplicationCache? applicationCache = null,
    RecordingOdesliEnrichmentQueue? enrichment = null,
    ILogger<TrackMatchesController>? logger = null,
    TrackMatchReviewMemo? reviewMemo = null,
    IBackendLibraryAccessResolver? libraryAccess = null,
    IProviderRegistry? providerRegistry = null) : ControllerBase
{
    public sealed record ResolveTrackMatchRequest(
        string TargetType,
        Guid? LibraryTrackId = null,
        string? ExternalProvider = null,
        string? ExternalId = null,
        string? Reason = null,
        string AuthorityScope = "personal",
        ManualAuthorityRevision? ExpectedAuthority = null);

    public sealed record ApplyTrackRematchAllRequest(string ConfirmationId);

    public sealed record ManualAuthorityRequest(string Kind, long ExpectedRevision, string AuthorityScope = "personal");

    [HttpGet("{externalSnapshotId:guid}/artwork")]
    public async Task<IActionResult> SourceArtwork(
        Guid externalSnapshotId,
        CancellationToken cancellationToken)
    {
        if (!TrySession(out var session, out var error)) return error!;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var snapshot = await db.ExternalMetadataSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == externalSnapshotId &&
            (session!.IsAdministrator || item.OwnerUserId == session.AllstarrUserId),
            cancellationToken);
        if (snapshot == null) return NotFound();
        var artworkUrl = Metadata(snapshot.PayloadJson).ArtworkUrl;
        if (!snapshot.ProviderId.Equals("spotify", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(artworkUrl, UriKind.Absolute, out var artworkUri) ||
            artworkUri.Scheme != Uri.UriSchemeHttps ||
            !SpotifyPlaylistCapabilityAdapter.IsAllowedArtworkHost(artworkUri.Host))
            return NotFound();

        var asset = await mediaAssets.ResolveAsync(
            new MediaAssetIdentity(
                snapshot.OwnerUserId,
                snapshot.ProviderAccountId,
                snapshot.ProviderId,
                "track",
                snapshot.ExternalIdHash,
                snapshot.ProviderRevision,
                Width: 96),
            async token =>
            {
                var outcome = await SpotifyPlaylistCapabilityAdapter.DownloadArtworkAsync(
                    httpClients.CreateClient(SpotifyPlaylistCapabilityAdapter.HttpClientName),
                    artworkUri,
                    5 * 1024 * 1024,
                    token);
                if (!outcome.IsSuccess) return null;
                var artwork = outcome.RequireValue();
                return new MediaAssetSource(artwork.Bytes, artwork.ContentType);
            },
            5 * 1024 * 1024,
            cancellationToken);
        if (asset == null) return NotFound();
        Response.Headers.CacheControl = "private, max-age=300";
        return File(asset.Bytes, asset.ContentType);
    }

    [HttpGet("spotify/{spotifyId}")]
    public async Task<IActionResult> Detail(
        string spotifyId,
        [FromQuery] string? backendItemId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        spotifyId = spotifyId.Trim();
        if (spotifyId.Length is < 3 or > 128) return BadRequest(new { error = "Spotify track id is invalid" });
        backendItemId = string.IsNullOrWhiteSpace(backendItemId) ? null : backendItemId.Trim();
        if (backendItemId?.Length > 256) return BadRequest(new { error = "Backend item id is invalid" });

        var userId = session!.AllstarrUserId!.Value;
        var detail = await trackMatchCommands.GetDetailAsync(
            new TrackMatchActor(userId, session.IsAdministrator),
            "spotify",
            spotifyId,
            backendItemId,
            cancellationToken);
        var identities = detail.ProviderIdentities;
        var localTracks = detail.LocalTracks;
        var snapshots = detail.Snapshots;
        var decisions = detail.Decisions;
        var overrides = detail.Overrides;
        var artifacts = detail.Artifacts;

        var firstMappedAt = new DateTimeOffset?[]
        {
            identities.Count == 0 ? null : identities.Min(item => item.CreatedAt),
            decisions.Count == 0 ? null : decisions.Min(item => item.DecidedAt),
            overrides.Count == 0 ? null : overrides.Min(item => item.CreatedAt)
        }.Where(item => item.HasValue).Min();
        var lastMappedAt = new DateTimeOffset?[]
        {
            identities.Count == 0 ? null : identities.Max(item => item.UpdatedAt),
            decisions.Count == 0 ? null : decisions.Max(item => item.DecidedAt),
            overrides.Count == 0 ? null : overrides.Max(item => item.CreatedAt)
        }.Where(item => item.HasValue).Max();

        var activity = new List<object>();
        activity.AddRange(identities.Select(item => (object)new { at = item.VerifiedAt, kind = "identity", title = $"{item.ProviderId} identity verified", detail = item.VerificationMethod }));
        activity.AddRange(snapshots.Select(item => (object)new { at = item.RetrievedAt, kind = "cache", title = $"{item.ProviderId} metadata cached", detail = $"Snapshot v{item.SnapshotVersion}" }));
        activity.AddRange(decisions.Select(item => (object)new { at = item.DecidedAt, kind = "match", title = $"Match {item.State.ToString().ToLowerInvariant()}", detail = $"{item.Confidence:P0} confidence · {item.PolicyVersion}" }));
        activity.AddRange(overrides.Select(item => (object)new { at = item.CreatedAt, kind = "override", title = $"Manual {item.Decision.ToString().ToLowerInvariant()}", detail = item.Reason }));
        activity.AddRange(artifacts.Select(item => (object)new { at = item.PlacedAt ?? item.VerifiedAt, kind = "download", title = $"{item.ProviderId} audio {item.State.ToString().ToLowerInvariant()}", detail = $"{item.Length} bytes" }));

        var matchHistory = decisions.Select(item => (object)new
        {
            item.Id,
            state = item.State.ToString().ToLowerInvariant(),
            item.Confidence,
            item.Threshold,
            item.DecisionVersion,
            item.PolicyVersion,
            source = "durable matcher",
            reasons = ParseArray(item.ReasonsJson),
            warnings = ParseArray(item.WarningsJson),
            item.CorrelationId,
            item.DecidedAt
        }).ToList();
        if (backendItemId != null && localTracks.Count == 0)
        {
            matchHistory.Add(new
            {
                id = $"materialized-{backendItemId}",
                state = "accepted",
                confidence = (double?)null,
                threshold = (double?)null,
                decisionVersion = (int?)null,
                policyVersion = "materialized-playlist",
                source = "materialized Jellyfin playlist",
                reasons = new[] { "The current Jellyfin playlist contains this backend item." },
                warnings = new[] { "Durable library indexing is still pending for this item." },
                correlationId = (string?)null,
                decidedAt = (DateTimeOffset?)null
            });
        }

        var primaryLocal = localTracks.FirstOrDefault();
        var latestSnapshot = snapshots.FirstOrDefault(item => item.ProviderId == "spotify" &&
            (item.ExternalIdHash == Hash(spotifyId) || identities.Any(identity =>
                identity.Id == item.ProviderTrackIdentityId && identity.ExternalId == spotifyId))) ?? snapshots.FirstOrDefault();
        TrackMatchTarget? target = null;
        if (latestSnapshot != null)
        {
            var sourceIdentity = identities.FirstOrDefault(item => item.Id == latestSnapshot.ProviderTrackIdentityId) ??
                                 identities.FirstOrDefault(item => MatchesSourceIdentity(latestSnapshot, item));
            var manual = ManualTrackOverrides.Index(snapshots, overrides, userId)
                [latestSnapshot.Id].Effective;
            IReadOnlyList<string> playableProviders = [];
            try
            {
                var execution = await protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
                playableProviders = await providerGateway.GetPlayableProviderOrderAsync(
                    execution.RequireActor(), cancellationToken);
            }
            catch (UnauthorizedAccessException) { }
            var sourceSnapshotIds = snapshots.Where(item => item.ProviderId == latestSnapshot.ProviderId &&
                    item.ExternalIdHash == latestSnapshot.ExternalIdHash).Select(item => item.Id).ToHashSet();
            var decision = decisions.FirstOrDefault(item => sourceSnapshotIds.Contains(item.ExternalSnapshotId));
            var projection = TrackRouteProjector.Project(latestSnapshot, decision, manual,
                sourceIdentity, localTracks, identities, playableProviders,
                effectivePolicies == null ? null : await effectivePolicies.ResolveForUserAsync(userId, cancellationToken));
            target = TrackMatchTargetResolver.Create(projection, decision);
            if (target != null)
                await new TrackMatchTargetResolver(contextFactory, applicationCache, enrichment).EnrichAsync(
                    new(userId, session.IsAdministrator),
                    [new(projection.CanonicalRecordingId, latestSnapshot.OwnerUserId, target, latestSnapshot,
                        projection.PrimaryProviderRoute?.IsManual == true)], cancellationToken);
        }
        var sourceMetadata = latestSnapshot == null ? default : Metadata(latestSnapshot.PayloadJson);
        var effectiveDuration = primaryLocal?.DurationMilliseconds ?? sourceMetadata.DurationMilliseconds;
        return Ok(new
        {
            spotifyId,
            target,
            found = identities.Count > 0 || decisions.Count > 0 || localTracks.Count > 0,
            firstMappedAt,
            lastMappedAt,
            durationMilliseconds = effectiveDuration,
            durationProvenance = primaryLocal?.DurationMilliseconds.HasValue == true
                ? primaryLocal.DurationProvenance ?? primaryLocal.Protocol
                : sourceMetadata.DurationMilliseconds.HasValue ? latestSnapshot?.ProviderId : null,
            durationRetrievedAt = primaryLocal?.DurationMilliseconds.HasValue == true
                ? primaryLocal.DurationRetrievedAt ?? primaryLocal.IndexedAt
                : sourceMetadata.DurationMilliseconds.HasValue ? latestSnapshot?.RetrievedAt : null,
            metadata = new
            {
                title = primaryLocal?.Title,
                artist = primaryLocal?.Artist,
                album = primaryLocal?.Album,
                artworkUrl = primaryLocal?.CoverArtReference == null
                    ? sourceMetadata.ArtworkUrl == null || latestSnapshot == null
                        ? ProviderArtworkFallback.CoverPath(latestSnapshot?.ProviderId ?? "spotify")
                        : SourceArtworkUrl(latestSnapshot.Id)
                    : LocalArtworkUrl(primaryLocal.BackendItemId),
                sourceArtworkUrl = sourceMetadata.ArtworkUrl == null || latestSnapshot == null
                    ? ProviderArtworkFallback.CoverPath(latestSnapshot?.ProviderId ?? "spotify")
                    : SourceArtworkUrl(latestSnapshot.Id),
                candidateArtworkUrl = primaryLocal?.CoverArtReference == null
                    ? null
                    : LocalArtworkUrl(primaryLocal.BackendItemId),
                isrc = primaryLocal?.Isrc ?? primaryLocal?.FileIsrc,
                musicBrainzRecordingId = primaryLocal?.MusicBrainzRecordingId
            },
            providerIdentities = identities
                .DistinctBy(item => (AppleMusicClient.NormalizeProviderId(item.ProviderId), item.ExternalId))
                .Select(item => new
                {
                    item.Id,
                    item.CanonicalRecordingId,
                    ProviderId = AppleMusicClient.NormalizeProviderId(item.ProviderId),
                    item.ExternalId,
                    resourceKind = item.ResourceKind.ToString().ToLowerInvariant(),
                    scope = item.Scope.ToString().ToLowerInvariant(),
                    verification = item.Verification.ToString().ToLowerInvariant(),
                    item.VerificationMethod,
                    item.DecisionVersion,
                    item.CreatedAt,
                    item.VerifiedAt,
                    item.UpdatedAt
                }),
            localTracks = localTracks.Select(item => new
            {
                item.Id,
                item.CanonicalRecordingId,
                item.BackendItemId,
                item.BackendLibraryId,
                item.Title,
                item.Artist,
                item.Album,
                item.AlbumArtist,
                item.DurationMilliseconds,
                item.DurationProvenance,
                item.DurationRetrievedAt,
                Isrc = item.Isrc ?? item.FileIsrc,
                item.MusicBrainzRecordingId,
                artworkUrl = item.CoverArtReference == null ? null : LocalArtworkUrl(item.BackendItemId),
                providerIds = ParseObject(item.ProviderIdsJson),
                item.IndexedAt,
                item.SourceModifiedAt,
                item.UpdatedAt
            }),
            matchHistory,
            overrides = overrides.Select(item => new { item.Id, decision = item.Decision.ToString().ToLowerInvariant(), item.Reason, item.DecisionVersion, item.CreatedAt, item.RevokedAt }),
            cache = new
            {
                lastMetadataCachedAt = snapshots.FirstOrDefault()?.RetrievedAt,
                lastAudioCachedAt = artifacts.FirstOrDefault()?.CreatedAt,
                artifacts = artifacts.Select(item => new { item.ProviderId, state = item.State.ToString().ToLowerInvariant(), item.Length, item.CreatedAt, item.VerifiedAt, item.PlacedAt })
            },
            activity = activity.OrderByDescending(item => ActivityAt(item)).Take(100)
        });
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? backendLibraryId = null,
        [FromQuery] string? state = null,
        [FromQuery] string? search = null,
        [FromQuery] Guid? externalSnapshotId = null,
        [FromQuery] string? sort = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        if (page < 1 || pageSize is < 1 or > 200) return BadRequest(new { error = "Page and pageSize are outside the supported range" });
        if (!IsStateFilter(state)) return BadRequest(new { error = "State is not a valid match state" });
        if (sort is not (null or "" or "confidence_desc" or "confidence_asc" or "title" or "title_desc" or "plays" or "plays_desc" or
            "newest" or "playlist"))
            return BadRequest(new { error = "Sort is not supported" });

        var userId = session!.AllstarrUserId!.Value;
        ProtocolExecutionContext execution;
        try
        {
            execution = await protocolContexts.CreateAsync(session!, HttpContext.TraceIdentifier, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        }
        string? revision = null;
        async Task<string> Revision()
        {
            if (revision != null) return revision;
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            return revision = await ReviewRevisionAsync(db, cancellationToken);
        }
        var summaryKey = page == 1 && pageSize == 1 && string.IsNullOrEmpty(backendLibraryId) &&
            string.IsNullOrEmpty(state) && string.IsNullOrEmpty(search) && externalSnapshotId == null && string.IsNullOrEmpty(sort) &&
            applicationCache?.IsEnabled == true
            ? await SummaryCacheKeyAsync(session, await Revision(), cancellationToken) : null;
        if (summaryKey != null && await applicationCache!.GetStringAsync(summaryKey) is { } cached)
            return Ok(JsonSerializer.Deserialize<JsonElement>(cached));
        var started = Stopwatch.GetTimestamp();
        var (allRows, loaded, prepared, playlistSearch, playlistCount) = await ReviewRowsAsync(session, execution, backendLibraryId, search,
            externalSnapshotId, cancellationToken, Revision);
        var filteredRows = allRows.Where(row => InState(row, state, playlistSearch));
        var titles = StringComparer.InvariantCulture;
        var ordered = sort switch
        {
            "confidence_desc" => filteredRows.OrderByDescending(Sureness),
            "confidence_asc" => filteredRows.OrderBy(Sureness),
            "title" => filteredRows.OrderBy(row => row.Title(), titles),
            "title_desc" => filteredRows.OrderByDescending(row => row.Title(), titles),
            // Plays as: by the service each song plays from, as the page names it; songs with no match yet come last either way.
            "plays" => filteredRows.OrderBy(row => row.PlaysFrom == null).ThenBy(PlaysAs, titles).ThenBy(row => row.Title(), titles),
            "plays_desc" => filteredRows.OrderBy(row => row.PlaysFrom == null).ThenByDescending(PlaysAs, titles)
                .ThenBy(row => row.Title(), titles),
            "newest" => filteredRows.OrderByDescending(row => row.DecidedAt),
            "playlist" => filteredRows.OrderBy(row => row.PlaylistNames.Count == 0)
                .ThenBy(row => string.Join(", ", row.PlaylistNames), titles).ThenBy(row => row.Title(), titles),
            _ => null
        };
        // Ties keep the order songs to review come in: needing a look before no match, then least sure first.
        if (ordered != null && string.Equals(state, "needs", StringComparison.OrdinalIgnoreCase))
            ordered = ordered.ThenBy(row => row.State == TrackMatchState.Unresolved);
        if (ordered != null && sort is "title" or "title_desc" or "plays" or "plays_desc" or "newest" or "playlist")
            ordered = ordered.ThenBy(Sureness);
        var rows = (ordered ?? filteredRows).ToArray();
        var total = rows.Length;
        var pageRows = rows.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        var projected = Stopwatch.GetTimestamp();
        // Rows can be shared by several requests, so each request fills in its own copy of the targets it shows.
        var full = await FullDecisionsAsync(pageRows, cancellationToken);
        var lookups = pageRows.Select((row, index) => row.TargetLookup(full[index])).ToArray();
        await new TrackMatchTargetResolver(contextFactory, applicationCache, enrichment).EnrichAsync(
            new(userId, session.IsAdministrator), lookups.OfType<TrackMatchTargetLookup>().ToArray(), cancellationToken);
        var enriched = Stopwatch.GetTimestamp();
        var items = pageRows.Select((row, index) => row.Value(lookups[index]?.Target, full[index])).ToArray();
        logger?.LogInformation("Match review timing: records {Records} ms, sources {Sources} ms, rows {Rows} ms, targets {Targets} ms, details {Details} ms for {Count} songs",
            (int)Stopwatch.GetElapsedTime(started, loaded).TotalMilliseconds, (int)Stopwatch.GetElapsedTime(loaded, prepared).TotalMilliseconds,
            (int)Stopwatch.GetElapsedTime(prepared, projected).TotalMilliseconds, (int)Stopwatch.GetElapsedTime(projected, enriched).TotalMilliseconds,
            (int)Stopwatch.GetElapsedTime(enriched).TotalMilliseconds, allRows.Length);
        var response = new
        {
            matches = items,
            stats = new
            {
                total = allRows.Length,
                playlistCount,
                matched = allRows.Count(item => item.State is TrackMatchState.Accepted or TrackMatchState.Pinned),
                accepted = allRows.Count(item => item.State is TrackMatchState.Accepted or TrackMatchState.Pinned),
                unresolved = allRows.Count(item => item.State == TrackMatchState.Unresolved),
                suggested = allRows.Count(item => item.State == TrackMatchState.Suggested),
                review = allRows.Count(item => item.State is TrackMatchState.Suggested or TrackMatchState.Ambiguous),
                ambiguous = allRows.Count(item => item.State == TrackMatchState.Ambiguous),
                rejected = allRows.Count(item => item.State == TrackMatchState.Rejected),
                manualMatches = allRows.Count(item => item.HasManualMatch),
                manualRejections = allRows.Count(item => item.HasManualRejection),
                automatic = allRows.Count(item => IsAutomaticDecision(
                    item.State,
                    item.HasManualMatch,
                    item.HasManualRejection)),
                attention = allRows.Count(item => item.State is
                    TrackMatchState.Suggested or TrackMatchState.Ambiguous),
                // Each Matches filter counts exactly the songs it lists, so its chip, the page's breakdown and Home agree.
                filters = new
                {
                    needs = FilterCount("needs"),
                    automatic = FilterCount("automatic"),
                    manual = FilterCount("manual_matches"),
                    rejected = FilterCount("manual_rejections"),
                    all = allRows.Length
                }
            },
            pagination = new { page, pageSize, total, totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize)) }
        };
        if (summaryKey != null)
            await applicationCache!.SetStringAsync(summaryKey, JsonSerializer.Serialize(response), TimeSpan.FromSeconds(60));
        return Ok(response);

        int FilterCount(string filter) => allRows.Count(row => InState(row, filter, playlistSearch));

        // The name the page shows under Plays as: the media server for a library song, otherwise the service's own name.
        string PlaysAs(MatchRow row) => row.PlaysFrom switch
        {
            null => "",
            "local" => session!.BackendType,
            var id => ProviderContractValidation.IsProviderId(id) && providerRegistry?.TryGet(id, out var descriptor) == true
                ? descriptor!.DisplayName
                : id
        };
    }

    [HttpGet("selection")]
    public async Task<IActionResult> Selection(
        [FromQuery] string? backendLibraryId = null,
        [FromQuery] string? state = null,
        [FromQuery] string? search = null,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        if (!IsStateFilter(state)) return BadRequest(new { error = "State is not a valid match state" });
        ProtocolExecutionContext execution;
        try
        {
            execution = await protocolContexts.CreateAsync(session!, HttpContext.TraceIdentifier, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        }
        var (rows, _, _, playlistSearch, _) = await ReviewRowsAsync(session!, execution, backendLibraryId, search, null, cancellationToken);
        var selected = rows.Where(row => InState(row, state, playlistSearch)).ToArray();
        var full = await FullDecisionsAsync(selected, cancellationToken);
        return Ok(new { matches = selected.Select((row, index) => row.Selection(full[index])).ToArray() });
    }

    private sealed record ReviewRows(MatchRow[] Rows, long Loaded, long Prepared, bool PlaylistSearch, int PlaylistCount);

    private async Task<(MatchRow[] Rows, long Loaded, long Prepared, bool PlaylistSearch, int PlaylistCount)> ReviewRowsAsync(AdminAuthSession session,
        ProtocolExecutionContext execution, string? backendLibraryId, string? search, Guid? externalSnapshotId,
        CancellationToken cancellationToken, Func<Task<string>>? revision = null)
    {
        var userId = session.AllstarrUserId!.Value;
        var playableProviders = await providerGateway.GetPlayableProviderOrderAsync(execution.RequireActor(), cancellationToken);
        var providerPolicy = effectivePolicies == null ? execution.Policy :
            await effectivePolicies.ResolveForUserAsync(userId, cancellationToken);
        ReviewRows rows;
        if (reviewMemo == null || externalSnapshotId.HasValue)
            rows = await BuildReviewRowsAsync(session, backendLibraryId, search, externalSnapshotId, playableProviders, providerPolicy,
                cancellationToken);
        else
        {
            var access = libraryAccess == null ? null : await libraryAccess.ResolveUserAsync(userId, cancellationToken);
            string current;
            if (revision != null) current = await revision();
            else
            {
                await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
                current = await ReviewRevisionAsync(db, cancellationToken);
            }
            // Everything the rows depend on that the revision can't see: who asks, the filters that change which songs are
            // read, the services that can play, the listener's own preferences and which backend libraries they may open.
            var scope = string.Join('|', userId, session.IsAdministrator, session.BackendType,
                session.BackendInstanceId, session.UserId, backendLibraryId?.Trim() ?? "", search ?? "",
                string.Join(',', playableProviders), providerPolicy?.PreferenceRevision,
                access == null ? "-" : $"{access.Access.Succeeded}:{string.Join(',', access.Access.LibraryIds.Order(StringComparer.Ordinal))}");
            var key = "track-matches:rows:v1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
            var built = false;
            rows = await reviewMemo.GetAsync(key, current, () =>
            {
                built = true;
                return BuildReviewRowsAsync(session, backendLibraryId, search, null, playableProviders, providerPolicy, CancellationToken.None);
            }, cancellationToken);
            if (!built)
            {
                var now = Stopwatch.GetTimestamp();
                rows = rows with { Loaded = now, Prepared = now };
            }
        }
        return (rows.Rows, rows.Loaded, rows.Prepared, rows.PlaylistSearch, rows.PlaylistCount);
    }

    private async Task<ReviewRows> BuildReviewRowsAsync(AdminAuthSession session, string? backendLibraryId, string? search,
        Guid? externalSnapshotId, IReadOnlyList<string> playableProviders, EffectiveProviderPolicySnapshot? providerPolicy,
        CancellationToken cancellationToken)
    {
        var userId = session.AllstarrUserId!.Value;
        var (playlists, playlistCount) = await new SongPlaylistMembershipReader(contextFactory).ReadNamesAsync(userId, cancellationToken);
        var term = search?.Trim() ?? "";
        // A playlist-name query is applied to the grouped song, so an older snapshot is never pulled in as the row.
        var playlistSearch = IsPlaylistQuery(term, playlists);
        var review = await trackMatchCommands.GetReviewDataAsync(
            new TrackMatchActor(userId, session.IsAdministrator),
            backendLibraryId,
            playlistSearch ? null : search,
            externalSnapshotId,
            cancellationToken: cancellationToken,
            playlistSongKeys: playlists.Keys.ToArray(),
            includeCandidates: false);
        var loaded = Stopwatch.GetTimestamp();
        var decisions = review.LatestDecisions.ToDictionary(item => item.ExternalSnapshotId);
        var overrides = ManualTrackOverrides.Index(review.Snapshots, review.ActiveOverrides, userId);
        // Whether a rejection of a library song still applies can depend on the decision's top candidate, so those few
        // decisions are read in full before their rows are built.
        static (Guid, string) Song(ExternalMetadataSnapshotRecord item) =>
            (item.OwnerUserId, SongPlaylistMembershipReader.SongKey(item.ProviderId, item.ExternalIdHash));
        var rejectingSongs = review.Snapshots.Where(item => overrides[item.Id].All.Any(authority =>
                authority.Decision == ManualOverrideDecision.Reject && authority.LibraryTrackId.HasValue))
            .Select(Song).ToHashSet();
        var rejecting = rejectingSongs.Count == 0 ? [] : review.Snapshots.Where(item => rejectingSongs.Contains(Song(item)))
            .Select(item => decisions.GetValueOrDefault(item.Id)).OfType<TrackMatchRecord>().ToArray();
        if (rejecting.Length > 0)
        {
            var full = await DecisionsWithCandidatesAsync(rejecting.Select(item => item.Id), cancellationToken);
            foreach (var decision in rejecting)
                if (full.TryGetValue(decision.Id, out var read)) decision.CandidateResultsJson = read.CandidateResultsJson;
        }
        var library = review.LibraryTracks.ToDictionary(item => item.Id);
        var sourceIdentities = review.ProviderIdentities.ToDictionary(item => item.Id);
        var sourceIdentitiesByHash = review.ProviderIdentities
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(item => item.Verification == ProviderIdentityVerification.Pinned)
                .ThenByDescending(item => item.VerifiedAt)
                .ToArray(), StringComparer.Ordinal);
        var identities = review.ProviderIdentities
            .GroupBy(item => item.CanonicalRecordingId).ToDictionary(group => group.Key, group => group.ToArray());

        var prepared = Stopwatch.GetTimestamp();
        var rowLibrary = new RowLibrary(library);
        var playableProviderSet = playableProviders.ToHashSet(StringComparer.Ordinal);
        // Rows are independent and only read the indexes above, so a large review spreads over a few cores.
        var allRows = review.Snapshots
            .GroupBy(snapshot => new
            {
                snapshot.OwnerUserId,
                SourceIdentity = SongPlaylistMembershipReader.SongKey(snapshot.ProviderId, snapshot.ExternalIdHash)
            })
            .AsParallel().AsOrdered()
            .WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
            .WithCancellation(cancellationToken)
            .Select(group =>
            {
                var snapshot = group
                    .OrderByDescending(item => item.RetrievedAt)
                    .ThenByDescending(item => item.SnapshotVersion)
                    .First();
                var decision = group
                    .Select(item => decisions.GetValueOrDefault(item.Id))
                    .Where(item => item != null)
                    .OrderByDescending(item => item!.DecidedAt)
                    .FirstOrDefault();
                var layers = overrides[snapshot.Id];
                var sourceIdentity = snapshot.ProviderTrackIdentityId.HasValue
                    ? sourceIdentities.GetValueOrDefault(snapshot.ProviderTrackIdentityId.Value)
                    : null;
                sourceIdentity ??= sourceIdentitiesByHash.GetValueOrDefault(snapshot.ExternalIdHash)?
                    .FirstOrDefault(item => MatchesSourceIdentity(snapshot, item));
                return Row(
                    snapshot,
                    decision,
                    layers,
                    sourceIdentity,
                    rowLibrary,
                    identities,
                    playableProviders,
                    playableProviderSet,
                    userId, session.IsAdministrator, providerPolicy, review.MediaSnapshots.GetValueOrDefault(snapshot.Id),
                    playlists.GetValueOrDefault(SongPlaylistMembershipReader.SongKey(snapshot.ProviderId, snapshot.ExternalIdHash)));
            })
            .ToArray();
        if (playlistSearch)
            allRows = allRows.Where(row => MatchesSongSearch(row, term)).ToArray();
        return new(allRows, loaded, prepared, playlistSearch, playlistCount);
    }

    // The rows keep their decisions without candidate lists; what a request shows reads its rows' decisions in full.
    private async Task<IReadOnlyDictionary<Guid, TrackMatchRecord>> DecisionsWithCandidatesAsync(IEnumerable<Guid> ids,
        CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToArray();
        if (wanted.Length == 0) return new Dictionary<Guid, TrackMatchRecord>();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.TrackMatches.AsNoTracking().Where(item => EF.Parameter(wanted).Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
    }

    private async Task<TrackMatchRecord?[]> FullDecisionsAsync(IReadOnlyList<MatchRow> rows, CancellationToken cancellationToken)
    {
        var full = await DecisionsWithCandidatesAsync(rows.Select(row => row.DecisionId).OfType<Guid>(), cancellationToken);
        return rows.Select(row => row.DecisionId is { } id ? full.GetValueOrDefault(id) : null).ToArray();
    }

    private async Task<string> SummaryCacheKeyAsync(AdminAuthSession session, string revision, CancellationToken token)
    {
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var scope = $"{db.Database.GetConnectionString()}:{session.AllstarrUserId}:{session.IsAdministrator}:{session.BackendType}:{session.BackendInstanceId}:{session.UserId}:{revision}";
        return "track-matches:summary:v1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    // Revision aggregates change with writes from every matching path, background work included, so the review rows and
    // the short-lived summary built from them are dropped. They read scalar columns without loading payloads or scoring
    // candidates (about 70 ms on a household with 40,000 song snapshots and 70,000 decisions).
    private static async Task<string> ReviewRevisionAsync(AllstarrDbContext db, CancellationToken token) =>
        await db.Database.SqlQueryRaw<string>("""
            SELECT
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("DecidedAt"), 0) FROM track_matches) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("SnapshotVersion"), 0) || ':' || COALESCE(MAX("RetrievedAt"), 0) FROM external_metadata_snapshots WHERE "ResourceKind" IN ('track', 'track-media') AND "ProviderId" != 'allstarr') || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COUNT("RevokedAt") FROM manual_track_overrides) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(MAX("UpdatedAt"), 0) || ':' ||
                    COALESCE(SUM("AcceptedDecisionVersion"), 0) FROM library_tracks) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) FROM provider_track_identities) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(SUM("Enabled"), 0) FROM provider_accounts) || ':' ||
                (SELECT COUNT(*) || ':' || COUNT("RevokedAt") || ':' || COALESCE(MAX("UpdatedAt"), 0) FROM secret_references) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) || ':' || COALESCE(SUM("Enabled"), 0) FROM playlist_links) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("SnapshotVersion"), 0) || ':' || COUNT("PublishedAt") FROM playlist_source_snapshots) || ':' ||
                (SELECT COUNT(*) FROM playlist_source_entries) || ':' ||
                (SELECT COUNT(*) || ':' || COALESCE(SUM("Revision"), 0) FROM runtime_settings) AS "Value"
            """).SingleAsync(token);

    [HttpGet("{externalSnapshotId:guid}/current")]
    [ListenerAccess]
    public async Task<IActionResult> Current(Guid externalSnapshotId, [FromQuery] string? providerId = null,
        [FromQuery] string? externalId = null, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!TrySession(out var session, out var error)) return error!;
        var userId = session!.AllstarrUserId!.Value;
        var actor = new TrackMatchActor(userId, session.IsAdministrator);
        var review = await trackMatchCommands.GetReviewDataAsync(actor, externalSnapshotId: externalSnapshotId,
            cancellationToken: cancellationToken);
        var snapshot = review.Snapshots.SingleOrDefault(item => item.Id == externalSnapshotId &&
            item.ResourceKind == "track" && (session.IsAdministrator || item.OwnerUserId == userId));
        if (snapshot == null) return NotFound();

        ProtocolExecutionContext execution;
        try
        {
            execution = await protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        }
        async Task DescribeAsync(TrackMatchTarget target)
        {
            try
            {
                var song = await providerGateway.GetExactSongAsync(execution with { IsReadOnly = true }, target.ProviderId, target.ExternalId);
                cancellationToken.ThrowIfCancellationRequested();
                if (song?.ExternalId == target.ExternalId &&
                    AppleMusicClient.NormalizeProviderId(song.ExternalProvider ?? "") == target.ProviderId)
                {
                    target.Title = CurrentFact(song.Title) ?? target.Title;
                    target.Artist = CurrentFact(song.Artist) ?? CurrentFact(string.Join(", ", song.Artists)) ?? target.Artist;
                    target.Album = CurrentFact(song.Album) ?? target.Album;
                    target.Isrc = CurrentFact(song.Isrc) ?? target.Isrc;
                    target.DurationMilliseconds = song.PreciseDuration is { } duration && duration > TimeSpan.Zero
                        ? (long)Math.Round(duration.TotalMilliseconds)
                        : song.Duration is > 0 ? (long)song.Duration.Value * 1000 : target.DurationMilliseconds;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger?.LogDebug(exception, "Current match metadata was unavailable for {ProviderId}", target.ProviderId);
            }
        }
        var playableProviders = await providerGateway.GetPlayableProviderOrderAsync(execution.RequireActor(), cancellationToken);
        var providerPolicy = effectivePolicies == null ? execution.Policy :
            await effectivePolicies.ResolveForUserAsync(userId, cancellationToken);
        var decision = review.LatestDecisions.FirstOrDefault(item => item.ExternalSnapshotId == snapshot.Id);
        var sourceIdentity = review.ProviderIdentities.FirstOrDefault(item => item.Id == snapshot.ProviderTrackIdentityId) ??
            review.ProviderIdentities.Where(item => MatchesSourceIdentity(snapshot, item))
                .OrderByDescending(item => item.Verification == ProviderIdentityVerification.Pinned)
                .ThenByDescending(item => item.VerifiedAt).FirstOrDefault();
        var row = Row(snapshot, decision, ManualTrackOverrides.Index(review.Snapshots, review.ActiveOverrides, userId)[snapshot.Id],
            sourceIdentity, new(review.LibraryTracks.ToDictionary(item => item.Id)),
            review.ProviderIdentities.GroupBy(item => item.CanonicalRecordingId).ToDictionary(group => group.Key, group => group.ToArray()),
            playableProviders, playableProviders.ToHashSet(StringComparer.Ordinal), userId, session.IsAdministrator, providerPolicy);
        if (row.State is not (TrackMatchState.Accepted or TrackMatchState.Pinned))
        {
            // A song still under review plays through one of its own service copies; the review names which one it shows.
            var copy = providerId == null || externalId == null || row.State == TrackMatchState.Rejected ? null
                : review.ProviderIdentities.FirstOrDefault(item =>
                    AppleMusicClient.NormalizeProviderId(item.ProviderId) == AppleMusicClient.NormalizeProviderId(providerId) &&
                    item.ExternalId == externalId &&
                    item.CanonicalRecordingId == (decision?.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId));
            if (copy == null) return Ok(new { externalSnapshotId, target = (object?)null });
            var described = new TrackMatchTarget(copy.ProviderId, copy.ExternalId);
            await DescribeAsync(described);
            return Ok(new
            {
                externalSnapshotId,
                target = new
                {
                    providerId = described.ProviderId,
                    externalId = described.ExternalId,
                    isLocal = false,
                    libraryTrackId = (Guid?)null,
                    backendItemId = (string?)null,
                    title = described.Title,
                    artist = described.Artist,
                    album = described.Album,
                    durationMilliseconds = described.DurationMilliseconds,
                    isrc = described.Isrc,
                    artworkUrl = described.ArtworkUrl
                }
            });
        }
        if (row.LocalTrack is { } track)
            return Ok(new
            {
                externalSnapshotId,
                target = new
                {
                    providerId = (string?)null,
                    externalId = (string?)null,
                    isLocal = true,
                    libraryTrackId = (Guid?)track.Id,
                    backendItemId = track.BackendItemId,
                    title = CurrentFact(track.Title),
                    artist = CurrentFact(track.Artist),
                    album = CurrentFact(track.Album),
                    durationMilliseconds = track.DurationMilliseconds,
                    isrc = CurrentFact(track.Isrc),
                    artworkUrl = track.CoverArtReference == null ? null : LocalArtworkUrl(track.BackendItemId)
                }
            });
        if (row.TargetLookup(null) is not { } lookup)
            return Ok(new { externalSnapshotId, target = (object?)null });

        await new TrackMatchTargetResolver(contextFactory, applicationCache).EnrichAsync(actor,
            [lookup with { SourceSnapshot = null }], cancellationToken, targetMetadataOnly: true);
        var target = lookup.Target;
        await DescribeAsync(target);
        return Ok(new
        {
            externalSnapshotId,
            target = new
            {
                providerId = target.ProviderId,
                externalId = target.ExternalId,
                isLocal = false,
                libraryTrackId = (Guid?)null,
                backendItemId = (string?)null,
                title = target.Title,
                artist = target.Artist,
                album = target.Album,
                durationMilliseconds = target.DurationMilliseconds,
                isrc = target.Isrc,
                artworkUrl = target.ArtworkUrl
            }
        });
    }

    private static string? CurrentFact(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [HttpGet("targets/local")]
    public async Task<IActionResult> SearchLocalTargets(
        [FromQuery] string query,
        [FromQuery] string? backendLibraryId = null,
        [FromQuery] Guid? externalSnapshotId = null,
        [FromQuery] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        query = query?.Trim() ?? string.Empty;
        if (query.Length < 2) return BadRequest(new { error = "Enter at least two characters" });
        limit = Math.Clamp(limit, 1, 50);

        var userId = session!.AllstarrUserId!.Value;
        var source = await ReviewSourceAsync(session!, externalSnapshotId, cancellationToken);
        var tracks = await trackMatchCommands.SearchLocalTracksAsync(
            new TrackMatchActor(userId, session.IsAdministrator),
            query,
            backendLibraryId,
            limit,
            source,
            cancellationToken);
        var effectiveMatcher = await MatchingEngineAsync(userId, cancellationToken);
        var scores = source == null
            ? []
            : effectiveMatcher.ScoreCandidates(source, tracks.Select(ToCandidate))
                .ToDictionary(item => item.LibraryTrackId);
        var values = tracks.Select(item => new
        {
            id = item.Id,
            backendItemId = item.BackendItemId,
            title = item.Title,
            artist = item.Artist,
            album = item.Album,
            durationMilliseconds = item.DurationMilliseconds,
            isrc = item.Isrc ?? item.FileIsrc,
            isExplicit = (bool?)null,
            routingPriority = 0,
            matchesSourceAlbum = MatchesSourceAlbum(source?.Album, item.Album),
            media = (object?)null,
            confidence = scores.GetValueOrDefault(item.Id)?.Confidence,
            components = scores.GetValueOrDefault(item.Id)?.Components,
            reasons = scores.GetValueOrDefault(item.Id)?.Reasons,
            warnings = scores.GetValueOrDefault(item.Id)?.Warnings,
            artworkUrl = item.CoverArtReference == null ? null : LocalArtworkUrl(item.BackendItemId)
        });
        // Without a song to compare with, the search's own order is the only one there is.
        if (source != null)
            values = values.OrderByDescending(item => item.confidence)
                .ThenByDescending(item => item.matchesSourceAlbum == true)
                .ThenBy(item => OrderKey(item.backendItemId), StringComparer.Ordinal)
                .ThenBy(item => OrderKey(item.title), StringComparer.Ordinal);
        return Ok(new { tracks = values.ToArray() });
    }

    [HttpGet("targets/provider")]
    public async Task<IActionResult> SearchProviderTargets(
        [FromQuery] string query,
        [FromQuery] Guid? externalSnapshotId = null,
        [FromQuery] int limit = 20,
        CancellationToken cancellationToken = default,
        [FromQuery] bool includeLocal = false,
        [FromQuery] string? answer = null)
    {
        if (!TrySession(out var session, out var error)) return error!;
        query = query?.Trim() ?? string.Empty;
        if (query.Length < 2) return BadRequest(new { error = "Enter at least two characters" });
        limit = Math.Clamp(limit, 1, 50);
        // Match review compares every source, so it waits for all of them. A quick pick such as starting a mix
        // takes the sources that answer first, like app search; the rest finish in the background and fill the cache.
        var answerFast = string.Equals(answer, "fast", StringComparison.OrdinalIgnoreCase);

        var userId = session!.AllstarrUserId!.Value;
        var streamingOrder = await ProviderOrderAsync(
            userId, ProviderCapabilityKind.Streaming, cancellationToken);
        var downloadOrder = await ProviderOrderAsync(
            userId, ProviderCapabilityKind.Download, cancellationToken);
        var playableProviders = streamingOrder
            .Concat(downloadOrder)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (playableProviders.Length == 0 && !includeLocal)
            return Ok(new { tracks = Array.Empty<object>(), providers = playableProviders });

        ProtocolExecutionContext execution;
        try
        {
            execution = await protocolContexts.CreateAsync(
                session!, HttpContext.TraceIdentifier, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        }
        var source = await ReviewSourceAsync(session!, externalSnapshotId, cancellationToken);
        var songs = playableProviders.Length == 0 ? [] : await SearchAsync(query);
        var missingProviders = playableProviders.Where(provider =>
            !songs.Any(song => SameProvider(provider, song.ExternalProvider!))).ToArray();
        if (missingProviders.Length > 0 && source != null && source.Title.Trim().Length >= 2 &&
            !string.IsNullOrWhiteSpace(source.Artist))
        {
            var normalizedQuery = TrackMatchReviewSearch.Normalize(query);
            var normalizedTitle = TrackMatchReviewSearch.Normalize(source.Title);
            if (normalizedQuery != normalizedTitle &&
                (normalizedQuery == TrackMatchReviewSearch.Normalize($"{source.Title} {source.Artist}") ||
                 normalizedQuery == TrackMatchReviewSearch.Normalize($"{source.Artist} {source.Title}")))
            {
                var fallback = await SearchAsync(source.Title.Trim());
                // Keep missing-source alternatives alongside the original bounded search.
                songs = songs.Concat(fallback.Where(song => missingProviders.Any(provider =>
                        SameProvider(provider, song.ExternalProvider!))))
                    .ToArray();
            }
        }
        var effectiveMatcher = await MatchingEngineAsync(userId, cancellationToken);
        IReadOnlyList<LibraryTrackRecord> localTracks = [];
        var partialSearch = false;
        if (includeLocal)
        {
            try
            {
                localTracks = await trackMatchCommands.SearchLocalTracksAsync(new TrackMatchActor(userId, session.IsAdministrator),
                    query, null, limit, source, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                partialSearch = true;
            }
        }
        var candidates = songs
            .DistinctBy(song => TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId ?? song.Id))
            .Select(song => new
            {
                Song = (Song?)song,
                LocalTrack = (LibraryTrackRecord?)null,
                Candidate = ToCandidate(song, userId)
            }).Concat(localTracks.Select(track => new
            {
                Song = (Song?)null,
                LocalTrack = (LibraryTrackRecord?)track,
                Candidate = ToCandidate(track)
            })).ToArray();
        var automaticProviders = effectivePolicies == null
            ? streamingOrder
            : (await effectivePolicies.ResolveForUserAsync(userId, cancellationToken))
                .ApplyAutomaticProviderAvailability(ProviderCapabilityKind.Streaming, streamingOrder);
        var automaticCandidates = candidates.Where(item => item.Candidate.IsLocal ||
            automaticProviders.Any(provider => SameProvider(provider, item.Song!.ExternalProvider!))).ToArray();
        var orderedScores = source == null
            ? []
            : effectiveMatcher.ScoreCandidates(source, automaticCandidates.Select(item => item.Candidate), automaticProviders)
                .Concat(effectiveMatcher.ScoreCandidates(source,
                    candidates.Except(automaticCandidates).Select(item => item.Candidate), streamingOrder))
                .ToArray();
        var scores = orderedScores.ToDictionary(item => item.LibraryTrackId);
        var automaticOrder = orderedScores.Select((score, index) => (score.LibraryTrackId, Index: index))
            .ToDictionary(item => item.LibraryTrackId, item => item.Index);
        // With no source song to score against, a quick search keeps its own best-match-first order.
        var keepSearchOrder = answerFast && source == null;
        var ranked = candidates
            .Select((item, index) => new
            {
                item.Song,
                item.LocalTrack,
                item.Candidate,
                Score = scores.GetValueOrDefault(item.Candidate.LibraryTrackId),
                AutomaticOrder = automaticOrder.GetValueOrDefault(item.Candidate.LibraryTrackId, int.MaxValue),
                SearchOrder = keepSearchOrder ? index : 0,
                RoutingPriority = item.Candidate.IsLocal ? 0 : ProviderRoutingPriority(item.Song!.ExternalProvider!, streamingOrder),
                MatchesSourceAlbum = MatchesSourceAlbum(source?.Album, item.Candidate.Album)
            })
            .OrderBy(item => item.AutomaticOrder)
            .ThenByDescending(item => item.Score?.Confidence)
            .ThenBy(item => item.SearchOrder)
            .ThenBy(item => item.RoutingPriority ?? int.MaxValue)
            .ThenByDescending(item => item.MatchesSourceAlbum == true)
            .ThenBy(item => OrderKey(item.Song?.ExternalProvider), StringComparer.Ordinal)
            .ThenBy(item => OrderKey(item.Song?.ExternalId ?? item.Song?.Id ?? item.Candidate.BackendItemId), StringComparer.Ordinal)
            .ThenBy(item => OrderKey(item.Candidate.Title), StringComparer.Ordinal)
            .ToArray();
        return Ok(new
        {
            tracks = ranked.Select(item =>
            {
                var song = item.Song;
                return new
                {
                    id = item.LocalTrack?.Id.ToString() ?? song?.ExternalId,
                    backendItemId = item.LocalTrack?.BackendItemId,
                    externalId = song?.ExternalId,
                    externalProvider = song?.ExternalProvider,
                    isBestVersion = song?.IsBestVersion == true && string.Equals(song.ExternalProvider, "artistgrid", StringComparison.OrdinalIgnoreCase),
                    title = item.Candidate.Title,
                    artist = item.Candidate.Artist,
                    album = item.Candidate.Album,
                    artworkUrl = item.LocalTrack != null
                        ? item.LocalTrack.CoverArtReference == null ? null : LocalArtworkUrl(item.LocalTrack.BackendItemId)
                        : string.IsNullOrWhiteSpace(song?.CoverArtUrl) || string.IsNullOrWhiteSpace(song.ExternalId)
                            ? null : ExternalArtworkUrl(song.ExternalProvider!, song.ExternalId!),
                    durationMilliseconds = item.Candidate.DurationMilliseconds,
                    isrc = item.Candidate.Isrc ?? item.Candidate.FileIsrc,
                    isExplicit = item.Candidate.IsExplicit,
                    routingPriority = item.RoutingPriority,
                    automaticOrder = source == null ? (int?)null : item.AutomaticOrder,
                    matchesSourceAlbum = item.MatchesSourceAlbum,
                    media = song == null ? null : ReportedMedia(song),
                    confidence = item.Score?.Confidence,
                    components = item.Score?.Components,
                    reasons = item.Score?.Reasons,
                    warnings = item.Score?.Warnings
                };
            }),
            providers = playableProviders,
            partialSearch
        });

        async Task<Song[]> SearchAsync(string searchQuery) =>
            (answerFast
                ? (await providerGateway.SearchAsync(execution, searchQuery, limit, 0, 0)).Songs
                : await providerGateway.SearchPlayableSongsAsync(execution, searchQuery, limit))
                .Where(song => !string.IsNullOrWhiteSpace(song.ExternalProvider) &&
                    playableProviders.Any(item => SameProvider(item, song.ExternalProvider)))
                .Take(limit)
                .ToArray();
    }

    [HttpPost("{externalSnapshotId:guid}/resolve")]
    public async Task<IActionResult> Resolve(
        Guid externalSnapshotId,
        [FromBody] ResolveTrackMatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        var result = await trackMatchCommands.ResolveSnapshotAsync(
            new TrackMatchActor(
                session!.AllstarrUserId!.Value,
                session.IsAdministrator),
            externalSnapshotId,
            new ResolveTrackMatchCommand(
                request.TargetType,
                request.LibraryTrackId,
                ExternalProvider: request.ExternalProvider,
                ExternalId: request.ExternalId,
                Reason: request.Reason,
                AuthorityScope: request.AuthorityScope,
                ExpectedAuthority: request.ExpectedAuthority),
            HttpContext.TraceIdentifier,
            cancellationToken);

        if (result.Succeeded) return Ok(new { success = true });
        return result.Failure switch
        {
            TrackMatchCommandFailure.Invalid => BadRequest(new { error = result.Error }),
            TrackMatchCommandFailure.NotFound => NotFound(new { error = result.Error }),
            TrackMatchCommandFailure.Forbidden => StatusCode(403, new { error = result.Error }),
            TrackMatchCommandFailure.Conflict => Conflict(new { error = result.Error }),
            _ => StatusCode(500, new { error = result.Error ?? "Failed to resolve track match" })
        };
    }

    [HttpPost("{externalSnapshotId:guid}/rematch")]
    public async Task<IActionResult> Rematch(Guid externalSnapshotId, CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        ProtocolExecutionContext execution;
        try
        {
            execution = await protocolContexts.CreateAsync(
                session!, HttpContext.TraceIdentifier, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        }
        var result = await trackMatchCommands.RematchSnapshotAsync(
            execution,
            externalSnapshotId,
            HttpContext.TraceIdentifier,
            "manual-rematch-v3",
            cancellationToken);

        if (!result.Succeeded)
        {
            return result.Failure switch
            {
                TrackMatchCommandFailure.NotFound => NotFound(new { error = result.Error }),
                TrackMatchCommandFailure.Forbidden => StatusCode(403, new { error = result.Error }),
                TrackMatchCommandFailure.Invalid => BadRequest(new { error = result.Error }),
                TrackMatchCommandFailure.Conflict => Conflict(new { error = result.Error }),
                TrackMatchCommandFailure.LocalLibraryUnavailable => StatusCode(503,
                    new { error = result.Error, code = "local_library_unavailable", retryable = true }),
                TrackMatchCommandFailure.ServicesUnavailable => StatusCode(503,
                    new { error = result.Error, code = "services_unavailable", retryable = true }),
                _ => StatusCode(500, new { error = result.Error ?? "Failed to rematch track" })
            };
        }

        return Ok(new
        {
            rematched = true,
            state = result.State,
            confidence = result.Confidence,
            candidateCount = result.CandidateCount,
            decisionVersion = result.DecisionVersion
        });
    }

    [HttpDelete("{externalSnapshotId:guid}/manual-authorities/{authorityId:guid}")]
    public async Task<IActionResult> DeleteManualAuthority(
        Guid externalSnapshotId,
        Guid authorityId,
        [FromQuery] string kind,
        [FromQuery] long? expectedRevision,
        CancellationToken cancellationToken = default,
        [FromQuery] string authorityScope = "personal")
    {
        if (!TrySession(out var session, out var error)) return error!;
        if (!TryManualAuthorityKind(kind, out var authorityKind))
            return BadRequest(new { error = "Manual authority kind is invalid" });
        if (!expectedRevision.HasValue)
            return BadRequest(new { error = "ExpectedRevision is required" });
        var result = await trackMatchCommands.ClearManualAuthorityAsync(
            new TrackMatchActor(
                session!.AllstarrUserId!.Value,
                session.IsAdministrator),
            externalSnapshotId,
            authorityKind,
            authorityId,
            expectedRevision.Value,
            HttpContext.TraceIdentifier,
            cancellationToken, authorityScope);
        return result.Succeeded
            ? NoContent()
            : MatchCommandError(result.Failure, result.Error, "Failed to delete the manual decision");
    }

    [HttpPost("{externalSnapshotId:guid}/manual-authorities/{authorityId:guid}/rematch")]
    public async Task<IActionResult> RematchManualAuthority(
        Guid externalSnapshotId,
        Guid authorityId,
        [FromBody] ManualAuthorityRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        if (!TryManualAuthorityKind(request.Kind, out var authorityKind))
            return BadRequest(new { error = "Manual authority kind is invalid" });
        ProtocolExecutionContext execution;
        try
        {
            execution = await protocolContexts.CreateAsync(
                session!, HttpContext.TraceIdentifier, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        }
        var result = await trackMatchCommands.RematchManualAuthorityAsync(
            execution,
            externalSnapshotId,
            authorityKind,
            authorityId,
            request.ExpectedRevision,
            HttpContext.TraceIdentifier,
            cancellationToken, request.AuthorityScope);
        if (!result.Succeeded)
            return MatchCommandError(result.Failure, result.Error, "Failed to rematch the manual decision");
        return Ok(new
        {
            rematched = true,
            state = result.State,
            confidence = result.Confidence,
            candidateCount = result.CandidateCount,
            decisionVersion = result.DecisionVersion
        });
    }

    [HttpGet("rematch-all/preview")]
    public async Task<IActionResult> PreviewRematchAll(CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        var scopeOwnerUserId = session!.IsAdministrator
            ? null
            : session.AllstarrUserId;
        var preview = await bulkRematches.PreviewAsync(
            new TrackMatchActor(session.AllstarrUserId!.Value, session.IsAdministrator),
            scopeOwnerUserId,
            cancellationToken);
        return Ok(new
        {
            confirmationId = preview.ConfirmationId,
            algorithmVersion = preview.AlgorithmVersion,
            totalTracks = preview.TotalTracks,
            resolvedTracks = preview.ResolvedTracks,
            reviewTracks = preview.ReviewTracks,
            unresolvedTracks = preview.UnresolvedTracks,
            protectedManualTracks = preview.ProtectedManualTracks,
            automaticDecisionsToReplace = preview.AutomaticDecisionsToReplace,
            tracksToRematch = preview.TracksToRematch,
            canApply = preview.CanApply
        });
    }

    [HttpPost("rematch-all/apply")]
    public async Task<IActionResult> ApplyRematchAll(
        [FromBody] ApplyTrackRematchAllRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        if (request?.ConfirmationId is not { Length: 64 } ||
            request.ConfirmationId.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            return BadRequest(new { error = "Review the rematch preview again before applying it." });
        var scopeOwnerUserId = session!.IsAdministrator
            ? null
            : session.AllstarrUserId;
        var preview = await bulkRematches.PreviewAsync(
            new TrackMatchActor(session.AllstarrUserId!.Value, session.IsAdministrator),
            scopeOwnerUserId,
            cancellationToken);
        if (!preview.ConfirmationId.Equals(request.ConfirmationId, StringComparison.Ordinal))
            return Conflict(new { error = "The match state changed. Review the rematch preview again." });
        if (!preview.CanApply)
            return Conflict(new { error = "No automatic track decisions are available to rematch." });
        var queued = await bulkRematches.QueueForceAsync(
            new TrackMatchActor(session.AllstarrUserId!.Value, session.IsAdministrator),
            preview,
            cancellationToken);
        return Accepted(new
        {
            jobId = queued.JobId,
            created = queued.Created,
            algorithmVersion = preview.AlgorithmVersion,
            trackCount = preview.TracksToRematch
        });
    }

    private static bool IsStateFilter(string? state) =>
        string.IsNullOrWhiteSpace(state) ||
        state.Equals("attention", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("needs", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("matched", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("history", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("automatic", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("manual_matches", StringComparison.OrdinalIgnoreCase) ||
        state.Equals("manual_rejections", StringComparison.OrdinalIgnoreCase) ||
        Enum.TryParse<TrackMatchState>(state, true, out _);

    private static bool InState(MatchRow row, string? state, bool playlistSearch = false)
    {
        // Playlist search counts automatic rejections as rejected too, not only manual ones.
        if (playlistSearch && string.Equals(state, "manual_rejections", StringComparison.OrdinalIgnoreCase))
            return row.State == TrackMatchState.Rejected || row.HasManualRejection;
        return state?.ToLowerInvariant() switch
        {
            "manual_matches" => row.HasManualMatch,
            "manual_rejections" => row.HasManualRejection,
            "automatic" => IsAutomaticDecision(row.State, row.HasManualMatch, row.HasManualRejection),
            _ => MatchesStateFilter(row.State, state)
        };
    }

    private static bool IsPlaylistQuery(string term, IReadOnlyDictionary<string, string[]> playlists) =>
        term.Length > 0 && playlists.Values.Any(names => names.Any(name => name.Contains(term, StringComparison.OrdinalIgnoreCase)));

    private static bool MatchesSongSearch(MatchRow row, string term)
    {
        var folded = SearchFold(term);
        return SearchFold(row.Title()).Contains(folded, StringComparison.Ordinal)
            || SearchFold(row.Artist).Contains(folded, StringComparison.Ordinal)
            || SearchFold(row.Album).Contains(folded, StringComparison.Ordinal)
            || SearchFold(row.ProviderId).Contains(folded, StringComparison.Ordinal)
            || row.PlaylistNames.Any(name => SearchFold(name).Contains(folded, StringComparison.Ordinal));
    }

    private static string SearchFold(string? value) =>
        (value ?? "").Trim().Replace('\u2019', '\'').ToLowerInvariant();

    private static bool MatchesStateFilter(TrackMatchState state, string? filter) =>
        string.IsNullOrWhiteSpace(filter) ||
        (filter.Equals("attention", StringComparison.OrdinalIgnoreCase) && state is
            TrackMatchState.Suggested or TrackMatchState.Ambiguous) ||
        (filter.Equals("needs", StringComparison.OrdinalIgnoreCase) && state is
            TrackMatchState.Suggested or TrackMatchState.Ambiguous or TrackMatchState.Unresolved) ||
        (filter.Equals("matched", StringComparison.OrdinalIgnoreCase) && state is TrackMatchState.Accepted or TrackMatchState.Pinned) ||
        (filter.Equals("history", StringComparison.OrdinalIgnoreCase) && state is
            TrackMatchState.Accepted or TrackMatchState.Pinned or TrackMatchState.Rejected) ||
        state.ToString().Equals(filter, StringComparison.OrdinalIgnoreCase);

    // A song accepted without a score is the very song from the playlist, so it is as sure as a match gets.
    private static double Sureness(MatchRow row) =>
        row.Confidence ?? (row.State == TrackMatchState.Accepted && !row.HasManualMatch ? 1 : -1);

    private static bool IsAutomaticDecision(
        TrackMatchState state,
        bool hasManualMatch,
        bool hasManualRejection) =>
        state == TrackMatchState.Accepted && !hasManualMatch && !hasManualRejection;

    private static bool TryManualAuthorityKind(string? value, out ManualTrackAuthorityKind kind)
    {
        kind = value?.Trim().ToLowerInvariant() switch
        {
            "local_match" => ManualTrackAuthorityKind.LocalMatch,
            "provider_match" => ManualTrackAuthorityKind.ProviderMatch,
            "rejection" => ManualTrackAuthorityKind.Rejection,
            _ => default
        };
        return value?.Trim().ToLowerInvariant() is "local_match" or "provider_match" or "rejection";
    }

    private IActionResult MatchCommandError(
        TrackMatchCommandFailure failure,
        string? message,
        string fallback) => failure switch
        {
            TrackMatchCommandFailure.Invalid => BadRequest(new { error = message ?? fallback }),
            TrackMatchCommandFailure.NotFound => NotFound(new { error = message ?? fallback }),
            TrackMatchCommandFailure.Forbidden => StatusCode(403, new { error = message ?? fallback }),
            TrackMatchCommandFailure.Conflict => Conflict(new { error = message ?? fallback }),
            _ => StatusCode(500, new { error = message ?? fallback })
        };

    private static bool MatchesSourceIdentity(
        ExternalMetadataSnapshotRecord snapshot,
        ProviderTrackIdentityRecord identity) =>
        identity.ProviderId.Equals(snapshot.ProviderId, StringComparison.OrdinalIgnoreCase) &&
        (identity.ProviderAccountId == snapshot.ProviderAccountId ||
         identity.Scope == ProviderIdentityScope.Catalog && !identity.ProviderAccountId.HasValue) &&
        identity.ResourceKind == ProviderResourceKind.Track &&
        identity.Scope is ProviderIdentityScope.Catalog or ProviderIdentityScope.Account &&
        identity.ExternalIdHash == snapshot.ExternalIdHash &&
        identity.Verification is ProviderIdentityVerification.Verified or ProviderIdentityVerification.Pinned;

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static MatchRow Row(ExternalMetadataSnapshotRecord snapshot, TrackMatchRecord? decision,
        ManualTrackOverrideLayers layers, ProviderTrackIdentityRecord? sourceIdentity,
        RowLibrary library,
        IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord[]> identities,
        IReadOnlyCollection<string> playableProviders, IReadOnlySet<string> playableProviderSet, Guid viewerUserId, bool isAdministrator,
        EffectiveProviderPolicySnapshot? providerPolicy = null,
        ExternalMetadataSnapshotRecord? mediaSnapshot = null,
        IReadOnlyList<string>? playlistNames = null)
    {
        playlistNames ??= [];
        var manual = layers.Effective;
        var routeCanonicalId = decision?.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId;
        var routeIdentities = routeCanonicalId.HasValue &&
                              identities.TryGetValue(routeCanonicalId.Value, out var canonicalIdentities)
            ? canonicalIdentities
            : [];
        var projection = TrackRouteProjector.Project(
            snapshot,
            decision,
            manual,
            sourceIdentity,
            library.Routes,
            routeIdentities,
            playableProviders, providerPolicy);
        var indexedLibraryTrackIds = library.Ids;
        var state = projection.ReviewState;
        var track = projection.LibraryTrack;
        var trackId = track?.Id;
        var canonicalId = projection.CanonicalRecordingId;
        // The target is read from the decision's candidates only for the rows a request shows, and each request gets its own.
        var route = projection.ReviewState is TrackMatchState.Accepted or TrackMatchState.Pinned ? projection.PrimaryProviderRoute : null;
        TrackMatchTargetLookup? TargetLookup(TrackMatchRecord? full) =>
            route != null && TrackMatchTargetResolver.Create(projection, full ?? decision) is { } target
            ? new(canonicalId, snapshot.OwnerUserId, target, snapshot, route.IsManual)
            : null;
        var providerIdentities = projection.ProviderIdentities
            .DistinctBy(item => (AppleMusicClient.NormalizeProviderId(item.ProviderId), item.ExternalId))
            .Select(item => new
            {
                id = item.Id,
                providerId = AppleMusicClient.NormalizeProviderId(item.ProviderId),
                externalId = item.ExternalId,
                scope = item.Scope.ToString(),
                verification = item.Verification.ToString(),
                verificationMethod = item.VerificationMethod,
                revision = item.Revision
            }).ToArray();
        var manualAuthorities = layers.All.Select(authority => new ManualAuthorityRow(
            authority.Id,
            authority.Decision == ManualOverrideDecision.Reject ? "rejection" :
                authority.TargetProviderId != null ? "provider_match" : "local_match",
            authority.Revision,
            snapshot.Id,
            authority.Reason,
            authority.CreatedAt,
            authority.Id == manual?.Id && (authority.Decision != ManualOverrideDecision.Reject ||
                TrackMatchOverridePolicy.IsEffectiveRejection(authority, decision)),
            authority.OwnerUserId.HasValue ? "personal" : "household",
            authority.OwnerUserId == viewerUserId || authority.OwnerUserId == null && isAdministrator,
            authority.TargetProviderId,
            authority.TargetExternalId)).ToList();
        var hasManualMatch = manualAuthorities.Any(item => item.Kind != "rejection");
        var hasManualRejection = manualAuthorities.Any(item => item.Kind == "rejection");
        // Only the rows on the page are shown, so only they read their full details.
        object Details(TrackMatchTarget? target, TrackMatchRecord? full)
        {
            var metadata = Metadata(snapshot.PayloadJson);
            var measured = new Song();
            if (mediaSnapshot != null)
            {
                try
                {
                    if (JsonSerializer.Deserialize<allstarr.Core.Music.TrackMediaFacts>(mediaSnapshot.PayloadJson) is { Media: not null } facts)
                        facts.Apply(measured);
                }
                catch (JsonException) { }
            }
            var measuredDuration = measured.PreciseDuration is { } duration ? (long?)Math.Round(duration.TotalMilliseconds) : null;
            var sourceDuration = measuredDuration ?? metadata.DurationMilliseconds;
            var sourceArtworkUrl = metadata.ArtworkUrl == null
                ? ProviderArtworkFallback.CoverPath(snapshot.ProviderId)
                : SourceArtworkUrl(snapshot.Id);
            var candidateArtworkUrl = track?.CoverArtReference == null
                ? null
                : LocalArtworkUrl(track.BackendItemId);
            return new
            {
                externalSnapshotId = snapshot.Id,
                providerId = snapshot.ProviderId,
                providerAccountId = snapshot.ProviderAccountId,
                state = state.ToString().ToLowerInvariant(),
                decisionSource = manualAuthorities.Count > 0
                    ? "manual_authority"
                    : decision != null
                        ? "track_match_decision"
                        : sourceIdentity != null
                            ? "canonical_provider_identity"
                            : "unresolved",
                confidence = decision?.Confidence,
                threshold = decision?.Threshold,
                decisionVersion = decision?.DecisionVersion,
                algorithmVersion = decision?.MatcherVersion,
                policyVersion = decision?.PolicyVersion,
                sourceSnapshotVersion = decision?.SourceSnapshotVersion,
                libraryIndexRevision = decision?.LibraryIndexRevision,
                canonicalRecordingId = canonicalId,
                libraryTrackId = trackId,
                overrideId = manual?.Id,
                overrideRevision = manual?.Revision,
                manualAuthorities,
                allowedAuthorityScopes = isAdministrator ? new[] { "personal", "household" } : ["personal"],
                effectiveAuthorityScope = layers.EffectiveScope,
                title = metadata.Title,
                searchQuery = metadata.Title ?? string.Empty,
                artist = metadata.Artist,
                album = metadata.Album,
                playlistNames,
                artworkUrl = metadata.ArtworkUrl == null ? candidateArtworkUrl ?? sourceArtworkUrl : sourceArtworkUrl,
                sourceArtworkUrl,
                candidateArtworkUrl,
                isrc = metadata.Isrc,
                isExplicit = metadata.IsExplicit,
                durationMilliseconds = sourceDuration,
                media = ReportedMedia(measured),
                durationProvenance = sourceDuration.HasValue
                    ? metadata.DurationProvenance ?? snapshot.ProviderId
                    : null,
                durationRetrievedAt = sourceDuration.HasValue
                    ? (DateTimeOffset?)(measuredDuration.HasValue ? mediaSnapshot!.RetrievedAt : snapshot.RetrievedAt)
                    : null,
                localTrack = track == null ? null : new
                {
                    id = track.Id,
                    backendItemId = track.BackendItemId,
                    backendLibraryId = track.BackendLibraryId,
                    title = track.Title,
                    artist = track.Artist,
                    album = track.Album,
                    durationMilliseconds = track.DurationMilliseconds,
                    durationProvenance = track.DurationProvenance,
                    durationRetrievedAt = track.DurationRetrievedAt,
                    artworkUrl = candidateArtworkUrl,
                    providerIds = ParseObject(track.ProviderIdsJson)
                },
                target,
                providerIdentities,
                candidates = TrackMatchReviewCandidates.Build(
                    snapshot, full ?? decision, projection, library.Tracks, playableProviderSet, indexedLibraryTrackIds),
                reasons = decision == null && sourceIdentity != null
                    ? ["Existing canonical provider identity is available."]
                    : ParseArray(decision?.ReasonsJson),
                warnings = ParseArray(decision?.WarningsJson),
                decidedAt = decision?.DecidedAt,
                reviewedAt = manualAuthorities.Count == 0
                    ? null
                    : (DateTimeOffset?)manualAuthorities.Max(item => item.CreatedAt)
            };
        }
        // Selecting a whole filter returns only what the bulk actions read, so thousands of songs stay small.
        object Selection(TrackMatchRecord? full)
        {
            var metadata = Metadata(snapshot.PayloadJson);
            return new
            {
                externalSnapshotId = snapshot.Id,
                providerId = snapshot.ProviderId,
                title = metadata.Title,
                artist = metadata.Artist,
                target = route == null ? null
                    : new { providerId = AppleMusicClient.NormalizeProviderId(route.ProviderId), externalId = route.ExternalId },
                localTrack = track == null ? null : new { id = track.Id, backendItemId = track.BackendItemId, title = track.Title },
                providerIdentities = providerIdentities.Select(item => new { item.providerId, item.externalId, item.scope, item.verification }),
                candidates = TrackMatchReviewCandidates.Build(
                    snapshot, full ?? decision, projection, library.Tracks, playableProviderSet, indexedLibraryTrackIds, routesOnly: true),
                manualAuthorities,
                allowedAuthorityScopes = isAdministrator ? new[] { "personal", "household" } : ["personal"]
            };
        }
        var labels = Metadata(snapshot.PayloadJson);
        return new(
            state,
            decision?.Confidence,
            hasManualMatch,
            hasManualRejection,
            Details,
            Selection,
            () => labels.Title ?? "",
            decision?.DecidedAt,
            playlistNames,
            labels.Artist ?? "",
            labels.Album ?? "",
            snapshot.ProviderId,
            TargetLookup,
            track,
            decision?.Id,
            route != null ? AppleMusicClient.NormalizeProviderId(route.ProviderId) : track != null ? "local" : null);
    }

    private static (string? Title, string? Artist, string? Album, string? ArtworkUrl, string? Isrc, long? DurationMilliseconds, bool? IsExplicit, string? DurationProvenance) Metadata(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var title = Text(root, "title") ?? Text(root, "Title") ?? Text(root, "name") ?? Text(root, "Name");
            return (
                title,
                TrackSnapshotMetadata.Artist(root),
                Text(root, "album") ?? Text(root, "Album") ?? Text(root, "albumTitle") ?? Text(root, "AlbumTitle"),
                Text(root, "artworkUrl") ?? Text(root, "ArtworkUrl") ?? Text(root, "coverUrl") ?? Text(root, "CoverUrl") ??
                    Text(root, "imageUrl") ?? Text(root, "ImageUrl") ??
                    Text(root, "artworkReference") ?? Text(root, "ArtworkReference"),
                Text(root, "isrc") ?? Text(root, "Isrc") ?? Text(root, "ISRC"),
                DurationMilliseconds(root),
                TrackSnapshotMetadata.IsExplicit(root),
                TrackSnapshotMetadata.DurationProvenance(root));
        }
        catch (JsonException) { return default; }
    }

    private async Task<ExternalTrackMatchSnapshot?> ReviewSourceAsync(
        AdminAuthSession session,
        Guid? externalSnapshotId,
        CancellationToken cancellationToken)
    {
        if (!externalSnapshotId.HasValue) return null;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var snapshot = await db.ExternalMetadataSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == externalSnapshotId.Value &&
            (session.IsAdministrator || item.OwnerUserId == session.AllstarrUserId),
            cancellationToken);
        if (snapshot == null) return null;
        var identity = snapshot.ProviderTrackIdentityId.HasValue
            ? await db.ProviderTrackIdentities.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == snapshot.ProviderTrackIdentityId.Value,
                cancellationToken)
            : null;
        var canonicalId = identity?.CanonicalRecordingId ?? await db.TrackMatches.AsNoTracking()
            .Where(item => item.OwnerUserId == snapshot.OwnerUserId &&
                           item.ExternalSnapshotId == snapshot.Id)
            .OrderByDescending(item => item.DecisionVersion)
            .Select(item => item.CanonicalRecordingId)
            .FirstOrDefaultAsync(cancellationToken);
        var metadata = Metadata(snapshot.PayloadJson);
        return new(
            snapshot.Id.ToString("N"),
            identity?.ProviderId ?? snapshot.ProviderId,
            identity?.ExternalId ?? snapshot.ExternalIdHash,
            metadata.Title ?? "Unknown",
            metadata.Artist ?? "Unknown",
            metadata.Album,
            null,
            metadata.DurationMilliseconds,
            metadata.Isrc,
            null,
            metadata.IsExplicit,
            canonicalId)
        {
            DurationProvenance = metadata.DurationProvenance
        };
    }

    private static LocalTrackMatchCandidate ToCandidate(LibraryTrackRecord item) => new(
        item.Id,
        item.OwnerUserId,
        item.BackendInstanceId,
        item.BackendLibraryId,
        item.BackendItemId,
        item.CanonicalRecordingId,
        item.Title,
        item.Artist,
        item.Album,
        item.AlbumArtist,
        item.DurationMilliseconds,
        item.Isrc,
        item.MusicBrainzRecordingId,
        null,
        null)
    { FileIsrc = item.FileIsrc };

    private static LocalTrackMatchCandidate ToCandidate(
        Song song,
        Guid ownerUserId) => new(
        TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId ?? song.Id),
        ownerUserId,
        string.Empty,
        null,
        song.ExternalId ?? song.Id,
        null,
        song.Title,
        song.Artist,
        song.Album,
        song.AlbumArtist,
        song.Duration * 1000L,
        song.Isrc,
        null,
        song.ExplicitContentLyrics switch
        {
            1 => true,
            0 or 3 => false,
            _ => null
        },
        string.IsNullOrWhiteSpace(song.ExternalProvider) ||
        string.IsNullOrWhiteSpace(song.ExternalId)
            ? null
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [song.ExternalProvider] = song.ExternalId
            },
        IsLocal: false,
        IsBestVersion: song.IsBestVersion,
        ExternalProvider: song.ExternalProvider);

    private static int? ProviderRoutingPriority(string provider, IReadOnlyList<string> streamingOrder)
    {
        var ordered = streamingOrder.Select(ExternalTrackPlaybackPolicy.Normalize)
            .Distinct(StringComparer.Ordinal).ToArray();
        var index = Array.IndexOf(ordered, ExternalTrackPlaybackPolicy.Normalize(provider));
        return index < 0 ? null : index + 1;
    }

    private static bool? MatchesSourceAlbum(string? sourceAlbum, string? candidateAlbum) =>
        TrackMatchDecisionEngine.SameAlbumEdition(sourceAlbum, candidateAlbum);

    private static string OrderKey(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;

    private static object? ReportedMedia(Song song)
    {
        var codec = MediaToken(song.Codec);
        var container = MediaToken(song.Container);
        var bitrate = song.Bitrate > 0 ? song.Bitrate : null;
        var sampleRate = song.SampleRate > 0 ? song.SampleRate : null;
        var bitDepth = codec is "mp3" or "aac" or "opus" or "vorbis"
            ? null
            : song.BitDepth > 0 ? song.BitDepth : null;
        var channels = song.Channels > 0 ? song.Channels : null;
        return codec == null && container == null && bitrate == null && sampleRate == null &&
               bitDepth == null && channels == null
            ? null
            : new { codec, container, bitrate, sampleRate, bitDepth, channels };
    }

    private static string? MediaToken(string? value)
    {
        var token = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(token) || token.Length > 32 || token == "unknown" ||
               !char.IsAsciiLetterOrDigit(token[0]) ||
               token.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            ? null
            : token;
    }

    private static long? DurationMilliseconds(JsonElement root)
    {
        if ((root.TryGetProperty("durationMilliseconds", out var value) ||
             root.TryGetProperty("DurationMilliseconds", out value) ||
             root.TryGetProperty("durationMs", out value) ||
             root.TryGetProperty("DurationMs", out value)) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var milliseconds))
            return checked((long)Math.Round(milliseconds));
        return (root.TryGetProperty("durationSeconds", out value) ||
                root.TryGetProperty("DurationSeconds", out value)) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetDouble(out var seconds)
            ? checked((long)Math.Round(seconds * 1000d))
            : null;
    }

    private static string? Text(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string LocalArtworkUrl(string backendItemId) =>
        $"/api/admin/downloads/artwork/{Uri.EscapeDataString(backendItemId)}";

    private static string SourceArtworkUrl(Guid externalSnapshotId) =>
        $"/api/admin/track-matches/{externalSnapshotId}/artwork";

    private static string ExternalArtworkUrl(string provider, string externalId) =>
        LocalArtworkUrl($"ext-{provider}-song-{externalId}");
    private static string[] ParseArray(string? json)
    { try { return JsonSerializer.Deserialize<string[]>(json ?? "[]") ?? []; } catch (JsonException) { return []; } }

    private static object ParseObject(string? json)
    { try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json ?? "{}") ?? []; } catch (JsonException) { return new Dictionary<string, string>(); } }

    private static DateTimeOffset ActivityAt(object value)
    {
        var property = value.GetType().GetProperty("at");
        var raw = property?.GetValue(value);
        return raw switch
        {
            DateTimeOffset offset => offset,
            DateTime dateTime => new DateTimeOffset(dateTime),
            _ => DateTimeOffset.MinValue
        };
    }

    private static bool SameProvider(string left, string right) =>
        ExternalTrackPlaybackPolicy.Normalize(left) == ExternalTrackPlaybackPolicy.Normalize(right);

    private async Task<IReadOnlyList<string>> ProviderOrderAsync(
        Guid userId,
        ProviderCapabilityKind capability,
        CancellationToken cancellationToken) => effectivePolicies == null
        ? providerGateway.GetProviderOrder(capability)
        : (await effectivePolicies.ResolveForUserAsync(userId, cancellationToken))
            .ApplyProviderAvailability(capability, providerGateway.GetProviderOrder(capability));

    private async Task<TrackMatchDecisionEngine> MatchingEngineAsync(
        Guid userId,
        CancellationToken cancellationToken) => effectivePolicies == null
        ? matcher
        : matcher.WithLocalPriorityWindow(
            (await effectivePolicies.ResolveForUserAsync(userId, cancellationToken)).LocalPreferenceWindow);

    private bool TrySession(out AdminAuthSession? session, out IActionResult? error)
    {
        session = null; error = null;
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) || value is not AdminAuthSession found)
        { error = Unauthorized(new { error = "Authentication required" }); return false; }
        if (!found.AllstarrUserId.HasValue)
        { error = StatusCode(403, new { error = "The backend identity is not linked to an Allstarr user" }); return false; }
        session = found; return true;
    }

    private sealed record MatchRow(
        TrackMatchState State,
        double? Confidence,
        bool HasManualMatch,
        bool HasManualRejection,
        Func<TrackMatchTarget?, TrackMatchRecord?, object> Value,
        Func<TrackMatchRecord?, object> Selection,
        Func<string> Title,
        DateTimeOffset? DecidedAt,
        IReadOnlyList<string> PlaylistNames,
        string Artist,
        string Album,
        string ProviderId,
        Func<TrackMatchRecord?, TrackMatchTargetLookup?> TargetLookup,
        LibraryTrackRecord? LocalTrack = null,
        Guid? DecisionId = null,
        // Where the song plays from now: a service id, "local" for a library song, or nothing while it has no match.
        string? PlaysFrom = null);

    private sealed record RowLibrary(IReadOnlyDictionary<Guid, LibraryTrackRecord> Tracks)
    {
        public TrackRouteLibrary Routes { get; } = new(Tracks.Values);
        public IReadOnlySet<Guid> Ids { get; } = Tracks.Keys.ToHashSet();
    }

    private sealed record ManualAuthorityRow(
        Guid Id,
        string Kind,
        long Revision,
        Guid AuthoritySnapshotId,
        string Reason,
        DateTimeOffset CreatedAt,
        bool Effective,
        string Scope,
        bool CanEdit,
        string? TargetProviderId = null,
        string? TargetExternalId = null);
}
