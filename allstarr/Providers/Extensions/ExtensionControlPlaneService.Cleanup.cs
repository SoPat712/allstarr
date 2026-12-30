using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Providers.Extensions;

public sealed partial class ExtensionControlPlaneService
{
    /// <summary>Each download is unpacked in a folder of its own under the package root.</summary>
    internal const string InstallFolderPrefix = ".install-";

    internal async Task ReconcileSupersededPackagesAsync(CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var retained = await db.ExtensionPackages.Where(item =>
            item.State == ExtensionPackageState.Active || item.State == ExtensionPackageState.Disabled)
            .ToListAsync(cancellationToken);
        var legacy = await db.ExtensionPackages.Where(item => item.State == ExtensionPackageState.RolledBack)
            .ToListAsync(cancellationToken);
        foreach (var package in legacy.Where(package => retained.Any(current =>
                     current.ExtensionId == package.ExtensionId && IsNewerVersion(current.Version, package.Version))))
            await RetireSupersededPackageAsync(db, package, _clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // The durable event also lets the next startup finish an interrupted filesystem cleanup.
        var pending = await db.ExtensionPackages.AsNoTracking().Where(package =>
            package.State == ExtensionPackageState.Uninstalled && package.KeptAt == null && db.ExtensionLogs.Any(log =>
                log.ExtensionPackageId == package.Id && log.EventCode == "package.superseded"))
            .ToListAsync(cancellationToken);
        foreach (var package in pending)
            await CleanupSupersededPackageAsync(package, cancellationToken);
        RemoveOldEmptyInstallFolders();
    }

    private static Task RetireSupersededPackageAsync(
        AllstarrDbContext db, ExtensionPackageRecord package, DateTimeOffset now)
    {
        package.State = ExtensionPackageState.Uninstalled;
        package.DisabledAt ??= now;
        package.Revision++;
        return AddLogAsync(db, package, "information", "package.superseded",
            "Previous extension version uninstalled; permission history and sign-in retained.",
            "extension-update", now);
    }

    private async Task CleanupSupersededPackageAsync(ExtensionPackageRecord package, CancellationToken cancellationToken)
    {
        try
        {
            EnsureContainedPackagePath(package.PackagePath);
            var relative = Path.GetRelativePath(_packageRoot, Path.GetFullPath(package.PackagePath));
            if (relative.Split(Path.DirectorySeparatorChar)[0].Equals(".runtime", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Runtime state is not package content.");
            if (!Directory.Exists(package.PackagePath)) return;
            for (var directory = new DirectoryInfo(package.PackagePath);
                 directory != null && directory.FullName != Path.TrimEndingDirectorySeparator(_packageRoot); directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("Package cleanup cannot traverse symbolic links.");
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var retainedPaths = await db.ExtensionPackages.Where(item => item.Id != package.Id &&
                    (item.State != ExtensionPackageState.Uninstalled || item.KeptAt != null))
                .Select(item => item.PackagePath).ToListAsync(cancellationToken);
            var packagePath = Path.GetFullPath(package.PackagePath);
            if (retainedPaths.Any(path => Path.GetFullPath(path).Equals(packagePath, StringComparison.OrdinalIgnoreCase) ||
                                         Path.GetFullPath(path).StartsWith(packagePath + Path.DirectorySeparatorChar,
                                             StringComparison.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException("Package content is still in use.");
            DeletePackageContents(package.PackagePath);
            await WriteLogAsync(package.Id, "information", "package.contents-removed",
                "Previous extension version files removed.", "extension-update", cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await WriteLogAsync(package.Id, "warning", "package.cleanup-pending",
                "Previous extension version files could not be removed; cleanup will retry at startup.",
                "extension-update", cancellationToken);
        }
    }

    // A download that is just starting has an empty folder too, so only those of an earlier day go.
    private void RemoveOldEmptyInstallFolders()
    {
        if (!Directory.Exists(_packageRoot)) return;
        try
        {
            foreach (var folder in new DirectoryInfo(_packageRoot).GetDirectories(InstallFolderPrefix + "*"))
                if (folder.LastWriteTimeUtc < _clock.UtcNow.UtcDateTime.AddDays(-1)) RemoveEmptyInstallFolder(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // This runs before the extensions start, and tidying up must not keep them from it.
            _logger?.LogWarning(exception, "Empty extension folders could not be cleaned up; the next start tries again");
        }
    }

    private void RemoveEmptyInstallFolder(DirectoryInfo folder)
    {
        if (!folder.Name.StartsWith(InstallFolderPrefix, StringComparison.Ordinal) || folder.LinkTarget != null ||
            folder.Parent?.FullName != Path.TrimEndingDirectorySeparator(_packageRoot)) return;
        try
        {
            // Not recursive: a folder with anything in it refuses to go.
            if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An empty folder does no harm; the next start tries again.
        }
    }

    private static bool IsNewerVersion(string current, string previous) =>
        allstarr.Core.Operations.ReleaseVersion.IsNewer(current, previous);
}
