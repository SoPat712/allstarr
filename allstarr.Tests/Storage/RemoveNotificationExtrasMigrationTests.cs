using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class RemoveNotificationExtrasMigrationTests
{
    private const string Previous = "20261217020100_DropListeningAppTokens";
    private const string Current = "20261217030000_RemoveNotificationExtras";

    [Fact]
    public void QuietHoursWordingAndBatchWindowColumnsAreDroppedInPlace()
    {
        using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        var script = db.GetService<IMigrator>().GenerateScript(Previous, Current);
        Assert.Contains("ALTER TABLE notification_channels DROP COLUMN \"QuietHoursJson\";", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE problem_alert_configuration DROP COLUMN \"TemplatesJson\";", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE problem_alert_configuration DROP COLUMN \"BatchMinutes\";", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ef_temp", script, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingAlertSettingsKeepTheirThresholdsAndPermittedHosts()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO problem_alert_configuration ("Id", "ThresholdsJson", "AllowedAuthoritiesJson", "TemplatesJson", "BatchMinutes", "Revision")
            VALUES (1, '{{"cooldownMinutes":45}}', '["hooks.example.test"]', '{{"release-added":{{"single":"x","batch":"y"}}}}', 15, 3)
            """);

        await migrator.MigrateAsync();

        var row = await db.ProblemAlertConfigurations.AsNoTracking().SingleAsync();
        Assert.Equal(("{\"cooldownMinutes\":45}", "[\"hooks.example.test\"]", 3L), (row.ThresholdsJson, row.AllowedAuthoritiesJson, row.Revision));
    }
}
