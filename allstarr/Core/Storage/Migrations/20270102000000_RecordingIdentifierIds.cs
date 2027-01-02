using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// RecordingIdentifiers made these ids with SQLite's hex(), in small letters. EF Core looks an id up in capitals, so the rows
// could be read but never changed, and two recordings with such a row could not be joined.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20270102000000_RecordingIdentifierIds")]
public class RecordingIdentifierIds : ProviderTrackReferenceIndex
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""UPDATE "recording_identifiers" SET "Id" = upper("Id") WHERE "Id" <> upper("Id");""");

    protected override void Down(MigrationBuilder migrationBuilder) { }
}
