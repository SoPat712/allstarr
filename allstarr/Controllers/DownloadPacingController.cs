using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Settings;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// Pacing of kept and added downloads per service, how each service account stands right now, and the accounts whose
/// downloads are stopped because they now deliver less than they are set to.
/// </summary>
[ApiController]
[Route("api/admin/downloads/pacing")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class DownloadPacingController(DownloadPacing pacing, IProviderRegistry providers, IDurableRuntimeSettings settings,
    ProviderDownloadGuards guards) : ControllerBase
{
    public sealed record PacingRuleBody(int GapSeconds, int DailyLimit);
    public sealed record ResumeBody(string ProviderId, Guid? ProviderAccountId);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken token)
    {
        if (RequireAdministrator() is { } refused) return refused;
        var saved = await pacing.RulesAsync(token);
        var services = providers.FindByCapability(ProviderCapabilityKind.Download, includeNonOperational: true)
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(item =>
            {
                var rule = DownloadPacingSettings.Effective(saved, item.Id);
                var fallback = DownloadPacingSettings.Default(item.Id);
                return new
                {
                    providerId = item.Id,
                    name = item.DisplayName,
                    gapSeconds = rule.GapSeconds,
                    dailyLimit = rule.DailyLimit,
                    isDefault = !saved.ContainsKey(item.Id),
                    defaultGapSeconds = fallback.GapSeconds,
                    defaultDailyLimit = fallback.DailyLimit
                };
            }).ToArray();
        var accounts = (await pacing.StatusAsync(token)).Select(item => new
        {
            providerId = item.ProviderId,
            providerAccountId = item.ProviderAccountId,
            lastStartAt = item.LastStartAt,
            nextStartAt = item.NextStartAt,
            waiting = item.Waiting,
            startsToday = item.StartsToday
        }).ToArray();
        var stopped = (await guards.ListAsync(token)).Select(item => new
        {
            providerId = item.ProviderId,
            providerAccountId = item.ProviderAccountId,
            reason = item.Reason,
            stoppedAt = item.StoppedAt
        }).ToArray();
        return Ok(new { services, accounts, stopped });
    }

    /// <summary>Lets a stopped account download again, for when its subscription is back without a new sign-in.</summary>
    [HttpPost("resume")]
    public async Task<IActionResult> Resume([FromBody] ResumeBody body, CancellationToken token)
    {
        if (RequireAdministrator() is { } refused) return refused;
        if (string.IsNullOrWhiteSpace(body.ProviderId)) return BadRequest(new { error = "A service id is required." });
        if (!await guards.ResumeAsync(body.ProviderId.Trim().ToLowerInvariant(), body.ProviderAccountId, token))
            return NotFound(new { error = "Downloads from this account are not stopped." });
        return await Get(token);
    }

    /// <summary>Saves one service's pacing; a body of null returns the service to its default.</summary>
    [HttpPut("{providerId}")]
    public async Task<IActionResult> Put(string providerId, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] PacingRuleBody? body, CancellationToken token)
    {
        if (RequireAdministrator() is { } refused) return refused;
        var provider = providerId.Trim().ToLowerInvariant();
        if (!providers.FindByCapability(ProviderCapabilityKind.Download, includeNonOperational: true).Any(item => item.Id == provider))
            return NotFound(new { error = "No download service has this id." });
        var rule = body == null ? null : new DownloadPacingRule(body.GapSeconds, body.DailyLimit);
        if (rule != null && !DownloadPacingSettings.Valid(provider, rule))
            return BadRequest(new
            {
                error = $"The gap is 0 to {DownloadPacingSettings.MaximumGapSeconds} seconds and the daily ceiling 0 to {DownloadPacingSettings.MaximumDailyLimit}; 0 switches either off."
            });
        var current = await settings.GetAsync(DownloadPacingSettings.SettingKey, token);
        var rules = new Dictionary<string, DownloadPacingRule>(DownloadPacingSettings.Parse(current.NormalizedValue), StringComparer.Ordinal);
        if (rule == null) rules.Remove(provider);
        else rules[provider] = rule;
        await settings.ApplyBatchAsync([new(DownloadPacingSettings.SettingKey, DownloadPacingSettings.Serialize(rules), current.Revision)],
            "admin-ui", Session()?.AllstarrUserId, token);
        // Downloads already waiting follow the new pacing instead of sleeping until the turns the old one gave them.
        await pacing.MoveUpAsync(token);
        return await Get(token);
    }

    private AdminAuthSession? Session() =>
        HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;

    private IActionResult? RequireAdministrator() => Session() switch
    {
        null => Unauthorized(new { error = "Authentication required" }),
        { IsAdministrator: false } => StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator permissions required" }),
        _ => null
    };
}
