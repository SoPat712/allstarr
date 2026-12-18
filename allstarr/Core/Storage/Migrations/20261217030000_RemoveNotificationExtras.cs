using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Notifications send with their built-in wording and are no longer held for quiet hours, so the per-channel quiet
// hours, the household's edited wording and its batching window go. Channels, their events and deliveries stay.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261217030000_RemoveNotificationExtras")]
public class RemoveNotificationExtras : DropListeningAppTokens
{
    // SQLite drops plain columns in place. EF's DropColumn rebuilds the table instead, which would lose the indexes
    // earlier migrations created in SQL.
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE notification_channels DROP COLUMN "QuietHoursJson";""");
        migrationBuilder.Sql("""ALTER TABLE problem_alert_configuration DROP COLUMN "TemplatesJson";""");
        migrationBuilder.Sql("""ALTER TABLE problem_alert_configuration DROP COLUMN "BatchMinutes";""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE problem_alert_configuration ADD COLUMN "BatchMinutes" INTEGER NOT NULL DEFAULT 5;""");
        migrationBuilder.Sql("""ALTER TABLE problem_alert_configuration ADD COLUMN "TemplatesJson" TEXT NOT NULL DEFAULT '{}';""");
        migrationBuilder.Sql("""ALTER TABLE notification_channels ADD COLUMN "QuietHoursJson" TEXT NULL;""");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.NotificationChannelRecord").Ignore("QuietHoursJson");
        modelBuilder.Entity("allstarr.Core.Storage.ProblemAlertConfigurationRecord", b =>
        {
            b.Ignore("TemplatesJson");
            b.Ignore("BatchMinutes");
        });
    }
}
