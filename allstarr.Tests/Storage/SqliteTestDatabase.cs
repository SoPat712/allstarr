using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

internal sealed class SqliteTestDatabase : IAsyncDisposable
{
    // Sorts after every migration's timestamp.
    private const string LatestSchema = "99999999999999";
    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    // One prepared file per starting point; a test gets its own copy. They go when the run ends.
    private static readonly Dictionary<string, string> Templates = new(StringComparer.Ordinal);

    static SqliteTestDatabase() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        foreach (var template in Templates.Values) Directory.Delete(Path.GetDirectoryName(template)!, recursive: true);
    };

    private SqliteTestDatabase(string path, bool templateBacked, bool pooled)
    {
        DatabasePath = path;
        DatabaseName = Path.GetFileName(Path.GetDirectoryName(path)!);
        IsTemplateBacked = templateBacked;
        ConnectionString = Connection(path, pooled);
        Options = BuildOptions(ConnectionString);
    }

    public string DatabasePath { get; }
    public string DatabaseName { get; }
    public string ConnectionString { get; }
    public bool IsTemplateBacked { get; }
    public DbContextOptions<AllstarrDbContext> Options { get; }
    public StorageOptions StorageOptions => new()
    {
        DataDirectory = Path.GetDirectoryName(DatabasePath)!,
        DatabaseFileName = Path.GetFileName(DatabasePath)
    };

    public static Task InsertHistoricalUserAsync(AllstarrDbContext db, UserRecord user) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO users (Id, BackendType, BackendInstanceId, BackendPrincipalId, DisplayName,
                IsAdmin, IsSynthetic, Enabled, CreatedAt, UpdatedAt, LastSeenAt)
            VALUES ({user.Id}, {user.BackendType}, {user.BackendInstanceId}, {user.BackendPrincipalId}, {user.DisplayName},
                {user.IsAdmin}, {user.IsSynthetic}, {user.Enabled}, {user.CreatedAt.UtcTicks}, {user.UpdatedAt.UtcTicks}, {user.LastSeenAt.UtcTicks})
            """);

    // Connections are pooled as in the application: a new one reads the whole schema first. Tests that replace
    // or restore the file ask for none, so nothing holds the old one.
    public static async Task<SqliteTestDatabase> CreateAsync(bool useTemplate = true, bool pooled = true) =>
        useTemplate ? CopyOf(await MigratedTemplateAsync(LatestSchema), pooled) : new(NewPath("allstarr.db"), templateBacked: false, pooled);

    // The database as the named migration left it, for tests of the ones after it.
    public static async Task<SqliteTestDatabase> CreateAtAsync(string migration, bool pooled = true) =>
        CopyOf(await MigratedTemplateAsync(migration), pooled);

    public static async Task<SqliteTestDatabase> CreateConfiguredBackendAsync(string backend)
    {
        var migrated = await MigratedTemplateAsync(LatestSchema);
        return CopyOf(await TemplateAsync(backend, () => migrated, db => ConfigureBackendAsync(db, backend)));
    }

    private static async Task ConfigureBackendAsync(AllstarrDbContext db, string backend)
    {
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["Backend:Type"] = backend,
            ["Backend:Url"] = backend == "Subsonic" ? "http://localhost:4533" : "http://localhost:8096"
        })
            db.RuntimeSettings.Add(new allstarr.Core.Settings.RuntimeSettingRecord
            {
                Id = Guid.CreateVersion7(),
                Key = key,
                ValueType = allstarr.Core.Settings.RuntimeSettingValueType.String,
                ValueJson = System.Text.Json.JsonSerializer.Serialize(value),
                Source = "host-fixture",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
        await db.SaveChangesAsync();
    }

    // Lets go of the file: also of the connections a host opened with its own options.
    public void CloseIdleConnections()
    {
        foreach (var connectionString in new[] { ConnectionString, StorageOptions.ConnectionString })
        {
            using var connection = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(connection);
        }
    }

    private static string Connection(string path, bool pooled) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Pooling = pooled,
        DefaultTimeout = 30,
        ForeignKeys = true
    }.ToString();

    private static DbContextOptions<AllstarrDbContext> BuildOptions(string connectionString) =>
        new DbContextOptionsBuilder<AllstarrDbContext>()
            // As DurableStorageRegistration sets it, so tests run the queries the application runs.
            .UseSqlite(connectionString, sqlite => sqlite.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter))
            .AddInterceptors(new SqlitePragmaInterceptor())
            // The first rows of an unordered query can be any rows, and the running server logs a warning for each.
            .ConfigureWarnings(warnings => warnings.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning))
            .Options;

    private static SqliteTestDatabase CopyOf(string template, bool pooled = true)
    {
        var path = NewPath("allstarr.db");
        File.Copy(template, path);
        return new(path, templateBacked: true, pooled);
    }

    private static string NewPath(string file)
    {
        var directory = Path.Combine(Path.GetTempPath(), "allstarr-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, file);
    }

    // Continues from the closest older template, so each migration runs about once however many starting points there are.
    private static Task<string> MigratedTemplateAsync(string migration) => TemplateAsync(migration,
        () => Templates.Where(item => string.CompareOrdinal(item.Key, migration) < 0).OrderBy(item => item.Key, StringComparer.Ordinal).LastOrDefault().Value,
        db => db.GetService<IMigrator>().MigrateAsync(migration == LatestSchema ? null : migration));

    private static async Task<string> TemplateAsync(string name, Func<string?> start, Func<AllstarrDbContext, Task> prepare)
    {
        await TemplateGate.WaitAsync();
        try
        {
            if (Templates.TryGetValue(name, out var ready)) return ready;
            var path = NewPath("template.db");
            if (start() is { } older) File.Copy(older, path);
            await using var context = new AllstarrDbContext(BuildOptions(Connection(path, pooled: false)));
            await context.Database.OpenConnectionAsync();
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            await prepare(context);
            await context.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            await context.Database.CloseConnectionAsync();
            return Templates[name] = path;
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        CloseIdleConnections();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            File.Delete(DatabasePath + suffix);
        // The media cache's background writer can still be finishing a file when a test host shuts down.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(DatabasePath)!, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                await Task.Delay(50);
            }
        }
    }
}
