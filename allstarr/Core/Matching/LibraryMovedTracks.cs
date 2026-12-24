using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>A listener's heart and plays on one media-server song.</summary>
public sealed record ListenerMark(string BackendItemId, bool IsFavorite, int PlayCount, DateTimeOffset? LastPlayedAt);

/// <summary>What to set on a listener's copy of a song: a heart, and plays where the server lets them be set.</summary>
public sealed record ListenerMarkChange(bool Favorite, int? PlayCount, DateTimeOffset? LastPlayedAt);

/// <summary>Reads and writes a listener's hearts and plays on one kind of media server.</summary>
public interface ILibraryListenerMarksBackend
{
    ProtocolKind Protocol { get; }

    /// <summary>Whether play counts and last plays can be set, not only hearts.</summary>
    bool CarriesPlays { get; }

    /// <summary>Every song the listener has hearted or played; null when the server cannot say for them.</summary>
    Task<IReadOnlyList<ListenerMark>?> ReadAsync(UserRecord listener, CancellationToken token);

    /// <summary>The listener's marks on one song; null when the server cannot say.</summary>
    Task<ListenerMark?> ReadItemAsync(UserRecord listener, string backendItemId, CancellationToken token);

    Task<bool> WriteAsync(UserRecord listener, string backendItemId, ListenerMarkChange change, CancellationToken token);
}

public sealed record LibraryMarksPass(int Moved, int Carried, int Listeners);

