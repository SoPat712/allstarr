using allstarr.Core.Identity;
using allstarr.Core.Providers;
using System.Text.Json;

namespace allstarr.Core.Configuration;

public sealed record LegacyAccountCheck(string ProviderId, bool Enabled, string Reason, string? Code = null);

public enum LegacyAccountCheckOutcome
{
    Verified,
    SignInRejected,
    SignInIncomplete,
    RateLimited,
    TimedOut,
    Unreachable,
    NotConfirmed,
    CheckUnavailable,
    UnexpectedError
}

// Detail is a short machine reason for the log only; it never reaches the import result.
public sealed record LegacyAccountVerification(LegacyAccountCheckOutcome Outcome, string? Detail = null);

public interface ILegacyAccountVerifier
{
    Task<LegacyAccountVerification> VerifyAsync(string providerId, Guid accountId, ReadOnlyMemory<byte> credential, CancellationToken token);
}

public sealed class LegacyAccountVerifier(ProviderStatusManager status) : ILegacyAccountVerifier
{
    public async Task<LegacyAccountVerification> VerifyAsync(string providerId, Guid accountId, ReadOnlyMemory<byte> credential, CancellationToken token)
    {
        using var document = JsonDocument.Parse(credential);
        var fields = document.RootElement.EnumerateObject()
            .Where(item => item.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            .ToDictionary(item => new string(item.Name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()),
                item => item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString() ?? "" : item.Value.GetRawText(),
                StringComparer.Ordinal);
        var test = await status.TestManagedProviderConnectionDetailsAsync(providerId, accountId, fields, token, accountRevision: 0);
        return Classify(test);
    }

    internal static LegacyAccountVerification Classify(ProviderConnectionTestResult test)
    {
        // A pass on public, account-free checks alone (such as Deezer catalog search) says nothing about the saved sign-in.
        if (test.Healthy && test.SignInProven) return new(LegacyAccountCheckOutcome.Verified);
        var failed = test.Statuses
            .Where(item => item.Health == ProviderHealthState.Degraded)
            .Select(item => (Outcome: FromReasonCode(item.ReasonCode), item.ReasonCode))
            .OrderBy(item => Rank(item.Outcome))
            .ToArray();
        if (failed.Length > 0) return new(failed[0].Outcome, failed[0].ReasonCode ?? "probe_failed");
        // Nothing was tested: either a required sign-in value is missing, or no check exists for this service.
        var incomplete = test.Statuses.FirstOrDefault(item => item.IsSupported && item.IsEnabled &&
            item.Configuration == ProviderConfigurationState.NeedsConfiguration &&
            FromReasonCode(item.ReasonCode) == LegacyAccountCheckOutcome.SignInIncomplete);
        return incomplete != null
            ? new(LegacyAccountCheckOutcome.SignInIncomplete, incomplete.ReasonCode)
            : new(LegacyAccountCheckOutcome.CheckUnavailable,
                test.Statuses.Select(item => item.ReasonCode).FirstOrDefault(item => item != null) ?? "probe_not_available");
    }

    private static LegacyAccountCheckOutcome FromReasonCode(string? reason) => reason switch
    {
        "account-needs-reauthentication" or "account_needs_reauthentication" or "sign_in_needed" or "unauthorized" or
            "authentication-required" or "authentication_required" or "provider_unauthorized" or "expired_session" or
            "anonymous_session" => LegacyAccountCheckOutcome.SignInRejected,
        "account_needs_configuration" or "account-needs-configuration" or "missing_provider_account_secret" =>
            LegacyAccountCheckOutcome.SignInIncomplete,
        "rate-limited" or "rate_limited" or "http-429" or "upstream_http_429" => LegacyAccountCheckOutcome.RateLimited,
        "timeout" or "timed-out" or "timed_out" or "sidecar_timeout" => LegacyAccountCheckOutcome.TimedOut,
        "unreachable" or "service_unavailable" or "provider_unavailable" or "transient-failure" or "spotify_time_unavailable" or
            "sidecar_unreachable" or "exchange_exception_httprequestexception" => LegacyAccountCheckOutcome.Unreachable,
        { } code when code.StartsWith("upstream_http_5", StringComparison.Ordinal) => LegacyAccountCheckOutcome.Unreachable,
        _ => LegacyAccountCheckOutcome.NotConfirmed
    };

    // A rejected sign-in is the most useful thing to tell the person, so it wins over passing network trouble.
    private static int Rank(LegacyAccountCheckOutcome outcome) => outcome switch
    {
        LegacyAccountCheckOutcome.SignInRejected => 0,
        LegacyAccountCheckOutcome.SignInIncomplete => 1,
        LegacyAccountCheckOutcome.RateLimited => 2,
        LegacyAccountCheckOutcome.TimedOut => 3,
        LegacyAccountCheckOutcome.Unreachable => 4,
        _ => 5
    };
}

public sealed partial class LegacyEnvMigrationService
{
    private sealed record CheckedAccount(Guid Id, LegacyAccountCheck Check);

