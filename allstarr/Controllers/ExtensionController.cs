using allstarr.Core.Artwork;
using allstarr.Providers.Extensions;
using Microsoft.AspNetCore.Mvc;
using allstarr.Filters;
using allstarr.Services.Common;
using allstarr.Core.Storage;
using allstarr.Core.Extensions;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/extensions")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class ExtensionController(
    ExtensionManager extensionManager,
    ExtensionControlPlaneService controlPlane,
    ExtensionRuntimeCoordinator? runtime,
    ILogger<ExtensionController> logger) : ControllerBase
{
    private readonly ExtensionManager _extensionManager = extensionManager;
    private readonly ExtensionControlPlaneService _controlPlane = controlPlane;
    private readonly ExtensionRuntimeCoordinator? _runtime = runtime;
    private readonly ILogger<ExtensionController> _logger = logger;

    [HttpGet("registries")]
    public async Task<IActionResult> ListRegistries(CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        var registries = await _controlPlane.ListRegistriesAsync(cancellationToken);
        return Ok(registries.Select(RegistryResponse));
    }

    [HttpPost("registries")]
    public async Task<IActionResult> AddRegistry([FromBody] RegistryRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        try
        {
            await _extensionManager.ValidateStoreRegistryAsync(request.RegistryUrl ?? string.Empty, cancellationToken);
            var registry = await _controlPlane.AddRegistryAsync(
                new ExtensionRegistryInput(request.Name ?? string.Empty, request.RegistryUrl ?? string.Empty, request.Enabled),
                cancellationToken);
            return Ok(RegistryResponse(registry));
        }
        catch (ArgumentException exception) { return BadRequest(new { error = exception.Message }); }
        catch (InvalidDataException exception) { return BadRequest(new { error = exception.Message }); }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new
            {
                error = "Registry validation timed out. Check that the URL points directly to a reachable JSON document."
            });
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "Failed to validate extension registry {RegistryUrl}", request.RegistryUrl);
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error = "Registry could not be reached. Check the URL and try again."
            });
        }
    }

    [HttpPatch("registries/{registryId:guid}")]
    public async Task<IActionResult> SetRegistryEnabled(
        Guid registryId,
        [FromBody] RegistryStateRequest request,
        CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () => Ok(RegistryResponse(
            await _controlPlane.SetRegistryEnabledAsync(
                registryId, request.Enabled, request.ExpectedRevision, cancellationToken))));
    }

    [HttpDelete("registries/{registryId:guid}")]
    public async Task<IActionResult> RemoveRegistry(
        Guid registryId,
        [FromQuery] long expectedRevision,
        CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () =>
        {
            await _controlPlane.RemoveRegistryAsync(registryId, expectedRevision, cancellationToken);
            return Ok(new { success = true, message = "Extension registry removed." });
        });
    }

    [HttpGet("packages")]
    public async Task<IActionResult> ListPackages([FromQuery] string? extensionId, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        var packages = await _controlPlane.ListPackagesAsync(extensionId, cancellationToken);
        var nothingNew = await _controlPlane.AskingNothingNewAsync(packages, cancellationToken);
        return Ok(packages.Select(item => PackageResponse(item, nothingNew.Contains(item.Id))));
    }

    [HttpGet("packages/{packageId:guid}/permissions")]
    public async Task<IActionResult> ListPermissions(Guid packageId, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () =>
        {
            var reviews = await _controlPlane.ListPermissionReviewsAsync(packageId, cancellationToken);
            return Ok(reviews.Select(item => new
            {
                item.Id,
                item.ExtensionPackageId,
                item.PermissionKind,
                item.PermissionValue,
                item.Required,
                decision = item.Decision.ToString().ToLowerInvariant(),
                item.ReviewedByUserId,
                item.CreatedAt,
                item.ReviewedAt,
                item.Revision
            }));
        });
    }

    [HttpGet("packages/{packageId:guid}/icon")]
    public async Task<IActionResult> PackageIcon(Guid packageId, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        var package = (await _controlPlane.ListPackagesAsync(cancellationToken: cancellationToken))
            .SingleOrDefault(item => item.Id == packageId);
        return package == null ? NotFound() : ServePackageIcon(package);
    }

    [HttpGet("providers/{extensionId}/icon")]
    [ListenerAccess]
    public async Task<IActionResult> ProviderIcon(string extensionId, CancellationToken cancellationToken)
    {
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession)
            return Unauthorized(new { error = "Authentication required" });
        var icon = await ProviderArtworkResolver.ResolveExtensionIconAsync(_controlPlane, extensionId, cancellationToken);
        return icon == null ? NotFound() : PhysicalFile(icon.File.PhysicalPath!, icon.ContentType);
    }

    private IActionResult ServePackageIcon(ExtensionPackageRecord package)
    {
        var icon = ExtensionPackageIcon.Resolve(package);
        return icon is { } resolved ? PhysicalFile(resolved.Path, resolved.ContentType) : NotFound();
    }

    [HttpPost("packages/{packageId:guid}/review")]
    public async Task<IActionResult> ReviewPermissions(
        Guid packageId,
        [FromBody] PermissionReviewRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAdministrator(out var session, out var error)) return error!;
        if (!session.AllstarrUserId.HasValue)
            return Conflict(new { error = "The administrator session is not linked to an Allstarr user." });
        return await ControlPlaneAsync(async () =>
        {
            var package = await _controlPlane.ReviewAsync(
                packageId,
                session.AllstarrUserId.Value,
                request.ExpectedRevision,
                request.Decisions.Select(item => new ExtensionPermissionDecisionInput(
                    item.Kind ?? string.Empty, item.Value ?? string.Empty, item.Approved)).ToList(),
                cancellationToken);
            return Ok(PackageResponse(package));
        });
    }

    [HttpPost("packages/{packageId:guid}/activate")]
    public async Task<IActionResult> Activate(Guid packageId, [FromBody] RevisionRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () => Ok(PackageResponse(_runtime == null
            ? await _controlPlane.ActivateAsync(packageId, request.ExpectedRevision, cancellationToken)
            : await _runtime.ActivateAsync(packageId, request.ExpectedRevision, cancellationToken))));
    }

    // Stages the version the last update replaced. Its review and activation are the ones every update takes.
    [HttpPost("packages/{packageId:guid}/go-back")]
    public async Task<IActionResult> GoBack(Guid packageId, [FromBody] RevisionRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () => Ok(PackageResponse(
            await _controlPlane.StageGoingBackAsync(packageId, request.ExpectedRevision, cancellationToken))));
    }

    /// <summary>Whether an extension updates itself: the switch on its own card.</summary>
    [HttpPut("packages/{packageId:guid}/updates")]
    public async Task<IActionResult> SetUpdatesItself(
        Guid packageId, [FromBody] ExtensionUpdatesRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        if (request.Enabled && OutsideInstallBoundary() is { } refused) return refused;
        return await ControlPlaneAsync(async () => Ok(PackageResponse(await _controlPlane.SetUpdatesItselfAsync(
            packageId, request.Enabled, request.ExpectedRevision, cancellationToken))));
    }

    /// <summary>Whether an extension installed from a catalog from now on updates itself.</summary>
    [HttpGet("updates")]
    public async Task<IActionResult> NewExtensionUpdates(CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return Ok(new { newExtensions = await _controlPlane.UpdatesNewExtensionsAsync(cancellationToken) });
    }

    [HttpPut("updates")]
    public async Task<IActionResult> SetNewExtensionUpdates(
        [FromBody] NewExtensionUpdatesRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetAdministrator(out var session, out var error)) return error!;
        if (request.NewExtensions && OutsideInstallBoundary() is { } refused) return refused;
        await _controlPlane.SetUpdatesNewExtensionsAsync(request.NewExtensions, session.AllstarrUserId, cancellationToken);
        return Ok(new { newExtensions = request.NewExtensions });
    }

    // Letting an extension update itself installs later versions without anybody there, so turning it on takes what an
    // install takes. Turning it off is always possible.
    private ObjectResult? OutsideInstallBoundary() => _extensionManager.RemoteInstallEnabled ||
        _extensionManager.IsTrustedInstallClient(HttpContext.Connection.RemoteIpAddress)
        ? null
        : StatusCode(StatusCodes.Status403Forbidden, new
        {
            error = "Like installing an extension, this can only be turned on from this server or a trusted admin network."
        });

    [HttpPost("packages/{packageId:guid}/retry")]
    public async Task<IActionResult> Retry(Guid packageId, [FromBody] RevisionRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        try
        {
            return await ControlPlaneAsync(async () => Ok(PackageResponse(
                await _extensionManager.RetryExtensionAsync(packageId, request.ExpectedRevision,
                    _extensionManager.IsTrustedInstallClient(HttpContext.Connection.RemoteIpAddress), cancellationToken))));
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "The registry or package could not be reached. Try again shortly." });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout,
                new { error = "Package retrieval timed out. Try again shortly." });
        }
        catch (InvalidDataException)
        {
            return BadRequest(new { error = "The registry did not return a valid extension catalog." });
        }
    }

    [HttpPost("packages/{packageId:guid}/permissions/revoke")]
    public async Task<IActionResult> RevokePermissionGrants(
        Guid packageId,
        [FromBody] RevisionRequest request,
        CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () => Ok(PackageResponse(_runtime == null
                ? await _controlPlane.ResetPermissionsForReviewAsync(
                    packageId, request.ExpectedRevision, cancellationToken)
                : await _runtime.ResetPermissionsForReviewAsync(
                    packageId, request.ExpectedRevision, cancellationToken))));
    }

    [HttpGet("packages/{packageId:guid}/session")]
    public async Task<IActionResult> SignedSessionStatus(Guid packageId, CancellationToken cancellationToken = default, [FromQuery] Guid? accountId = null)
    {
        if (RequireAdministrator() is { } error) return error;
        if (_runtime == null) return Conflict(new { error = "The extension runtime is unavailable." });
        return await ControlPlaneAsync(async () => Ok(await _runtime.SignedSessionStatusAsync(packageId, cancellationToken, accountId)));
    }

    [HttpPost("packages/{packageId:guid}/session/start")]
    public async Task<IActionResult> StartSignedSession(
        Guid packageId, [FromBody] SignedSessionStartRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        if (_runtime == null) return Conflict(new { error = "The extension runtime is unavailable." });
        return await ControlPlaneAsync(async () => Ok(await _runtime.StartSignedSessionVerificationAsync(
            packageId, request.ExpectedRevision, cancellationToken, request.AccountId, request.Manual, request.Supporter)));
    }

    [HttpPost("packages/{packageId:guid}/session/grant")]
    public async Task<IActionResult> CompleteSignedSession(
        Guid packageId, [FromBody] SignedSessionGrantRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        if (_runtime == null) return Conflict(new { error = "The extension runtime is unavailable." });
        if (string.IsNullOrWhiteSpace(request.Grant)) return BadRequest(new { error = "A session grant is required." });
        return await ControlPlaneAsync(async () => Ok(await _runtime.CompleteSignedSessionGrantAsync(
            packageId, request.ExpectedRevision, request.Grant, cancellationToken, request.AccountId)));
    }

    [HttpPost("packages/{packageId:guid}/session/supporter")]
    public Task<IActionResult> SendSupporterCode(Guid packageId, [FromBody] SupporterSignInRequest request, CancellationToken cancellationToken) =>
        SupporterStepAsync(runtime => runtime.SendSupporterCodeAsync(packageId, request.ExpectedRevision, request.Email, cancellationToken, request.AccountId));

    [HttpPost("packages/{packageId:guid}/session/supporter/code")]
    public Task<IActionResult> CompleteSupporterCode(Guid packageId, [FromBody] SupporterSignInRequest request, CancellationToken cancellationToken) =>
        SupporterStepAsync(runtime => runtime.CompleteSupporterCodeAsync(packageId, request.ExpectedRevision, request.Code, cancellationToken, request.AccountId));

    [HttpDelete("packages/{packageId:guid}/session/supporter")]
    public Task<IActionResult> CancelSupporterCode(Guid packageId, [FromBody] SupporterSignInRequest request, CancellationToken cancellationToken) =>
        SupporterStepAsync(runtime => runtime.CancelSupporterCodeAsync(packageId, request.ExpectedRevision, request.Forget, cancellationToken, request.AccountId));

    private async Task<IActionResult> SupporterStepAsync(Func<ExtensionRuntimeCoordinator, Task<ExtensionSessionView>> step)
    {
        if (RequireAdministrator() is { } error) return error;
        if (_runtime == null) return Conflict(new { error = "The extension runtime is unavailable." });
        return await ControlPlaneAsync(async () => Ok(await step(_runtime)));
    }

    [HttpDelete("packages/{packageId:guid}/session")]
    public async Task<IActionResult> ClearSignedSession(
        Guid packageId, [FromBody] RevisionRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        if (_runtime == null) return Conflict(new { error = "The extension runtime is unavailable." });
        return await ControlPlaneAsync(async () => Ok(await _runtime.ClearSignedSessionAsync(
            packageId, request.ExpectedRevision, cancellationToken, request.AccountId)));
    }

    [HttpPost("packages/{packageId:guid}/disable")]
    public async Task<IActionResult> DisablePackage(Guid packageId, [FromBody] RevisionRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () =>
        {
            if (_runtime == null)
                await _controlPlane.DisableAsync(packageId, request.ExpectedRevision, cancellationToken);
            else
                await _runtime.DisableAsync(packageId, request.ExpectedRevision, cancellationToken);
            return NoContent();
        });
    }

    [HttpDelete("packages/{packageId:guid}")]
    public async Task<IActionResult> UninstallPackage(
        Guid packageId, [FromBody] RevisionRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        if (_runtime == null) return Conflict(new { error = "The extension runtime is unavailable." });
        return await ControlPlaneAsync(async () => Ok(PackageResponse(await _runtime.UninstallAsync(
            packageId, request.ExpectedRevision, cancellationToken))));
    }

    [HttpGet("logs")]
    public async Task<IActionResult> ListLogs(
        [FromQuery] Guid? packageId,
        [FromQuery] string? extensionId,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (RequireAdministrator() is { } error) return error;
        return await ControlPlaneAsync(async () =>
        {
            var logs = await _controlPlane.ListLogsAsync(packageId, extensionId, limit, cancellationToken);
            return Ok(logs.Select(item => new
            {
                item.Id,
                item.ExtensionPackageId,
                item.ExtensionId,
                item.Level,
                item.EventCode,
                item.Message,
                summary = ExtensionLogSummary(item.EventCode, item.Message),
                category = "extension",
                item.CorrelationId,
                item.CreatedAt
            }));
        });
    }

    [HttpGet("store")]
    public async Task<IActionResult> GetStoreExtensions(CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } error) return error;
        var catalog = await _extensionManager.FetchStoreCatalogAsync(cancellationToken);
        return Ok(catalog);
    }

    [HttpPost("install")]
    public async Task<IActionResult> InstallExtension([FromBody] InstallRequest request, CancellationToken cancellationToken)
    {
        if (RequireAdministrator() is { } authError) return authError;
        var trustedAdminRequest = _extensionManager.IsTrustedInstallClient(HttpContext.Connection.RemoteIpAddress);
        if (!_extensionManager.RemoteInstallEnabled && !trustedAdminRequest)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                message = "Extension installation is available on this server and trusted admin networks. This request came from outside that boundary; an operator can explicitly set Extensions:AllowRemoteInstall=true to allow it."
            });
        }

        var downloadUrl = request.DownloadUrl;
        var sha256 = request.Sha256;
        var registryId = request.RegistryId;
        if (string.IsNullOrWhiteSpace(downloadUrl) && !string.IsNullOrWhiteSpace(request.Id))
        {
            var catalog = await _extensionManager.FetchStoreCatalogAsync(cancellationToken);
            var item = catalog.Items.FirstOrDefault(item => item.Id.Equals(request.Id, StringComparison.OrdinalIgnoreCase));
            downloadUrl = item?.DownloadUrl;
            sha256 = item?.Sha256;
            registryId = item?.RegistryId;
        }

        if (string.IsNullOrEmpty(downloadUrl) || string.IsNullOrWhiteSpace(sha256))
        {
            return BadRequest(new { success = false, message = "A package URL/store ID and mandatory SHA-256 checksum are required." });
        }

        try
        {
            if (registryId.HasValue)
            {
                var catalog = await _extensionManager.FetchStoreCatalogAsync(cancellationToken);
                var matchesRegistry = catalog.Items.Any(item => item.RegistryId == registryId &&
                    item.DownloadUrl.Equals(downloadUrl, StringComparison.Ordinal) &&
                    item.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase));
                if (!matchesRegistry)
                    return BadRequest(new { success = false, message = "The package URL and checksum do not match the selected registry." });
            }
            var package = await _extensionManager.StageExtensionAsync(
                downloadUrl, sha256, registryId, trustedAdminRequest, cancellationToken);
            return Accepted(new
            {
                success = true,
                packageId = package.Id,
                package.ExtensionId,
                package.Version,
                state = package.State.ToString().ToLowerInvariant(),
                package.Revision,
                message = package.State == ExtensionPackageState.ReviewRequired
                    ? "Package verified and staged. Review its permissions before activation."
                    : "Package verified and staged for explicit activation."
            });
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or UnauthorizedAccessException or ExtensionSdkValidationException)
        {
            return BadRequest(new { success = false, message = exception.Message });
        }
    }

    private IActionResult? RequireAdministrator() =>
        TryGetAdministrator(out _, out var error) ? null : error;

    private async Task<IActionResult> ControlPlaneAsync(Func<Task<IActionResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception exception) when (IsControlPlaneException(exception))
        {
            return ControlPlaneError(exception);
        }
    }

    private static bool IsControlPlaneException(Exception exception) => exception is
        KeyNotFoundException or
        DbUpdateConcurrencyException or
        ExtensionRegistryInUseException or
        UnauthorizedAccessException or
        ArgumentException or
        InvalidOperationException or
        ExtensionSdkValidationException or
        TimeoutException;

    private bool TryGetAdministrator(out AdminAuthSession session, out IActionResult? error)
    {
        session = null!;
        error = null;
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession current)
        {
            error = Unauthorized(new { error = "Authentication required" });
            return false;
        }
        if (!current.IsAdministrator)
        {
            error = StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator access required" });
            return false;
        }
        session = current;
        return true;
    }

    private IActionResult ControlPlaneError(Exception exception) => exception switch
    {
        KeyNotFoundException => NotFound(new { error = exception.Message }),
        DbUpdateConcurrencyException => Conflict(new { error = "The extension resource changed before this update." }),
        ExtensionRegistryInUseException registryInUse => Conflict(new
        {
            error = registryInUse.Message,
            code = "registry_in_use",
            dependencies = registryInUse.Dependencies.Select(item => new
            {
                item.PackageId,
                item.ExtensionId,
                item.DisplayName,
                item.Version,
                state = item.State.ToString().ToLowerInvariant()
            })
        }),
        UnauthorizedAccessException => StatusCode(StatusCodes.Status403Forbidden, new { error = exception.Message }),
        TimeoutException => StatusCode(StatusCodes.Status503ServiceUnavailable,
            new { error = "The extension session is busy. Try again shortly." }),
        ArgumentException or InvalidOperationException or ExtensionSdkValidationException =>
            BadRequest(new { error = exception.Message }),
        _ => throw exception
    };

    private static object RegistryResponse(ExtensionRegistryRecord item) => new
    {
        item.Id,
        item.Name,
        item.RegistryUrl,
        item.Enabled,
        item.CreatedAt,
        item.UpdatedAt,
        item.Revision
    };

    private static object PackageResponse(ExtensionPackageRecord item) => PackageResponse(item, false);

    private static object PackageResponse(ExtensionPackageRecord item, bool asksNothingNew)
    {
        ExtensionSdkManifest? manifest = null;
        try { manifest = ExtensionSdkV1.ParseManifest(item.ManifestJson); }
        catch (ExtensionSdkValidationException) { }
        var hasPackageIcon = !string.IsNullOrWhiteSpace(manifest?.IconPath) ||
            new[] { "icon.png", "icon.jpg", "icon.jpeg", "icon.webp" }
                .Any(candidate => System.IO.File.Exists(Path.Combine(item.PackagePath, candidate)));
        return new
        {
            item.Id,
            item.RegistryId,
            item.PreviousPackageId,
            item.ExtensionId,
            item.DisplayName,
            item.Version,
            item.SdkVersion,
            item.Sha256,
            lifecycle = item.State.ToString().ToLowerInvariant(),
            installed = item.State is ExtensionPackageState.Active or ExtensionPackageState.Disabled,
            active = item.State == ExtensionPackageState.Active,
            permissionReviewRequired = item.State == ExtensionPackageState.ReviewRequired,
            // Only the list of packages works this out; a single package answers false, and the dashboard reads that as unknown.
            asksNothingNew,
            hasPermissions = manifest?.Permissions.Count > 0,
            description = manifest?.Description,
            author = manifest?.Author,
            iconUrl = hasPackageIcon ? $"/api/admin/extensions/packages/{item.Id}/icon" : null,
            settings = manifest?.Settings,
            capabilities = manifest?.Capabilities
                .Select(capability => capability.Kind.ToString().ToLowerInvariant())
                .Distinct()
                .ToArray(),
            qualityOptions = manifest?.QualityOptions,
            requiredRuntimeFeatures = manifest?.RequiredRuntimeFeatures,
            compatibility = manifest?.Compatibility,
            usesSignedSession = manifest?.SignedSession != null,
            state = item.State.ToString().ToLowerInvariant(),
            kept = item.KeptAt.HasValue,
            item.HeldVersion,
            item.HeldVersionFailed,
            item.UpdatesItself,
            goingBack = item.State is ExtensionPackageState.Staged or ExtensionPackageState.ReviewRequired &&
                        ExtensionControlPlaneService.IsGoingBack(item),
            item.FailureCode,
            item.StagedAt,
            item.ReviewedAt,
            item.ActivatedAt,
            item.DisabledAt,
            item.Revision
        };
    }

    private static string ExtensionLogSummary(string? eventCode, string? message)
    {
        var code = eventCode?.Trim().ToLowerInvariant();
        if (code == "runtime.log" && !string.IsNullOrWhiteSpace(message))
            return RuntimeLogSummary(message);

        return code switch
        {
            "package.staged" => "Extension package staged",
            "package.reviewed" => "Extension permissions reviewed",
            "package.activated" => "Extension activated",
            "package.retry-staged" => "Extension retry prepared",
            "package.disabled" => "Extension disabled",
            "package.uninstalled" => "Extension uninstalled",
            "package.superseded" => "Previous extension version uninstalled",
            "package.kept" => "Previous extension version kept to go back to",
            "package.went-back" => "Extension went back to its previous version",
            "update.started" => "Extension update started",
            "update.switched-on" => "Extension updates itself",
            "update.switched-off" => "Extension no longer updates itself",
            "package.contents-removed" => "Previous extension version files removed",
            "package.cleanup-pending" => "Extension files await cleanup",
            "package.rollback" or "package.rolled_back" => "Extension rolled back",
            "session.started" => "Extension sign-in started",
            "session.granted" => "Extension sign-in completed",
            "session.cleared" => "Extension sign-in cleared",
            "session.failed" => "Extension sign-in failed",
            "runtime.started" => "Extension runtime started",
            "runtime.stopped" => "Extension runtime stopped",
            "runtime.failed" => "Extension runtime failed",
            null or "" => "Extension event",
            _ => string.Join(' ', code.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => char.ToUpperInvariant(part[0]) + part[1..]))
        };
    }

    private static string RuntimeLogSummary(string message)
    {
        var value = message.Trim();
        var badResponse = Regex.Match(value,
            "^(?<operation>[A-Za-z][A-Za-z0-9]*) bad response (?<status>[1-5][0-9]{2})$",
            RegexOptions.CultureInvariant);
        if (!badResponse.Success) return value;

        var operation = badResponse.Groups["operation"].Value switch
        {
            "performSearchSync" => "Provider search",
            "performGetTrackSync" => "Track lookup",
            "performGetAlbumSync" => "Album lookup",
            "performGetArtistSync" => "Artist lookup",
            "performLyricsSync" => "Lyrics lookup",
            "performDownloadSync" => "Download",
            _ => "Extension request"
        };
        return $"{operation} failed ({badResponse.Groups["status"].Value})";
    }
}

