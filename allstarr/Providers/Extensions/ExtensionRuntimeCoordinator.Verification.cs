using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Extensions;

public sealed partial class ExtensionRuntimeCoordinator
{
    private bool HelperAvailable(ExtensionSandbox sandbox) =>
        _sessionVerification?.Enabled == true && _sessionJobs != null && sandbox.HasSignedSession &&
        sandbox.SignedSessionClient.SupportsAutomaticVerification;

    // Tells the dashboard whether the sign-in helper can sign this connection in, is doing so, or gave up on it.
    private async Task<ExtensionSessionView> WithHelperAsync(Guid packageId, Guid accountId, ExtensionSandbox sandbox,
        ExtensionSessionView view, CancellationToken cancellationToken)
    {
        if (sandbox.SharedSignIn is { } shared && shared.AccountId == accountId)
            view = view with { Supporter = SupporterAccess(sandbox) };
        if (!HelperAvailable(sandbox)) return view;
        var prefix = $"{packageId:N}:";
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var jobs = await db.Jobs.AsNoTracking().Where(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
                item.ProviderAccountId == accountId && item.IdempotencyKey.StartsWith(prefix))
            .OrderByDescending(item => item.CreatedAt).Take(20)
            .Select(item => new { item.State, item.CreatedAt, item.CompletedAt, item.AvailableAt }).ToListAsync(cancellationToken);
        // Work still queued wins; otherwise the attempt that finished last says whether the helper gave up.
        var helper = jobs.Any(job => job.State is DurableJobState.Pending or DurableJobState.Running or DurableJobState.RetryScheduled)
            ? "working"
            : jobs.OrderByDescending(job => job.CompletedAt ?? job.CreatedAt).FirstOrDefault()?.State == DurableJobState.Failed
                ? "failed" : "ready";
        // A try that is only waiting for its time isn't one under way.
        var now = _timeProvider.GetUtcNow();
        DateTimeOffset? retryAt = jobs.Any(job => job.State is DurableJobState.Pending or DurableJobState.Running) ? null
            : jobs.Where(job => job.State == DurableJobState.RetryScheduled && job.AvailableAt > now).Min(job => (DateTimeOffset?)job.AvailableAt);
        return view with { Helper = helper, HelperRetryAt = retryAt };
    }

    /// <summary>Has the service email a supporter their one-time code. The connection keeps its sign-in meanwhile.</summary>
    /// <param name="email">Null for the email the last supporter sign-in was made with.</param>
    public Task<ExtensionSessionView> SendSupporterCodeAsync(Guid packageId, long expectedRevision, string? email, CancellationToken cancellationToken = default, Guid? accountId = null) =>
        SupporterStepAsync(packageId, expectedRevision, client => client.SendSupporterCodeAsync(email, cancellationToken), accountId, cancellationToken);

    /// <summary>Signs in with the code a supporter was sent, and every extension that shares the sign-in with it.</summary>
    public Task<ExtensionSessionView> CompleteSupporterCodeAsync(Guid packageId, long expectedRevision, string? code, CancellationToken cancellationToken = default, Guid? accountId = null) =>
        SupporterStepAsync(packageId, expectedRevision, client => client.CompleteSupporterCodeAsync(code, cancellationToken), accountId, cancellationToken, completes: true);

    /// <summary>Drops the code a supporter was sent, and with <paramref name="forget"/> the email that was kept.</summary>
    public Task<ExtensionSessionView> CancelSupporterCodeAsync(Guid packageId, long expectedRevision, bool forget, CancellationToken cancellationToken = default, Guid? accountId = null) =>
        SupporterStepAsync(packageId, expectedRevision, client => client.CancelSupporterCodeAsync(forget, cancellationToken), accountId, cancellationToken);

