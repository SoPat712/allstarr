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
                logger.LogError("{Reason}", WhyNotLocal(drive.DriveFormat));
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
            if (options.AutoMigrate && before.Status == DurableSchemaCompatibilityStatus.MigrationRequired &&
                before.AppliedSchemaVersion != "none" && await RepairUnfinishedMigrationAsync(context, cancellationToken))
                before = await DurableSchemaCompatibility.InspectAsync(context, cancellationToken);
            if (options.AutoMigrate && before.AppliedSchemaVersion == "none")
            {
                await using var creating = ForInitialCreate(context);
                await creating.Database.MigrateAsync(cancellationToken);
            }
            else if (options.AutoMigrate)
            {
                if (before.Status == DurableSchemaCompatibilityStatus.MigrationRequired)
                    await KeepCopyBeforeUpdateAsync(context, before, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }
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

    // SQLite saves a table rebuild before EF Core records the migration it belongs to, so a start stopped in between (a
    // stopped container, a full disk) leaves half a migration that fails the same way at every later start. While nothing
    // has been saved in the database, it is made again from the first migration. In one that is in use, only the
    // unfinished copy of a table is removed: the table itself is still there, whole.
    private async Task<bool> RepairUnfinishedMigrationAsync(AllstarrDbContext context, CancellationToken cancellationToken)
    {
        var tables = await context.Database.SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table'")
            .ToListAsync(cancellationToken);
        var inUse = false;
        foreach (var table in new[] { "users", "runtime_settings", "secret_references" }.Where(tables.Contains))
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {table});";
            inUse |= Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
        }
        if (inUse)
        {
            foreach (var copy in tables.Where(name => name.StartsWith("ef_temp_", StringComparison.Ordinal) && tables.Contains(name[8..])))
            {
                await using var command = context.Database.GetDbConnection().CreateCommand();
                command.CommandText = $"DROP TABLE \"{copy}\";";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return false;
        }
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)context.Database.GetDbConnection();
        await context.Database.CloseConnectionAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        // Set aside rather than deleted, under one name, so nothing is lost if this ever judges a database wrongly.
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            File.Delete(options.DatabasePath + ".unfinished" + suffix);
            if (File.Exists(options.DatabasePath + suffix)) File.Move(options.DatabasePath + suffix, options.DatabasePath + ".unfinished" + suffix);
        }
        await context.Database.OpenConnectionAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
        logger.LogWarning("An earlier start was stopped while it created the database. Nothing was saved in it yet, so it is made again; the unfinished one is kept beside it as {File}",
            Path.GetFileName(options.DatabasePath) + ".unfinished");
        return true;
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

    // Many installations update by themselves. A copy that can't be made is no reason to stay on the old version.
    private async Task KeepCopyBeforeUpdateAsync(AllstarrDbContext context, DurableSchemaCompatibilitySnapshot before, CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Saving a backup before the database is updated; with a large database this takes a minute");
            if (await backups.CreateBeforeUpdateAsync(context, before, cancellationToken) is { } name)
                logger.LogInformation("Saved a backup from before the update as {BackupFile}", name);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("The update goes on without a backup from before it ({ExceptionType}); check the free space and rights of the backups folder",
                exception.GetType().Name);
        }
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

    // Docker Desktop hands a folder on a Windows drive to the container over 9p, which .NET rightly counts as a network.
    internal static string WhyNotLocal(string format) => format.ToLowerInvariant() is "9p" or "v9fs"
        ? "The data folder is on a drive that Docker only shares into the container, such as a Windows drive, and a database is not safe there. Keep the folder inside WSL, or set ALLSTARR_DATA_PATH=allstarr-data in .env to use a Docker volume"
        : "The database data directory must be on local disk; network filesystems are unsupported";

    private void SetIncompatible(DurableSchemaCompatibilitySnapshot compatibility) =>
        state.Set(DurableStorageReadiness.SchemaIncompatible, compatibility.AppliedSchemaVersion,
            DurableSchemaCompatibility.ErrorCode(compatibility));

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
