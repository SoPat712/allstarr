using allstarr.Providers.Contracts;
using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public sealed partial class OnboardingController
{
    public sealed record FirstVisitRequest(string Action, string? StepId);

    /// <summary>The signed-in listener's first steps on Home. An administrator has the setup guide instead and gets none.</summary>
    [HttpGet("first-visit")]
    public Task<IActionResult> GetFirstVisit([FromServices] ProviderAccountOptions accounts, [FromServices] IProviderRegistry registry,
        [FromServices] IEffectiveProviderPolicyResolver policies, CancellationToken cancellationToken = default) =>
        FirstVisitAsync(accounts, registry, policies,
            (userId, ownAccounts) => onboarding.GetFirstVisitAsync(userId, ownAccounts, cancellationToken), cancellationToken);

    /// <summary>Skips or resets one step, or hides or shows them all. Steps are never marked done here: they tick themselves.</summary>
    [HttpPost("first-visit")]
    public Task<IActionResult> SetFirstVisit([FromBody] FirstVisitRequest request, [FromServices] ProviderAccountOptions accounts,
        [FromServices] IProviderRegistry registry, [FromServices] IEffectiveProviderPolicyResolver policies,
        CancellationToken cancellationToken = default) =>
        FirstVisitAsync(accounts, registry, policies,
            (userId, ownAccounts) => onboarding.SetFirstVisitAsync(userId, request.Action, request.StepId, ownAccounts, cancellationToken),
            cancellationToken);

    private async Task<IActionResult> FirstVisitAsync(ProviderAccountOptions accounts, IProviderRegistry registry,
        IEffectiveProviderPolicyResolver policies, Func<Guid, bool, Task<FirstVisitSnapshot>> action, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session)
            return Unauthorized(new { error = "Authentication required" });
        if (session.IsAdministrator) return Ok(FirstVisitSnapshot.None);
        if (session.AllstarrUserId is not { } userId) return StatusCode(403, new { error = "A linked backend user is required." });
        try
        {
            var ownAccounts = accounts.ListenersCanConnectOwnAccounts &&
                HasPersonalService(registry, await policies.ResolveForUserAsync(userId, cancellationToken));
            return Ok(await action(userId, ownAccounts));
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "A linked backend user is required." });
        }
        catch (OnboardingStateException exception)
        {
            return Conflict(new { error = exception.Message, code = exception.Code });
        }
    }

    // A signed extension has one connection for the household, and a service that is switched off can't be connected.
    private static bool HasPersonalService(IProviderRegistry registry, EffectiveProviderPolicySnapshot policy) =>
        registry.Providers.Any(provider => !provider.UsesSignedSession && policy.IsEnabled(provider.Id) &&
            provider.Capabilities.Any(item => item.AccountRequirement != ProviderAccountRequirement.None) &&
            ProviderAccountAudiences.Supported(registry, provider.Id).Contains(ProviderAccountScope.Personal));
}
