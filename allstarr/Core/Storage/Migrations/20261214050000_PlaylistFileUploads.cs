using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Playlist files listeners upload: the text, kept for another column choice, and the songs read from it, which an
// imported playlist reads as its source.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261214050000_PlaylistFileUploads")]
public class PlaylistFileUploads : HouseholdUpkeepSchedules
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("playlist_file_uploads", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
            Name = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Format = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
            SourceText = table.Column<string>(type: "TEXT", nullable: false),
            RowsJson = table.Column<string>(type: "TEXT", nullable: false),
            RowCount = table.Column<int>(type: "INTEGER", nullable: false),
            CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
            ExpiresAt = table.Column<long>(type: "INTEGER", nullable: true),
            ImportedAt = table.Column<long>(type: "INTEGER", nullable: true)
        }, constraints: table => table.PrimaryKey("PK_playlist_file_uploads", item => item.Id));
        migrationBuilder.CreateIndex("IX_playlist_file_uploads_OwnerUserId_CreatedAt", "playlist_file_uploads", ["OwnerUserId", "CreatedAt"]);
        migrationBuilder.CreateIndex("IX_playlist_file_uploads_ExpiresAt", "playlist_file_uploads", "ExpiresAt");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("playlist_file_uploads");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.PlaylistFileUploadRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<long>("CreatedAt").HasColumnType("INTEGER");
            b.Property<long?>("ExpiresAt").HasColumnType("INTEGER");
            b.Property<string>("Format").IsRequired().HasMaxLength(50).HasColumnType("TEXT");
            b.Property<long?>("ImportedAt").HasColumnType("INTEGER");
            b.Property<string>("Name").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<Guid>("OwnerUserId").HasColumnType("TEXT");
            b.Property<int>("RowCount").HasColumnType("INTEGER");
            b.Property<string>("RowsJson").IsRequired().HasColumnType("TEXT");
            b.Property<string>("SourceText").IsRequired().HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("ExpiresAt");
            b.HasIndex("OwnerUserId", "CreatedAt");
            b.ToTable("playlist_file_uploads");
        });
    }
}
