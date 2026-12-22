using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Which library files were read for damage and what was found. The table starts empty and fills as songs are played.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261221210000_LibraryFileChecks")]
public class LibraryFileChecks : RemoveConcerts
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("library_file_checks", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            BackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            FileVersion = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
            RangesJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
            CheckedAt = table.Column<long>(type: "INTEGER", nullable: false),
            HiddenAt = table.Column<long>(type: "INTEGER", nullable: true),
            Revision = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_library_file_checks", item => item.Id));
        migrationBuilder.CreateIndex("IX_library_file_checks_Protocol_BackendInstanceId_BackendItemId", "library_file_checks",
            ["Protocol", "BackendInstanceId", "BackendItemId"], unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("library_file_checks");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryFileCheckRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("BackendInstanceId").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("BackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<long>("CheckedAt").HasColumnType("INTEGER");
            b.Property<string>("FileVersion").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<long?>("HiddenAt").HasColumnType("INTEGER");
            b.Property<string>("Protocol").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("RangesJson").IsRequired().HasMaxLength(2000).HasColumnType("TEXT");
            b.Property<long>("Revision").IsConcurrencyToken().HasColumnType("INTEGER");
            b.Property<string>("State").IsRequired().HasMaxLength(16).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("Protocol", "BackendInstanceId", "BackendItemId").IsUnique();
            b.ToTable("library_file_checks");
        });
    }
}
