using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Extensions;
using allstarr.Core.Protocols;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Providers;

public interface IProviderCheckSessions
{
    Task<bool> IsSignedInAsync(string provider, Guid? accountId, CancellationToken token);

    /// <summary>
    /// Why a connection that isn't signed in can't be checked, when signing in wouldn't help: a connection left over from
    /// an older catalog or a removed one keeps no sign-in Allstarr reads. Null means it needs a sign-in.
    /// </summary>
    Task<string?> NotSignedInReasonAsync(string provider, Guid? accountId, CancellationToken token) => Task.FromResult<string?>(null);
}

/// <summary>
/// The one sign-in rule for checks of a signed-in service: the account test, the test of one capability, scheduled
/// checks and Try all ask it before contacting the service.
/// </summary>
public static class ProviderCheckSignIn
{
    public const string NeedsSignIn = "account-needs-reauthentication";
    /// <summary>A connection Allstarr doesn't use: checking it says nothing about the service.</summary>
    public const string ConnectionNotUsed = "connection-not-used";

    /// <summary>Null when the connection may be checked; otherwise the reason its checks report without running.</summary>
    public static async Task<string?> BlockedAsync(IProviderCheckSessions? sessions, string provider, Guid? accountId,
        CancellationToken token)
    {
        if (sessions == null) return NeedsSignIn;
        if (await sessions.IsSignedInAsync(provider, accountId, token)) return null;
        return await sessions.NotSignedInReasonAsync(provider, accountId, token) ?? NeedsSignIn;
    }
}

public sealed class ProviderCheckSessions(IDbContextFactory<AllstarrDbContext> factory,
    ExtensionRuntimeCoordinator runtime, ILogger<ProviderCheckSessions>? logger = null) : IProviderCheckSessions, IProviderSessionViews
{
    public async Task<ProviderAccountSession?> ReadAsync(string provider, Guid accountId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var package = await db.ExtensionPackages.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ExtensionId == provider && row.State == ExtensionPackageState.Active, token);
        if (package == null) return null;
        try
        {
            return ProviderAccountSession.From(await runtime.SignedSessionStatusAsync(package.Id, token, accountId));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger?.LogDebug("Sign-in state for {ProviderId} is unavailable ({ExceptionType})", provider, exception.GetType().Name);
            return null;
        }
    }

    // Routing asks this for every signed-in service on every search, artwork and playlist request. A session that can't
    // be read, or an extension that isn't running yet, means that one service isn't signed in; it must never fail the
    // request for every other source.
    public async Task<bool> IsSignedInAsync(string provider, Guid? accountId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var package = await db.ExtensionPackages.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ExtensionId == provider && row.State == ExtensionPackageState.Active, token);
        if (package == null) return false;
        try
        {
            return (await runtime.SignedSessionStatusAsync(package.Id, token, accountId)).State == ExtensionSessionStates.SignedIn;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger?.LogDebug("Sign-in state for {ProviderId} is unavailable ({ExceptionType}); treating it as signed out",
                provider, exception.GetType().Name);
            return false;
        }
    }

    // A leftover's sign-in belonged to an older catalog or a removed connection: it is never renewed, the sign-in helper
    // skips it and nothing reads it, so "sign in again" would send the administrator to a sign-in that can't help.
    public async Task<string?> NotSignedInReasonAsync(string provider, Guid? accountId, CancellationToken token)
    {
        if (accountId is not { } id) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id && row.ProviderId == provider, token);
        if (account == null) return null;
        return (await ExtensionAccountLeftovers.FindAsync(db, [account], token)).ContainsKey(id)
            ? ProviderCheckSignIn.ConnectionNotUsed : null;
    }
}

