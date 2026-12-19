using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Extensions;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Providers;

/// <summary>Reads the stored sign-in of one signed extension connection, without contacting the service.</summary>
public interface IProviderSessionViews
{
    Task<ProviderAccountSession?> ReadAsync(string provider, Guid accountId, CancellationToken token);
}

/// <summary>A signed extension connection's sign-in as Sources shows it.</summary>
public sealed record ProviderAccountSession(string State, string? ExpiresAt, bool RenewsAutomatically, DateTimeOffset? RenewedAt)
{
    public const string SignedIn = "signed-in";
    public const string Expired = "expired";
    public const string NeedsVerification = "needs-verification";
    public const string SignedOut = "signed-out";

    public static ProviderAccountSession From(ExtensionSessionView view) => new(view.State switch
    {
        ExtensionSessionStates.SignedIn => SignedIn,
        ExtensionSessionStates.Expired => Expired,
        ExtensionSessionStates.VerificationPending => NeedsVerification,
        _ => SignedOut
    }, view.ExpiresAt, view.RenewsAutomatically, view.RenewedAt);
}

/// <summary>
/// One account's checks summed up in a word, with the capabilities that work and those that don't. RetryAt is set when
/// the service rate-limited the account and nothing else is failing: the soonest time Allstarr uses a paused capability
/// again.
/// </summary>
public sealed record ProviderAccountOverview(
    string Summary,
    IReadOnlyList<string> Working,
    IReadOnlyList<string> Failing,
    DateTimeOffset? CheckedAt,
    ProviderAccountSession? Session,
    string? LeftoverReason,
    DateTimeOffset? RetryAt = null)
{
    public bool Leftover => LeftoverReason != null;
}

public static class ProviderAccountSummary
{
    public const string Working = "working";
    public const string Partly = "partly";
    public const string SignIn = "sign-in";
    public const string Failing = "failing";
    public const string Off = "off";
    public const string Unchecked = "unchecked";

    // Shown instead of a "sign in" result that was recorded before the latest sign-in; a new check replaces it.
    public const string PredatesSignInReason = "check-predates-sign-in";

    public static bool IsSignInFailure(ProviderRuntimeStatus status) =>
        status.Health == ProviderHealthState.Degraded && (status.SignInExpired || status.ReasonCode is
            "account-needs-reauthentication" or "unauthorized" or "sign_in_needed" or "authentication-required" or
            "apple-download-sign-in-required");

    public static bool PredatesSignIn(ProviderRuntimeStatus status, ProviderAccountSession? session) =>
        session is { State: ProviderAccountSession.SignedIn, RenewedAt: { } renewed } &&
        status.TestedAt is { } tested && tested < renewed;

    /// <summary>A "sign in" result older than the current sign-in is no longer shown as the current state.</summary>
    public static ProviderRuntimeStatus ForDisplay(ProviderRuntimeStatus status, ProviderAccountSession? session) =>
        IsSignInFailure(status) && PredatesSignIn(status, session)
            ? status with { Health = ProviderHealthState.Unknown, ReasonCode = PredatesSignInReason, SignInExpired = false }
            : status;

    public static ProviderAccountOverview Summarize(bool accountEnabled, IReadOnlyList<ProviderRuntimeStatus> statuses,
        ProviderAccountSession? session, bool usesSignedSession, string? leftoverReason)
    {
        var supported = statuses.Where(item => item.IsSupported).ToArray();
        var checkedAt = supported.Max(item => item.TestedAt);
        if (!accountEnabled || leftoverReason != null || supported.All(item => !item.IsEnabled))
            return new(Off, [], [], checkedAt, session, leftoverReason);
        var working = new List<string>();
        var failing = new List<string>();
        var signIn = usesSignedSession && session is { State: not ProviderAccountSession.SignedIn };
        DateTimeOffset? retryAt = null;
        var failsOtherwise = false;
        foreach (var status in supported.Where(item => item.IsEnabled))
        {
            if (status.RetryAt is { } paused && (retryAt == null || paused < retryAt)) retryAt = paused;
            if (status.Configuration == ProviderConfigurationState.NeedsConfiguration)
            {
                failing.Add(status.Capability);
                failsOtherwise = true;
                continue;
            }
            var shown = ForDisplay(status, session);
            // Neutral results (a download not verified yet, no song to test with) say nothing either way.
            if (ProviderRuntimeStatus.IsNeutralReason(shown.ReasonCode)) continue;
            if (shown.Health == ProviderHealthState.Healthy) working.Add(shown.Capability);
            else if (shown.Health == ProviderHealthState.Degraded)
            {
                failing.Add(shown.Capability);
                signIn |= IsSignInFailure(shown);
                failsOtherwise |= shown.RetryAt == null && shown.ReasonCode != "rate-limited";
            }
        }
        var summary = signIn ? SignIn
            : failing.Count > 0 && working.Count > 0 ? Partly
            : failing.Count > 0 ? Failing
            : working.Count > 0 ? Working
            : Unchecked;
        return new(summary, working, failing, checkedAt, session, leftoverReason, signIn || failsOtherwise ? null : retryAt);
    }
}

