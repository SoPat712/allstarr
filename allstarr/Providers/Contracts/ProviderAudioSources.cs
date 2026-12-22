using System.Diagnostics.CodeAnalysis;

namespace allstarr.Core.Capabilities;

public static class ProviderAudioSources
{
    /// <summary>
    /// Whether a registered provider can deliver a song's audio: it streams or downloads songs. A service that only finds
    /// or describes songs (ListenBrainz, Last.fm, MusicBrainz) never can, so a listener is never told a song plays from one.
    /// </summary>
    public static bool DeliversAudio(this IProviderRegistry registry, [NotNullWhen(true)] string? providerId) =>
        ProviderContractValidation.IsProviderId(providerId) && registry.TryGet(providerId!, out var descriptor) &&
        descriptor!.Capabilities.Any(capability => capability.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download);
}
