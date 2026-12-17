using allstarr.Core.Identity;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>What the dashboard does to let the library index read a Subsonic library: the page to open and the call it makes.</summary>
public sealed record SubsonicLibraryAccessAction(string Kind, string Href, string Method, string Route);

/// <summary>
/// Whether the library index can read the signed-in listener's Subsonic library. A Subsonic server answers only to a
/// listener's own password, and version 2 and setup never stored one: Subsonic clients sent their own with every request.
/// Allstarr keeps a password, encrypted, only when that listener allows it, so until then the index waits.
/// <c>State</c> is "ready" or "waiting_for_subsonic_access"; <c>Reason</c> is "subsonic_access_not_granted" while waiting.
/// </summary>
public sealed record SubsonicLibraryAccessStatus(
    string State,
    string? Reason,
    string? Message,
    bool SignedInListenerHasAccess,
    int ListenersWithAccess,
    int Listeners,
    SubsonicLibraryAccessAction? Action)
{
    public const string Ready = "ready";
    public const string Waiting = "waiting_for_subsonic_access";
    public const string NotGranted = "subsonic_access_not_granted";

    /// <summary>Reads the status for a Subsonic deployment; null on any other backend, where no grant is needed.</summary>
    public static async Task<SubsonicLibraryAccessStatus?> ReadAsync(AllstarrDbContext db, string backendType, Guid userId,
        CancellationToken cancellationToken)
    {
        if (!backendType.Equals("subsonic", StringComparison.OrdinalIgnoreCase)) return null;
        var listeners = await db.Users.AsNoTracking().Where(item => item.Enabled && item.BackendType == "subsonic")
            .Select(item => item.Id).ToListAsync(cancellationToken);
        var granted = (await db.SecretReferences.AsNoTracking()
                .Where(item => item.UserId.HasValue && listeners.Contains(item.UserId.Value) &&
                               item.Purpose == BackendCredentialScope.SubsonicPurpose && item.RevokedAt == null)
                .Select(item => item.UserId!.Value).ToListAsync(cancellationToken))
            .ToHashSet();
        var mine = granted.Contains(userId);
        return new(
            mine ? Ready : Waiting,
            mine ? null : NotGranted,
            mine ? null : LibraryIndexDiagnostics.SubsonicAccessMessage,
            mine,
            granted.Count,
            listeners.Count,
            mine ? null : new("grant_subsonic_access", LibraryIndexDiagnostics.SubsonicAccessHref, "POST", "/api/admin/auth/playlist-consent"));
    }
}
