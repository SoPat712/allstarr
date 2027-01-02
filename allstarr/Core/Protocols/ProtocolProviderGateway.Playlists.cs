using allstarr.Core.Caching;
using allstarr.Core.Playlists.Sources;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Models.Subsonic;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit) => SearchPlaylistsCoreAsync(protocol, query, limit, CurrentAppAnswer?.Ready);

    private async Task<List<ExternalPlaylist>> SearchPlaylistsCoreAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit,
        Task? answerBy)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        limit = Math.Clamp(limit, 1, 200);
        if (protocol.Actor is null) return [];

        var actor = protocol.RequireActor();
        var effectivePolicy = await ResolveEffectivePolicyAsync(protocol);
        var providerOrder = ResolveProviderOrder(ProviderCapabilityKind.Playlist, effectivePolicy);
        var plan = await router.PlanAsync<IProviderPlaylistCapability>(Request(
            protocol,
            actor,
            ProviderCapabilityKind.Playlist,
            "protocol-playlist-search",
            providerIds: providerOrder,
            sourceTrackId: null));
        var settings = SearchSettings;
        var gate = new SemaphoreSlim(ProviderSearchConcurrency);
        var searches = plan.Candidates.Select(candidate => Task.Run(() => SearchProviderAsync(candidate))).ToArray();
        await WaitForFirstAnswersAsync(searches, () => searches.Any(task => task.IsCompletedSuccessfully && task.Result.Count > 0),
            settings, protocol.CancellationToken, answerBy: answerBy);
        return searches.Where(task => task.IsCompletedSuccessfully).SelectMany(task => task.Result).Take(limit).ToList();

        async Task<List<ExternalPlaylist>> SearchProviderAsync(ProviderRouteCandidate<IProviderPlaylistCapability> candidate)
        {
            var context = candidate.Context;
            var scope = JsonSerializer.Serialize(new { context.Actor, context.Policy, Kind = "playlists" });
            var key = CacheKeyBuilder.BuildProviderSearchKey(candidate.Provider.Id, context.Account?.AccountId,
                context.Account?.Revision, scope, query, limit, false, false, false);
            var serialized = await RunSharedSearchAsync(key, async cancellation => JsonSerializer.Serialize(
                await SearchPlaylistsCachedAsync(candidate, query, limit, settings, gate, cancellation)), CancellationToken.None);
            return serialized == null ? [] : JsonSerializer.Deserialize<List<ExternalPlaylist>>(serialized) ?? [];
        }
    }

    private async Task<List<ExternalPlaylist>> SearchPlaylistsCachedAsync(ProviderRouteCandidate<IProviderPlaylistCapability> candidate,
        string query, int limit, CacheSettings settings, SemaphoreSlim gate, CancellationToken cancellationToken = default)
    {
        var context = candidate.Context;
        var scope = JsonSerializer.Serialize(new { context.Actor, context.Policy, Kind = "playlists" });
        var key = CacheKeyBuilder.BuildProviderSearchKey(candidate.Provider.Id, context.Account?.AccountId, context.Account?.Revision,
            scope, query, limit, false, false, false);
        try
        {
            if (applicationCache?.IsEnabled == true && await applicationCache.GetStringAsync(key).WaitAsync(cancellationToken) is { } cached &&
                JsonSerializer.Deserialize<List<ExternalPlaylist>>(cached) is { } known) return known;
            // A late answer is still worth keeping, so this outlives the request that started it.
            using var background = new CancellationTokenSource(settings.SearchBackgroundWindow, clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(background.Token, cancellationToken);
            await gate.WaitAsync(timeout.Token);
            ProviderOutcome<ProviderPage<ProviderPlaylistSummary>> outcome;
            try
            {
                var request = candidate.Implementation.SearchPlaylistsAsync(new ProviderExecutionContext(context.Actor, context.ProviderId,
                    context.Account, context.Policy, context.OperationId, context.CorrelationId, clock.GetUtcNow() + settings.SearchBackgroundWindow, timeout.Token),
                    new ProviderPlaylistSearchRequest(query, new ProviderPageRequest(limit)));
                outcome = cancellationToken.CanBeCanceled ? await request.WaitAsync(timeout.Token) : await request;
            }
            finally { gate.Release(); }
            if (!outcome.IsSuccess) return [];
            var playlists = outcome.RequireValue().Items.Select(Map).ToList();
            if (applicationCache?.IsEnabled == true)
            {
                var serialized = JsonSerializer.Serialize(playlists);
                await applicationCache.SetStringAsync(key, serialized, TimeSpan.FromMinutes(10));
            }
            return playlists;
        }
        catch (Exception error)
        {
            logger?.LogDebug("Playlist search failed for {ProviderId} ({ErrorType})", candidate.Provider.Id, error.GetType().Name);
            return [];
        }
    }

    public async Task<ExternalPlaylist?> GetPlaylistAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId)
    {
        var (_, summary) = await ReadPlaylistSummaryAsync(
            protocol, providerId, externalId, "protocol-playlist-get");
        return summary == null ? null : Map(summary);
    }

    public async Task<ProviderPlaylistArtwork?> ResolvePlaylistArtworkAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int maximumBytes)
    {
        var (candidate, summary) = await ReadPlaylistSummaryAsync(
            protocol, providerId, externalId, "protocol-playlist-artwork");
        if (candidate == null || summary?.Artwork?.ResourceId == null) return null;

        var outcome = await candidate.Implementation.ResolveArtworkAsync(
            candidate.Context,
            new ProviderPlaylistArtworkRequest(summary.Artwork, maximumBytes));
        if (outcome.IsSuccess) return outcome.RequireValue();
        if (outcome.Error!.Kind is ProviderErrorKind.NotFound or
            ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable)
            return null;
        ThrowRouteFailure(outcome.Error);
        return null;
    }

    public async Task<List<Song>> GetPlaylistTracksAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (protocol.Actor is null)
            throw new UnauthorizedAccessException("A resolved user is required for provider playlists.");

        providerId = NormalizeProvider(providerId);
        var routed = await PlanExactAsync<IProviderPlaylistCapability>(
            protocol, providerId, ProviderCapabilityKind.Playlist, "protocol-playlist-get-tracks");
        if (routed.Candidate != null)
        {
            var playlistId = new ProviderExternalResourceId(providerId, ProviderResourceKind.Playlist, externalId);
            var tracks = new List<Song>();
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var outcome = await routed.Candidate.Implementation.GetPlaylistTracksAsync(
                    routed.Candidate.Context,
                    new ProviderPlaylistTracksRequest(playlistId, new ProviderPageRequest(200, cursor)));
                if (!outcome.IsSuccess)
                {
                    if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return [];
                    ThrowRouteFailure(outcome.Error);
                }
                var page = outcome.RequireValue().Tracks;
                if (page.Items.Count > ProviderPlaylistSnapshotCollector.MaximumEntries - tracks.Count)
                    throw new HttpRequestException("The provider's playlist has too many songs.");
                tracks.AddRange(page.Items.Where(item => item.Metadata != null).Select(item => Map(item.Metadata!)));
                cursor = page.NextCursor;
                if (cursor != null && (seenCursors.Count >= ProviderPlaylistSnapshotCollector.MaximumPages || !seenCursors.Add(cursor)))
                    throw new HttpRequestException("The provider repeated a playlist page cursor.");
            } while (cursor != null);
            var policy = await ResolveEffectivePolicyAsync(protocol);
            await CacheSongsAsync(routed.Candidate.Context, tracks);
            await ApplyKnownPublicIdsAsync(routed.Candidate.Context, tracks, protocol);
            return await ProjectCleanPlaylistAsync(protocol, tracks, policy);
        }

        return [];
    }

    private async Task<(ProviderRouteCandidate<IProviderPlaylistCapability>? Candidate,
        ProviderPlaylistSummary? Summary)> ReadPlaylistSummaryAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        string operationId)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (protocol.Actor is null)
            throw new UnauthorizedAccessException("A resolved user is required for provider playlists.");

        providerId = NormalizeProvider(providerId);
        var routed = await PlanExactAsync<IProviderPlaylistCapability>(
            protocol, providerId, ProviderCapabilityKind.Playlist, operationId);
        if (routed.Candidate == null)
        {

            return (null, null);
        }

        var playlistId = new ProviderExternalResourceId(
            providerId, ProviderResourceKind.Playlist, externalId);
        var outcome = await routed.Candidate.Implementation.GetPlaylistTracksAsync(
            routed.Candidate.Context,
            new ProviderPlaylistTracksRequest(playlistId, new ProviderPageRequest(1)));
        if (outcome.IsSuccess) return (routed.Candidate, outcome.RequireValue().Playlist);
        if (outcome.Error!.Kind == ProviderErrorKind.NotFound) return (routed.Candidate, null);
        ThrowRouteFailure(outcome.Error);
        return (routed.Candidate, null);
    }
}
