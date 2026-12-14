using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class LibraryTrackFactsMigrationTests
{
    private const string Previous = "20261213230000_ScheduleFailures";
    private const string Current = "20261214010000_LibraryTrackFacts";

    [Fact]
    public void GenreYearAndAddedTimeColumnsAreAddedInPlace()
    {
        using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        var script = db.GetService<IMigrator>().GenerateScript(Previous, Current);
        Assert.Contains("ALTER TABLE \"library_tracks\" ADD \"Genres\" TEXT NULL;", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE \"library_tracks\" ADD \"Year\" INTEGER NULL;", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE \"library_tracks\" ADD \"AddedAt\" INTEGER NULL;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ef_temp", script, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingSongsKeepTheirRowsAndStartWithTheTimeTheyWereStored()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        // Only the song row matters here; its owner is left out.
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var id = Guid.CreateVersion7();
        var created = DateTimeOffset.Parse("2025-03-04T05:06:07Z");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO library_tracks ("Id", "OwnerUserId", "BackendLibraryId", "Protocol", "BackendInstanceId", "BackendItemId", "FilePath",
                "Title", "Artist", "ProviderIdsJson", "IndexedAt", "SourceModifiedAt", "UpdatedAt", "Revision")
            VALUES ({id}, {Guid.CreateVersion7()}, 'music', 'jellyfin', 'main', 'item-1', '/music/a.flac', 'A song', 'An artist', '{"{}"}',
                {created.UtcTicks}, {created.UtcTicks}, {created.UtcTicks}, 1)
            """);

        await migrator.MigrateAsync();

        var song = await db.LibraryTracks.AsNoTracking().SingleAsync();
        Assert.Equal((id, "A song"), (song.Id, song.Title));
        Assert.Equal(created, song.AddedAt);
        Assert.Null(song.Year);
        Assert.Null(song.Genres);
    }
}
