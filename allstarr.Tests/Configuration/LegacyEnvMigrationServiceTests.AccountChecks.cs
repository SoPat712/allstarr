using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    private const string CheckSecret = "fixture-private-arl";

    [Theory]
    [InlineData(LegacyAccountCheckOutcome.SignInRejected, "sign_in_rejected", "Deezer rejected the saved sign-in; it has probably expired. Sign in to Deezer again in Sources → Accounts.")]
    [InlineData(LegacyAccountCheckOutcome.SignInIncomplete, "sign_in_incomplete", "The saved Deezer sign-in is missing a required value, so the account is off. Sign in to Deezer again in Sources → Accounts.")]
    [InlineData(LegacyAccountCheckOutcome.RateLimited, "rate_limited", "Deezer asked Allstarr to slow down, so the account is off for now. Wait a few minutes, then press Test in Sources → Accounts.")]
    [InlineData(LegacyAccountCheckOutcome.TimedOut, "timed_out", "Deezer took too long to answer, so the account is off for now. Press Test in Sources → Accounts to try again.")]
    [InlineData(LegacyAccountCheckOutcome.Unreachable, "unreachable", "Deezer could not be reached, so the account is off for now. Press Test in Sources → Accounts to try again.")]
    [InlineData(LegacyAccountCheckOutcome.NotConfirmed, "not_confirmed", "Deezer did not confirm the saved sign-in, so the account is off for now. Press Test in Sources → Accounts; if it still fails, sign in to Deezer again.")]
    [InlineData(LegacyAccountCheckOutcome.CheckUnavailable, "check_unavailable", "Allstarr cannot check this Deezer account automatically, so it is off. Check it in Sources → Accounts, then turn it on.")]
    [InlineData(LegacyAccountCheckOutcome.UnexpectedError, "unexpected_error", "Something went wrong while checking the Deezer account, so it is off. Press Test in Sources → Accounts to try again.")]
    public async Task AccountCheck_EachFailureNamesItsCauseKeepsTheAccountOffAndLogsOnlyCodes(
        LegacyAccountCheckOutcome outcome, string code, string reason)
    {
        var logger = new CheckLogger();
        var service = CreateService(verifier: new OutcomeVerifier(() => new(outcome, "probe_failed")), logger: logger);

        var check = await ApplyDeezerAsync(service);

        Assert.False(check.Enabled);
        Assert.Equal(code, check.Code);
        Assert.Equal(reason, check.Reason);
        Assert.DoesNotContain("Integrations", check.Reason);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("deezer", warning.Values["ProviderId"]);
        Assert.Equal(code, warning.Values["Outcome"]);
        Assert.Equal("probe_failed", warning.Values["Detail"]);
        await AssertAccountStoredAsync(enabled: false);
        await AssertSecretNeverSurfacesAsync(logger);
    }

    [Fact]
    public async Task AccountCheck_VerifiedAccountIsEnabledWithAStableCodeAndNoWarning()
    {
        var logger = new CheckLogger();
        var service = CreateService(verifier: new OutcomeVerifier(() => new(LegacyAccountCheckOutcome.Verified)), logger: logger);

        var check = await ApplyDeezerAsync(service);

        Assert.True(check.Enabled);
        Assert.Equal("verified", check.Code);
        Assert.Equal("Connection verified; account enabled.", check.Reason);
        Assert.Empty(logger.Entries);
        await AssertAccountStoredAsync(enabled: true);
        await AssertSecretNeverSurfacesAsync(logger);
    }

    [Fact]
    public async Task AccountCheck_CrashingCheckReportsAnUnexpectedErrorWithoutItsMessage()
    {
        var logger = new CheckLogger();
        var service = CreateService(verifier: new OutcomeVerifier(() =>
            throw new InvalidOperationException($"service echoed arl={CheckSecret}")), logger: logger);

        var check = await ApplyDeezerAsync(service);

        Assert.False(check.Enabled);
        Assert.Equal("unexpected_error", check.Code);
        Assert.DoesNotContain("echoed", check.Reason);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal("unexpected_error", warning.Values["Outcome"]);
        Assert.Equal(nameof(InvalidOperationException), warning.Values["Detail"]);
        await AssertAccountStoredAsync(enabled: false);
        await AssertSecretNeverSurfacesAsync(logger);
    }

    [Fact]
    public async Task AccountCheck_FreeTextDetailFromAServiceIsNotLogged()
    {
        var logger = new CheckLogger();
        var service = CreateService(verifier: new OutcomeVerifier(() =>
            new(LegacyAccountCheckOutcome.NotConfirmed, $"Bad token {CheckSecret} for user")), logger: logger);

        var check = await ApplyDeezerAsync(service);

        Assert.Equal("not_confirmed", check.Code);
        Assert.Equal("other", Assert.Single(logger.Entries).Values["Detail"]);
        await AssertSecretNeverSurfacesAsync(logger);
    }

    [Fact]
    public async Task AccountCheck_WithoutAVerifierTheAccountStaysOffAsNotCheckable()
    {
        var logger = new CheckLogger();
        var service = CreateService(logger: logger);

        var check = await ApplyDeezerAsync(service);

        Assert.False(check.Enabled);
        Assert.Equal("check_unavailable", check.Code);
        Assert.Equal("check_unavailable", Assert.Single(logger.Entries).Values["Outcome"]);
        await AssertAccountStoredAsync(enabled: false);
    }

    [Theory]
    [InlineData("account-needs-reauthentication", LegacyAccountCheckOutcome.SignInRejected)]
    [InlineData("expired_session", LegacyAccountCheckOutcome.SignInRejected)]
    [InlineData("account_needs_configuration", LegacyAccountCheckOutcome.SignInIncomplete)]
    [InlineData("rate-limited", LegacyAccountCheckOutcome.RateLimited)]
    [InlineData("upstream_http_429", LegacyAccountCheckOutcome.RateLimited)]
    [InlineData("timeout", LegacyAccountCheckOutcome.TimedOut)]
    [InlineData("unreachable", LegacyAccountCheckOutcome.Unreachable)]
    [InlineData("upstream_http_503", LegacyAccountCheckOutcome.Unreachable)]
    [InlineData("probe_failed", LegacyAccountCheckOutcome.NotConfirmed)]
    [InlineData(null, LegacyAccountCheckOutcome.NotConfirmed)]
    public void AccountCheck_FailedCapabilityReasonMapsToOneOutcome(string? reasonCode, LegacyAccountCheckOutcome expected)
    {
        var result = LegacyAccountVerifier.Classify(new(false, [Status("streaming", ProviderHealthState.Degraded, reasonCode)]));
        Assert.Equal(expected, result.Outcome);
    }

    [Fact]
    public void AccountCheck_RejectedSignInWinsOverPassingNetworkTrouble()
    {
        var result = LegacyAccountVerifier.Classify(new(false,
        [
            Status("metadata", ProviderHealthState.Degraded, "timeout"),
            Status("streaming", ProviderHealthState.Degraded, "account-needs-reauthentication"),
            Status("download", ProviderHealthState.Degraded, "rate-limited")
        ]));
        Assert.Equal(LegacyAccountCheckOutcome.SignInRejected, result.Outcome);
        Assert.Equal("account-needs-reauthentication", result.Detail);
    }

    [Fact]
    public void AccountCheck_UntestedConnectionIsIncompleteOnlyWhenASignInValueIsMissing()
    {
        var missing = Status("streaming", ProviderHealthState.Unknown, "missing_provider_account_secret") with
        {
            Configuration = ProviderConfigurationState.NeedsConfiguration
        };
        Assert.Equal(LegacyAccountCheckOutcome.SignInIncomplete,
            LegacyAccountVerifier.Classify(new(false, [missing])).Outcome);
        Assert.Equal(LegacyAccountCheckOutcome.CheckUnavailable,
            LegacyAccountVerifier.Classify(new(false, [Status("metadata", ProviderHealthState.Unknown, "probe_not_available")])).Outcome);
        Assert.Equal(LegacyAccountCheckOutcome.CheckUnavailable, LegacyAccountVerifier.Classify(new(false, [])).Outcome);
        Assert.Equal(LegacyAccountCheckOutcome.Verified,
            LegacyAccountVerifier.Classify(new(true, [Status("streaming", ProviderHealthState.Healthy, null)], SignInProven: true)).Outcome);
    }

    [Fact]
    public void AccountCheck_PassingOnlyPublicChecksNeverVerifiesTheSignIn()
    {
        var skipped = Status("streaming", ProviderHealthState.Unknown, "missing_provider_account_secret") with
        {
            Configuration = ProviderConfigurationState.NeedsConfiguration
        };
        var publicOnly = LegacyAccountVerifier.Classify(new(true, [Status("metadata", ProviderHealthState.Healthy, null), skipped]));
        Assert.Equal(LegacyAccountCheckOutcome.SignInIncomplete, publicOnly.Outcome);
        Assert.Equal(LegacyAccountCheckOutcome.CheckUnavailable,
            LegacyAccountVerifier.Classify(new(true, [Status("metadata", ProviderHealthState.Healthy, null)])).Outcome);
    }

    private async Task<LegacyAccountCheck> ApplyDeezerAsync(LegacyEnvMigrationService service)
    {
        var preview = await service.PreviewAsync(Source($"DEEZER_ARL={CheckSecret}"), Actor());
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.DoesNotContain(CheckSecret, JsonSerializer.Serialize(result));
        return Assert.Single(result.AccountChecks);
    }

    private async Task AssertAccountStoredAsync(bool enabled)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var account = await db.ProviderAccounts.SingleAsync();
        Assert.Equal(enabled, account.Enabled);
        Assert.NotNull(account.SecretReferenceId);
    }

    private async Task AssertSecretNeverSurfacesAsync(CheckLogger logger)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var import = await db.LegacyEnvImports.SingleAsync();
        Assert.DoesNotContain(CheckSecret, import.ResultJson);
        var stored = JsonSerializer.Deserialize<LegacyEnvMigrationApplyResult>(import.ResultJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.NotNull(Assert.Single(stored.AccountChecks).Code);
        var audit = await db.AuditEvents.SingleAsync(item => item.Id == import.AuditEventId);
        Assert.DoesNotContain(CheckSecret, audit.DetailsJson);
        Assert.All(logger.Entries, entry =>
        {
            Assert.DoesNotContain(CheckSecret, entry.Message);
            Assert.DoesNotContain(entry.Values.Values, value => value?.ToString()?.Contains(CheckSecret) == true);
        });
    }

    private static ProviderRuntimeStatus Status(string capability, ProviderHealthState health, string? reasonCode) => new()
    {
        Provider = "deezer",
        Capability = capability,
        IsSupported = true,
        IsEnabled = true,
        Configuration = ProviderConfigurationState.Configured,
        Health = health,
        ReasonCode = reasonCode
    };

    private sealed class OutcomeVerifier(Func<LegacyAccountVerification> verify) : ILegacyAccountVerifier
    {
        public Task<LegacyAccountVerification> VerifyAsync(string providerId, Guid accountId, ReadOnlyMemory<byte> credential,
            CancellationToken token) => Task.FromResult(verify());
    }

    private sealed record CheckLogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Values);

    private sealed class CheckLogger : ILogger<LegacyEnvMigrationService>
    {
        public List<CheckLogEntry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.ToDictionary(item => item.Key, item => item.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new(logLevel, formatter(state, exception) + exception, values));
        }
    }
}
