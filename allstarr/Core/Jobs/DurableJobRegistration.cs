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
        options.TypeConcurrencyLimits.TryAdd(allstarr.Core.Migrations.CollectionMigrationService.Type, 1);
        options.TypeConcurrencyLimits[allstarr.Core.Matching.LibraryRecordingLinkQueue.JobType] = 1;
        options.TypeConcurrencyLimits[allstarr.Core.Matching.IsrcRecordingMergeQueue.JobType] = 1;
        options.TypeConcurrencyLimits[allstarr.Core.Matching.LibraryArtistReviewJob.Type] = 1;
        options.TypeConcurrencyLimits[allstarr.Core.ClientApiV2.LibraryAlbumReviewJob.Type] = 1;
        options.TypeConcurrencyLimits[allstarr.Core.Music.LyricsRefreshService.Type] = 1;
        options.TypeConcurrencyLimits[allstarr.Core.Playlists.PlaylistLibraryAdditions.Type] = 1;
        // Wanted-song retries are background housekeeping; one listener at a time leaves room for playback work.
        options.TypeConcurrencyLimits[allstarr.Core.Wanted.WantedSongs.JobType] = 1;
        // One library scan for better copies, and one approved swap, at a time.
        options.TypeConcurrencyLimits[allstarr.Core.Matching.LibraryBetterCopies.ScanJobType] = 1;
        options.TypeConcurrencyLimits[allstarr.Core.Matching.LibraryBetterCopies.ReplaceJobType] = 1;
        // Two versions at most are fetched for replaced songs; the files themselves move one at a time.
        options.TypeConcurrencyLimits[allstarr.Core.Enrichment.SongReplacements.JobType] = 2;
        // Reading a played file for damage uses the disk or the media server playback needs too.
        options.TypeConcurrencyLimits[allstarr.Core.Music.LibraryFileCheckJobHandler.Type] = 1;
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
