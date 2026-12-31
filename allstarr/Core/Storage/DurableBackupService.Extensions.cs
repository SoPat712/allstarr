using System.IO.Compression;
using allstarr.Providers.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

// The database says which extensions are installed and what they may do, but their files live beside it. A backup packs
// those files too. Each package is in a folder named after its content hash, which its database row also holds.
public sealed partial class DurableBackupService
{
    private const long MaximumExtensionBytes = 512L * 1024 * 1024;
    private const int MaximumExtensionFiles = 20_000;

    private sealed record InstalledExtension(Guid Id, string Name, string Version, string ContentSha256, string PackagePath);

    private string ExtensionsDirectory =>
        Path.GetFullPath(configuration?["Extensions:Directory"] ?? Path.Combine(options.DataDirectory, "extensions"));

    private async Task WriteExtensionPackagesAsync(string path, string databasePath, CancellationToken token)
    {
        await using var db = OpenDatabaseFile(databasePath, SqliteOpenMode.ReadOnly);
        await using var output = CreatePrivateFile(path);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var packed = new HashSet<string>(StringComparer.Ordinal);
            long bytes = 0;
            var count = 0;
            foreach (var extension in await ExtensionsWithFilesAsync(db, token))
            {
                if (packed.Contains(extension.ContentSha256)) continue;
                try
                {
                    if (!HoldsPackage(extension.PackagePath, extension.ContentSha256))
                    {
                        logger?.LogWarning("The backup doesn't include the extension {Extension} {Version}: its files are missing or damaged", extension.Name, extension.Version);
                        continue;
                    }
                    var files = new DirectoryInfo(extension.PackagePath).GetFiles("*", SearchOption.AllDirectories);
                    var size = files.Sum(file => file.Length);
                    if (bytes + size > MaximumExtensionBytes || count + files.Length > MaximumExtensionFiles)
                    {
                        logger?.LogWarning("The backup doesn't include the extension {Extension} {Version}: it holds as many extension files as it can", extension.Name, extension.Version);
                        continue;
                    }
                    bytes += size;
                    count += files.Length;
                    foreach (var file in files)
                    {
                        var name = Path.GetRelativePath(extension.PackagePath, file.FullName).Replace('\\', '/');
                        await archive.CreateEntryFromFileAsync(file.FullName, $"{extension.ContentSha256}/{name}", CompressionLevel.Fastest, token);
                    }
                    packed.Add(extension.ContentSha256);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // An update or removal can take the files away meanwhile. A half-packed extension fails its hash on restore.
                    logger?.LogWarning("The backup doesn't include the extension {Extension} {Version}: its files couldn't be read ({ExceptionType})",
                        extension.Name, extension.Version, error.GetType().Name);
                }
            }
        }
        await FlushAsync(output, token);
    }

    // Runs after the database is back, because an extension's row may need the folder it has on this server. Safe to
    // repeat, and an extension that can't be put back never keeps the server from starting.
    private async Task RestoreExtensionPackagesAsync(string path, CancellationToken token)
    {
        using var archive = OpenExtensionArchive(path);
        await using var db = OpenDatabaseFile(options.DatabasePath, SqliteOpenMode.ReadWrite);
        foreach (var extension in await ExtensionsWithFilesAsync(db, token))
        {
            if (IsInside(ExtensionsDirectory, extension.PackagePath) && HoldsPackage(extension.PackagePath, extension.ContentSha256)) continue;
            try
            {
                var folder = await UnpackExtensionAsync(archive, extension, token);
                await db.ExtensionPackages.Where(item => item.Id == extension.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.PackagePath, folder), token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or BackupVerificationException)
            {
                logger?.LogWarning("The extension {Extension} {Version} couldn't be restored from the backup ({ExceptionType})",
                    extension.Name, extension.Version, error.GetType().Name);
            }
        }
    }

    // The path in the database came with the backup, so nothing is written or deleted there: the package gets a folder of
    // its own, laid out as an install would.
    private async Task<string> UnpackExtensionAsync(ZipArchive archive, InstalledExtension extension, CancellationToken token)
    {
        var install = Path.Combine(ExtensionsDirectory, $"{ExtensionControlPlaneService.InstallFolderPrefix}{extension.Id:N}");
        var unpacking = Path.Combine(install, "unpacking");
        var folder = Path.Combine(install, "extracted");
        RejectLinkedPath(unpacking);
        RejectLinkedPath(folder);
        if (Directory.Exists(unpacking)) Directory.Delete(unpacking, recursive: true);
        try
        {
            var prefix = extension.ContentSha256 + "/";
            foreach (var entry in archive.Entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var target = Path.GetFullPath(Path.Combine(unpacking, entry.FullName[prefix.Length..]));
                if (!IsInside(unpacking, target)) throw new BackupVerificationException("The backup holds an extension file outside its folder.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = entry.Open();
                await using var output = CreatePrivateFile(target);
                await CopyBoundedAsync(input, output, entry.Length, token);
                await FlushAsync(output, token);
            }
            if (!HoldsPackage(unpacking, extension.ContentSha256))
                throw new BackupVerificationException("The backup doesn't hold the extension's original files.");
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            Directory.Move(unpacking, folder);
            return folder;
        }
        finally { if (Directory.Exists(unpacking)) Directory.Delete(unpacking, recursive: true); }
    }

    private static ZipArchive OpenExtensionArchive(string path)
    {
        ZipArchive? archive = null;
        try
        {
            archive = ZipFile.OpenRead(path);
            if (archive.Entries.Count > MaximumExtensionFiles || archive.Entries.Any(entry => entry.Length is < 0 or > MaximumExtensionBytes) ||
                archive.Entries.Sum(entry => entry.Length) > MaximumExtensionBytes)
                throw new BackupVerificationException("The backup's extension files exceed their size limit.");
            return archive;
        }
        catch (Exception error) when (error is InvalidDataException or BackupVerificationException)
        {
            archive?.Dispose();
            throw error as BackupVerificationException ?? new BackupVerificationException("The backup's extension files are invalid.");
        }
    }

    // Running extensions come first, so a version kept to go back to never takes their room.
    private static Task<InstalledExtension[]> ExtensionsWithFilesAsync(AllstarrDbContext db, CancellationToken token) =>
        db.ExtensionPackages.AsNoTracking()
            .Where(item => item.State == ExtensionPackageState.Active || item.State == ExtensionPackageState.Disabled ||
                item.State == ExtensionPackageState.Staged || item.State == ExtensionPackageState.ReviewRequired || item.KeptAt != null)
            .OrderByDescending(item => item.State == ExtensionPackageState.Active).ThenBy(item => item.Id)
            .Select(item => new InstalledExtension(item.Id, item.ExtensionId, item.Version, item.ContentSha256, item.PackagePath))
            .ToArrayAsync(token);

    private static bool HoldsPackage(string folder, string contentSha256)
    {
        try { return ExtensionSdkV1.ComputePackageContentSha256(folder).Equals(contentSha256, StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ExtensionSdkValidationException or IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsInside(string folder, string path) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static AllstarrDbContext OpenDatabaseFile(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false };
        return new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite(connection.ConnectionString).Options);
    }
}
