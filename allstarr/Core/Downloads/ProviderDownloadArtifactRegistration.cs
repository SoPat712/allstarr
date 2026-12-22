namespace allstarr.Core.Downloads;

public static class ProviderDownloadArtifactRegistration
{
    public static IServiceCollection AddProviderDownloadArtifacts(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(ProviderDownloadWorkspaceOptions.SectionName).Get<ProviderDownloadWorkspaceOptions>() ?? new();
        services.AddSingleton(options);
        services.AddSingleton<IProviderDownloadArtifactStore, EfProviderDownloadArtifactStore>();
        services.AddSingleton<ProviderDownloadArtifactResolver>();
        services.AddSingleton<DownloadPacing>();
        services.AddSingleton<IDownloadPacing>(provider => provider.GetRequiredService<DownloadPacing>());
        services.AddSingleton<ProviderDownloadGuards>();
        services.AddSingleton<IProviderDownloadGuards>(provider => provider.GetRequiredService<ProviderDownloadGuards>());
        services.AddSingleton<ManagedTrackDownloadService>();
        services.AddSingleton<allstarr.Core.Playback.AudioQualityAnalyzer>();
        services.AddSingleton<allstarr.Core.Jobs.IDurableJobHandler, AudioQualityCheckJobHandler>();
        services.AddSingleton<allstarr.Core.Jobs.IDurableJobHandler, RecordingKeepJobHandler>();
        var placement = new ManagedTrackPlacementOptions();
        configuration.GetSection("FavoriteActions:Placement").Bind(placement);
        if (placement.RootId == Guid.Empty) placement.RootId = ManagedTrackPlacementOptions.DefaultRootId;
        if (string.IsNullOrWhiteSpace(placement.RootPath))
        {
            var downloadRoot = configuration["Library:DownloadPath"] ?? "./downloads";
            placement.RootPath = configuration["Library:KeptPath"] ?? Path.Combine(downloadRoot, "kept");
        }
        services.AddSingleton(placement);
        services.AddSingleton<allstarr.Core.ManagedFiles.RecordingKeptFiles>();
        services.AddSingleton<allstarr.Core.ManagedFiles.IKeptRecordingSources, allstarr.Core.ManagedFiles.KeptRecordingSources>();
        services.AddSingleton<allstarr.Core.Jobs.IDurableJobHandler,
            allstarr.Core.ManagedFiles.KeptRecordingCleanupJobHandler>();
        return services;
    }
}
