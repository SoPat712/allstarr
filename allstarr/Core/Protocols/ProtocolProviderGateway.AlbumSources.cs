using allstarr.Core.Capabilities;
using allstarr.Core.Routing;

namespace allstarr.Core.Protocols;

/// <summary>A source a service album can be read from, as the listener's settings and accounts allow.</summary>
/// <param name="ProviderId">The source.</param>
/// <param name="Playable">The listener can play its songs, now or once a pause ends.</param>
/// <param name="Available">Both reading and playing from it work now: it isn't cooling down after failures.</param>
public sealed record ProtocolAlbumSource(string ProviderId, bool Playable, bool Available);

public sealed partial class ProtocolProviderGateway
{
    public async Task<IReadOnlyList<ProtocolAlbumSource>> GetAlbumSourcesAsync(ProtocolExecutionContext protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var policy = await ResolveEffectivePolicyAsync(protocol);
        var order = ResolveProviderOrder(ProviderCapabilityKind.Metadata, policy)
            .Where(provider => IsAutomaticProvider(provider, policy)).ToArray();
        if (order.Length == 0) return [];
        var reading = Standing(await router.PlanAsync<IProviderMetadataCapability>(Request(protocol, actor,
            ProviderCapabilityKind.Metadata, "protocol-album-sources", order, null, purpose: ProviderRoutePurpose.ManualSelection)));
        var playing = Standing(await router.PlanAsync<IProviderStreamingCapability>(Request(protocol, actor,
            ProviderCapabilityKind.Streaming, "protocol-album-sources", order, null, purpose: ProviderRoutePurpose.ManualSelection)));
        return order.Where(reading.ContainsKey).Select(provider => new ProtocolAlbumSource(provider, playing.ContainsKey(provider),
            reading[provider] && playing.GetValueOrDefault(provider))).ToArray();
    }

    // Whether each source is open now. One the listener may not use at all (off, no account, another listener's) isn't
    // listed; one that is only paused is, as false.
    private static Dictionary<string, bool> Standing<TCapability>(ProviderRoutePlan<TCapability> plan) where TCapability : class, IProviderCapability
    {
        var result = plan.Candidates.Select(item => NormalizeProvider(item.Provider.Id)).Distinct(StringComparer.Ordinal)
            .ToDictionary(provider => provider, _ => true, StringComparer.Ordinal);
        foreach (var rejected in plan.Decision.Candidates.Where(item => item.Status == ProviderRouteDecisionStatus.Rejected && !IsRefusal(item)))
            result.TryAdd(NormalizeProvider(rejected.ProviderId), false);
        return result;
    }

    private static bool IsRefusal(ProviderRouteCandidateDecision decision) =>
        ListenerDenials.Contains(decision.ReasonCode) ||
        decision.ReasonCode is "provider-disabled" or "manual-selection-required" or "capability-disabled" or "capability-unavailable" or
            "account-required" or "account-disabled" or "account-stale" or "quality-policy-denied" ||
        decision.ReasonCode == ProviderError.AppleDownloadSignInRequired().Code ||
        decision.ReasonCode == ProviderError.AppleDownloadGatewayUpdateRequired().Code;
}