/// <summary>
/// Gathers what Sources shows for each account: its sign-in, whether the installed extension still uses it, and its
/// checks summed up. Reads stored state only; nothing here contacts a service.
/// </summary>
public sealed class ProviderAccountOverviewReader(
    ProviderStatusManager status,
    IDbContextFactory<AllstarrDbContext> factory,
    EncryptedSecretStore? secrets = null,
    IProviderRegistry? registry = null,
    IProviderSessionViews? sessions = null,
    ILogger<ProviderAccountOverviewReader>? logger = null)
{
    public sealed record Entry(ProviderAccountOverview Overview, IReadOnlyList<ProviderRuntimeStatus> Statuses);

    public bool UsesSignedSession(string providerId) =>
        registry?.TryGet(providerId, out var descriptor) == true && descriptor!.UsesSignedSession;

    public async Task<ProviderAccountSession?> ReadSessionAsync(ProviderAccountRecord account, CancellationToken token) =>
        sessions != null && UsesSignedSession(account.ProviderId)
            ? await sessions.ReadAsync(account.ProviderId, account.Id, token)
            : null;

    public async Task<IReadOnlyDictionary<Guid, string>> ReadLeftoversAsync(IReadOnlyCollection<ProviderAccountRecord> accounts,
        CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await ExtensionAccountLeftovers.FindAsync(db, accounts, token);
    }

    public async Task<IReadOnlyDictionary<Guid, Entry>> ReadAsync(IReadOnlyCollection<ProviderAccountRecord> accounts,
        CancellationToken token)
    {
        var leftovers = await ReadLeftoversAsync(accounts, token);
        var result = new Dictionary<Guid, Entry>();
        foreach (var account in accounts)
        {
            var values = await ReadSecretsAsync(account, token);
            var statuses = status.GetAllManagedStatuses(account.ProviderId, account.Id, values, account.Revision);
            var session = await ReadSessionAsync(account, token);
            result[account.Id] = new(ProviderAccountSummary.Summarize(account.Enabled, statuses, session,
                UsesSignedSession(account.ProviderId), leftovers.GetValueOrDefault(account.Id)), statuses);
        }
        return result;
    }

    // Credentials decide only whether a capability is configured; they never leave this method.
    private async Task<IReadOnlyDictionary<string, string>> ReadSecretsAsync(ProviderAccountRecord account, CancellationToken token)
    {
        if (account.SecretReferenceId is not { } secretId || secrets == null) return new Dictionary<string, string>();
        try
        {
            using var lease = await secrets.OpenAsync(secretId, new SecretAccessContext(account.OwnerUserId,
                $"provider-account:{account.ProviderId}:{account.Id:N}", AllowShared: account.OwnerUserId == null), token);
            using var document = JsonDocument.Parse(lease.Value);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new Dictionary<string, string>();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var name = new string(property.Name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.GetRawText(),
                    _ => null
                };
                if (name.Length > 0 && !string.IsNullOrWhiteSpace(value)) values[name] = value;
            }
            return values;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogDebug("Account configuration for the source summary could not be opened ({ExceptionType})", exception.GetType().Name);
            return new Dictionary<string, string>();
        }
    }
}
