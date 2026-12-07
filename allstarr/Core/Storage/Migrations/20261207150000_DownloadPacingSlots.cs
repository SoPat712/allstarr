using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Download starts and reserved turns per service account, so paced downloads keep their place across restarts.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207150000_DownloadPacingSlots")]
public class DownloadPacingSlots : StartingArtistsPreference
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("download_pacing_slots", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            PacingKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            ProviderId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
            ProviderAccountId = table.Column<Guid>(type: "TEXT", nullable: true),
            DurableJobId = table.Column<Guid>(type: "TEXT", nullable: false),
            SlotAt = table.Column<long>(type: "INTEGER", nullable: false),
            StartedAt = table.Column<long>(type: "INTEGER", nullable: true)
        }, constraints: table => table.PrimaryKey("PK_download_pacing_slots", item => item.Id));
        migrationBuilder.CreateIndex("IX_download_pacing_slots_DurableJobId", "download_pacing_slots", "DurableJobId");
        migrationBuilder.CreateIndex("IX_download_pacing_slots_PacingKey_SlotAt", "download_pacing_slots", ["PacingKey", "SlotAt"]);
        migrationBuilder.AddColumn<long>("WaitingUntil", "favorite_actions", type: "INTEGER", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("WaitingUntil", "favorite_actions");
        migrationBuilder.DropTable("download_pacing_slots");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Downloads.DownloadPacingSlotRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<Guid>("DurableJobId").HasColumnType("TEXT");
            b.Property<string>("PacingKey").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<Guid?>("ProviderAccountId").HasColumnType("TEXT");
            b.Property<string>("ProviderId").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<long>("SlotAt").HasColumnType("INTEGER");
            b.Property<long?>("StartedAt").HasColumnType("INTEGER");
            b.HasKey("Id");
            b.HasIndex("DurableJobId");
            b.HasIndex("PacingKey", "SlotAt");
            b.ToTable("download_pacing_slots");
        });
        modelBuilder.Entity("allstarr.Core.Favorites.FavoriteActionRecord", b =>
            b.Property<long?>("WaitingUntil").HasColumnType("INTEGER"));
    }
}
