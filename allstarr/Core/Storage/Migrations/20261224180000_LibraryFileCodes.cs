using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// The recording codes read from library files. The table and the songs' column start empty and fill after a library scan.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261224180000_LibraryFileCodes")]
public class LibraryFileCodes : LibraryFileChecks
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("library_file_codes", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            BackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            FileVersion = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            Isrc = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
            ReadAt = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_library_file_codes", item => item.Id));
        migrationBuilder.CreateIndex("IX_library_file_codes_Protocol_BackendInstanceId_BackendItemId", "library_file_codes",
            ["Protocol", "BackendInstanceId", "BackendItemId"], unique: true);
        migrationBuilder.AddColumn<string>("FileIsrc", "library_tracks", type: "TEXT", maxLength: 32, nullable: true);
        migrationBuilder.CreateIndex("IX_library_track_scoped_file_isrc", "library_tracks", ["OwnerUserId", "BackendLibraryId", "FileIsrc"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("IX_library_track_scoped_file_isrc", "library_tracks");
        migrationBuilder.Sql("ALTER TABLE library_tracks DROP COLUMN FileIsrc;");
        migrationBuilder.DropTable("library_file_codes");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryFileCodeRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("BackendInstanceId").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("BackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<string>("FileVersion").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("Isrc").HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("Protocol").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<long>("ReadAt").HasColumnType("INTEGER");
            b.HasKey("Id");
            b.HasIndex("Protocol", "BackendInstanceId", "BackendItemId").IsUnique();
            b.ToTable("library_file_codes");
        });
        modelBuilder.Entity("allstarr.Core.Storage.LibraryTrackRecord", b =>
        {
            b.Property<string>("FileIsrc").HasMaxLength(32).HasColumnType("TEXT");
            b.HasIndex("OwnerUserId", "BackendLibraryId", "FileIsrc").HasDatabaseName("IX_library_track_scoped_file_isrc");
        });
    }
}
