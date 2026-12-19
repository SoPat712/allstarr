using System.Text.Json;
using allstarr.Core.Jobs;

namespace allstarr.Core.Extensions;

/// <param name="ProviderId">Set for a built-in source whose session belongs to the deployment (Monochrome); such a job
/// carries no package or connection.</param>
internal sealed record ExtensionSessionVerificationRequest(Guid PackageId, long PackageRevision, string ExpiresAt, string? ProviderId = null);

public sealed class ExtensionSessionVerificationJobHandler(ExtensionRuntimeCoordinator runtime,
    allstarr.Core.Providers.Monochrome.MonochromePlaybackSession? monochrome = null) : IDurableJobHandler
{
    public const string Type = "extension.session.verify";
    public string JobType => Type;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        var request = context.Claim.Payload.Deserialize<ExtensionSessionVerificationRequest>();
        if (request?.ProviderId != null)
        {
            if (request.ProviderId != allstarr.Core.Providers.Monochrome.MonochromePlaybackSession.ProviderId || monochrome == null ||
                request.PackageId != Guid.Empty || context.Claim.ProviderAccountId != null || context.Claim.OwnerUserId != null)
                return DurableJobCompletion.Failure("session_context_invalid", "The saved browser check context is invalid.");
            return await RunAsync(() => monochrome.RenewAsync(cancellationToken), cancellationToken,
                "Monochrome's browser check could not be passed automatically. Monochrome stays unavailable until it is.");
        }
        if (request == null || request.PackageId == Guid.Empty || request.PackageRevision < 1 ||
            !DateTimeOffset.TryParse(request.ExpiresAt, out _) || context.Claim.ProviderAccountId == null)
            return DurableJobCompletion.Failure("session_context_invalid", "The saved sign-in context is invalid.");
        return await RunAsync(() => runtime.VerifyExpiredSignedSessionAsync(context.Claim, request, cancellationToken), cancellationToken,
            "The sign-in could not be checked automatically. You can still reconnect the account in Sources → Accounts.");
    }

    private static async Task<DurableJobCompletion> RunAsync(Func<Task<DurableJobCompletion>> verify, CancellationToken cancellationToken,
        string unavailable)
    {
        try { return await verify(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (TimeoutException)
        {
            return DurableJobCompletion.Retry("session_verification_timeout",
                "The automatic sign-in verifier timed out.", TimeSpan.FromMinutes(5));
        }
        catch (HttpRequestException exception) when (exception.StatusCode != null)
        {
            return DurableJobCompletion.Retry("session_verification_http_error",
                $"The automatic sign-in verifier returned HTTP {(int)exception.StatusCode.Value}.", TimeSpan.FromMinutes(5));
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return DurableJobCompletion.Retry("session_verification_callback_missing",
                "The automatic sign-in verifier did not return a usable callback.", TimeSpan.FromMinutes(5));
        }
        catch (Exception)
        {
            return DurableJobCompletion.Retry("session_verification_unavailable", unavailable, TimeSpan.FromMinutes(5));
        }
    }
}
