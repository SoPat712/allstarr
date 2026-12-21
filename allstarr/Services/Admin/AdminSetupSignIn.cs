using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Models.Settings;
using allstarr.Services.Subsonic;

namespace allstarr.Services.Admin;

/// <summary>
/// Signs in the administrator who has just connected the media server, so the dashboard doesn't ask for the same account
/// again once Allstarr is back from setup's restart. Nothing new is trusted: the password setup has just verified opens
/// the dashboard's own media-server session for that same administrator, and once Allstarr is back the session is checked
/// against the media server like any other. If any of it fails, the administrator signs in as before.
/// </summary>
public sealed class AdminSetupSignIn(
    IBackendConnectionVerifier verifier,
    BackendIdentityResolver identities,
    AdminAuthSessionService sessions,
    IdentityOptions identity,
    ILogger<AdminSetupSignIn> logger)
{
    // Setup saves the connection as this backend instance; a deployment set to another one signs in after the restart.
    internal const string SetupInstance = "primary";

    public async Task<AdminAuthSession?> SignInAsync(BackendSetupResult saved, string username, string password,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (!string.Equals(identity.BackendInstanceId, SetupInstance, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) return null;
        BackendDashboardSignIn? jellyfin = null;
        try
        {
            AdminOidcBackendUser user;
            Dictionary<string, string>? subsonic = null;
            if (saved.Backend == BackendType.Jellyfin)
            {
                jellyfin = await verifier.SignInForDashboardAsync(saved.Endpoint, username.Trim(), password, token);
                // Only the administrator setup verified: another account behind the same name gets no session here.
                if (jellyfin is not { User.IsAdministrator: true } ||
                    !string.Equals(jellyfin.User.UserId, saved.UserId, StringComparison.Ordinal))
                {
                    await EndAsync(saved, jellyfin);
                    return null;
                }
                user = jellyfin.User;
            }
            else
            {
                // Subsonic has no sessions: the dashboard keeps the same salted token a password sign-in keeps.
                user = new AdminOidcBackendUser(saved.UserId, saved.Name, true, "");
                subsonic = SubsonicSessionAuthentication.Create(saved.UserId, password);
            }
            var principal = await identities.ResolveAsync(
                new BackendIdentityDescriptor(saved.Backend.ToString(), user.UserId, user.Name, true, SetupInstance), token);
            if (principal is not { IsAdministrator: true })
            {
                await EndAsync(saved, jellyfin);
                return null;
            }
            var session = await sessions.CreateSessionAsync(user.UserId, user.Name, true, user.AccessToken, jellyfin?.ServerId,
                isPersistent: false, saved.Backend.ToString(), principal.UserId, token,
                subsonicReadAuthentication: subsonic);
            logger.LogInformation("The administrator who connected {Backend} stays signed in across the restart", saved.Backend);
            return session;
        }
        // The connection is already saved, so nothing here may fail setup: a sign-in that didn't work only means one more
        // sign-in after the restart.
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning("The administrator who connected the media server signs in after the restart ({ErrorType})",
                error.GetType().Name);
            await EndAsync(saved, jellyfin);
            return null;
        }
    }

    private Task EndAsync(BackendSetupResult saved, BackendDashboardSignIn? jellyfin) =>
        jellyfin == null
            ? Task.CompletedTask
            : verifier.EndSessionAsync(BackendType.Jellyfin, saved.Endpoint, jellyfin.User, CancellationToken.None);
}
