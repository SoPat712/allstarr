using System.Globalization;
using System.Net;
using System.Text.Json;

namespace allstarr.Core.Extensions;

/// <summary>
/// Signs a supporter in with their Ko-fi or Patreon email. The service's sign-in page asks for the email, sends a code
/// there and takes the code; these are its two requests, so the person needn't leave the dashboard. The email and the
/// code go to the service only and never into a log.
/// </summary>
internal sealed partial class ExtensionSignedSessionClient
{
    // The service sends another code after this long.
    private static readonly TimeSpan CodeSpacing = TimeSpan.FromSeconds(45);
    private const int MaximumEmailLength = 254;
    private string? _pendingChallengeId;
    private SupporterCodeStep? _supporterStep;

    private sealed record SupporterCodeStep(string Page, string ChallengeId, string Email, DateTimeOffset ResendAt);

    // Over as soon as its verification is: signed in, cancelled, run out, or replaced by another one.
    private SupporterCodeStep? SupporterStep => _supporterStep is { } step && step.Page == _pendingAuthUrl &&
        (_manualVerificationExpiresAt is not { } expiry || expiry > _timeProvider.GetUtcNow()) ? step : null;

    /// <summary>Asks the service to send a supporter their one-time code, or another one.</summary>
    /// <param name="email">Null for the email the last sign-in was made with.</param>
    internal Task<ExtensionSessionView> SendSupporterCodeAsync(string? email, CancellationToken cancellationToken) =>
        RunAdministratorAsync(async limit =>
        {
            var address = string.IsNullOrWhiteSpace(email) ? SupporterStep?.Email ?? Shared?.SignIn.SupporterEmail : email.Trim();
            if (address is not { Length: <= MaximumEmailLength } || address.LastIndexOf('@') < 1 || address.Any(char.IsControl))
                return ViewOf(Load(), "supporter_email_required");
            var step = SupporterStep is { } open && open.Email.Equals(address, StringComparison.OrdinalIgnoreCase) ? open : null;
            if (step?.ResendAt > _timeProvider.GetUtcNow()) return ViewOf(Load(), "supporter_code_wait");
            if (step == null)
            {
                var begun = await BeginVerificationAsync(limit, cancellationToken, fresh: true);
                if (begun.VerificationUrl == null) return ViewOf(Load(), begun.ReasonCode);
                if (_pendingChallengeId is not { Length: > 0 }) return EndSupporterStep("unexpected_response");
            }
            var resend = step != null;
            step ??= new(_pendingAuthUrl!, _pendingChallengeId!, address, default);
            var (response, failure) = await AskAsSupporterAsync(step.ChallengeId, resend ? "resend" : "send", new() { ["email"] = address }, limit, cancellationToken);
            if (response is { IsSuccessStatusCode: true })
            {
                _supporterStep = step with { ResendAt = _timeProvider.GetUtcNow() + CodeSpacing };
                return ViewOf(Load(), null);
            }
            // A second code that isn't sent leaves the first one good.
            if (resend && response is not { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Conflict })
                return ViewOf(Load(), response?.StatusCode == HttpStatusCode.TooManyRequests ? "supporter_code_wait" : failure ?? "supporter_code_not_sent");
            return EndSupporterStep(failure ?? response!.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "supporter_code_wait",
                HttpStatusCode.NotFound or HttpStatusCode.Conflict => "supporter_code_expired",
                >= HttpStatusCode.InternalServerError => "provider_unavailable",
                _ => "supporter_code_not_sent"
            });
        }, cancellationToken);

    /// <summary>Signs in with the code from the supporter's email.</summary>
    internal Task<ExtensionSessionView> CompleteSupporterCodeAsync(string? code, CancellationToken cancellationToken) =>
        RunAdministratorAsync(async limit =>
        {
            if (SupporterStep is not { } step) return EndSupporterStep("supporter_code_expired");
            var digits = string.Concat((code ?? "").Where(char.IsAsciiDigit));
            if (digits.Length is 0 or > 32) return ViewOf(Load(), "supporter_code_required");
            var (response, failure) = await AskAsSupporterAsync(step.ChallengeId, "confirm",
                new() { ["code"] = digits, ["remember"] = false }, limit, cancellationToken);
            if (response is not { IsSuccessStatusCode: true })
                return response?.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict
                    ? EndSupporterStep("supporter_code_expired")
                    : ViewOf(Load(), failure ?? (response!.StatusCode switch
                    {
                        HttpStatusCode.TooManyRequests => "supporter_code_attempts",
                        >= HttpStatusCode.InternalServerError => "provider_unavailable",
                        _ => "supporter_code_rejected"
                    }));
            var result = await ExchangeGrantAsync(GrantOf(response.Body), limit, cancellationToken);
            // The code is spent, whatever came of it.
            if (result.ReasonCode != null) return EndSupporterStep(result.ReasonCode is "grant_required" ? "unexpected_response" : result.ReasonCode);
            _supporterStep = null;
            Shared?.SignIn.KeepSupporterEmail(step.Email);
            return ViewOf(Load(), null);
        }, cancellationToken);

    /// <summary>Drops a code that is awaited, and with <paramref name="forget"/> the email that was kept.</summary>
    internal Task<ExtensionSessionView> CancelSupporterCodeAsync(bool forget, CancellationToken cancellationToken) =>
        RunAdministratorAsync(_ =>
        {
            if (forget) Shared?.SignIn.KeepSupporterEmail(null);
            return Task.FromResult(_supporterStep == null ? ViewOf(Load(), null) : EndSupporterStep(null));
        }, cancellationToken);

    private ExtensionSessionView EndSupporterStep(string? reasonCode)
    {
        if (_supporterStep == null || _supporterStep.Page == _pendingAuthUrl)
        {
            _pendingAuthUrl = null;
            _manualVerificationExpiresAt = null;
            _pendingShared = null;
        }
        _supporterStep = null;
        return ViewOf(Load(), reasonCode);
    }

    private async Task<(ResponseData? Response, string? Failure)> AskAsSupporterAsync(string challengeId, string action,
        Dictionary<string, object> fields, CancellationToken cancellationToken, CancellationToken callerToken)
    {
        fields["supporter_action"] = action;
        fields["challenge_id"] = challengeId;
        try
        {
            var target = new UriBuilder(Resolve(_config.Endpoints.Challenge));
            target.Path = target.Path.TrimEnd('/') + "/verify";
            var response = await SendAsync(HttpMethod.Post.Method, target.Uri, JsonSerializer.Serialize(fields), ServerHeaders(), cancellationToken);
            var code = ErrorContract.Parse(response.Body).Code;
            _logSink?.Invoke(response.IsSuccessStatusCode ? "information" : "warning", "session.supporter-code",
                $"Supporter sign-in: step={action}; status={((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}; " +
                $"answer={(code is { Length: > 0 and <= 40 } && code.All(value => char.IsAsciiLetterUpper(value) || value == '_') ? code : "none")}; retry_after={response.RetryAfterSeconds}.");
            return (response, null);
        }
        catch (Exception exception) when (!callerToken.IsCancellationRequested && exception is not (InvalidOperationException or OutOfMemoryException))
        { return (null, ExceptionReason(exception)); }
    }

    private static string? GrantOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("grant", out var grant) &&
                grant.ValueKind == JsonValueKind.String ? grant.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
