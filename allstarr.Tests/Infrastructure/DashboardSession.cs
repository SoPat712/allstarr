using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

internal static class DashboardSession
{
    // The session a dashboard sign-in leaves on the request, for controllers tested without their middleware.
    public static void SignIn(this HttpContext context, Guid? user, bool administrator = false, string userId = "listener",
        string name = "Listener", string backendType = "Jellyfin", string instance = "", string token = "fixture", string sessionId = "session") =>
        context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = sessionId,
            UserId = userId,
            UserName = name,
            IsAdministrator = administrator,
            BackendType = backendType,
            BackendInstanceId = instance,
            AllstarrUserId = user,
            JellyfinAccessToken = token,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
}
