using allstarr.Core.Providers;
using allstarr.Providers.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Providers.Monochrome;

public static class MonochromeProviderRegistration
{
    public static IServiceCollection AddMonochromeProvider(this IServiceCollection services)
    {
        services.AddHttpClient("Monochrome", client => client.Timeout = TimeSpan.FromSeconds(5))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseDefaultCredentials = false
            });
        services.TryAddSingleton(provider => new MonochromePlaybackSession(
            provider.GetRequiredService<IDbContextFactory<allstarr.Core.Storage.AllstarrDbContext>>(),
            provider.GetRequiredService<allstarr.Core.Secrets.EncryptedSecretStore>(),
            () => provider.GetService<allstarr.Core.Jobs.DurableJobQueue>(),
            provider.GetService<allstarr.Providers.Extensions.ExtensionSessionVerificationClient>(),
            () => provider.GetService<allstarr.Core.Settings.IEffectiveProviderPolicyResolver>(),
            provider.GetService<TimeProvider>(),
            provider.GetRequiredService<ILogger<MonochromePlaybackSession>>(),
            provider.GetService<allstarr.Core.Storage.DurableStorageState>(),
            provider.GetService<IProviderCheckRequests>()));
        services.TryAddSingleton<MonochromeStreamingCapabilityAdapter>(provider => new(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("Monochrome"),
            provider.GetRequiredService<ILogger<MonochromeStreamingCapabilityAdapter>>(),
            provider.GetRequiredService<MonochromePlaybackSession>()));
        services.AddSingleton<ProviderRegistration>(provider => CreateRegistration(
            provider.GetRequiredService<MonochromeStreamingCapabilityAdapter>()));
        return services;
    }

    public static ProviderRegistration CreateRegistration(MonochromeStreamingCapabilityAdapter streaming) => new(
        new ProviderDescriptor("monochrome", "Monochrome", "Account-free lossless streaming for verified recordings.",
            ProviderOrigin.BuiltIn, "1", "monochrome-v1",
            [
                new(ProviderCapabilityKind.Streaming, ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.None, "1", ["getStreamLease", "probeStream"]),
                new(ProviderCapabilityKind.Health, ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.None, "1", ["probeStreaming"])
            ],
            new ProviderPermissionDescriptor(
                [.. MonochromeStreamingCapabilityAdapter.Hosts.Select(host => new Uri("https://" + host + "/"))], cache: true),
            branding: new("monochrome"), healthProbe: true),
        [streaming, new MonochromeHealthCapabilityAdapter(streaming)]);
}
