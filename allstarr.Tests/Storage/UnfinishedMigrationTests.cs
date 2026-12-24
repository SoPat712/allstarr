using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

// What SQLite has saved when a start is stopped between a table rebuild and the record of its migration.
public sealed class UnfinishedMigrationTests
{
    [Fact]
    public async Task AFirstStartStoppedHalfwayIsMadeAgain()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using (var stopped = new AllstarrDbContext(database.Options))
        {
            await stopped.GetService<IMigrator>().MigrateAsync("20261010035223_ProviderAccountSettings");
            await stopped.Database.ExecuteSqlRawAsync("ALTER TABLE canonical_recordings ADD \"MergedIntoId\" TEXT NULL;");
        }

        Assert.Equal(DurableStorageReadiness.Ready, await StartAsync(database));
    }

    [Fact]
    public async Task AnUpdateStoppedHalfwayGoesOnAndKeepsWhatWasSaved()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using (var stopped = new AllstarrDbContext(database.Options))
        {
            await stopped.GetService<IMigrator>().MigrateAsync("20261207010000_WantedSongs");
            stopped.RuntimeSettings.Add(new RuntimeSettingRecord
            {
                Id = Guid.CreateVersion7(),
                Key = "Cache:LyricsDays",
                ValueType = RuntimeSettingValueType.Integer,
                ValueJson = "35",
                Source = "admin-ui",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            await stopped.SaveChangesAsync();
            await stopped.Database.ExecuteSqlRawAsync("CREATE TABLE ef_temp_runtime_settings (\"Id\" TEXT NOT NULL);");
        }

        Assert.Equal(DurableStorageReadiness.Ready, await StartAsync(database));
        await using var db = new AllstarrDbContext(database.Options);
        Assert.Equal("35", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Cache:LyricsDays")).ValueJson);
    }

    private static async Task<DurableStorageReadiness> StartAsync(SqliteTestDatabase database)
    {
        var storage = database.StorageOptions;
        var state = new DurableStorageState(storage);
        var factory = new Factory(database.Options);
        await new DurableStorageInitializer(factory, storage, state, NullLogger<DurableStorageInitializer>.Instance,
                new DurableBackupService(factory, storage, state,
                    new SecretStoreOptions { KeyRingPath = Path.Combine(storage.DataDirectory, "keyring.json") }))
            .StartAsync(CancellationToken.None);
        return state.GetSnapshot().Readiness;
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }
}