    private async Task<ExtensionSessionView> SupporterStepAsync(Guid packageId, long expectedRevision,
        Func<ExtensionSignedSessionClient, Task<ExtensionSessionView>> step, Guid? accountId, CancellationToken cancellationToken, bool completes = false)
    {
        var sandbox = await RequireCurrentSandboxAsync(packageId, expectedRevision, cancellationToken);
        var sessionAccountId = await ResolveSessionAccountIdAsync(packageId, accountId, cancellationToken);
        using var scope = sandbox.OpenSignedSessionAccount(sessionAccountId);
        var view = await sandbox.SupporterStepAsync(sessionAccountId, step);
        if (completes && view.State == ExtensionSessionStates.SignedIn && view.ReasonCode == null)
        {
            await RequestChecksIfSignedInAsync(packageId, sessionAccountId, view, cancellationToken);
            await LogSessionAsync(packageId, view, "Sign-in completed.", "session.granted");
            await ShareSignInAsync(packageId, sandbox, sessionAccountId, renew: sandbox.SignedSessionClient.SupporterAccess([])?.Active == true, cancellationToken);
        }
        return await WithHelperAsync(packageId, sessionAccountId, sandbox, view, cancellationToken);
    }

    private ExtensionSupporterAccess? SupporterAccess(ExtensionSandbox sandbox)
    {
        try
        {
            return sandbox.SignedSessionClient.SupporterAccess([.. Sharing(sandbox).Select(item => item.Value.DisplayName).Order(StringComparer.OrdinalIgnoreCase)]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogWarning("A shared extension sign-in could not be read ({ErrorType})", exception.GetType().Name);
            return null;
        }
    }

    private KeyValuePair<Guid, ExtensionSandbox>[] Sharing(ExtensionSandbox sandbox) => sandbox.SharedSignIn is not { } shared ? [] :
        [.. _sandboxes.Where(item => ReferenceEquals(item.Value.SharedSignIn?.SignIn, shared.SignIn))];

    /// <summary>
    /// After one extension was verified, the service's others that share its sign-in are signed in too, without a
    /// verification of their own. One that can't be right now does so itself when it next needs to.
    /// </summary>
    /// <param name="renew">Also those still signed in: a supporter's sign-in counts everywhere from now on.</param>
    private async Task ShareSignInAsync(Guid packageId, ExtensionSandbox sandbox, Guid accountId, bool renew, CancellationToken cancellationToken)
    {
        if (sandbox.SharedSignIn?.AccountId != accountId) return;
        await Task.WhenAll(Sharing(sandbox).Where(item => item.Key != packageId).Select(async item =>
        {
            var (otherId, other) = item;
            var otherAccountId = other.SharedSignIn!.Value.AccountId;
            try
            {
                await using (var db = await _factory.CreateDbContextAsync(cancellationToken))
                {
                    var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == otherAccountId, cancellationToken);
                    if (account is not { Enabled: true } || ProviderAccountSettings.IsRemoved(account)) return;
                }
                using var scope = other.OpenSignedSessionAccount(otherAccountId);
                if (!await other.SignedSessionClient.UseSharedSignInAsync(renew, cancellationToken)) return;
                await RequestChecksIfSignedInAsync(otherId, otherAccountId, await other.SignedSessionStatusAsync(cancellationToken), cancellationToken);
                await _controlPlane.WriteLogAsync(otherId, "information", "session.shared-used",
                    "Signed in with the sign-in this service's extensions share.", "extension-session", cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("A shared extension sign-in could not be used yet ({ErrorType})", exception.GetType().Name);
            }
        }));
    }

    // A refused sign-in asks the helper once in this time per connection, however many songs fail at once; the queued
    // job's own checks (one at a time, failures backing off) decide the rest.
    internal static readonly TimeSpan VerificationRequestSpacing = TimeSpan.FromMinutes(1);
    // A verification that finished this recently still counts for a download refused just before it was saved.
    internal static readonly TimeSpan RecentVerification = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan VerificationPollInterval = TimeSpan.FromSeconds(1);
    private readonly Dictionary<(Guid Package, Guid Account), DateTimeOffset> _verificationRequests = [];

    // Called from inside a signed request, which holds the connection's session gate: the request is made apart from it.
    private void RequestSessionVerificationSoon(Guid packageId, Guid accountId)
    {
        if (_sessionVerification?.Enabled != true || _sessionJobs == null || !TakeVerificationRequest(packageId, accountId)) return;
        _ = Task.Run(async () =>
        {
            try { await RequestSessionVerificationAsync(packageId, accountId, spaced: false, _stopping.Token); }
            catch (Exception exception) when (exception is not OperationCanceledException || !_stopping.IsCancellationRequested)
            {
                // The renewal check queues it on its next tick instead.
                _logger.LogWarning("The sign-in helper could not be asked to verify an extension sign-in ({ErrorType})", exception.GetType().Name);
            }
        });
    }

    private bool TakeVerificationRequest(Guid packageId, Guid accountId)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_verificationRequests)
        {
            if (_verificationRequests.TryGetValue((packageId, accountId), out var last) && now - last < VerificationRequestSpacing) return false;
            _verificationRequests[(packageId, accountId)] = now;
            return true;
        }
    }

    /// <summary>
    /// Queues the sign-in helper for a connection whose sign-in a service refused, unless a verification is already
    /// queued or running, or earlier ones for the same sign-in failed and are backing off.
    /// </summary>
    internal async Task<bool> RequestSessionVerificationAsync(Guid packageId, Guid accountId, bool spaced, CancellationToken cancellationToken)
    {
        if (_sessionVerification?.Enabled != true || _sessionJobs == null || spaced && !TakeVerificationRequest(packageId, accountId)) return false;
        var package = await GetPackageAsync(packageId, cancellationToken);
        if (package.State != ExtensionPackageState.Active || !_sandboxes.TryGetValue(packageId, out var sandbox) ||
            !sandbox.HasSignedSession) return false;
        ProviderAccountRecord? account;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken))
        {
            // The same connections the renewal check verifies.
            account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == accountId &&
                item.ProviderId == package.ExtensionId && item.Enabled &&
                (item.OwnerUserId == null || db.Users.Any(user => user.Id == item.OwnerUserId && user.Enabled)), cancellationToken);
            if (account == null || ProviderAccountSettings.IsRemoved(account) ||
                (await ExtensionAccountLeftovers.FindAsync(db, [account], cancellationToken)).ContainsKey(account.Id)) return false;
        }
        using var scope = sandbox.OpenSignedSessionAccount(accountId);
        await EnqueueSessionVerificationAsync(package, account, sandbox.SignedSessionClient, cancellationToken);
        return true;
    }

    /// <summary>
    /// A download refused because its sign-in needs verifying: asks the helper, then waits, until <paramref name="until"/>
    /// at most, for its verification to finish. True when the helper signed the connection in, now or moments ago.
    /// Work waiting out a retry or a back-off would not finish in time, so it is not waited for.
    /// </summary>
    internal async Task<bool> WaitForSessionVerificationAsync(Guid packageId, Guid accountId, DateTimeOffset until,
        CancellationToken cancellationToken)
    {
        if (_sessionVerification?.Enabled != true || _sessionJobs == null) return false;
        var asked = _timeProvider.GetUtcNow();
        try { await RequestSessionVerificationAsync(packageId, accountId, spaced: false, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("The sign-in helper could not be asked before a retry ({ErrorType})", exception.GetType().Name);
        }
        var prefix = $"{packageId:N}:";
        while (true)
        {
            DurableJobState state;
            DateTimeOffset availableAt;
            DateTimeOffset? completedAt;
            await using (var db = await _factory.CreateDbContextAsync(cancellationToken))
            {
                var latest = await db.Jobs.AsNoTracking().Where(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
                        item.ProviderAccountId == accountId && item.IdempotencyKey.StartsWith(prefix))
                    .OrderByDescending(item => item.CreatedAt)
                    .Select(item => new { item.State, item.AvailableAt, item.CompletedAt }).FirstOrDefaultAsync(cancellationToken);
                if (latest == null) return false;
                (state, availableAt, completedAt) = (latest.State, latest.AvailableAt, latest.CompletedAt);
            }
            var now = _timeProvider.GetUtcNow();
            if (state == DurableJobState.Succeeded) return completedAt >= asked - RecentVerification;
            if (state is DurableJobState.Failed or DurableJobState.Cancelled or DurableJobState.RetryScheduled ||
                state == DurableJobState.Pending && availableAt > now + VerificationPollInterval ||
                now + VerificationPollInterval >= until) return false;
            await Task.Delay(VerificationPollInterval, _timeProvider, cancellationToken);
        }
    }

    /// <param name="now">An administrator is waiting: earlier failures do not delay this attempt.</param>
    private async Task EnqueueSessionVerificationAsync(ExtensionPackageRecord package, ProviderAccountRecord account,
        ExtensionSignedSessionClient client, CancellationToken cancellationToken, bool now = false)
    {
        if (!client.SupportsAutomaticVerification) return;
        var expiresAt = await client.AutomaticVerificationExpiryAsync(cancellationToken);
        if (expiresAt == null) return;
        var prefix = $"{package.Id:N}:";
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await db.Jobs.AnyAsync(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
                item.ProviderAccountId == account.Id && item.IdempotencyKey.StartsWith(prefix) &&
                (item.State == DurableJobState.Pending || item.State == DurableJobState.Running ||
                    item.State == DurableJobState.RetryScheduled), cancellationToken)) return;
        var history = await db.Jobs.AsNoTracking().Where(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
                item.ProviderAccountId == account.Id && item.IdempotencyKey.StartsWith(prefix) &&
                (item.State == DurableJobState.Failed || item.State == DurableJobState.Succeeded))
            .OrderByDescending(item => item.CompletedAt).ThenByDescending(item => item.CreatedAt)
            .Select(item => new { item.State, item.CompletedAt, item.UpdatedAt, item.PayloadJson }).ToListAsync(cancellationToken);
        var failures = history.Where(item => JsonSerializer.Deserialize<ExtensionSessionVerificationRequest>(item.PayloadJson)?.ExpiresAt == expiresAt)
            .TakeWhile(item => item.State == DurableJobState.Failed).ToArray();
        DateTimeOffset? availableAt = now || failures.Length == 0 ? null :
            (failures[0].CompletedAt ?? failures[0].UpdatedAt).AddHours(Math.Min(24, Math.Pow(2, Math.Min(failures.Length - 1, 5))));
        await _sessionJobs!.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<ExtensionSessionVerificationRequest>(
            ExtensionSessionVerificationJobHandler.Type, $"{package.Id:N}:{account.Id:N}:{Guid.NewGuid():N}",
            new(package.Id, package.Revision, expiresAt), account.OwnerUserId, MaxAttempts: 3,
            AvailableAt: availableAt, ProviderAccountId: account.Id), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // The helper's page takes up to two minutes.
    private static readonly TimeSpan SharedTurnWait = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Has the helper verify a connection. Extensions that share a sign-in go one at a time: once the first is verified,
    /// the receipt it got signs the others in and they need no page of their own.
    /// </summary>
    internal async Task<DurableJobCompletion> VerifyExpiredSignedSessionAsync(DurableJobClaim claim,
        ExtensionSessionVerificationRequest request, CancellationToken cancellationToken)
    {
        var turn = _sandboxes.TryGetValue(request.PackageId, out var sandbox) && sandbox.SharedSignIn is { } shared &&
            shared.AccountId == claim.ProviderAccountId ? shared.SignIn.Turn : null;
        if (turn == null) return await VerifyExpiredSessionInTurnAsync(claim, request, cancellationToken);
        if (!await turn.WaitAsync(SharedTurnWait, cancellationToken))
            return DurableJobCompletion.Defer("session_shared_waiting", "Waiting for another extension's sign-in at the same service.", TimeSpan.FromSeconds(30));
        try { return await VerifyExpiredSessionInTurnAsync(claim, request, cancellationToken); }
        finally { turn.Release(); }
    }

    private async Task<DurableJobCompletion> VerifyExpiredSessionInTurnAsync(DurableJobClaim claim,
        ExtensionSessionVerificationRequest request, CancellationToken cancellationToken)
    {
        if (_sessionVerification?.Enabled != true || _sessionJobs == null)
            return DurableJobCompletion.Failure("session_verification_disabled", "Automatic sign-in verification is disabled.");
        if (!_sandboxes.ContainsKey(request.PackageId))
        {
            var package = await GetPackageAsync(request.PackageId, cancellationToken);
            return package.State == ExtensionPackageState.Active && package.Revision == request.PackageRevision
                ? DurableJobCompletion.Defer("session_runtime_starting", "Waiting for the extension runtime to start.", TimeSpan.FromMinutes(1))
                : DurableJobCompletion.Cancelled();
        }
        var authorizer = new DurableJobContextAuthorizer(_factory);
        ExtensionSandbox? expectedSandbox = null;
        async Task<bool> CurrentAsync(CancellationToken token)
        {
            if (!await _sessionJobs.IsExecutionCurrentAsync(claim, token) ||
                !(await authorizer.ReauthorizeAsync(claim, token)).Authorized) return false;
            var package = await GetPackageAsync(request.PackageId, token);
            await using var db = await _factory.CreateDbContextAsync(token);
            var providerMatches = await db.ProviderAccounts.AsNoTracking().AnyAsync(item =>
                item.Id == claim.ProviderAccountId && item.ProviderId == package.ExtensionId, token);
            return package.State == ExtensionPackageState.Active && package.Revision == request.PackageRevision &&
                providerMatches && _sandboxes.TryGetValue(package.Id, out var sandbox) &&
                (expectedSandbox == null || ReferenceEquals(sandbox, expectedSandbox));
        }

        var prepared = await WithRuntimeGateAsync(async () =>
        {
            if (!await CurrentAsync(cancellationToken)) return (Client: (ExtensionSignedSessionClient?)null, Challenge: (ExtensionSessionChallenge?)null);
            var sandbox = RequireSandbox(request.PackageId);
            expectedSandbox = sandbox;
            using var scope = sandbox.OpenSignedSessionAccount(claim.ProviderAccountId!.Value);
            var client = sandbox.SignedSessionClient;
            return (Client: client, Challenge: await client.PrepareAutomaticVerificationAsync(request.ExpiresAt, cancellationToken, CurrentAsync));
        }, cancellationToken);
        if (prepared.Client == null) return DurableJobCompletion.Cancelled();
        if (prepared.Challenge == null)
            return await WithRuntimeGateAsync(async () =>
            {
                if (!await CurrentAsync(cancellationToken)) return DurableJobCompletion.Cancelled();
                if (await prepared.Client.AutomaticVerificationExpiryAsync(cancellationToken) == request.ExpiresAt)
                    return DurableJobCompletion.Retry("session_bootstrap_unavailable", "The sign-in service could not prepare verification.", TimeSpan.FromMinutes(5));
                var current = await prepared.Client.ViewAsync(cancellationToken);
                if (current.State == ExtensionSessionStates.SignedIn && current.ReasonCode == null)
                {
                    current = await prepared.Client.ConfirmAutomaticSessionAsync(CurrentAsync, cancellationToken);
                    if (!current.Restored) return current.ReasonCode == "context_changed"
                        ? DurableJobCompletion.Cancelled()
                        : DurableJobCompletion.Retry("session_verification_unusable", "The sign-in service did not accept the verified session.", TimeSpan.FromMinutes(5));
                    await RequestChecksIfSignedInAsync(request.PackageId, claim.ProviderAccountId!.Value, current, cancellationToken);
                    return DurableJobCompletion.Success();
                }
                return DurableJobCompletion.Cancelled();
            }, cancellationToken);

        try
        {
            if (!ExtensionSessionVerificationClient.Supports(prepared.Challenge.VerificationUrl))
                return DurableJobCompletion.Failure("session_verification_unsupported", "Use Reconnect to verify this service manually.");
            var callback = await _sessionVerification.VerifyAsync(prepared.Challenge, cancellationToken);
            return await WithRuntimeGateAsync(async () =>
            {
                if (!await CurrentAsync(cancellationToken)) return DurableJobCompletion.Cancelled();
                var view = await prepared.Client.CompleteAutomaticVerificationAsync(prepared.Challenge, callback, CurrentAsync, cancellationToken);
                if (!view.Restored || view.State != ExtensionSessionStates.SignedIn) return view.ReasonCode == "context_changed"
                    ? DurableJobCompletion.Cancelled()
                    : DurableJobCompletion.Retry("session_verification_incomplete", "Sign-in verification did not complete. Reconnect remains available.", TimeSpan.FromMinutes(5));
                view = await prepared.Client.ConfirmAutomaticSessionAsync(CurrentAsync, cancellationToken);
                if (!view.Restored) return view.ReasonCode == "context_changed"
                    ? DurableJobCompletion.Cancelled()
                    : DurableJobCompletion.Retry("session_verification_unusable", "The sign-in service did not accept the verified session.", TimeSpan.FromMinutes(5));
                await RequestChecksIfSignedInAsync(request.PackageId, claim.ProviderAccountId!.Value, view, cancellationToken);
                var (level, code, message) = RenewalLog(view);
                await _controlPlane.WriteLogAsync(request.PackageId, level, code, message, "extension-session", cancellationToken);
                return DurableJobCompletion.Success();
            }, cancellationToken);
        }
        finally
        {
            // Release only this attempt; a concurrent manual reconnect owns its own verification link.
            await prepared.Client.ReleaseAutomaticVerificationAsync(prepared.Challenge, CancellationToken.None);
        }
    }
}
