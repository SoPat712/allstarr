using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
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
    private TrackMatchReviewReader Reviews =>
        new(trackMatchCommands, providerGateway, contextFactory, effectivePolicies, reviewMemo, libraryAccess);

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
        var artworkUrl = TrackMatchReviewCandidates.Metadata(snapshot.PayloadJson).ArtworkUrl;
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

        var matchHistory = decisions.Select(MatchHistoryEntry).ToList();
        if (backendItemId != null && localTracks.Count == 0) matchHistory.Add(PlaylistHistoryEntry(backendItemId));

        var primaryLocal = localTracks.FirstOrDefault();
        var latestSnapshot = snapshots.FirstOrDefault(item => item.ProviderId == "spotify" &&
            (item.ExternalIdHash == Hash(spotifyId) || identities.Any(identity =>
                identity.Id == item.ProviderTrackIdentityId && identity.ExternalId == spotifyId))) ?? snapshots.FirstOrDefault();
        var target = latestSnapshot == null ? null : await DetailTargetAsync(session, detail, latestSnapshot, cancellationToken);
        var sourceMetadata = latestSnapshot == null ? default : TrackMatchReviewCandidates.Metadata(latestSnapshot.PayloadJson);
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
                        : TrackMatchReviewRow.SourceArtworkUrl(latestSnapshot.Id)
                    : TrackMatchReviewRow.LocalArtworkUrl(primaryLocal.BackendItemId),
                sourceArtworkUrl = sourceMetadata.ArtworkUrl == null || latestSnapshot == null
                    ? ProviderArtworkFallback.CoverPath(latestSnapshot?.ProviderId ?? "spotify")
                    : TrackMatchReviewRow.SourceArtworkUrl(latestSnapshot.Id),
                candidateArtworkUrl = primaryLocal?.CoverArtReference == null
                    ? null
                    : TrackMatchReviewRow.LocalArtworkUrl(primaryLocal.BackendItemId),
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
                artworkUrl = item.CoverArtReference == null ? null : TrackMatchReviewRow.LocalArtworkUrl(item.BackendItemId),
                providerIds = TrackMatchReviewRow.ParseObject(item.ProviderIdsJson),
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
            activity = RecentActivity(detail)
        });
    }

    private async Task<TrackMatchTarget?> DetailTargetAsync(AdminAuthSession session, TrackMatchDetailData detail,
        ExternalMetadataSnapshotRecord snapshot, CancellationToken cancellationToken)
    {
        var userId = session.AllstarrUserId!.Value;
        var sourceIdentity = detail.ProviderIdentities.FirstOrDefault(item => item.Id == snapshot.ProviderTrackIdentityId) ??
                             detail.ProviderIdentities.FirstOrDefault(item => TrackRouteProjector.MatchesSource(snapshot, item));
        var manual = ManualTrackOverrides.Index(detail.Snapshots, detail.Overrides, userId)[snapshot.Id].Effective;
        IReadOnlyList<string> playableProviders = [];
        try
        {
            var execution = await protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
            playableProviders = await providerGateway.GetPlayableProviderOrderAsync(
                execution.RequireActor(), cancellationToken);
        }
        catch (UnauthorizedAccessException) { }
        var sourceSnapshotIds = detail.Snapshots.Where(item => item.ProviderId == snapshot.ProviderId &&
                item.ExternalIdHash == snapshot.ExternalIdHash).Select(item => item.Id).ToHashSet();
        var decision = detail.Decisions.FirstOrDefault(item => sourceSnapshotIds.Contains(item.ExternalSnapshotId));
        var projection = TrackRouteProjector.Project(snapshot, decision, manual,
            sourceIdentity, detail.LocalTracks, detail.ProviderIdentities, playableProviders,
            effectivePolicies == null ? null : await effectivePolicies.ResolveForUserAsync(userId, cancellationToken));
        var target = TrackMatchTargetResolver.Create(projection, decision);
        if (target != null)
            await new TrackMatchTargetResolver(contextFactory, applicationCache, enrichment).EnrichAsync(
                new(userId, session.IsAdministrator),
                [new(projection.CanonicalRecordingId, snapshot.OwnerUserId, target, snapshot,
                    projection.PrimaryProviderRoute?.IsManual == true)], cancellationToken);
        return target;
    }

    private static object MatchHistoryEntry(TrackMatchRecord item) => new
    {
        item.Id,
        state = item.State.ToString().ToLowerInvariant(),
        item.Confidence,
        item.Threshold,
        item.DecisionVersion,
        item.PolicyVersion,
        source = "durable matcher",
        reasons = TrackMatchReviewCandidates.ParseArray(item.ReasonsJson),
        warnings = TrackMatchReviewCandidates.ParseArray(item.WarningsJson),
        item.CorrelationId,
        item.DecidedAt
    };

    // A song a playlist already plays from the library, before the library index has caught up with it.
    private static object PlaylistHistoryEntry(string backendItemId) => new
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
    };

    private static IEnumerable<object> RecentActivity(TrackMatchDetailData detail)
    {
        var identities = detail.ProviderIdentities.Select(item => (At: item.VerifiedAt,
            Entry: (object)new { at = item.VerifiedAt, kind = "identity", title = $"{item.ProviderId} identity verified", detail = item.VerificationMethod }));
        var snapshots = detail.Snapshots.Select(item => (At: item.RetrievedAt,
            Entry: (object)new { at = item.RetrievedAt, kind = "cache", title = $"{item.ProviderId} metadata cached", detail = $"Snapshot v{item.SnapshotVersion}" }));
        var decisions = detail.Decisions.Select(item => (At: item.DecidedAt,
            Entry: (object)new { at = item.DecidedAt, kind = "match", title = $"Match {item.State.ToString().ToLowerInvariant()}", detail = $"{item.Confidence:P0} confidence · {item.PolicyVersion}" }));
        var overrides = detail.Overrides.Select(item => (At: item.CreatedAt,
            Entry: (object)new { at = item.CreatedAt, kind = "override", title = $"Manual {item.Decision.ToString().ToLowerInvariant()}", detail = item.Reason }));
        var downloads = detail.Artifacts.Select(item => (At: item.PlacedAt ?? item.VerifiedAt,
            Entry: (object)new { at = item.PlacedAt ?? item.VerifiedAt, kind = "download", title = $"{item.ProviderId} audio {item.State.ToString().ToLowerInvariant()}", detail = $"{item.Length} bytes" }));
        return identities.Concat(snapshots).Concat(decisions).Concat(overrides).Concat(downloads)
            .OrderByDescending(item => item.At).Take(100).Select(item => item.Entry);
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
        if (!TrackMatchReviewFilter.IsSupported(state)) return BadRequest(new { error = "State is not a valid match state" });
        if (sort is not (null or "" or "confidence_desc" or "confidence_asc" or "title" or "title_desc" or "plays" or "plays_desc" or
            "newest" or "playlist"))
            return BadRequest(new { error = "Sort is not supported" });

        var userId = session!.AllstarrUserId!.Value;
        if (await ExecutionAsync(session!, cancellationToken) is not { } execution) return BackendIdentityUnavailable();
        string? revision = null;
        async Task<string> Revision() => revision ??= await Reviews.RevisionAsync(cancellationToken);
        var summaryKey = page == 1 && pageSize == 1 && string.IsNullOrEmpty(backendLibraryId) &&
            string.IsNullOrEmpty(state) && string.IsNullOrEmpty(search) && externalSnapshotId == null && string.IsNullOrEmpty(sort) &&
            applicationCache?.IsEnabled == true
            ? await SummaryCacheKeyAsync(session, await Revision(), cancellationToken) : null;
        if (summaryKey != null && await applicationCache!.GetStringAsync(summaryKey) is { } cached)
            return Ok(JsonSerializer.Deserialize<JsonElement>(cached));
        var started = Stopwatch.GetTimestamp();
        var (allRows, loaded, prepared, playlistSearch, playlistCount) = await Reviews.ReadAsync(session, execution, backendLibraryId, search,
            externalSnapshotId, cancellationToken, Revision);
        var filteredRows = allRows.Where(row => TrackMatchReviewFilter.Includes(row, state, playlistSearch));
        var titles = StringComparer.InvariantCulture;
        var ordered = sort switch
        {
            "confidence_desc" => filteredRows.OrderByDescending(TrackMatchReviewFilter.Sureness),
            "confidence_asc" => filteredRows.OrderBy(TrackMatchReviewFilter.Sureness),
            "title" => filteredRows.OrderBy(row => row.Title, titles),
            "title_desc" => filteredRows.OrderByDescending(row => row.Title, titles),
            // Plays as: by the service each song plays from, as the page names it; songs with no match yet come last either way.
            "plays" => filteredRows.OrderBy(row => row.PlaysFrom == null).ThenBy(PlaysAs, titles).ThenBy(row => row.Title, titles),
            "plays_desc" => filteredRows.OrderBy(row => row.PlaysFrom == null).ThenByDescending(PlaysAs, titles)
                .ThenBy(row => row.Title, titles),
            "newest" => filteredRows.OrderByDescending(row => row.DecidedAt),
            "playlist" => filteredRows.OrderBy(row => row.PlaylistNames.Count == 0)
                .ThenBy(row => string.Join(", ", row.PlaylistNames), titles).ThenBy(row => row.Title, titles),
            _ => null
        };
        // Ties keep the order songs to review come in: needing a look before no match, then least sure first.
        if (ordered != null && string.Equals(state, "needs", StringComparison.OrdinalIgnoreCase))
            ordered = ordered.ThenBy(row => row.State == TrackMatchState.Unresolved);
        if (ordered != null && sort is "title" or "title_desc" or "plays" or "plays_desc" or "newest" or "playlist")
            ordered = ordered.ThenBy(TrackMatchReviewFilter.Sureness);
        var rows = (ordered ?? filteredRows).ToArray();
        var total = rows.Length;
        var pageRows = rows.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        var projected = Stopwatch.GetTimestamp();
        // Rows can be shared by several requests, so each request fills in its own copy of the targets it shows.
        var full = await Reviews.FullDecisionsAsync(pageRows, cancellationToken);
        var lookups = pageRows.Select((row, index) => row.TargetLookup(full[index])).ToArray();
        await new TrackMatchTargetResolver(contextFactory, applicationCache, enrichment).EnrichAsync(
            new(userId, session.IsAdministrator), lookups.OfType<TrackMatchTargetLookup>().ToArray(), cancellationToken);
        var enriched = Stopwatch.GetTimestamp();
        var items = pageRows.Select((row, index) => row.Details(lookups[index]?.Target, full[index])).ToArray();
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
                automatic = allRows.Count(item => TrackMatchReviewFilter.IsAutomatic(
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

        int FilterCount(string filter) => allRows.Count(row => TrackMatchReviewFilter.Includes(row, filter, playlistSearch));

        // The name the page shows under Plays as: the media server for a library song, otherwise the service's own name.
        string PlaysAs(TrackMatchReviewRow row) => row.PlaysFrom switch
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
        if (!TrackMatchReviewFilter.IsSupported(state)) return BadRequest(new { error = "State is not a valid match state" });
        if (await ExecutionAsync(session!, cancellationToken) is not { } execution) return BackendIdentityUnavailable();
        var (rows, _, _, playlistSearch, _) = await Reviews.ReadAsync(session!, execution, backendLibraryId, search, null, cancellationToken);
        var selected = rows.Where(row => TrackMatchReviewFilter.Includes(row, state, playlistSearch)).ToArray();
        var full = await Reviews.FullDecisionsAsync(selected, cancellationToken);
        return Ok(new { matches = selected.Select((row, index) => row.Selection(full[index])).ToArray() });
    }

    private async Task<string> SummaryCacheKeyAsync(AdminAuthSession session, string revision, CancellationToken token)
    {
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var scope = $"{db.Database.GetConnectionString()}:{session.AllstarrUserId}:{session.IsAdministrator}:{session.BackendType}:{session.BackendInstanceId}:{session.UserId}:{revision}";
        return "track-matches:summary:v1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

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

        if (await ExecutionAsync(session!, cancellationToken) is not { } execution) return BackendIdentityUnavailable();
        OkObjectResult ServiceTarget(TrackMatchTarget target) => Ok(new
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
            review.ProviderIdentities.Where(item => TrackRouteProjector.MatchesSource(snapshot, item))
                .OrderByDescending(item => item.Verification == ProviderIdentityVerification.Pinned)
                .ThenByDescending(item => item.VerifiedAt).FirstOrDefault();
        var index = new TrackMatchReviewIndex(review.LibraryTracks.ToDictionary(item => item.Id),
            review.ProviderIdentities.GroupBy(item => item.CanonicalRecordingId).ToDictionary(group => group.Key, group => group.ToArray()),
            playableProviders, userId, session.IsAdministrator, providerPolicy);
        var row = new TrackMatchReviewRow(index, snapshot, decision,
            ManualTrackOverrides.Index(review.Snapshots, review.ActiveOverrides, userId)[snapshot.Id], sourceIdentity);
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
            return ServiceTarget(described);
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
                    artworkUrl = track.CoverArtReference == null ? null : TrackMatchReviewRow.LocalArtworkUrl(track.BackendItemId)
                }
            });
        if (row.TargetLookup(null) is not { } lookup)
            return Ok(new { externalSnapshotId, target = (object?)null });

        await new TrackMatchTargetResolver(contextFactory, applicationCache).EnrichAsync(actor,
            [lookup with { SourceSnapshot = null }], cancellationToken, targetMetadataOnly: true);
        var target = lookup.Target;
        await DescribeAsync(target);
        return ServiceTarget(target);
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
            : effectiveMatcher.ScoreCandidates(source, tracks.Select(TrackMatchReviewCandidates.ToCandidate))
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
            artworkUrl = item.CoverArtReference == null ? null : TrackMatchReviewRow.LocalArtworkUrl(item.BackendItemId)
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

        if (await ExecutionAsync(session!, cancellationToken) is not { } execution) return BackendIdentityUnavailable();
        var source = await ReviewSourceAsync(session!, externalSnapshotId, cancellationToken);
        var songs = playableProviders.Length == 0 ? [] : await SearchAsync(query);
        var missingProviders = playableProviders.Where(provider =>
            !songs.Any(song => TrackMatchReviewCandidates.SameProvider(provider, song.ExternalProvider!))).ToArray();
        if (missingProviders.Length > 0 && source != null && NamesTitleAndArtist(query, source))
        {
            var fallback = await SearchAsync(source.Title.Trim());
            // Keep missing-source alternatives alongside the original bounded search.
            songs = songs.Concat(fallback.Where(song => missingProviders.Any(provider =>
                    TrackMatchReviewCandidates.SameProvider(provider, song.ExternalProvider!))))
                .ToArray();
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
        var automaticProviders = effectivePolicies == null
            ? streamingOrder
            : (await effectivePolicies.ResolveForUserAsync(userId, cancellationToken))
                .ApplyAutomaticProviderAvailability(ProviderCapabilityKind.Streaming, streamingOrder);
        var candidates = songs
            .DistinctBy(song => TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId ?? song.Id))
            .Select(song => new SearchTarget(song, null, ToCandidate(song, userId)))
            .Concat(localTracks.Select(track => new SearchTarget(null, track, TrackMatchReviewCandidates.ToCandidate(track)))).ToArray();
        // With no source song to score against, a quick search keeps its own best-match-first order.
        var ranked = Rank(candidates, source, effectiveMatcher, streamingOrder, automaticProviders,
            keepSearchOrder: answerFast && source == null);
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
                        ? item.LocalTrack.CoverArtReference == null ? null : TrackMatchReviewRow.LocalArtworkUrl(item.LocalTrack.BackendItemId)
                        : string.IsNullOrWhiteSpace(song?.CoverArtUrl) || string.IsNullOrWhiteSpace(song.ExternalId)
                            ? null : ExternalArtworkUrl(song.ExternalProvider!, song.ExternalId!),
                    durationMilliseconds = item.Candidate.DurationMilliseconds,
                    isrc = item.Candidate.Isrc ?? item.Candidate.FileIsrc,
                    isExplicit = item.Candidate.IsExplicit,
                    routingPriority = item.RoutingPriority,
                    automaticOrder = source == null ? (int?)null : item.AutomaticOrder,
                    matchesSourceAlbum = item.MatchesSourceAlbum,
                    media = song == null ? null : TrackMatchReviewRow.ReportedMedia(song),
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
                    playableProviders.Any(item => TrackMatchReviewCandidates.SameProvider(item, song.ExternalProvider)))
                .Take(limit)
                .ToArray();
    }

    // Whether the search is the source song's title with its artist, so the title alone may find what it missed.
    private static bool NamesTitleAndArtist(string query, ExternalTrackMatchSnapshot source)
    {
        if (source.Title.Trim().Length < 2 || string.IsNullOrWhiteSpace(source.Artist)) return false;
        var normalized = TrackMatchReviewSearch.Normalize(query);
        return normalized != TrackMatchReviewSearch.Normalize(source.Title) &&
            (normalized == TrackMatchReviewSearch.Normalize($"{source.Title} {source.Artist}") ||
             normalized == TrackMatchReviewSearch.Normalize($"{source.Artist} {source.Title}"));
    }

    private sealed record SearchTarget(Song? Song, LibraryTrackRecord? LocalTrack, LocalTrackMatchCandidate Candidate)
    {
        public TrackMatchCandidateScore? Score { get; init; }
        public int AutomaticOrder { get; init; }
        public int SearchOrder { get; init; }
        public int? RoutingPriority { get; init; }
        public bool? MatchesSourceAlbum { get; init; }
    }

    private static SearchTarget[] Rank(SearchTarget[] candidates, ExternalTrackMatchSnapshot? source, TrackMatchDecisionEngine effectiveMatcher,
        IReadOnlyList<string> streamingOrder, IReadOnlyList<string> automaticProviders, bool keepSearchOrder)
    {
        var automaticCandidates = candidates.Where(item => item.Candidate.IsLocal ||
            automaticProviders.Any(provider => TrackMatchReviewCandidates.SameProvider(provider, item.Song!.ExternalProvider!))).ToArray();
        var orderedScores = source == null
            ? []
            : effectiveMatcher.ScoreCandidates(source, automaticCandidates.Select(item => item.Candidate), automaticProviders)
                .Concat(effectiveMatcher.ScoreCandidates(source,
                    candidates.Except(automaticCandidates).Select(item => item.Candidate), streamingOrder))
                .ToArray();
        var scores = orderedScores.ToDictionary(item => item.LibraryTrackId);
        var automaticOrder = orderedScores.Select((score, index) => (score.LibraryTrackId, Index: index))
            .ToDictionary(item => item.LibraryTrackId, item => item.Index);
        return candidates
            .Select((item, index) => item with
            {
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

        return result.Succeeded
            ? Ok(new { success = true })
            : MatchCommandError(result.Failure, result.Error, "Failed to resolve track match");
    }

    [HttpPost("{externalSnapshotId:guid}/rematch")]
    public async Task<IActionResult> Rematch(Guid externalSnapshotId, CancellationToken cancellationToken = default)
    {
        if (!TrySession(out var session, out var error)) return error!;
        if (await ExecutionAsync(session!, cancellationToken) is not { } execution) return BackendIdentityUnavailable();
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
                TrackMatchCommandFailure.LocalLibraryUnavailable => StatusCode(503,
                    new { error = result.Error, code = "local_library_unavailable", retryable = true }),
                TrackMatchCommandFailure.ServicesUnavailable => StatusCode(503,
                    new { error = result.Error, code = "services_unavailable", retryable = true }),
                _ => MatchCommandError(result.Failure, result.Error, "Failed to rematch track")
            };
        }

        return Rematched(result);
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
        if (await ExecutionAsync(session!, cancellationToken) is not { } execution) return BackendIdentityUnavailable();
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
        return Rematched(result);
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

    private OkObjectResult Rematched(TrackRematchCommandResult result) => Ok(new
    {
        rematched = true,
        state = result.State,
        confidence = result.Confidence,
        candidateCount = result.CandidateCount,
        decisionVersion = result.DecisionVersion
    });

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

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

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
        var metadata = TrackMatchReviewCandidates.Metadata(snapshot.PayloadJson);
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

    internal static LocalTrackMatchCandidate ToCandidate(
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

    private static string ExternalArtworkUrl(string provider, string externalId) =>
        TrackMatchReviewRow.LocalArtworkUrl($"ext-{provider}-song-{externalId}");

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

    private async Task<ProtocolExecutionContext?> ExecutionAsync(AdminAuthSession session, CancellationToken cancellationToken)
    {
        try { return await protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken); }
        catch (UnauthorizedAccessException) { return null; }
    }

    private ObjectResult BackendIdentityUnavailable() =>
        StatusCode(403, new { error = "The linked backend identity is unavailable" });

    private bool TrySession(out AdminAuthSession? session, out IActionResult? error)
    {
        session = null; error = null;
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) || value is not AdminAuthSession found)
        { error = Unauthorized(new { error = "Authentication required" }); return false; }
        if (!found.AllstarrUserId.HasValue)
        { error = StatusCode(403, new { error = "The backend identity is not linked to an Allstarr user" }); return false; }
        session = found; return true;
    }
}
