using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <param name="Action"><c>keep</c> for the copy kept, <c>quarantine</c> for a copy Allstarr placed and can move to its
/// holding folder, <c>manual</c> for a media-server file Allstarr never changes.</param>
public sealed record LibraryDuplicateCopy(Guid LibraryTrackId, string BackendItemId, string BackendLibraryId, string FilePath,
    string Title, string Artist, string? Album, long? DurationMilliseconds, string Format, bool PlacedByAllstarr,
    int PlaylistUses, bool Chosen, string Action, string Reason);

/// <param name="Evidence">Why the copies are one song: <c>isrc</c>, <c>musicbrainz</c>, <c>audio</c> or <c>tags</c>.</param>
public sealed record LibraryDuplicateGroup(string Key, string Title, string Artist, IReadOnlyList<string> Evidence,
    IReadOnlyList<LibraryDuplicateCopy> Copies)
{
    public LibraryDuplicateCopy Kept => Copies[0];
}

/// <summary>
/// Finds songs the media server's library holds more than once: by ISRC, MusicBrainz recording, identical audio, or
/// title, artist and length. Another part, a live take, a remix or edit, another disc or track of the same album, and one
/// file seen twice (one item, the same file on disk, or one folder mounted in two libraries) are never duplicates. The
/// copy to keep is the one a playlist uses, then one a person chose, then the best format, then the album over a
/// single. Library files are read-only inputs, so only copies Allstarr placed itself can be moved aside.
/// </summary>
public sealed partial class LibraryDuplicates
{
    internal const long DurationToleranceMilliseconds = 2000;
    private const int MaxGroups = 500;

    private sealed record Copy(LibraryTrackRecord Track, string? AudioHash, string? FileIdentity, Guid? ManagedFileId,
        int PlaylistUses, bool Chosen);

