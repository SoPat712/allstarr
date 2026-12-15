using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Better copies of library songs that a service can supply, kept as proposals until the listener the song belongs to
// approves or dismisses one. The table starts empty and fills at the next scan. The weekly scan is a household
// schedule, so the schedule guard also lets its job type in without a listener.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261214070000_LibraryBetterCopies")]
public class LibraryBetterCopies : PlaylistFileUploads
{
    private const string Before = "'storage.backup','lyrics.refresh','recording.musicbrainz.discover','wanted.keep-queued'";
    private const string Weekly = "'library.better-copies.weekly'";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ReplaceGuards(migrationBuilder, $"{Before},{Weekly}");
        migrationBuilder.CreateTable("library_better_copies", table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
            LibraryTrackId = table.Column<Guid>(type: "TEXT", nullable: false),
            BackendItemId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            BackendLibraryId = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
            CanonicalRecordingId = table.Column<Guid>(type: "TEXT", nullable: true),
            OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: true),
            ManagedFileId = table.Column<Guid>(type: "TEXT", nullable: true),
            Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Artist = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            Album = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
            FilePath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
            DurationMilliseconds = table.Column<long>(type: "INTEGER", nullable: true),
            CurrentFormat = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            CurrentCodec = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
            CurrentBitDepth = table.Column<int>(type: "INTEGER", nullable: true),
            CurrentSampleRate = table.Column<int>(type: "INTEGER", nullable: true),
            CurrentBitrate = table.Column<int>(type: "INTEGER", nullable: true),
            ProposedProviderId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
            ProposedExternalId = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
            ProposedCodec = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            ProposedBitDepth = table.Column<int>(type: "INTEGER", nullable: true),
            ProposedSampleRate = table.Column<int>(type: "INTEGER", nullable: true),
            ProposedDurationMilliseconds = table.Column<long>(type: "INTEGER", nullable: true),
            QualityRank = table.Column<int>(type: "INTEGER", nullable: false),
            Reason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            EvidenceJson = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
            Replaceable = table.Column<bool>(type: "INTEGER", nullable: false),
            NotReplaceableReason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
            State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
            DismissedRank = table.Column<int>(type: "INTEGER", nullable: true),
            DecidedByUserId = table.Column<Guid>(type: "TEXT", nullable: true),
            DecidedAt = table.Column<long>(type: "INTEGER", nullable: true),
            JobId = table.Column<Guid>(type: "TEXT", nullable: true),
            Outcome = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
            QuarantineId = table.Column<Guid>(type: "TEXT", nullable: true),
            NewManagedFileId = table.Column<Guid>(type: "TEXT", nullable: true),
            NewFilePath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
            NewQuarantineId = table.Column<Guid>(type: "TEXT", nullable: true),
            CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
            UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
            Revision = table.Column<long>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_library_better_copies", item => item.Id));
        migrationBuilder.CreateIndex("IX_library_better_copies_LibraryTrackId", "library_better_copies", "LibraryTrackId", unique: true);
        migrationBuilder.CreateIndex("IX_library_better_copies_Protocol_BackendInstanceId_State", "library_better_copies",
            ["Protocol", "BackendInstanceId", "State"]);
        migrationBuilder.CreateIndex("IX_library_better_copies_OwnerUserId", "library_better_copies", "OwnerUserId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql($"""DELETE FROM job_schedules WHERE "JobType" IN ({Weekly});""");
        ReplaceGuards(migrationBuilder, Before);
        migrationBuilder.DropTable("library_better_copies");
    }

    private static void ReplaceGuards(MigrationBuilder migrationBuilder, string types) => migrationBuilder.Sql($"""
        DROP TRIGGER TR_backup_schedule_owner_insert;
        DROP TRIGGER TR_backup_schedule_owner_update;
        CREATE TRIGGER TR_backup_schedule_owner_insert BEFORE INSERT ON job_schedules
        WHEN (NEW."JobType" IN ({types}) AND NEW."OwnerUserId" IS NOT NULL)
            OR (NEW."JobType" NOT IN ({types}) AND NEW."OwnerUserId" IS NULL)
        BEGIN SELECT RAISE(ABORT,'schedule_owner_invalid'); END;
        CREATE TRIGGER TR_backup_schedule_owner_update BEFORE UPDATE OF "OwnerUserId","JobType" ON job_schedules
        WHEN (NEW."JobType" IN ({types}) AND NEW."OwnerUserId" IS NOT NULL)
            OR (NEW."JobType" NOT IN ({types}) AND NEW."OwnerUserId" IS NULL)
        BEGIN SELECT RAISE(ABORT,'schedule_owner_invalid'); END;
        """);

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryBetterCopyRecord", b =>
        {
            b.Property<Guid>("Id").HasColumnType("TEXT");
            b.Property<string>("Album").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Artist").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("BackendInstanceId").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("BackendItemId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<string>("BackendLibraryId").IsRequired().HasMaxLength(300).HasColumnType("TEXT");
            b.Property<Guid?>("CanonicalRecordingId").HasColumnType("TEXT");
            b.Property<long>("CreatedAt").HasColumnType("INTEGER");
            b.Property<int?>("CurrentBitDepth").HasColumnType("INTEGER");
            b.Property<int?>("CurrentBitrate").HasColumnType("INTEGER");
            b.Property<string>("CurrentCodec").HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("CurrentFormat").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<int?>("CurrentSampleRate").HasColumnType("INTEGER");
            b.Property<long?>("DecidedAt").HasColumnType("INTEGER");
            b.Property<Guid?>("DecidedByUserId").HasColumnType("TEXT");
            b.Property<int?>("DismissedRank").HasColumnType("INTEGER");
            b.Property<long?>("DurationMilliseconds").HasColumnType("INTEGER");
            b.Property<string>("EvidenceJson").IsRequired().HasMaxLength(1000).HasColumnType("TEXT");
            b.Property<string>("FilePath").IsRequired().HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<Guid?>("JobId").HasColumnType("TEXT");
            b.Property<Guid>("LibraryTrackId").HasColumnType("TEXT");
            b.Property<Guid?>("ManagedFileId").HasColumnType("TEXT");
            b.Property<string>("NewFilePath").HasMaxLength(4096).HasColumnType("TEXT");
            b.Property<Guid?>("NewManagedFileId").HasColumnType("TEXT");
            b.Property<Guid?>("NewQuarantineId").HasColumnType("TEXT");
            b.Property<string>("NotReplaceableReason").HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("Outcome").HasMaxLength(1000).HasColumnType("TEXT");
            b.Property<Guid?>("OwnerUserId").HasColumnType("TEXT");
            b.Property<int?>("ProposedBitDepth").HasColumnType("INTEGER");
            b.Property<string>("ProposedCodec").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<long?>("ProposedDurationMilliseconds").HasColumnType("INTEGER");
            b.Property<string>("ProposedExternalId").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("ProposedProviderId").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<int?>("ProposedSampleRate").HasColumnType("INTEGER");
            b.Property<string>("Protocol").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<Guid?>("QuarantineId").HasColumnType("TEXT");
            b.Property<int>("QualityRank").HasColumnType("INTEGER");
            b.Property<string>("Reason").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<bool>("Replaceable").HasColumnType("INTEGER");
            b.Property<long>("Revision").IsConcurrencyToken().HasColumnType("INTEGER");
            b.Property<string>("State").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("Title").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<long>("UpdatedAt").HasColumnType("INTEGER");
            b.HasKey("Id");
            b.HasIndex("LibraryTrackId").IsUnique();
            b.HasIndex("OwnerUserId");
            b.HasIndex("Protocol", "BackendInstanceId", "State");
            b.ToTable("library_better_copies");
        });
    }
}