    private async Task<Dictionary<string, CheckedAccount>> CheckAccountsAsync(PreviewState state, CancellationToken token)
    {
        var providers = state.ProviderAccounts.Where(item => item.Action == "create_disabled_if_missing").Select(item => item.ProviderId)
            .Concat(state.Items.Where(item => item.Action == "import_for_current_user").Select(item => item.ProviderId!))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, CheckedAccount>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            var id = Guid.CreateVersion7();
            var verification = new LegacyAccountVerification(LegacyAccountCheckOutcome.CheckUnavailable, "verifier_unavailable");
            var bytes = provider is "lastfm" or "listenbrainz" ? BuildPersonalProviderSecret(state.Document, provider) :
                BuildProviderSecret(state.Document, provider);
            try
            {
                if (_accountVerifier != null)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    try { verification = await _accountVerifier.VerifyAsync(provider, id, bytes, deadline.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
                    {
                        verification = new(LegacyAccountCheckOutcome.TimedOut, "import_deadline");
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && error is not OutOfMemoryException)
                    {
                        verification = new(LegacyAccountCheckOutcome.UnexpectedError, error.GetType().Name);
                    }
                }
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
            var enabled = verification.Outcome == LegacyAccountCheckOutcome.Verified;
            var code = AccountCheckCode(verification.Outcome);
            if (!enabled)
            {
                // Codes only: provider answers and exception text can echo credentials.
                _logger?.LogWarning(
                    "Imported {ProviderId} account left off after its connection check: {Outcome} ({Detail})",
                    provider, code, SafeDetail(verification.Detail));
            }
            result.Add(provider, new(id, new(provider, enabled, AccountCheckReason(provider, verification.Outcome), code)));
        }
        return result;
    }

    internal static string AccountCheckCode(LegacyAccountCheckOutcome outcome) => outcome switch
    {
        LegacyAccountCheckOutcome.Verified => "verified",
        LegacyAccountCheckOutcome.SignInRejected => "sign_in_rejected",
        LegacyAccountCheckOutcome.SignInIncomplete => "sign_in_incomplete",
        LegacyAccountCheckOutcome.RateLimited => "rate_limited",
        LegacyAccountCheckOutcome.TimedOut => "timed_out",
        LegacyAccountCheckOutcome.Unreachable => "unreachable",
        LegacyAccountCheckOutcome.NotConfirmed => "not_confirmed",
        LegacyAccountCheckOutcome.CheckUnavailable => "check_unavailable",
        _ => "unexpected_error"
    };

    private string AccountCheckReason(string providerId, LegacyAccountCheckOutcome outcome)
    {
        var name = ProviderAccountNames.DefaultName(providerId, _registry) ?? providerId;
        return outcome switch
        {
            LegacyAccountCheckOutcome.Verified => "Connection verified; account enabled.",
            LegacyAccountCheckOutcome.SignInRejected =>
                $"{name} rejected the saved sign-in; it has probably expired. Sign in to {name} again in Sources → Accounts.",
            LegacyAccountCheckOutcome.SignInIncomplete =>
                $"The saved {name} sign-in is missing a required value, so the account is off. Sign in to {name} again in Sources → Accounts.",
            LegacyAccountCheckOutcome.RateLimited =>
                $"{name} asked Allstarr to slow down, so the account is off for now. Wait a few minutes, then press Test in Sources → Accounts.",
            LegacyAccountCheckOutcome.TimedOut =>
                $"{name} took too long to answer, so the account is off for now. Press Test in Sources → Accounts to try again.",
            LegacyAccountCheckOutcome.Unreachable =>
                $"{name} could not be reached, so the account is off for now. Press Test in Sources → Accounts to try again.",
            LegacyAccountCheckOutcome.NotConfirmed =>
                $"{name} did not confirm the saved sign-in, so the account is off for now. Press Test in Sources → Accounts; if it still fails, sign in to {name} again.",
            LegacyAccountCheckOutcome.CheckUnavailable =>
                $"Allstarr cannot check this {name} account automatically, so it is off. Check it in Sources → Accounts, then turn it on.",
            _ =>
                $"Something went wrong while checking the {name} account, so it is off. Press Test in Sources → Accounts to try again."
        };
    }

    // Built-in reason codes are short words; anything else may be free text from a service and is not logged.
    private static string SafeDetail(string? detail) =>
        detail is { Length: > 0 and <= 64 } && detail.All(item => char.IsAsciiLetterOrDigit(item) || item is '_' or '-' or '.')
            ? detail : "other";
}
