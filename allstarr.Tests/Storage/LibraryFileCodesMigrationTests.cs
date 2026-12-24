using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class LibraryFileCodesMigrationTests
{
    [Fact]
    public async Task TheTableIsAddedEmptyHoldsOneRowPerItemAndGoesAgain()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261221210000_LibraryFileChecks");
        await migrator.MigrateAsync();
        Assert.Empty(await db.LibraryFileCodes.ToArrayAsync());

        LibraryFileCodeRecord Code(string? isrc) => new()
        {
            Id = Guid.CreateVersion7(),
            Protocol = "jellyfin",
            BackendInstanceId = "primary",
            BackendItemId = "item-1",
            FileVersion = "1000:m:1",
            Isrc = isrc,
            ReadAt = DateTimeOffset.UtcNow
        };
        db.LibraryFileCodes.Add(Code("USRC17607839"));
        await db.SaveChangesAsync();
        db.LibraryFileCodes.Add(Code(null));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.Equal("USRC17607839", (await db.LibraryFileCodes.AsNoTracking().SingleAsync()).Isrc);

        await migrator.MigrateAsync("20261221210000_LibraryFileChecks");
        Assert.DoesNotContain(await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table'").ToArrayAsync(),
            name => name == "library_file_codes");
    }
}
