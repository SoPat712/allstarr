using allstarr.Core.Caching;
using allstarr.Core.Operations;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using allstarr.Services.Common;
using System.Globalization;

namespace allstarr.Core.Protocols.Jellyfin;

public sealed record JellyfinPlaylistMutationRoute(bool Writable, string? TargetPlaylistId);

public interface IJellyfinPlaylistMutationResolver
{
    Task<JellyfinPlaylistMutationRoute?> ResolveAsync(
        ProtocolExecutionContext context,
        string protocolId,
        CancellationToken cancellationToken = default);
}

public sealed class JellyfinPlaylistMutationResolver(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IBackendPlaylistTargetResolver? targets = null,
    PersonalMixService? personalMixes = null,
    allstarr.Core.Playlists.Smart.SmartPlaylistService? smartPlaylists = null) : IJellyfinPlaylistMutationResolver
{
    public async Task<JellyfinPlaylistMutationRoute?> ResolveAsync(
        ProtocolExecutionContext context,
        string protocolId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Protocol != ProtocolKind.Jellyfin ||
            !PlaylistVirtualizationService.TryParseProtocolId(protocolId, out var linkId) ||
            context.Actor?.EffectiveUserId is not { } userId)
        {
            return null;
        }

        var actor = context.Actor;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == linkId &&
            (item.OwnerUserId == userId || item.TargetPlaylistId != null) &&
            item.TargetBackendInstanceId == context.BackendInstanceId &&
            item.TargetProtocol == "jellyfin" &&
            item.Enabled,
            cancellationToken);
        // Mixes and smart playlists are Allstarr's own: apps see them but cannot change them, and are told so.
        if (link == null) return await OwnReadOnlyAsync(context, linkId, cancellationToken) ? new JellyfinPlaylistMutationRoute(false, null) : null;

        var writable = link.Mode != PlaylistLinkMode.Virtual &&
                       !string.IsNullOrWhiteSpace(link.TargetPlaylistId);
        if (!string.IsNullOrWhiteSpace(link.TargetPlaylistId))
        {
            if (targets == null) return null;
            var target = targets.Resolve(link.TargetProtocol);
            var targetContext = new BackendPlaylistTargetContext(context.BackendInstanceId,
                context.VerifiedBackendPrincipalId);
            var read = await target.ReadAsync(targetContext, link.TargetPlaylistId!, cancellationToken);
            if (!read.IsSuccess || read.Value == null) return null;
            writable = writable && await target.CanWriteAsync(targetContext, link.TargetPlaylistId!, cancellationToken);
        }
        else if (link.OwnerUserId != userId) return null;
        return new JellyfinPlaylistMutationRoute(
            writable,
            writable ? link.TargetPlaylistId!.Trim() : null);
    }

    private async Task<bool> OwnReadOnlyAsync(ProtocolExecutionContext context, Guid id, CancellationToken token) =>
        smartPlaylists != null && await smartPlaylists.IsOwnPlaylistAsync(context, id, token) ||
        personalMixes != null && (await personalMixes.PublishedAsync(context, token, id, summariesOnly: true)).Count > 0;
}

