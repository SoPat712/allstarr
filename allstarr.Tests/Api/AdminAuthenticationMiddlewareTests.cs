using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using allstarr.Middleware;
using allstarr.Services.Admin;

namespace allstarr.Tests;

public class AdminAuthenticationMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_UnauthenticatedAdminRequest_Returns401()
    {
        var sessionService = AdminAuthSessionTestSupport.Create();
        var nextInvoked = false;

        var middleware = new AdminAuthenticationMiddleware(
            _ =>
            {
                nextInvoked = true;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);

        var context = CreateContext(
            path: "/api/admin/config",
            method: HttpMethods.Get,
            localPort: 5275);

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);

        var body = await ReadResponseBodyAsync(context);
        Assert.Contains("Authentication required", body);
    }

    // A page on another port of the same host is the same site, so a SameSite cookie still rides along with its forms.
    [Theory]
    [InlineData("/api/admin/storage/restore", "POST", "same-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/jobs/019f48f2-5f28-7b11-b42d-0d9b76b73b40/cancel", "POST", "cross-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/auth/logout", "POST", "same-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/auth/login", "POST", "cross-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/auth/login", "POST", "same-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/auth/oidc/link", "DELETE", "same-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/auth/oidc/pending", "DELETE", "cross-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/access/sign-in", "PUT", "cross-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/access/sign-in", "PUT", "same-origin", StatusCodes.Status204NoContent)]
    [InlineData("/api/admin/config", "DELETE", "same-site", StatusCodes.Status403Forbidden)]
    [InlineData("/api/admin/storage/restore", "POST", "same-origin", StatusCodes.Status204NoContent)]
    [InlineData("/api/admin/storage/restore", "POST", "none", StatusCodes.Status204NoContent)]
    [InlineData("/api/admin/storage/restore", "POST", null, StatusCodes.Status204NoContent)]
    [InlineData("/api/admin/config", "GET", "same-site", StatusCodes.Status204NoContent)]
    public async Task InvokeAsync_ChangeFromAnotherSitesPage_IsRefusedEvenWithAValidSession(
        string path, string method, string? fetchSite, int expected)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: true,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");
        var nextInvoked = false;
        var middleware = new AdminAuthenticationMiddleware(context =>
        {
            nextInvoked = true;
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }, auth.Service, NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext(path: path, method: method, localPort: 5275, sessionIdCookie: session.SessionId);
        if (fetchSite != null) context.Request.Headers["Sec-Fetch-Site"] = fetchSite;

        await middleware.InvokeAsync(context);

        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(expected == StatusCodes.Status204NoContent, nextInvoked);
    }

    [Theory]
    [InlineData(true, StatusCodes.Status204NoContent)]
    [InlineData(false, StatusCodes.Status403Forbidden)]
    public async Task InvokeAsync_Listener_OpensOnlyTheAddressesMarkedForListeners(bool marked, int expected)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var session = await auth.CreateSessionAsync(userId: "user-1", userName: "avery", isAdministrator: false,
            jellyfinAccessToken: "token", jellyfinServerId: "server");
        var middleware = new AdminAuthenticationMiddleware(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }, auth.Service, NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext("/api/admin/invented", HttpMethods.Get, 5275, session.SessionId);
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(marked ? [new allstarr.Filters.ListenerAccessAttribute()] : Array.Empty<object>()), "route"));

        await middleware.InvokeAsync(context);

        Assert.Equal(expected, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(typeof(allstarr.Controllers.JellyfinController), 5275, StatusCodes.Status404NotFound)]
    [InlineData(typeof(allstarr.Controllers.SubsonicController), 5275, StatusCodes.Status404NotFound)]
    [InlineData(typeof(allstarr.Controllers.JellyfinController), 8080, StatusCodes.Status204NoContent)]
    [InlineData(null, 5275, StatusCodes.Status204NoContent)]
    public async Task InvokeAsync_MusicAppRoutes_AnswerOnTheMusicPortOnly(Type? controller, int port, int expected)
    {
        var middleware = new AdminAuthenticationMiddleware(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }, AdminAuthSessionTestSupport.Create(), NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext("/Users/Me", HttpMethods.Get, port);
        object[] metadata = controller == null ? [] :
            [new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor { ControllerTypeInfo = controller.GetTypeInfo() }];
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "route"));

        await middleware.InvokeAsync(context);

        Assert.Equal(expected, context.Response.StatusCode);
    }

    // A browser says nothing in Sec-Fetch-Site to a plain HTTP address; the origin it names is compared instead.
    [Theory]
    [InlineData("nas.example.test:5275", "http://nas.example.test:5275", false, StatusCodes.Status204NoContent)]
    [InlineData("nas.example.test", "http://NAS.example.test", false, StatusCodes.Status204NoContent)]
    [InlineData("nas.example.test:5275", "http://nas.example.test:8090", false, StatusCodes.Status403Forbidden)]
    [InlineData("nas.example.test:5275", "http://nas.example.test", false, StatusCodes.Status403Forbidden)]
    [InlineData("nas.example.test:5275", "http://other.example.test:5275", false, StatusCodes.Status403Forbidden)]
    [InlineData("nas.example.test:5275", "null", false, StatusCodes.Status403Forbidden)]
    [InlineData("allstarr:5275", "http://music.example.test", true, StatusCodes.Status204NoContent)]
    [InlineData("nas.example.test:5275", null, false, StatusCodes.Status204NoContent)]
    public async Task InvokeAsync_ChangeWithoutFetchSite_ComparesOriginWithHost(string host, string? origin, bool dashboard, int expected)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var session = await auth.CreateSessionAsync(userId: "user-1", userName: "avery", isAdministrator: true,
            jellyfinAccessToken: "token", jellyfinServerId: "server");
        var middleware = new AdminAuthenticationMiddleware(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }, auth.Service, NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext("/api/admin/storage/restore", HttpMethods.Post, 5275, session.SessionId);
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(host);
        if (origin != null) context.Request.Headers.Origin = origin;
        if (dashboard) context.Request.Headers["X-Allstarr-Dashboard"] = "1";

        await middleware.InvokeAsync(context);

        Assert.Equal(expected, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AdminUser_UnknownAdminAddress_Returns404()
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: true,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");
        foreach (var (pattern, expected) in new[] { ("{**path}", StatusCodes.Status404NotFound), ("api/admin/config", StatusCodes.Status204NoContent) })
        {
            var middleware = new AdminAuthenticationMiddleware(context =>
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            }, auth.Service, NullLogger<AdminAuthenticationMiddleware>.Instance);
            var context = CreateContext(path: "/api/admin/listeners", method: HttpMethods.Get, localPort: 5275, sessionIdCookie: session.SessionId);
            context.SetEndpoint(new Microsoft.AspNetCore.Routing.RouteEndpoint(_ => Task.CompletedTask,
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(pattern), 0, EndpointMetadataCollection.Empty, "fixture"));

            await middleware.InvokeAsync(context);

            Assert.Equal(expected, context.Response.StatusCode);
        }
    }

    [Fact]
    public async Task InvokeAsync_NonAdminUser_AllowedRoute_PassesThrough()
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: false,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");

        var nextInvoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            context =>
            {
                nextInvoked = true;
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);

        var context = CreateContext(
            path: "/api/admin/ui/home",
            method: HttpMethods.Get,
            localPort: 5275,
            sessionIdCookie: session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
        Assert.True(context.Items.ContainsKey(AdminAuthSessionService.HttpContextSessionItemKey));
    }

    [Theory]
    [InlineData("/api/admin/migrations", "POST")]
    [InlineData("/api/admin/migrations/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "GET")]
    [InlineData("/api/admin/migrations/019f48f2-5f28-7b11-b42d-0d9b76b73b40/apply", "POST")]
    [InlineData("/api/admin/track-matches", "GET")]
    [InlineData("/api/admin/track-matches/selection", "GET")]
    [InlineData("/api/admin/track-matches/targets/local", "GET")]
    [InlineData("/api/admin/track-matches/targets/provider", "GET")]
    [InlineData("/api/admin/track-matches/spotify/track", "GET")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/artwork", "GET")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/resolve", "POST")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/rematch", "POST")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/manual-authorities/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "DELETE")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/manual-authorities/019f48f2-5f28-7b11-b42d-0d9b76b73b40/rematch", "POST")]
    [InlineData("/api/admin/alerts", "GET")]
    [InlineData("/api/admin/alerts/incidents", "GET")]
    [InlineData("/api/admin/alerts/channels", "POST")]
    [InlineData("/api/admin/alerts/channels/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "PUT")]
    [InlineData("/api/admin/alerts/channels/019f48f2-5f28-7b11-b42d-0d9b76b73b40/test", "POST")]
    [InlineData("/api/admin/preferences", "GET")]
    [InlineData("/api/admin/stats", "GET")]
    [InlineData("/api/admin/library-promotions", "POST")]
    [InlineData("/api/admin/library-promotions", "GET")]
    [InlineData("/api/admin/library-promotions/requests", "GET")]
    [InlineData("/api/admin/library-promotions/requests", "POST")]
    [InlineData("/api/admin/library-promotions/requests/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "GET")]
    [InlineData("/api/admin/library-promotions/requests/019f48f2-5f28-7b11-b42d-0d9b76b73b40/cancel", "POST")]
    [InlineData("/api/admin/library-promotions/roots", "GET")]
    [InlineData("/api/admin/library-promotions/preview", "POST")]
    [InlineData("/api/admin/library-promotions/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "GET")]
    [InlineData("/api/admin/library-promotions/019f48f2-5f28-7b11-b42d-0d9b76b73b40/approve", "POST")]
    [InlineData("/api/admin/library-promotions/019f48f2-5f28-7b11-b42d-0d9b76b73b40/cancel", "POST")]
    [InlineData("/api/admin/library-promotions/019f48f2-5f28-7b11-b42d-0d9b76b73b40/resume", "POST")]
    [InlineData("/api/admin/library-promotions/019f48f2-5f28-7b11-b42d-0d9b76b73b40/songs/019f48f2-5f28-7b11-b42d-0d9b76b73b41/review", "POST")]
    [InlineData("/api/admin/preferences", "PUT")]
    [InlineData("/api/admin/preferences", "DELETE")]
    [InlineData("/api/admin/preferences/libraries", "GET")]
    [InlineData("/api/admin/preferences/libraries", "PUT")]
    [InlineData("/api/admin/onboarding/first-visit", "GET")]
    [InlineData("/api/admin/onboarding/first-visit", "POST")]
    [InlineData("/api/admin/preferences/starting-artists", "GET")]
    [InlineData("/api/admin/preferences/starting-artists", "PUT")]
    [InlineData("/api/admin/releases", "GET")]
    [InlineData("/api/admin/releases/artists", "GET")]
    [InlineData("/api/admin/releases/artists", "PUT")]
    [InlineData("/api/admin/releases/artists/deezer/123", "DELETE")]
    [InlineData("/api/admin/releases/check", "POST")]
    [InlineData("/api/admin/releases/artists/from-hearts", "POST")]
    [InlineData("/api/admin/releases/artists/from-history", "POST")]
    [InlineData("/api/admin/releases/artists/search", "GET")]
    [InlineData("/api/admin/releases/artists/candidates", "GET")]
    [InlineData("/api/admin/releases/artists/choice", "PUT")]
    [InlineData("/api/admin/releases/artwork/deezer/123", "GET")]
    [InlineData("/api/admin/stats/art", "GET")]
    [InlineData("/api/admin/releases/entry", "DELETE")]
    [InlineData("/api/admin/taste", "GET")]
    [InlineData("/api/admin/taste/explain/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "GET")]
    [InlineData("/api/admin/taste/nudge", "PUT")]
    [InlineData("/api/admin/taste/nudge", "DELETE")]
    [InlineData("/api/admin/taste/pause", "POST")]
    [InlineData("/api/admin/taste/resume", "POST")]
    [InlineData("/api/admin/taste/reset", "POST")]
    [InlineData("/api/admin/taste/sound", "GET")]
    [InlineData("/api/admin/providers/use", "GET")]
    [InlineData("/api/admin/providers/use/deezer", "PUT")]
    [InlineData("/api/admin/activity/tasks", "GET")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/lyrics", "GET")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/lyrics", "PUT")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/lyrics", "DELETE")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/tags", "GET")]
    [InlineData("/api/admin/ui/now-playing", "GET")]
    [InlineData("/api/admin/ui/activity", "GET")]
    [InlineData("/api/admin/downloads/artwork/ext-deezer-song-123", "GET")]
    [InlineData("/api/admin/ui/schema", "GET")]
    [InlineData("/api/admin/ui/home", "GET")]
    [InlineData("/api/admin/history/imports", "GET")]
    [InlineData("/api/admin/history/imports", "POST")]
    [InlineData("/api/admin/history/imports/11111111-1111-1111-1111-111111111111", "GET")]
    [InlineData("/api/admin/history/imports/11111111-1111-1111-1111-111111111111", "DELETE")]
    [InlineData("/api/admin/history/imports/11111111-1111-1111-1111-111111111111/confirm", "POST")]
    [InlineData("/api/admin/history/plays", "GET")]
    [InlineData("/api/admin/history/plays/11111111-1111-1111-1111-111111111111", "PATCH")]
    [InlineData("/api/admin/history/plays/11111111-1111-1111-1111-111111111111", "DELETE")]
    [InlineData("/api/admin/history/imports/recheck", "GET")]
    [InlineData("/api/admin/history/imports/recheck/unmatch", "POST")]
    [InlineData("/api/admin/taste/imported-history", "PUT")]
    [InlineData("/api/admin/provider-accounts", "GET")]
    [InlineData("/api/admin/provider-accounts", "POST")]
    [InlineData("/api/admin/provider-accounts/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "DELETE")]
    [InlineData("/api/admin/provider-accounts/019f48f2-5f28-7b11-b42d-0d9b76b73b40/secret", "PUT")]
    [InlineData("/api/admin/provider-accounts/019f48f2-5f28-7b11-b42d-0d9b76b73b40/audience", "PUT")]
    [InlineData("/api/admin/provider-accounts/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "PATCH")]
    [InlineData("/api/admin/audiomuse/status", "GET")]
    [InlineData("/api/admin/audiomuse/seeds", "GET")]
    [InlineData("/api/admin/audiomuse/similar", "POST")]
    [InlineData("/api/admin/audiomuse/mood", "POST")]
    [InlineData("/api/admin/audiomuse/save", "POST")]
    [InlineData("/api/admin/scrobbling/lastfm/authenticate", "POST")]
    [InlineData("/api/admin/scrobbling/deliveries", "GET")]
    [InlineData("/api/admin/scrobbling/deliveries/11111111-1111-1111-1111-111111111111/resolve", "POST")]
    public async Task InvokeAsync_NonAdminUser_ProviderSelfServiceRoutesPassToScopedControllers(
        string path,
        string method)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: false,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");
        var invoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            _ =>
            {
                invoked = true;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext(path, method, 5275, session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.True(invoked);
    }

    [Theory]
    [InlineData("/api/admin/playlist-sources", "GET")]
    [InlineData("/api/admin/playlist-sources/019f48f2-5f28-7b11-b42d-0d9b76b73b40/playlists", "GET")]
    [InlineData("/api/admin/media-targets", "GET")]
    [InlineData("/api/admin/media-targets/019f48f2-5f28-7b11-b42d-0d9b76b73b40/playlists", "GET")]
    [InlineData("/api/admin/library-index/counts", "GET")]
    [InlineData("/api/admin/library-index/enqueue", "POST")]
    [InlineData("/api/admin/playlist-links", "GET")]
    [InlineData("/api/admin/playlist-links", "POST")]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "PUT")]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "DELETE")]
    [InlineData("/api/admin/playlist-links/rematch/preview", "GET")]
    [InlineData("/api/admin/playlist-links/resolve-url", "POST")]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40/missing-songs", "GET")]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40/rebuild", "POST")]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40/library", "PATCH")]
    public async Task InvokeAsync_NonAdminUser_PlaylistSelfServiceRoutesPassToScopedControllers(
        string path,
        string method)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: false,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");
        var invoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            _ =>
            {
                invoked = true;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext(path, method, 5275, session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.True(invoked);
    }

    [Theory]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40/source-update/apply", "POST")]
    [InlineData("/api/admin/audiomuse/connection", "GET")]
    [InlineData("/api/admin/audiomuse/connection", "PUT")]
    [InlineData("/api/admin/audiomuse/analysis", "POST")]
    [InlineData("/api/admin/intelligence", "GET")]
    [InlineData("/api/admin/history/imports/not-a-guid", "GET")]
    [InlineData("/api/admin/history/imports/11111111-1111-1111-1111-111111111111/confirm", "GET")]
    [InlineData("/api/admin/history/imports", "DELETE")]
    [InlineData("/api/admin/taste/imported-history", "POST")]
    [InlineData("/api/admin/intelligence/policy", "PUT")]
    [InlineData("/api/admin/intelligence/runs", "POST")]
    [InlineData("/api/admin/intelligence/generated-sets", "POST")]
    [InlineData("/api/admin/intelligence/data", "DELETE")]
    [InlineData("/api/admin/jobs", "POST")]
    [InlineData("/api/admin/taste", "PUT")]
    [InlineData("/api/admin/taste/explain", "POST")]
    [InlineData("/api/admin/taste/explain", "GET")]
    [InlineData("/api/admin/taste/explain/not-a-guid", "GET")]
    [InlineData("/api/admin/taste/explain/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "POST")]
    [InlineData("/api/admin/taste/nudge", "POST")]
    [InlineData("/api/admin/taste/pause", "GET")]
    [InlineData("/api/admin/taste/reset/other", "POST")]
    [InlineData("/api/admin/taste-spoof", "GET")]
    [InlineData("/api/admin/jobs/not-a-guid", "GET")]
    [InlineData("/api/admin/jobs/019f48f2-5f28-7b11-b42d-0d9b76b73b40/retry", "POST")]
    [InlineData("/api/admin/jobs/019f48f2-5f28-7b11-b42d-0d9b76b73b40/cancel", "GET")]
    [InlineData("/api/admin/spotify-likes/import", "GET")]
    [InlineData("/api/admin/spotify-likes/not-a-guid", "GET")]
    [InlineData("/api/admin/spotify-likes/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "POST")]
    [InlineData("/api/admin/library-index/delete", "POST")]
    [InlineData("/api/admin/playlist-links/019f48f2-5f28-7b11-b42d-0d9b76b73b40/admin", "PUT")]
    [InlineData("/api/admin/playlist-sources", "POST")]
    [InlineData("/api/admin/media-targets/019f48f2-5f28-7b11-b42d-0d9b76b73b40/playlists", "DELETE")]
    [InlineData("/api/admin/ui/activity", "POST")]
    [InlineData("/api/admin/downloads/artwork/item", "DELETE")]
    [InlineData("/api/admin/downloads/files", "GET")]
    [InlineData("/api/admin/auth-spoof", "GET")]
    [InlineData("/api/admin/track-matches", "POST")]
    [InlineData("/api/admin/track-matches/rematch-all/preview", "GET")]
    [InlineData("/api/admin/track-matches/rematch-all/apply", "POST")]
    [InlineData("/api/admin/track-matches/targets/all", "GET")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/resolve", "DELETE")]
    [InlineData("/api/admin/track-matches-spoof", "GET")]
    [InlineData("/api/admin/recordings/not-a-guid/lyrics", "GET")]
    [InlineData("/api/admin/library-promotions/roots", "PUT")]
    [InlineData("/api/admin/library-promotions/requests/019f48f2-5f28-7b11-b42d-0d9b76b73b40/approve", "POST")]
    [InlineData("/api/admin/library-promotions/requests/019f48f2-5f28-7b11-b42d-0d9b76b73b40/decline", "POST")]
    [InlineData("/api/admin/library-promotions/requests/019f48f2-5f28-7b11-b42d-0d9b76b73b40/preview", "GET")]
    [InlineData("/api/admin/library-promotions/not-a-guid/approve", "POST")]
    [InlineData("/api/admin/recordings/not-a-guid/tags", "GET")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/tags", "PUT")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/tags", "POST")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/tags/other", "GET")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/lyrics", "POST")]
    [InlineData("/api/admin/recordings/019f48f2-5f28-7b11-b42d-0d9b76b73b40/lyrics/other", "PUT")]
    [InlineData("/api/admin/recordings-spoof/019f48f2-5f28-7b11-b42d-0d9b76b73b40/lyrics", "GET")]
    [InlineData("/api/admin/track-matches/not-a-guid/resolve", "POST")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/manual-authorities/not-a-guid", "DELETE")]
    [InlineData("/api/admin/track-matches/019f48f2-5f28-7b11-b42d-0d9b76b73b40/manual-authorities/019f48f2-5f28-7b11-b42d-0d9b76b73b40/other", "POST")]
    [InlineData("/api/admin/ui/schema", "POST")]
    [InlineData("/api/admin/ui/home", "POST")]
    [InlineData("/api/admin/ui/home-extra", "GET")]
    [InlineData("/api/admin/config", "GET")]
    [InlineData("/api/admin/releases-spoof", "GET")]
    [InlineData("/api/admin/releases", "POST")]
    [InlineData("/api/admin/releases/artists/other", "PUT")]
    [InlineData("/api/admin/releases/artists/candidates", "PUT")]
    [InlineData("/api/admin/releases/artists/choice", "GET")]
    [InlineData("/api/admin/releases/artists/choice/extra", "PUT")]
    [InlineData("/api/admin/releases/artwork/deezer/123", "DELETE")]
    [InlineData("/api/admin/releases/artwork/deezer", "GET")]
    [InlineData("/api/admin/releases/artwork/deezer/123/extra", "GET")]
    [InlineData("/api/admin/providers/status", "GET")]
    [InlineData("/api/admin/library-index-spoof", "POST")]
    [InlineData("/api/admin/playlist-linkspoof", "GET")]
    [InlineData("/api/admin/provider-accounts", "PUT")]
    [InlineData("/api/admin/provider-accounts/not-a-guid", "DELETE")]
    [InlineData("/api/admin/provider-accounts/not-a-guid/audience", "PUT")]
    [InlineData("/api/admin/provider-accounts/019f48f2-5f28-7b11-b42d-0d9b76b73b40/audience", "GET")]
    [InlineData("/api/admin/scrobbling/status", "GET")]
    [InlineData("/api/admin/stats", "POST")]
    [InlineData("/api/admin/stats/users/11111111-1111-1111-1111-111111111111", "GET")]
    [InlineData("/api/admin/scrobbling/deliveries", "POST")]
    [InlineData("/api/admin/scrobbling/deliveries/invalid/resolve", "POST")]
    [InlineData("/api/admin/scrobbling/deliveries/11111111-1111-1111-1111-111111111111/resolve/extra", "POST")]
    [InlineData("/api/admin/scrobbling/lastfm/authenticate", "GET")]
    [InlineData("/api/admin/scrobbling/lastfm/authenticate-extra", "POST")]
    [InlineData("/api/admin/provider-accounts/019f48f2-5f28-7b11-b42d-0d9b76b73b40/secret", "GET")]
    [InlineData("/api/admin/access/oidc", "GET")]
    [InlineData("/api/admin/access/oidc", "PUT")]
    [InlineData("/api/admin/access/backend", "GET")]
    [InlineData("/api/admin/access/backend", "PUT")]
    [InlineData("/api/admin/access/sign-in", "GET")]
    [InlineData("/api/admin/access/sign-in", "PUT")]
    [InlineData("/api/admin/providers/use/deezer/extra", "PUT")]
    [InlineData("/api/admin/providers/use", "DELETE")]
    [InlineData("/api/admin/activity/tasks/anything", "GET")]
    [InlineData("/api/admin/favorite-action-policies", "GET")]
    [InlineData("/api/admin/jellyfin/playlists", "GET")]
    [InlineData("/api/admin/preferences/users/11111111-1111-1111-1111-111111111111/clean-only-lock", "PUT")]
    [InlineData("/api/admin/onboarding/status", "GET")]
    [InlineData("/api/admin/onboarding/step", "POST")]
    [InlineData("/api/admin/onboarding/complete", "POST")]
    [InlineData("/api/admin/onboarding/first-visit", "DELETE")]
    [InlineData("/api/admin/onboarding/first-visit/extra", "GET")]
    [InlineData("/api/admin/preferences/starting-artists", "DELETE")]
    [InlineData("/api/admin/preferences/libraries/extra", "GET")]
    [InlineData("/api/admin/history/plays", "DELETE")]
    [InlineData("/api/admin/history/plays/not-a-guid", "DELETE")]
    [InlineData("/api/admin/history/plays/11111111-1111-1111-1111-111111111111/extra", "PATCH")]
    [InlineData("/api/admin/history/imports/recheck", "POST")]
    [InlineData("/api/admin/history/imports/recheck/unmatch", "GET")]
    public async Task InvokeAsync_NonAdminUser_RemainsBlockedFromAdminAndInvalidAccountRoutes(
        string path,
        string method)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: false,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");
        var invoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            _ =>
            {
                invoked = true;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext(path, method, 5275, session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.False(invoked);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/jobs", "GET")]
    [InlineData("/api/admin/jobs/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "GET")]
    [InlineData("/api/admin/jobs/019f48f2-5f28-7b11-b42d-0d9b76b73b40/cancel", "POST")]
    [InlineData("/api/admin/spotify-likes/import", "POST")]
    [InlineData("/api/admin/spotify-likes/019f48f2-5f28-7b11-b42d-0d9b76b73b40", "GET")]
    [InlineData("/api/admin/updates/stream", "GET")]
    public async Task InvokeAsync_NonAdminUser_OwnJobRoutesPassToControllerScopeChecks(
        string path,
        string method)
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: false,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");
        var invoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            _ =>
            {
                invoked = true;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);
        var context = CreateContext(path, method, 5275, session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.True(invoked);
    }

    [Fact]
    public async Task InvokeAsync_NonAdminUser_DisallowedRoute_Returns403()
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "user-1",
            userName: "avery",
            isAdministrator: false,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");

        var nextInvoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            _ =>
            {
                nextInvoked = true;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);

        var context = CreateContext(
            path: "/api/admin/config",
            method: HttpMethods.Get,
            localPort: 5275,
            sessionIdCookie: session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);

        var body = await ReadResponseBodyAsync(context);
        Assert.Contains("Administrator permissions required", body);
    }

    [Fact]
    public async Task InvokeAsync_AdminUser_DisallowedForUserButAllowedForAdmin_PassesThrough()
    {
        await using var auth = await AdminAuthSessionTestSupport.CreateLinkedAsync();
        var sessionService = auth.Service;
        var session = await auth.CreateSessionAsync(
            userId: "admin-1",
            userName: "admin",
            isAdministrator: true,
            jellyfinAccessToken: "token",
            jellyfinServerId: "server");

        var nextInvoked = false;
        var middleware = new AdminAuthenticationMiddleware(
            context =>
            {
                nextInvoked = true;
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);

        var context = CreateContext(
            path: "/api/admin/config",
            method: HttpMethods.Get,
            localPort: 5275,
            sessionIdCookie: session.SessionId);

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AdminApiOnMainPort_PassesThroughForDownstreamFilter()
    {
        var sessionService = AdminAuthSessionTestSupport.Create();
        var nextInvoked = false;

        var middleware = new AdminAuthenticationMiddleware(
            context =>
            {
                nextInvoked = true;
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            },
            sessionService,
            NullLogger<AdminAuthenticationMiddleware>.Instance);

        var context = CreateContext(
            path: "/api/admin/config",
            method: HttpMethods.Get,
            localPort: 5274);

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked);
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    private static DefaultHttpContext CreateContext(
        string path,
        string method,
        int localPort,
        string? sessionIdCookie = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        context.Connection.LocalPort = localPort;
        context.Response.Body = new MemoryStream();

        if (!string.IsNullOrWhiteSpace(sessionIdCookie))
        {
            context.Request.Headers.Cookie = $"{AdminAuthSessionService.SessionCookieName}={sessionIdCookie}";
        }

        return context;
    }

    private static async Task<string> ReadResponseBodyAsync(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }
}
