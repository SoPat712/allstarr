using allstarr.Core.Protocols;
using System.Text.Json;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Favorites;

public sealed class FavoriteViewReader(IDbContextFactory<AllstarrDbContext> factory)
{
    internal static IEqualityComparer<string> ItemComparer(IReadOnlyList<FavoriteViewItem> view) =>
        ItemComparer(view.Any(item => item.SharedScope));

    internal static IEqualityComparer<string> ItemComparer(bool sharedScope) =>
        sharedScope ? SharedItemComparer.Instance : StringComparer.Ordinal;

    private sealed class SharedItemComparer : IEqualityComparer<string>
    {
        internal static readonly SharedItemComparer Instance = new();
        public bool Equals(string? first, string? second) => first == second || first != null && second != null &&
            FavoriteLinkScope.Key(first) is { } key && key == FavoriteLinkScope.Key(second);
        public int GetHashCode(string value) => FavoriteLinkScope.Key(value)?.GetHashCode() ?? StringComparer.Ordinal.GetHashCode(value);
    }

    private static ProtocolExecutionContext? RequestExecution(HttpContext http)
    {
        var execution = http.GetProtocolExecutionContext();
        if (execution == null) return null;
        var requestedUsers = new[] { http.Request.RouteValues.GetValueOrDefault("userId")?.ToString(),
            http.Request.Query["UserId"].ToString() };
        return requestedUsers.Any(user => !string.IsNullOrEmpty(user) && user != execution.VerifiedBackendPrincipalId)
            ? null : execution;
    }

    public Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadHeartTimesForRequestAsync(HttpContext http,
        IReadOnlyCollection<string> itemIds) =>
        RequestExecution(http) is { } execution
            ? ReadHeartTimesAsync(execution, itemIds, http.RequestAborted)
            : Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset>>(new Dictionary<string, DateTimeOffset>());

