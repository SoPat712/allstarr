using System.Diagnostics.CodeAnalysis;

namespace allstarr.Providers.Contracts;

public static class ProviderAudioSources
{
    /// <summary>Whether a provider streams or downloads songs, rather than only finding or describing them.</summary>
    public static bool DeliversAudio(this IProviderRegistry registry, [NotNullWhen(true)] string? providerId) =>
        ProviderContractValidation.IsProviderId(providerId) && registry.TryGet(providerId!, out var descriptor) &&
        descriptor!.Capabilities.Any(capability => capability.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download);
}