    /// <summary>Every duplicate group on one media server, kept copy first in each.</summary>
    public async Task<IReadOnlyList<LibraryDuplicateGroup>> FindAsync(string protocol, string backendInstanceId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await db.LibraryTracks.AsNoTracking().Where(item => item.Protocol == protocol &&
            item.BackendInstanceId == backendInstanceId && item.IndexedAt != LibraryTrackRecord.Gone).ToArrayAsync(token);
        if (tracks.Length < 2) return [];
        var placed = await PlacedFilesAsync(db, tracks, token);
        var candidates = Candidates(tracks);
        if (candidates.Count == 0) return [];
        var ids = candidates.SelectMany(group => group).Select(item => item.Id).Distinct().ToArray();
        var uses = (await db.PlaylistTargetMemberships.AsNoTracking().Where(item => item.Active && ids.Contains(item.LibraryTrackId))
                .Select(item => item.LibraryTrackId).ToArrayAsync(token))
            .Concat(await db.PlaylistSyncEntryResults.AsNoTracking().Where(item => item.LibraryTrackId != null && ids.Contains(item.LibraryTrackId.Value))
                .Select(item => item.LibraryTrackId!.Value).ToArrayAsync(token))
            .GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        var chosen = (await db.ManualTrackOverrides.AsNoTracking().Where(item => item.LibraryTrackId != null && ids.Contains(item.LibraryTrackId.Value))
            .Select(item => item.LibraryTrackId!.Value).ToArrayAsync(token)).ToHashSet();
        var groups = new List<LibraryDuplicateGroup>();
        foreach (var candidate in candidates)
        {
            var copies = candidate.Select(track =>
            {
                var file = placed.GetValueOrDefault(track.Id);
                return new Copy(track, file?.ContentSha256, file?.FileSystemDeviceId != null && file.FileSystemFileId != null
                    ? file.FileSystemDeviceId + ":" + file.FileSystemFileId : null, file?.Id, uses.GetValueOrDefault(track.Id), chosen.Contains(track.Id));
            }).ToArray();
            foreach (var group in Split(copies))
            {
                groups.Add(Describe(group));
                if (groups.Count >= MaxGroups) return groups;
            }
        }
        return groups.OrderBy(item => item.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Songs that share an ISRC, a MusicBrainz recording, or the same title and artist; vetoes split them afterwards.
    private static List<LibraryTrackRecord[]> Candidates(IReadOnlyList<LibraryTrackRecord> tracks)
    {
        var parent = Enumerable.Range(0, tracks.Count).ToArray();
        int Find(int index) => parent[index] == index ? index : parent[index] = Find(parent[index]);
        var buckets = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < tracks.Count; index++)
        {
            var track = tracks[index];
            foreach (var key in new[]
                     {
                         Code(track) is { Length: > 0 } isrc ? "isrc:" + isrc.ToUpperInvariant() : null,
                         track.MusicBrainzRecordingId is { Length: > 0 } mbid ? "mbid:" + mbid.ToLowerInvariant() : null,
                         !string.IsNullOrWhiteSpace(track.Artist) ? "tags:" + Words(track.Title) + "|" + Words(track.Artist) : null
                     })
            {
                if (key == null) continue;
                if (buckets.TryGetValue(key, out var first)) parent[Find(index)] = Find(first);
                else buckets[key] = index;
            }
        }
        return Enumerable.Range(0, tracks.Count).GroupBy(Find).Where(group => group.Count() > 1)
            .Select(group => group.Select(index => tracks[index]).ToArray()).ToList();
    }

    // Places each copy in the first group whose every member it is compatible with and one of which it is linked to.
    private static IEnumerable<Copy[]> Split(IReadOnlyList<Copy> copies)
    {
        var groups = new List<List<Copy>>();
        foreach (var copy in copies.OrderBy(item => item.Track.Id))
        {
            var home = groups.FirstOrDefault(group => group.All(other => !Vetoed(copy, other)) && group.Any(other => Linked(copy, other)));
            if (home != null) home.Add(copy);
            else groups.Add([copy]);
        }
        return groups.Where(group => group.Count > 1).Select(group => group.ToArray());
    }

    internal static bool Linked(LibraryTrackRecord a, LibraryTrackRecord b, string? hashA = null, string? hashB = null) =>
        hashA != null && hashA == hashB ||
        Code(a) is { Length: > 0 } code && string.Equals(code, Code(b), StringComparison.OrdinalIgnoreCase) ||
        a.MusicBrainzRecordingId is { Length: > 0 } && string.Equals(a.MusicBrainzRecordingId, b.MusicBrainzRecordingId, StringComparison.OrdinalIgnoreCase) ||
        SameTags(a, b) && a.DurationMilliseconds is { } x &&
            b.DurationMilliseconds is { } y && Math.Abs(x - y) <= DurationToleranceMilliseconds;

    // Here a different code in the file does count: a copy is offered for removal, so the clean and explicit versions stay apart.
    private static string? Code(LibraryTrackRecord track) => track.Isrc is { Length: > 0 } ? track.Isrc : track.FileIsrc;

    private static bool Linked(Copy a, Copy b) => Linked(a.Track, b.Track, a.AudioHash, b.AudioHash);

    private static bool Vetoed(Copy a, Copy b) =>
        a.FileIdentity != null && a.FileIdentity == b.FileIdentity || Vetoed(a.Track, b.Track);

    /// <summary>Why two library songs are never one another's duplicate, or null when nothing keeps them apart.</summary>
    internal static string? Veto(LibraryTrackRecord a, LibraryTrackRecord b)
    {
        if (a.BackendItemId == b.BackendItemId || Normalize(a.FilePath) == Normalize(b.FilePath)) return "same-file";
        if (a.DurationMilliseconds is { } x && b.DurationMilliseconds is { } y && Math.Abs(x - y) > DurationToleranceMilliseconds) return "length";
        if (Code(a) is { Length: > 0 } codeA && Code(b) is { Length: > 0 } codeB && !codeA.Equals(codeB, StringComparison.OrdinalIgnoreCase)) return "isrc";
        if (a.MusicBrainzRecordingId is { Length: > 0 } && b.MusicBrainzRecordingId is { Length: > 0 } &&
            !a.MusicBrainzRecordingId.Equals(b.MusicBrainzRecordingId, StringComparison.OrdinalIgnoreCase)) return "musicbrainz";
        if (!Parts(a.Title).SetEquals(Parts(b.Title))) return "part";
        if (!Versions(a).SetEquals(Versions(b))) return "version";
        var sameAlbum = a.Album != null && b.Album != null && Words(a.Album) == Words(b.Album);
        if (sameAlbum && Disc(a.FilePath) is { } discA && Disc(b.FilePath) is { } discB && discA != discB) return "disc";
        if (sameAlbum && TrackNumber(a.FilePath) is { } trackA && TrackNumber(b.FilePath) is { } trackB && trackA != trackB) return "track";
        // One folder that two libraries (or two mounts) both list: the same artist, album and file name under another root.
        if (Tail(a.FilePath) == Tail(b.FilePath) && a.DurationMilliseconds == b.DurationMilliseconds) return "same-file";
        return null;
    }

    private static bool Vetoed(LibraryTrackRecord a, LibraryTrackRecord b) => Veto(a, b) != null;

    private LibraryDuplicateGroup Describe(Copy[] copies)
    {
        var ordered = copies.OrderByDescending(item => item.PlaylistUses > 0).ThenByDescending(item => item.Chosen)
            .ThenByDescending(item => LocalCopyPreference.FormatRank(Path.GetExtension(item.Track.FilePath)))
            .ThenByDescending(item => AlbumCopy(item.Track))
            // Among equals the library's own file stays and Allstarr's copy goes.
            .ThenBy(item => item.ManagedFileId != null).ThenBy(item => item.Track.Id).ToArray();
        var kept = ordered[0];
        var evidence = new List<string>();
        foreach (var other in ordered.Skip(1))
        {
            if (kept.AudioHash != null && kept.AudioHash == other.AudioHash) evidence.Add("audio");
            if (Code(kept.Track) is { Length: > 0 } code && code.Equals(Code(other.Track), StringComparison.OrdinalIgnoreCase)) evidence.Add("isrc");
            if (kept.Track.MusicBrainzRecordingId is { Length: > 0 } &&
                kept.Track.MusicBrainzRecordingId.Equals(other.Track.MusicBrainzRecordingId, StringComparison.OrdinalIgnoreCase)) evidence.Add("musicbrainz");
            if (SameTags(kept.Track, other.Track)) evidence.Add("tags");
        }
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(',', copies.Select(item => item.Track.Id).Order()))))[..20];
        return new(key, kept.Track.Title, kept.Track.Artist, evidence.Distinct().ToArray(), ordered.Select((copy, index) =>
        {
            var reason = index == 0 ? KeepReason(copy) : copy.ManagedFileId != null
                ? "Allstarr added this copy; it can be moved to the holding folder and put back later."
                : $"This file belongs to the media server's library and Allstarr does not change it. To remove it, delete or move {copy.Track.FilePath} yourself, then rescan the library.";
            return new LibraryDuplicateCopy(copy.Track.Id, copy.Track.BackendItemId, copy.Track.BackendLibraryId, copy.Track.FilePath,
                copy.Track.Title, copy.Track.Artist, copy.Track.Album, copy.Track.DurationMilliseconds,
                Path.GetExtension(copy.Track.FilePath).TrimStart('.').ToLowerInvariant(), copy.ManagedFileId != null,
                copy.PlaylistUses, copy.Chosen, index == 0 ? "keep" : copy.ManagedFileId != null ? "quarantine" : "manual", reason);
        }).ToArray());
    }

    private static string KeepReason(Copy copy) =>
        copy.PlaylistUses > 0 ? "Kept: a playlist uses this copy." :
        copy.Chosen ? "Kept: someone chose this copy." :
        "Kept: the best format" + (AlbumCopy(copy.Track) ? ", on its album." : ".");

    // Same title and artist. A song without an artist tag has no tags to agree on: two untitled tracks are not one song.
    private static bool SameTags(LibraryTrackRecord a, LibraryTrackRecord b) =>
        !string.IsNullOrWhiteSpace(a.Artist) && Words(a.Artist) == Words(b.Artist) && Words(a.Title) == Words(b.Title);

    // A song on an album rather than on a single named after it.
    private static bool AlbumCopy(LibraryTrackRecord track) => track.Album is { Length: > 0 } album && Words(album) != Words(track.Title);

    internal static string Words(string value) => string.Join(' ', WordPattern().Matches(value.ToLowerInvariant()).Select(match => match.Value));

    private static HashSet<string> Parts(string title) => PartPattern().Matches(title.ToLowerInvariant())
        .Select(match => RomanOrNumber(match.Groups["number"].Value)).ToHashSet(StringComparer.Ordinal);

    private static string RomanOrNumber(string value) => value switch
    {
        "i" => "1",
        "ii" => "2",
        "iii" => "3",
        "iv" => "4",
        "v" => "5",
        "vi" => "6",
        "vii" => "7",
        "viii" => "8",
        "ix" => "9",
        "x" => "10",
        _ => value.TrimStart('0')
    };

    private static HashSet<string> Versions(LibraryTrackRecord track) => VersionPattern().Matches(track.Title.ToLowerInvariant())
        .Select(match => match.Value.Replace(" ", "", StringComparison.Ordinal)).Concat(
            track.Album != null && LivePattern().IsMatch(track.Album.ToLowerInvariant()) ? ["live"] : [])
        .ToHashSet(StringComparer.Ordinal);

    private static int? Disc(string path)
    {
        var match = DiscPattern().Match(path);
        return match.Success ? int.Parse(match.Groups["disc"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static int? TrackNumber(string path)
    {
        var match = TrackPattern().Match(FileName(path));
        return match.Success ? int.Parse(match.Groups["track"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
    private static string FileName(string path) => Normalize(path).Split('/')[^1];
    private static string Tail(string path) => string.Join('/', Normalize(path).ToLowerInvariant().Split('/').TakeLast(3));

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
    [GeneratedRegex(@"\b(?:part|pt\.?|vol\.?|volume|no\.?|act|movement|chapter)\s*(?<number>\d+|[ivx]+)\b")]
    private static partial Regex PartPattern();
    [GeneratedRegex(@"\b(?:live|remix|mix|edit|radio edit|acoustic|instrumental|demo|karaoke|extended|unplugged|a cappella|acapella|reprise|version|session)\b")]
    private static partial Regex VersionPattern();
    [GeneratedRegex(@"\blive\b")]
    private static partial Regex LivePattern();
    [GeneratedRegex(@"(?:^|[/\\])(?:disc|disk|cd)\s*(?<disc>\d+)(?:[/\\]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DiscPattern();
    [GeneratedRegex(@"^(?:\d+-)?(?<track>\d{1,3})[\s._-]")]
    private static partial Regex TrackPattern();
}
