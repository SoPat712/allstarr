using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.ManagedFiles;

public sealed partial class FilePlacementService(IManagedFileOwnershipStore ownership, IManagedFileOperations files)
{
    public Task<ManagedFilePlacementResult> PlaceAsync(ManagedFilePlacementRequest request, CancellationToken cancellationToken = default) =>
        PlaceAsync(request, reuseExisting: true, cancellationToken);

    internal Task<ManagedFilePlacementResult> PlacePromotionAsync(ManagedFilePlacementRequest request, CancellationToken cancellationToken,
        string? relativePath = null, bool collisionSafe = false) =>
        PlaceAsync(request, reuseExisting: true, cancellationToken, exactDestination: !collisionSafe, relativePath, numberedCollisions: collisionSafe);

    internal Task<ManagedFilePlacementResult> PlaceFreshHouseholdAsync(
        ManagedFilePlacementRequest request, CancellationToken cancellationToken)
    {
        if (request.Root.OwnerUserId != null || request.SourceJobId != null)
            throw new UnauthorizedAccessException("Fresh kept placement requires household ownership.");
        return PlaceAsync(request, reuseExisting: false, cancellationToken);
    }

    private async Task<ManagedFilePlacementResult> PlaceAsync(
        ManagedFilePlacementRequest request, bool reuseExisting, CancellationToken cancellationToken, bool exactDestination = false,
        string? relativePath = null, bool numberedCollisions = false)
    {
        var prepared = await PrepareAsync(request, reuseExisting, cancellationToken, exactDestination, relativePath, numberedCollisions);
        return prepared.Done ?? await FinishAsync(prepared.Staged!, cancellationToken);
    }

    // A placement that found its file already there (Done), or one copied into the hidden staging folder and verified,
    // waiting to be moved into place (Staged).
    private sealed record PreparedPlacement(ManagedFilePlacementResult? Done, StagedPlacement? Staged);

    private sealed record StagedPlacement(ManagedFilePlacementRequest Request, string Root, string Target, string Staging,
        string Journal, string ReferenceKey, string Fingerprint, long Length, ManagedFilePlacementMethod Method);

    private async Task<PreparedPlacement> PrepareAsync(
        ManagedFilePlacementRequest request, bool reuseExisting, CancellationToken cancellationToken, bool exactDestination = false,
        string? relativePath = null, bool numberedCollisions = false, ISet<string>? claimed = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!StringComparer.Ordinal.Equals(
                request.ScopeKey,
                ManagedFileScopeKey.Create(request.Root.OwnerUserId, request.Root.Id)))
            throw new UnauthorizedAccessException("The managed-file scope key does not match its owner and root.");
        var root = ValidateRoot(request.Root.CanonicalPath);
        var source = Path.GetFullPath(request.SourcePath);
        if (!File.Exists(source))
            throw new FileNotFoundException("The placement source does not exist.", source);
        RejectSymlinkLeaf(source);

        var relative = relativePath ?? ManagedPathTemplate.Render(request.PathTemplate, request.Track);
        var requestedTarget = ContainedPath(root, relative);
        var fingerprint = await FingerprintAsync(source, cancellationToken);
        var length = new FileInfo(source).Length;
        ValidateExpectedSource(request, fingerprint, length);
        var referenceKey = ResolveReferenceKey(request);
        var journal = PlacementJournalPath(root, request, referenceKey);
        var compatible = reuseExisting
            ? await ownership.FindCompatibleAsync(request.Root.Id, fingerprint, request.ScopeKey, cancellationToken)
            : null;
        if (compatible is not null && File.Exists(compatible.CanonicalPath) &&
            (!exactDestination || compatible.CanonicalPath == requestedTarget))
        {
            ValidateCompatibleOwnership(request, compatible);
            await ValidateExistingManagedFileAsync(root, compatible, fingerprint, length, cancellationToken);
            var reused = await ownership.AddReferenceAsync(compatible.Id,
                CreateReference(request, compatible.Id, referenceKey), cancellationToken);
            DeleteJournal(journal);
            return new(new(reused, true), null);
        }

