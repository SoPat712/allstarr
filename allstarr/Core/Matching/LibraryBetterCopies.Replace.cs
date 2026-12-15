using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class LibraryBetterCopies
{
    /// <summary>
    /// Carries out one approved proposal: downloads the better copy, checks that it decodes, is the song's length and
    /// is truly the better quality (not upsampled or padded), then swaps it in. The original goes to the library's
    /// holding folder and the better copy takes its place in the same folder; a failed step before the swap leaves the
    /// library exactly as it was, and a failed placement puts the original back.
    /// </summary>
    public async Task<DurableJobCompletion> ReplaceAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        var claim = execution.Claim;
        LibraryBetterCopyReplacePayload? payload;
        try { payload = claim.Payload.Deserialize<LibraryBetterCopyReplacePayload>(); }
        catch (JsonException) { payload = null; }
        if (payload == null || payload.ProposalId == Guid.Empty || claim.OwnerUserId is not { } owner)
            return DurableJobCompletion.Failure("better_copy_invalid", "The saved better-copy request is invalid.");
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await db.LibraryBetterCopies.SingleOrDefaultAsync(item => item.Id == payload.ProposalId && item.JobId == claim.JobId, token);
            if (row == null || row.State is not (Approved or Replacing) || row.DecidedByUserId != owner)
                return DurableJobCompletion.Cancelled();
            // A swap the host cut short after placing the better copy: finished when the original already reached the
            // holding folder, undone otherwise.
            if (row.NewManagedFileId != null) return await RecoverAsync(db, row, owner, "The swap was interrupted");
            await SaveStateAsync(db, row, Replacing, "Downloading the better copy.", token);
            if (await CheckLibraryFileAsync(db, row, token) is (_, { } refused)) return await FailAsync(db, row, owner, refused);

            var download = await downloads.DownloadAsync(new(row.Id, owner, claim.JobId, claim.CorrelationId, claim.AttemptNumber,
                row.ProposedProviderId, row.ProposedExternalId), token);
            if (download.Wait is { } wait)
            {
                await SaveStateAsync(db, row, Replacing, download.Error ?? "Waiting for the service to download the better copy.", token);
                return wait;
            }
            if (download.Path == null)
            {
                if (download.Retryable && claim.AttemptNumber < 3)
                {
                    await SaveStateAsync(db, row, Replacing, download.Error ?? "The service is unavailable right now; trying again.", token);
                    return DurableJobCompletion.Retry("better_copy_download_temporary", download.Error);
                }
                return await FailAsync(db, row, owner, (download.Error ?? "The better copy could not be downloaded.") + " Nothing was changed.");
            }

            await SaveStateAsync(db, row, Replacing, "Checking the downloaded copy.", token);
            var problem = await VerifyAsync(row, download.Path, token);
            if (problem != null) return await FailAsync(db, row, owner, problem + " Nothing was changed.");
            if (!await jobs.IsExecutionCurrentAsync(claim, token)) return DurableJobCompletion.Cancelled();
            await swapping.WaitAsync(token);
            try { return await SwapAsync(db, row, owner, claim.JobId, download.Path, token); }
            finally { swapping.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
                                       KeyNotFoundException or DbUpdateException)
        {
            logger?.LogWarning("A better copy could not be swapped in ({ErrorType})", error.GetType().Name);
            await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
            var row = await db.LibraryBetterCopies.SingleOrDefaultAsync(item => item.Id == payload.ProposalId && item.JobId == claim.JobId,
                CancellationToken.None);
            if (row?.State == Replaced) return DurableJobCompletion.Success();
            if (row == null || row.State is not (Approved or Replacing)) return DurableJobCompletion.Cancelled();
            if (row.NewManagedFileId != null) return await RecoverAsync(db, row, owner, "The swap stopped part way");
            // The swap never got as far as moving the original, so the library is as it was.
            return await FailAsync(db, row, owner, "The better copy could not be prepared. Nothing was changed.");
        }
        finally { Cleanup(payload.ProposalId); }
    }

    // A better copy was placed but the swap did not record its end. When the original already reached the holding
    // folder the swap is finished; otherwise the better copy is set aside and the original keeps what pointed at it.
    private async Task<DurableJobCompletion> RecoverAsync(AllstarrDbContext db, LibraryBetterCopyRecord row, Guid owner, string what)
    {
        var token = CancellationToken.None;
        await swapping.WaitAsync(token);
        try
        {
            var held = row.ManagedFileId is not { } originalId ? null : await db.LibraryQuarantine.AsNoTracking()
                .Where(item => item.ManagedFileId == originalId && item.RestoredAt == null)
                .OrderByDescending(item => item.QuarantinedAt).FirstOrDefaultAsync(token);
            var copy = await db.ManagedFiles.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.NewManagedFileId && item.RemovedAt == null, token);
            if (held != null && copy != null && row.DecidedAt is { } decided && held.QuarantinedAt >= decided)
                return await FinishAsync(db, row, owner, Path.TrimEndingDirectorySeparator(Path.GetFullPath(copy.TargetRootPath)),
                    held.Id, held.OriginalPath, copy.Id, copy.CanonicalPath, token);
            var aside = await SetAsideAsync(row, owner, token);
            return await FailAsync(db, row, owner, aside
                ? what + "; the original stays in place and the better copy is in the holding folder."
                : what + "; the original stays in place, but the better copy could not be moved aside: move it out of the library yourself.");
        }
        finally { swapping.Release(); }
    }

    // The library file the proposal was made for, still exactly as Allstarr placed it.
    private async Task<(ManagedFileOwnershipEntity? File, string? Error)> CheckLibraryFileAsync(AllstarrDbContext db,
        LibraryBetterCopyRecord row, CancellationToken token)
    {
        if (!row.Replaceable || row.ManagedFileId is not { } fileId)
            return (null, NotReplaceableText(row.NotReplaceableReason ?? "media-server-file", row.FilePath));
        var track = await db.LibraryTracks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.LibraryTrackId, token);
        if (track == null || LibraryTrackRecord.IsGone(track.IndexedAt))
            return (null, "The song is no longer in the library. Nothing was changed.");
        var placed = (await duplicates.PlacedFilesAsync(db, [track], token)).GetValueOrDefault(track.Id);
        if (placed == null || placed.Id != fileId)
            return (null, "The library file changed after this proposal was made, so Allstarr leaves it alone. Nothing was changed.");
        if (await BlockedAsync(db, placed, token) is { } blocked)
            return (null, blocked == "file-changed"
                ? "The library file changed after this proposal was made, so Allstarr leaves it alone. Nothing was changed."
                : NotReplaceableText(blocked, row.FilePath) + " Nothing was changed.");
        return (placed, null);
    }

    // Why the downloaded copy is not the better copy the proposal promised, or null when it is.
    private async Task<string?> VerifyAsync(LibraryBetterCopyRecord row, string path, CancellationToken token)
    {
        LibraryBetterCopyCheck check;
        try { check = await audio.VerifyAsync(path, token); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return "The downloaded copy did not decode as a complete song.";
        }
        if (check.Facts.DurationSeconds is not > 0 || row.DurationMilliseconds is not { } expected ||
            Math.Abs(check.Facts.DurationSeconds.Value * 1000 - expected) > DurationToleranceMilliseconds)
            return "The downloaded copy is not the same length as the song in the library.";
        var current = new LibraryBetterCopyFacts(row.CurrentFormat, row.CurrentCodec, row.CurrentBitDepth, row.CurrentSampleRate,
            row.CurrentBitrate, row.DurationMilliseconds / 1000d);
        var reason = Better(current, check.Facts.Codec, check.Facts.BitDepth, check.Facts.SampleRate);
        if (reason == null) return "The downloaded copy is not better than the file in the library.";
        return check.Verdict switch
        {
            "upsampled" => "The downloaded copy looks upsampled from a lower rate, so it is not truly better.",
            "padded-bit-depth" => "The downloaded copy's extra bits are padding, so it is not truly better.",
            "lossy-transcode-suspected" => "The downloaded copy looks converted from a lossy file, so it is not truly lossless.",
            // A higher sample rate that the check cannot confirm is not a proven improvement.
            "unknown" when reason == "sample-rate" => "The downloaded copy's higher sample rate could not be confirmed.",
            _ => null
        };
    }

    private async Task<DurableJobCompletion> SwapAsync(AllstarrDbContext db, LibraryBetterCopyRecord row, Guid owner, Guid jobId,
        string downloaded, CancellationToken token)
    {
        var (file, refused) = await CheckLibraryFileAsync(db, row, token);
        if (file == null) return await FailAsync(db, row, owner, refused!);
        var extension = Path.GetExtension(downloaded).ToLowerInvariant();
        if (extension.Length < 2) extension = "." + row.ProposedCodec switch { "alac" => "m4a", var codec => codec };
        // The better copy is tagged like the file it replaces, in a private folder, before anything in the library moves.
        var workspace = Workspace(row.Id);
        Directory.CreateDirectory(workspace);
        PromotionRoots.RejectLinks(workspace);
        var copy = Path.Combine(workspace, "copy" + extension);
        if (File.Exists(copy)) File.Delete(copy);
        await using (var input = File.OpenRead(downloaded))
        await using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await input.CopyToAsync(output, token);
        try { await audio.CopyTagsAsync(file.CanonicalPath, copy, token); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return await FailAsync(db, row, owner, "The library file's tags could not be copied to the better copy. Nothing was changed.");
        }
        string hash;
        await using (var stream = File.OpenRead(copy)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
        var length = new FileInfo(copy).Length;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(file.TargetRootPath));
        var relative = await DestinationAsync(db, root, file.CanonicalPath, extension, token);

        // The better copy goes in beside the original first, under a name of its own, so the original never leaves
        // before its replacement is in place.
        await SaveStateAsync(db, row, Replacing, "Placing the better copy beside the original.", token);
        ManagedFileRecord placed;
        try
        {
            var request = new ManagedFilePlacementRequest(new(file.RootId, root, file.OwnerUserId), copy, "",
                new(row.Title, row.Artist, row.Album, Extension: extension), jobId, file.ScopeKey, true, false, hash, length)
            {
                ReferenceKey = OwnReference(row)
            };
            using var scope = scopes.CreateScope();
            placed = (await scope.ServiceProvider.GetRequiredService<FilePlacementService>().PlacePromotionAsync(request, token, relative)).File;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or DbUpdateException)
        {
            logger?.LogWarning("A better copy could not be placed ({ErrorType})", error.GetType().Name);
            return await FailAsync(db, row, owner, "The better copy could not be placed beside the original. Nothing was changed.");
        }
        row.NewManagedFileId = placed.Id;
        row.NewFilePath = Clip(placed.CanonicalPath, 4096);
        await SaveStateAsync(db, row, Replacing, "Moving the original to the holding folder.", token);

        // What kept the original (its addition, hearts) keeps the better copy instead; a file still kept cannot be held.
        await MoveReferencesAsync(file.Id, placed.Id, null, token);
        var held = await duplicates.HoldAsync(file.Id, new(row.Protocol, row.BackendInstanceId, row.BackendItemId, row.BackendItemId,
            row.Title, row.Artist, row.Album), owner, Category, "better-copy.original-held", token);
        if (held == null)
        {
            var aside = await SetAsideAsync(row, owner, CancellationToken.None);
            return await FailAsync(db, row, owner, aside
                ? "The library file changed just before the swap; it stays in place and the better copy is in the holding folder."
                : "The library file changed just before the swap; it stays in place, but the better copy could not be moved aside: move it out of the library yourself.");
        }
        return await FinishAsync(db, row, owner, root, held.Id, held.OriginalPath, placed.Id, placed.CanonicalPath, token);
    }

    private async Task<DurableJobCompletion> FinishAsync(AllstarrDbContext db, LibraryBetterCopyRecord row, Guid owner, string root,
        Guid held, string originalPath, Guid placedId, string placedPath, CancellationToken token)
    {
        CopyLyrics(root, held, originalPath, placedPath);
        var now = clock.UtcNow;
        row.QuarantineId = held;
        row.NewManagedFileId = placedId;
        row.NewFilePath = Clip(placedPath, 4096);
        row.State = Replaced;
        row.Outcome = "Replaced. The original is in the holding folder and can be put back.";
        row.UpdatedAt = now;
        row.Revision++;
        db.AuditEvents.Add(Audit("better-copy.replaced", owner, row));
        await db.SaveChangesAsync(token);
        await QueueHandoverAsync(row, owner, root, placedPath, $"better-copy:{row.Id:N}:replaced", token);
        logger?.LogInformation("A library song was swapped for its better copy; the original is in the holding folder");
        return DurableJobCompletion.Success();
    }

    // Takes a placed better copy back out of the library: what was moved to it goes back to the original, its own
    // reference is let go, and it goes to the holding folder. Nothing is deleted.
    private async Task<bool> SetAsideAsync(LibraryBetterCopyRecord row, Guid owner, CancellationToken token)
    {
        if (row.NewManagedFileId is not { } copy) return true;
        try
        {
            await using (var db = await factory.CreateDbContextAsync(token))
                if (row.ManagedFileId is { } original && await db.ManagedFiles.AnyAsync(item => item.Id == original && item.RemovedAt == null, token))
                    await MoveReferencesAsync(copy, original, OwnReference(row), token);
            await ReleaseReferencesAsync(copy, token);
            var held = await duplicates.HoldAsync(copy, new(row.Protocol, row.BackendInstanceId, row.BackendItemId, row.BackendItemId,
                row.Title, row.Artist, row.Album), owner, Category, "better-copy.copy-held", token);
            row.NewQuarantineId = held?.Id;
            return held != null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or KeyNotFoundException or DbUpdateException)
        {
            logger?.LogWarning("A placed better copy could not be set aside ({ErrorType})", error.GetType().Name);
            return false;
        }
    }

    private static string OwnReference(LibraryBetterCopyRecord row) => $"better-copy:{row.Id:N}";

    // Moves every active reference from one placed file to another in the same scope, adding before releasing so the
    // file being moved to is never left unkept.
    private async Task MoveReferencesAsync(Guid from, Guid to, string? skip, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var references = await db.ManagedFileReferences.AsNoTracking().Where(item => item.ManagedFileId == from && item.ReleasedAt == null &&
            item.ReferenceKey != skip).ToArrayAsync(token);
        if (references.Length == 0) return;
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IManagedFileOwnershipStore>();
        foreach (var reference in references)
        {
            await store.AddReferenceAsync(to, new(Guid.CreateVersion7(), to, reference.OwnerUserId, reference.ScopeKey,
                reference.ReferenceKey, reference.CreatedAt), token);
            await store.ReleaseReferenceAsync(from, reference.ReferenceKey, token);
        }
    }

    // Lets go of a file's active references so it can be held, and returns them to be attached again.
    private async Task<IReadOnlyList<ManagedFileReferenceEntity>> ReleaseReferencesAsync(Guid file, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var references = await db.ManagedFileReferences.AsNoTracking().Where(item => item.ManagedFileId == file && item.ReleasedAt == null)
            .ToArrayAsync(token);
        if (references.Length == 0) return references;
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IManagedFileOwnershipStore>();
        foreach (var reference in references) await store.ReleaseReferenceAsync(file, reference.ReferenceKey, token);
        return references;
    }

    private async Task AttachReferencesAsync(Guid file, IEnumerable<ManagedFileReferenceEntity> references, CancellationToken token)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IManagedFileOwnershipStore>();
        foreach (var reference in references)
            await store.AddReferenceAsync(file, new(Guid.CreateVersion7(), file, reference.OwnerUserId, reference.ScopeKey,
                reference.ReferenceKey, reference.CreatedAt), token);
    }

    /// <summary>
    /// Puts the original back after a swap: the better copy goes to the holding folder and the original returns to its
    /// place. Only the person who may approve the proposal may do this. Refused, with nothing moved, when either file
    /// changed or another file has the original's place.
    /// </summary>
    public async Task<LibraryBetterCopyDecision> RestoreAsync(LibraryBetterCopyViewer viewer, Guid id, CancellationToken token)
    {
        await swapping.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await Visible(db, viewer).SingleOrDefaultAsync(item => item.Id == id, token);
            if (Refuse(row, viewer, id, Replaced) is { } refused) return refused;
            if (row!.NewManagedFileId is not { } copy || row.QuarantineId is not { } original)
                return new(id, false, "conflict", "This swap has nothing recorded to put back.", null);
            // A file still kept cannot be held: the better copy lets go of what keeps it, and the original takes it back.
            var references = await ReleaseReferencesAsync(copy, token);
            var held = await duplicates.HoldAsync(copy, new(row.Protocol, row.BackendInstanceId, row.BackendItemId, row.BackendItemId,
                row.Title, row.Artist, row.Album), viewer.UserId, Category, "better-copy.copy-held", token);
            if (held == null)
            {
                await AttachReferencesAsync(copy, references, CancellationToken.None);
                return new(id, false, "conflict", "The better copy changed or is missing, so nothing was moved.", null);
            }
            var back = await duplicates.RestoreAsync(row.Protocol, row.BackendInstanceId, original, viewer.UserId, token);
            if (back != true)
            {
                await duplicates.RestoreAsync(row.Protocol, row.BackendInstanceId, held.Id, viewer.UserId, CancellationToken.None);
                await AttachReferencesAsync(copy, references, CancellationToken.None);
                return new(id, false, "conflict", "Another file now has the original's place, or the held original is missing; nothing was moved.", null);
            }
            if (row.ManagedFileId is { } restored)
                await AttachReferencesAsync(restored, references.Where(item => item.ReferenceKey != OwnReference(row)), CancellationToken.None);
            var now = clock.UtcNow;
            row.State = Restored;
            row.NewQuarantineId = held.Id;
            row.DismissedRank = row.QualityRank;
            row.DecidedByUserId = viewer.UserId;
            row.DecidedAt = now;
            row.Outcome = "The original is back. The better copy is in the holding folder.";
            row.UpdatedAt = now;
            row.Revision++;
            db.AuditEvents.Add(Audit("better-copy.restored", viewer.UserId, row));
            await db.SaveChangesAsync(token);
            if (row.ManagedFileId is { } fileId && await db.ManagedFiles.AsNoTracking().SingleOrDefaultAsync(item => item.Id == fileId, token) is { } file)
                await QueueHandoverAsync(row, viewer.UserId, Path.TrimEndingDirectorySeparator(Path.GetFullPath(file.TargetRootPath)),
                    file.CanonicalPath, $"better-copy:{row.Id:N}:restored", token);
            return new(id, true, null, null, View(row, viewer, await NamesAsync(db, [row], token)));
        }
        finally { swapping.Release(); }
    }

    // Beside the original, under its name with the better copy's extension; numbered when that name is taken by a file
    // or by Allstarr's records (the held original keeps its own name for its return).
    private static async Task<string> DestinationAsync(AllstarrDbContext db, string root, string original, string extension,
        CancellationToken token)
    {
        var relative = Path.GetRelativePath(root, Path.ChangeExtension(original, extension)).Replace('\\', '/');
        var ownLyrics = Path.ChangeExtension(Path.GetFullPath(original), ".lrc");
        for (var attempt = 1; attempt < 100; attempt++)
        {
            var candidate = attempt == 1 ? relative : PromotionNaming.AddCollisionSuffix(relative, attempt);
            var path = Path.GetFullPath(Path.Combine(root, candidate));
            var lyrics = Path.ChangeExtension(path, ".lrc");
            if (!File.Exists(path) && !Directory.Exists(path) && (lyrics == ownLyrics || !File.Exists(lyrics)) &&
                !await db.ManagedFiles.AsNoTracking().AnyAsync(item => item.CanonicalPath == path, token))
                return candidate;
        }
        throw new IOException("No free name was found beside the original.");
    }

    // The lyrics sidecar went to the holding folder with the original; the better copy gets its own copy of it.
    private void CopyLyrics(string root, Guid held, string originalPath, string placed)
    {
        try
        {
            var source = Path.Combine(root, LibraryDuplicates.HoldingFolder, held.ToString("N"),
                Path.GetFileNameWithoutExtension(originalPath) + ".lrc");
            var target = Path.ChangeExtension(placed, ".lrc");
            if (!File.Exists(source) || File.Exists(target)) return;
            PromotionRoots.RejectLinks(source);
            File.Copy(source, target, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogInformation("The original's lyrics file was not copied beside its better copy ({ErrorType})", error.GetType().Name);
        }
    }

    // Once the media server lists the file now in place, whatever pointed at the song that left (playlists, matches,
    // plays, hearts) follows it, as it does for a song added to the library.
    private async Task QueueHandoverAsync(LibraryBetterCopyRecord row, Guid user, string root, string placed, string key,
        CancellationToken token)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var account = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == user && item.Enabled, token);
            if (account == null || account.BackendInstanceId != row.BackendInstanceId || string.IsNullOrWhiteSpace(row.BackendLibraryId)) return;
            var relative = Path.GetRelativePath(root, placed);
            await jobs.EnqueueAsync(new DurableJobEnqueueRequest<BackendLibraryRefreshJobPayload>("library.refresh", key,
                new(row.BackendLibraryId, account.BackendInstanceId, account.BackendPrincipalId)
                {
                    RecordingIds = row.CanonicalRecordingId is { } recording ? [recording] : null,
                    Placed = row.CanonicalRecordingId is { } placedRecording && !Path.IsPathRooted(relative) &&
                             !relative.StartsWith("..", StringComparison.Ordinal)
                        ? new() { [placedRecording] = relative }
                        : null
                }, user, CorrelationId: Category), token);
        }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException or InvalidOperationException or DbUpdateException)
        {
            logger?.LogWarning("The library scan after a better-copy change could not be queued ({ErrorType})", error.GetType().Name);
        }
    }

    private async Task SaveStateAsync(AllstarrDbContext db, LibraryBetterCopyRecord row, string state, string outcome, CancellationToken token)
    {
        row.State = state;
        row.Outcome = Clip(outcome, 1000);
        row.UpdatedAt = clock.UtcNow;
        row.Revision++;
        await db.SaveChangesAsync(token);
    }

    private async Task<DurableJobCompletion> FailAsync(AllstarrDbContext db, LibraryBetterCopyRecord row, Guid owner, string reason)
    {
        row.State = Failed;
        row.Outcome = Clip(reason, 1000);
        row.UpdatedAt = clock.UtcNow;
        row.Revision++;
        db.AuditEvents.Add(Audit("better-copy.failed", owner, row, "failed"));
        await db.SaveChangesAsync(CancellationToken.None);
        return DurableJobCompletion.Failure("better_copy_failed", row.Outcome);
    }

    private string Workspace(Guid id)
    {
        var path = Path.Combine(Path.GetFullPath(workspaces.RootPath), "better-copies", id.ToString("N"));
        PromotionRoots.RejectLinks(path);
        return path;
    }

    private void Cleanup(Guid id)
    {
        try
        {
            var path = Workspace(id);
            if (!Directory.Exists(path)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                PromotionRoots.RejectLinks(entry);
                if (Directory.Exists(entry)) return;
            }
            Directory.Delete(path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogInformation("A better copy's private folder was not removed ({ErrorType})", error.GetType().Name);
        }
    }
}
