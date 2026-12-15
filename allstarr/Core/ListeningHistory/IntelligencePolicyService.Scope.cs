using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Intelligence;

/// <summary>
/// The scope checks every build uses: listening-history imports, intake tokens, retention and playback signals call
/// them. The policy service itself is registered only in the development profile.
/// </summary>
public sealed partial class IntelligencePolicyService
{
    internal static void ValidateScope(IntelligenceScope s)
    {
        if (s.OwnerUserId == Guid.Empty || s.Protocol is not ("jellyfin" or "subsonic") ||
            string.IsNullOrWhiteSpace(s.BackendInstanceId)) throw new ArgumentException("The intelligence scope is invalid.");
    }
    internal static IQueryable<IntelligencePolicyRecord> Query(AllstarrDbContext db, IntelligenceScope s) => db.IntelligencePolicies.Where(x => x.OwnerUserId == s.OwnerUserId && x.Protocol == s.Protocol && x.BackendInstanceId == s.BackendInstanceId);
    internal static Task<bool> OwnsBackendAsync(AllstarrDbContext db, IntelligenceScope scope,
        CancellationToken cancellationToken) => db.Users.AsNoTracking().AnyAsync(item =>
            item.Id == scope.OwnerUserId && item.Enabled && item.BackendType == scope.Protocol &&
            item.BackendInstanceId == scope.BackendInstanceId,
            cancellationToken);
    internal static DateTimeOffset? RetentionCutoff(DateTimeOffset now, int days) =>
        days == 0 ? null : now.AddDays(-days);
}
