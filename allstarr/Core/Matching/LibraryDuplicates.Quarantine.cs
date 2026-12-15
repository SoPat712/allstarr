using System.Data.Common;
using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>One copy moved to, or back from, the holding folder.</summary>
public sealed record LibraryQuarantineEntry(Guid Id, string Title, string Artist, string? Album, string OriginalPath,
    string BackendItemId, string KeptBackendItemId, DateTimeOffset QuarantinedAt, DateTimeOffset? RestoredAt);

/// <summary>What a held file was in the library: its song, and the item that took its place.</summary>
public sealed record LibraryHoldSubject(string Protocol, string BackendInstanceId, string BackendItemId, string KeptBackendItemId,
    string Title, string Artist, string? Album);

public sealed record LibraryDuplicateAction(LibraryDuplicateGroup Group, IReadOnlyList<LibraryQuarantineEntry> Quarantined,
    IReadOnlyList<LibraryDuplicateCopy> LeftForYou);

public sealed partial class LibraryDuplicates(IDbContextFactory<AllstarrDbContext> factory, PromotionRoots roots,
    ILibraryIndexService index, IPlatformClock clock, IManagedFileOperations? files = null, ILogger<LibraryDuplicates>? logger = null)
{
    internal const string HoldingFolder = ".allstarr-quarantine";
    private readonly IManagedFileOperations _files = files ?? new PhysicalManagedFileOperations();
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The files Allstarr placed that the media server lists, by library song. A placed file is under a library folder
    // Allstarr writes to; the media server sees that folder at its own path, so the two are compared from there down.
    internal async Task<Dictionary<Guid, ManagedFileOwnershipEntity>> PlacedFilesAsync(AllstarrDbContext db,
        IReadOnlyList<LibraryTrackRecord> tracks, CancellationToken token)
    {
        var folders = await roots.ReadAsync(token);
        if (folders.Length == 0) return [];
        var rootIds = folders.Select(root => root.Id).ToArray();
        var managed = await db.ManagedFiles.AsNoTracking().Where(item => item.IsManaged && item.RemovedAt == null &&
            rootIds.Contains(item.RootId)).ToArrayAsync(token);
        var byPath = new Dictionary<string, ManagedFileOwnershipEntity>(StringComparer.Ordinal);
        foreach (var file in managed)
        {
            var root = folders.First(item => item.Id == file.RootId);
            var relative = Path.GetRelativePath(root.Path, file.CanonicalPath).Replace('\\', '/');
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) continue;
            byPath[Slash(root.BackendPath ?? root.Path) + "/" + relative] = file;
        }
        var result = new Dictionary<Guid, ManagedFileOwnershipEntity>();
        foreach (var track in tracks)
            if (byPath.TryGetValue(Slash(track.FilePath), out var file)) result[track.Id] = file;
        return result;
    }

    private static string Slash(string path) => path.Replace('\\', '/').TrimEnd('/');

    public async Task<LibraryDuplicateGroup?> PreviewAsync(string protocol, string backendInstanceId, string key, CancellationToken token) =>
        (await FindAsync(protocol, backendInstanceId, token)).FirstOrDefault(group => group.Key == key);

    /// <summary>
    /// Moves every copy of a group that Allstarr placed, other than the one kept, to the holding folder in its library
    /// folder, and points what used them (playlists, matches, plays, hearts) at the kept copy. Copies the media server's
    /// library had are listed with what to do, never touched. Null when the group has changed since it was shown.
    /// </summary>
    public async Task<LibraryDuplicateAction?> QuarantineAsync(string protocol, string backendInstanceId, string key, Guid? actor,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var group = await PreviewAsync(protocol, backendInstanceId, key, token);
            if (group == null) return null;
            var kept = group.Kept;
            var moved = new List<LibraryQuarantineEntry>();
            foreach (var copy in group.Copies.Where(item => item.Action == "quarantine"))
                if (await QuarantineCopyAsync(protocol, backendInstanceId, kept, copy, actor, token) is { } entry) moved.Add(entry);
            return new(group, moved, group.Copies.Where(item => item.Action == "manual").ToArray());
        }
        finally { _gate.Release(); }
    }

    private async Task<LibraryQuarantineEntry?> QuarantineCopyAsync(string protocol, string instance, LibraryDuplicateCopy kept,
        LibraryDuplicateCopy copy, Guid? actor, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await db.LibraryTracks.AsNoTracking().Where(item => item.Id == copy.LibraryTrackId || item.Id == kept.LibraryTrackId)
            .ToArrayAsync(token);
        var files = await PlacedFilesAsync(db, tracks, token);
        var placed = files.GetValueOrDefault(copy.LibraryTrackId);
        if (placed == null) return null;
        // What kept the copy (its addition, hearts) keeps the copy that stays when Allstarr placed that one too; a media
        // server's own file takes no references, so then they are let go. Either way they come back with the copy.
        var record = await HoldCoreAsync(db, placed.Id, new(protocol, instance, copy.BackendItemId, kept.BackendItemId, copy.Title,
            copy.Artist, copy.Album), actor, "library-duplicates", "duplicate.quarantined", token,
            files.GetValueOrDefault(kept.LibraryTrackId)?.Id);
        if (record == null) return null;
        // What pointed at the copy that went (playlists, matches, choices, plays, hearts) now points at the one kept.
        if (index is LibraryIndexService library)
            await library.ReplaceGoneAsync(kept.LibraryTrackId, [copy.LibraryTrackId], "library-duplicates", token);
        logger?.LogInformation("A duplicate copy Allstarr added was moved to the library's holding folder");
        return Entry(record);
    }

    /// <summary>
    /// Moves one file Allstarr placed, with its lyrics sidecar, to the holding folder of its library folder, as a
    /// duplicate is moved, and records it so it can be put back. Its references go to <paramref name="referencesTo"/>,
    /// a placed file that stays, or are let go; putting it back takes them back. Null when the file is no longer exactly
    /// as Allstarr placed it or could not be moved; nothing is changed then, references included.
    /// </summary>
    internal async Task<LibraryQuarantineEntry?> HoldAsync(Guid managedFileId, LibraryHoldSubject subject, Guid? actor,
        string category, string action, CancellationToken token, Guid? referencesTo = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            return await HoldCoreAsync(db, managedFileId, subject, actor, category, action, token, referencesTo) is { } record
                ? Entry(record) : null;
        }
        finally { _gate.Release(); }
    }

    private async Task<LibraryQuarantineRecord?> HoldCoreAsync(AllstarrDbContext db, Guid managedFileId, LibraryHoldSubject subject,
        Guid? actor, string category, string action, CancellationToken token, Guid? referencesTo)
    {
        var file = await db.ManagedFiles.SingleOrDefaultAsync(item => item.Id == managedFileId && item.IsManaged && item.RemovedAt == null, token);
        if (file == null || !OwnedFileIsIntact(file)) return null;
        var id = Guid.CreateVersion7();
        var holding = Path.Combine(Path.GetFullPath(file.TargetRootPath), HoldingFolder, id.ToString("N"));
        var target = Path.Combine(holding, Path.GetFileName(file.CanonicalPath));
        var created = LibraryFileOwner.Missing(Path.GetFullPath(file.TargetRootPath), holding);
        Directory.CreateDirectory(holding);
        LibraryFileOwner.MatchParent(created);
        var moves = Sidecars(file.CanonicalPath).Select(path => (From: path, To: Path.Combine(holding, Path.GetFileName(path))))
            .Prepend((From: file.CanonicalPath, To: target)).ToArray();
        var done = new List<(string From, string To)>();
        try
        {
            foreach (var move in moves)
            {
                _files.MoveNoReplace(move.From, move.To);
                done.Add(move);
            }
            // Once a file has moved, its records follow even if the caller gives up, or it would sit in the holding folder
            // with nothing to put it back. One transaction: references, file and record change together or not at all.
            token = CancellationToken.None;
            var now = clock.UtcNow;
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await HandOverReferencesAsync(db, file.Id, referencesTo, now, token);
            // The reference count the database keeps changed the file's revision.
            await db.Entry(file).ReloadAsync(token);
            file.RemovedAt = now;
            file.Revision++;
            var record = new LibraryQuarantineRecord
            {
                Id = id,
                ManagedFileId = file.Id,
                OriginalPath = file.CanonicalPath,
                QuarantinePath = target,
                Protocol = subject.Protocol,
                BackendInstanceId = subject.BackendInstanceId,
                BackendItemId = subject.BackendItemId,
                KeptBackendItemId = subject.KeptBackendItemId,
                Title = subject.Title,
                Artist = subject.Artist,
                Album = subject.Album,
                ActorUserId = actor,
                QuarantinedAt = now
            };
            db.LibraryQuarantine.Add(record);
            db.AuditEvents.Add(Audit(category, action, actor, record));
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return record;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DbUpdateException or DbException)
        {
            // The transaction was rolled back as it left scope: every reference is as it was.
            db.ChangeTracker.Clear();
            foreach (var move in Enumerable.Reverse(done))
                if (File.Exists(move.To) && !File.Exists(move.From)) File.Move(move.To, move.From);
            if (Directory.Exists(holding) && !Directory.EnumerateFileSystemEntries(holding).Any()) Directory.Delete(holding);
            logger?.LogWarning("A copy could not be moved to the holding folder ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    /// <summary>Whether a file Allstarr placed is still exactly as it placed it, and so may be moved aside.</summary>
    internal bool IsIntact(ManagedFileOwnershipEntity file) => OwnedFileIsIntact(file);

    // Only a file still exactly as Allstarr placed it is moved: same length and, where recorded, the same file on disk.
    private bool OwnedFileIsIntact(ManagedFileOwnershipEntity file)
    {
        if (!File.Exists(file.CanonicalPath) || new FileInfo(file.CanonicalPath).Length != file.Length) return false;
        var root = Path.GetFullPath(file.TargetRootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(file.CanonicalPath).StartsWith(root, StringComparison.Ordinal)) return false;
        if (file.FileSystemDeviceId == null || file.FileSystemFileId == null) return true;
        return _files.TryGetFileIdentity(file.CanonicalPath, out var identity) &&
            identity.DeviceId == file.FileSystemDeviceId && identity.FileId == file.FileSystemFileId;
    }

    // The lyrics sidecar an addition writes beside its song goes with it.
    private static IEnumerable<string> Sidecars(string path) =>
        new[] { Path.ChangeExtension(path, ".lrc") }.Where(File.Exists);

    public async Task<IReadOnlyList<LibraryQuarantineEntry>> ListQuarantineAsync(string protocol, string backendInstanceId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return (await db.LibraryQuarantine.AsNoTracking().Where(item => item.Protocol == protocol && item.BackendInstanceId == backendInstanceId)
            .OrderByDescending(item => item.QuarantinedAt).Take(500).ToArrayAsync(token)).Select(Entry).ToArray();
    }

    /// <summary>
    /// Puts a held copy back where it was, with the references it had when it was held (taken back from the copy that
    /// kept them). Refused (false) when something else now has its place.
    /// </summary>
    public async Task<bool?> RestoreAsync(string protocol, string backendInstanceId, Guid id, Guid? actor, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var record = await db.LibraryQuarantine.SingleOrDefaultAsync(item => item.Id == id && item.Protocol == protocol &&
                item.BackendInstanceId == backendInstanceId, token);
            if (record == null) return null;
            if (record.RestoredAt != null) return true;
            var file = await db.ManagedFiles.SingleOrDefaultAsync(item => item.Id == record.ManagedFileId, token);
            if (file == null) return false;
            // A restore cut short after the file went back finishes now: what is in its place is still the file held.
            var resumed = !File.Exists(record.QuarantinePath) && file.CanonicalPath == record.OriginalPath && OwnedFileIsIntact(file);
            if (!resumed && (!File.Exists(record.QuarantinePath) || File.Exists(record.OriginalPath))) return false;
            var holding = Path.GetDirectoryName(record.QuarantinePath)!;
            (string From, string To)[] moves = !Directory.Exists(holding) ? [] : Directory.EnumerateFiles(holding).Select(path => (From: path,
                To: Path.Combine(Path.GetDirectoryName(record.OriginalPath)!, Path.GetFileName(path) == Path.GetFileName(record.QuarantinePath)
                    ? Path.GetFileName(record.OriginalPath) : Path.GetFileName(path)))).ToArray();
            if (!resumed && moves.Any(move => File.Exists(move.To))) return false;
            var created = LibraryFileOwner.Missing(Path.GetFullPath(file.TargetRootPath), Path.GetDirectoryName(record.OriginalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(record.OriginalPath)!);
            LibraryFileOwner.MatchParent(created);
            foreach (var move in moves.Where(move => !File.Exists(move.To))) _files.MoveNoReplace(move.From, move.To);
            if (Directory.Exists(holding) && !Directory.EnumerateFileSystemEntries(holding).Any()) Directory.Delete(holding);
            // The file is back, so its records follow even if the caller gives up. One transaction: the file, its record
            // and its references change together; a failure leaves it to the next restore, which finishes from here.
            token = CancellationToken.None;
            var now = clock.UtcNow;
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            record.RestoredAt = now;
            record.Revision++;
            file.RemovedAt = null;
            file.Revision++;
            db.AuditEvents.Add(Audit("library-duplicates", "duplicate.restored", actor, record));
            await db.SaveChangesAsync(token);
            await TakeBackReferencesAsync(db, record, now, token);
            await transaction.CommitAsync(token);
            return true;
        }
        finally { _gate.Release(); }
    }

    private AuditEventRecord Audit(string category, string action, Guid? actor, LibraryQuarantineRecord record) => new()
    {
        Id = Guid.CreateVersion7(),
        ActorUserId = actor,
        Category = category,
        Action = action,
        Outcome = "succeeded",
        CorrelationId = category,
        SubjectType = "managed-file",
        SubjectId = record.ManagedFileId.ToString("D"),
        DetailsJson = JsonSerializer.Serialize(new
        {
            quarantineId = record.Id,
            backendItemId = record.BackendItemId,
            keptBackendItemId = record.KeptBackendItemId
        }),
        CreatedAt = clock.UtcNow
    };

    private static LibraryQuarantineEntry Entry(LibraryQuarantineRecord record) => new(record.Id, record.Title, record.Artist,
        record.Album, record.OriginalPath, record.BackendItemId, record.KeptBackendItemId, record.QuarantinedAt, record.RestoredAt);
}
