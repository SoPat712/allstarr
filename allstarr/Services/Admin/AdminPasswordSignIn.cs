using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Services.Admin;

/// <summary>
/// Whether the dashboard accepts media-server passwords. It only ever turns off while single sign-on is running, so a
/// server whose identity provider settings are missing or broken falls back to passwords on its own. The container
/// value ADMIN_PASSWORD_SIGN_IN wins over the saved choice, which is the way back in when the identity provider fails.
/// Music apps never pass through here.
/// </summary>
public sealed class AdminPasswordSignInPolicy
{
    public const string SettingKey = "Admin:PasswordSignIn";
    public const string OverrideKey = "Admin:PasswordSignInOverride";
    public const string RefusalMessage = "Password sign-in is turned off here. Use single sign-on.";

    private readonly AdminOidcOptions? _oidc;
    private volatile bool _stored;

    public AdminPasswordSignInPolicy(IConfiguration configuration, AdminOidcOptions? oidc = null)
    {
        _oidc = oidc;
        _stored = !bool.TryParse(configuration[SettingKey], out var stored) || stored;
        EnvironmentOverride = bool.TryParse(configuration[OverrideKey]?.Trim(), out var forced) ? forced : null;
    }

    /// <summary>The container's ADMIN_PASSWORD_SIGN_IN value, or null when it isn't set.</summary>
    public bool? EnvironmentOverride { get; }

    public bool SsoEnabled => _oidc?.Enabled == true;

    /// <summary>The choice saved in Settings, before the container value and the SSO check apply.</summary>
    public bool Stored => _stored;

    public bool Allowed => !SsoEnabled || (EnvironmentOverride ?? _stored);

    internal void Store(bool value) => _stored = value;
}

public sealed record AdminPasswordSignInSnapshot(
    bool PasswordSignIn,
    bool Effective,
    bool? EnvironmentOverride,
    bool SsoEnabled,
    string SsoName,
    bool Linked,
    bool SignedInWithSso,
    string? CannotTurnOffReason,
    long? Revision);

/// <summary>Thrown when a change would leave someone with no way to sign in.</summary>
public sealed class AdminSignInLockoutException(string message) : InvalidOperationException(message);

public sealed class AdminPasswordSignInSettingsService(
    IDbContextFactory<AllstarrDbContext> factory,
    IDurableRuntimeSettings settings,
    AdminPasswordSignInPolicy policy,
    AdminOidcOptions oidc,
    AdminOidcLinks links,
    AdminAuthSessionService sessions)
{
    public async Task<AdminPasswordSignInSnapshot> GetAsync(AdminAuthSession actor, CancellationToken token)
    {
        await RequireAdministratorAsync(actor, token);
        var current = await settings.GetAsync(AdminPasswordSignInPolicy.SettingKey, token);
        var linked = oidc.Enabled && await links.IsLinkedAsync(actor, token);
        return new((bool)current.Value, policy.Allowed, policy.EnvironmentOverride, oidc.Enabled, oidc.DisplayName,
            linked, actor.OidcSecretReferenceId != null, CannotTurnOffReason(actor, linked), current.Revision);
    }

    /// <summary>
    /// Saves the choice. Turning passwords off needs working single sign-on and an administrator who came in through
    /// it just now; every session that started with a password then ends.
    /// </summary>
    public async Task<AdminPasswordSignInSnapshot> SaveAsync(AdminAuthSession actor, bool passwordSignIn,
        long? expectedRevision, CancellationToken token)
    {
        await RequireAdministratorAsync(actor, token);
        if (!passwordSignIn &&
            CannotTurnOffReason(actor, oidc.Enabled && await links.IsLinkedAsync(actor, token)) is { } reason)
            throw new AdminSignInLockoutException(reason);
        await settings.ApplyBatchAsync(
            [new RuntimeSettingWrite(AdminPasswordSignInPolicy.SettingKey, passwordSignIn ? "true" : "false", expectedRevision)],
            "admin-access", actor.AllstarrUserId, token);
        policy.Store(passwordSignIn);
        if (!policy.Allowed) await sessions.RevokePasswordSessionsAsync(CancellationToken.None);
        return await GetAsync(actor, token);
    }

    private string? CannotTurnOffReason(AdminAuthSession actor, bool linked) =>
        !oidc.Enabled ? "Set up single sign-on first. Password sign-in stays on until it works."
        : !linked ? "Link your own account to single sign-on first, so you can still get in."
        : actor.OidcSecretReferenceId == null
            ? "Sign out and back in with single sign-on first, so you know it works before passwords stop."
            : null;

    private async Task RequireAdministratorAsync(AdminAuthSession actor, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await AdminSettingsAccess.RequireActiveAsync(db, actor, token);
    }
}
