using allstarr.Core.Capabilities;
using allstarr.Core.Playlists;
using allstarr.Core.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

public sealed partial class PlaylistLinksController
{
    private bool CanDiscoverPlaylists(string providerId) => providerRegistry.TryGet(providerId, out var source) &&
        source!.Capabilities.Any(item => item.Capability == ProviderCapabilityKind.Playlist && item.SupportsPlaylistDiscovery);

    [HttpPost("resolve-url")]
    public Task<IActionResult> ResolveUrl([FromBody] ResolvePlaylistUrlRequest request, CancellationToken cancellationToken) =>
        Execute(async session =>
        {
            if (string.IsNullOrWhiteSpace(request.Url))
                return BadRequest(new { error = "No source can read this link.", reasonCode = "no-source" });
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var accounts = await db.ProviderAccounts.AsNoTracking().Where(item => item.Enabled &&
                    (item.OwnerUserId == null || item.OwnerUserId == session.AllstarrUserId))
                .ToListAsync(cancellationToken);
            var actor = new ProviderActorContext(ProviderActorKind.User, session.AllstarrUserId,
                new ProviderBackendPrincipal(session.BackendType.ToLowerInvariant(), session.BackendInstanceId, session.UserId));
            var preview = await new PlaylistUrlResolver(providerRegistry, providerRouter, effectivePolicies)
                .PreviewAsync(request.Url, actor, accounts, HttpContext.TraceIdentifier, cancellationToken);
            var resolved = preview.Resolution;
            if (preview.Unavailable) return Conflict(new { error = preview.Error, reasonCode = preview.ErrorCode });
            if (preview.ErrorCode != null) return BadRequest(new { error = preview.Error, reasonCode = preview.ErrorCode });
            if (preview.ReadError != null)
                return DiscoveryFailure(preview.ReadError, resolved.Source!.Id, resolved.ProviderAccountId);
            var playlist = preview.Playlist!;
            Response.Headers.CacheControl = "no-store";
            return Ok(new
            {
                source = new { id = resolved.Source!.Id, displayName = resolved.Source.DisplayName },
                kind = "playlist",
                id = resolved.Resource!.Value,
                providerAccountId = preview.ProviderAccountId,
                title = playlist.Name,
                owner = playlist.Owner.DisplayName ?? playlist.Owner.ProviderUserId,
                trackCount = playlist.TrackCount,
                artworkUrl = playlist.Artwork == null ? null : SourceArtworkUrl(preview.ProviderAccountId,
                    resolved.Source.Id, resolved.Resource.Value) + $"?revision={Uri.EscapeDataString(playlist.SourceRevision)}"
            });
        });
}

public sealed record ResolvePlaylistUrlRequest(string Url);
