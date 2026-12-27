using System.Data.Common;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed partial class SongReplacements
{
    // What a media server reads as a song's lyrics when it stands beside the song; it leaves and comes back with it.
    private static readonly string[] Beside = [".lrc", ".elrc", ".txt"];

    // Swaps the files. Every step looks at what is on disk first, so a swap cut short goes on from where it stopped, and one
    // that can't finish puts the old file back. The old file is moved, never written to.
    private async Task<DurableJobCompletion> ReplaceAsync(AllstarrDbContext db, SongReplacementRecord row, UserRecord user, CancellationToken token)
    {
        await moving.WaitAsync(token);
        try
        {
            var held = Path.Combine(Holding(row), Path.GetFileName(row.LibraryPath));
            var place = row.NewPath == null ? row.PlacedPath! : Path.ChangeExtension(row.LibraryPath, Path.GetExtension(row.NewPath));
            foreach (var path in new[] { row.LibraryPath, held, place }) PromotionRoots.RejectLinks(path);
            var swapped = File.Exists(held) && await IsAsync(place, row.NewSha256, token);
            if (!swapped)
            {
                if (row.NewPath == null || !await IsAsync(row.NewPath, row.NewSha256, token))
                    return await BackToReadyAsync(db, row, held, place, "The new file is gone. Discard this replacement and start again.");
                if (!File.Exists(held) && !await IsAsync(row.LibraryPath, row.OldSha256, token))
                    return await BackToReadyAsync(db, row, held, place, "Your file changed since you compared the two, so nothing was replaced. Discard this and start again.");
                if (place != row.LibraryPath && File.Exists(place))
                    return await BackToReadyAsync(db, row, held, place, "Another file already has the new one's name in that folder, so nothing was replaced.");
                row.PlacedPath = place;
                row.HeldPath = held;
                await SayAsync(db, row, "Swapping the files.", token);
                // From here the files move, and stopping half way because somebody restarts Allstarr would only leave more to undo.
                await SwapFilesAsync(row, held, place, CancellationToken.None);
            }
            PlaceWords(row, place);
            await FinishReplaceAsync(db, row, user, held, place, CancellationToken.None);
            if (row.NewPath is { } used && File.Exists(used)) File.Delete(used);
            DeleteFolder(SetAside(row));
            logger?.LogInformation("A library song was replaced; the old file is in the holding folder");
            return DurableJobCompletion.Success();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DbUpdateException and not DbUpdateConcurrencyException or DbException)
        {
            logger?.LogWarning("A library song could not be replaced ({ErrorType})", error.GetType().Name);
            db.ChangeTracker.Clear();
            var current = await db.SongReplacements.SingleAsync(item => item.Id == row.Id, CancellationToken.None);
            if (current.State != Replacing) return DurableJobCompletion.Success();
            return await BackToReadyAsync(db, current, current.HeldPath, current.PlacedPath, error is UnauthorizedAccessException
                ? "Allstarr isn't allowed to write in that folder, so nothing was replaced."
                : "The files couldn't be swapped, so your old one is back in its place.");
        }
        finally { moving.Release(); }
    }

    private async Task SwapFilesAsync(SongReplacementRecord row, string held, string place, CancellationToken token)
    {
        // The whole new file is in the song's own folder before the old one leaves it. Its name is not a song's, so a library
        // scan passing by leaves it alone.
        var staged = WorkingCopyNames.For(place, $".{row.Id:N}.partial", prefix: ".");
        try
        {
            if (File.Exists(staged)) File.Delete(staged);
            await files.CopyAsync(row.NewPath!, staged, token);
            using (var written = new FileStream(staged, FileMode.Open, FileAccess.ReadWrite)) written.Flush(flushToDisk: true);
            if (!await IsAsync(staged, row.NewSha256, token)) throw new IOException("The new file did not arrive whole in the music folder.");
            LookLike(staged, File.Exists(held) ? held : row.LibraryPath);
            if (!File.Exists(held))
            {
                var created = LibraryFileOwner.Missing(row.RootPath, Holding(row));
                Directory.CreateDirectory(Holding(row));
                LibraryFileOwner.MatchParent(created);
                files.MoveNoReplace(row.LibraryPath, held);
            }
            foreach (var type in Beside)
                MoveWhenThere(Path.ChangeExtension(row.LibraryPath, type), Path.ChangeExtension(held, type));
            files.MoveNoReplace(staged, place);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    private static void PlaceWords(SongReplacementRecord row, string place)
    {
        if (row.NewPath == null) return;
        var words = Path.ChangeExtension(row.NewPath, ".lrc");
        var beside = Path.ChangeExtension(place, ".lrc");
        if (!File.Exists(words) || File.Exists(beside)) return;
        File.Copy(words, beside);
        LookLike(beside, place);
    }

    // The library's records follow the file in one step: what Allstarr knows of the file it placed, which recording the song
    // is, and the scan that tells the media server.
    private async Task FinishReplaceAsync(AllstarrDbContext db, SongReplacementRecord row, UserRecord user, string held, string place, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await FollowAsync(db, row, row.LibraryPath, place, row.OldRecordingId, row.NewRecordingId, token);
        row.PlacedPath = place;
        row.HeldPath = held;
        row.State = Replaced;
        row.ReplacedAt = clock.UtcNow;
        row.Message = "Replaced. Your old file is kept until you delete it.";
        Touch(row);
        db.AuditEvents.Add(Audit(row, "song.replaced", user.Id));
        await jobs.EnqueueInExistingTransactionAsync(db, Scan(row, user, row.NewRecordingId, place, place == row.LibraryPath), token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    // Puts the old file back and keeps the new one outside the library, ready to be compared again.
    private async Task<DurableJobCompletion> RestoreAsync(AllstarrDbContext db, SongReplacementRecord row, UserRecord user, CancellationToken token)
    {
        await moving.WaitAsync(token);
        try
        {
            token = CancellationToken.None;
            var (held, place) = (row.HeldPath!, row.PlacedPath!);
            var aside = Path.Combine(SetAside(row), Path.GetFileName(place));
            foreach (var path in new[] { row.LibraryPath, held, place, aside }) PromotionRoots.RejectLinks(path);
            // With the old file still held, whatever is in its place is the new one, even if its tags were changed since.
            if (File.Exists(held))
            {
                if (File.Exists(place) && !File.Exists(aside))
                {
                    var created = LibraryFileOwner.Missing(row.RootPath, SetAside(row));
                    Directory.CreateDirectory(SetAside(row));
                    LibraryFileOwner.MatchParent(created);
                    files.MoveNoReplace(place, aside);
                    foreach (var type in Beside) MoveWhenThere(Path.ChangeExtension(place, type), Path.ChangeExtension(aside, type));
                }
                Directory.CreateDirectory(Path.GetDirectoryName(row.LibraryPath)!);
                files.MoveNoReplace(held, row.LibraryPath);
            }
            foreach (var type in Beside) MoveWhenThere(Path.ChangeExtension(held, type), Path.ChangeExtension(row.LibraryPath, type));
            if (!File.Exists(row.LibraryPath)) throw new IOException("The held file is missing.");

            var kept = File.Exists(aside);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await FollowAsync(db, row, place, row.LibraryPath, row.NewRecordingId, row.OldRecordingId, token);
            row.HeldPath = null;
            row.PlacedPath = null;
            row.ReplacedAt = null;
            row.NewPath = kept ? aside : null;
            row.NewSha256 = kept ? await HashAsync(aside, token) : null;
            row.State = kept ? Ready : Failed;
            row.Message = kept ? "Your old file is back." : "Your old file is back. The new one was gone already.";
            Touch(row);
            db.AuditEvents.Add(Audit(row, "song.restored", user.Id));
            await jobs.EnqueueInExistingTransactionAsync(db, Scan(row, user, row.OldRecordingId, row.LibraryPath, place == row.LibraryPath), token);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return DurableJobCompletion.Success();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("A replaced song's old file could not be put back ({ErrorType})", error.GetType().Name);
            var back = !File.Exists(row.HeldPath) && File.Exists(row.LibraryPath);
            if (!back) row.State = Replaced;
            await SayAsync(db, row, back ? "Your old file is back, but the records aren't updated yet. Try again."
                : "The old file couldn't be put back. It is still safe in the holding folder.", CancellationToken.None);
            return DurableJobCompletion.Failure("song_replacement_restore_failed", row.Message);
        }
        finally { moving.Release(); }
    }

    // Undoes what a swap got done and leaves the replacement waiting, with the reason on it.
    private async Task<DurableJobCompletion> BackToReadyAsync(AllstarrDbContext db, SongReplacementRecord row, string? held, string? place, string message)
    {
        if (held != null && File.Exists(held))
        {
            // Only the new file is ever removed from the song's place, and its own copy still waits outside the library.
            if (place != null && await IsAsync(place, row.NewSha256, CancellationToken.None) && row.NewPath is { } waiting && File.Exists(waiting))
            {
                File.Delete(place);
                if (File.Exists(Path.ChangeExtension(waiting, ".lrc"))) File.Delete(Path.ChangeExtension(place, ".lrc"));
            }
            if (!File.Exists(row.LibraryPath)) files.MoveNoReplace(held, row.LibraryPath);
        }
        if (held != null && !File.Exists(held))
        {
            foreach (var type in Beside) MoveWhenThere(Path.ChangeExtension(held, type), Path.ChangeExtension(row.LibraryPath, type));
            DeleteWhenEmpty(Holding(row));
            row.HeldPath = null;
            row.PlacedPath = null;
        }
        row.State = Ready;
        db.AuditEvents.Add(Audit(row, "song.replaced", row.RequestedByUserId, "failed"));
        await SayAsync(db, row, message, CancellationToken.None);
        return DurableJobCompletion.Failure("song_replacement_swap_failed", row.Message);
    }

    private async Task FollowAsync(AllstarrDbContext db, SongReplacementRecord row, string from, string to, Guid? was, Guid? now, CancellationToken token)
    {
        var at = clock.UtcNow;
        // A file Allstarr added itself: its record, and all that points at it, stands for the file now in its place.
        if (await db.ManagedFiles.SingleOrDefaultAsync(item => item.CanonicalPath == from && item.RemovedAt == null, token) is { } placed)
        {
            placed.CanonicalPath = to;
            placed.ContentSha256 = await HashAsync(to, token);
            placed.Length = new FileInfo(to).Length;
            var known = files.TryGetFileIdentity(to, out var identity);
            placed.FileSystemDeviceId = known ? identity.DeviceId : null;
            placed.FileSystemFileId = known ? identity.FileId : null;
            placed.FileSystemLinkCount = known ? identity.LinkCount : null;
            placed.Revision++;
            await db.SaveChangesAsync(token);
        }
        var songs = db.LibraryTracks.Where(item => item.Protocol == row.Protocol && item.BackendInstanceId == row.BackendInstanceId &&
            item.BackendItemId == row.BackendItemId);
        if (now is { } recording && now != was)
        {
            var ids = await songs.Select(item => (Guid?)item.Id).ToArrayAsync(token);
            // The song is this recording now, and so are the times it was played: a clean and an explicit version are two.
            await songs.ExecuteUpdateAsync(update => update.SetProperty(item => item.CanonicalRecordingId, recording)
                .SetProperty(item => item.UpdatedAt, at).SetProperty(item => item.Revision, item => item.Revision + 1), token);
            await db.ListeningEvents.Where(item => ids.Contains(item.LibraryTrackId) && item.CanonicalRecordingId == was)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.CanonicalRecordingId, recording)
                    .SetProperty(item => item.UpdatedAt, at).SetProperty(item => item.Revision, item => item.Revision + 1), token);
        }
        // What was read from the file that left says nothing about this one; the next scan and the next play read it again.
        await db.LibraryFileCodes.Where(item => item.Protocol == row.Protocol && item.BackendInstanceId == row.BackendInstanceId &&
            item.BackendItemId == row.BackendItemId).ExecuteDeleteAsync(token);
        await db.LibraryFileChecks.Where(item => item.Protocol == row.Protocol && item.BackendInstanceId == row.BackendInstanceId &&
            item.BackendItemId == row.BackendItemId).ExecuteUpdateAsync(update => update.SetProperty(item => item.State, LibraryFileCheckRecord.Unknown)
                .SetProperty(item => item.FileVersion, "").SetProperty(item => item.RangesJson, "[]")
                .SetProperty(item => item.HiddenAt, (DateTimeOffset?)null).SetProperty(item => item.Revision, item => item.Revision + 1), token);
    }

    private static DurableJobEnqueueRequest<BackendLibraryRefreshJobPayload> Scan(SongReplacementRecord row, UserRecord user, Guid? recording, string path, bool sameName) =>
        new("library.refresh", $"replacement:{row.Id:N}:{row.Revision}", new(row.BackendLibraryId, user.BackendInstanceId, user.BackendPrincipalId)
        {
            RecordingIds = recording is { } id ? [id] : null,
            Placed = recording is { } placed ? new() { [placed] = Path.GetRelativePath(row.RootPath, path).Replace('\\', '/') } : null,
            // A file of another kind has another name, and is another item to the media server.
            ReplacedItemId = sameName ? row.BackendItemId : null
        }, user.Id, CorrelationId: Category);

    private static async Task<bool> IsAsync(string path, string? sha256, CancellationToken token) =>
        sha256 != null && File.Exists(path) && await HashAsync(path, token) == sha256;

    private void MoveWhenThere(string from, string to)
    {
        if (File.Exists(from) && !File.Exists(to)) files.MoveNoReplace(from, to);
    }

    // The new file is the household's as the old one was: the same owner, the same permissions.
    private static void LookLike(string path, string model)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, File.GetUnixFileMode(model));
        if (LibraryFileOwner.TryOwner(model, out var owner)) _ = LibraryFileOwner.LChown(path, owner.User, owner.Group);
    }
}
