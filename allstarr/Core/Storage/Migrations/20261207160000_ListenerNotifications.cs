using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Alert channels also carry good news: each channel picks its events and quiet hours, the household edits message
// templates and the batching window, and batched news waits in its own table until its delivery goes out.
// Existing channels keep every problem alert and start with the default good-news events.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207160000_ListenerNotifications")]
public class ListenerNotifications : ProviderDownloadGuardTable
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("EventsJson", "notification_channels", type: "TEXT", nullable: false, defaultValue: "{}");
        migrationBuilder.AddColumn<string>("QuietHoursJson", "notification_channels", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>("TemplatesJson", "problem_alert_configuration", type: "TEXT", nullable: false, defaultValue: "{}");
        migrationBuilder.AddColumn<int>("BatchMinutes", "problem_alert_configuration", type: "INTEGER", nullable: false, defaultValue: 5);
        migrationBuilder.CreateTable(
            name: "listener_notifications",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                ChannelId = table.Column<Guid>(type: "TEXT", nullable: false),
                DeliveryId = table.Column<Guid>(type: "TEXT", nullable: false),
                Kind = table.Column<string>(type: "TEXT", nullable: false),
                SubjectUserId = table.Column<Guid>(type: "TEXT", nullable: true),
                Title = table.Column<string>(type: "TEXT", nullable: true),
                Artist = table.Column<string>(type: "TEXT", nullable: true),
                Count = table.Column<int>(type: "INTEGER", nullable: false),
                Removed = table.Column<int>(type: "INTEGER", nullable: false),
                KeyHash = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_listener_notifications", item => item.Id);
                table.ForeignKey("FK_listener_notifications_notification_channels_ChannelId", item => item.ChannelId,
                    "notification_channels", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_listener_notifications_notification_deliveries_DeliveryId", item => item.DeliveryId,
                    "notification_deliveries", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_listener_notifications_ChannelId_KeyHash", "listener_notifications",
            ["ChannelId", "KeyHash"], unique: true);
        migrationBuilder.CreateIndex("IX_listener_notifications_DeliveryId", "listener_notifications", "DeliveryId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("listener_notifications");
        migrationBuilder.DropColumn("BatchMinutes", "problem_alert_configuration");
        migrationBuilder.DropColumn("TemplatesJson", "problem_alert_configuration");
        migrationBuilder.DropColumn("QuietHoursJson", "notification_channels");
        migrationBuilder.DropColumn("EventsJson", "notification_channels");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.NotificationChannelRecord", b =>
        {
            b.Property<string>("EventsJson").IsRequired().HasColumnType("TEXT");
            b.Property<string>("QuietHoursJson").HasColumnType("TEXT");
        });
        modelBuilder.Entity("allstarr.Core.Storage.ProblemAlertConfigurationRecord", b =>
        {
            b.Property<int>("BatchMinutes").HasColumnType("INTEGER");
            b.Property<string>("TemplatesJson").IsRequired().HasColumnType("TEXT");
        });
        ListenerNotificationModel(modelBuilder);
    }

    internal static void ListenerNotificationModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity("allstarr.Core.Storage.ListenerNotificationRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("Artist").HasColumnType("TEXT");
            b.Property<Guid>("ChannelId").HasColumnType("TEXT");
            b.Property<int>("Count").HasColumnType("INTEGER");
            b.Property<long>("CreatedAt").HasColumnType("INTEGER");
            b.Property<Guid>("DeliveryId").HasColumnType("TEXT");
            b.Property<string>("KeyHash").HasColumnType("TEXT");
            b.Property<string>("Kind").IsRequired().HasColumnType("TEXT");
            b.Property<int>("Removed").HasColumnType("INTEGER");
            b.Property<Guid?>("SubjectUserId").HasColumnType("TEXT");
            b.Property<string>("Title").HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("DeliveryId");
            b.HasIndex("ChannelId", "KeyHash").IsUnique();
            b.ToTable("listener_notifications", (string?)null);
        });
        modelBuilder.Entity("allstarr.Core.Storage.ListenerNotificationRecord", b =>
        {
            b.HasOne("allstarr.Core.Storage.NotificationChannelRecord", null).WithMany().HasForeignKey("ChannelId")
                .OnDelete(DeleteBehavior.Restrict).IsRequired();
            b.HasOne("allstarr.Core.Storage.NotificationDeliveryRecord", null).WithMany().HasForeignKey("DeliveryId")
                .OnDelete(DeleteBehavior.Restrict).IsRequired();
        });
    }
}
