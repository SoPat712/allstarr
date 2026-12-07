using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Wanted;

/// <summary>A synced playlist's song that no service can play now.</summary>
public sealed record WantedPlaylistMiss(Guid ExternalSnapshotId, string Title, IReadOnlyList<string> Artists, string? Album,
    TrackMatchState? MatchState);

/// <summary>One synced playlist as published: the songs nothing can play and the ones that play.</summary>
public sealed record WantedPlaylist(Guid PlaylistLinkId, string Name, IReadOnlyList<WantedPlaylistMiss> Missing,
    IReadOnlySet<Guid> Playable);

public interface IWantedPlaylistSource
{
    Task<IReadOnlyList<WantedPlaylist>> ReadAsync(Guid owner, CancellationToken token);
}

/// <summary>Reads a listener's synced playlists from their published projections, the same rows the playlist pages show.</summary>
public sealed class ProjectedWantedPlaylists(IDbContextFactory<AllstarrDbContext> factory, DurablePlaylistProjectionReader projections)
    : IWantedPlaylistSource
{
    public async Task<IReadOnlyList<WantedPlaylist>> ReadAsync(Guid owner, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var links = await db.PlaylistLinks.AsNoTracking().Where(item => item.OwnerUserId == owner && item.Enabled)
            .Select(item => new { item.Id, item.SourceProviderId, item.SourcePlaylistId }).ToArrayAsync(token);
        // A feed the service rewrites every week would fill the list with songs nobody asked for.
        var ids = links.Where(link => PlaylistSourceKinds.Classify(link.SourceProviderId, link.SourcePlaylistId, null, null) != PlaylistSourceKinds.Feed)
            .Select(link => link.Id).ToArray();
        if (ids.Length == 0) return [];
        var published = await projections.ReadByLinkIdsAsync(owner, ids, token, owner);
        return published.Values.Select(projection => new WantedPlaylist(projection.LinkId, projection.Name,
            projection.Entries.Where(entry => entry.RouteKind is not ("local" or "external")).DistinctBy(entry => entry.ExternalSnapshotId)
                .Select(entry => new WantedPlaylistMiss(entry.ExternalSnapshotId, entry.Title, entry.Artists, entry.Album, entry.MatchState)).ToArray(),
            projection.Entries.Where(entry => entry.RouteKind is "local" or "external").Select(entry => entry.ExternalSnapshotId).ToHashSet()))
            .ToArray();
    }
}
