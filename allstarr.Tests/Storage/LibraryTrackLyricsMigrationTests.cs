using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class LibraryTrackLyricsMigrationTests
{
    private const string Previous = "20261221210000_LibraryFileChecks";
    private const string Current = "20261224190000_LibraryTrackLyrics";

    [Fact]
    public void TheColumnIsAddedInPlace()
    {
        using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        var script = db.GetService<IMigrator>().GenerateScript(Previous, Current);
        Assert.Contains("ALTER TABLE \"library_tracks\" ADD \"HasLyrics\" INTEGER NULL;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ef_temp", script, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingSongsKeepTheirRowsAndWaitForAScanToSayWhetherTheyHaveLyrics()
    {
        await using var database = await SqliteTestDatabase.CreateAtAsync(Previous);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await db.Database.OpenConnectionAsync();
        // Only the song row matters here; its owner is left out.
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var id = Guid.CreateVersion7();
        var created = DateTimeOffset.Parse("2026-03-04T05:06:07Z");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO library_tracks ("Id", "OwnerUserId", "BackendLibraryId", "Protocol", "BackendInstanceId", "BackendItemId", "FilePath",
                "Title", "Artist", "ProviderIdsJson", "Genres", "AddedAt", "IndexedAt", "SourceModifiedAt", "UpdatedAt", "Revision")
            VALUES ({id}, {Guid.CreateVersion7()}, 'music', 'jellyfin', 'main', 'item-1', '/music/a.flac', 'A song', 'An artist', '{"{}"}', 'Pop',
                {created.UtcTicks}, {created.UtcTicks}, {created.UtcTicks}, {created.UtcTicks}, 1)
            """);

        await migrator.MigrateAsync(Current);

        var song = await db.LibraryTracks.AsNoTracking().Select(item => new { item.Id, item.Title, item.Genres, item.HasLyrics }).SingleAsync();
        Assert.Equal((id, "A song", "Pop"), (song.Id, song.Title, song.Genres));
        Assert.Null(song.HasLyrics);

        // Taking it back out leaves the song where it was.
        await migrator.MigrateAsync(Previous);
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM library_tracks").SingleAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('library_tracks') WHERE name = 'HasLyrics'").SingleAsync());
    }
}
