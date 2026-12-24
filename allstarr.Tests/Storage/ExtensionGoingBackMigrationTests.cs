using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class ExtensionGoingBackMigrationTests
{
    private const string Before = "20261224200000_NewVersionSchedule";
    private const string Added = "20261224210000_ExtensionGoingBack";

    [Fact]
    public async Task InstalledExtensionsKeepNothingAndHoldNothingAndTheColumnsGoAgain()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before);
        foreach (var (version, state) in new[] { ("1.0.0", "Uninstalled"), ("2.0.0", "Active") })
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO extension_packages ("Id","ExtensionId","DisplayName","Version","SdkVersion","Sha256","ContentSha256",
                    "PackagePath","ManifestJson","State","StagedAt","Revision")
                VALUES ({Guid.CreateVersion7()},'fixture','Fixture',{version},'1',{new string('a', 64)},{new string('b', 64)},
                    {"extensions/" + version},{"{}"},{state},1,3);
                """);

        await migrator.MigrateAsync(Added);

        // Read as text, not through today's model: later versions add columns to this table.
        const string rows = """
            SELECT "Version" || ' ' || "Revision" || ' ' || COALESCE("KeptAt",'none') || ' ' || COALESCE("HeldVersion",'none') AS Value
            FROM extension_packages ORDER BY "Version"
            """;
        Assert.Equal(["1.0.0 3 none none", "2.0.0 3 none none"], await db.Database.SqlQueryRaw<string>(rows).ToArrayAsync());
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE extension_packages SET "KeptAt" = 1700000000000 WHERE "Version" = '1.0.0';
            UPDATE extension_packages SET "HeldVersion" = '3.0.0' WHERE "Version" = '2.0.0';
            """);
        Assert.Equal(["1.0.0 3 1700000000000 none", "2.0.0 3 none 3.0.0"], await db.Database.SqlQueryRaw<string>(rows).ToArrayAsync());

        await migrator.MigrateAsync(Before);
        var columns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('extension_packages')").ToArrayAsync();
        Assert.DoesNotContain("KeptAt", columns);
        Assert.DoesNotContain("HeldVersion", columns);
        Assert.Equal(2, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM extension_packages").SingleAsync());
    }
}