        var requestedRecord = reuseExisting ? await ownership.FindByPathAsync(requestedTarget, cancellationToken) : null;
        if (requestedRecord is not null && requestedRecord.ContentSha256 == fingerprint && File.Exists(requestedTarget))
        {
            ValidateCompatibleOwnership(request, requestedRecord);
            await ValidateExistingManagedFileAsync(root, requestedRecord, fingerprint, length, cancellationToken);
            var reused = await ownership.AddReferenceAsync(requestedRecord.Id,
                CreateReference(request, requestedRecord.Id, referenceKey), cancellationToken);
            DeleteJournal(journal);
            return new(new(reused, true), null);
        }

        Directory.CreateDirectory(root);
        RejectSymlinkLeaf(root);
        var pending = await ReadJournalAsync(journal, cancellationToken);
        if (pending is not null)
        {
            ValidateJournal(pending, request, root, fingerprint, length, referenceKey);
            if (exactDestination && pending.TargetPath != requestedTarget)
                throw new IOException("The saved promotion destination differs from the preview.");
            if (File.Exists(pending.TargetPath))
                return new(await AdoptFinalizedJournalAsync(pending, request, root, referenceKey, journal, cancellationToken), null);
            if (File.Exists(pending.StagingPath)) File.Delete(pending.StagingPath);
            DeleteJournal(journal);
            pending = null;
        }

        // A library file Allstarr placed and someone has since deleted leaves its record holding the name. That record
        // is closed here, so a song added again gets its own name back and not "(2)".
        if (numberedCollisions && !File.Exists(requestedTarget) && !Directory.Exists(requestedTarget) &&
            await ownership.IsPathReservedAsync(requestedTarget, cancellationToken))
            await ownership.ForgetMissingAsync(requestedTarget, cancellationToken);
        if (exactDestination && (File.Exists(requestedTarget) || Directory.Exists(requestedTarget) ||
            await ownership.IsPathReservedAsync(requestedTarget, cancellationToken)))
            throw new IOException("The promotion destination already exists; no existing file was overwritten.");
        var target = exactDestination ? requestedTarget : await ResolveCollisionAsync(requestedTarget, fingerprint, cancellationToken, numberedCollisions ? root : null, claimed);
        claimed?.Add(target);
        // The song's folder is made only when the song moves in, so the media server never meets an empty album folder.
        RejectSymlinksUnder(root, Path.GetDirectoryName(target)!);

