using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Favorites;

public sealed class FavoriteViewReader(IDbContextFactory<AllstarrDbContext> factory)
{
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
                                state.IsFavorite && accepted.Operation == FavoriteOperation.Favorite
                          orderby accepted.CreatedAt descending, state.Id
                          select new { state.ItemId, state.DisplayMetadataJson, accepted.CreatedAt, state.LastEventId })
            .ToArrayAsync(cancellationToken);
        var fingerprint = FavoriteOwner.Fingerprint(user);
        var result = new List<FavoriteViewItem>();
        foreach (var row in rows)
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