/// <summary>
/// Hearts live in the media server, which gives a moved, renamed or rescanned file a new item id and forgets what
/// listeners had on the old one. Each index pass keeps a copy of every listener's hearts and plays; when an old id is
/// gone and exactly one song still there is the same recording, each listener's heart (and, where the server allows,
/// play count and last play) is set again on the new id. Nothing is ever hearted that the listener did not heart.
/// </summary>
public sealed class LibraryMovedTracks(IDbContextFactory<AllstarrDbContext> factory, IEnumerable<ILibraryListenerMarksBackend> backends,
    IPlatformClock clock, ILogger<LibraryMovedTracks>? logger = null)
{
    internal const int MaxCarryAttempts = 5;
    private const int MaxDetectionsPerPass = 500;
    private const int MaxCarriesPerPass = 200;
    // Two copies whose lengths differ by more than this are different recordings (an edit, a live take).
    internal const long DurationToleranceMilliseconds = 2000;
    // Several listeners' index jobs can finish close together; one pass per server is enough.
    internal static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, DateTimeOffset> _lastPass = new(StringComparer.Ordinal);

    public async Task<LibraryMarksPass> RunAsync(ProtocolKind protocol, string backendInstanceId, CancellationToken token)
    {
        var backend = backends.FirstOrDefault(item => item.Protocol == protocol);
        if (backend == null) return new(0, 0, 0);
        var name = Name(protocol);
        var key = name + "\0" + backendInstanceId;
        lock (_lastPass)
        {
            if (_lastPass.TryGetValue(key, out var last) && clock.UtcNow - last < MinimumInterval) return new(0, 0, 0);
            _lastPass[key] = clock.UtcNow;
        }
        var moved = await DetectMovesAsync(name, backendInstanceId, token);
        var carried = await CarryAsync(backend, name, backendInstanceId, token);
        var listeners = await CaptureAsync(backend, name, backendInstanceId, token);
        if (moved > 0 || carried > 0)
            logger?.LogInformation("{Moved} moved library songs found; {Carried} listener hearts or plays carried to their new ids", moved, carried);
        return new(moved, carried, listeners);
    }

    private static string Name(ProtocolKind protocol) => protocol == ProtocolKind.Jellyfin ? "jellyfin" : "subsonic";

    /// <summary>Songs listeners have marks on whose ids the media server no longer has: each gets the id of the one song
    /// still there that is the same recording, if there is exactly one.</summary>
    internal async Task<int> DetectMovesAsync(string protocol, string instance, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var waiting = await db.LibraryListenerMarks.AsNoTracking().Where(item => item.Protocol == protocol &&
                item.BackendInstanceId == instance && item.MovedToItemId == null && item.CarriedAt == null)
            .Select(item => item.BackendItemId).Distinct().OrderBy(item => item).Take(5000).ToArrayAsync(token);
        if (waiting.Length == 0) return 0;
        var tracks = db.LibraryTracks.AsNoTracking().Where(item => item.Protocol == protocol && item.BackendInstanceId == instance);
        var known = await tracks.Where(item => waiting.Contains(item.BackendItemId)).ToArrayAsync(token);
        var gone = known.GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
            .Where(group => group.All(item => LibraryTrackRecord.IsGone(item.IndexedAt))).Select(group => group.First())
            .Take(MaxDetectionsPerPass).ToArray();
        var moved = 0;
        foreach (var old in gone)
        {
            var title = old.Title;
            var artist = old.Artist;
            var candidates = await tracks.Where(item => item.IndexedAt != LibraryTrackRecord.Gone && item.BackendItemId != old.BackendItemId &&
                    (old.CanonicalRecordingId != null && item.CanonicalRecordingId == old.CanonicalRecordingId ||
                     old.Isrc != null && item.Isrc == old.Isrc ||
                     old.MusicBrainzRecordingId != null && item.MusicBrainzRecordingId == old.MusicBrainzRecordingId ||
                     item.Title == title && item.Artist == artist))
                .Take(50).ToArrayAsync(token);
            var replacement = Replacement(old, candidates);
            if (replacement == null) continue;
            moved += await db.LibraryListenerMarks.Where(item => item.Protocol == protocol && item.BackendInstanceId == instance &&
                    item.BackendItemId == old.BackendItemId && item.MovedToItemId == null && item.CarriedAt == null)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.MovedToItemId, replacement), token) > 0 ? 1 : 0;
        }
        return moved;
    }

    /// <summary>The id of the one song among the candidates that is the same recording as the song that is gone.</summary>
    internal static string? Replacement(LibraryTrackRecord old, IEnumerable<LibraryTrackRecord> candidates)
    {
        var same = candidates.Where(item => SameRecording(old, item)).GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
            .Select(group => group.First()).ToArray();
        if (same.Length == 1) return same[0].BackendItemId;
        // A copy that was already there beside the old one leaves two; the one with the old file's name is the moved file.
        var named = same.Where(item => string.Equals(FileName(item.FilePath), FileName(old.FilePath), StringComparison.OrdinalIgnoreCase)).ToArray();
        return named.Length == 1 ? named[0].BackendItemId : null;
    }

    /// <summary>
    /// Whether two library songs are one recording. Any disagreement in length, ISRC or MusicBrainz id, or a title that
    /// differs (a live take, a remix, another part) keeps them apart; agreeing ids, the same recording, or the same title,
    /// artist and file name bring them together.
    /// </summary>
    internal static bool SameRecording(LibraryTrackRecord old, LibraryTrackRecord copy)
    {
        if (old.DurationMilliseconds is { } a && copy.DurationMilliseconds is { } b && Math.Abs(a - b) > DurationToleranceMilliseconds) return false;
        if (old.Isrc != null && copy.Isrc != null && !string.Equals(old.Isrc, copy.Isrc, StringComparison.OrdinalIgnoreCase)) return false;
        if (old.MusicBrainzRecordingId != null && copy.MusicBrainzRecordingId != null &&
            !string.Equals(old.MusicBrainzRecordingId, copy.MusicBrainzRecordingId, StringComparison.OrdinalIgnoreCase)) return false;
        var sameWords = Words(old.Title) == Words(copy.Title) && Words(old.Artist) == Words(copy.Artist);
        if (!sameWords) return false;
        return old.Isrc != null && old.Isrc.Equals(copy.Isrc, StringComparison.OrdinalIgnoreCase) ||
            old.MusicBrainzRecordingId != null && old.MusicBrainzRecordingId.Equals(copy.MusicBrainzRecordingId, StringComparison.OrdinalIgnoreCase) ||
            old.CanonicalRecordingId != null && old.CanonicalRecordingId == copy.CanonicalRecordingId ||
            string.Equals(FileName(old.FilePath), FileName(copy.FilePath), StringComparison.OrdinalIgnoreCase) ||
            // Title and length alone say little about a song without an artist tag.
            !string.IsNullOrWhiteSpace(old.Artist) && old.DurationMilliseconds != null && copy.DurationMilliseconds != null;
    }

    private static string Words(string value) => string.Join(' ', value.ToLowerInvariant()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string FileName(string path) => path.Replace('\\', '/').Split('/')[^1];

    /// <summary>Sets each waiting heart and play count on the song's new id. A listener whose copy already has them is
    /// left as they are; play counts are only ever raised.</summary>
    internal async Task<int> CarryAsync(ILibraryListenerMarksBackend backend, string protocol, string instance, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var pending = await db.LibraryListenerMarks.Where(item => item.Protocol == protocol && item.BackendInstanceId == instance &&
                item.MovedToItemId != null && item.CarriedAt == null && item.CarryAttempts < MaxCarryAttempts)
            .OrderBy(item => item.Id).Take(MaxCarriesPerPass).ToListAsync(token);
        if (pending.Count == 0) return 0;
        var owners = pending.Select(item => item.OwnerUserId).Distinct().ToArray();
        var users = await db.Users.AsNoTracking().Where(item => owners.Contains(item.Id)).ToDictionaryAsync(item => item.Id, token);
        var carried = 0;
        foreach (var mark in pending)
        {
            var target = mark.MovedToItemId!;
            if (!users.TryGetValue(mark.OwnerUserId, out var user) || !user.Enabled)
            {
                mark.CarryAttempts = MaxCarryAttempts;
                continue;
            }
            var plays = backend.CarriesPlays && mark.PlayCount > 0;
            if (!mark.IsFavorite && !plays)
            {
                mark.CarriedAt = clock.UtcNow;
                continue;
            }
            var current = await backend.ReadItemAsync(user, target, token);
            if (current == null)
            {
                mark.CarryAttempts++;
                continue;
            }
            var change = new ListenerMarkChange(mark.IsFavorite && !current.IsFavorite,
                plays && mark.PlayCount > current.PlayCount ? mark.PlayCount : null,
                plays && mark.LastPlayedAt > (current.LastPlayedAt ?? DateTimeOffset.MinValue) ? mark.LastPlayedAt : null);
            if ((change.Favorite || change.PlayCount != null || change.LastPlayedAt != null) &&
                !await backend.WriteAsync(user, target, change, token))
            {
                mark.CarryAttempts++;
                continue;
            }
            mark.CarriedAt = clock.UtcNow;
            carried++;
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = user.Id,
                Category = "library-index",
                Action = "track.marks-carried",
                Outcome = "succeeded",
                CorrelationId = "library-index-maintenance",
                SubjectType = "backend-item",
                SubjectId = target,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    oldBackendItemId = mark.BackendItemId,
                    newBackendItemId = target,
                    heart = change.Favorite,
                    playCount = change.PlayCount
                }),
                CreatedAt = clock.UtcNow
            });
        }
        await db.SaveChangesAsync(token);
        return carried;
    }

    /// <summary>
    /// Takes a fresh copy of every listener's hearts and plays. A song that is no longer marked is forgotten, except one
    /// the server has not listed since, whose marks may still have to follow it to its new id.
    /// </summary>
    internal async Task<int> CaptureAsync(ILibraryListenerMarksBackend backend, string protocol, string instance, CancellationToken token)
    {
        await using var read = await factory.CreateDbContextAsync(token);
        var listeners = await read.Users.AsNoTracking().Where(item => item.Enabled && item.BackendType == protocol &&
            item.BackendInstanceId == instance).OrderBy(item => item.Id).ToArrayAsync(token);
        var captured = 0;
        foreach (var listener in listeners)
        {
            var marks = await backend.ReadAsync(listener, token);
            if (marks == null) continue;
            await using var db = await factory.CreateDbContextAsync(token);
            var existing = await db.LibraryListenerMarks.Where(item => item.OwnerUserId == listener.Id && item.Protocol == protocol &&
                item.BackendInstanceId == instance).ToListAsync(token);
            var byItem = existing.ToDictionary(item => item.BackendItemId, StringComparer.Ordinal);
            var seen = marks.Where(item => item.IsFavorite || item.PlayCount > 0)
                .GroupBy(item => item.BackendItemId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var unseen = existing.Where(item => !seen.ContainsKey(item.BackendItemId)).ToArray();
            var unseenIds = unseen.Select(item => item.BackendItemId).ToArray();
            var rows = await db.LibraryTracks.AsNoTracking().Where(item => item.Protocol == protocol && item.BackendInstanceId == instance &&
                unseenIds.Contains(item.BackendItemId)).Select(item => new { item.BackendItemId, item.IndexedAt }).ToArrayAsync(token);
            // A song is only no longer marked once the server listed it again without the mark. Until then it may be gone or
            // on its way to a new id, or the server may have answered while its library was empty or half scanned.
            var listedAt = rows.GroupBy(item => item.BackendItemId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Max(item => item.IndexedAt), StringComparer.Ordinal);
            foreach (var row in unseen)
            {
                var waiting = row.CarriedAt == null && (row.MovedToItemId != null ? row.CarryAttempts < MaxCarryAttempts :
                    listedAt.TryGetValue(row.BackendItemId, out var listed) && listed <= row.ObservedAt);
                if (!waiting) db.LibraryListenerMarks.Remove(row);
            }
            foreach (var mark in seen.Values)
            {
                if (!byItem.TryGetValue(mark.BackendItemId, out var row))
                {
                    row = new LibraryListenerMarkRecord
                    {
                        Id = Guid.CreateVersion7(),
                        OwnerUserId = listener.Id,
                        Protocol = protocol,
                        BackendInstanceId = instance,
                        BackendItemId = mark.BackendItemId
                    };
                    db.LibraryListenerMarks.Add(row);
                }
                // The song is there, so nothing about it waits to move.
                row.MovedToItemId = null;
                row.CarriedAt = null;
                row.CarryAttempts = 0;
                row.IsFavorite = mark.IsFavorite;
                row.PlayCount = mark.PlayCount;
                row.LastPlayedAt = mark.LastPlayedAt;
                row.ObservedAt = clock.UtcNow;
            }
            await db.SaveChangesAsync(token);
            captured++;
        }
        return captured;
    }
}
