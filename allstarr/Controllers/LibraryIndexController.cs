using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/library-index")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class LibraryIndexController(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IBackendLibraryAccessResolver libraryAccess) : ControllerBase
{
    [HttpGet("counts")]
    public async Task<IActionResult> Counts([FromQuery] string? backendLibraryId, CancellationToken cancellationToken)
    {
        if (!TrySession(out var session, out var error)) return error!;
        backendLibraryId = NormalizeBackendLibrary(backendLibraryId);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var backendType = session!.BackendType.Trim().ToLowerInvariant();
        var identity = await db.Users.AsNoTracking().Where(item => item.Enabled && item.IsAdmin &&
            item.Id == session.AllstarrUserId && item.BackendType == backendType &&
            item.BackendInstanceId == session.BackendInstanceId && item.BackendPrincipalId == session.UserId)
            .OrderByDescending(item => item.LastSeenAt).FirstOrDefaultAsync(cancellationToken);
        if (identity == null) return StatusCode(403, new { error = "The linked backend identity is unavailable" });
        var access = await libraryAccess.ResolveUserAsync(session.AllstarrUserId!.Value, cancellationToken);
        var protocol = backendType == "jellyfin" ? "jellyfin" : "subsonic";
        var tracks = LibraryTrackAccess.Query(db, access).Where(item => item.BackendInstanceId == identity.BackendInstanceId && item.Protocol == protocol);
        if (backendLibraryId != null) tracks = tracks.Where(item => item.BackendLibraryId == backendLibraryId);
        var count = await tracks.Select(item => item.BackendItemId).Distinct().CountAsync(cancellationToken);
        var lastIndexedAt = await tracks.MaxAsync(item => (DateTimeOffset?)item.IndexedAt, cancellationToken);
        var recentScans = await db.AuditEvents.AsNoTracking().Where(item => item.ActorUserId == session.AllstarrUserId && item.Category == "library-index" &&
                item.Action == "scan.completed")
            .OrderByDescending(item => item.CreatedAt).Take(100).ToListAsync(cancellationToken);
        object? scan = null;
        foreach (var latestScan in recentScans)
        {
            using var details = JsonDocument.Parse(latestScan.DetailsJson);
            var root = details.RootElement;
            if (root.TryGetProperty("BackendLibraryId", out var scope) && scope.GetString() == backendLibraryId &&
                root.TryGetProperty("BackendInstanceId", out var backend) && backend.GetString() == identity.BackendInstanceId)
            {
                scan = new
                {
                    seen = root.GetProperty("Seen").GetInt32(),
                    indexed = root.GetProperty("Indexed").GetInt32(),
                    skippedPathless = root.GetProperty("SkippedPathless").GetInt32(),
                    skippedMalformed = root.GetProperty("SkippedMalformed").GetInt32(),
                    pages = root.GetProperty("Pages").GetInt32(),
                    completedAt = latestScan.CreatedAt
                };
                break;
            }
        }
        return Ok(new { backendLibraryId, backendInstanceId = identity.BackendInstanceId, trackCount = count, lastIndexedAt, latestScan = scan });
    }

    private bool TrySession(out AdminAuthSession? session, out IActionResult? error)
    {
        session = null; error = null;
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) || value is not AdminAuthSession authenticated)
        { error = Unauthorized(new { error = "Authentication required" }); return false; }
        if (!authenticated.IsAdministrator)
        { error = StatusCode(403, new { error = "Administrator access required" }); return false; }
        if (!authenticated.AllstarrUserId.HasValue)
        { error = StatusCode(403, new { error = "The backend identity is not linked to an Allstarr user" }); return false; }
        session = authenticated; return true;
    }

    private static string? NormalizeBackendLibrary(string? backendLibraryId) =>
        string.IsNullOrWhiteSpace(backendLibraryId) ? null : backendLibraryId.Trim();
}
