using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Library songs an administrator replaces with a version from a service. Starts empty; nothing else changes.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261227180000_SongReplacements")]
public class SongReplacements : ExtensionAutomaticUpdates
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("song_replacements", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            BackendLibraryId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            BackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            LibraryTrackId = table.Column<Guid>(type: "TEXT", nullable: false),
            RequestedByUserId = table.Column<Guid>(type: "TEXT", nullable: false),
            Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Artist = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Album = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
            Reason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            ProviderId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
            ExternalId = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            SongJson = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
            RootPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
            LibraryPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
            OldSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
            OldFactsJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
            NewPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
            NewSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
            NewFactsJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
            PlacedPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
            HeldPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
            PlaylistsJson = table.Column<string>(type: "TEXT", nullable: true),
            OldRecordingId = table.Column<Guid>(type: "TEXT", nullable: true),
            NewRecordingId = table.Column<Guid>(type: "TEXT", nullable: true),
            State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            Message = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
            JobId = table.Column<Guid>(type: "TEXT", nullable: true),
            CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
            UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
            ReplacedAt = table.Column<long>(type: "INTEGER", nullable: true),
            OldDeletedAt = table.Column<long>(type: "INTEGER", nullable: true),
            Revision = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_song_replacements", item => item.Id));
        migrationBuilder.CreateIndex("IX_song_replacements_Protocol_BackendInstanceId_BackendItemId", "song_replacements",
            ["Protocol", "BackendInstanceId", "BackendItemId"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("song_replacements");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.SongReplacementRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("Protocol").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("BackendInstanceId").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("BackendLibraryId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<string>("BackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<Guid>("LibraryTrackId").HasColumnType("TEXT");
            b.Property<Guid>("RequestedByUserId").HasColumnType("TEXT");
            b.Property<string>("Title").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Artist").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Album").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Reason").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("ProviderId").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<string>("ExternalId").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("SongJson").IsRequired().HasMaxLength(4000).HasColumnType("TEXT");
            b.Property<string>("RootPath").IsRequired().HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<string>("LibraryPath").IsRequired().HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<string>("OldSha256").IsRequired().HasMaxLength(64).HasColumnType("TEXT");
            b.Property<string>("OldFactsJson").IsRequired().HasMaxLength(2000).HasColumnType("TEXT");
            b.Property<string>("NewPath").HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<string>("NewSha256").HasMaxLength(64).HasColumnType("TEXT");
            b.Property<string>("NewFactsJson").HasMaxLength(2000).HasColumnType("TEXT");
            b.Property<string>("PlacedPath").HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<string>("HeldPath").HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<string>("PlaylistsJson").HasColumnType("TEXT");
            b.Property<Guid?>("OldRecordingId").HasColumnType("TEXT");
            b.Property<Guid?>("NewRecordingId").HasColumnType("TEXT");
            b.Property<string>("State").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("Message").HasMaxLength(1000).HasColumnType("TEXT");
            b.Property<Guid?>("JobId").HasColumnType("TEXT");
            b.Property<long>("CreatedAt").HasColumnType("INTEGER");
            b.Property<long>("UpdatedAt").HasColumnType("INTEGER");
            b.Property<long?>("ReplacedAt").HasColumnType("INTEGER");
            b.Property<long?>("OldDeletedAt").HasColumnType("INTEGER");
            b.Property<long>("Revision").IsConcurrencyToken().HasColumnType("INTEGER");
            b.HasKey("Id");
            b.HasIndex("Protocol", "BackendInstanceId", "BackendItemId");
            b.ToTable("song_replacements");
        });
    }
}