    // When the listener's current heart on each item was set through Allstarr. Items whose heart
    // came from elsewhere, or whose last recorded action was an unheart, have no time.
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadHeartTimesAsync(ProtocolExecutionContext execution,
        IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken = default)
    {
        var ids = itemIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0 || execution.Principal is not { } principal || execution.Actor?.EffectiveUserId is not { } userId)
            return new Dictionary<string, DateTimeOffset>();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await (from user in db.Users.AsNoTracking()
                          join state in db.Set<FavoriteStateRecord>().AsNoTracking() on user.Id equals state.OwnerUserId
                          join accepted in db.Set<FavoriteEventRecord>().AsNoTracking() on state.LastEventId equals accepted.Id
                          where user.Id == userId && user.Enabled && user.BackendType == principal.BackendType &&
                                user.BackendInstanceId == execution.BackendInstanceId &&
                                user.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                                state.Protocol == principal.BackendType && state.BackendInstanceId == execution.BackendInstanceId &&
                                state.IsFavorite && ids.Contains(state.ItemId) &&
                                accepted.OwnerUserId == userId && accepted.Protocol == state.Protocol &&
                                accepted.BackendInstanceId == state.BackendInstanceId && accepted.ItemId == state.ItemId &&
                                accepted.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                                accepted.Operation == FavoriteOperation.Favorite
                          select new { state.ItemId, accepted.CreatedAt })
            .ToArrayAsync(cancellationToken);
        return rows.GroupBy(row => row.ItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(row => row.CreatedAt), StringComparer.Ordinal);
    }

    public Task<IReadOnlyList<FavoriteViewItem>> ReadForRequestAsync(HttpContext http)
    {
        if (RequestExecution(http) is not { } execution) return Task.FromResult<IReadOnlyList<FavoriteViewItem>>([]);
        if (http.Items[typeof(FavoriteViewReader)] is Task<IReadOnlyList<FavoriteViewItem>> cached) return cached;
        var read = ReadAsync(execution, http.RequestAborted);
        http.Items[typeof(FavoriteViewReader)] = read;
        return read;
    }

    public async Task<IReadOnlyList<FavoriteViewItem>> ReadAsync(ProtocolExecutionContext execution,
        CancellationToken cancellationToken = default)
    {
        if (execution.Principal is not { } principal || execution.Actor?.EffectiveUserId is not { } userId) return [];
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId && item.Enabled &&
            item.BackendType == principal.BackendType && item.BackendInstanceId == execution.BackendInstanceId &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId, cancellationToken);
        if (user == null) return [];
        var rows = await (from state in db.Set<FavoriteStateRecord>().AsNoTracking()
                          join accepted in db.Set<FavoriteEventRecord>() on state.LastEventId equals accepted.Id
                          where state.OwnerUserId == userId && state.Protocol == principal.BackendType &&
                                state.BackendInstanceId == execution.BackendInstanceId &&
                                accepted.OwnerUserId == userId && accepted.Protocol == state.Protocol &&
                                accepted.BackendInstanceId == state.BackendInstanceId && accepted.ItemId == state.ItemId &&
                                accepted.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                                accepted.Operation == (state.IsFavorite ? FavoriteOperation.Favorite : FavoriteOperation.Unfavorite)
                          orderby accepted.CreatedAt descending, state.Id
                          select new { state.ItemId, state.DisplayMetadataJson, accepted.CreatedAt, state.IsFavorite, state.LastEventId })
            .ToArrayAsync(cancellationToken);
        var fingerprint = FavoriteLinkScope.Fingerprint(user);
        var member = await FavoriteLinkScope.MemberAsync(db, user, cancellationToken);
        if (member != null)
        {
            var handovers = await db.AuditEvents.AsNoTracking().Where(item => item.ActorUserId == userId &&
                item.Action == "promotion.favorite-moved" && item.Outcome == "succeeded").Select(item => item.DetailsJson).ToArrayAsync(cancellationToken);
            var moved = new HashSet<(FavoriteResourceKey Key, string Version)>();
            foreach (var handover in handovers)
            {
                using var details = JsonDocument.Parse(handover);
                if (!details.RootElement.TryGetProperty("Versions", out var versions) || versions.ValueKind != JsonValueKind.Object) continue;
                foreach (var version in versions.EnumerateObject())
                    if (version.Value.ValueKind == JsonValueKind.String && FavoriteLinkScope.Key(version.Name) is { } key)
                        moved.Add((key, version.Value.GetString()!));
            }
            var link = await db.Set<ProviderFavoriteLinkRecord>().AsNoTracking().SingleAsync(item => item.Id == member.LinkId, cancellationToken);
            var shared = await db.Set<LinkedProviderFavoriteStateRecord>().AsNoTracking().Where(item => item.LinkId == member.LinkId).ToArrayAsync(cancellationToken);
            var scope = $"{fingerprint}:{member.LinkId:N}";
            var values = new Dictionary<FavoriteResourceKey, (DateTimeOffset FavoritedAt, string Version)>();
            if (link.CompletedAt == null)
                foreach (var original in await FavoriteLinkScope.BaselineAsync(db, member.LinkId, cancellationToken))
                    if (FavoriteLinkScope.Key(original.ItemId) is { } key) values.TryAdd(key, (link.CreatedAt, $"{scope}:0"));
            foreach (var state in shared)
            {
                var key = new FavoriteResourceKey(state.ProviderId, state.ResourceKind, state.ExternalId);
                if (state.IsFavorite) values[key] = (state.EffectiveAt, $"{scope}:{state.LifecycleVersion}");
                else values.Remove(key);
            }
            return ProjectAlbums(values.Where(item => !moved.Contains((item.Key, item.Value.Version))).OrderByDescending(item => item.Value.FavoritedAt).ThenBy(item => item.Key.ProviderId, StringComparer.Ordinal)
                .ThenBy(item => item.Key.Kind, StringComparer.Ordinal).ThenBy(item => item.Key.ExternalId, StringComparer.Ordinal).Select(pair =>
                {
                    var own = rows.FirstOrDefault(item => FavoriteLinkScope.Key(item.ItemId) == pair.Key);
                    var id = own?.ItemId ?? pair.Key.ItemId;
                    var resource = FavoriteDisplaySnapshot.Resource(id)!;
                    return new FavoriteViewItem(id, resource, pair.Value.FavoritedAt, FavoriteDisplaySnapshot.Read(id, own?.DisplayMetadataJson)
                        ?? FavoriteDisplaySnapshot.Placeholder(id, resource.ResourceKind))
                    { SharedScope = true, HandoverVersion = pair.Value.Version };
                }).ToArray());
        }
        var result = new List<FavoriteViewItem>();
        foreach (var row in rows.Where(item => item.IsFavorite))
        {
            if (FavoriteDisplaySnapshot.Resource(row.ItemId) is not { } resource) continue;
            result.Add(new(row.ItemId, resource, row.CreatedAt, FavoriteDisplaySnapshot.Read(row.ItemId, row.DisplayMetadataJson)
                ?? FavoriteDisplaySnapshot.Placeholder(row.ItemId, resource.ResourceKind))
            { HandoverVersion = $"{fingerprint}:{row.LastEventId:N}" });
        }
        return ProjectAlbums(result);
    }

    private static IReadOnlyList<FavoriteViewItem> ProjectAlbums(IReadOnlyList<FavoriteViewItem> items)
    {
        var albums = items.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Album)
            .ToDictionary(item => item.Album(), item => item);
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in albums.Keys.GroupBy(MusicAlbumReleases.FamilyKey).SelectMany(group => MusicAlbumReleases.Partition(group)).Where(group => group.Count > 1))
        {
            var chosen = group.Select(album => albums[album]).OrderBy(item => item.FavoritedAt)
                .ThenBy(item => item.ItemId, StringComparer.Ordinal).First();
            foreach (var album in group.Where(album => album.Id != chosen.ItemId)) hidden.Add(album.Id);
        }
        var labels = albums.Keys.Where(album => !hidden.Contains(album.Id)).GroupBy(MusicAlbumReleases.FamilyKey)
            .SelectMany(group => MusicAlbumReleases.Collapse(group))
            .ToDictionary(album => album.Id, album => album.Title, StringComparer.Ordinal);
        return items.Where(item => !hidden.Contains(item.ItemId)).Select(item => labels.TryGetValue(item.ItemId, out var title)
            ? item with { Display = item.Display with { Title = title } } : item).ToArray();
    }
}