public sealed class ProviderAccountCheckRunner(
    IDbContextFactory<AllstarrDbContext> factory,
    ProviderStatusManager status,
    ProviderCheckHistory history,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<ProviderAccountCheckRunner> logger,
    EncryptedSecretStore? secrets = null,
    IProviderRegistry? registry = null,
    IProviderCheckSessions? sessions = null,
    ProviderCtsDiagnosticRunner? media = null,
    IEffectiveProviderPolicyResolver? policy = null) : IProviderCheckRunner
{
    private readonly SemaphoreSlim gate = new(1, 1);
    // Checks a source asked to wait (rate-limited) since its last pass: said once at Information, then at Debug.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ProviderRuntimeStatusKey, byte> askedToWait = new();
    private readonly TimeSpan pause = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue("ProviderChecks:PauseMilliseconds", 500), 0, 10000));
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("ProviderChecks:TimeoutSeconds", 45), 5, 300));

    public async Task RestoreAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await db.ProviderAccounts.AsNoTracking().Where(row => row.Enabled).ToListAsync(token);
        var accounts = rows.Where(row => !ProviderAccountSettings.IsRemoved(row)).ToDictionary(row => row.Id);
        var evidence = (await history.ReadMediaEvidenceAsync(token)).Concat(await history.ReadLatestAsync(token));
        foreach (var result in evidence)
        {
            if (result.Key.ProviderAccountId is { } id &&
                (!accounts.TryGetValue(id, out var account) || account.Revision != result.Revision || account.ProviderId != result.Key.Provider)) continue;
            status.RestoreCheckResult(result.Key, result.Revision, result.Status);
        }
    }

    public async Task<bool> SweepAsync(CancellationToken token, string? providerId = null, Guid? accountId = null)
    {
        // A requested single-source check waits for a running sweep; a scheduled sweep never overlaps one.
        if (providerId != null) await gate.WaitAsync(token);
        else if (!await gate.WaitAsync(0, token)) return true;
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var accounts = await db.ProviderAccounts.AsNoTracking()
                .Where(row => row.Enabled && (providerId == null || row.ProviderId == providerId) &&
                    (accountId == null || row.Id == accountId))
                .OrderBy(row => row.ProviderId).ThenBy(row => row.Id).ToArrayAsync(token);
            // Connections the installed extension no longer uses are only checked when one is asked for by name.
            var leftovers = accountId == null
                ? await ExtensionAccountLeftovers.FindAsync(db, accounts, token)
                : new Dictionary<Guid, string>();
            var targets = accounts.Where(account => !ProviderAccountSettings.IsRemoved(account) && !leftovers.ContainsKey(account.Id))
                .SelectMany(account => status.GetAllManagedStatuses(account.ProviderId, account.Id,
                    new Dictionary<string, string>(), account.Revision)
                .OrderBy(item => item.Capability == ProviderCapabilities.Streaming)
                .Select(item => (Status: item, Account: (ProviderAccountRecord?)account)))
                .Concat(status.GetAllAccountFreeStatuses()
                    .Where(item => accountId == null && (providerId == null || string.Equals(item.Provider, providerId, StringComparison.OrdinalIgnoreCase)))
                    .Select(item => (Status: item, Account: (ProviderAccountRecord?)null)))
                .Where(item => item.Status.IsEnabled && status.CanTestCapability(item.Status.Provider, item.Status.Capability)).ToArray();
            if (providerId == null && accountId == null)
            {
                var used = await UsedAutomaticallyAsync(db, token);
                targets = targets.Where(item => used(item.Status.Provider)).ToArray();
            }
            var success = true;
            var correlation = Guid.NewGuid().ToString("N");
            for (var index = 0; index < targets.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (index > 0) await Task.Delay(pause, time, token);
                var target = targets[index];
                var account = target.Account;
                if (account != null)
                {
                    var current = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == account.Id &&
                        row.Enabled && row.Revision == account.Revision, token);
                    if (current == null || ProviderAccountSettings.IsRemoved(current)) continue;
                }
                var key = account == null ? ProviderRuntimeStatusKey.CreateAccountFree(target.Status.Provider, target.Status.Capability) :
                    ProviderRuntimeStatusKey.CreateManaged(target.Status.Provider, target.Status.Capability, account.Id);
                async Task<ProviderCheckResult> CheckOnceAsync()
                {
                    var downloadBacked = key.Capability == ProviderCapabilities.Streaming && media != null &&
                        registry?.TryGetCapability<IProviderStreamingCapability>(key.Provider, ProviderCapabilityKind.Streaming, out var streaming) == true &&
                        streaming is IProviderDownloadStreamingCapability;
                    var checkTimeout = timeout;
                    if (downloadBacked)
                    {
                        var options = new ProtocolExecutionOptions();
                        configuration.GetSection(ProtocolExecutionOptions.SectionName).Bind(options);
                        checkTimeout = options.GetDownloadDiagnosticTimeout();
                    }
                    using var deadline = new CancellationTokenSource(checkTimeout, time);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
                    try
                    {
                        var check = CheckAsync(key, account, target.Status, correlation, linked.Token);
                        return downloadBacked ? await check.WaitAsync(linked.Token) : await check;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) when (downloadBacked && deadline.IsCancellationRequested)
                    {
                        return new(key, account?.Revision, target.Status with
                        {
                            Health = ProviderHealthState.Unknown,
                            TestedAt = time.GetUtcNow(),
                            ReasonCode = "sample-unavailable"
                        });
                    }
                    catch (Exception exception)
                    {
                        return new(key, account?.Revision, target.Status with
                        {
                            Health = ProviderHealthState.Degraded,
                            TestedAt = time.GetUtcNow(),
                            ReasonCode = exception is OperationCanceledException ? "timeout" : "unreachable"
                        });
                    }
                }
                var result = await CheckOnceAsync();
                // A healthy source that fails once for a passing reason is checked again before it shows as failing.
                if (result.Status.Health == ProviderHealthState.Degraded && target.Status.Health == ProviderHealthState.Healthy &&
                    result.Status.ReasonCode is "timeout" or "unreachable" or "service_unavailable" or "transient-failure" or "rate-limited" or
                        "lyrics-upstream-busy-or-timed-out")
                {
                    await Task.Delay(pause, time, token);
                    result = await CheckOnceAsync();
                }
                result = result with
                {
                    Status = status.RestoreCheckResult(key, result.Revision, result.Status,
                        recordMediaEvidence: !result.CurrentHealth.HasValue)
                };
                result = result with { CurrentHealth = status.GetCurrentCheckHealth(result) };
                await history.RecordAsync(result, correlation, token, target.Status.Health);
                if (result.Status.Health == ProviderHealthState.Degraded)
                {
                    success = false;
                    // A source that asks Allstarr to wait (Apple's catalog does so often without an Apple account) is
                    // not failing: the check shows it on the source and runs again later.
                    if (result.Status.ReasonCode == "rate-limited")
                        logger.Log(askedToWait.TryAdd(key, 0) ? LogLevel.Information : LogLevel.Debug,
                            "Provider check for {Provider}/{Capability}, account {ProviderAccountId}, was asked to wait by the source; it is checked again later",
                            key.Provider, key.Capability, key.ProviderAccountId);
                    else
                        logger.LogWarning("Provider check failed for {Provider}/{Capability}, account {ProviderAccountId}, health {Health} ({ReasonCode})",
                            key.Provider, key.Capability, key.ProviderAccountId, result.Status.Health, result.Status.ReasonCode);
                }
                else askedToWait.TryRemove(key, out _);
            }
            return success;
        }
        finally { gate.Release(); }
    }

    // A scheduled sweep skips sources that nobody uses on their own: Manual only (ArtistGrid's default) or Off for the
    // household and for every listener's own setting. Checking them would contact services no one asked for and warn
    // administrators about failures nothing automatic depends on. Test, sign-in and account changes still check them.
    private async Task<Func<string, bool>> UsedAutomaticallyAsync(AllstarrDbContext db, CancellationToken token)
    {
        if (policy == null) return _ => true;
        var snapshots = new List<EffectiveProviderPolicySnapshot> { await policy.ResolveAsync(token) };
        var owners = await db.RuntimeSettings.AsNoTracking()
            .Where(row => row.OwnerUserId != null && row.Key == ProviderUsePolicy.SettingKey &&
                db.Users.Any(user => user.Id == row.OwnerUserId && user.Enabled))
            .Select(row => row.OwnerUserId!.Value).Distinct().ToArrayAsync(token);
        foreach (var owner in owners) snapshots.Add(await policy.ResolveForUserAsync(owner, token));
        return provider => snapshots.Any(snapshot => snapshot.IsAutomatic(provider));
    }

    private async Task<ProviderCheckResult> CheckAsync(ProviderRuntimeStatusKey key, ProviderAccountRecord? account,
        ProviderRuntimeStatus baseline, string correlation, CancellationToken token)
    {
        if (registry?.TryGet(key.Provider, out var descriptor) == true && descriptor!.UsesSignedSession &&
            await ProviderCheckSignIn.BlockedAsync(sessions, key.Provider, account?.Id, token) is { } blocked)
            return new(key, account?.Revision, baseline with
            {
                Health = ProviderRuntimeStatus.IsNeutralReason(blocked) ? ProviderHealthState.Unknown : ProviderHealthState.Degraded,
                TestedAt = time.GetUtcNow(),
                ReasonCode = blocked
            });
        var values = await ReadSecretsAsync(account, token);
        if (account != null)
            baseline = status.GetManagedStatus(key.Provider, key.Capability, account.Id, values, account.Revision);
        if (key.Capability == ProviderCapabilities.Streaming && media != null)
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var administrator = await db.Users.AsNoTracking().Where(row => row.Enabled && row.IsAdmin)
                .OrderBy(row => row.Id).FirstOrDefaultAsync(token);
            if (administrator == null)
                return new(key, account?.Revision, baseline with
                {
                    Health = ProviderHealthState.Degraded,
                    TestedAt = time.GetUtcNow(),
                    ReasonCode = "administrator_required"
                });
            var actor = new ProviderActorContext(ProviderActorKind.Administrator, administrator.Id,
                new ProviderBackendPrincipal(administrator.BackendType, administrator.BackendInstanceId, administrator.BackendPrincipalId));
            var measured = await media.MeasureAsync(actor, key.Provider, account?.Id, ProviderAudioQuality.HighResolution,
                correlation, cancellationToken: token, householdCheck: true);
            var result = new ProviderCheckResult(key, account?.Revision, baseline with
            {
                Health = ProviderRuntimeStatus.IsNeutralReason(measured.ReasonCode) ? ProviderHealthState.Unknown :
                    measured.Succeeded ? ProviderHealthState.Healthy : ProviderHealthState.Degraded,
                TestedAt = time.GetUtcNow(),
                LatencyMilliseconds = (long?)measured.ClickToStreamMilliseconds,
                ReasonCode = measured.ReasonCode
            }, measured.SeekRung);
            return media.RecordsRuntimeStatus ? result with { CurrentHealth = status.GetCurrentCheckHealth(result) } : result;
        }
        var tested = account == null
            ? await status.TestAccountFreeProviderCapabilityAsync(key.Provider, key.Capability, token)
            : await status.TestManagedProviderCapabilityAsync(key.Provider, key.Capability, account.Id, values, token, account.Revision);
        return new(key, account?.Revision, tested with { TestedAt = tested.TestedAt ?? time.GetUtcNow() });
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadSecretsAsync(ProviderAccountRecord? account, CancellationToken token)
    {
        if (account?.SecretReferenceId is not { } secretId) return new Dictionary<string, string>();
        if (secrets == null) throw new InvalidOperationException("Provider credentials are unavailable.");
        using var lease = await secrets.OpenAsync(secretId,
            new SecretAccessContext(account.OwnerUserId, $"provider-account:{account.ProviderId}:{account.Id:N}", AllowShared: account.OwnerUserId == null), token);
        using var document = JsonDocument.Parse(lease.Value);
        return document.RootElement.EnumerateObject().Where(item => item.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            .ToDictionary(item => new string(item.Name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()),
                item => item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString()! : item.Value.GetRawText());
    }
}
