using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>The copies people chose under "Wrong song?".</summary>
public interface IChosenCopies
{
    /// <summary>The service copy the listener, or else the household, chose to play in place of this song; null when nobody did.</summary>
    Task<ProviderExternalResourceId?> FindChosenCopyAsync(ProviderActorContext actor, ProviderExternalResourceId track,
        CancellationToken cancellationToken = default);
}

public sealed partial class TrackIdentityService
{
    public async Task<ProviderExternalResourceId?> FindChosenCopyAsync(ProviderActorContext actor, ProviderExternalResourceId track,
        CancellationToken cancellationToken = default)
    {
        EnsureStorageReady();
        if (actor.EffectiveUserId is not { } user) return null;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.ManualTrackOverrides.AsNoTracking().AnyAsync(item => item.RevokedAt == null && item.TargetProviderId != null &&
                (item.OwnerUserId == user || item.OwnerUserId == null), cancellationToken)) return null;
        var own = (track.ProviderId, Hash: CanonicalCatalogKeys.Hash(track.Value));
        // The answer can stand under another of the recording's ids, as the song's match shows it: that of a playlist's
        // song, or any of them when the recording itself was asked for.
        var anyOfThem = track.ProviderId == "allstarr";
        Guid[] recordings = anyOfThem ? Guid.TryParse(track.Value, out var recording) ? [recording] : []
            : await db.ProviderTrackIdentities.AsNoTracking().Where(item => item.ProviderId == own.ProviderId && item.ExternalIdHash == own.Hash &&
                item.ResourceKind == ProviderResourceKind.Track).Select(item => item.CanonicalRecordingId).Distinct().ToArrayAsync(cancellationToken);
        var sources = (await db.ProviderTrackIdentities.AsNoTracking().Where(item => recordings.Contains(item.CanonicalRecordingId) &&
                item.ResourceKind == ProviderResourceKind.Track).Select(item => new { item.ProviderId, item.ExternalIdHash }).ToArrayAsync(cancellationToken))
            .Select(item => (item.ProviderId, item.ExternalIdHash)).Append(own).Distinct().ToArray();
        var decided = (await db.TrackMatches.AsNoTracking().Where(item => item.OwnerUserId == user && item.CanonicalRecordingId.HasValue &&
                recordings.Contains(item.CanonicalRecordingId.Value))
            .Join(db.ExternalMetadataSnapshots, item => item.ExternalSnapshotId, item => item.Id, (_, item) => new { item.ProviderId, item.ExternalIdHash })
            .ToArrayAsync(cancellationToken)).Select(item => (item.ProviderId, item.ExternalIdHash)).ToHashSet();
        var answers = (await ManualTrackOverrides.LoadAsync(db, user, sources, cancellationToken))
            .GroupBy(item => (item.SourceProviderId, item.SourceExternalIdHash))
            .Select(group => (Source: group.Key, Answer: ManualTrackOverrides.Select(group, user).Effective!))
            .Where(item => anyOfThem || item.Source == own || decided.Contains(item.Source))
            .OrderByDescending(item => decided.Contains(item.Source)).ThenByDescending(item => item.Source == own).ThenByDescending(item => item.Answer.OwnerUserId == user)
            .ThenByDescending(item => item.Answer.CreatedAt).ToArray();
        return answers.FirstOrDefault().Answer is { Decision: ManualOverrideDecision.Pin, TargetProviderId: { Length: > 0 } provider, TargetExternalId: { Length: > 0 } id } &&
            (provider != track.ProviderId || id != track.Value) ? new(provider, ProviderResourceKind.Track, id) : null;
    }
}
