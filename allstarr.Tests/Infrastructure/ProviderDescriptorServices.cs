using allstarr.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

internal static class ProviderDescriptorServices
{
    /// <summary>Adds a service that only has a description, without any working part.</summary>
    public static IServiceCollection AddProviderDescriptor(this IServiceCollection services, ProviderDescriptor descriptor) =>
        services.AddSingleton(new ProviderRegistration(descriptor));
}