public class InstallRequest
{
    public string Id { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public Guid? RegistryId { get; set; }
}

public sealed class SignedSessionGrantRequest : RevisionRequest
{
    public string Grant { get; set; } = "";
}

public sealed class RegistryRequest
{
    public string? Name { get; set; }
    public string? RegistryUrl { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class RegistryStateRequest
{
    public bool Enabled { get; set; }
    public long ExpectedRevision { get; set; }
}

public sealed class ExtensionUpdatesRequest : RevisionRequest
{
    public bool Enabled { get; set; }
}

public sealed class NewExtensionUpdatesRequest
{
    public bool NewExtensions { get; set; }
}

public class RevisionRequest
{
    public Guid? AccountId { get; set; }
    public long ExpectedRevision { get; set; }
}

public sealed class SignedSessionStartRequest : RevisionRequest
{
    // Opens the verification page for the administrator instead of handing the sign-in to the sign-in helper.
    public bool Manual { get; set; }

    // Opens the service's page for a supporter's email, also while the connection is signed in.
    public bool Supporter { get; set; }
}

public sealed class SupporterSignInRequest : RevisionRequest
{
    // Left out to use the email the last supporter sign-in was made with.
    public string? Email { get; set; }
    public string? Code { get; set; }

    // Also drops the email that was kept.
    public bool Forget { get; set; }
}

public sealed class PermissionReviewRequest : RevisionRequest
{
    public IReadOnlyList<PermissionDecisionRequest> Decisions { get; set; } = [];
}

public sealed class PermissionDecisionRequest
{
    public string? Kind { get; set; }
    public string? Value { get; set; }
    public bool Approved { get; set; }
}