public sealed class JellyfinVirtualPlaylistProtocolAdapter(
    IPlaylistVirtualizationService playlists,
    IJellyfinPlaylistMutationResolver mutationResolver,
    JellyfinProxyService? proxyService = null,
    JellyfinResponseBuilder? responseBuilder = null,
    ILogger<JellyfinVirtualPlaylistProtocolAdapter>? logger = null,
    IProtocolProviderGateway? providerGateway = null,
    IHttpContextAccessor? httpContexts = null,
    WritablePlaylistMembership? writablePlaylists = null,
    CleanOnlyProtocolContent? cleanContent = null,
    PersonalMixService? personalMixes = null,
    IDbContextFactory<AllstarrDbContext>? readContexts = null,
    IApplicationCache? readCache = null,
    ApplicationCacheRequestCoalescer? readCoalescer = null,
    IBackendLibraryAccessResolver? readAccess = null,
    IPlatformClock? readClock = null,
    LibraryGoneTracks? goneTracks = null,
    allstarr.Core.Playlists.Smart.SmartPlaylistService? smartPlaylists = null)
{
    private readonly ApplicationCacheRequestCoalescer _readCoalescer = readCoalescer ?? new(new());
    private sealed record PlaylistSongCacheEntry(Song Song, long? DurationTicks);
    private sealed record PlaylistFolderCacheEntry(string? Id);

    // A playlist waits this long for the details of its streaming songs, the same as an artist's page. A song whose details
    // aren't there by then is shown the way the playlist knows it.
    internal TimeSpan SongDetailsWait { get; init; } = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan SongDetailsLimit = TimeSpan.FromMinutes(2);
    private const int SongDetailsAtOnce = 8;

    private async Task<T?> CachedReadAsync<T>(ProtocolExecutionContext context, string scope, Func<ProtocolExecutionContext, CancellationToken, Task<T?>> read,
        CancellationToken token) where T : class
    {
        using var building = RequestTiming.Current?.Stage("build");
        if (readContexts == null || readCache == null) return await read(context, token);
        var access = readAccess != null && context.Actor != null
            ? await readAccess.ResolveAsync(context, token) : null;
        return await FeedReadCache.ReadAsync(readContexts, readCache, _readCoalescer, readClock ?? new SystemPlatformClock(),
            context, scope, access, httpContexts?.HttpContext, (_, execution) =>
                read(execution, ReferenceEquals(execution, context) ? token : execution.CancellationToken)).WaitAsync(token);
    }

    private const string FullItemFields =
        "AirTime,CanDelete,CanDownload,ChannelInfo,Chapters,Trickplay,ChildCount," +
        "CumulativeRunTimeTicks,CustomRating,DateCreated,DateLastMediaAdded,DisplayPreferencesId," +
        "Etag,ExternalUrls,Genres,ItemCounts,MediaSourceCount,MediaSources,OriginalTitle,Overview," +
        "ParentId,Path,People,PlayAccess,ProductionLocations,ProviderIds,PrimaryImageAspectRatio," +
        "RecursiveItemCount,Settings,SeriesStudio,SortName,SpecialEpisodeNumbers,Studios,Taglines," +
        "Tags,RemoteTrailers,MediaStreams,SeasonUserData,DateLastRefreshed,DateLastSaved,RefreshState," +
        "ChannelImage,EnableMediaSourceDisplay,Width,Height,ExtraIds,LocalTrailerCount,IsHD," +
        "SpecialFeatureCount";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _playlistFolders = new(StringComparer.Ordinal);

    internal string? CachedPlaylistsFolderId(ProtocolExecutionContext context) =>
        _playlistFolders.GetValueOrDefault(context.BackendInstanceId + ":" + context.VerifiedBackendPrincipalId);

    internal void RememberPlaylistsFolderId(ProtocolExecutionContext context, string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
            _playlistFolders[context.BackendInstanceId + ":" + context.VerifiedBackendPrincipalId] = id;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string[] Ids, DateTimeOffset Expires)> _musicLibraries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _viewsLock = new(1, 1);

    internal void RememberLibraryViews(ProtocolExecutionContext context, JsonElement views)
    {
        var ids = BackendMusicLibraries.Read(ProtocolKind.Jellyfin, views);
        _musicLibraries[context.BackendInstanceId + ":" + context.VerifiedBackendPrincipalId] = (ids, DateTimeOffset.UtcNow.AddSeconds(30));
        foreach (var item in views.GetProperty("Items").EnumerateArray())
            if (item.TryGetProperty("Type", out var type) && type.GetString() is "ManualPlaylistsFolder" or "PlaylistsFolder")
                RememberPlaylistsFolderId(context, item.GetProperty("Id").GetString());
    }

    internal async Task<bool> IsMusicLibraryAsync(ProtocolExecutionContext context, string? parentId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(parentId) || proxyService == null) return false;
        var key = context.BackendInstanceId + ":" + context.VerifiedBackendPrincipalId;
        if (_musicLibraries.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Ids.Contains(parentId, StringComparer.OrdinalIgnoreCase);
        using (RequestTiming.Current?.Stage("lock")) await _viewsLock.WaitAsync(token);
        try
        {
            if (!_musicLibraries.TryGetValue(key, out cached) || cached.Expires <= DateTimeOffset.UtcNow)
            {
                var (body, status) = await proxyService.GetJsonAsync(
                    $"UserViews?userId={Uri.EscapeDataString(context.VerifiedBackendPrincipalId)}",
                    clientHeaders: httpContexts?.HttpContext?.Request.Headers, cancellationToken: token);
                using (body)
                {
                    if (status != 200 || body == null) return false;
                    RememberLibraryViews(context, body.RootElement);
                }
                cached = _musicLibraries[key];
            }
            return cached.Ids.Contains(parentId, StringComparer.OrdinalIgnoreCase);
        }
        finally { _viewsLock.Release(); }
    }

    private readonly JellyfinResponseBuilder _builder = responseBuilder ?? new JellyfinResponseBuilder(httpContexts: httpContexts);

    public bool IsVirtualPlaylistId(string? value) =>
        PlaylistVirtualizationService.TryParseProtocolId(value, out _);

    public async Task<VirtualPlaylistReadModel?> ReadOriginalAsync(ProtocolExecutionContext context, string id, CancellationToken cancellationToken)
    {
        var playlist = await playlists.ReadAsync(context, id, cancellationToken);
        return playlist == null ? null : await ProjectAsync(playlist, context);
    }

    private sealed record PlaylistForkEntry(PlaylistForkState? Fork);

    internal async Task<PlaylistForkState?> ReadForkAsync(ProtocolExecutionContext context, string id, CancellationToken token)
    {
        using var owned = RequestTiming.Current?.Stage("owned");
        if (writablePlaylists == null) return null;
        if (readContexts == null || readCache?.IsEnabled != true || context.Actor == null || !IsVirtualPlaylistId(id))
            return await writablePlaylists.ReadForkAsync(context, id, token);
        await using var db = await readContexts.CreateDbContextAsync(token);
        var key = db.FeedReadKey(context, "playlist-fork:" + id);
        if (await readCache.GetAsync<PlaylistForkEntry>(key) is { } cached) return cached.Fork;
        var entry = await _readCoalescer.RunAsync(key, async () =>
        {
            if (await readCache.GetAsync<PlaylistForkEntry>(key) is { } shared) return shared;
            var result = new PlaylistForkEntry(await writablePlaylists.ReadForkAsync(context, id, token));
            if (key == db.FeedReadKey(context, "playlist-fork:" + id))
                await readCache.SetAsync(key, result, TimeSpan.FromSeconds(60));
            return result;
        }, token);
        return entry.Fork;
    }

    private async Task<VirtualPlaylistReadModel?> ReadViewAsync(ProtocolExecutionContext context, string id, CancellationToken cancellationToken)
    {
        if (allstarr.Services.Local.LocalLibraryService.ParseExternalResource(id) is { isExternal: true, type: "song" or "album" or "artist" }) return null;
        using var saved = RequestTiming.Current?.Stage("saved");
        if (readContexts == null || readCache?.IsEnabled != true || context.Actor == null || !IsVirtualPlaylistId(id))
            return await ReadAsync();
        var access = readAccess == null ? null : await readAccess.ResolveAsync(context, cancellationToken);
        if (access?.Succeeded == false) return await ReadAsync();
        await using var db = await readContexts.CreateDbContextAsync(cancellationToken);
        string Key() => db.FeedReadKey(context, "playlist-view:" + id, access) + ":" + db.FeedReadLibraryRevisionFor(context.Actor?.EffectiveUserId);
        var key = Key();
        if (await readCache.GetAsync<VirtualPlaylistReadModel>(key) is { } cached) return cached;
        return await _readCoalescer.RunAsync(key, async () =>
        {
            if (await readCache.GetAsync<VirtualPlaylistReadModel>(key) is { } shared) return shared;
            var playlist = await ReadAsync();
            // Native target permissions and membership are checked against the backend on every read.
            if (playlist != null && playlist.TargetPlaylistId == null && key == Key())
                await readCache.SetAsync(key, playlist, playlist.SourceProviderId == "allstarr"
                    ? TimeSpan.FromSeconds(60) : TimeSpan.FromMinutes(10));
            return playlist;
        }, cancellationToken);

        async Task<VirtualPlaylistReadModel?> ReadAsync() =>
            (await ReadForkAsync(context, id, cancellationToken))?.Playlist ??
            await playlists.ReadAsync(context, id, cancellationToken);
    }

    public async Task<string?> GetTargetPlaylistIdAsync(ProtocolExecutionContext context, string id, CancellationToken cancellationToken) =>
        WritableTargetId(await ReadViewAsync(context, id, cancellationToken));

    // A playlist kept in a Jellyfin playlist reads that playlist again on every view, so a request that needs both the
    // writable target and the definition reads the view once and passes it on.
    public Task<VirtualPlaylistReadModel?> ReadPlaylistViewAsync(ProtocolExecutionContext context, string id, CancellationToken cancellationToken) =>
        ReadViewAsync(context, id, cancellationToken);

    public static string? WritableTargetId(VirtualPlaylistReadModel? playlist) =>
        playlist?.Mode is PlaylistLinkMode.Materialized or PlaylistLinkMode.Hybrid ? playlist.TargetPlaylistId : null;

    public Task<JellyfinPlaylistMutationRoute?> ResolveMutationAsync(
        ProtocolExecutionContext context,
        string id,
        CancellationToken cancellationToken) =>
        mutationResolver.ResolveAsync(context, id, cancellationToken);

    public async Task<IReadOnlyList<VirtualPlaylistReadModel>> ListAsync(
        ProtocolExecutionContext context, CancellationToken cancellationToken, IReadOnlySet<string>? visibleTargetIds = null) =>
        await CachedReadAsync<IReadOnlyList<VirtualPlaylistReadModel>>(context, "playlist-summaries:" + (visibleTargetIds == null ? "*" : JsonSerializer.Serialize(visibleTargetIds.Order(StringComparer.Ordinal))),
            async (execution, readToken) => await ListCoreAsync(execution, readToken, visibleTargetIds), cancellationToken) ?? [];

    private sealed record PlaylistCountEntry(int Count);

    internal async Task<int> CountAsync(ProtocolExecutionContext context, CancellationToken token) =>
        (await CachedReadAsync<PlaylistCountEntry>(context, "playlist-count", async (execution, readToken) =>
            new(playlists is PlaylistVirtualizationService service ? await service.CountAsync(execution, readToken) :
                (await ListAsync(execution, readToken, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
                    .Count(item => item.TargetPlaylistId == null)), token))?.Count ?? 0;

    private async Task<IReadOnlyList<VirtualPlaylistReadModel>> ListCoreAsync(
        ProtocolExecutionContext context, CancellationToken cancellationToken, IReadOnlySet<string>? visibleTargetIds = null)
    {
        var result = new List<VirtualPlaylistReadModel>();
        var originals = visibleTargetIds != null && playlists is PlaylistVirtualizationService service
            ? await service.ListSummariesAsync(context, cancellationToken, visibleTargetIds)
            : await playlists.ListAsync(context, cancellationToken);
        IReadOnlyList<PlaylistForkState> forks = writablePlaylists != null && originals.Any(item => item.SummaryTrackCount.HasValue) &&
            context.Actor?.EffectiveUserId is { } owner ? await writablePlaylists.ListForksAsync(owner, cancellationToken) : [];
        foreach (var original in originals)
        {
            var fork = original.SummaryTrackCount.HasValue
                ? forks.FirstOrDefault(item => item.BackendInstanceId == context.BackendInstanceId &&
                    (item.OriginalPlaylistId == original.ProtocolId || original.TargetPlaylistId != null && item.OriginalTargetPlaylistId == original.TargetPlaylistId))
                : writablePlaylists == null ? null : await writablePlaylists.ReadForkAsync(context, original.ProtocolId, cancellationToken);
            var view = fork == null ? original : fork.Playlist with
            {
                ProtocolId = original.ProtocolId,
                TargetPlaylistId = original.TargetPlaylistId,
                CreatedAt = original.CreatedAt,
                SummaryTrackCount = original.SummaryTrackCount.HasValue ? fork.Playlist.TrackCount : null,
                SummaryDurationMilliseconds = original.SummaryTrackCount.HasValue ? fork.Playlist.DurationMilliseconds : null,
                Tracks = original.SummaryTrackCount.HasValue ? [] : fork.Playlist.Tracks
            };
            result.Add(view.SummaryTrackCount.HasValue ? view : await ProjectAsync(view, context));
        }
        return result;
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ListItemsAsync(
        ProtocolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var visible = await ListAsync(context, cancellationToken);
        var serverId = visible.Count == 0 ? null : await ServerIdAsync(context);
        var folderId = visible.Count == 0 ? null : await PlaylistsFolderIdAsync(context, cancellationToken);
        return visible.Select(item =>
        {
            var row = ToItem(item, serverId: serverId);
            row["ParentId"] = folderId;
            return row;
        }).ToArray();
    }

    public async Task<IActionResult?> ReadItemAsync(
        ProtocolExecutionContext context, string id, CancellationToken cancellationToken)
    {
        var playlist = await ReadViewAsync(context, id, cancellationToken);
        if (playlist != null) playlist = await ProjectAsync(playlist, context);
        if (playlist == null) return null;
        var item = ToItem(playlist, id, await ServerIdAsync(context), includeAllFields: true);
        item["ParentId"] = await PlaylistsFolderIdAsync(context, cancellationToken);
        return new JsonResult(item);
    }

    public async Task<IActionResult?> ReadItemBySourceAsync(
        ProtocolExecutionContext context,
        string sourceProviderId,
        string sourcePlaylistId,
        string responsePlaylistId,
        CancellationToken cancellationToken)
    {
        var playlist = await playlists.ReadBySourceAsync(
            context, sourceProviderId, sourcePlaylistId, cancellationToken);
        if (playlist != null && writablePlaylists != null)
            playlist = (await writablePlaylists.ReadForkAsync(context, playlist.ProtocolId, cancellationToken))?.Playlist ?? playlist;
        if (playlist != null) playlist = await ProjectAsync(playlist, context);
        if (playlist == null) return null;
        var item = ToItem(playlist, responsePlaylistId, await ServerIdAsync(context), includeAllFields: true);
        item["ParentId"] = await PlaylistsFolderIdAsync(context, cancellationToken);
        return new JsonResult(item);
    }

    public async Task<IActionResult?> ReadDefinitionAsync(
        ProtocolExecutionContext context, string id, CancellationToken cancellationToken) =>
        await ReadViewDefinitionAsync(context, await ReadViewAsync(context, id, cancellationToken), cancellationToken);

    public async Task<IActionResult?> ReadViewDefinitionAsync(
        ProtocolExecutionContext context, VirtualPlaylistReadModel? playlist, CancellationToken cancellationToken)
    {
        if (playlist != null) playlist = await ProjectAsync(playlist, context);
        return playlist == null ? null : await DefinitionAsync(context, playlist, cancellationToken);
    }

    public async Task<IActionResult?> ReadDefinitionBySourceAsync(
        ProtocolExecutionContext context,
        string sourceProviderId,
        string sourcePlaylistId,
        CancellationToken cancellationToken)
    {
        var playlist = await playlists.ReadBySourceAsync(
            context, sourceProviderId, sourcePlaylistId, cancellationToken);
        if (playlist != null && writablePlaylists != null)
            playlist = (await writablePlaylists.ReadForkAsync(context, playlist.ProtocolId, cancellationToken))?.Playlist ?? playlist;
        if (playlist != null) playlist = await ProjectAsync(playlist, context);
        return playlist == null ? null : await DefinitionAsync(context, playlist, cancellationToken);
    }

    private async Task<IActionResult> DefinitionAsync(ProtocolExecutionContext context, VirtualPlaylistReadModel playlist,
        CancellationToken cancellationToken)
    {
        JsonObject definition = new() { ["OpenAccess"] = false, ["Shares"] = new JsonArray() };
        if (playlist.Mode is PlaylistLinkMode.Materialized or PlaylistLinkMode.Hybrid &&
            playlist.TargetPlaylistId != null && proxyService != null)
        {
            var (native, status) = await proxyService.GetJsonAsync($"Playlists/{Uri.EscapeDataString(playlist.TargetPlaylistId)}",
                clientHeaders: httpContexts?.HttpContext?.Request.Headers, cancellationToken: cancellationToken);
            using (native)
            {
                if (status is < 200 or >= 300) return new StatusCodeResult(status);
                if (native != null && JsonNode.Parse(native.RootElement.GetRawText()) is JsonObject body && body["Shares"] is JsonArray)
                    definition = body;
            }
        }
        definition["ItemIds"] = new JsonArray(playlist.Tracks.Select(track => (JsonNode?)JsonValue.Create(track.BackendItemId)).ToArray());
        return new JsonResult(definition);
    }

    public async Task<string?> GetImageSourceIdAsync(
        ProtocolExecutionContext? context, string id, CancellationToken cancellationToken)
    {
        if (context != null)
        {
            var playlist = await ReadViewAsync(context, id, cancellationToken);
            if (playlist != null) playlist = ExternalTrackPresentation.ApplyPreferences(playlist, context.Policy);
            return playlist?.ArtworkReferenceKey == null
                ? null
                : playlist.TargetPlaylistId ??
                  PlaylistIdHelper.CreatePlaylistId(playlist.SourceProviderId, playlist.SourcePlaylistId);
        }

        return null;
    }

    // The owner comes back only for the listener's own service-artwork cover; a tokenless image loader gets none.
    public async Task<(MixCoverInput Input, Guid? Owner)?> GetMixCoverAsync(
        ProtocolExecutionContext? context, string id, CancellationToken cancellationToken)
    {
        using var resolving = RequestTiming.Current?.Stage("resolve");
        if (context == null)
        {
            if (!PlaylistVirtualizationService.TryParseProtocolId(id, out var linkId)) return null;
            var published = (personalMixes == null ? null : await personalMixes.PublishedCoverAsync(linkId, cancellationToken))
                ?? (smartPlaylists == null ? null : await smartPlaylists.PublishedCoverAsync(linkId, cancellationToken));
            return published == null ? null : (published, null);
        }
        var playlist = PlaylistIdHelper.IsExternalPlaylist(id)
            ? await ReadCoverBySourceAsync(context, id, cancellationToken)
            : await ReadViewAsync(context, id, cancellationToken);
        return playlist?.MixCover is { } cover ? (cover, playlist.CoverOwnerFor(context)) : null;
    }

    private Task<VirtualPlaylistReadModel?> ReadCoverBySourceAsync(
        ProtocolExecutionContext context, string id, CancellationToken cancellationToken)
    {
        var (provider, sourceId) = PlaylistIdHelper.ParsePlaylistId(id);
        return playlists.ReadBySourceAsync(context, provider, sourceId, cancellationToken);
    }

    internal Dictionary<string, object?> ToItem(
        VirtualPlaylistReadModel playlist,
        string? responsePlaylistId = null,
        string? serverId = null,
        bool includeAllFields = false)
    {
        using var serialization = RequestTiming.Current?.Stage("serialize");
        var id = responsePlaylistId ?? playlist.ProtocolId;
        var item = _builder.ConvertPlaylistToJellyfinItem(new ExternalPlaylist
        {
            Id = id,
            Name = PlaylistVirtualizationService.DisplayName(playlist.SourceProviderId, playlist.Name),
            Description = playlist.Description,
            Provider = playlist.SourceProviderId,
            ExternalId = playlist.SourcePlaylistId,
            TrackCount = playlist.TrackCount
        }, httpContexts?.HttpContext?.Request.Query, includeAllFields);
        if (serverId != null) item["ServerId"] = serverId;
        item["RunTimeTicks"] = playlist.DurationMilliseconds * TimeSpan.TicksPerMillisecond;
        item["ChildCount"] = playlist.TrackCount;
        item["Overview"] = playlist.Description ?? "";
        if (httpContexts?.HttpContext?.Request.Query["Fields"].ToString().Split(',', StringSplitOptions.TrimEntries)
            .Contains("RecursiveItemCount", StringComparer.OrdinalIgnoreCase) == true)
            item["RecursiveItemCount"] = playlist.TrackCount;
        item["ProviderIds"] = new Dictionary<string, string> { [playlist.SourceProviderId] = playlist.SourcePlaylistId };
        if (playlist.PlaylistKind != null) item["AllstarrPlaylistKind"] = playlist.PlaylistKind;
        if (playlist.IsAllstarrReadOnly())
        {
            // Apps with an "Add to playlist" list read this instead of asking about each playlist.
            item["AllstarrReadOnly"] = true;
            item["CanDelete"] = false;
        }
        if (playlist.Mix is { } mix)
        {
            item["AllstarrMixKind"] = mix.Kind;
            item["AllstarrMixSection"] = mix.Section;
            // Only mixes that are ready are published as playlists.
            item["AllstarrMixState"] = "ready";
            if (mix.Source != null) item["AllstarrMixSource"] = mix.Source;
            if (mix.UpdatedAt is { } updated) item["DateLastContentAdded"] = updated.UtcDateTime.ToString("O");
        }
        item["DateCreated"] = playlist.CreatedAt.UtcDateTime.ToString("O");
        item["Etag"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{playlist.SnapshotId}:{playlist.SourceRevision}:{playlist.ArtworkReferenceKey}")));
        item["SortName"] = PlaylistSortName(item["Name"]?.ToString() ?? playlist.Name);
        item["ParentId"] = null;
        item["Path"] = $"/virtual/playlists/{playlist.LinkId:N}/playlist.xml";
        item["ImageBlurHashes"] = new Dictionary<string, object>();
        var imageTag = playlist.MixCover is { } cover ? MixCoverImageService.GetTag(cover) : playlist.ArtworkReferenceKey;
        item["ImageTags"] = imageTag == null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["Primary"] = imageTag };
        if (playlist.MixCover != null && new JellyfinItemFields(httpContexts?.HttpContext?.Request.Query, includeAllFields).Includes("PrimaryImageAspectRatio"))
            item["PrimaryImageAspectRatio"] = 1d;
        return item;
    }

    internal async Task<string?> PlaylistsFolderIdAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        if (CachedPlaylistsFolderId(context) is { } cached) return cached;
        if (proxyService == null) return null;
        var folder = await CachedReadAsync<PlaylistFolderCacheEntry>(context, "playlist-folder", async (execution, readToken) =>
        {
            var (body, status) = await proxyService.GetJsonAsync(
                JellyfinItemRoutes.Items(execution.VerifiedBackendPrincipalId) + "&IncludeItemTypes=Playlist&Recursive=true&Limit=1&Fields=ParentId",
                clientHeaders: httpContexts?.HttpContext?.Request.Headers, cancellationToken: readToken);
            using (body)
            {
                if (status == 200 && body?.RootElement.TryGetProperty("Items", out var items) == true)
                    foreach (var item in items.EnumerateArray())
                        if (item.TryGetProperty("ParentId", out var parent))
                        {
                            RememberPlaylistsFolderId(execution, parent.GetString());
                            return new(parent.GetString());
                        }
                return status == 200 ? new(Id: null) : null;
            }
        }, token);
        return folder?.Id;
    }

    private static string PlaylistSortName(string name)
    {
        var sortable = name.Trim().ToLowerInvariant();
        foreach (var word in new[] { "the", "a", "an" })
        {
            if (sortable.StartsWith(word + " ", StringComparison.Ordinal)) sortable = sortable[(word.Length + 1)..];
            sortable = sortable.Replace(" " + word + " ", " ", StringComparison.Ordinal);
            if (sortable.EndsWith(" " + word, StringComparison.Ordinal)) sortable = sortable[..^(word.Length + 1)];
        }
        foreach (var character in new[] { ",", "&", "-", "{", "}", "'" }) sortable = sortable.Replace(character, "", StringComparison.Ordinal);
        foreach (var character in new[] { ".", "+", "%" }) sortable = sortable.Replace(character, " ", StringComparison.Ordinal);
        sortable = System.Text.RegularExpressions.Regex.Replace(sortable, "[0-9]+", match => match.Value.PadLeft(10, '0'));
        // Drops every non-spacing mark, as the backend's own sort names do, so virtual items sort among library items.
        return new string(UnicodeText.Normalize(sortable, System.Text.NormalizationForm.FormD)
            .Where(character => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
    }

    private async Task<string?> ServerIdAsync(ProtocolExecutionContext context) =>
        proxyService == null ? null : await proxyService.GetServerIdAsync(context.BackendInstanceId, context.CancellationToken);

    public Task<IActionResult?> ReadItemsAsync(
        ProtocolExecutionContext context, string id, CancellationToken cancellationToken) =>
        ReadItemsAsync(context, id, null, null, cancellationToken);

    public async Task<IActionResult?> ReadItemsAsync(
        ProtocolExecutionContext context,
        string id,
        IHeaderDictionary? clientHeaders,
        IQueryCollection? clientQuery,
        CancellationToken cancellationToken)
    {
        var playlist = await ReadViewAsync(context, id, cancellationToken);
        if (playlist != null) playlist = await ProjectAsync(playlist, context);
        if (playlist == null) return null;
        return await CreateItemsResponseAsync(
            context, playlist, id, clientHeaders, clientQuery, async () =>
                await ReadViewAsync(context, id, cancellationToken) is { } again ? await ProjectAsync(again, context) : null);
    }

    public async Task<IActionResult?> ReadItemsBySourceAsync(
        ProtocolExecutionContext context,
        string sourceProviderId,
        string sourcePlaylistId,
        string responsePlaylistId,
        IHeaderDictionary? clientHeaders,
        IQueryCollection? clientQuery,
        CancellationToken cancellationToken)
    {
        var playlist = await playlists.ReadBySourceAsync(
            context, sourceProviderId, sourcePlaylistId, cancellationToken);
        if (playlist != null && writablePlaylists != null)
            playlist = (await writablePlaylists.ReadForkAsync(context, playlist.ProtocolId, cancellationToken))?.Playlist ?? playlist;
        if (playlist != null) playlist = await ProjectAsync(playlist, context);
        return playlist == null
            ? null
            : await CreateItemsResponseAsync(
                context, playlist, responsePlaylistId, clientHeaders, clientQuery, async () =>
                    await playlists.ReadBySourceAsync(context, sourceProviderId, sourcePlaylistId, cancellationToken) is { } again
                        ? await ProjectAsync(again, context) : null);
    }

    private async Task<IActionResult> CreateItemsResponseAsync(
        ProtocolExecutionContext context,
        VirtualPlaylistReadModel playlist,
        string responsePlaylistId,
        IHeaderDictionary? clientHeaders,
        IQueryCollection? clientQuery,
        Func<Task<VirtualPlaylistReadModel?>>? readAgain = null)
    {
        using var building = RequestTiming.Current?.Stage("build");
        clientQuery ??= httpContexts?.HttpContext?.Request.Query;
        if (httpContexts?.HttpContext is { } http) http.Items[JellyfinItemFields.PlaylistMembersKey] = true;
        var startIndex = QueryInt(clientQuery, "StartIndex", 0);
        var limit = QueryInt(clientQuery, "Limit", int.MaxValue);
        var tracks = playlist.Tracks.Skip(startIndex).Take(limit).ToArray();
        var externalSongsTask = responseBuilder == null
            ? Task.FromResult<IReadOnlyDictionary<string, Song>>(new Dictionary<string, Song>())
            : ReadExternalSongsAsync(context, tracks);
        var originals = playlist.ProjectionMode is not (PlaylistProjectionMode.Resolved or PlaylistProjectionMode.Target)
            ? null
            : await ReadOriginalItemsAsync(context, tracks, clientHeaders, clientQuery);
        var externalSongs = await externalSongsTask;
        // A matched library song the media server no longer returns would show as unplayable. A few of them are asked
        // about; once one is found gone the playlist is read again and the entry plays from its service copy.
        if (readAgain != null && goneTracks != null && originals != null && playlist.ProjectionMode == PlaylistProjectionMode.Resolved)
        {
            var found = false;
            foreach (var missing in tracks.Where(track => track.RouteKind == TrackRouteKind.Local && !originals.ContainsKey(track.BackendItemId))
                         .Select(track => track.BackendItemId).Distinct(StringComparer.Ordinal).Take(5).ToArray())
                found |= await goneTracks.CheckAsync(context, missing, context.CancellationToken);
            if (found && await readAgain() is { } again)
                return await CreateItemsResponseAsync(context, again, responsePlaylistId, clientHeaders, clientQuery);
        }
        var hasSyntheticItems = playlist.ProjectionMode == PlaylistProjectionMode.Source || tracks.Any(track =>
            track.RouteKind != TrackRouteKind.Local || originals?.ContainsKey(track.BackendItemId) != true);
        if (hasSyntheticItems && originals != null && proxyService != null)
        {
            var nativeServerId = originals.Values.Select(item => item["ServerId"]?.GetValue<string>())
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (nativeServerId != null) proxyService.RememberServerId(context.BackendInstanceId, nativeServerId);
        }
        var serverId = hasSyntheticItems ? await ServerIdAsync(context) : null;
        using var serialization = RequestTiming.Current?.Stage("serialize");
        var items = tracks.Select(track =>
        {
            JsonObject item;
            var native = false;
            var fullExternal = false;
            if (playlist.ProjectionMode is PlaylistProjectionMode.Resolved or PlaylistProjectionMode.Target &&
                track.RouteKind == TrackRouteKind.Local && originals != null &&
                (proxyService != null || track.NativeEntryJson != null))
            {
                var original = track.NativeEntryJson == null
                    ? originals.GetValueOrDefault(track.BackendItemId)
                    : JsonNode.Parse(track.NativeEntryJson) as JsonObject;
                if (original == null)
                {
                    logger?.LogWarning(
                        "Jellyfin no longer returns matched playlist item {BackendItemId}; serving it as unresolved",
                        track.BackendItemId);
                    item = JsonSerializer.SerializeToNode(FallbackItem(track, clientQuery))!.AsObject();
                    item["Id"] = $"{PlaylistVirtualizationService.UnresolvedItemPrefix}{track.BackendItemId}";
                    AddSourceLabels(item, track, track.SourceProviderId, context.Policy?.Preferences);
                    item["LocationType"] = "Virtual";
                    item["PlayAccess"] = "None";
                    item["CanDownload"] = false;
                    item["CanDelete"] = false;
                    item["SupportsSync"] = false;
                    item["HasLyrics"] = false;
                    item["MediaSources"] = new JsonArray();
                }
                else
                {
                    item = (JsonObject)original.DeepClone();
                    native = true;
                }
            }
            else if (playlist.ProjectionMode == PlaylistProjectionMode.Resolved &&
                     track.RouteKind == TrackRouteKind.External && responseBuilder != null)
            {
                var song = externalSongs.GetValueOrDefault(track.BackendItemId) ?? new Song
                {
                    Id = track.BackendItemId,
                    Title = track.Title,
                    Artist = track.Artist,
                    Artists = [track.Artist],
                    Album = track.Album ?? string.Empty,
                    AlbumArtist = track.AlbumArtist,
                    Duration = track.DurationMilliseconds is { } milliseconds
                        ? checked((int)(milliseconds / 1000))
                        : null,
                    IsLocal = false,
                    ExternalProvider = track.RouteProviderId ?? track.SourceProviderId,
                    ExternalId = track.RouteExternalId ?? track.SourceExternalId,
                    ExplicitContentLyrics = ExternalTrackPresentation.Explicitness(track) is { } explicitContent ? explicitContent ? 1 : 0 : null
                };
                fullExternal = true;
                item = JsonSerializer.SerializeToNode(_builder.ConvertPlaylistSongToJellyfinItem(song, context.Policy?.Preferences, playlist.CreatedAt))!.AsObject();
            }
            else
            {
                item = JsonSerializer.SerializeToNode(FallbackItem(track, clientQuery))!.AsObject();
                if (playlist.ProjectionMode == PlaylistProjectionMode.Source ||
                    track.RouteKind != TrackRouteKind.Local)
                {
                    var labelProvider = playlist.ProjectionMode == PlaylistProjectionMode.Source
                        ? track.SourceProviderId
                        : track.RouteProviderId ?? track.SourceProviderId;
                    AddSourceLabels(item, track, labelProvider, context.Policy?.Preferences);
                }
                if (playlist.ProjectionMode == PlaylistProjectionMode.Source)
                {
                    AddSourceIdentity(item, track);
                    item["LocationType"] = "Virtual";
                    item["MediaSources"] = new JsonArray();
                }
                if (track.RouteKind == TrackRouteKind.Unresolved)
                {
                    item["LocationType"] = "Virtual";
                    item["PlayAccess"] = "None";
                    item["CanDownload"] = false;
                    item["CanDelete"] = false;
                    item["SupportsSync"] = false;
                    item["HasLyrics"] = false;
                    item["MediaSources"] = new JsonArray();
                }
            }

            if (!native && track.RouteKind == TrackRouteKind.Local &&
                !string.IsNullOrWhiteSpace(track.SourceProviderId))
            {
                var providerIds = item["ProviderIds"] as JsonObject ?? [];
                item["ProviderIds"] = providerIds;
                providerIds["AllstarrSource"] = track.SourceProviderId;
            }
            if (!native)
            {
                if (!fullExternal || item["ParentId"] == null) item["ParentId"] = responsePlaylistId;
                if (serverId != null) item["ServerId"] = serverId;
                if (!fullExternal) new JellyfinItemFields(clientQuery).Apply(item);
            }
            if (track.OriginalItemId != null) item["OriginalItemId"] = track.OriginalItemId;
            if (track.Reason != null) item["AllstarrReason"] = track.Reason;
            // DateCreated stays the file's or link's date; this is when the song joined the playlist at its service.
            if (track.SourceAddedAt is { } addedAt) item["AllstarrPlaylistAddedAt"] = addedAt.UtcDateTime.ToString("O");
            if (!native && track.RouteKind != TrackRouteKind.Local && ExternalTrackPresentation.Explicitness(track) is { } rating)
                item["OfficialRating"] = rating ? "Explicit" : "Clean";
            item["PlaylistItemId"] = track.NativePlaylistEntryId ??
                (track.SourceEntryId is { } sourceEntryId ? $"allstarr-entry-{sourceEntryId:N}" :
                    $"{playlist.ProtocolId}-entry-{track.SourcePosition}");
            return item;
        }).ToArray();
        logger?.LogInformation(
            "Served injected playlist projection {ResponsePlaylistId} from {ProtocolId}: total={TotalCount}, start={StartIndex}, returned={ReturnedCount}",
            responsePlaylistId,
            playlist.ProtocolId,
            playlist.Tracks.Count,
            startIndex,
            items.Length);
        return new JsonResult(new
        {
            Items = items,
            TotalRecordCount = playlist.Tracks.Count,
            StartIndex = startIndex
        });
    }

    private async Task<IReadOnlyDictionary<string, Song>> ReadExternalSongsAsync(
        ProtocolExecutionContext context,
        IReadOnlyCollection<VirtualPlaylistTrack> tracks)
    {
        using var sources = RequestTiming.Current?.Stage("sources");
        var result = new Dictionary<string, Song>(StringComparer.Ordinal);
        if (providerGateway == null) return result;

        var external = tracks
            .Where(track => track.RouteKind == TrackRouteKind.External &&
                            !string.IsNullOrWhiteSpace(track.RouteProviderId) &&
                            !string.IsNullOrWhiteSpace(track.RouteExternalId))
            .DistinctBy(track => track.BackendItemId)
            .ToArray();
        if (external.Length == 0) return result;
        await using var db = readContexts == null || readCache?.IsEnabled != true ? null :
            await readContexts.CreateDbContextAsync(context.CancellationToken);
        var keys = db == null ? new Dictionary<string, string>() : external.ToDictionary(track => track.BackendItemId,
            track => db.FeedReadKey(context, "library-playlist-song:" + track.RouteProviderId + ":" + track.RouteExternalId));
        // The lookups outlive the page, so the next visit finds what this one didn't wait for.
        var stop = new CancellationTokenSource(SongDetailsLimit);
        var background = ClientApiV2.V2AutoplayReader.Bounded(context, DateTimeOffset.UtcNow.Add(SongDetailsLimit), stop.Token);
        // Every service has places of its own: one that hangs holds up its own songs only.
        var places = external.Select(track => track.RouteProviderId!).Distinct(StringComparer.Ordinal)
            .ToDictionary(provider => provider, _ => new SemaphoreSlim(SongDetailsAtOnce), StringComparer.Ordinal);
        var work = external.ToDictionary(track => track.BackendItemId, track => Task.Run(() => ReadSongAsync(track)), StringComparer.Ordinal);
        var all = Task.WhenAll(work.Values);
        _ = all.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        try { await all.WaitAsync(SongDetailsWait, context.CancellationToken); }
        catch (TimeoutException) { }
        foreach (var (id, read) in work)
            if (read.IsCompletedSuccessfully && read.Result is { } song) result[id] = song;
        return result;

        async Task<Song?> ReadSongAsync(VirtualPlaylistTrack track)
        {
            try
            {
                var key = keys.GetValueOrDefault(track.BackendItemId);
                var entry = key == null ? null : await readCache!.GetAsync<PlaylistSongCacheEntry>(key);
                if (entry == null)
                {
                    var place = places[track.RouteProviderId!];
                    await place.WaitAsync(background.CancellationToken);
                    try
                    {
                        entry = key == null ? await AskAsync(track) : await _readCoalescer.RunAsync(key, async () =>
                        {
                            var found = await readCache!.GetAsync<PlaylistSongCacheEntry>(key) ?? await AskAsync(track);
                            if (found != null) await readCache.SetAsync(key, found, TimeSpan.FromMinutes(10));
                            return found;
                        }, background.CancellationToken);
                    }
                    finally { place.Release(); }
                }
                if (entry == null) return null;
                entry.Song.PreciseDuration = entry.DurationTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null;
                return entry.Song;
            }
            catch (OperationCanceledException) when (background.CancellationToken.IsCancellationRequested) { return null; }
            catch (Exception exception)
            {
                logger?.LogWarning(exception,
                    "Could not hydrate a {ProviderId} virtual playlist track", track.RouteProviderId);
                return null;
            }
        }

        async Task<PlaylistSongCacheEntry?> AskAsync(VirtualPlaylistTrack track) =>
            await providerGateway.GetSongAsync(background, track.RouteProviderId!, track.RouteExternalId!) is { } song
                ? new(song, song.PreciseDuration?.Ticks) : null;
    }

    private async Task<IReadOnlyDictionary<string, JsonObject>> ReadOriginalItemsAsync(
        ProtocolExecutionContext context,
        IReadOnlyList<VirtualPlaylistTrack> tracks,
        IHeaderDictionary? clientHeaders,
        IQueryCollection? clientQuery)
    {
        var originals = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var track in tracks.Where(track => track.RouteKind == TrackRouteKind.Local && track.NativeEntryJson != null))
            if (JsonNode.Parse(track.NativeEntryJson!) is JsonObject item)
                originals.TryAdd(track.BackendItemId, item);
        var ids = tracks
            .Where(track => track.RouteKind == TrackRouteKind.Local && !originals.ContainsKey(track.BackendItemId))
            .Select(track => track.BackendItemId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0 || proxyService == null) return originals;

        var batches = await Task.WhenAll(ids.Chunk(100).Select(async batch =>
        {
            var query = new Dictionary<string, string>
            {
                ["Ids"] = string.Join(',', batch),
                ["UserId"] = context.VerifiedBackendPrincipalId,
                ["Recursive"] = "true",
                ["EnableImages"] = "true",
                ["EnableUserData"] = "true",
                ["Fields"] = FullItemFields,
                ["Limit"] = batch.Length.ToString(CultureInfo.InvariantCulture)
            };
            foreach (var name in new[] { "api_key", "access_token", "ApiKey" })
                if (clientQuery?.TryGetValue(name, out var value) == true && !string.IsNullOrWhiteSpace(value))
                    query[name] = value.ToString();

            var (body, statusCode) = await proxyService!.GetJsonAsync("Items", query, clientHeaders);
            using (body)
            {
                if (statusCode is < 200 or >= 300 || body == null ||
                    !body.RootElement.TryGetProperty("Items", out var items))
                    throw new InvalidOperationException(
                        $"Jellyfin item hydration failed with status {statusCode}.");
                return items.EnumerateArray()
                    .Select(item => JsonNode.Parse(item.GetRawText())!.AsObject())
                    .ToArray();
            }
        }));

        foreach (var item in batches.SelectMany(batch => batch).Where(item => item["Id"] is JsonValue))
            originals[item["Id"]!.GetValue<string>()] = item;
        return originals;
    }

    private static void AddSourceLabels(JsonObject item, VirtualPlaylistTrack track, string? provider, ListeningPreferences? preferences)
    {
        item["Name"] = ExternalTrackPresentation.Title(track.Title, ExternalTrackPresentation.Explicitness(track) == true, preferences);
        foreach (var name in new[] { "Album", "AlbumArtist" })
            Label(item, name, preferences);
        if (item["Artists"] is JsonArray artists)
            for (var index = 0; index < artists.Count; index++)
                if (artists[index] is JsonValue value && value.TryGetValue<string>(out var artist))
                    artists[index] = ExternalTrackPresentation.Name(artist, preferences);
        foreach (var collectionName in new[] { "ArtistItems", "AlbumArtists" })
            if (item[collectionName] is JsonArray values)
                foreach (var value in values.OfType<JsonObject>())
                    Label(value, "Name", preferences);

        if (!string.IsNullOrWhiteSpace(provider))
        {
            var providerIds = item["ProviderIds"] as JsonObject ?? [];
            item["ProviderIds"] = providerIds;
            providerIds["AllstarrSource"] = provider;
        }
    }

    private Task<VirtualPlaylistReadModel> ProjectAsync(VirtualPlaylistReadModel playlist, ProtocolExecutionContext context) =>
        CleanOnlyPlaylistProjection.ApplyAsync(playlist, context, providerGateway,
            cleanContent != null && httpContexts?.HttpContext is { } http ? id => cleanContent.AllowsAsync(http, id) : null,
            cleanContent?.Counterparts);

    private static void AddSourceIdentity(JsonObject item, VirtualPlaylistTrack track)
    {
        if (track.OriginalItemId != null) item["OriginalItemId"] = track.OriginalItemId;
        if (ExternalTrackPresentation.Explicitness(track) is { } rating && track.RouteKind != TrackRouteKind.Local)
            item["OfficialRating"] = rating ? "Explicit" : "Clean";
        if (track.SourceIdentity is not { } identity) return;
        var providerIds = item["ProviderIds"] as JsonObject ?? [];
        item["ProviderIds"] = providerIds;
        providerIds["AllstarrSourceHash"] = identity.ExternalIdHash;
        providerIds["AllstarrSourceRevision"] = identity.SourceRevision;
        if (identity.ExternalId != null) providerIds[identity.ProviderId] = identity.ExternalId;
        if (track.SourceMetadata?.Isrc != null) providerIds["ISRC"] = track.SourceMetadata.Isrc;
    }

    private static void Label(JsonObject item, string name, ListeningPreferences? preferences)
    {
        if (item[name] is JsonValue value && value.TryGetValue<string>(out var text))
            item[name] = ExternalTrackPresentation.Name(text, preferences);
    }

    private Dictionary<string, object?> FallbackItem(VirtualPlaylistTrack track, IQueryCollection? query)
    {
        var item = _builder.ConvertSongToJellyfinItem(new Song
        {
            Id = track.BackendItemId,
            Title = track.Title,
            Artist = track.Artist,
            Artists = track.SourceMetadata?.Artists is { Count: > 0 } artists ? artists.ToList() : [track.Artist],
            Album = track.Album ?? string.Empty,
            AlbumArtist = track.AlbumArtist,
            Track = track.SourcePosition + 1,
            IsLocal = true,
            ExplicitContentLyrics = track.RouteKind == TrackRouteKind.Local ? null : ExternalTrackPresentation.Explicitness(track) is { } rating ? rating ? 1 : 0 : null
        }, null, query);
        item["RunTimeTicks"] = (track.DurationMilliseconds ?? 0) * TimeSpan.TicksPerMillisecond;
        item["UserData"] = UserData(track.BackendItemId);
        item["ImageTags"] = track.CoverArtReference == null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["Primary"] = track.CoverArtReference };
        return item;
    }

    private static int QueryInt(IQueryCollection? query, string name, int fallback) =>
        query?.TryGetValue(name, out var value) == true &&
        int.TryParse(value, out var parsed) && parsed >= 0
            ? parsed
            : fallback;

    private static Dictionary<string, object> UserData(string id) => new()
    {
        ["ItemId"] = id,
        ["Key"] = id,
        ["PlaybackPositionTicks"] = 0L,
        ["PlayCount"] = 0,
        ["IsFavorite"] = false,
        ["Played"] = false
    };
}
