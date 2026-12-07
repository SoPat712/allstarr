using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Each listener's hearts and plays on media-server songs, so they can follow a song the server gives a new id. The
// table starts empty and fills at the next library index.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207200000_LibraryListenerMarks")]
public class LibraryListenerMarks : ListenerNotifications
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("library_listener_marks", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
            Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            BackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            IsFavorite = table.Column<bool>(type: "INTEGER", nullable: false),
            PlayCount = table.Column<int>(type: "INTEGER", nullable: false),
            LastPlayedAt = table.Column<long>(type: "INTEGER", nullable: true),
            ObservedAt = table.Column<long>(type: "INTEGER", nullable: false),
            MovedToItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
            CarriedAt = table.Column<long>(type: "INTEGER", nullable: true),
            CarryAttempts = table.Column<int>(type: "INTEGER", nullable: false)
        }, constraints: table =>
        {
            table.PrimaryKey("PK_library_listener_marks", item => item.Id);
            table.ForeignKey("FK_library_listener_marks_users_OwnerUserId", item => item.OwnerUserId, "users", "Id", onDelete: ReferentialAction.Cascade);
        });
        migrationBuilder.CreateIndex("IX_library_listener_marks_OwnerUserId_Protocol_BackendInstanceId_BackendItemId",
            "library_listener_marks", ["OwnerUserId", "Protocol", "BackendInstanceId", "BackendItemId"], unique: true);
        migrationBuilder.CreateIndex("IX_library_listener_marks_Protocol_BackendInstanceId_BackendItemId",
            "library_listener_marks", ["Protocol", "BackendInstanceId", "BackendItemId"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("library_listener_marks");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryListenerMarkRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("BackendInstanceId").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("BackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<long?>("CarriedAt").HasColumnType("INTEGER");
            b.Property<int>("CarryAttempts").HasColumnType("INTEGER");
            b.Property<bool>("IsFavorite").HasColumnType("INTEGER");
            b.Property<long?>("LastPlayedAt").HasColumnType("INTEGER");
            b.Property<string>("MovedToItemId").HasMaxLength(300).HasColumnType("TEXT");
            b.Property<long>("ObservedAt").HasColumnType("INTEGER");
            b.Property<Guid>("OwnerUserId").HasColumnType("TEXT");
            b.Property<int>("PlayCount").HasColumnType("INTEGER");
            b.Property<string>("Protocol").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("Protocol", "BackendInstanceId", "BackendItemId");
            b.HasIndex("OwnerUserId", "Protocol", "BackendInstanceId", "BackendItemId").IsUnique();
            b.ToTable("library_listener_marks");
            b.HasOne("allstarr.Core.Storage.UserRecord", null).WithMany().HasForeignKey("OwnerUserId")
                .OnDelete(DeleteBehavior.Cascade).IsRequired();
        });
    }
}
