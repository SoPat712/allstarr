using System.Text.Json;
using allstarr.Controllers;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace allstarr.Middleware;

/// <summary>
/// Enforces backend-authenticated local sessions for admin API endpoints on port 5275.
/// </summary>
public class AdminAuthenticationMiddleware
{
    private const int AdminPort = 5275;

    /// <summary>Marks a request the dashboard's own pages made; see <see cref="IsCrossOriginBrowserChange"/>.</summary>
    internal const string DashboardHeader = "X-Allstarr-Dashboard";

    private readonly RequestDelegate _next;
    private readonly AdminAuthSessionService _sessionService;
    private readonly ILogger<AdminAuthenticationMiddleware> _logger;

    public AdminAuthenticationMiddleware(
        RequestDelegate next,
        AdminAuthSessionService sessionService,
        ILogger<AdminAuthenticationMiddleware> logger)
    {
        _next = next;
        _sessionService = sessionService;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/api/admin", StringComparison.OrdinalIgnoreCase))
        {
            // Music apps' routes answer on the music port only, where the endpoint policy keeps them to music.
            if (context.Connection.LocalPort == AdminPort && IsMusicAppEndpoint(context.GetEndpoint()))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await _next(context);
            return;
        }

        // Keep 404 behavior from AdminPortFilter for non-admin-port requests.
        if (context.Connection.LocalPort != AdminPort)
        {
            await _next(context);
            return;
        }

        // The session cookie is SameSite, but a page on another port of the same host or a sibling subdomain is the same
        // site, so its forms and simple requests would still carry the cookie. Browsers mark where a request came from.
        if (IsCrossOriginBrowserChange(context.Request))
        {
            _logger.LogWarning("AdminAuthenticationMiddleware refused a {Method} to {Path} sent from another site's page",
                context.Request.Method, context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                error = "Cross-origin request refused",
                message = "Dashboard changes must come from the dashboard itself."
            }));
            return;
        }

        if (path.Equals("/api/admin/auth", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/admin/auth/", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var session = await _sessionService.GetValidSessionAsync(context.Request, context.RequestAborted);
        if (session is null)
        {
            AdminSessionCookies.Delete(context);
            await WriteUnauthorizedResponse(context);
            return;
        }

        context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = session;

        if (!session.IsAdministrator && context.GetEndpoint()?.Metadata.GetMetadata<ListenerAccessAttribute>() == null &&
            !IsAllowedForNonAdministrator(context.Request))
        {
            await WriteForbiddenResponse(context);
            return;
        }

        // An address no dashboard route owns lands on the media server's catch-all route, which would answer as if the
        // administrator were signed out.
        if (context.GetEndpoint() is RouteEndpoint endpoint && !IsAdminEndpoint(endpoint))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = "Admin endpoint not found" }));
            return;
        }

        await _next(context);
    }

    // Browsers send Sec-Fetch-Site to HTTPS and localhost addresses only. On a plain HTTP address Origin, which they add
    // to every change, says where it came from. It can also differ from the address Allstarr sees behind a reverse
    // proxy, so the dashboard adds a header of its own; a browser lets another site's page send that only to a server
    // that allows it (CORS), which this one doesn't. Apps and scripts send neither and are unaffected. Reads stay allowed
    // because a cross-origin page cannot see their answers.
    internal static bool IsCrossOriginBrowserChange(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            return false;
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0)
            return !site.Equals("same-origin", StringComparison.OrdinalIgnoreCase) && !site.Equals("none", StringComparison.OrdinalIgnoreCase);
        var origin = request.Headers.Origin.ToString();
        return origin.Length > 0 && !request.Headers.ContainsKey(DashboardHeader) &&
            !(Uri.TryCreate(origin, UriKind.Absolute, out var page) &&
              page.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMusicAppEndpoint(Endpoint? endpoint)
    {
        var controller = endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.AsType();
        return controller == typeof(JellyfinController) || controller == typeof(SubsonicController);
    }

    private static bool IsAdminEndpoint(RouteEndpoint endpoint) =>
        endpoint.RoutePattern.RawText?.TrimStart('/').StartsWith("api/admin", StringComparison.OrdinalIgnoreCase) == true;

    // The addresses listeners could open before ListenerAccessAttribute; a new one is marked where it is defined.
    internal static bool IsAllowedForNonAdministrator(HttpRequest request)
    {
        var path = request.Path.Value ?? string.Empty;
        var method = request.Method;

        if (path.StartsWith("/api/admin/mixes", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.TrimEnd('/').ToLowerInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 3 || segments[2] != "mixes") return false;
            return segments.Length == 3 && HttpMethods.IsGet(method) ||
                segments.Length == 4 && (Guid.TryParse(segments[3], out _) && (HttpMethods.IsGet(method) || HttpMethods.IsDelete(method)) ||
                    segments[3] is "start" or "external" && HttpMethods.IsPost(method)) ||
                segments.Length == 5 && Guid.TryParse(segments[3], out _) && (
                    segments[4] == "cover" && HttpMethods.IsGet(method) ||
                    segments[4] is "refresh" or "feedback" && HttpMethods.IsPost(method) ||
                    segments[4] == "in-apps" && (HttpMethods.IsPost(method) || HttpMethods.IsDelete(method))) ||
                segments.Length == 6 && segments[3] == "start" && Guid.TryParse(segments[4], out _) &&
                    segments[5] == "save" && HttpMethods.IsPost(method);
        }

        var releaseSegments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (releaseSegments.Length >= 3 && releaseSegments[2].Equals("releases", StringComparison.OrdinalIgnoreCase))
            return releaseSegments.Length == 3 && HttpMethods.IsGet(method) ||
                releaseSegments.Length == 4 && releaseSegments[3] == "artists" && (HttpMethods.IsGet(method) || HttpMethods.IsPut(method)) ||
                releaseSegments.Length == 4 && releaseSegments[3] != "artists" && HttpMethods.IsDelete(method) ||
                releaseSegments.Length == 4 && releaseSegments[3] == "check" && HttpMethods.IsPost(method) ||
                releaseSegments.Length == 5 && releaseSegments[3] == "artists" && releaseSegments[4] is "from-hearts" or "from-history" && HttpMethods.IsPost(method) ||
                releaseSegments.Length == 5 && releaseSegments[3] == "artists" && releaseSegments[4] == "search" && HttpMethods.IsGet(method) ||
                releaseSegments.Length == 5 && releaseSegments[3] == "artists" && releaseSegments[4] == "candidates" && HttpMethods.IsGet(method) ||
                releaseSegments.Length == 5 && releaseSegments[3] == "artists" && releaseSegments[4] == "choice" && HttpMethods.IsPut(method) ||
                releaseSegments.Length == 6 && releaseSegments[3] == "artists" && HttpMethods.IsDelete(method) ||
                releaseSegments.Length == 6 && releaseSegments[3] == "artwork" && HttpMethods.IsGet(method);

        var traceSegments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (traceSegments.Length >= 3 && traceSegments[2].Equals("play-traces", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method) && (traceSegments.Length == 3 || traceSegments.Length == 4 && Guid.TryParse(traceSegments[3], out _) ||
                       traceSegments.Length == 5 && Guid.TryParse(traceSegments[3], out _) && traceSegments[4] == "diagnostics") ||
                   HttpMethods.IsPost(method) && traceSegments.Length == 5 && Guid.TryParse(traceSegments[3], out _) && traceSegments[4] is "report" or "version" or "forget";

        var alertSegments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (alertSegments.Length >= 3 && alertSegments[0].Equals("api", StringComparison.OrdinalIgnoreCase) &&
            alertSegments[1].Equals("admin", StringComparison.OrdinalIgnoreCase) && alertSegments[2].Equals("alerts", StringComparison.OrdinalIgnoreCase))
            return alertSegments.Length == 3 && HttpMethods.IsGet(method) ||
                alertSegments.Length == 4 && alertSegments[3] == "incidents" && HttpMethods.IsGet(method) ||
                alertSegments.Length == 4 && alertSegments[3] == "channels" && HttpMethods.IsPost(method) ||
                alertSegments.Length == 5 && alertSegments[3] == "channels" && Guid.TryParse(alertSegments[4], out _) && HttpMethods.IsPut(method) ||
                alertSegments.Length == 6 && alertSegments[3] == "channels" && Guid.TryParse(alertSegments[4], out _) &&
                    alertSegments[5] == "test" && HttpMethods.IsPost(method);

        var reportPath = path.TrimEnd('/');
        if (reportPath.Equals("/api/admin/problem-reports", StringComparison.OrdinalIgnoreCase) ||
            reportPath.Equals("/api/admin/problem-reports/context", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsPost(method);
        if (reportPath.Equals("/api/admin/ui/listener-context", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method);
        // A listener's own first steps on Home; the setup guide beside them stays an administrator's.
        if (reportPath.Equals("/api/admin/onboarding/first-visit", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method) || HttpMethods.IsPost(method);

        if (path.StartsWith("/api/admin/audiomuse/", StringComparison.OrdinalIgnoreCase))
            return traceSegments.Length == 4 && (HttpMethods.IsGet(method) && traceSegments[3] is "status" or "seeds" ||
                HttpMethods.IsPost(method) && traceSegments[3] is "similar" or "mood" or "save");

        if (path.StartsWith("/api/admin/track-matches", StringComparison.OrdinalIgnoreCase))
        {
            var matchSegments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (matchSegments.Length < 3 || !matchSegments[2].Equals("track-matches", StringComparison.OrdinalIgnoreCase)) return false;
            if (HttpMethods.IsGet(method))
                return matchSegments.Length == 3 ||
                    matchSegments.Length == 4 && matchSegments[3].Equals("selection", StringComparison.OrdinalIgnoreCase) ||
                    matchSegments.Length == 5 && (
                    matchSegments[3].Equals("targets", StringComparison.OrdinalIgnoreCase) && matchSegments[4] is "local" or "provider" ||
                    matchSegments[3].Equals("spotify", StringComparison.OrdinalIgnoreCase) ||
                    Guid.TryParse(matchSegments[3], out _) && matchSegments[4].Equals("artwork", StringComparison.OrdinalIgnoreCase));
            if (matchSegments.Length < 5 || !Guid.TryParse(matchSegments[3], out _)) return false;
            if (HttpMethods.IsPost(method) && matchSegments.Length == 5 && matchSegments[4] is "resolve" or "rematch") return true;
            return matchSegments.Length >= 6 && matchSegments[4].Equals("manual-authorities", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(matchSegments[5], out _) && (
                    matchSegments.Length == 6 && HttpMethods.IsDelete(method) ||
                    matchSegments.Length == 7 && matchSegments[6].Equals("rematch", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(method));
        }

        if (path.StartsWith("/api/admin/recordings", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            return segments.Length == 5 && segments[2].Equals("recordings", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(segments[3], out _) && (
                    segments[4].Equals("tags", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(method) ||
                    segments[4].Equals("lyrics", StringComparison.OrdinalIgnoreCase) &&
                    (HttpMethods.IsGet(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method)));
        }

        if (path.TrimEnd('/').Equals("/api/admin/preferences", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method);
        // A listener's own music libraries and starting artists; the clean-only lock under users/ stays an administrator's.
        if (path.TrimEnd('/').Equals("/api/admin/preferences/libraries", StringComparison.OrdinalIgnoreCase) ||
            path.TrimEnd('/').Equals("/api/admin/preferences/starting-artists", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method) || HttpMethods.IsPut(method);

        if (path.TrimEnd('/').Equals("/api/admin/stats", StringComparison.OrdinalIgnoreCase) ||
            path.TrimEnd('/').Equals("/api/admin/stats/art", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method);

        if (path.StartsWith("/api/admin/taste", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 3 || !segments[2].Equals("taste", StringComparison.OrdinalIgnoreCase)) return false;
            return segments.Length == 3 && HttpMethods.IsGet(method) ||
                segments.Length == 4 && (segments[3] == "nudge" && (HttpMethods.IsPut(method) || HttpMethods.IsDelete(method)) ||
                    segments[3] == "sound" && HttpMethods.IsGet(method) ||
                    segments[3] == "imported-history" && HttpMethods.IsPut(method) ||
                    segments[3] is "pause" or "resume" or "reset" && HttpMethods.IsPost(method)) ||
                segments.Length == 5 && segments[3] == "explain" && Guid.TryParse(segments[4], out _) && HttpMethods.IsGet(method);
        }

        var promotionSegments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (promotionSegments.Length >= 3 && promotionSegments[2].Equals("library-promotions", StringComparison.OrdinalIgnoreCase))
            return promotionSegments.Length == 3 && (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) ||
                promotionSegments.Length == 5 && promotionSegments[3] == "naming" && promotionSegments[4] == "detect" && HttpMethods.IsGet(method) ||
                promotionSegments.Length == 4 && promotionSegments[3] == "requests" && (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) ||
                promotionSegments.Length == 5 && promotionSegments[3] == "requests" && Guid.TryParse(promotionSegments[4], out _) && HttpMethods.IsGet(method) ||
                promotionSegments.Length == 6 && promotionSegments[3] == "requests" && Guid.TryParse(promotionSegments[4], out _) &&
                    promotionSegments[5] == "cancel" && HttpMethods.IsPost(method) ||
                promotionSegments.Length == 5 && promotionSegments[3] == "profiles" && (
                    promotionSegments[4] == "me" && (HttpMethods.IsGet(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method)) ||
                    promotionSegments[4] == "preview" && HttpMethods.IsPost(method)) ||
                promotionSegments.Length == 4 && (promotionSegments[3] is "roots" or "setup" && HttpMethods.IsGet(method) ||
                    promotionSegments[3] == "preview" && HttpMethods.IsPost(method) || Guid.TryParse(promotionSegments[3], out _) && HttpMethods.IsGet(method)) ||
                promotionSegments.Length == 5 && Guid.TryParse(promotionSegments[3], out _) &&
                    promotionSegments[4] is "approve" or "cancel" or "resume" && HttpMethods.IsPost(method) ||
                promotionSegments.Length == 7 && Guid.TryParse(promotionSegments[3], out _) &&
                    promotionSegments[4] == "songs" && Guid.TryParse(promotionSegments[5], out _) &&
                    promotionSegments[6] == "review" && HttpMethods.IsPost(method);

        // Which sources a listener uses for themselves; the controller refuses household changes from listeners.
        var useSegments = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (useSegments.Length >= 4 && useSegments[2].Equals("providers", StringComparison.OrdinalIgnoreCase) &&
            useSegments[3].Equals("use", StringComparison.OrdinalIgnoreCase))
            return useSegments.Length == 4 && HttpMethods.IsGet(method) ||
                useSegments.Length == 5 && HttpMethods.IsPut(method);

        if (HttpMethods.IsGet(method) &&
            path.TrimEnd('/').Equals("/api/admin/activity/tasks", StringComparison.OrdinalIgnoreCase))
            return true;

        if (HttpMethods.IsGet(method) &&
            (path.Equals("/api/admin/ui/schema", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/admin/ui/home", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/admin/ui/activity", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/admin/ui/now-playing", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (HttpMethods.IsGet(method) &&
            path.Equals("/api/admin/updates/stream", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IsProviderAccountSelfServiceRoute(path, method))
        {
            return true;
        }

        if (HttpMethods.IsPost(method) &&
            path.TrimEnd('/').Equals("/api/admin/scrobbling/lastfm/authenticate", StringComparison.OrdinalIgnoreCase))
            return true;

        var deliverySegments = path.TrimEnd('/').Split('/');
        if (deliverySegments.Length >= 5 && deliverySegments[3] == "scrobbling" && deliverySegments[4] == "deliveries")
            return deliverySegments.Length == 5 && HttpMethods.IsGet(method) ||
                deliverySegments.Length == 7 && HttpMethods.IsPost(method) &&
                Guid.TryParse(deliverySegments[5], out _) && deliverySegments[6] == "resolve";

        if (IsPlaylistSelfServiceRoute(path, method))
        {
            return true;
        }

        var routeSegments = path.TrimEnd('/').Split('/');
        // A listener's own plays and the recheck of their own imported history; the controller scopes both to them.
        if (routeSegments.Length >= 5 && routeSegments[3] == "history" && routeSegments[4] == "plays")
            return routeSegments.Length == 5 && HttpMethods.IsGet(method) ||
                routeSegments.Length == 6 && Guid.TryParse(routeSegments[5], out _) && (HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method));
        if (routeSegments.Length >= 6 && routeSegments[3] == "history" && routeSegments[4] == "imports" && routeSegments[5] == "recheck")
            return routeSegments.Length == 6 && HttpMethods.IsGet(method) ||
                routeSegments.Length == 7 && routeSegments[6] == "unmatch" && HttpMethods.IsPost(method);
        if (routeSegments.Length >= 5 && routeSegments[3] == "history" && routeSegments[4] == "imports")
            return routeSegments.Length == 5 && (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) ||
                routeSegments.Length == 6 && Guid.TryParse(routeSegments[5], out _) && (HttpMethods.IsGet(method) || HttpMethods.IsDelete(method)) ||
                routeSegments.Length == 7 && Guid.TryParse(routeSegments[5], out _) && routeSegments[6] == "confirm" && HttpMethods.IsPost(method);
        if (routeSegments.Length >= 4 && routeSegments[3] == "migrations")
            return routeSegments.Length == 4 && HttpMethods.IsPost(method) ||
                routeSegments.Length == 5 && Guid.TryParse(routeSegments[4], out _) && HttpMethods.IsGet(method) ||
                routeSegments.Length == 6 && Guid.TryParse(routeSegments[4], out _) &&
                (HttpMethods.IsGet(method) && routeSegments[5] is "discover" or "summary" or "review" ||
                 HttpMethods.IsPost(method) && routeSegments[5] is "choose" or "apply" or "cancel" or "resume");
        if (routeSegments.Length == 5 && routeSegments[3].Equals("spotify-likes", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsPost(method) && routeSegments[4] == "import" ||
                   HttpMethods.IsGet(method) && Guid.TryParse(routeSegments[4], out _);
        if (routeSegments.Length >= 4 && routeSegments[3].Equals("jobs", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(method) && (routeSegments.Length == 4 ||
                       routeSegments.Length == 5 && Guid.TryParse(routeSegments[4], out _)) ||
                   HttpMethods.IsPost(method) && routeSegments.Length == 6 &&
                   Guid.TryParse(routeSegments[4], out _) && routeSegments[5] == "cancel";

        if (HttpMethods.IsGet(method) && routeSegments.Length == 6 && routeSegments[3] == "downloads" &&
            routeSegments[4] == "artwork" && !string.IsNullOrWhiteSpace(routeSegments[5])) return true;

        return false;
    }

    private static bool IsPlaylistSelfServiceRoute(string path, string method)
    {
        var segments = path.TrimEnd('/').Split('/');
        if (segments.Length < 4) return false;
        var root = segments[3].ToLowerInvariant();
        if (root == "library-index")
            return segments.Length == 5 && (segments[4] == "counts" && HttpMethods.IsGet(method) ||
                                            segments[4] == "enqueue" && HttpMethods.IsPost(method));
        if (root is "playlist-sources" or "media-targets")
        {
            if (!HttpMethods.IsGet(method)) return false;
            return segments.Length == 4 || segments.Length >= 6 && Guid.TryParse(segments[4], out _) &&
                segments[5] == "playlists" && (segments.Length == 6 ||
                    segments.Length == 8 && !string.IsNullOrWhiteSpace(segments[6]) && segments[7] == "artwork");
        }
        if (root != "playlist-links") return false;
        if (segments.Length == 4) return HttpMethods.IsGet(method) || HttpMethods.IsPost(method);
        if (Guid.TryParse(segments[4], out _))
            return segments.Length == 5 && (HttpMethods.IsGet(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method)) ||
                segments.Length == 6 && (HttpMethods.IsPost(method) && segments[5] is "refresh" or "run" or "schedules" or "rebuild" ||
                    HttpMethods.IsPatch(method) && segments[5] is "state" or "library" || HttpMethods.IsGet(method) && segments[5] is "preview" or "missing-songs");
        if (segments.Length == 5 && segments[4] == "resolve-url") return HttpMethods.IsPost(method);
        return segments.Length == 6 && (
                segments[4] == "rematch" && (segments[5] == "preview" && HttpMethods.IsGet(method) ||
                                             segments[5] == "apply" && HttpMethods.IsPost(method)) ||
                segments[4] == "schedules" && Guid.TryParse(segments[5], out _) && HttpMethods.IsPut(method)) ||
            segments.Length == 7 && segments[4] == "matches" && (
                Guid.TryParse(segments[5], out _) && segments[6] == "override" && HttpMethods.IsPost(method) ||
                segments[5] == "overrides" && Guid.TryParse(segments[6], out _) && HttpMethods.IsDelete(method));
    }

    private static bool IsProviderAccountSelfServiceRoute(string path, string method)
    {
        const string root = "/api/admin/provider-accounts";
        var normalizedPath = path.Length > 1 ? path.TrimEnd('/') : path;
        if (normalizedPath.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethods.IsGet(method) || HttpMethods.IsPost(method);
        }

        if (!normalizedPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = normalizedPath[(root.Length + 1)..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 1 && Guid.TryParse(segments[0], out _))
        {
            return HttpMethods.IsDelete(method) || HttpMethods.IsPatch(method);
        }

        return segments.Length == 2 &&
               Guid.TryParse(segments[0], out _) &&
               (segments[1].Equals("secret", StringComparison.OrdinalIgnoreCase) ||
                segments[1].Equals("audience", StringComparison.OrdinalIgnoreCase)) &&
               HttpMethods.IsPut(method);
    }

    private async Task WriteUnauthorizedResponse(HttpContext context)
    {
        _logger.LogInformation(
            "AdminAuthenticationMiddleware rejected unauthenticated request to {Path}; sessionCookiePresent={SessionCookiePresent}",
            context.Request.Path,
            context.Request.Headers.Cookie.Any(value =>
                value?.Contains(AdminAuthSessionService.SessionCookieName, StringComparison.Ordinal) == true ||
                value?.Contains(AdminAuthSessionService.LegacySessionCookieName, StringComparison.Ordinal) == true));

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            error = "Authentication required",
            message = "Please sign in with your configured media-server account."
        }));
    }

    private async Task WriteForbiddenResponse(HttpContext context)
    {
        _logger.LogDebug("AdminAuthenticationMiddleware rejected unauthorized request to {Path}",
            context.Request.Path);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            error = "Administrator permissions required",
            message = "This action is restricted to media-server administrators."
        }));
    }
}
