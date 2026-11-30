using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class PlaylistEntryAddedAtMigrationTests
{
    private const string Previous = "20261118070000_MatchReviewRevisionIndexes";
    private const string Current = "20261130010000_PlaylistEntryAddedAt";

    [Fact]
    public void TheAddedTimeColumnIsAddedInPlaceWithoutRebuildingTheTable()
    {
        using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        var script = db.GetService<IMigrator>().GenerateScript(Previous, Current);
        Assert.Contains("ALTER TABLE \"playlist_source_entries\" ADD \"SourceAddedAt\" INTEGER NULL;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ef_temp", script, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", script, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE TABLE \"playlist_source_entries\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingEntriesKeepTheirRowsAndStartWithTheTimeUnknown()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        // Only the entry row matters here; its snapshot and song record are left out.
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var id = Guid.CreateVersion7();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO playlist_source_entries ("Id", "PlaylistSourceSnapshotId", "ExternalMetadataSnapshotId", "SourcePosition", "SourceEntryIdHash")
            VALUES ({id}, {Guid.CreateVersion7()}, {Guid.CreateVersion7()}, 3, {new string('a', 64)})
            """);
        Assert.DoesNotContain("SourceAddedAt", await Columns(db));

        await migrator.MigrateAsync();

        Assert.Contains("SourceAddedAt", await Columns(db));
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
            "SELECT \"notnull\" AS Value FROM pragma_table_info('playlist_source_entries') WHERE name = 'SourceAddedAt'").SingleAsync());
        var entry = await db.PlaylistSourceEntries.AsNoTracking().SingleAsync();
        Assert.Equal((id, 3), (entry.Id, entry.SourcePosition));
        Assert.Null(entry.SourceAddedAt);
    }

    private static Task<List<string>> Columns(AllstarrDbContext db) =>
        db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('playlist_source_entries')").ToListAsync();
}
