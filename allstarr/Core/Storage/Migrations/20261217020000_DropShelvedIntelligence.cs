using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Generated sets, recommendation runs, their candidates and feedback, listening profiles and recommendation signals
// belonged to a development-only workspace that never shipped. Release builds never wrote these tables, so they are
// dropped with any rows a development build left, along with that workspace's recommendation schedules.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261217020000_DropShelvedIntelligence")]
public class DropShelvedIntelligence : LibraryBetterCopies
{
    private static readonly string[] Entities =
    [
        "allstarr.Core.Intelligence.RecommendationFeedbackRecord",
        "allstarr.Core.Intelligence.RecommendationCandidateRecord",
        "allstarr.Core.Intelligence.GeneratedSetEntryRecord",
        "allstarr.Core.Intelligence.GeneratedSetRecord",
        "allstarr.Core.Intelligence.RecommendationRunRecord",
        "allstarr.Core.Intelligence.ListeningSignalRecord",
        "allstarr.Core.Intelligence.ListeningProfileRecord"
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("recommendation_feedback");
        migrationBuilder.DropTable("recommendation_candidates");
        migrationBuilder.DropTable("generated_set_entries");
        migrationBuilder.DropTable("generated_sets");
        migrationBuilder.DropTable("recommendation_runs");
        migrationBuilder.DropTable("listening_signals");
        migrationBuilder.DropTable("listening_profiles");
        migrationBuilder.Sql("""DELETE FROM job_schedules WHERE "JobType" = 'recommendation.generate';""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "listening_profiles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                ProfileJson = table.Column<string>(type: "TEXT", nullable: false),
                WindowStart = table.Column<long>(type: "INTEGER", nullable: false),
                WindowEnd = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_listening_profiles", x => x.Id);
                table.ForeignKey(
                    name: "FK_listening_profiles_users_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "listening_signals",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                SignalType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                TrackKeyHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Value = table.Column<double>(type: "REAL", nullable: false),
                TrackReference = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                SignalKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                SourceJobId = table.Column<Guid>(type: "TEXT", nullable: true),
                ObservedAt = table.Column<long>(type: "INTEGER", nullable: false),
                ExpiresAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_listening_signals", x => x.Id);
                table.ForeignKey(
                    name: "FK_listening_signal_job",
                    column: x => x.SourceJobId,
                    principalTable: "durable_jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_listening_signals_users_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "recommendation_runs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                PolicySnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                SeedTrackKeysJson = table.Column<string>(type: "TEXT", nullable: false),
                Limit = table.Column<int>(type: "INTEGER", nullable: false),
                TargetCredentialReferenceId = table.Column<Guid>(type: "TEXT", nullable: true),
                ScheduleId = table.Column<Guid>(type: "TEXT", nullable: true),
                ScheduledFor = table.Column<long>(type: "INTEGER", nullable: true),
                State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                ErrorCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                CompletedAt = table.Column<long>(type: "INTEGER", nullable: true),
                Revision = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_recommendation_runs", x => x.Id);
                table.UniqueConstraint("AK_recommendation_runs_Id_OwnerUserId", x => new { x.Id, x.OwnerUserId });
                table.CheckConstraint("CK_recommendation_run_schedule_pair", "(\"ScheduleId\" IS NULL AND \"ScheduledFor\" IS NULL) OR (\"ScheduleId\" IS NOT NULL AND \"ScheduledFor\" IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_recommendation_runs_durable_jobs_JobId",
                    column: x => x.JobId,
                    principalTable: "durable_jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_recommendation_runs_job_schedules_ScheduleId",
                    column: x => x.ScheduleId,
                    principalTable: "job_schedules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_recommendation_runs_users_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "generated_sets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                RunId = table.Column<Guid>(type: "TEXT", nullable: true),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                TargetCredentialReferenceId = table.Column<Guid>(type: "TEXT", nullable: true),
                ScheduleId = table.Column<Guid>(type: "TEXT", nullable: true),
                MaterializationState = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendPlaylistId = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                TargetRevision = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                LastErrorCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                MaterializedAt = table.Column<long>(type: "INTEGER", nullable: true),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_generated_sets", x => x.Id);
                table.UniqueConstraint("AK_generated_sets_Id_OwnerUserId", x => new { x.Id, x.OwnerUserId });
                table.ForeignKey(
                    name: "FK_generated_sets_job_schedules_ScheduleId",
                    column: x => x.ScheduleId,
                    principalTable: "job_schedules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_generated_sets_recommendation_runs_RunId_OwnerUserId",
                    columns: x => new { x.RunId, x.OwnerUserId },
                    principalTable: "recommendation_runs",
                    principalColumns: new[] { "Id", "OwnerUserId" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_generated_sets_users_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "recommendation_candidates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Position = table.Column<int>(type: "INTEGER", nullable: false),
                TrackKey = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                Score = table.Column<double>(type: "REAL", nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                SignalsJson = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                IdentityJson = table.Column<string>(type: "TEXT", nullable: false),
                CanonicalRecordingId = table.Column<Guid>(type: "TEXT", nullable: true),
                ProviderAccountId = table.Column<Guid>(type: "TEXT", nullable: true),
                SourceRevision = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                ExclusionsJson = table.Column<string>(type: "TEXT", nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_recommendation_candidates", x => x.Id);
                table.UniqueConstraint("AK_recommendation_candidates_Id_OwnerUserId", x => new { x.Id, x.OwnerUserId });
                table.ForeignKey(
                    name: "FK_recommendation_candidates_canonical_recordings_CanonicalRecordingId",
                    column: x => x.CanonicalRecordingId,
                    principalTable: "canonical_recordings",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_recommendation_candidates_provider_accounts_ProviderAccountId",
                    column: x => x.ProviderAccountId,
                    principalTable: "provider_accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_recommendation_candidates_recommendation_runs_RunId_OwnerUserId",
                    columns: x => new { x.RunId, x.OwnerUserId },
                    principalTable: "recommendation_runs",
                    principalColumns: new[] { "Id", "OwnerUserId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "generated_set_entries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                GeneratedSetId = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Position = table.Column<int>(type: "INTEGER", nullable: false),
                TrackKey = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                ExplanationJson = table.Column<string>(type: "TEXT", nullable: false),
                IdentityJson = table.Column<string>(type: "TEXT", nullable: false),
                Score = table.Column<double>(type: "REAL", nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_generated_set_entries", x => x.Id);
                table.ForeignKey(
                    name: "FK_generated_set_entries_generated_sets_GeneratedSetId_OwnerUserId",
                    columns: x => new { x.GeneratedSetId, x.OwnerUserId },
                    principalTable: "generated_sets",
                    principalColumns: new[] { "Id", "OwnerUserId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "recommendation_feedback",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                CandidateId = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                TrackKey = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                ReasonCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_recommendation_feedback", x => x.Id);
                table.ForeignKey(
                    name: "FK_recommendation_feedback_recommendation_candidates_CandidateId_OwnerUserId",
                    columns: x => new { x.CandidateId, x.OwnerUserId },
                    principalTable: "recommendation_candidates",
                    principalColumns: new[] { "Id", "OwnerUserId" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_recommendation_feedback_users_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_generated_set_entries_GeneratedSetId_OwnerUserId",
            table: "generated_set_entries",
            columns: new[] { "GeneratedSetId", "OwnerUserId" });

        migrationBuilder.CreateIndex(
            name: "IX_generated_set_entries_GeneratedSetId_Position",
            table: "generated_set_entries",
            columns: new[] { "GeneratedSetId", "Position" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_generated_set_credential_reference",
            table: "generated_sets",
            column: "TargetCredentialReferenceId");

        migrationBuilder.CreateIndex(
            name: "IX_generated_set_schedule",
            table: "generated_sets",
            column: "ScheduleId");

        migrationBuilder.CreateIndex(
            name: "IX_generated_sets_OwnerUserId",
            table: "generated_sets",
            column: "OwnerUserId");

        migrationBuilder.CreateIndex(
            name: "IX_generated_sets_RunId",
            table: "generated_sets",
            column: "RunId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_generated_sets_RunId_OwnerUserId",
            table: "generated_sets",
            columns: new[] { "RunId", "OwnerUserId" });

        migrationBuilder.CreateIndex(
            name: "IX_listening_profiles_OwnerUserId_CreatedAt",
            table: "listening_profiles",
            columns: new[] { "OwnerUserId", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_listening_signal_idempotency",
            table: "listening_signals",
            columns: new[] { "OwnerUserId", "SignalKey" },
            unique: true,
            filter: "\"SignalKey\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_listening_signals_OwnerUserId_ExpiresAt",
            table: "listening_signals",
            columns: new[] { "OwnerUserId", "ExpiresAt" });

        migrationBuilder.CreateIndex(
            name: "IX_listening_signals_SourceJobId",
            table: "listening_signals",
            column: "SourceJobId");

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_candidates_CanonicalRecordingId",
            table: "recommendation_candidates",
            column: "CanonicalRecordingId");

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_candidates_ProviderAccountId",
            table: "recommendation_candidates",
            column: "ProviderAccountId");

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_candidates_RunId_OwnerUserId",
            table: "recommendation_candidates",
            columns: new[] { "RunId", "OwnerUserId" });

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_candidates_RunId_Position",
            table: "recommendation_candidates",
            columns: new[] { "RunId", "Position" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_feedback_CandidateId_OwnerUserId",
            table: "recommendation_feedback",
            columns: new[] { "CandidateId", "OwnerUserId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_feedback_OwnerUserId_Protocol_BackendInstanceId_TrackKey",
            table: "recommendation_feedback",
            columns: new[] { "OwnerUserId", "Protocol", "BackendInstanceId", "TrackKey" });

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_run_credential_reference",
            table: "recommendation_runs",
            column: "TargetCredentialReferenceId");

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_run_idempotency",
            table: "recommendation_runs",
            columns: new[] { "OwnerUserId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_run_schedule_history",
            table: "recommendation_runs",
            columns: new[] { "OwnerUserId", "ScheduleId", "ScheduledFor" });

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_run_schedule_occurrence",
            table: "recommendation_runs",
            columns: new[] { "ScheduleId", "ScheduledFor" },
            unique: true,
            filter: "\"ScheduleId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_recommendation_runs_JobId",
            table: "recommendation_runs",
            column: "JobId");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        foreach (var entity in Entities)
            modelBuilder.Ignore(entity);
    }
}
