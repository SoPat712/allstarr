using System.Globalization;
using Microsoft.Data.Sqlite;

namespace allstarr.Core.Storage;

/// <summary>
/// A note beside the database that it was closed properly. Damage comes from a crash or a failing disk and reading the
/// whole file takes ten seconds or more, so after a clean stop that check runs only once a week.
/// </summary>
internal static class DatabaseCleanStop
{
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromDays(7);

    internal static string PathOf(StorageOptions options) => options.DatabasePath + ".closed";

    /// <summary>
    /// When the database was last read in full, or null when that must happen again. The note counts for one start: a start
    /// that is cut short leaves none behind.
    /// </summary>
    internal static DateTimeOffset? Take(StorageOptions options, DateTimeOffset now)
    {
        try
        {
            var path = PathOf(options);
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            File.Delete(path);
            var database = new FileInfo(options.DatabasePath);
            var note = text.Split(' ');
            if (note.Length != 3 || !database.Exists || Describe(database) != $"{note[0]} {note[1]}" ||
                new FileInfo(options.DatabasePath + "-wal") is { Exists: true, Length: > 0 } ||
                !DateTimeOffset.TryParseExact(note[2], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var checkedAt)) return null;
            return now - checkedAt is var age && age >= TimeSpan.Zero && age < CheckEvery ? checkedAt : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Closes the database and leaves the note. Call it once everything that uses the database has stopped.</summary>
    internal static void Record(StorageOptions options, DateTimeOffset checkedAt)
    {
        try
        {
            using (var pooled = new SqliteConnection(options.ConnectionString)) SqliteConnection.ClearPool(pooled);
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder(options.ConnectionString)
            {
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                // The first column says whether something still held the database.
                if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0) return;
            }
            File.WriteAllText(PathOf(options), $"{Describe(new FileInfo(options.DatabasePath))} {checkedAt:O}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            // Without the note the next start reads the whole database, as after a crash.
        }
    }

    private static string Describe(FileInfo database) =>
        string.Create(CultureInfo.InvariantCulture, $"{database.Length} {database.LastWriteTimeUtc.Ticks}");
}
