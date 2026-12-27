using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>
/// Allstarr's own versioned documents among the metadata snapshots, such as people's answers about artists and albums.
/// Versions count per person and key, and the newest one stands.
/// </summary>
internal static class AllstarrSnapshots
{
    internal static Task<ExternalMetadataSnapshotRecord?> LatestAsync(AllstarrDbContext db, Guid owner, string kind, string key, CancellationToken token) =>
        db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner && item.ProviderId == "allstarr" &&
            item.ResourceKind == kind && item.ExternalIdHash == key).OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(token);

    /// <summary>The newest document under a household key, whoever saved it.</summary>
    internal static Task<ExternalMetadataSnapshotRecord?> LatestHouseholdAsync(AllstarrDbContext db, string kind, string key, CancellationToken token) =>
        db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ProviderId == "allstarr" && item.ResourceKind == kind &&
            item.ExternalIdHash == key).OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
            .FirstOrDefaultAsync(token);

    /// <summary>
    /// The newest document under each of several keys, in one read: <paramref name="owner"/>'s own under
    /// <paramref name="personal"/> keys, whoever's is newest under <paramref name="household"/> ones.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string>> LatestPayloadsAsync(AllstarrDbContext db, Guid owner, string kind,
        IReadOnlyCollection<string> personal, IReadOnlyCollection<string> household, CancellationToken token)
    {
        var hashes = personal.Concat(household).Distinct(StringComparer.Ordinal).ToArray();
        var rows = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ProviderId == "allstarr" &&
                item.ResourceKind == kind && hashes.Contains(item.ExternalIdHash))
            .Select(item => new { item.OwnerUserId, item.ExternalIdHash, item.RetrievedAt, item.SnapshotVersion, item.PayloadJson })
            .ToArrayAsync(token);
        var shared = household.ToHashSet(StringComparer.Ordinal);
        return rows.Where(row => row.OwnerUserId == owner || shared.Contains(row.ExternalIdHash))
            .GroupBy(row => row.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(row => row.RetrievedAt)
                .ThenByDescending(row => row.SnapshotVersion).First().PayloadJson, StringComparer.Ordinal);
    }

    internal static async Task SaveAsync<T>(AllstarrDbContext db, ProtocolExecutionContext context, string kind, string key, T payload,
        string revision, ExternalMetadataSnapshotRecord? previous, DateTimeOffset now, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(payload);
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = context.RequireActor().EffectiveUserId!.Value,
            Protocol = context.Protocol.ToString().ToLowerInvariant(),
            BackendInstanceId = context.BackendInstanceId,
            BackendPrincipalId = context.VerifiedBackendPrincipalId,
            ProviderId = "allstarr",
            ResourceKind = kind,
            ExternalIdHash = key,
            SnapshotVersion = (previous?.SnapshotVersion ?? 0) + 1,
            ProviderRevision = revision,
            PayloadJson = json,
            PayloadSha256 = CanonicalCatalogKeys.Hash(json),
            CorrelationId = context.CorrelationId,
            RetrievedAt = now
        });
        await db.SaveChangesAsync(token);
    }
}
