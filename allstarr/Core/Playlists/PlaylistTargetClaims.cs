using allstarr.Core.Matching;
using allstarr.Core.Storage;

namespace allstarr.Core.Playlists;

/// <summary>A sync-owned entry: the media-server item a playlist link put in its playlist, and the library song it was.</summary>
internal sealed record PlaylistOwnedEntry(string TargetEntryId, Guid LibraryTrackId);

/// <param name="Replaced">Entries that are the same song as a source entry whose own library copy the sync writes
/// instead: another file of that song, or a copy the sync wrote before a rescan gave the song a new item. Each goes, so
/// the source entry appears once.</param>
/// <param name="Streamed">Entries for a source song that now plays as a stream. They go when the link removes songs the
/// source no longer has a library copy for.</param>
internal sealed record PlaylistTargetClaims(IReadOnlySet<string> Replaced, IReadOnlySet<string> Streamed)
{
    public static readonly PlaylistTargetClaims None = new(new HashSet<string>(), new HashSet<string>());
}

/// <summary>
/// Once a media-server playlist is linked, the sync owns the order of every entry that is one of the source's songs,
/// however that entry got there. Each source entry claims at most one entry already in the playlist: its exact library
/// copy first; otherwise the copy the sync wrote before, another file of the same song, or the library copy of a song that
/// now streams. A second copy of the same song, and every entry that is none of the source's songs, stays the listener's.
/// </summary>
internal static class PlaylistTargetClaim
{
    public static PlaylistTargetClaims Find(
        IReadOnlyList<PlaylistPreviewEntry> entries,
        IReadOnlyList<string> targetItemIds,
        IReadOnlyDictionary<string, LibraryTrackRecord> tracksByItem,
        IReadOnlyCollection<PlaylistOwnedEntry> owned)
    {
        var included = entries.Where(item => item.Status == PlaylistPreviewEntryStatus.Included &&
                                             item.LibraryTrackId.HasValue && !string.IsNullOrWhiteSpace(item.BackendItemId)).ToArray();
        var planned = included.Select(item => item.BackendItemId!).ToHashSet(StringComparer.Ordinal);
        var remaining = targetItemIds.GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        var streamed = new HashSet<string>(StringComparer.Ordinal);
        var satisfied = new HashSet<Guid>();

        // The exact copy the plan writes is the one that entry keeps.
        foreach (var entry in included)
            if (Take(entry.BackendItemId!)) satisfied.Add(entry.SourceEntryId);

        // A copy the sync wrote for the same library song under an older item id is that song's entry, not a second one.
        var byTrack = included.GroupBy(item => item.LibraryTrackId!.Value).ToDictionary(group => group.Key, group => group.First());
        foreach (var membership in owned.OrderBy(item => item.TargetEntryId, StringComparer.Ordinal))
        {
            if (planned.Contains(membership.TargetEntryId) || !byTrack.TryGetValue(membership.LibraryTrackId, out var entry) ||
                replaced.Contains(membership.TargetEntryId) || !Take(membership.TargetEntryId))
                continue;
            replaced.Add(membership.TargetEntryId);
            satisfied.Add(entry.SourceEntryId);
        }

        var includedIds = included.Select(item => item.SourceEntryId).ToHashSet();
        foreach (var entry in entries)
        {
            var isStreamed = entry.Status == PlaylistPreviewEntryStatus.Streamed;
            if (!isStreamed && (!includedIds.Contains(entry.SourceEntryId) || satisfied.Contains(entry.SourceEntryId))) continue;
            var copy = isStreamed ? null : tracksByItem.GetValueOrDefault(entry.BackendItemId!);
            var recording = entry.ResolvedRoute?.CanonicalRecordingId;
            if (copy == null && recording == null) continue;
            var match = targetItemIds.FirstOrDefault(id => remaining.GetValueOrDefault(id) > 0 && !planned.Contains(id) &&
                                                          !replaced.Contains(id) && !streamed.Contains(id) &&
                                                          tracksByItem.TryGetValue(id, out var track) &&
                                                          SameSong(track, copy, recording));
            if (match == null || !Take(match)) continue;
            (isStreamed ? streamed : replaced).Add(match);
            satisfied.Add(entry.SourceEntryId);
        }

        return new(replaced, streamed);

        bool Take(string id)
        {
            if (remaining.GetValueOrDefault(id) <= 0) return false;
            remaining[id]--;
            return true;
        }
    }

    // One recording, or two library files the duplicate finder would call one song. Two files the identity owner keeps as
    // separate recordings are never one song here.
    internal static bool SameSong(LibraryTrackRecord existing, LibraryTrackRecord? copy, Guid? recording)
    {
        if (existing.CanonicalRecordingId is { } existingRecording)
        {
            if (existingRecording == recording || existingRecording == copy?.CanonicalRecordingId) return true;
            if (recording != null || copy?.CanonicalRecordingId != null) return false;
        }
        if (copy == null) return false;
        var veto = LibraryDuplicates.Veto(existing, copy);
        return veto == "same-file" || veto == null && LibraryDuplicates.Linked(existing, copy);
    }
}
