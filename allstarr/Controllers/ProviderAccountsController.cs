using allstarr.Core.Caching;
using allstarr.Providers.ListenBrainz;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Identity;
using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Middleware;
using allstarr.Services.Admin;
using allstarr.Providers.Extensions;
using allstarr.Core.Providers;
using allstarr.Providers.Tidal;
using allstarr.Core.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/provider-accounts")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed partial class ProviderAccountsController : ControllerBase
{
    private const int MaximumListenerAccounts = 100;

    private readonly IDbContextFactory<AllstarrDbContext> _contextFactory;
    private readonly EncryptedSecretStore _secretStore;
    private readonly IApplicationCache _cache;
    private readonly ProviderAccountOptions _accountOptions;
    private readonly IProviderRegistry? _providerRegistry;

    public ProviderAccountsController(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        EncryptedSecretStore secretStore,
        IApplicationCache cache,
        ProviderAccountOptions managementOptions,
        IProviderRegistry? providerRegistry = null)
    {
        _contextFactory = contextFactory;
        _secretStore = secretStore;
        _cache = cache;
        _accountOptions = managementOptions;
        _providerRegistry = providerRegistry;
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(out var session, out var error))
        {
            return error!;
        }

        if (GetManagementAccessError(session) is { } accessError)
        {
            return accessError;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var query = CanManageAllAccounts(session)
            ? context.ProviderAccounts.AsNoTracking()
            : context.ProviderAccounts.AsNoTracking().Where(account => session.AllstarrUserId.HasValue &&
                (account.OwnerUserId == session.AllstarrUserId || account.OwnerUserId == null));

        var accounts = (await query
            .OrderBy(item => item.ProviderId)
            .ThenBy(item => item.DisplayName)
            .ToListAsync(cancellationToken))
            .Where(item => !ProviderAccountSettings.IsRemoved(item))
            .ToList();
        var secretIds = accounts
            .Where(item => item.SecretReferenceId.HasValue)
            .Select(item => item.SecretReferenceId!.Value)
            .ToList();
        var secrets = await context.SecretReferences.AsNoTracking()
            .Where(item => secretIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var userIds = accounts
            .SelectMany(item => new[] { item.OwnerUserId, item.CreatedByUserId })
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .Distinct()
            .ToArray();
        var users = userIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await context.Users.AsNoTracking()
                .Where(item => userIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.DisplayName, cancellationToken);
        var audienceUsers = CanManageAllAccounts(session)
            ? await ReadListenerSummariesAsync(context, cancellationToken)
            : [];
        var configurations = await ReadAccountConfigurationsAsync(
            accounts.Where(account => CanManageAccount(account, session) && account.SecretReferenceId.HasValue &&
                                      secrets.TryGetValue(account.SecretReferenceId.Value, out var secret) &&
                                      !secret.RevokedAt.HasValue)
                .ToList(),
            cancellationToken);
        var overviews = HttpContext?.RequestServices?.GetService<ProviderAccountOverviewReader>() is { } reader
            ? await reader.ReadAsync(accounts, cancellationToken)
            : new Dictionary<Guid, ProviderAccountOverviewReader.Entry>();
        return Ok(new
        {
            listenersCanConnectOwnAccounts = _accountOptions.ListenersCanConnectOwnAccounts,
            audienceUsers,
            accounts = accounts.Select(account => AccountResponse(
                account,
                account.SecretReferenceId.HasValue &&
                secrets.TryGetValue(account.SecretReferenceId.Value, out var secret)
                    ? secret
                    : null,
                account.OwnerUserId.HasValue ? users.GetValueOrDefault(account.OwnerUserId.Value) : null,
                account.CreatedByUserId.HasValue ? users.GetValueOrDefault(account.CreatedByUserId.Value) : null,
                configurations.GetValueOrDefault(account.Id),
                CanChangeAudience(account, session),
                CanManageAccount(account, session),
                overviews.GetValueOrDefault(account.Id)?.Overview))
        });
    }

    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateProviderAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(out var session, out var error))
        {
            return error!;
        }

        if (GetManagementAccessError(session) is { } accessError)
        {
            return accessError;
        }

        if (!session.IsAdministrator && !_accountOptions.ListenersCanConnectOwnAccounts)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "An administrator has turned off new Personal account connections."
            });

        if (!TryNormalizeRequest(
                request,
                session,
                CanManageAllAccounts(session),
                out var normalized,
                out var validationError))
        {
            return BadRequest(new { error = validationError });
        }

        // A signed extension has one connection; who may use it is its audience, not a second sign-in.
        if (UsesSignedSession(normalized.ProviderId))
        {
            await using var existing = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var connections = await existing.ProviderAccounts.AsNoTracking()
                .Where(item => item.ProviderId == normalized.ProviderId)
                .ToListAsync(cancellationToken);
            if (connections.Any(item => !ProviderAccountSettings.IsRemoved(item)))
                return Conflict(new { error = "This extension already has its connection. Change who can use it instead." });
        }

        var scopeValidationError = await ValidateAccountScopeAsync(normalized, cancellationToken);
        if (scopeValidationError != null)
        {
            return BadRequest(new { error = scopeValidationError });
        }

        if (!session.IsAdministrator)
        {
            await using var saved = await _contextFactory.CreateDbContextAsync(cancellationToken);
            if (await saved.ProviderAccounts.CountAsync(item => item.OwnerUserId == session.AllstarrUserId, cancellationToken) >= MaximumListenerAccounts)
                return BadRequest(new { error = "You have as many accounts as Allstarr keeps for one person. Remove one you don't use first." });
        }

        if (request.Secret is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } supplied &&
            await ValidateScrobbleAddressAsync(session, normalized.ProviderId, supplied, null, cancellationToken) is { } addressError)
            return BadRequest(new { error = addressError });

        byte[]? normalizedSecret = null;
        if (request.Secret is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } suppliedSecret &&
            !TryNormalizeProviderSecret(normalized.ProviderId, suppliedSecret, out normalizedSecret))
            return BadRequest(new { error = "Enter a Musixmatch user token or Debug Info containing a valid [UserToken]." });
        if (normalizedSecret != null && normalized.ProviderId == TidalProvider.StableProviderId)
        {
            var tidal = await NormalizeTidalSecretAsync(session.AllstarrUserId, normalizedSecret, cancellationToken);
            if (tidal.Error != null) return BadRequest(new { error = tidal.Error });
            normalizedSecret = tidal.Secret;
        }

        var now = DateTimeOffset.UtcNow;
        var account = new ProviderAccountRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = normalized.OwnerUserId,
            CreatedByUserId = session.AllstarrUserId,
            ProviderId = normalized.ProviderId,
            DisplayName = normalized.DisplayName,
            Enabled = false,
            CreatedAt = now,
            UpdatedAt = now
        };
        await using (var context = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            context.ProviderAccounts.Add(account);
            await context.SaveChangesAsync(cancellationToken);
        }

        SecretReferenceInfo? storedSecret = null;
        try
        {
            if (normalizedSecret != null)
            {
                var secretBytes = normalizedSecret;
                storedSecret = await _secretStore.StoreAsync(
                    account.OwnerUserId,
                    $"provider-account:{account.ProviderId}:{account.Id:N}",
                    secretBytes,
                    cancellationToken: cancellationToken);
                account.SecretReferenceId = storedSecret.Id;
                account.SettingsJson = PublicSettingsJson(account.ProviderId, secretBytes);
            }

            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var persisted = await context.ProviderAccounts.SingleAsync(
                item => item.Id == account.Id,
                cancellationToken);
            persisted.SecretReferenceId = account.SecretReferenceId;
            persisted.SettingsJson = account.SettingsJson;
            persisted.Enabled = request.Enabled;
            persisted.UpdatedAt = DateTimeOffset.UtcNow;
            persisted.Revision++;
            AddAudit(
                context,
                session,
                "provider-account.created",
                "succeeded",
                new { accountId = persisted.Id, persisted.ProviderId, scope = persisted.Scope.ToString() });
            await context.SaveChangesAsync(cancellationToken);
            RequestCheck(persisted);
            return CreatedAtAction(
                nameof(List),
                AccountResponse(
                    persisted,
                    storedSecret == null
                        ? null
                        : new SecretReferenceRecord
                        {
                            Id = storedSecret.Id,
                            UserId = storedSecret.UserId,
                            Purpose = storedSecret.Purpose,
                            ActiveVersion = storedSecret.ActiveVersion,
                            UpdatedAt = storedSecret.UpdatedAt,
                            RevokedAt = storedSecret.Revoked ? storedSecret.UpdatedAt : null
                        },
                    normalized.OwnerUserId == session.AllstarrUserId ? session.UserName : null,
                    session.UserName,
                    canChangeAudience: CanChangeAudience(persisted, session)));
        }
        catch
        {
            await RemoveUnfinishedAccountAsync(account.Id, storedSecret);
            throw;
        }
    }

    private async Task RemoveUnfinishedAccountAsync(Guid accountId, SecretReferenceInfo? storedSecret)
    {
        if (storedSecret != null)
        {
            try
            {
                await _secretStore.RevokeAsync(
                    storedSecret.Id,
                    new SecretAccessContext(
                        storedSecret.UserId,
                        storedSecret.Purpose,
                        AllowShared: storedSecret.UserId == null),
                    CancellationToken.None);
            }
            catch
            {
                // Preserve the original failure. Revoked-orphan cleanup is best effort.
            }
        }

        await using var cleanup = await _contextFactory.CreateDbContextAsync(CancellationToken.None);
        var orphan = await cleanup.ProviderAccounts.SingleOrDefaultAsync(item => item.Id == accountId, CancellationToken.None);
        if (orphan != null)
        {
            cleanup.ProviderAccounts.Remove(orphan);
            await cleanup.SaveChangesAsync(CancellationToken.None);
        }
    }

    [HttpPut("{accountId:guid}/secret")]
    public async Task<IActionResult> ReplaceSecret(
        Guid accountId,
        [FromBody] ReplaceProviderSecretRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(out var session, out var error))
        {
            return error!;
        }

        if (GetManagementAccessError(session) is { } accessError)
        {
            return accessError;
        }

        if (request.Secret.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return BadRequest(new { error = "Secret is required" });
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ApplyManagementScope(context.ProviderAccounts, session).SingleOrDefaultAsync(
            item => item.Id == accountId,
            cancellationToken);
        if (account == null)
        {
            return NotFound();
        }

        var bytes = await MergeProviderSecretAsync(account, request.Secret, cancellationToken);
        if (account.ProviderId.Equals("musixmatch", StringComparison.OrdinalIgnoreCase))
        {
            using var replacement = JsonDocument.Parse(bytes);
            if (!TryNormalizeProviderSecret(account.ProviderId, replacement.RootElement, out bytes))
                return BadRequest(new { error = "Enter a Musixmatch user token or Debug Info containing a valid [UserToken]." });
        }
        if (account.ProviderId == TidalProvider.StableProviderId)
        {
            var tidal = await NormalizeTidalSecretAsync(session.AllstarrUserId, bytes, cancellationToken);
            if (tidal.Error != null) return BadRequest(new { error = tidal.Error });
            bytes = tidal.Secret!;
        }
        using var merged = JsonDocument.Parse(bytes);
        if (await ValidateScrobbleAddressAsync(session, account.ProviderId, merged.RootElement, account, cancellationToken) is { } addressError)
            return BadRequest(new { error = addressError });
        var expectedRevision = account.Revision;
        var expectedOwner = account.OwnerUserId;
        var expectedProvider = account.ProviderId;
        var expectedReference = account.SecretReferenceId;
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await context.Entry(account).ReloadAsync(cancellationToken);
        if (context.Entry(account).State == EntityState.Detached || account.Revision != expectedRevision ||
            account.OwnerUserId != expectedOwner || account.ProviderId != expectedProvider || account.SecretReferenceId != expectedReference)
            return Conflict(new { error = "The account changed. Refresh before replacing its credentials." });
        var secret = await _secretStore.StoreWithinTransactionAsync(
            context, account.OwnerUserId,
            $"provider-account:{account.ProviderId}:{account.Id:N}",
            bytes, account.SecretReferenceId, cancellationToken);
        account.SecretReferenceId = secret.Id;
        var settings = System.Text.Json.Nodes.JsonNode.Parse(PublicSettingsJson(account.ProviderId, bytes))!.AsObject();
        var previousSettings = System.Text.Json.Nodes.JsonNode.Parse(account.SettingsJson)?.AsObject();
        foreach (var key in new[] { "__extensionSessionSource", "__extensionSessionRemoved" })
            if (previousSettings?[key] is { } value) settings[key] = value.DeepClone();
        account.SettingsJson = settings.ToJsonString();
        account.UpdatedAt = DateTimeOffset.UtcNow;
        account.Revision++;
        AddAudit(
            context,
            session,
            "provider-account.secret-replaced",
            "succeeded",
            new { accountId = account.Id, account.ProviderId, secretVersion = secret.ActiveVersion });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await InvalidateAccountCacheAsync(account.Id);
        RequestCheck(account);
        return Ok(new
        {
            accountId = account.Id,
            account.Revision,
            secret = new
            {
                configured = true,
                version = secret.ActiveVersion,
                keyId = secret.KeyId,
                updatedAt = secret.UpdatedAt
            }
        });
    }

    [HttpDelete("{accountId:guid}")]
    public async Task<IActionResult> Revoke(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(out var session, out var error))
        {
            return error!;
        }

        if (GetManagementAccessError(session) is { } accessError)
        {
            return accessError;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ApplyManagementScope(context.ProviderAccounts, session).SingleOrDefaultAsync(
            item => item.Id == accountId,
            cancellationToken);
        if (account == null)
        {
            return NotFound();
        }

        ProviderAccountRemoval.MarkRemoved(account, UsesSignedSession(account.ProviderId), DateTimeOffset.UtcNow);
        if (account.SecretReferenceId.HasValue)
        {
            await _secretStore.RevokeAsync(
                account.SecretReferenceId.Value,
                SecretAccess(account),
                cancellationToken);
        }

        AddAudit(
            context,
            session,
            "provider-account.revoked",
            "succeeded",
            new { accountId = account.Id, account.ProviderId });
        await context.SaveChangesAsync(cancellationToken);
        await ProviderAccountRemoval.DeleteIfUnreferencedAsync(context, account, cancellationToken);
        await InvalidateAccountCacheAsync(account.Id);
        return NoContent();
    }

    // Account changes are checked straight away instead of waiting for the next scheduled sweep.
    private void RequestCheck(ProviderAccountRecord account)
    {
        HttpContext?.RequestServices?.GetService<IProviderCheckRequests>()?.Request(account.ProviderId, account.Id);
        HttpContext?.RequestServices?.GetService<RuntimeSettingsChangeSignal>()?.Publish();
    }

    [HttpPatch("{accountId:guid}")]
    public async Task<IActionResult> SetEnabled(
        Guid accountId,
        [FromBody] SetProviderAccountEnabledRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(out var session, out var error)) return error!;
        if (GetManagementAccessError(session) is { } accessError) return accessError;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ApplyManagementScope(context.ProviderAccounts, session).SingleOrDefaultAsync(
            item => item.Id == accountId, cancellationToken);
        if (account == null) return NotFound();
        if (request.ExpectedRevision.HasValue && request.ExpectedRevision.Value != account.Revision)
            return Conflict(new { error = "The provider account changed. Reload and try again." });
        if (request.Enabled)
        {
            var settings = System.Text.Json.Nodes.JsonNode.Parse(account.SettingsJson)?.AsObject();
            if (settings?["__extensionSessionRemoved"]?.GetValue<bool>() == true)
                return BadRequest(new { error = "This connection was removed. Add a new one in Sources → Accounts." });
            if (!account.SecretReferenceId.HasValue && !UsesSignedSession(account.ProviderId))
                return BadRequest(new { error = "Configure the credential before enabling this account." });
            var revoked = account.SecretReferenceId.HasValue && await context.SecretReferences.AsNoTracking().AnyAsync(
                item => item.Id == account.SecretReferenceId.Value && item.RevokedAt != null, cancellationToken);
            if (revoked) return BadRequest(new { error = "This credential was revoked. Replace it before enabling the account." });
        }

        account.Enabled = request.Enabled;
        account.UpdatedAt = DateTimeOffset.UtcNow;
        account.Revision++;
        AddAudit(context, session, request.Enabled ? "provider-account.enabled" : "provider-account.disabled",
            "succeeded", new { accountId = account.Id, account.ProviderId });
        await context.SaveChangesAsync(cancellationToken);
        await InvalidateAccountCacheAsync(account.Id);
        RequestCheck(account);
        return Ok(AccountResponse(account, null, canChangeAudience: CanChangeAudience(account, session)));
    }

    [HttpPut("{accountId:guid}/audience")]
    public async Task<IActionResult> UpdateAudience(
        Guid accountId,
        [FromBody] UpdateProviderAccountAudienceRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(out var session, out var error)) return error!;
        if (GetManagementAccessError(session) is { } accessError) return accessError;
        if (!session.IsAdministrator) return ManagementForbidden();
        if (!TryAccountScope(request.Scope, out var scope))
            return BadRequest(new { error = "Choose Personal or Shared access." });

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ApplyManagementScope(context.ProviderAccounts, session)
            .SingleOrDefaultAsync(item => item.Id == accountId, cancellationToken);
        if (account == null) return NotFound();
        if (!CanChangeAudience(account, session))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "An administrator must change access for a connection assigned to you."
            });
        if (request.ExpectedRevision.HasValue && request.ExpectedRevision.Value != account.Revision)
            return Conflict(new { error = "The provider account changed. Reload and try again." });

        if (!SupportedAudiences(account.ProviderId).Contains(scope))
            return BadRequest(new { error = $"This provider does not support {scope} access for all its account capabilities." });

        UserRecord? owner = null;
        if (scope == ProviderAccountScope.Personal)
        {
            var ownerUserId = request.OwnerUserId ?? session.AllstarrUserId;
            owner = ownerUserId.HasValue
                ? await context.Users.AsNoTracking().SingleOrDefaultAsync(
                    item => item.Id == ownerUserId && item.Enabled,
                    cancellationToken)
                : null;
            if (owner == null) return BadRequest(new { error = "Choose an active user for this audience." });
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (account.SecretReferenceId.HasValue)
            await _secretStore.RebindOwnerWithinTransactionAsync(
                context,
                account.SecretReferenceId.Value,
                SecretAccess(account),
                owner?.Id,
                cancellationToken);
        account.OwnerUserId = owner?.Id;
        account.UpdatedAt = DateTimeOffset.UtcNow;
        account.Revision++;
        AddAudit(context, session, "provider-account.audience-updated", "succeeded", new
        {
            accountId = account.Id,
            account.ProviderId,
            audience = scope.ToString(),
            account.OwnerUserId
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await InvalidateAccountCacheAsync(account.Id);
        RequestCheck(account);
        return Ok(AccountResponse(account, null, owner?.DisplayName,
            canChangeAudience: CanChangeAudience(account, session)));
    }

    private async Task<int> InvalidateAccountCacheAsync(Guid accountId) =>
        await _cache.DeleteByPatternAsync(
            CacheKeyBuilder.BuildProviderPlaylistDiscoveryAccountPattern(accountId)) +
        await _cache.DeleteByPatternAsync(
            CacheKeyBuilder.BuildMediaAssetDescriptorAccountPattern(accountId));

    private bool TryGetSession(
        out AdminAuthSession session,
        out IActionResult? error)
    {
        session = null!;
        error = null;
        if (HttpContext.AdminSession() is { } current)
        {
            session = current;
            return true;
        }

        error = Unauthorized(new { error = "Authentication required" });
        return false;
    }

    private bool TryNormalizeRequest(
        CreateProviderAccountRequest request,
        AdminAuthSession session,
        bool canManageAllAccounts,
        out NormalizedAccountRequest normalized,
        out string? error)
    {
        normalized = default;
        error = null;
        var providerId = request.ProviderId?.Trim().ToLowerInvariant();
        var displayName = request.DisplayName?.Trim();
        if (string.IsNullOrWhiteSpace(providerId) || !ProviderIdPattern().IsMatch(providerId))
        {
            error = "ProviderId must use lowercase letters, numbers, and single hyphens";
            return false;
        }

        if (string.IsNullOrWhiteSpace(displayName))
            displayName = ProviderAccountNames.DefaultName(providerId, _providerRegistry);

        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 200)
        {
            error = "DisplayName is required and must be at most 200 characters";
            return false;
        }

        if (!TryAccountScope(request.Scope, out var scope))
        {
            error = "Scope must be Personal or Shared";
            return false;
        }
        if (!canManageAllAccounts && scope != ProviderAccountScope.Personal)
        {
            error = "Only administrators can create Shared accounts";
            return false;
        }
        var ownerUserId = scope == ProviderAccountScope.Shared ? null
            : canManageAllAccounts ? request.OwnerUserId ?? session.AllstarrUserId : session.AllstarrUserId;
        if (scope == ProviderAccountScope.Personal && !ownerUserId.HasValue)
        {
            error = "A verified user is required for a Personal account";
            return false;
        }
        normalized = new(providerId, displayName, scope, ownerUserId);
        return true;
    }

    private static bool TryAccountScope(string value, out ProviderAccountScope scope) =>
        Enum.TryParse(value, true, out scope) && Enum.IsDefined(scope) &&
        string.Equals(value.Trim(), scope.ToString(), StringComparison.OrdinalIgnoreCase);

    private async Task<string?> ValidateAccountScopeAsync(
        NormalizedAccountRequest request,
        CancellationToken cancellationToken)
    {
        if (!SupportedAudiences(request.ProviderId).Contains(request.Scope))
            return $"This provider does not support {request.Scope} access for all its account capabilities.";
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (request.Scope == ProviderAccountScope.Shared)
        {
            return request.OwnerUserId == null
                ? null
                : "Shared accounts cannot have an owner";
        }

        if (!request.OwnerUserId.HasValue)
        {
            return "User accounts require an owner";
        }

        var ownerIsActive = await context.Users.AsNoTracking().AnyAsync(
            item => item.Id == request.OwnerUserId.Value &&
                    item.Enabled,
            cancellationToken);
        return ownerIsActive
            ? null
            : "The selected account owner is unavailable";
    }

    private bool UsesSignedSession(string providerId) =>
        _providerRegistry != null && _providerRegistry.TryGet(providerId, out var provider) && provider!.UsesSignedSession;

    private ProviderAccountScope[] SupportedAudiences(string providerId) =>
        ProviderAccountAudiences.Supported(_providerRegistry, providerId);

    private string SharingDescription(string providerId) =>
        ProviderAccountAudiences.Description(_providerRegistry, providerId);

    private static bool CanManageAllAccounts(AdminAuthSession session) => session.IsAdministrator;

    private static bool CanManageAccount(ProviderAccountRecord account, AdminAuthSession session) =>
        session.IsAdministrator || session.AllstarrUserId.HasValue &&
        account.OwnerUserId == session.AllstarrUserId;

    private static bool CanChangeAudience(ProviderAccountRecord account, AdminAuthSession session) =>
        session.IsAdministrator;

    private IActionResult? GetManagementAccessError(AdminAuthSession session)
    {
        if (!CanManageAllAccounts(session) &&
            !session.AllstarrUserId.HasValue)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "The backend identity is not linked to an Allstarr user."
            });
        }

        return null;
    }

    private IQueryable<ProviderAccountRecord> ApplyManagementScope(
        IQueryable<ProviderAccountRecord> query,
        AdminAuthSession session) => CanManageAllAccounts(session)
            ? query
            : query.Where(account => session.AllstarrUserId.HasValue && account.OwnerUserId == session.AllstarrUserId);

    private IActionResult ManagementForbidden() =>
        StatusCode(StatusCodes.Status403Forbidden, new
        {
            error = "Provider account management is restricted to administrators."
        });

    private void AddAudit(
        AllstarrDbContext context,
        AdminAuthSession session,
        string action,
        string outcome,
        object details)
    {
        var correlationId = HttpContext.Items[CorrelationMiddleware.HttpContextItemKey]?.ToString()
                            ?? HttpContext.TraceIdentifier;
        context.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = session.AllstarrUserId,
            Category = "provider-account",
            Action = action,
            Outcome = outcome,
            CorrelationId = correlationId,
            DetailsJson = JsonSerializer.Serialize(details),
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private object AccountResponse(
        ProviderAccountRecord account,
        SecretReferenceRecord? secret,
        string? ownerDisplayName = null,
        string? creatorDisplayName = null,
        AccountConfigurationSummary? configuration = null,
        bool canChangeAudience = false,
        bool canManage = true,
        ProviderAccountOverview? overview = null) => new
        {
            account.Id,
            account.ProviderId,
            displayName = ProviderAccountNames.DisplayName(account, _providerRegistry),
            customLabel = ProviderAccountNames.CustomLabel(account, _providerRegistry),
            sourceDisplayName = SourceDisplayName(account, canManage ? creatorDisplayName : null),
            scope = account.Scope.ToString(),
            account.OwnerUserId,
            ownerDisplayName,
            createdByUserId = canManage ? account.CreatedByUserId : null,
            creatorDisplayName = canManage ? creatorDisplayName : null,
            account.Enabled,
            account.Revision,
            canChangeAudience,
            supportedAudiences = SupportedAudiences(account.ProviderId).Select(scope => scope.ToString()),
            sharingDescription = SharingDescription(account.ProviderId),
            canManage,
            configuration = configuration?.Values ?? new Dictionary<string, JsonElement>(),
            configuredFields = configuration?.ConfiguredFields ?? [],
            secret = new
            {
                configured = account.SecretReferenceId.HasValue,
                version = secret?.ActiveVersion,
                updatedAt = secret?.UpdatedAt,
                revoked = secret?.RevokedAt.HasValue ?? false
            },
            account.CreatedAt,
            account.UpdatedAt,
            // What Sources shows for this connection, from stored checks and the stored sign-in only.
            summary = overview?.Summary,
            working = overview?.Working ?? [],
            failing = overview?.Failing ?? [],
            checkedAt = overview?.CheckedAt,
            session = overview?.Session is { } signIn
                ? new { state = signIn.State, expiresAt = signIn.ExpiresAt, renewsAutomatically = signIn.RenewsAutomatically }
                : null,
            sessionRenewedAt = overview?.Session?.RenewedAt,
            leftover = overview?.Leftover ?? false,
            leftoverReason = overview?.LeftoverReason,
            // Made by Allstarr for an installed extension, not added by a person.
            automatic = ExtensionAccountLeftovers.IsAutomatic(account),
            // When the service rate-limited the account and nothing else fails: when Allstarr uses it again.
            retryAt = overview?.RetryAt
        };

    private async Task<Dictionary<Guid, AccountConfigurationSummary>> ReadAccountConfigurationsAsync(
        IReadOnlyList<ProviderAccountRecord> accounts,
        CancellationToken cancellationToken)
    {
        var summaries = new Dictionary<Guid, AccountConfigurationSummary>();
        var configuredAccounts = accounts.Where(item => item.SecretReferenceId.HasValue)
            .Select(account => (Account: account, Definition: AccountFields(account.ProviderId)))
            .Where(item => item.Definition.Fields.Count > 0 || item.Definition.Origin == ProviderOrigin.BuiltIn)
            .ToList();
        await _secretStore.ReadManyAsync(
            configuredAccounts.Select(item => (item.Account.SecretReferenceId!.Value, SecretAccess(item.Account))).ToArray(),
            (index, plaintext) =>
            {
                var (account, (fields, origin)) = configuredAccounts[index];
                if (fields.Count == 0)
                {
                    // A built-in service that declares no fields still stores its sign-in under their names, and the
                    // dashboard only needs those names to say "Stored" instead of "Not set".
                    try
                    {
                        using var stored = JsonDocument.Parse(plaintext);
                        if (stored.RootElement.ValueKind != JsonValueKind.Object) return;
                        summaries[account.Id] = new AccountConfigurationSummary(new Dictionary<string, JsonElement>(),
                            stored.RootElement.EnumerateObject().Where(item => HasValue(item.Value))
                                .Select(item => JsonNamingPolicy.CamelCase.ConvertName(item.Name)).ToArray());
                    }
                    catch (JsonException) { }
                    return;
                }
                using var document = JsonDocument.Parse(plaintext);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return;

                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                var configured = new List<string>();
                foreach (var setting in fields)
                {
                    if (!TryGetSettingValue(document.RootElement, setting.Key, origin, out var value) || !HasValue(value)) continue;
                    configured.Add(setting.Key);
                    if (setting.ValueKind != ProviderSettingValueKind.Secret)
                        values[setting.Key] = value.Clone();
                }

                summaries[account.Id] = new AccountConfigurationSummary(values, configured);
            },
            cancellationToken);

        return summaries;
    }

    private async Task<byte[]> MergeProviderSecretAsync(
        ProviderAccountRecord account,
        JsonElement replacement,
        CancellationToken cancellationToken)
    {
        if (account.ProviderId.Equals("musixmatch", StringComparison.OrdinalIgnoreCase) &&
            replacement.ValueKind == JsonValueKind.Object && account.SecretReferenceId.HasValue &&
            (!TryGetSettingValue(replacement, "userToken", ProviderOrigin.BuiltIn, out var token) || !HasValue(token)))
        {
            using var saved = await _secretStore.OpenAsync(account.SecretReferenceId.Value, SecretAccess(account), cancellationToken);
            using var currentSecret = JsonDocument.Parse(saved.Value);
            var retained = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in new[] { "userToken", "appVersion", "appBuild" })
            {
                if (field != "userToken" && TryGetSettingValue(replacement, field, ProviderOrigin.BuiltIn, out var supplied))
                    retained[field] = supplied.Clone();
                else if (TryGetSettingValue(currentSecret.RootElement, field, ProviderOrigin.BuiltIn, out var existing))
                    retained[field] = existing.Clone();
            }
            return JsonSerializer.SerializeToUtf8Bytes(retained);
        }
        var (fields, origin) = AccountFields(account.ProviderId);
        if (replacement.ValueKind != JsonValueKind.Object || !account.SecretReferenceId.HasValue || fields.Count == 0)
            return Encoding.UTF8.GetBytes(replacement.GetRawText());
        var compatible = ListenBrainzServiceEndpoint.IsCompatibleTarget(account.ProviderId);
        var secretKeys = fields.Where(item => item.ValueKind == ProviderSettingValueKind.Secret || compatible)
            .Select(item => item.Key).ToArray();
        if (secretKeys.Length == 0) return Encoding.UTF8.GetBytes(replacement.GetRawText());

        using var lease = await _secretStore.OpenAsync(
            account.SecretReferenceId.Value,
            SecretAccess(account),
            cancellationToken);
        using var current = JsonDocument.Parse(lease.Value);
        if (current.RootElement.ValueKind != JsonValueKind.Object)
            return Encoding.UTF8.GetBytes(replacement.GetRawText());

        var values = replacement.EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value.Clone(), origin == ProviderOrigin.BuiltIn
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var key in secretKeys)
        {
            if ((!values.TryGetValue(key, out var value) || key != "baseUrl" && !HasValue(value)) &&
                TryGetSettingValue(current.RootElement, key, origin, out var existing))
            {
                values[key] = existing.Clone();
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(values);
    }

    private (IReadOnlyList<ProviderSettingDescriptor> Fields, ProviderOrigin Origin) AccountFields(string providerId)
    {
        if (ListenBrainzServiceEndpoint.IsCompatibleTarget(providerId))
            return ([new("token", ProviderSettingValueKind.Secret, ProviderSettingScope.ProviderAccount, "Token", required: true),
                new("baseUrl", ProviderSettingValueKind.Text, ProviderSettingScope.ProviderAccount, "Listening address", required: providerId != "listenbrainz")], ProviderOrigin.BuiltIn);
        return _providerRegistry != null && _providerRegistry.TryGet(providerId, out var provider) && provider != null
            ? (provider.Settings, provider.Origin) : ([], ProviderOrigin.BuiltIn);
    }

    private async Task<string?> ValidateScrobbleAddressAsync(AdminAuthSession session, string providerId, JsonElement configuration,
        ProviderAccountRecord? account, CancellationToken token)
    {
        if (!ListenBrainzServiceEndpoint.IsCompatibleTarget(providerId)) return null;
        Uri address;
        try { address = ListenBrainzServiceEndpoint.FromSecret(configuration, providerId); }
        catch (InvalidOperationException) { return "Use a listening service base URL with HTTPS, or HTTP on a private address or intranet host name."; }

        // Allstarr can reach devices at home that a listener can't, so an administrator decides which of them it sends plays to.
        // An account that has its address already keeps it.
        if (CanManageAllAccounts(session) || !ListenBrainzServiceEndpoint.IsAtHome(address) || await SavedScrobbleAddressAsync(account, token) == address)
            return null;
        await using var db = await _contextFactory.CreateDbContextAsync(token);
        return session.AllstarrUserId is { } user && await ProblemAlertService.DestinationPermittedAsync(db, user, address, token) ? null
            : $"This address is on the home network. Ask an administrator to add {address.Authority} under Settings → Alerts → Allowed hosts.";
    }

    private async Task<Uri?> SavedScrobbleAddressAsync(ProviderAccountRecord? account, CancellationToken token)
    {
        if (account?.SecretReferenceId is not { } reference) return null;
        using var saved = await _secretStore.OpenAsync(reference, SecretAccess(account), token);
        using var current = JsonDocument.Parse(saved.Value);
        try { return ListenBrainzServiceEndpoint.FromSecret(current.RootElement, account.ProviderId); }
        catch (InvalidOperationException) { return null; }
    }

    private static bool TryNormalizeProviderSecret(string providerId, JsonElement configuration, out byte[] bytes)
    {
        bytes = Encoding.UTF8.GetBytes(configuration.GetRawText());
        if (!providerId.Equals("musixmatch", StringComparison.OrdinalIgnoreCase)) return true;
        if (!MusixmatchCredential.TryRead(bytes, out var credential)) return false;
        bytes = credential.ToSecretBytes();
        return true;
    }

    private string PublicSettingsJson(string providerId, byte[] configuration) =>
        _providerRegistry != null && _providerRegistry.TryGet(providerId, out var provider) && provider != null
            ? ProviderAccountSettings.Project(provider, configuration)
            : ProviderAccountSettings.Empty;

    private static SecretAccessContext SecretAccess(ProviderAccountRecord account) =>
        new(account.OwnerUserId, $"provider-account:{account.ProviderId}:{account.Id:N}",
            AllowShared: account.OwnerUserId == null);

    private static bool TryGetSettingValue(JsonElement value, string key, ProviderOrigin origin, out JsonElement setting)
    {
        if (value.TryGetProperty(key, out setting)) return true;
        if (origin == ProviderOrigin.BuiltIn)
            foreach (var property in value.EnumerateObject())
                if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    setting = property.Value;
                    return true;
                }
        setting = default;
        return false;
    }

    private static bool HasValue(JsonElement value) =>
        value.ValueKind != JsonValueKind.Null &&
        (value.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(value.GetString()));

    private sealed record AccountConfigurationSummary(
        IReadOnlyDictionary<string, JsonElement> Values,
        IReadOnlyList<string> ConfiguredFields);

    private string SourceDisplayName(ProviderAccountRecord account, string? creatorDisplayName)
    {
        var name = ProviderAccountNames.DisplayName(account, _providerRegistry);
        return string.IsNullOrWhiteSpace(creatorDisplayName)
            ? name
            : $"{name} · {creatorDisplayName}";
    }

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderIdPattern();

    public sealed class CreateProviderAccountRequest
    {
        public string? ProviderId { get; set; }
        public string? DisplayName { get; set; }
        public string Scope { get; set; } = nameof(ProviderAccountScope.Personal);
        public Guid? OwnerUserId { get; set; }
        public bool Enabled { get; set; } = true;
        public JsonElement? Secret { get; set; }
    }

    public sealed class SetProviderAccountEnabledRequest
    {
        public bool Enabled { get; set; }
        public long? ExpectedRevision { get; set; }
    }

    public sealed class UpdateProviderAccountAudienceRequest
    {
        public string Scope { get; set; } = nameof(ProviderAccountScope.Personal);
        public Guid? OwnerUserId { get; set; }
        public long? ExpectedRevision { get; set; }
    }

    public sealed class ReplaceProviderSecretRequest
    {
        public JsonElement Secret { get; set; }
    }

    private readonly record struct NormalizedAccountRequest(
        string ProviderId,
        string DisplayName,
        ProviderAccountScope Scope,
        Guid? OwnerUserId);
}
