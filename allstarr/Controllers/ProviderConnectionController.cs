using allstarr.Core.Operations;
using allstarr.Core.Providers;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class ProviderConnectionController(ILogger<ProviderConnectionController> logger) : ControllerBase
{
    private readonly ILogger<ProviderConnectionController> _logger = logger;
    private AdminAuthSession? GetAdminSession() =>
        HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value)
            ? value as AdminAuthSession
            : null;

    private IActionResult? RequireAdministratorForSensitiveOperation(string operationName)
    {
        if (HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var sessionObj) &&
            sessionObj is AdminAuthSession session &&
            session.IsAdministrator)
        {
            return null;
        }

        _logger.LogWarning("Blocked sensitive admin operation '{Operation}' due to missing administrator session", operationName);
        return StatusCode(StatusCodes.Status403Forbidden, new
        {
            error = "Administrator permissions required",
            message = "This operation is restricted to Jellyfin administrators."
        });
    }

    [HttpGet("providers/status")]
    public async Task<IActionResult> GetProvidersStatus(CancellationToken cancellationToken = default)
    {
        var adminCheck = RequireAdministratorForSensitiveOperation("get providers status");
        if (adminCheck != null)
        {
            return adminCheck;
        }

        var statusManager = HttpContext.RequestServices.GetRequiredService<ProviderStatusManager>();
        var contextFactory = HttpContext.RequestServices
            .GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await context.ProviderAccounts.AsNoTracking()
            .OrderBy(item => item.ProviderId)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);

        accounts = accounts.Where(item => !ProviderAccountSettings.IsRemoved(item)).ToList();
        var policyResolver = HttpContext.RequestServices.GetService<IEffectiveProviderPolicyResolver>();
        var policy = policyResolver == null ? null : await policyResolver.ResolveAsync(cancellationToken);
        var results = new List<object>();
        foreach (var status in statusManager.GetAllAccountFreeStatuses().Concat(statusManager.GetAppleDownloadEndpointStatuses())
            .Where(item => !accounts.Any(account => account.ProviderId.Equals(item.Provider, StringComparison.OrdinalIgnoreCase))))
        {
            var runtimeEvidence = policy?.IsAutomatic(status.Provider) != false
                ? statusManager.GetCurrentRuntimeEvidence(
                    ProviderRuntimeStatusKey.CreateAccountFree(status.Provider, status.Capability), null, status)
                : ProviderRuntimeEvidenceSnapshot.Empty;
            results.Add(new
            {
                provider = status.Provider,
                providerAccountId = (Guid?)null,
                providerAccountName = (string?)null,
                capability = status.Capability,
                accountScope = "public",
                supported = status.IsSupported,
                enabled = status.IsEnabled,
                configuration = status.Configuration == ProviderConfigurationState.NeedsConfiguration ? "needs_configuration" : "not_required",
                health = status.Health.ToString().ToLowerInvariant(),
                ready = status.IsReady,
                canAttempt = status.CanAttempt,
                testedAt = status.TestedAt,
                checkedAt = status.TestedAt,
                reasonCode = status.ReasonCode,
                verificationMeasurementId = status.VerificationMeasurementId,
                verificationMethod = status.VerificationMethod,
                automaticRetryAt = runtimeEvidence.AutomaticRetryAt,
                automaticPausedAt = runtimeEvidence.AutomaticPausedAt,
                failureCount = runtimeEvidence.FailureCount,
                automaticPauseReasonCode = runtimeEvidence.AutomaticPauseReasonCode,
                retryAt = status.RetryAt,
                canTest = statusManager.CanTestCapability(status.Provider, status.Capability)
            });
        }
        var overviews = HttpContext.RequestServices.GetService<ProviderAccountOverviewReader>();
        var leftovers = overviews == null
            ? new Dictionary<Guid, string>()
            : await overviews.ReadLeftoversAsync(accounts, cancellationToken);
        foreach (var account in accounts)
        {
            var signIn = statusManager.GetAccountSignInStatus(account.ProviderId, account.Id, account.Revision);
            var session = overviews == null ? null : await overviews.ReadSessionAsync(account, cancellationToken);
            IReadOnlyDictionary<string, string> accountSecrets =
                new Dictionary<string, string>(StringComparer.Ordinal);
            if (account.SecretReferenceId.HasValue)
            {
                try
                {
                    accountSecrets = await ReadProviderAccountSecretsAsync(account, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        "Managed provider account status configuration could not be opened ({ExceptionType})",
                        ex.GetType().Name);
                }
            }

            var accountStatuses = statusManager.GetAllManagedStatuses(
                account.ProviderId,
                account.Id,
                accountSecrets, account.Revision);
            var overview = ProviderAccountSummary.Summarize(account.Enabled, accountStatuses, session,
                overviews?.UsesSignedSession(account.ProviderId) == true, leftovers.GetValueOrDefault(account.Id));
            // A "sign in" result from before the latest sign-in is not the current state; the check queued by that
            // sign-in replaces it.
            var signInExpired = signIn.SignInExpired && !(session is { State: ProviderAccountSession.SignedIn, RenewedAt: { } renewedAt } &&
                signIn.SignInCheckedAt < renewedAt);
            foreach (var stored in accountStatuses)
            {
                var status = ProviderAccountSummary.ForDisplay(stored, session);
                var runtimeEvidence = account.Enabled && policy?.IsAutomatic(status.Provider) != false
                    ? statusManager.GetCurrentRuntimeEvidence(
                        ProviderRuntimeStatusKey.CreateManaged(status.Provider, status.Capability, account.Id),
                        account.Revision, status)
                    : ProviderRuntimeEvidenceSnapshot.Empty;
                results.Add(new
                {
                    provider = status.Provider,
                    providerAccountId = account.Id,
                    providerAccountName = account.DisplayName,
                    capability = status.Capability,
                    accountScope = account.Scope.ToString().ToLowerInvariant(),
                    supported = status.IsSupported,
                    enabled = account.Enabled && status.IsEnabled,
                    configuration = status.Configuration switch
                    {
                        ProviderConfigurationState.NotRequired => "not_required",
                        ProviderConfigurationState.Configured => "configured",
                        _ => "needs_configuration"
                    },
                    health = status.Health.ToString().ToLowerInvariant(),
                    ready = account.Enabled && status.IsReady,
                    canAttempt = account.Enabled && status.CanAttempt,
                    testedAt = status.TestedAt,
                    checkedAt = status.TestedAt,
                    stale = ProviderAccountSummary.PredatesSignIn(stored, session),
                    sessionRenewedAt = session?.RenewedAt,
                    signInExpired,
                    signInCheckedAt = signIn.SignInCheckedAt,
                    accountSummary = overview.Summary,
                    accountLeftover = overview.Leftover,
                    reasonCode = account.Enabled ? status.ReasonCode : "account_disabled",
                    verificationMeasurementId = status.VerificationMeasurementId,
                    verificationMethod = status.VerificationMethod,
                    automaticRetryAt = runtimeEvidence.AutomaticRetryAt,
                    automaticPausedAt = runtimeEvidence.AutomaticPausedAt,
                    failureCount = runtimeEvidence.FailureCount,
                    automaticPauseReasonCode = runtimeEvidence.AutomaticPauseReasonCode,
                    retryAt = account.Enabled ? status.RetryAt : null,
                    canTest = statusManager.CanTestCapability(status.Provider, status.Capability)
                });
            }
        }

        return Ok(results);
    }

    [HttpGet("providers/scores")]
    public async Task<IActionResult> GetProviderScores(CancellationToken cancellationToken)
    {
        var adminCheck = RequireAdministratorForSensitiveOperation("get provider scores");
        if (adminCheck != null) return adminCheck;
        var policies = HttpContext.RequestServices.GetRequiredService<IEffectiveProviderPolicyResolver>();
        var policy = GetAdminSession()?.AllstarrUserId is { } userId
            ? await policies.ResolveForUserAsync(userId, cancellationToken)
            : await policies.ResolveAsync(cancellationToken);
        return Ok(new
        {
            providers = await HttpContext.RequestServices.GetRequiredService<ProviderScoreService>().ReadAsync(policy.AudioQuality, cancellationToken),
            qualityTarget = policy.AudioQuality
        });
    }

    [HttpGet("providers/{providerId}/health-history")]
    public async Task<IActionResult> GetProviderHealthHistory(
        string providerId,
        [FromQuery] int limit = 24,
        CancellationToken cancellationToken = default)
    {
        var adminCheck = RequireAdministratorForSensitiveOperation("get provider health history");
        if (adminCheck != null)
        {
            return adminCheck;
        }

        if (string.IsNullOrWhiteSpace(providerId))
        {
            return BadRequest(new { error = "A canonical provider is required." });
        }

        var normalizedProvider = ProviderRuntimeStatusKey.CreateAccountFree(providerId, ProviderCapabilities.Metadata).Provider;
        if (!string.Equals(providerId.Trim(), normalizedProvider, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "A canonical provider is required." });
        }

        if (allstarr.Core.Settings.RetiredProviderSettings.IsRetired(normalizedProvider))
        {
            return NotFound();
        }

        var effectiveLimit = Math.Clamp(limit, 1, 24);
        var statusManager = HttpContext.RequestServices.GetRequiredService<ProviderStatusManager>();
        if (!statusManager.IsKnownProvider(normalizedProvider) &&
            !CurrentProviderSupportCatalog.All.Any(provider => provider.Id == normalizedProvider))
        {
            return NotFound();
        }

        var contextFactory = HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await context.ProviderAccounts.AsNoTracking().ToListAsync(cancellationToken);
        accounts = accounts.Where(account =>
                !ProviderAccountSettings.IsRemoved(account) &&
                ProviderRuntimeStatusKey.CreateAccountFree(account.ProviderId, ProviderCapabilities.Metadata).Provider == normalizedProvider)
            .ToList();

        var targets = new List<ProviderCheckHistoryTarget>();
        foreach (var status in statusManager.GetAllAccountFreeStatuses()
                     .Where(status => status.Provider == normalizedProvider && status.IsSupported))
        {
            targets.Add(new(
                ProviderRuntimeStatusKey.CreateAccountFree(status.Provider, status.Capability),
                null,
                "Public",
                "public"));
        }

        foreach (var account in accounts)
        {
            foreach (var status in statusManager.GetAllManagedStatuses(
                         normalizedProvider,
                         account.Id,
                         new Dictionary<string, string>(StringComparer.Ordinal),
                         account.Revision).Where(status => status.IsSupported))
            {
                targets.Add(new(
                    ProviderRuntimeStatusKey.CreateManaged(status.Provider, status.Capability, account.Id),
                    account.Revision,
                    string.IsNullOrWhiteSpace(account.DisplayName) ? "Unnamed account" : account.DisplayName,
                    account.Scope == ProviderAccountScope.Personal ? "personal" : "shared"));
            }
        }

        var history = HttpContext.RequestServices.GetRequiredService<ProviderCheckHistory>();
        var stored = await history.ReadRecentAsync(targets, effectiveLimit, cancellationToken);
        var rows = stored.Concat(targets.SelectMany(target => statusManager.RecentAttempts(target.Key, target.Revision)
                .Select(result => new ProviderCheckHistoryItem(result, target.AccountLabel, target.AccountScope, result.Status.TestedAt!.Value))))
            .OrderByDescending(row => row.Result.Status.TestedAt).Take(effectiveLimit);
        var capturedAt = DateTimeOffset.UtcNow;
        var checks = rows.Select(row => new
        {
            capability = row.Result.Key.Capability,
            accountLabel = row.AccountLabel,
            accountScope = row.AccountScope,
            testedAt = row.Result.Status.TestedAt!.Value.ToUniversalTime(),
            outcome = HistoryOutcome(row.Result.Status),
            reasonCode = ProviderCheckHistory.SafeReasonCode(row.Result.Status.ReasonCode),
            latencyMs = HistoryLatency(row.Result.Status)
        }).ToArray();

        return Ok(new
        {
            provider = normalizedProvider,
            capturedAt,
            checks,
            counts = new
            {
                passed = checks.Count(item => item.outcome == "passed"),
                failed = checks.Count(item => item.outcome == "failed"),
                neutral = checks.Count(item => item.outcome == "neutral")
            }
        });
    }

    [HttpPost("providers/{providerId}/resume/{capability}")]
    public async Task<IActionResult> ResumeProvider(string providerId, string capability,
        [FromQuery] Guid? accountId = null, CancellationToken cancellationToken = default)
    {
        var adminCheck = RequireAdministratorForSensitiveOperation("resume provider automatic use");
        if (adminCheck != null) return adminCheck;
        var statuses = HttpContext.RequestServices.GetRequiredService<ProviderStatusManager>();
        if (!statuses.IsKnownProvider(providerId)) return NotFound();
        if (accountId == Guid.Empty) return BadRequest(new { error = "Choose a source account." });
        var key = accountId.HasValue
            ? ProviderRuntimeStatusKey.CreateManaged(providerId, capability, accountId.Value)
            : ProviderRuntimeStatusKey.CreateAccountFree(providerId, capability);
        var policies = HttpContext.RequestServices.GetService<IEffectiveProviderPolicyResolver>();
        if (policies != null && !(await policies.ResolveAsync(cancellationToken)).IsAutomatic(key.Provider))
            return Conflict(new { error = "Choose automatic source use before resuming." });
        long? revision = null;
        if (accountId.HasValue)
        {
            await using var db = await HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AllstarrDbContext>>()
                .CreateDbContextAsync(cancellationToken);
            var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == accountId, cancellationToken);
            if (account == null || ProviderAccountSettings.IsRemoved(account) || !account.Enabled ||
                !account.ProviderId.Equals(key.Provider, StringComparison.OrdinalIgnoreCase)) return NotFound();
            revision = account.Revision;
            if (!statuses.GetAllManagedStatuses(key.Provider, account.Id, new Dictionary<string, string>(), revision)
                .Any(status => status.Capability == key.Capability && status.IsSupported)) return BadRequest(new { error = "Unsupported source capability." });
        }
        else if (!statuses.GetAllAccountFreeStatuses().Any(status =>
            status.Provider == key.Provider && status.Capability == key.Capability && status.IsSupported)) return BadRequest(new { error = "Unsupported source capability." });
        statuses.ResumeAutomaticUse(key, revision);
        return Ok(new { provider = key.Provider, capability = key.Capability, providerAccountId = accountId, resumed = true });
    }

    private static string HistoryOutcome(ProviderRuntimeStatus status) =>
        !status.HasCheckResult ? "neutral" :
        status.Health == ProviderHealthState.Healthy ? "passed" : "failed";

    private static long? HistoryLatency(ProviderRuntimeStatus status) =>
        status.HasCheckResult && status.LatencyMilliseconds is >= 0 ? status.LatencyMilliseconds : null;

    [HttpPost("providers/test/{provider}")]
    [HttpPost("providers/test/{provider}/{capability}")]
    public async Task<IActionResult> TestProvider(
        string provider,
        string? capability = null,
        [FromQuery] Guid? accountId = null)
    {
        var adminCheck = RequireAdministratorForSensitiveOperation("test provider connection");
        if (adminCheck != null)
        {
            return adminCheck;
        }

        var statusManager = HttpContext.RequestServices.GetRequiredService<ProviderStatusManager>();
        var normalizedProvider = provider.Trim().ToLowerInvariant();
        capability = capability?.Trim().ToLowerInvariant();
        if (!accountId.HasValue || accountId == Guid.Empty)
        {
            if (string.IsNullOrWhiteSpace(capability))
            {
                return BadRequest(new
                {
                    success = false,
                    error = "Select a capability to test"
                });
            }

            if (!statusManager.CanTestCapability(normalizedProvider, capability))
            {
                return Ok(new
                {
                    success = false,
                    provider = normalizedProvider,
                    capability,
                    health = "unknown",
                    reasonCode = "probe_not_available"
                });
            }

            if (!statusManager.CanTestAccountFreeCapability(normalizedProvider, capability))
            {
                return BadRequest(new { success = false, error = "Select a provider account for this capability" });
            }

            if (capability == ProviderCapabilities.Streaming)
            {
                var media = await MeasureMediaAsync(null, normalizedProvider);
                return media == null
                    ? Conflict(new { error = "A verified administrator identity is required." })
                    : MediaTestResult(null, capability, media, []);
            }

            var accountFreeTimer = System.Diagnostics.Stopwatch.StartNew();
            var testedAccountFree = await statusManager.TestAccountFreeProviderCapabilityAsync(
                normalizedProvider,
                capability,
                HttpContext.RequestAborted);
            accountFreeTimer.Stop();
            var accountFreeLatencyMs = accountFreeTimer.ElapsedMilliseconds;
            return Ok(new
            {
                success = testedAccountFree.Health == allstarr.Core.Providers.ProviderHealthState.Healthy,
                provider = testedAccountFree.Provider,
                capability = testedAccountFree.Capability,
                health = testedAccountFree.Health.ToString().ToLowerInvariant(),
                latencyMs = accountFreeLatencyMs,
                bars = ConnectivityQuality.Bars(accountFreeLatencyMs, testedAccountFree.Health == allstarr.Core.Providers.ProviderHealthState.Healthy, ConnectivityMetric.ApiLatency),
                metric = "api-latency",
                testedAt = testedAccountFree.TestedAt,
                reasonCode = testedAccountFree.ReasonCode,
                retryAt = testedAccountFree.RetryAt
            });
        }

        var contextFactory = HttpContext.RequestServices
            .GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync(HttpContext.RequestAborted);
        var account = await context.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == accountId.Value,
            HttpContext.RequestAborted);
        if (account == null ||
            !account.ProviderId.Equals(normalizedProvider, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { success = false, error = "Managed provider account not found" });
        }

        IReadOnlyDictionary<string, string> accountSecrets;
        try
        {
            accountSecrets = await ReadProviderAccountSecretsAsync(account, HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                "Managed provider account probe configuration could not be opened ({ExceptionType})",
                ex.GetType().Name);
            return BadRequest(new
            {
                success = false,
                error = "The managed provider account credential is missing or invalid"
            });
        }

        if (capability == ProviderCapabilities.Streaming)
        {
            if (!statusManager.GetManagedStatus(normalizedProvider, capability, account.Id, accountSecrets, account.Revision).IsSupported)
                return BadRequest(new { success = false, provider = normalizedProvider, capability, error = "Unsupported provider capability" });
            var media = await MeasureMediaAsync(account);
            return media == null
                ? Conflict(new { error = "A verified administrator identity is required." })
                : MediaTestResult(account, capability, media, []);
        }

        if (string.IsNullOrWhiteSpace(capability))
        {
            var connectionTimer = System.Diagnostics.Stopwatch.StartNew();
            var connection = await statusManager.TestManagedProviderConnectionDetailsAsync(
                normalizedProvider,
                account.Id,
                accountSecrets,
                HttpContext.RequestAborted, account.Revision);
            var healthy = connection.Healthy;
            string? signInReason = null;
            // Checks that work without the account (such as Deezer catalog search) say nothing about its sign-in.
            if (healthy && !connection.SignInProven && connection.Statuses.Any(item => item.IsSupported &&
                    statusManager.CanProveAccountAuthentication(
                        ProviderRuntimeStatusKey.CreateManaged(normalizedProvider, item.Capability, account.Id))))
            {
                healthy = false;
                signInReason = allstarr.Core.Configuration.LegacyAccountVerifier.Classify(connection).Detail;
            }
            await RecordAccountChecksAsync(account, statusManager.GetAllManagedStatuses(
                normalizedProvider, account.Id, accountSecrets, account.Revision));
            connectionTimer.Stop();
            var connectionLatencyMs = connectionTimer.ElapsedMilliseconds;
            var failedCapabilities = statusManager.GetAllManagedStatuses(
                    normalizedProvider,
                    account.Id,
                    accountSecrets, account.Revision)
                .Where(item => item.Health == allstarr.Core.Providers.ProviderHealthState.Degraded)
                .Select(item => new FailedCapability(item.Capability, item.ReasonCode))
                .ToArray();
            // This is the quick check behind Test and Check now: every capability once, side by side. Timing a real
            // play stays with the streaming check and "Measure start time", which take far longer.
            return Ok(new
            {
                success = true,
                provider = normalizedProvider,
                providerAccountId = account.Id,
                healthy,
                latencyMs = connectionLatencyMs,
                bars = ConnectivityQuality.Bars(connectionLatencyMs, healthy, ConnectivityMetric.ApiLatency),
                metric = "api-latency",
                // A connection Allstarr doesn't use is not checked at all; say so instead of "isn't working".
                reasonCode = failedCapabilities.FirstOrDefault()?.ReasonCode ?? signInReason ??
                    (connection.Statuses.Any(item => item.ReasonCode == ProviderCheckSignIn.ConnectionNotUsed)
                        ? ProviderCheckSignIn.ConnectionNotUsed : null),
                failedCapabilities,
                capabilities = connection.Statuses.Where(item => item.IsSupported).Select(item => new
                {
                    capability = item.Capability,
                    health = item.Health.ToString().ToLowerInvariant(),
                    reasonCode = item.ReasonCode,
                    checkedAt = item.TestedAt,
                    latencyMs = item.LatencyMilliseconds,
                    retryAt = item.RetryAt
                })
            });
        }

        var current = statusManager.GetManagedStatus(
            normalizedProvider,
            capability,
            account.Id,
            accountSecrets, account.Revision);
        if (!current.IsSupported)
        {
            return BadRequest(new
            {
                success = false,
                provider = normalizedProvider,
                capability,
                error = "Unsupported provider capability"
            });
        }

        var capabilityTimer = System.Diagnostics.Stopwatch.StartNew();
        var tested = await statusManager.TestManagedProviderCapabilityAsync(
            normalizedProvider,
            capability,
            account.Id,
            accountSecrets,
            HttpContext.RequestAborted, account.Revision);
        await RecordAccountChecksAsync(account, [tested]);
        capabilityTimer.Stop();
        var capabilityLatencyMs = capabilityTimer.ElapsedMilliseconds;
        return Ok(new
        {
            success = tested.Health == allstarr.Core.Providers.ProviderHealthState.Healthy,
            provider = tested.Provider,
            providerAccountId = account.Id,
            capability = tested.Capability,
            health = tested.Health.ToString().ToLowerInvariant(),
            latencyMs = capabilityLatencyMs,
            bars = ConnectivityQuality.Bars(capabilityLatencyMs, tested.Health == allstarr.Core.Providers.ProviderHealthState.Healthy, ConnectivityMetric.ApiLatency),
            metric = "api-latency",
            testedAt = tested.TestedAt,
            reasonCode = tested.ReasonCode,
            retryAt = tested.RetryAt
        });
    }

    private sealed record FailedCapability(string Capability, string? ReasonCode);

    private async Task RecordAccountChecksAsync(ProviderAccountRecord account, IEnumerable<ProviderRuntimeStatus> statuses)
    {
        if (HttpContext.RequestServices.GetService<ProviderCheckHistory>() is not { } history) return;
        var manager = HttpContext.RequestServices.GetRequiredService<ProviderStatusManager>();
        foreach (var status in statuses.Where(item => item.TestedAt.HasValue))
        {
            var key = ProviderRuntimeStatusKey.CreateManaged(account.ProviderId, status.Capability, account.Id);
            var recorded = manager.RestoreCheckResult(key, account.Revision, status);
            await history.RecordAsync(new(key, account.Revision, recorded), HttpContext.TraceIdentifier, HttpContext.RequestAborted);
        }
    }

    private async Task<ProviderCtsDiagnosticResult?> MeasureMediaAsync(ProviderAccountRecord? account, string? providerId = null)
    {
        var session = GetAdminSession();
        if (session?.AllstarrUserId is not { } userId) return null;
        var token = HttpContext.RequestAborted;
        await using var db = await HttpContext.RequestServices
            .GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync(token);
        var identity = await db.Users.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == userId && item.Enabled && item.IsAdmin &&
            item.BackendType == session.BackendType.ToLowerInvariant() &&
            item.BackendInstanceId == session.BackendInstanceId && item.BackendPrincipalId == session.UserId, token);
        if (identity == null) return null;
        var actor = new ProviderActorContext(ProviderActorKind.Administrator, userId,
            new ProviderBackendPrincipal(identity.BackendType, identity.BackendInstanceId, identity.BackendPrincipalId));
        var policy = await HttpContext.RequestServices.GetRequiredService<IEffectiveProviderPolicyResolver>()
            .ResolveForUserAsync(userId, token);
        return await HttpContext.RequestServices.GetRequiredService<ProviderCtsDiagnosticRunner>().MeasureAsync(
            actor, account?.ProviderId ?? providerId!, account?.Id, AudioQualityPolicy.RequestedQuality(policy.AudioQuality),
            HttpContext.TraceIdentifier.Length <= 100 ? HttpContext.TraceIdentifier : HttpContext.TraceIdentifier[..100],
            cancellationToken: token);
    }

    private IActionResult MediaTestResult(ProviderAccountRecord? account, string? capability,
        ProviderCtsDiagnosticResult result, IReadOnlyList<FailedCapability> failedCapabilities)
    {
        if (result.RetryAfterSeconds.HasValue) Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
        return Ok(new
        {
            success = result.Succeeded,
            healthy = result.Succeeded,
            provider = result.ProviderId,
            providerAccountId = account?.Id,
            capability,
            health = ProviderRuntimeStatus.IsNeutralReason(result.ReasonCode) ? "unknown" : result.Succeeded ? "healthy" : "degraded",
            latencyMs = result.ClickToStreamMilliseconds,
            bars = result.Bars,
            metric = "cts",
            testedAt = result.MeasuredAt,
            reasonCode = result.ReasonCode,
            stage = result.Stage,
            seekRung = result.SeekRung,
            sampleBytes = result.SampleBytes,
            failedCapabilities
        });
    }


    private async Task<IReadOnlyDictionary<string, string>> ReadProviderAccountSecretsAsync(
        ProviderAccountRecord account,
        CancellationToken cancellationToken)
    {
        if (!account.SecretReferenceId.HasValue)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var secretStore = HttpContext.RequestServices.GetRequiredService<EncryptedSecretStore>();
        using var lease = await secretStore.OpenAsync(
            account.SecretReferenceId.Value,
            new SecretAccessContext(
                account.OwnerUserId,
                $"provider-account:{account.ProviderId}:{account.Id:N}",
                AllowShared: account.OwnerUserId == null),
            cancellationToken);
        using var document = JsonDocument.Parse(lease.Value);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Provider account credentials must be a JSON object.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var normalizedName = new string(property.Name
                .Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(normalizedName) && !string.IsNullOrWhiteSpace(value))
            {
                values[normalizedName] = value;
            }
        }

        return values;
    }
}
