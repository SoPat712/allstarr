using allstarr.Core.Configuration;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/onboarding")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed partial class OnboardingController(
    OnboardingStateService onboarding,
    LegacyEnvMigrationService legacyMigration) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken = default)
    {
        if (!TryGetAdminScope(out _, out var userId, out var error))
        {
            return error!;
        }

        return Ok(await CreateResponseAsync(
            await onboarding.GetAsync(userId, cancellationToken),
            alreadyCompleted: false,
            cancellationToken));
    }

    public sealed record AcknowledgeImportRequest(Guid ImportId);

    /// <summary>Marks the version 2 import's result as read, so the dashboard stops pointing at it.</summary>
    [HttpPost("legacy-import/acknowledge")]
    public async Task<IActionResult> AcknowledgeImport([FromBody] AcknowledgeImportRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetAdminScope(out _, out var userId, out var error)) return error!;
        if (!await legacyMigration.AcknowledgeAsync(request.ImportId, userId, cancellationToken))
            return NotFound(new { error = "No import with this id has a result to acknowledge.", code = "import_not_found" });
        return Ok(await CreateResponseAsync(await onboarding.GetAsync(userId, cancellationToken), false, cancellationToken));
    }

    public sealed record SetupStepRequest(string StepId, string Action, long ExpectedRevision);

    [HttpPost("step")]
    public async Task<IActionResult> SetStep([FromBody] SetupStepRequest request, CancellationToken cancellationToken = default)
    {
        if (!TryGetAdminScope(out var session, out var userId, out var error)) return error!;
        try
        {
            var state = await onboarding.SetStepAsync(userId, request.StepId, request.Action,
                request.ExpectedRevision, $"onboarding:{session.SessionId}", cancellationToken);
            return Ok(await CreateResponseAsync(state, false, cancellationToken));
        }
        catch (OnboardingStateException exception)
        {
            return Conflict(new { error = exception.Message, code = exception.Code });
        }
    }

    [HttpPost("complete")]
    public async Task<IActionResult> Complete(CancellationToken cancellationToken = default)
    {
        if (!TryGetAdminScope(out var session, out var userId, out var error))
        {
            return error!;
        }

        var current = await onboarding.GetAsync(userId, cancellationToken);
        try
        {
            var completed = await onboarding.CompleteAsync(
                    userId,
                $"onboarding:{session.SessionId}",
                cancellationToken);
            return Ok(await CreateResponseAsync(
                completed,
                    current.Completed,
                cancellationToken));
        }
        catch (OnboardingStateException exception)
        {
            return Conflict(new { error = exception.Message, code = exception.Code });
        }
    }

    [HttpPost("reopen")]
    public async Task<IActionResult> Reopen(CancellationToken cancellationToken = default)
    {
        if (!TryGetAdminScope(out var session, out var userId, out var error))
        {
            return error!;
        }

        try
        {
            var state = await onboarding.ReopenAsync(userId, $"onboarding:{session.SessionId}", cancellationToken);
            return Ok(await CreateResponseAsync(state, false, cancellationToken));
        }
        catch (OnboardingStateException exception)
        {
            return Conflict(new { error = exception.Message, code = exception.Code });
        }
    }

    private async Task<object> CreateResponseAsync(
        OnboardingStateSnapshot state,
        bool alreadyCompleted,
        CancellationToken cancellationToken)
    {
        var migration = await legacyMigration.GetStatusAsync(cancellationToken);
        var libraryIndex = await SubsonicAccessAsync(cancellationToken);
        return new
        {
            completed = state.Completed,
            setupOpen = state.SetupOpen,
            shouldRedirectToSetup = state.ShouldRedirectToSetup,
            schemaVersion = state.SchemaVersion,
            completedSteps = state.CompletedSteps,
            skippedSteps = state.SkippedSteps,
            steps = state.Steps,
            completionSource = state.CompletionSource,
            completedAt = state.CompletedAt,
            reopenedAt = state.ReopenedAt,
            revision = state.Revision,
            recoveryNotices = state.RecoveryNotices,
            alreadyCompleted,
            migration = new
            {
                migration.Available,
                migration.Completed,
                migration.FirstRun,
                migration.LastAppliedAt,
                // Old settings are within reach (a mounted file or the container environment): the guide opens on them.
                SourcePresent = HttpContext?.RequestServices?.GetService<MountedLegacyEnvironment>()?.IsAvailable == true,
                // What the last import did, kept across restarts; null before any import.
                migration.LastResult,
                // An import ran by itself and nobody has acknowledged its result yet.
                migration.NeedsReview,
                // Parts of the old settings an import without an administrator left for an administrator's import.
                migration.WaitingForAdministrator
            },
            // Subsonic only (null otherwise): whether the library index can read the signed-in listener's library.
            libraryIndex
        };
    }

    private async Task<allstarr.Core.Matching.SubsonicLibraryAccessStatus?> SubsonicAccessAsync(CancellationToken cancellationToken)
    {
        var services = HttpContext?.RequestServices;
        if (services?.GetService<BackendSelectionAuthority>() is not { } backend ||
            services.GetService<Microsoft.EntityFrameworkCore.IDbContextFactory<allstarr.Core.Storage.AllstarrDbContext>>() is not { } factory ||
            !TryGetAdminScope(out _, out var userId, out _))
            return null;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await allstarr.Core.Matching.SubsonicLibraryAccessStatus.ReadAsync(db, backend.Type.ToString(), userId, cancellationToken);
    }

    private bool TryGetAdminScope(
        out AdminAuthSession session,
        out Guid userId,
        out IActionResult? error)
    {
        session = null!;
        userId = Guid.Empty;
        error = null;
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession current)
        {
            error = Unauthorized(new { error = "Authentication required" });
            return false;
        }

        if (!current.IsAdministrator)
        {
            error = StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Administrator access required" });
            return false;
        }

        if (current.AllstarrUserId is not { } linkedUserId)
        {
            error = Conflict(new
            {
                error = "The administrator session is not linked to an Allstarr user.",
                code = "user_required"
            });
            return false;
        }

        session = current;
        userId = linkedUserId;
        return true;
    }
}
