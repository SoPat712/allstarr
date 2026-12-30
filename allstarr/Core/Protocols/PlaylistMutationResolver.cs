using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Protocols;

public sealed record PlaylistMutationRoute(bool Writable, string? TargetPlaylistId);

/// <summary>Finds the media server's playlist a change to one of Allstarr's goes to, and whether this listener may make it.</summary>
public interface IPlaylistMutationResolver
{
    Task<PlaylistMutationRoute?> ResolveAsync(
        ProtocolExecutionContext context,
        string protocolId,
        CancellationToken cancellationToken = default);
}

public sealed class PlaylistMutationResolver(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IBackendPlaylistTargetResolver? targets = null,
    PersonalMixService? personalMixes = null,
    SmartPlaylistService? smartPlaylists = null) : IPlaylistMutationResolver
{
    public async Task<PlaylistMutationRoute?> ResolveAsync(
        ProtocolExecutionContext context,
        string protocolId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!PlaylistVirtualizationService.TryParseProtocolId(protocolId, out var linkId) ||
            context.Actor?.EffectiveUserId is not { } userId)
        {
            return null;
        }

        string[] targetProtocols = context.Protocol == ProtocolKind.Jellyfin ? ["jellyfin"] : ["subsonic", "opensubsonic", "navidrome"];
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == linkId &&
            (item.OwnerUserId == userId || item.TargetPlaylistId != null) &&
            item.TargetBackendInstanceId == context.BackendInstanceId &&
            targetProtocols.Contains(item.TargetProtocol) &&
            item.Enabled,
            cancellationToken);
        // Mixes and smart playlists are Allstarr's own: apps see them but cannot change them, and are told so.
        if (link == null) return await OwnReadOnlyAsync(context, linkId, cancellationToken) ? new PlaylistMutationRoute(false, null) : null;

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
        return new PlaylistMutationRoute(
            writable,
            writable ? link.TargetPlaylistId!.Trim() : null);
    }

    private async Task<bool> OwnReadOnlyAsync(ProtocolExecutionContext context, Guid id, CancellationToken token) =>
        smartPlaylists != null && await smartPlaylists.IsOwnPlaylistAsync(context, id, token) ||
        personalMixes != null && (await personalMixes.PublishedAsync(context, token, id, summariesOnly: true)).Count > 0;
}
