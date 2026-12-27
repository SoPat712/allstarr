using allstarr.Core.Matching;
using allstarr.Core.Storage;

namespace allstarr.Core.Playlists;

/// <summary>
/// Songs the listener put in a linked playlist themselves count for the source entries they belong to, so a song isn't
/// listed twice or left unmatched while it sits at the end. An entry matched to one library copy takes another copy of
/// the same song the listener added, and so does one that would stream; an entry the matcher only proposed a song for takes that song when the listener
/// added it. The entry stays the listener's: it is put in source order and never recorded as the sync's, so the choice
/// is made again on every sync and ends when the listener takes the song out.
/// </summary>
internal static class PlaylistListenerCopies
{
    /// <returns>The plan with those copies in place, the same instance when there are none, and the entries the sync
    /// added earlier that a listener's copy now stands in for.</returns>
    public static (PlaylistMaterializationPlan Plan, IReadOnlySet<string> Superseded) Take(
        PlaylistMaterializationPlan plan,
        IReadOnlyList<PersistedPlaylistMatchDecision> decisions,
        IReadOnlyList<string> targetItemIds,
        IReadOnlyDictionary<string, LibraryTrackRecord> tracksByItem,
        IReadOnlyCollection<PlaylistOwnedEntry> owned)
    {
        var superseded = new HashSet<string>(StringComparer.Ordinal);
        var ownedIds = owned.Select(item => item.TargetEntryId).ToHashSet(StringComparer.Ordinal);
        var unclaimed = ownedIds.ToHashSet(StringComparer.Ordinal);
        // One entry per song the sync owns is its own; every other entry is the listener's.
        var listeners = targetItemIds.Where(id => !unclaimed.Remove(id)).ToHashSet(StringComparer.Ordinal);
        var planned = plan.OrderedBackendItemIds.ToHashSet(StringComparer.Ordinal);
        var free = targetItemIds.Where(id => listeners.Contains(id) && !planned.Contains(id) &&
                tracksByItem.TryGetValue(id, out var track) && !LibraryTrackRecord.IsGone(track.IndexedAt))
            .Distinct(StringComparer.Ordinal).ToList();
        if (free.Count == 0) return (plan, superseded);

        var proposals = decisions.Where(item => item.ProposedBackendItemId != null)
            .ToDictionary(item => item.SourceEntryId, item => item.ProposedBackendItemId!);
        var changed = false;
        var ordered = new List<string>(plan.OrderedBackendItemIds.Count);
        var positions = new Dictionary<Guid, int>();
        var entries = new List<PlaylistPreviewEntry>(plan.Entries.Count);
        foreach (var original in plan.Entries)
        {
            var entry = original;
            if (entry.Status == PlaylistPreviewEntryStatus.Included)
            {
                var item = entry.BackendItemId!;
                var copy = tracksByItem.GetValueOrDefault(item);
                var match = free.FirstOrDefault(id =>
                    PlaylistTargetClaim.SameSong(tracksByItem[id], copy, entry.ResolvedRoute?.CanonicalRecordingId));
                if (match != null && listeners.Contains(item))
                {
                    // Both copies are the listener's. Recording this one as the sync's would let the next sync drop it.
                    entry = entry with { AddedByListener = !ownedIds.Contains(item) };
                    changed = true;
                }
                else if (match != null)
                {
                    entry = Use(entry, match);
                    if (ownedIds.Contains(item)) superseded.Add(item);
                }
            }
            else if (entry.Status == PlaylistPreviewEntryStatus.Streamed)
            {
                if (free.FirstOrDefault(id => PlaylistTargetClaim.SameSong(tracksByItem[id], null, entry.ResolvedRoute?.CanonicalRecordingId)) is { } own)
                    entry = Use(entry, own);
            }
            else if (entry.Status is PlaylistPreviewEntryStatus.Suggested or PlaylistPreviewEntryStatus.Unresolved &&
                     proposals.TryGetValue(entry.SourceEntryId, out var proposed) && free.Contains(proposed))
                entry = Use(entry, proposed);

            if (entry.Status == PlaylistPreviewEntryStatus.Included)
            {
                entry = entry with { TargetPosition = ordered.Count };
                positions[entry.SourceEntryId] = ordered.Count;
                ordered.Add(entry.BackendItemId!);
            }
            else if (entry.DuplicateOfSourceEntryId is { } first)
                entry = entry with { TargetPosition = positions[first] };
            entries.Add(entry);
        }
        return changed ? (plan with { Entries = entries, OrderedBackendItemIds = ordered }, superseded) : (plan, superseded);

        PlaylistPreviewEntry Use(PlaylistPreviewEntry entry, string item)
        {
            free.Remove(item);
            changed = true;
            var track = tracksByItem[item];
            return entry with
            {
                Status = PlaylistPreviewEntryStatus.Included,
                LibraryTrackId = track.Id,
                BackendItemId = item,
                Reasons = entry.Reasons.Append(PlaylistMaterializationOutcomeCodes.ListenerCopy).ToArray(),
                ResolvedRoute = new(TrackRouteKind.Local, track.Id, item, track.BackendInstanceId, track.Protocol,
                    track.BackendLibraryId, CanonicalRecordingId: entry.ResolvedRoute?.CanonicalRecordingId ?? track.CanonicalRecordingId),
                TargetEligible = true,
                OutcomeCode = PlaylistMaterializationOutcomeCodes.IncludedNativeBackendItem,
                AddedByListener = true
            };
        }
    }
}
