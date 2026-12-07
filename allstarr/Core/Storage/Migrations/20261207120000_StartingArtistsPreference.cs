using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// A listener may keep the artists they picked to start their mixes as a personal setting.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261207120000_StartingArtistsPreference")]
public class StartingArtistsPreference : PlaylistEntryAddedAt
{
    private const string PreviousConstraint = "\"OwnerUserId\" IS NULL OR \"Key\" IN ('Library:ExplicitFilter', 'Playback:ShowExternalLabel', 'Playback:ShowExplicitLabel', 'Playback:StartPreference', 'Providers:LyricsOrder', 'Providers:UseModes', 'Library:HeartAction', 'Library:MyLibraries')";
    internal const string CurrentConstraint = "\"OwnerUserId\" IS NULL OR \"Key\" IN ('Library:ExplicitFilter', 'Playback:ShowExternalLabel', 'Playback:ShowExplicitLabel', 'Playback:StartPreference', 'Providers:LyricsOrder', 'Providers:UseModes', 'Library:HeartAction', 'Library:MyLibraries', 'Taste:StartingArtists')";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint("CK_runtime_settings_personal_keys", "runtime_settings");
        migrationBuilder.AddCheckConstraint("CK_runtime_settings_personal_keys", "runtime_settings", CurrentConstraint);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Starting artists only seed mixes until there is history, so a downgrade drops them instead of refusing.
        migrationBuilder.Sql("""DELETE FROM runtime_settings WHERE "OwnerUserId" IS NOT NULL AND "Key" = 'Taste:StartingArtists';""");
        migrationBuilder.DropCheckConstraint("CK_runtime_settings_personal_keys", "runtime_settings");
        migrationBuilder.AddCheckConstraint("CK_runtime_settings_personal_keys", "runtime_settings", PreviousConstraint);
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Settings.RuntimeSettingRecord", entity =>
            entity.ToTable("runtime_settings", table => table.HasCheckConstraint("CK_runtime_settings_personal_keys", CurrentConstraint)));
    }
}
