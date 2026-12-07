using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Duplicate copies Allstarr placed and has moved to a hidden holding folder, so they can be put back.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207210000_LibraryQuarantine")]
public class LibraryQuarantine : LibraryListenerMarks
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("library_quarantine", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            ManagedFileId = table.Column<Guid>(type: "TEXT", nullable: false),
            OriginalPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
            QuarantinePath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
            Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            BackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            KeptBackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Artist = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Album = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
            ActorUserId = table.Column<Guid>(type: "TEXT", nullable: true),
            QuarantinedAt = table.Column<long>(type: "INTEGER", nullable: false),
            RestoredAt = table.Column<long>(type: "INTEGER", nullable: true),
            Revision = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_library_quarantine", item => item.Id));
        migrationBuilder.CreateIndex("IX_library_quarantine_ManagedFileId", "library_quarantine", "ManagedFileId");
        migrationBuilder.CreateIndex("IX_library_quarantine_QuarantinedAt", "library_quarantine", "QuarantinedAt");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("library_quarantine");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryQuarantineRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<Guid?>("ActorUserId").HasColumnType("TEXT");
            b.Property<string>("Album").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Artist").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("BackendInstanceId").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("BackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<string>("KeptBackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<Guid>("ManagedFileId").HasColumnType("TEXT");
            b.Property<string>("OriginalPath").IsRequired().HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<string>("Protocol").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("QuarantinePath").IsRequired().HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<long>("QuarantinedAt").HasColumnType("INTEGER");
            b.Property<long?>("RestoredAt").HasColumnType("INTEGER");
            b.Property<long>("Revision").IsConcurrencyToken().HasColumnType("INTEGER");
            b.Property<string>("Title").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("ManagedFileId");
            b.HasIndex("QuarantinedAt");
            b.ToTable("library_quarantine");
        });
    }
}
