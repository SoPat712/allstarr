using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class MigrationModelSnapshotTests
{
    [Fact]
    public void CheckedInSnapshotMatchesTheRuntimeModel()
    {
        var options = new DbContextOptionsBuilder<AllstarrDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var context = new AllstarrDbContext(options);

        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Equal(["20261008235223_UsersBaseline", "20261009043555_VolatileProviderHealth",
            "20261010035223_ProviderAccountSettings", "20261010061013_RecordingIdentifiers",
            "20261010083000_CancelLegacyRematchJobs", "20261014145512_ConfirmPlaylistMembershipRemoval",
            "20261014162517_PreservePlaylistDestinationMode",
            "20261014170945_PublicPlaylistSources",
            "20261014174328_BackfillPlaylistRemovalConfirmations", "20261015022113_PersonalLyricsOrder",
            "20261015045010_RecordingLyricsSourceChoices", "20261015064546_SimplifyDurableJobs", "20261015072034_HouseholdKeptRecordingRoutes", "20261015083606_RecordFavoriteIntentAtAcceptance", "20261015090448_RetainKeptRecordingDisplayMetadata", "20261015165744_SupersedeDownloadArtifacts", "20261015175251_RetainFavoriteDisplayMetadata", "20261015203644_BindScrobbleDestinations", "20261015214512_VerifyUncertainLastFmDelivery", "20261015225842_AdoptLegacyMedia", "20261016012900_VerifyCopiedManagedFiles", "20261020173403_PersonalProviderUseModes", "20261021090000_AudioQualityChecks", "20261021120000_SubsonicPlayQueues", "20261021180000_ProviderUserData", "20261023010000_PersonalPlaybackStart", "20261023030000_SyntheticHealthChecks", "20261024010000_ManagedAudioCacheIdentity", "20261025020354_ScheduledBackups", "20261025040000_ProblemReports", "20261025080051_SharedProviderHearts", "20261028120000_ProblemAlerts", "20261028180000_LibraryPromotions", "20261028200000_SharedTagProfiles", "20261028210000_TasteProfiles", "20261030120000_CollectionMigration", "20261105120000_PromotionProfiles", "20261106072734_AddPromotionRequests", "20261106120000_LyricsRefresh", "20261107120000_HomeNotableActivity", "20261108060000_ListenerActivityIndex", "20261109010000_PlaylistKinds", "20261109120000_HeartActionPreference", "20261117010000_MyLibrariesPreference", "20261118030000_ListeningTrackReferenceIndex", "20261118070000_MatchReviewRevisionIndexes", "20261130010000_PlaylistEntryAddedAt", "20261207010000_WantedSongs", "20261207120000_StartingArtistsPreference", "20261207150000_DownloadPacingSlots", "20261207150100_ProviderDownloadGuards", "20261207160000_ListenerNotifications", "20261207200000_LibraryListenerMarks", "20261207210000_LibraryQuarantine", "20261208010000_ReleaseFormerHealthListeners", "20261213230000_ScheduleFailures", "20261214010000_LibraryTrackFacts", "20261214020000_StoredDocumentKindIndex", "20261214030000_ProviderIdentityHashIndex",
            "20261214040000_HouseholdUpkeepSchedules", "20261214050000_PlaylistFileUploads", "20261214070000_LibraryBetterCopies",
            "20261217020000_DropShelvedIntelligence", "20261217020100_DropListeningAppTokens",
            "20261217030000_RemoveNotificationExtras", "20261217090000_RemoveConcerts", "20261221210000_LibraryFileChecks",
            "20261224180000_LibraryFileCodes", "20261224190000_LibraryTrackLyrics", "20261224200000_NewVersionSchedule",
            "20261224210000_ExtensionGoingBack",
            "20261224220000_ExtensionAutomaticUpdates", "20261227180000_SongReplacements",
            "20261230160000_ImportedPlaylistsDropSongs", "20261230220000_RemoveSharedProviderHearts",
            "20261231000000_RemoveBetterCopies", "20261231010000_LibraryInstrumentals", "20261231020000_ProviderTrackReferenceIndex",
            "20270102000000_RecordingIdentifierIds"],
            context.Database.GetMigrations());
        var migrations = context.GetService<IMigrationsAssembly>();
        var latest = migrations.CreateMigration(migrations.Migrations.Last().Value, context.Database.ProviderName!);
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(LibraryTrackRecord))!.FindProperty("HasLyrics"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(LibraryTrackRecord))!.FindProperty("IsInstrumental"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(PromotionProfileRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(SharedTagProfileRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(TasteProfileRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(SubsonicPlayQueueRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(ProblemIncidentRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(NotificationDeliveryRecord)));
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "promotion_runs");
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "recording_lyrics_refreshes");
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(allstarr.Core.Downloads.ProviderDownloadArtifactEntity))!
            .FindProperty("QualityCheckJson"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(PlaylistSourceEntryRecord))!.FindProperty("SourceAddedAt"));
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "wanted_songs");
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "download_pacing_slots");
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "provider_download_guards");
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(ListenerNotificationRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(NotificationChannelRecord))!.FindProperty("EventsJson"));
        Assert.Null(latest.TargetModel.FindEntityType(typeof(NotificationChannelRecord))!.FindProperty("QuietHoursJson"));
        Assert.Null(latest.TargetModel.FindEntityType(typeof(ProblemAlertConfigurationRecord))!.FindProperty("TemplatesJson"));
        Assert.Null(latest.TargetModel.FindEntityType(typeof(ProblemAlertConfigurationRecord))!.FindProperty("BatchMinutes"));
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "library_listener_marks");
        Assert.Contains(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() == "library_quarantine");
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(LibraryFileCheckRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(LibraryFileCodeRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(SongReplacementRecord)));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(ExtensionPackageRecord))!.FindProperty("KeptAt"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(ExtensionPackageRecord))!.FindProperty("HeldVersion"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(ExtensionPackageRecord))!.FindProperty("HeldVersionFailed"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(ExtensionPackageRecord))!.FindProperty("UpdatesItself"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(JobScheduleRecord))!.FindProperty("ConsecutiveFailures"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(LibraryTrackRecord))!.FindProperty("Year"));
        Assert.NotNull(latest.TargetModel.FindEntityType(typeof(PlaylistFileUploadRecord)));
        Assert.DoesNotContain(latest.TargetModel.GetEntityTypes(), entity => entity.GetTableName() is
            "recommendation_runs" or "recommendation_candidates" or "recommendation_feedback" or "generated_sets" or
            "generated_set_entries" or "listening_profiles" or "listening_signals" or "listening_intake_tokens" or
            "provider_favorite_links" or "provider_favorite_link_members" or "linked_provider_favorite_states" or "provider_favorite_link_requests" or
            "library_better_copies");
    }
}