        var stagingDirectory = ContainedPath(root, ".allstarr-staging");
        var created = LibraryFileOwner.Missing(root, stagingDirectory);
        Directory.CreateDirectory(stagingDirectory);
        RejectSymlinksUnder(root, stagingDirectory);
        LibraryFileOwner.MatchParent(created);
        var staging = Path.Combine(stagingDirectory, $"{Guid.NewGuid():N}.partial");
        pending = new PlacementJournal(
            1, request.Root.Id, request.Root.OwnerUserId, request.ScopeKey, referenceKey, root, target, staging,
            fingerprint, length, request.SourceJobId, null, DateTimeOffset.UtcNow);
        await WriteJournalAsync(journal, pending, cancellationToken);
        try
        {
            var method = await MaterializeAsync(request, source, staging, cancellationToken);
            var stagedFingerprint = await FingerprintAsync(staging, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fingerprint), Convert.FromHexString(stagedFingerprint)))
                throw new IOException("The staged managed file failed content verification.");

            pending = pending with { PlacementMethod = method };
            await WriteJournalAsync(journal, pending, cancellationToken);
            return new(null, new(request, root, target, staging, journal, referenceKey, fingerprint, length, method));
        }
        catch
        {
            if (File.Exists(staging)) File.Delete(staging);
            throw;
        }
    }

    private async Task<ManagedFilePlacementResult> FinishAsync(StagedPlacement staged, CancellationToken cancellationToken)
    {
        var (request, root, target, staging, journal) = (staged.Request, staged.Root, staged.Target, staged.Staging, staged.Journal);
        try
        {
            var created = LibraryFileOwner.Missing(root, Path.GetDirectoryName(target)!);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            RejectSymlinksUnder(root, Path.GetDirectoryName(target)!);
            LibraryFileOwner.MatchParent(created);
            files.MoveNoReplace(staging, target);
            LibraryFileOwner.MatchParent(target);
            var identity = files.TryGetFileIdentity(target, out var currentIdentity) ? currentIdentity : null;
            var record = new ManagedFileRecord(Guid.NewGuid(), request.Root.Id, target, staged.Fingerprint, staged.Length, staged.Method,
                request.Root.OwnerUserId, request.SourceJobId,
                request.ScopeKey, 1, true, DateTimeOffset.UtcNow)
            {
                TargetRootPath = root,
                FileSystemDeviceId = identity?.DeviceId,
                FileSystemFileId = identity?.FileId,
                FileSystemLinkCount = identity?.LinkCount
            };
            try
            {
                var placed = await ownership.AddAsync(record, CreateReference(request, record.Id, staged.ReferenceKey), cancellationToken);
                DeleteJournal(journal);
                return new(placed, false);
            }
            catch
            {
                // A finalized file is removed only when its ownership record failed.
                File.Delete(target);
                DeleteJournal(journal);
                throw;
            }
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private async Task<ManagedFilePlacementResult> AdoptFinalizedJournalAsync(
        PlacementJournal pending,
        ManagedFilePlacementRequest request,
        string root,
        string referenceKey,
        string journalPath,
        CancellationToken cancellationToken)
    {
        RejectSymlinksUnder(root, pending.TargetPath);
        var actualLength = new FileInfo(pending.TargetPath).Length;
        if (actualLength != pending.Length)
            throw new IOException("A finalized placement journal points to a file with the wrong length.");
        var actualHash = await FingerprintAsync(pending.TargetPath, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(pending.ContentSha256), Convert.FromHexString(actualHash)))
            throw new IOException("A finalized placement journal points to a file with the wrong content.");

        var existing = await ownership.FindByPathAsync(pending.TargetPath, cancellationToken);
        if (existing is not null)
        {
            ValidateCompatibleOwnership(request, existing);
            var reused = await ownership.AddReferenceAsync(existing.Id,
                CreateReference(request, existing.Id, referenceKey), cancellationToken);
            DeleteJournal(journalPath);
            return new(reused, true);
        }

        var identity = files.TryGetFileIdentity(pending.TargetPath, out var currentIdentity) ? currentIdentity : null;
        var record = new ManagedFileRecord(
            Guid.NewGuid(), request.Root.Id, pending.TargetPath, pending.ContentSha256, pending.Length,
            pending.PlacementMethod ?? ManagedFilePlacementMethod.Copy, request.Root.OwnerUserId,
            request.SourceJobId, request.ScopeKey,
            1, true, DateTimeOffset.UtcNow)
        {
            TargetRootPath = root,
            FileSystemDeviceId = identity?.DeviceId,
            FileSystemFileId = identity?.FileId,
            FileSystemLinkCount = identity?.LinkCount
        };
        var adopted = await ownership.AddAsync(record, CreateReference(request, record.Id, referenceKey), cancellationToken);
        DeleteJournal(journalPath);
        return new(adopted, true);
    }

    private static string PlacementJournalPath(string root, ManagedFilePlacementRequest request, string referenceKey)
    {
        var material = $"{request.Root.OwnerUserId:N}|{request.Root.Id:N}|{request.ScopeKey}|{referenceKey}";
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        return ContainedPath(root, Path.Combine(".allstarr-staging", $"{name}.placement.json"));
    }

    private static async Task<PlacementJournal?> ReadJournalAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, FileOptions.Asynchronous);
        return await JsonSerializer.DeserializeAsync<PlacementJournal>(stream, cancellationToken: cancellationToken)
            ?? throw new IOException("The managed-file placement journal is empty.");
    }

    private static async Task WriteJournalAsync(string path, PlacementJournal journal, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, journal, cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void ValidateJournal(
        PlacementJournal journal,
        ManagedFilePlacementRequest request,
        string root,
        string fingerprint,
        long length,
        string referenceKey)
    {
        if (journal.Version != 1 || journal.RootId != request.Root.Id ||
            journal.OwnerUserId != request.Root.OwnerUserId ||
            !StringComparer.Ordinal.Equals(journal.ScopeKey, request.ScopeKey) ||
            !StringComparer.Ordinal.Equals(journal.ReferenceKey, referenceKey) ||
            !StringComparer.Ordinal.Equals(journal.RootPath, root) ||
            !StringComparer.Ordinal.Equals(journal.ContentSha256, fingerprint) || journal.Length != length)
            throw new IOException("The managed-file placement journal does not match this operation.");
        _ = ContainedPath(root, Path.GetRelativePath(root, journal.TargetPath));
        _ = ContainedPath(root, Path.GetRelativePath(root, journal.StagingPath));
    }

    private static void DeleteJournal(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private sealed record PlacementJournal(
        int Version,
        Guid RootId,
        Guid? OwnerUserId,
        string ScopeKey,
        string ReferenceKey,
        string RootPath,
        string TargetPath,
        string StagingPath,
        string ContentSha256,
        long Length,
        Guid? SourceJobId,
        ManagedFilePlacementMethod? PlacementMethod,
        DateTimeOffset CreatedAt);

    private async Task<ManagedFilePlacementMethod> MaterializeAsync(ManagedFilePlacementRequest request, string source, string staging, CancellationToken cancellationToken)
    {
        // Hardlinks remain disabled until immutability is represented by a durable
        // lease. A caller boolean cannot prevent later tagging of the shared inode.
        if (files.TryCreateReflink(staging, source))
            return ManagedFilePlacementMethod.Reflink;
        await files.CopyAsync(source, staging, cancellationToken);
        return ManagedFilePlacementMethod.Copy;
    }

    private async Task<string> ResolveCollisionAsync(string requested, string fingerprint, CancellationToken cancellationToken, string? numberedRoot = null,
        ISet<string>? claimed = null)
    {
        if (!File.Exists(requested) && !Directory.Exists(requested) && claimed?.Contains(requested) != true &&
            !await ownership.IsPathReservedAsync(requested, cancellationToken)) return requested;
        var directory = Path.GetDirectoryName(requested)!;
        var stem = Path.GetFileNameWithoutExtension(requested);
        var extension = Path.GetExtension(requested);
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var suffix = attempt == 0 ? fingerprint[..12] : $"{fingerprint[..12]}-{attempt}";
            var candidate = numberedRoot != null
                ? allstarr.Core.Enrichment.PromotionNaming.ContainedPath(numberedRoot,
                    allstarr.Core.Enrichment.PromotionNaming.AddCollisionSuffix(Path.GetRelativePath(numberedRoot, requested), attempt + 2))
                : Path.Combine(directory, $"{stem} [{suffix}]{extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && claimed?.Contains(candidate) != true &&
                !await ownership.IsPathReservedAsync(candidate, cancellationToken)) return candidate;
        }
        throw new IOException("Unable to resolve a safe managed-file name collision.");
    }

    private static string ValidateRoot(string configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot) || !Path.IsPathRooted(configuredRoot))
            throw new ArgumentException("A managed-file root must be an absolute path.", nameof(configuredRoot));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredRoot));
        if (Directory.Exists(root)) RejectSymlinkLeaf(root);
        return root;
    }

    private static string ContainedPath(string root, string relative)
    {
        var candidate = Path.GetFullPath(Path.Combine(root, relative));
        var rootWithSeparator = root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSeparator, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The managed-file path escapes its configured root.");
        return candidate;
    }

    private static void RejectSymlinkLeaf(string path)
    {
        var full = Path.GetFullPath(path);
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Managed-file paths may not traverse symbolic links.");
    }

    private static void RejectSymlinksUnder(string root, string path)
    {
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".")
        {
            RejectSymlinkLeaf(root);
            return;
        }
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        RejectSymlinkLeaf(current);
        for (var index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Managed-file paths may not traverse symbolic links.");
        }
    }

    private async Task<string> FingerprintAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = files.OpenRead(path, sequential: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static void ValidateExpectedSource(ManagedFilePlacementRequest request, string fingerprint, long length)
    {
        if (request.ExpectedLength.HasValue && request.ExpectedLength.Value != length)
            throw new IOException("The placement source length no longer matches its verified artifact.");
        if (request.ExpectedContentSha256 is null) return;

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(request.ExpectedContentSha256);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("The expected placement checksum is invalid.", exception);
        }

        if (expected.Length != SHA256.HashSizeInBytes ||
            !CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(fingerprint)))
            throw new IOException("The placement source no longer matches its verified artifact.");
    }

    internal Task VerifyOwnedFileAsync(ManagedFileRecord record, CancellationToken cancellationToken)
    {
        if (!record.IsManaged || record.ScopeKey != ManagedFileScopeKey.Create(record.OwnerUserId, record.RootId))
            throw new UnauthorizedAccessException("The managed file ownership scope is invalid.");
        return ValidateExistingManagedFileAsync(ValidateRoot(record.TargetRootPath), record,
            record.ContentSha256, record.Length, cancellationToken);
    }

    internal void VerifyOwnedFileIdentity(ManagedFileRecord record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!record.IsManaged || record.ScopeKey != ManagedFileScopeKey.Create(record.OwnerUserId, record.RootId))
            throw new UnauthorizedAccessException("The managed file ownership scope is invalid.");
        ValidateExistingIdentity(ValidateRoot(record.TargetRootPath), record, requireRecordedIdentity: true);
    }

    internal Stream OpenOwnedPlaybackRead(ManagedFileRecord record, CancellationToken cancellationToken)
    {
        VerifyOwnedFileIdentity(record, cancellationToken);
        var stream = files.OpenRead(record.CanonicalPath);
        try
        {
            VerifyOwnedFileIdentity(record, cancellationToken);
            if (stream.Length != record.Length || !files.TryGetFileIdentity(stream, out var identity) ||
                !StringComparer.Ordinal.Equals(record.FileSystemDeviceId, identity.DeviceId) ||
                !StringComparer.Ordinal.Equals(record.FileSystemFileId, identity.FileId))
                throw new IOException("The opened managed file no longer matches its ownership record.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private async Task ValidateExistingManagedFileAsync(
        string root,
        ManagedFileRecord record,
        string expectedFingerprint,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        var path = ValidateExistingIdentity(root, record);
        if (record.Length != expectedLength)
            throw new IOException("The existing managed file length no longer matches its ownership record.");
        var actual = await FingerprintAsync(path, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedFingerprint), Convert.FromHexString(actual)) ||
            !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(record.ContentSha256), Convert.FromHexString(actual)))
            throw new IOException("The existing managed file content no longer matches its ownership record.");
    }

    private string ValidateExistingIdentity(string root, ManagedFileRecord record, bool requireRecordedIdentity = false)
    {
        if (record.PlacementMethod == ManagedFilePlacementMethod.Adopted)
        {
            for (var ancestor = new DirectoryInfo(root); ancestor is not null; ancestor = ancestor.Parent)
            {
                if (ancestor.LinkTarget is not null)
                    throw new UnauthorizedAccessException("The imported file root contains a symbolic link.");
            }
        }
        var path = Path.GetFullPath(record.CanonicalPath);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The existing managed file is outside its recorded root.");
        RejectSymlinksUnder(root, path);
        var info = new FileInfo(path);
        if (info.Length != record.Length)
            throw new IOException("The existing managed file length no longer matches its ownership record.");
        if (requireRecordedIdentity && (string.IsNullOrWhiteSpace(record.FileSystemDeviceId) ||
            string.IsNullOrWhiteSpace(record.FileSystemFileId)))
            throw new IOException("The managed file has no recorded filesystem identity.");
        if (!string.IsNullOrWhiteSpace(record.FileSystemDeviceId) &&
            !string.IsNullOrWhiteSpace(record.FileSystemFileId) &&
            (!files.TryGetFileIdentity(path, out var identity) ||
             !StringComparer.Ordinal.Equals(record.FileSystemDeviceId, identity.DeviceId) ||
             !StringComparer.Ordinal.Equals(record.FileSystemFileId, identity.FileId)))
            throw new IOException("The existing managed file identity no longer matches its ownership record.");
        return path;
    }

    private static string ResolveReferenceKey(ManagedFilePlacementRequest request)
    {
        var value = string.IsNullOrWhiteSpace(request.ReferenceKey)
            ? request.SourceJobId?.ToString("N") ?? Guid.NewGuid().ToString("N")
            : request.ReferenceKey.Trim();
        if (value.Length > 1000)
            throw new ArgumentException("Managed-file reference keys cannot exceed 1000 characters.", nameof(request));
        return value;
    }

    private static ManagedFileReference CreateReference(
        ManagedFilePlacementRequest request,
        Guid managedFileId,
        string referenceKey) => new(
        Guid.NewGuid(), managedFileId, request.Root.OwnerUserId,
        request.ScopeKey, referenceKey, DateTimeOffset.UtcNow);

    private static void ValidateCompatibleOwnership(ManagedFilePlacementRequest request, ManagedFileRecord record)
    {
        if (record.OwnerUserId != request.Root.OwnerUserId ||
            !StringComparer.Ordinal.Equals(record.ScopeKey, request.ScopeKey))
            throw new UnauthorizedAccessException("The existing managed file is outside the requested ownership scope.");
    }
}
