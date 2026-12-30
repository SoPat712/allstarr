using allstarr.Core.Matching;
using allstarr.Core.Storage;

namespace allstarr.Tests;

// A Matches row shows itself the way a request does: it makes its own target, then builds its details. The rows these
// tests build already hold their decisions in full.
internal static class ReviewRowDetails
{
    public static object Show(ExternalMetadataSnapshotRecord snapshot, TrackMatchRecord? decision,
        ManualTrackOverrideLayers? layers = null, ProviderTrackIdentityRecord? sourceIdentity = null,
        IReadOnlyDictionary<Guid, LibraryTrackRecord>? library = null,
        IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord[]>? identities = null,
        string[]? playableProviders = null, Guid? viewer = null, bool administrator = false)
    {
        var index = new TrackMatchReviewIndex(library ?? new Dictionary<Guid, LibraryTrackRecord>(),
            identities ?? new Dictionary<Guid, ProviderTrackIdentityRecord[]>(), playableProviders ?? [],
            viewer ?? Guid.NewGuid(), administrator);
        var row = new TrackMatchReviewRow(index, snapshot, decision, layers ?? new(null, null), sourceIdentity);
        return row.Details(row.TargetLookup(null)?.Target, null);
    }
}
