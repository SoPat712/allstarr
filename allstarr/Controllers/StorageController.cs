using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/storage")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class StorageController(DurableStorageState storageState, DurableBackupService backupService, StorageOptions options) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        var storage = storageState.GetSnapshot();
        try
        {
            return Ok(new
            {
                storage = new
                {
                    provider = storage.Provider.ToString(),
                    readiness = storage.Readiness.ToString(),
                    storage.SchemaVersion,
                    storage.ErrorCode,
                    storage.CheckedAt
                },
                databaseBytes = ReadDatabaseBytes(),
                backups = await backupService.ListAsync(cancellationToken),
                restorePending = backupService.HasPendingRestore,
                backupPolicy = await backupService.GetPolicyAsync(cancellationToken),
                backupStatus = await backupService.GetStatusAsync(cancellationToken)
            });
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
        { return StatusCode(503, new { error = "backup_unavailable", message = "Backup information is unavailable. Check durable storage readiness." }); }
    }

    private long? ReadDatabaseBytes()
    {
        try
        {
            var databasePath = options.DatabasePath;
            var databaseBytes = new FileInfo(databasePath).Length;
            var walBytes = 0L;
            try
            {
                var walPath = databasePath + "-wal";
                if ((System.IO.File.GetAttributes(walPath) & FileAttributes.Directory) != 0) return null;
                walBytes = new FileInfo(walPath).Length;
            }
            catch (FileNotFoundException) { }
            return checked(databaseBytes + walBytes);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or OverflowException)
        { return null; }
    }

    [HttpPost("backups")]
    public async Task<IActionResult> CreateBackup(CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        try { return Accepted(await backupService.EnqueueAsync(Actor(), cancellationToken)); }
        catch (BackupRunningException running)
        { return Conflict(new { error = "backup_running", jobId = running.JobId, message = running.Message }); }
        catch (RestorePendingException)
        { return Conflict(new { error = "restore_pending", message = "Restart Allstarr to finish the pending restore." }); }
        catch (UnauthorizedAccessException)
        { return StatusCode(403, new { error = "administrator_required" }); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or SqliteException)
        { return StatusCode(503, new { error = "backup_unavailable", message = "The backup could not be queued. Check storage readiness." }); }
    }

    [HttpPut("backups/configuration")]
    public async Task<IActionResult> ConfigureBackups([FromBody] BackupConfiguration request, CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        try { return Ok(await backupService.ConfigureAsync(request, Actor(), cancellationToken)); }
        catch (BackupConfigurationConflictException conflict)
        { return Conflict(new { error = "backup_configuration_changed", message = conflict.Message }); }
        catch (RestorePendingException)
        { return Conflict(new { error = "restore_pending", message = "Restart Allstarr to finish the pending restore." }); }
        catch (BackupDirectoryException)
        { return BadRequest(new { error = "backup_directory_unavailable", message = "Choose an existing local backup directory and check its mount and permissions." }); }
        catch (ArgumentException)
        { return BadRequest(new { error = "backup_configuration_invalid", message = "Use valid UTC time, local directory and retention values." }); }
        catch (UnauthorizedAccessException)
        { return StatusCode(403, new { error = "administrator_required" }); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or SqliteException)
        { return StatusCode(503, new { error = "backup_unavailable", message = "Backup settings are unavailable. Check storage readiness." }); }
    }

    [HttpGet("backups/{id:guid}/download")]
    public async Task<IActionResult> DownloadBackup(Guid id, CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        try
        {
            var download = await backupService.OpenVerifiedAsync(id, cancellationToken);
            return File(download.Stream, "application/zip", download.FileName);
        }
        catch (FileNotFoundException) { return NotFound(new { error = "backup_not_found" }); }
        catch (Exception exception) when (exception is BackupVerificationException or InvalidDataException)
        {
            return UnprocessableEntity(new { error = "backup_invalid", message = "Backup verification failed." });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "backup_unavailable" });
        }
    }

    [HttpDelete("backups/{id:guid}")]
    public async Task<IActionResult> RemoveBackup(Guid id, CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        try
        {
            await backupService.RemoveAsync(id, cancellationToken);
            return NoContent();
        }
        catch (FileNotFoundException) { return NotFound(new { error = "backup_not_found" }); }
        catch (BackupInUseException)
        { return Conflict(new { error = "backup_in_use", message = "This backup is being downloaded. Try again when the download ends." }); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BackupVerificationException or SqliteException)
        { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "backup_unavailable", message = "The backup could not be removed. Check the backup folder's permissions." }); }
    }

    /// <summary>
    /// Restores a backup this server still has. It goes on when the browser or a proxy stops waiting: checking a large
    /// database takes minutes, and the dashboard shows the pending restore once it's ready.
    /// </summary>
    [HttpPost("backups/{id:guid}/restore")]
    public async Task<IActionResult> StageSavedRestore(Guid id)
    {
        if (RequireAdministrator() is { } error) return error;
        return await StageAsync(async () => (await backupService.OpenVerifiedAsync(id, CancellationToken.None)).Stream, CancellationToken.None);
    }

    [HttpPost("restore")]
    [RequestSizeLimit(DurableBackupService.MaximumArchiveBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = DurableBackupService.MaximumArchiveBytes)]
    public async Task<IActionResult> StageRestore([FromForm] IFormFile? backup, CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        if (backup is null || backup.Length == 0)
            return BadRequest(new { error = "backup_required", message = "Select a backup ZIP to restore." });
        if (backup.Length > DurableBackupService.MaximumArchiveBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "backup_too_large", message = "The backup ZIP must be no larger than 16 GiB." });
        return await StageAsync(() => Task.FromResult(backup.OpenReadStream()), cancellationToken);
    }

    /// <summary>Restarts Allstarr so a staged restore takes effect; every start applies one before it opens the database.</summary>
    [HttpPost("restore/restart")]
    public IActionResult RestartForRestore()
    {
        if (RequireAdministrator() is { } error) return error;
        if (!backupService.HasPendingRestore)
            return Conflict(new { error = "restore_missing", message = "No restore is waiting. Choose a backup first." });
        AdminProcessRestart.Schedule(HttpContext);
        return Ok(new { message = "Allstarr is restarting to finish the restore." });
    }

    private async Task<IActionResult> StageAsync(Func<Task<Stream>> open, CancellationToken cancellationToken)
    {
        try
        {
            if (backupService.HasPendingRestore) throw new RestorePendingException();
            await using var input = await open();
            await backupService.StageRestoreAsync(input, cancellationToken);
            return Ok(new { restartRequired = true, message = "Restart Allstarr to finish restoring." });
        }
        catch (RestorePendingException)
        {
            return Conflict(new { error = "restore_pending", message = "Restart Allstarr to finish the pending restore." });
        }
        catch (Exception exception) when (exception is BackupVerificationException or InvalidDataException or SqliteException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return UnprocessableEntity(new { error = "backup_invalid", message = "Backup verification failed. Check the archive, database schema, and key ring." });
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { error = "backup_not_found", message = "This backup is no longer in the backup folder." });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "restore_unavailable", message = "The restore could not be staged. Check available disk space and data-directory access." });
        }
    }

    private AdminAuthSession Actor() => (AdminAuthSession)HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey]!;

    private IActionResult? RequireAdministrator()
    {
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession session)
            return Unauthorized(new { error = "admin_session_required" });
        return session.IsAdministrator ? null : StatusCode(StatusCodes.Status403Forbidden, new { error = "administrator_required" });
    }
}
