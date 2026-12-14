using allstarr.Core.Storage;
using allstarr.Core.Storage.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class StoredDocumentKindIndexMigrationTests
{
    private const string Previous = "20261214010000_LibraryTrackFacts";

    [Fact]
    public async Task StoredDocumentsAreFoundByKindWithoutReadingEveryStoredSong()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        const string lookup = """
            EXPLAIN QUERY PLAN SELECT "Id" FROM "external_metadata_snapshots"
            WHERE "Protocol" = 'jellyfin' AND "BackendInstanceId" = 'main' AND "ResourceKind" = 'playlist-membership' AND "ProviderId" = 'allstarr'
            """;
        Assert.Contains("SCAN external_metadata_snapshots", await PlanAsync());

        await migrator.MigrateAsync();

        Assert.Contains($"USING INDEX {StoredDocumentKindIndex.KindIndexName} (ResourceKind=? AND ProviderId=?)", await PlanAsync());
        await migrator.MigrateAsync(Previous);
        Assert.Contains("SCAN external_metadata_snapshots", await PlanAsync());

        async Task<string> PlanAsync()
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = lookup;
            await using var reader = await command.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            return string.Join(" | ", plan);
        }
    }
}
