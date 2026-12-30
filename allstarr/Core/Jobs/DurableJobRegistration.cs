using allstarr.Core.ClientApiV2;
using allstarr.Core.Enrichment;
using allstarr.Core.Matching;
using allstarr.Core.Migrations;
using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Wanted;

namespace allstarr.Core.Jobs;

public static class DurableJobRegistration
{
    public static IServiceCollection AddDurableJobs(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var options = configuration.GetSection(DurableJobOptions.SectionName)
                          .Get<DurableJobOptions>()
                      ?? new DurableJobOptions();
        options.TypeConcurrencyLimits.TryAdd(CollectionMigrationService.Type, 1);
        options.TypeConcurrencyLimits[LibraryRecordingLinkQueue.JobType] = 1;
        options.TypeConcurrencyLimits[IsrcRecordingMergeQueue.JobType] = 1;
        options.TypeConcurrencyLimits[LibraryArtistReviewJob.Type] = 1;
        options.TypeConcurrencyLimits[LibraryAlbumReviewJob.Type] = 1;
        options.TypeConcurrencyLimits[LyricsRefreshService.Type] = 1;
        options.TypeConcurrencyLimits[PlaylistLibraryAdditions.Type] = 1;
        // Wanted-song retries are background housekeeping; one listener at a time leaves room for playback work.
        options.TypeConcurrencyLimits[WantedSongs.JobType] = 1;
        // One library scan for better copies, and one approved swap, at a time.
        options.TypeConcurrencyLimits[LibraryBetterCopies.ScanJobType] = 1;
        options.TypeConcurrencyLimits[LibraryBetterCopies.ReplaceJobType] = 1;
        // Two versions at most are fetched for replaced songs; the files themselves move one at a time.
        options.TypeConcurrencyLimits[SongReplacements.JobType] = 2;
        // Reading a played file for damage uses the disk or the media server playback needs too.
        options.TypeConcurrencyLimits[LibraryFileCheckJobHandler.Type] = 1;
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton<JobPayloadPolicy>();
        services.AddSingleton<DurableJobContextAuthorizer>();
        services.AddSingleton<DurableJobQueue>();
        services.AddSingleton<UpkeepSchedules>();
        services.AddSingleton<DurableScheduleEngine>();
        services.AddSingleton<SidecarJobGate>();
        services.AddHostedService<DurableJobWorker>();
        services.AddHostedService<DurableScheduleWorker>();
        return services;
    }
}
