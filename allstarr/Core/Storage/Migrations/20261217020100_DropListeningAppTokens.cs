using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Listening-app tokens let other players send plays to a ListenBrainz-compatible address. The feature is removed, so
// the tokens and their encrypted secrets go. Plays already recorded through it stay in listening_events.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261217020100_DropListeningAppTokens")]
public class DropListeningAppTokens : DropShelvedIntelligence
{
    private const string Purpose = "'listening-intake-token'";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("listening_intake_tokens");
        migrationBuilder.Sql($"""
            DELETE FROM secret_versions WHERE "SecretReferenceId" IN
                (SELECT "Id" FROM secret_references WHERE "Purpose" = {Purpose});
            DELETE FROM secret_references WHERE "Purpose" = {Purpose};
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "listening_intake_tokens",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BackendInstanceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                SecretReferenceId = table.Column<Guid>(type: "TEXT", nullable: false),
                RelayExternally = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                RevokedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_listening_intake_tokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_listening_intake_token_secret",
                    column: x => x.SecretReferenceId,
                    principalTable: "secret_references",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_listening_intake_tokens_users_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_listening_intake_token_scope",
            table: "listening_intake_tokens",
            columns: new[] { "OwnerUserId", "Protocol", "BackendInstanceId", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_listening_intake_token_secret",
            table: "listening_intake_tokens",
            column: "SecretReferenceId",
            unique: true);
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Ignore("allstarr.Core.Intelligence.ListeningIntakeTokenRecord");
    }
}
