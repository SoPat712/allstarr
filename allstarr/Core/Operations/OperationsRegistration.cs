namespace allstarr.Core.Operations;

public static class OperationsRegistration
{
    public static IServiceCollection AddPlatformOperations(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var readiness = configuration.GetSection(ReadinessOptions.SectionName)
                            .Get<ReadinessOptions>()
                        ?? new ReadinessOptions();
        var sidecars = configuration.GetSection(SidecarHealthOptions.SectionName)
                           .Get<SidecarHealthOptions>()
                       ?? new SidecarHealthOptions();
        sidecars.Validate();
        services.AddSingleton(readiness);
        services.AddSingleton(sidecars);
        services.AddSingleton<PlatformReadinessService>();
        services.AddSingleton<BackgroundTaskActivity>();
        services.AddSingleton<ProblemReportService>();
        services.AddSingleton<SupportBundleService>();
        services.AddHostedService<SidecarHealthMonitor>();
        services.AddNewVersionCheck();
        return services;
    }
}
