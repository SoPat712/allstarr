using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Songs a listener could not play or add, each with its place on the retry ladder. The table starts empty and fills
// at the first look, from the playlists and additions already stored.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207010000_WantedSongs")]
public class WantedSongs : PlaylistEntryAddedAt
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("wanted_songs", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
            Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
            SubjectKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            PlaylistLinkId = table.Column<Guid>(type: "TEXT", nullable: true),
            ExternalSnapshotId = table.Column<Guid>(type: "TEXT", nullable: true),
            PromotionRunId = table.Column<Guid>(type: "TEXT", nullable: true),
            ItemId = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
            Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Artist = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Album = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
            PlaylistName = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
            Reason = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
            Attempts = table.Column<int>(type: "INTEGER", nullable: false),
            FirstSeenAt = table.Column<long>(type: "INTEGER", nullable: false),
            LastTriedAt = table.Column<long>(type: "INTEGER", nullable: true),
            NextTryAt = table.Column<long>(type: "INTEGER", nullable: false),
            WaitingOn = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
            Revision = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table =>
        {
            table.PrimaryKey("PK_wanted_songs", item => item.Id);
            table.ForeignKey("FK_wanted_songs_users_OwnerUserId", item => item.OwnerUserId, "users", "Id", onDelete: ReferentialAction.Cascade);
        });
        migrationBuilder.CreateIndex("IX_wanted_songs_NextTryAt", "wanted_songs", "NextTryAt");
        migrationBuilder.CreateIndex("IX_wanted_songs_OwnerUserId_Kind_SubjectKey", "wanted_songs",
            ["OwnerUserId", "Kind", "SubjectKey"], unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("wanted_songs");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.WantedSongRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("Album").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Artist").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<int>("Attempts").HasColumnType("INTEGER");
            b.Property<Guid?>("ExternalSnapshotId").HasColumnType("TEXT");
            b.Property<long>("FirstSeenAt").HasColumnType("INTEGER");
            b.Property<string>("ItemId").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Kind").IsRequired().HasMaxLength(20).HasColumnType("TEXT");
            b.Property<long?>("LastTriedAt").HasColumnType("INTEGER");
            b.Property<long>("NextTryAt").HasColumnType("INTEGER");
            b.Property<Guid>("OwnerUserId").HasColumnType("TEXT");
            b.Property<Guid?>("PlaylistLinkId").HasColumnType("TEXT");
            b.Property<string>("PlaylistName").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<Guid?>("PromotionRunId").HasColumnType("TEXT");
            b.Property<string>("Reason").IsRequired().HasMaxLength(40).HasColumnType("TEXT");
            b.Property<long>("Revision").IsConcurrencyToken().HasColumnType("INTEGER");
            b.Property<string>("SubjectKey").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("Title").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("WaitingOn").HasMaxLength(100).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("NextTryAt");
            b.HasIndex("OwnerUserId", "Kind", "SubjectKey").IsUnique();
            b.ToTable("wanted_songs");
            b.HasOne("allstarr.Core.Storage.UserRecord", null).WithMany().HasForeignKey("OwnerUserId")
                .OnDelete(DeleteBehavior.Cascade).IsRequired();
        });
    }
}
