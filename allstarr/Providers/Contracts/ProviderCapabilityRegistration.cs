using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Providers.Contracts;

public static class ProviderCapabilityRegistration
{
    public static IServiceCollection AddProviderCapabilities(this IServiceCollection services)
    {
        services.TryAddSingleton<ProviderRegistry>();
        services.TryAddSingleton<IProviderRegistry>(provider =>
            provider.GetRequiredService<ProviderRegistry>());
        services.TryAddSingleton<IDynamicProviderRegistry>(provider =>
            provider.GetRequiredService<ProviderRegistry>());
        services.TryAddSingleton<IProviderRouteAccountResolver, DurableProviderRouteAccountResolver>();
        services.TryAddSingleton<IProviderRouteHealthSource, RuntimeProviderRouteHealthSource>();
        services.TryAddSingleton<IProviderRouteSidecarSource, DurableProviderRouteSidecarSource>();
        services.TryAddSingleton<IProviderRouter, ProviderRouter>();
        return services;
    }
}
