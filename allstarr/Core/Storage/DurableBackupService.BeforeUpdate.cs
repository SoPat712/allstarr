using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

public sealed partial class DurableBackupService
{
    // Which update the copy was made for, the schema it holds and its file name, one per line.
    private const string BeforeUpdateNote = ".before-update";

    /// <summary>
    /// Saves the database and key ring as they are before an update changes them, as an ordinary backup file, and removes
    /// the one from the update before. Older versions refuse a database a newer one has changed, so this is the way back.
    /// Null when the copy for this update is already there.
    /// </summary>
    internal async Task<string?> CreateBeforeUpdateAsync(AllstarrDbContext source, DurableSchemaCompatibilitySnapshot schema, CancellationToken token)
    {
        var directory = options.BackupDirectory;
        CreatePrivateDirectory(directory);
        RejectLinkedPath(directory);
        var note = Path.Combine(directory, BeforeUpdateNote);
        var earlier = File.Exists(note) ? await File.ReadAllLinesAsync(note, token) : [];
        // An update that stopped halfway goes on at the next start; the copy from before it began is the one to keep.
        if (earlier.Length == 3 && earlier[0] == schema.CurrentSchemaVersion && earlier[1] != schema.AppliedSchemaVersion &&
            File.Exists(Path.Combine(directory, Path.GetFileName(earlier[2])))) return null;
        // The snapshot and the archive exist side by side for a moment, and the update itself needs room too.
        if (new DriveInfo(directory).AvailableFreeSpace < 3 * new FileInfo(options.DatabasePath).Length)
            throw new IOException("There is not enough free space for a backup.");

        var id = Guid.NewGuid();
        var temporary = Path.Combine(directory, $".tmp-{id:N}");
        CreatePrivateDirectory(temporary);
        try
        {
            var snapshot = Path.Combine(temporary, DatabaseFile);
            await source.Database.ExecuteSqlInterpolatedAsync($"VACUUM INTO {snapshot}", token);
            var keys = Path.Combine(temporary, KeyRingFile);
            await using (var input = File.OpenRead(secretOptions.KeyRingPath))
            await using (var output = CreatePrivateFile(keys)) await input.CopyToAsync(output, token);
            // Format 1, which every version 3 can restore. The data-protection keys stay where they are.
            var manifest = new BackupManifest(1, id, AppVersion.Version, schema.AppliedSchemaVersion, DateTimeOffset.UtcNow,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [DatabaseFile] = await HashAsync(snapshot, token),
                    [KeyRingFile] = await HashAsync(keys, token)
                });
            var partial = Path.Combine(temporary, "archive");
            await using (var output = CreatePrivateFile(partial))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var name in HashedFilesFor(1))
                    {
                        await using var input = File.OpenRead(Path.Combine(temporary, name));
                        await using var entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                        await input.CopyToAsync(entry, token);
                    }
                    await using var metadata = archive.CreateEntry(ManifestFile, CompressionLevel.Fastest).Open();
                    await JsonSerializer.SerializeAsync(metadata, manifest, JsonOptions, token);
                }
                await output.FlushAsync(token);
                output.Flush(flushToDisk: true);
            }
            await VerifyArchiveAsync(partial, token);
            var final = FileName(manifest);
            File.Move(partial, Path.Combine(directory, final));
            await File.WriteAllLinesAsync(note, [schema.CurrentSchemaVersion, schema.AppliedSchemaVersion, final], token);
            if (earlier.Length == 3) File.Delete(Path.Combine(directory, Path.GetFileName(earlier[2])));
            return final;
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }
}
