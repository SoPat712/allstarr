using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Globalization;

namespace allstarr.Core.Storage;

public sealed class DurableStorageInitializer(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    StorageOptions options,
    DurableStorageState state,
    ILogger<DurableStorageInitializer> logger,
    DurableBackupService backups) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            options.Validate();
            Directory.CreateDirectory(options.DataDirectory);
            var path = Path.GetFullPath(options.DataDirectory);
            var drive = DriveInfo.GetDrives()
                .Where(item => path == item.RootDirectory.FullName ||
                    path.StartsWith(Path.TrimEndingDirectorySeparator(item.RootDirectory.FullName) +
                                    Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .OrderByDescending(item => item.RootDirectory.FullName.Length)
                .FirstOrDefault();
            if (drive != null && IsNetworkFileSystem(drive.DriveType, drive.DriveFormat))
            {
                state.Set(DurableStorageReadiness.Unavailable, errorCode: "database_requires_local_disk");
                logger.LogError("The database data directory must be on local disk; network filesystems are unsupported");
                return;
            }

            var restoring = backups.HasPendingRestore;
            var checkedAt = DatabaseCleanStop.Take(options, DateTimeOffset.UtcNow);
            await backups.ApplyPendingRestoreAsync(cancellationToken);
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            await context.Database.OpenConnectionAsync(cancellationToken);
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
            var before = await DurableSchemaCompatibility.InspectAsync(context, cancellationToken);
            if (before.Status == DurableSchemaCompatibilityStatus.UnsupportedVersion)
            {
                SetIncompatible(before);
                return;
            }
            if (options.AutoMigrate) await ClearAbandonedMigrationLockAsync(context, cancellationToken);
            if (options.AutoMigrate && before.AppliedSchemaVersion == "none")
            {
                await using var creating = ForInitialCreate(context);
                await creating.Database.MigrateAsync(cancellationToken);
            }
            else if (options.AutoMigrate)
                await context.Database.MigrateAsync(cancellationToken);
            var current = await DurableSchemaCompatibility.InspectAsync(context, cancellationToken);
            if (!current.IsCurrent)
            {
                SetIncompatible(current);
                return;
            }

            if (checkedAt == null || restoring || before.AppliedSchemaVersion != current.AppliedSchemaVersion)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                await using var check = context.Database.GetDbConnection().CreateCommand();
                check.CommandText = "PRAGMA quick_check;";
                if (!string.Equals(await check.ExecuteScalarAsync(cancellationToken) as string, "ok", StringComparison.Ordinal))
                {
                    state.Set(DurableStorageReadiness.Unavailable, errorCode: "database_integrity_check_failed");
                    logger.LogError("SQLite startup integrity check failed");
                    return;
                }
                checkedAt = DateTimeOffset.UtcNow;
                logger.LogInformation("Looked through the whole database for damage in {Seconds:0.0} s",
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
            }
            state.IntegrityCheckedAt = checkedAt;
            await allstarr.Core.Settings.RetiredProviderSettings.RemoveAsync(context, cancellationToken);
            await GatherStatisticsAsync(context, cancellationToken);
            state.Set(DurableStorageReadiness.Ready, current.CurrentSchemaVersion);
            logger.LogInformation("SQLite storage ready at schema {SchemaVersion}", current.CurrentSchemaVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var restorePending = backups.HasPendingRestore;
            state.Set(DurableStorageReadiness.Unavailable, errorCode: restorePending ? "restore_application_failed" : "database_initialization_failed");
            logger.LogError("SQLite storage initialization failed ({ExceptionType}); restore pending: {RestorePending}", exception.GetType().Name, restorePending);
        }
    }

    // EF Core marks a running migration with a row in the database and waits without end while one is there. A process
    // that is killed meanwhile, or loses power, leaves its row behind, and no later start would get past it. Only one
    // process may use a data folder, so a row found at startup belongs to one that is gone.
    private async Task ClearAbandonedMigrationLockAsync(AllstarrDbContext context, CancellationToken cancellationToken)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = '__EFMigrationsLock';";
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0) return;
        if (await context.Database.ExecuteSqlRawAsync("DELETE FROM \"__EFMigrationsLock\";", cancellationToken) > 0)
            logger.LogWarning("An earlier start was stopped while it prepared the database; this start continues it");
    }

    // A new database is built by running every migration from the first. EF Core warns, once per migration, that a
    // table rebuild or a step outside a transaction could leave data half changed; an empty database has none to lose, so
    // on that first start the notes are logged at debug. An upgrade of an existing database keeps them as warnings.
    internal static AllstarrDbContext ForInitialCreate(AllstarrDbContext context)
    {
        var current = (DbContextOptions<AllstarrDbContext>)context.GetService<IDbContextOptions>();
        return new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>(current)
            .ConfigureWarnings(warnings => warnings.Log(
                (Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.NonTransactionalMigrationOperationWarning, LogLevel.Debug),
                (Microsoft.EntityFrameworkCore.Diagnostics.SqliteEventId.TableRebuildPendingWarning, LogLevel.Debug)))
            .Options);
    }

    // Without table statistics SQLite guesses that a listener's id narrows any search and walks every row they own
    // instead of the matching index (100 ms where 0.1 ms would do). Gathering them takes well under a second, and
    // optimize later refreshes only what changed; the server starts fresh each day.
    private async Task GatherStatisticsAsync(AllstarrDbContext context, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'sqlite_stat1';";
            var gathered = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;
            await context.Database.ExecuteSqlRawAsync(gathered ? "PRAGMA optimize=0x10002;" : "ANALYZE;", cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("SQLite statistics could not be gathered ({ExceptionType})", exception.GetType().Name);
        }
    }

    // .NET counts a few local filesystems as network ones: NTFS and exFAT disks mounted through FUSE, and the encrypted
    // folders a Synology NAS offers.
    internal static bool IsNetworkFileSystem(DriveType type, string format) => format.ToLowerInvariant() switch
    {
        "nfs" or "nfs4" or "cifs" or "smb" or "smbfs" or "smb2" or "smb3" => true,
        "fuseblk" or "ecryptfs" => false,
        _ => type == DriveType.Network
    };

    private void SetIncompatible(DurableSchemaCompatibilitySnapshot compatibility) =>
        state.Set(DurableStorageReadiness.SchemaIncompatible, compatibility.AppliedSchemaVersion,
            DurableSchemaCompatibility.ErrorCode(compatibility));

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
