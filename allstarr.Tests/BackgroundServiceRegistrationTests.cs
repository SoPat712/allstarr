using allstarr.Models.Settings;
using allstarr.Services.Admin;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using allstarr.Services.Spotify;
using allstarr.Services.Validation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace allstarr.Tests;

public class BackgroundServiceRegistrationTests
{
    [Theory]
    [InlineData(BackendType.Subsonic)]
    [InlineData(BackendType.Jellyfin)]
    public void EveryHostedService_CanBeCreated_ForEachBackend(BackendType backendType)
    {
        using var provider = BuildServices(backendType);

        var hostedServices = provider.GetServices<IHostedService>().ToList();

        Assert.Equal(9, hostedServices.Count);
        Assert.Contains(hostedServices, service => service is StartupValidationOrchestrator);
        Assert.Contains(hostedServices, service => service is SpotifyTrackMatchingService);
        Assert.Contains(hostedServices, service => service is VersionUpgradeRebuildService);
    }

    [Fact]
    public void MappingValidation_IsOnlyRegistered_ForTheJellyfinBackend()
    {
        using var subsonic = BuildServices(BackendType.Subsonic);
        using var jellyfin = BuildServices(BackendType.Jellyfin);

        Assert.Null(subsonic.GetService<SpotifyMappingValidationService>());
        Assert.NotNull(jellyfin.GetService<SpotifyMappingValidationService>());
    }

    // Mirrors the shared registrations Program makes for both backends, plus the
    // Jellyfin proxy that only the Jellyfin backend registers.
    private static ServiceProvider BuildServices(BackendType backendType)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddOptions();
        services.Configure<RedisSettings>(options => options.Enabled = false);
        services.AddHttpClient();
        services.AddHttpContextAccessor();
        services.AddSingleton(Mock.Of<IWebHostEnvironment>());
        services.AddSingleton<RedisCacheService>();
        services.AddSingleton<AdminHelperService>();
        services.AddSingleton<SpotifyApiClient>();
        services.AddSingleton<SpotifyApiClientFactory>();
        services.AddSingleton<SpotifySessionCookieService>();

        if (backendType == BackendType.Jellyfin)
        {
            services.AddScoped<JellyfinProxyService>();
        }

        services.AddAllstarrBackgroundServices(backendType);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }
}
