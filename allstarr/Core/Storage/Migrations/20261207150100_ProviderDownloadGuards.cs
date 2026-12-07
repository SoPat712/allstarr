using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Service accounts whose downloads are stopped because they now deliver less than they are set to, and why.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207150100_ProviderDownloadGuards")]
public class ProviderDownloadGuardTable : DownloadPacingSlots
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable("provider_download_guards", table => new
        {
            PacingKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            ProviderId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
            ProviderAccountId = table.Column<Guid>(type: "TEXT", nullable: true),
            AccountRevision = table.Column<long>(type: "INTEGER", nullable: true),
            Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            StoppedAt = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_provider_download_guards", item => item.PacingKey));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("provider_download_guards");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Downloads.ProviderDownloadGuardRecord", b =>
        {
            b.Property<string>("PacingKey").HasMaxLength(200).HasColumnType("TEXT");
            b.Property<long?>("AccountRevision").HasColumnType("INTEGER");
            b.Property<Guid?>("ProviderAccountId").HasColumnType("TEXT");
            b.Property<string>("ProviderId").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<string>("Reason").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<long>("StoppedAt").HasColumnType("INTEGER");
            b.HasKey("PacingKey");
            b.ToTable("provider_download_guards");
        });
    }
}
