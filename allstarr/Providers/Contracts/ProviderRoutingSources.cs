using allstarr.Core.Providers;
using allstarr.Core.Health;
using allstarr.Core.Identity;
using allstarr.Core.Operations;

namespace allstarr.Providers.Contracts;

public sealed class DurableProviderRouteAccountResolver(
    ProviderAccountResolver resolver,
    IProviderRouteHealthSource health,
    IProviderRegistry? registry = null,
    IProviderCheckSessions? sessions = null) : IProviderRouteAccountResolver
{
    public async Task<ProviderRouteAccountResolution?> ResolveAsync(
        ProviderRouteAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Actor.Kind == ProviderActorKind.PublicRead)
            throw new UnauthorizedAccessException("Public reads cannot resolve provider accounts.");
        var userId = request.Actor.EffectiveUserId;
        if (!userId.HasValue)
        {
            return null;
        }

        var backend = request.Actor.BackendPrincipal;
        var principal = new AllstarrPrincipal(
            userId.Value,
            backend?.BackendType ?? "system-job",
            backend?.BackendInstanceId ?? "durable-job",
            backend?.PrincipalId ?? request.Actor.DurableJobId?.ToString("N") ?? "system",
            "Provider route actor",
            request.Actor.Kind == ProviderActorKind.Administrator);
        IReadOnlyList<ResolvedProviderAccount> candidates;
        try
        {
            candidates = await resolver.ResolveCandidatesAsync(
                new ProviderAccountResolutionRequest(
                    principal,
                    request.ProviderId,
                    CapabilityName(request.Capability),
                    request.RequestedAccountId,
                    request.AllowedScopes,
                    request.AllowSharedAccount,
                    request.AllowManagedDiagnosticAccount),
                cancellationToken);
        }
        catch (UnauthorizedAccessException) when (request.ProviderId == ProviderIds.AppleMusicKit && request.RequestedAccountId.HasValue)
        {
            if (await resolver.HasOtherPersonalAccountAsync(userId.Value, request.ProviderId, cancellationToken, request.RequestedAccountId))
                throw new ProviderAccountAudienceDeniedException();
            throw;
        }
        if (registry?.TryGet(request.ProviderId, out var descriptor) == true && descriptor!.UsesSignedSession)
        {
            var signedIn = new List<ResolvedProviderAccount>();
            foreach (var candidate in candidates)
                if (sessions != null && await sessions.IsSignedInAsync(request.ProviderId, candidate.Account.Id, cancellationToken))
                    signedIn.Add(candidate);
            if (signedIn.Count > 0 || !request.EvenSignedOut) candidates = signedIn;
        }
        // A sign-in the service refused answers nothing until somebody renews it, so one that still works takes over.
        // Playlists stay with the listener's own account: another sign-in would show somebody else's.
        if (!request.RequestedAccountId.HasValue && candidates.Count > 0 && request.Capability is ProviderCapabilityKind.Lyrics or
            ProviderCapabilityKind.Metadata or ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download)
        {
            var working = candidates.Where(candidate =>
                health.Get(request.ProviderId, candidate.Account.Id, request.Capability).RefusedRevision != candidate.Account.Revision).ToArray();
            if (working.Length > 0) candidates = working;
            else if (request.Capability == ProviderCapabilityKind.Lyrics && AsksWithoutAccount(request.ProviderId)) return null;
        }
        var preferredScope = candidates.FirstOrDefault()?.Account.Scope;
        var resolved = request.RequestedAccountId.HasValue
            ? candidates.FirstOrDefault()
            : candidates.Where(candidate => candidate.Account.Scope == preferredScope).FirstOrDefault(candidate =>
            {
                var current = health.Get(request.ProviderId, candidate.Account.Id, request.Capability);
                return current.AccountRevision.HasValue && current.AccountRevision != candidate.Account.Revision ||
                    !current.CircuitOpen && current.State is
                    ProviderRouteHealthState.Healthy or ProviderRouteHealthState.Unknown;
            }) ?? candidates.FirstOrDefault();
        if (resolved == null)
        {
            if (request.ProviderId == ProviderIds.AppleMusicKit &&
                await resolver.HasOtherPersonalAccountAsync(userId.Value, request.ProviderId, cancellationToken))
                throw new ProviderAccountAudienceDeniedException();
            return null;
        }

        var account = resolved.Account;
        return new ProviderRouteAccountResolution(
            new ProviderAccountContext(
                account.Id,
                account.ProviderId,
                account.Scope,
                account.Revision,
                account.Enabled,
                account.OwnerUserId,
                resolved.Reason.Replace('_', '-'),
                account.SecretReferenceId),
            account.Revision);
    }

    private bool AsksWithoutAccount(string providerId) =>
        registry?.TryGet(providerId, out var descriptor) == true && descriptor!.Capabilities.Any(item =>
            item.Capability == ProviderCapabilityKind.Lyrics && item.AccountRequirement == ProviderAccountRequirement.Optional);

    private static string CapabilityName(ProviderCapabilityKind capability) =>
        capability.ToString().ToLowerInvariant();
}

public sealed class RuntimeProviderRouteHealthSource(ProviderRuntimeHealth health) : IProviderRouteHealthSource
{
    public ProviderRouteHealthSnapshot Get(string providerId, Guid? providerAccountId, ProviderCapabilityKind capability) =>
        health.GetRouteStatus(providerId, providerAccountId, capability);
}

public sealed class DurableProviderRouteSidecarSource(
    ProviderRuntimeHealth sidecars) : IProviderRouteSidecarSource
{
    public bool IsReady(string dependencyId) =>
        sidecars.TryGet(dependencyId, out var status) &&
        status.State == SidecarRuntimeState.Ready;
}
