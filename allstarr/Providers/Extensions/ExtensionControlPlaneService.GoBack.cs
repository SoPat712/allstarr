using System.Data;
using System.Data.Common;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Extensions;

// Going back to the version an update replaced. Its files are kept until the next update; going back stages a copy of
// them, which then takes the same review and activation as an update.
public sealed partial class ExtensionControlPlaneService
{
    /// <summary>A package waiting to replace a newer version, because an administrator is going back to it.</summary>
    public static bool IsGoingBack(ExtensionPackageRecord package) =>
        package is { HeldVersion: not null, ActivatedAt: null };

    /// <summary>A held version stays out of updates until a newer one appears.</summary>
    public static bool IsHeld(string offeredVersion, string? heldVersion) =>
        heldVersion != null && !IsNewerVersion(offeredVersion, heldVersion);

    public async Task<ExtensionPackageRecord> StageGoingBackAsync(
        Guid installedPackageId, long expectedRevision, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var installed = await db.ExtensionPackages.AsNoTracking().SingleOrDefaultAsync(item => item.Id == installedPackageId, cancellationToken)
                        ?? throw new KeyNotFoundException("Extension package not found.");
        if (installed.Revision != expectedRevision)
            throw new DbUpdateConcurrencyException("The extension package changed before going back.");
        if (installed.State is not (ExtensionPackageState.Active or ExtensionPackageState.Disabled))
            throw new InvalidOperationException("Only an installed extension can go back to its previous version.");
        var kept = await db.ExtensionPackages.AsNoTracking()
            .Where(item => item.ExtensionId == installed.ExtensionId && item.KeptAt != null)
            .OrderByDescending(item => item.KeptAt).FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException($"There's no earlier version of {installed.DisplayName} to go back to.");

        VerifiedExtensionPackage verified;
        try { verified = CopyKeptPackage(kept, cancellationToken); }
        catch (Exception exception) when (exception is ExtensionSdkValidationException or IOException or UnauthorizedAccessException)
        {
            throw await CannotGoBackAsync(kept, exception);
        }
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (!await db.ExtensionPackages.AnyAsync(item => item.Id == installed.Id && item.Revision == expectedRevision, cancellationToken))
                throw new DbUpdateConcurrencyException("The extension package changed before going back.");
            // Whatever else waited to be turned on as this same version gives way to the copy.
            var waiting = await db.ExtensionPackages.Where(item => item.ExtensionId == kept.ExtensionId && item.Version == kept.Version &&
                (item.State == ExtensionPackageState.Staged || item.State == ExtensionPackageState.ReviewRequired ||
                 item.State == ExtensionPackageState.Failed)).ToListAsync(cancellationToken);
            foreach (var item in waiting) await RetireSupersededPackageAsync(db, item, _clock.UtcNow);
            var package = await AddStagedPackageAsync(db, verified, kept.RegistryId, installed.Id, goingBackFrom: installed.Version);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            foreach (var item in waiting) await CleanupSupersededPackageAsync(item, CancellationToken.None);
            return package;
        }
        catch
        {
            DeletePackageContents(verified.PackageRoot);
            throw;
        }
    }

    /// <summary>
    /// Says plainly why going back didn't happen. A kept package that no longer passes its checks is dropped, so it
    /// isn't offered again; the installed version stays as it is either way.
    /// </summary>
    internal async Task<InvalidOperationException> CannotGoBackAsync(ExtensionPackageRecord goingBack, Exception cause)
    {
        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
        var installed = await db.ExtensionPackages.AsNoTracking().Where(item => item.ExtensionId == goingBack.ExtensionId &&
                (item.State == ExtensionPackageState.Active || item.State == ExtensionPackageState.Disabled))
            .OrderByDescending(item => item.ActivatedAt).FirstOrDefaultAsync();
        var stays = $"{goingBack.DisplayName} stays on version {installed?.Version ?? goingBack.HeldVersion}.";
        // A busy database, a full disk or a missing review says nothing about the package itself.
        if (cause is DbException or DbUpdateException or InvalidOperationException or TimeoutException or
            IOException and not (FileNotFoundException or DirectoryNotFoundException))
            return new($"Version {goingBack.Version} couldn't be put back. {stays} Try again.", cause);

        var dropped = await DropPackagesToGoBackToAsync(db, goingBack.ExtensionId, _clock.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None);
        foreach (var item in dropped) await CleanupSupersededPackageAsync(item, CancellationToken.None);
        return new($"Version {goingBack.Version} can't be used any more: its files are missing, were changed or don't work with " +
                   $"this version of Allstarr. {stays}", cause);
    }

    // The version an update replaced keeps its files, so an administrator can go back to it; only the last one does.
    // Putting an older version in place keeps nothing: the version it replaces is held, so updates don't bring it back.
    private async Task<IReadOnlyList<ExtensionPackageRecord>> KeepReplacedPackageAsync(AllstarrDbContext db, ExtensionPackageRecord target,
        IReadOnlyCollection<ExtensionPackageRecord> superseded, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var replaced = superseded.OrderByDescending(item => item.ActivatedAt).FirstOrDefault();
        if (replaced == null) return [];
        if (replaced.Version == target.Version)
        {
            if (target.HeldVersion == null)
                (target.HeldVersion, target.HeldVersionFailed) = (replaced.HeldVersion, replaced.HeldVersionFailed);
            return [];
        }
        var wentBack = IsGoingBack(target) || IsNewerVersion(replaced.Version, target.Version);
        var dropped = await DropPackagesToGoBackToAsync(db, target.ExtensionId, now, cancellationToken, target.Id);
        if (wentBack)
        {
            target.HeldVersion = replaced.Version;
            await AddLogAsync(db, target, "information", "package.went-back",
                $"Went back from version {replaced.Version} to {target.Version}. Version {replaced.Version} isn't offered again; the next one is.",
                "extension-go-back", now);
            return dropped;
        }
        var stillHeld = replaced.HeldVersion is { } held && IsNewerVersion(held, target.Version);
        (target.HeldVersion, target.HeldVersionFailed) = stillHeld ? (replaced.HeldVersion, replaced.HeldVersionFailed) : (null, false);
        replaced.KeptAt = now;
        await AddLogAsync(db, replaced, "information", "package.kept",
            $"Version {target.Version} replaced version {replaced.Version}, which is kept to go back to.", "extension-update", now);
        return dropped;
    }

    // Gives up what the extension could go back to, and a copy of it still waiting for its review.
    private static async Task<IReadOnlyList<ExtensionPackageRecord>> DropPackagesToGoBackToAsync(
        AllstarrDbContext db, string extensionId, DateTimeOffset now, CancellationToken cancellationToken, Guid except = default)
    {
        var dropped = await db.ExtensionPackages.Where(item => item.Id != except && item.ExtensionId == extensionId &&
            (item.KeptAt != null || item.HeldVersion != null && item.ActivatedAt == null &&
                (item.State == ExtensionPackageState.Staged || item.State == ExtensionPackageState.ReviewRequired)))
            .ToListAsync(cancellationToken);
        foreach (var item in dropped)
        {
            if (item.KeptAt == null) await RetireSupersededPackageAsync(db, item, now);
            else
            {
                item.KeptAt = null;
                item.Revision++;
            }
        }
        return dropped;
    }

    // A package an administrator goes back to never becomes the extension's failed package: the installed version stays.
    private static ExtensionPackageState FailedState(ExtensionPackageRecord package) =>
        IsGoingBack(package) ? ExtensionPackageState.Uninstalled : ExtensionPackageState.Failed;

    private VerifiedExtensionPackage CopyKeptPackage(ExtensionPackageRecord kept, CancellationToken cancellationToken)
    {
        VerifyStagedContents(kept);
        var manifest = ExtensionSdkV1.ParseManifest(kept.ManifestJson);
        ExtensionRuntimeCoordinator.ValidateRuntimeFeatures(manifest);
        var copy = Path.Combine(_packageRoot, $".install-{Guid.NewGuid():N}", "extracted");
        try
        {
            Directory.CreateDirectory(copy);
            foreach (var file in Directory.EnumerateFiles(kept.PackagePath, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(copy, Path.GetRelativePath(kept.PackagePath, file));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(file, path);
            }
            var files = new DirectoryInfo(copy).GetFiles("*", SearchOption.AllDirectories);
            var contentSha256 = ExtensionSdkV1.ComputePackageContentSha256(copy);
            if (!contentSha256.Equals(kept.ContentSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The copied extension package differs from the kept one.");
            return new(manifest, kept.Sha256, 0, files.Sum(file => file.Length), files.Length, copy, contentSha256);
        }
        catch
        {
            DeletePackageContents(copy);
            throw;
        }
    }
}
