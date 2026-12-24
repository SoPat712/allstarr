using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class BeforeUpdateBackupTests
{
    private const string Beta = "20261130010000_PlaylistEntryAddedAt";

    [Fact]
    public async Task AnUpdateLeavesOneBackupOfTheDatabaseItFound()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using (var old = new AllstarrDbContext(database.Options))
        {
            await old.GetService<IMigrator>().MigrateAsync(Beta);
            old.RuntimeSettings.Add(new RuntimeSettingRecord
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
            await old.SaveChangesAsync();
        }
        var storage = database.StorageOptions;
        var secrets = new SecretStoreOptions { KeyRingPath = Path.Combine(storage.DataDirectory, "keyring.json") };
        await new FileSecretKeyRingProvider(secrets).CreateIfMissingAsync(hasEncryptedSecrets: false);
        var factory = new Factory(database.Options);

        var (state, backups) = await StartAsync();

        Assert.Equal(DurableStorageReadiness.Ready, state.GetSnapshot().Readiness);
        var saved = Assert.Single(await backups.ListAsync());
        Assert.Equal(Beta, saved.SchemaVersion);

        // The next start has nothing to update and changes nothing.
        (state, backups) = await StartAsync();
        Assert.Equal(saved.Id, Assert.Single(await backups.ListAsync()).Id);

        // It can be restored like any other backup.
        var (stream, _) = await backups.OpenVerifiedAsync(saved.Id);
        await using (stream) await backups.StageRestoreAsync(stream);
        (state, _) = await StartAsync();
        Assert.Equal(DurableStorageReadiness.Ready, state.GetSnapshot().Readiness);
        await using var restored = factory.CreateDbContext();
        Assert.Equal("35", (await restored.RuntimeSettings.SingleAsync(item => item.Key == "Cache:LyricsDays")).ValueJson);

        async Task<(DurableStorageState, DurableBackupService)> StartAsync()
        {
            var started = new DurableStorageState(storage);
            var service = new DurableBackupService(factory, storage, started, secrets);
            await new DurableStorageInitializer(factory, storage, started, NullLogger<DurableStorageInitializer>.Instance, service)
                .StartAsync(CancellationToken.None);
            return (started, service);
        }
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }
}
