using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class TrackMatchCommandService
{
    public async Task<ExternalMetadataSnapshotRecord> CaptureSnapshotAsync(
        ProtocolExecutionContext context,
        ExternalSnapshotInput input,
        CancellationToken cancellationToken = default)
    {
        var (principal, actor) = PersistenceGuard.Require(context);
        ValidateHash(input.ExternalIdHash, nameof(input.ExternalIdHash));
        ValidateHash(input.PayloadSha256, nameof(input.PayloadSha256));
        if (input.SnapshotVersion <= 0 ||
            string.IsNullOrWhiteSpace(input.ProviderRevision) ||
            string.IsNullOrWhiteSpace(input.ResourceKind))
            throw new ArgumentException(
                "Snapshot version, provider revision, and resource kind are required.",
                nameof(input));
        PersistenceGuard.ValidateSafeJson(input.PayloadJson, nameof(input.PayloadJson));
        var providerId = input.ProviderId.Trim().ToLowerInvariant();
        if (input.ProviderAccountId.HasValue)
            _ = await accountResolver.ResolveAsync(new ProviderAccountResolutionRequest(principal, providerId,
                "metadata", input.ProviderAccountId), cancellationToken)
                ?? throw new UnauthorizedAccessException("The provider account is unavailable.");
        else
            PersistenceGuard.RequirePublicPlaylistSource(registry, providerId);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var resourceKind = input.ResourceKind.Trim().ToLowerInvariant();
        if (input.ProviderTrackIdentityId.HasValue &&
            (resourceKind != "track" || !await db.ProviderTrackIdentities.AnyAsync(item =>
                item.Id == input.ProviderTrackIdentityId.Value &&
                item.ProviderId == providerId &&
                item.ResourceKind == ProviderResourceKind.Track &&
                item.CatalogNamespace == "default" &&
                item.ExternalIdHash == input.ExternalIdHash &&
                (item.Scope == ProviderIdentityScope.Catalog && item.ProviderAccountId == null ||
                 item.Scope == ProviderIdentityScope.Account && item.ProviderAccountId == input.ProviderAccountId),
                cancellationToken)))
            throw new UnauthorizedAccessException("The source identity is outside the snapshot scope.");

        var existing = await db.ExternalMetadataSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OwnerUserId == actor.EffectiveUserId &&
            item.ProviderAccountId == input.ProviderAccountId && item.ProviderId == providerId &&
            item.ResourceKind == resourceKind &&
            item.ExternalIdHash == input.ExternalIdHash &&
            item.SnapshotVersion == input.SnapshotVersion,
            cancellationToken);
        if (existing != null)
        {
            if (!existing.PayloadSha256.Equals(input.PayloadSha256, StringComparison.Ordinal) ||
                existing.OwnerUserId != actor.EffectiveUserId ||
                existing.ProviderTrackIdentityId != input.ProviderTrackIdentityId ||
                existing.BackendInstanceId != context.BackendInstanceId ||
                existing.BackendPrincipalId != context.VerifiedBackendPrincipalId ||
                existing.Protocol != context.Protocol.ToString().ToLowerInvariant())
                throw new InvalidOperationException(
                    "The snapshot version already exists with different immutable content or scope.");
            return existing;
        }

        var record = new ExternalMetadataSnapshotRecord
        {
            Id = Guid.CreateVersion7(),

            OwnerUserId = actor.EffectiveUserId!.Value,
            ProviderAccountId = input.ProviderAccountId,
            ProviderTrackIdentityId = input.ProviderTrackIdentityId,
            SourceJobId = input.SourceJobId,

            BackendInstanceId = context.BackendInstanceId,
            BackendPrincipalId = context.VerifiedBackendPrincipalId,
            Protocol = context.Protocol.ToString().ToLowerInvariant(),
            ProviderId = providerId,
            ResourceKind = resourceKind,
            ExternalIdHash = input.ExternalIdHash,
            SnapshotVersion = input.SnapshotVersion,
            ProviderRevision = input.ProviderRevision.Trim(),
            PayloadJson = input.PayloadJson,
            PayloadSha256 = input.PayloadSha256,
            CorrelationId = context.CorrelationId,
            RetrievedAt = clock.UtcNow
        };
        db.ExternalMetadataSnapshots.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        if (trackIdentities != null && (resourceKind == "track" || resourceKind == "playback-metadata"))
        {
            var recordingIds = await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
                item.ProviderId == providerId && item.ResourceKind == ProviderResourceKind.Track &&
                item.ExternalIdHash == input.ExternalIdHash &&
                (!input.ProviderTrackIdentityId.HasValue || item.Id == input.ProviderTrackIdentityId) &&
                (item.Scope == ProviderIdentityScope.Catalog && input.ProviderAccountId == null ||
                 item.Scope == ProviderIdentityScope.Account && item.ProviderAccountId == input.ProviderAccountId))
                .Select(item => item.CanonicalRecordingId).Distinct().ToArrayAsync(cancellationToken);
            foreach (var recordingId in recordingIds)
                await trackIdentities.LinkLibraryRecordingsAsync(actor, context.CorrelationId, recordingId,
                    cancellationToken: cancellationToken);
        }
        return record;
    }

    public async Task<ExternalMetadataSnapshotRecord?> FindSnapshotAsync(
        Guid externalSnapshotId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.ExternalMetadataSnapshots.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == externalSnapshotId,
            cancellationToken);
    }
}
