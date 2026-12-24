using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class LibraryFileChecksMigrationTests
{
    [Fact]
    public async Task TheTableIsAddedEmptyHoldsOneRowPerItemAndGoesAgainWithoutTouchingTheLibrary()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261217090000_RemoveConcerts");
        var now = DateTimeOffset.UtcNow;
        var listener = new UserRecord
        {
            Id = Guid.CreateVersion7(),
            BackendType = "jellyfin",
            BackendInstanceId = "primary",
            BackendPrincipalId = "listener-one",
            DisplayName = "Listener One",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Users.Add(listener);
        await db.SaveChangesAsync();
        // Written in SQL, because later updates add columns that this version of the table doesn't have yet.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO library_tracks ("Id", "OwnerUserId", "BackendLibraryId", "Protocol", "BackendInstanceId", "BackendItemId", "FilePath",
                "Title", "Artist", "ProviderIdsJson", "Genres", "AddedAt", "IndexedAt", "SourceModifiedAt", "UpdatedAt", "Revision")
            VALUES ({Guid.CreateVersion7()}, {listener.Id}, 'music', 'jellyfin', 'primary', 'item-1', '', 'Song', 'Artist', '{"{}"}', '',
                {now.UtcTicks}, {now.UtcTicks}, {now.UtcTicks}, {now.UtcTicks}, 1)
            """);

        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();

        Assert.Empty(await db.LibraryFileChecks.ToArrayAsync());
        LibraryFileCheckRecord Check() => new()
        {
            Id = Guid.CreateVersion7(),
            Protocol = "jellyfin",
            BackendInstanceId = "primary",
            BackendItemId = "item-1",
            FileVersion = "1000:m:1",
            State = LibraryFileCheckRecord.Damaged,
            RangesJson = """[{"startMs":21180,"endMs":29910}]""",
            CheckedAt = now,
            HiddenAt = now,
            Revision = 1
        };
        db.LibraryFileChecks.Add(Check());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var stored = await db.LibraryFileChecks.SingleAsync();
        Assert.Equal(now.ToUnixTimeMilliseconds(), stored.CheckedAt.ToUnixTimeMilliseconds());
        Assert.NotNull(stored.HiddenAt);
        db.LibraryFileChecks.Add(Check());
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // The file belongs to the media server, so the row outlives the listener whose play had it read.
        await db.LibraryTracks.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
        Assert.Single(await db.LibraryFileChecks.AsNoTracking().ToArrayAsync());

        await migrator.MigrateAsync("20261217090000_RemoveConcerts");
        Assert.DoesNotContain(await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table'").ToArrayAsync(),
            name => name == "library_file_checks");
    }
}
