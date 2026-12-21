using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Artwork;
using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

// The administrator who connects the media server is signed in by that same step, so the dashboard doesn't ask again
// after the restart; the session is the ordinary kind, checked again by the restarted process.
public sealed partial class BackendSetupServiceTests
{
    private readonly EphemeralDataProtectionProvider protection = new();

    private AdminAuthSessionService Sessions(IdentityOptions identity, IAdminBackendSessionValidator? validator = null) =>
        new(new EfAdminAuthSessionStore(factory), protection, NullLogger<AdminAuthSessionService>.Instance,
            contextFactory: factory, identityOptions: identity, backendSessionValidator: validator);

    private AdminSetupSignIn SignIn(IdentityOptions? identity = null)
    {
        identity ??= new IdentityOptions();
        return new(verifier.Object, new BackendIdentityResolver(factory, storage, identity, clock), Sessions(identity), identity,
            NullLogger<AdminSetupSignIn>.Instance);
    }

    private void AcceptDashboard(string userId = "principal-fixture") => verifier.Setup(item => item.SignInForDashboardAsync(
            "http://backend-fixture:8096", "admin-fixture", "private-password-fixture", It.IsAny<CancellationToken>()))
        .ReturnsAsync(new BackendDashboardSignIn(new AdminOidcBackendUser(userId, "Administrator", true, "dashboard-token-fixture"),
            "server-fixture"));

    private (BackendSetupController Controller, DefaultHttpContext Context) SetupController(AdminSetupSignIn signIn)
    {
        var antiforgery = new Mock<IAntiforgery>();
        antiforgery.Setup(item => item.IsRequestValidAsync(It.IsAny<HttpContext>())).ReturnsAsync(true);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(configuration).BuildServiceProvider()
        };
        return (new BackendSetupController(Service(), storage, antiforgery.Object, Mock.Of<IHostApplicationLifetime>(), signIn)
        { ControllerContext = new() { HttpContext = context } }, context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetupSignIn_TheAdministratorWhoConnectedIsSignedInAfterTheRestart(bool scans)
    {
        Accept();
        AcceptDashboard();
        var (controller, context) = SetupController(SignIn());

        var saved = Assert.IsType<OkObjectResult>(await controller.Save(Request(scans), default));

        var response = JsonSerializer.SerializeToElement(saved.Value);
        Assert.True(response.GetProperty("signedIn").GetBoolean());
        Assert.DoesNotContain("token-fixture", response.GetRawText(), StringComparison.Ordinal);
        var cookie = context.Response.Headers.SetCookie.ToString();
        Assert.Contains(AdminAuthSessionService.SessionCookieName + "=", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        var sessionId = cookie.Split(';')[0].Split('=', 2)[1];

        await using var db = new AllstarrDbContext(database.Options);
        var user = await db.Users.SingleAsync();
        Assert.Equal(("jellyfin", "primary", "principal-fixture", true), (user.BackendType, user.BackendInstanceId, user.BackendPrincipalId, user.IsAdmin));
        var record = await db.AdminAuthSessions.SingleAsync();
        Assert.Equal(sessionId, record.Id);
        Assert.DoesNotContain("dashboard-token-fixture", record.ProtectedPayload, StringComparison.Ordinal);
        Assert.DoesNotContain("principal-fixture", record.ProtectedPayload, StringComparison.Ordinal);

        // The restarted process checks the session as it checks any other, and finds the same administrator.
        var restored = await Sessions(new IdentityOptions { BackendInstanceId = "primary" }, HealthyAdminBackendSessionValidator.Instance)
            .GetValidSessionAsync(sessionId);
        Assert.NotNull(restored);
        Assert.Equal(("principal-fixture", true, "Jellyfin", user.Id), (restored.UserId, restored.IsAdministrator, restored.BackendType, restored.AllstarrUserId));
        Assert.False(restored.IsPersistent);
        // A token of the dashboard's own: signing out never ends the one kept for library scans.
        Assert.Equal("dashboard-token-fixture", restored.JellyfinAccessToken);
        verifier.Verify(item => item.EndSessionAsync(It.IsAny<BackendType>(), It.IsAny<string>(),
            It.Is<AdminOidcBackendUser>(account => account.AccessToken == "dashboard-token-fixture"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetupSignIn_AnotherAccountBehindTheSameNameGetsNoSessionAndItsSignInIsClosed()
    {
        Accept();
        AcceptDashboard(userId: "someone-else");
        var (controller, context) = SetupController(SignIn());

        var saved = Assert.IsType<OkObjectResult>(await controller.Save(Request(), default));

        Assert.False(JsonSerializer.SerializeToElement(saved.Value).GetProperty("signedIn").GetBoolean());
        Assert.True(Service().IsConfigured);
        Assert.Empty(context.Response.Headers.SetCookie.ToString());
        await using var db = new AllstarrDbContext(database.Options);
        Assert.Empty(await db.AdminAuthSessions.ToListAsync());
        Assert.Empty(await db.Users.ToListAsync());
        verifier.Verify(item => item.EndSessionAsync(BackendType.Jellyfin, "http://backend-fixture:8096",
            It.Is<AdminOidcBackendUser>(account => account.AccessToken == "dashboard-token-fixture"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetupSignIn_AFailedSignInStillSavesTheConnection()
    {
        Accept();
        verifier.Setup(item => item.SignInForDashboardAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("backend-fixture unreachable"));
        var (controller, _) = SetupController(SignIn());

        var saved = Assert.IsType<OkObjectResult>(await controller.Save(Request(), default));

        Assert.False(JsonSerializer.SerializeToElement(saved.Value).GetProperty("signedIn").GetBoolean());
        Assert.True(Service().IsConfigured);
        await using var db = new AllstarrDbContext(database.Options);
        Assert.Empty(await db.AdminAuthSessions.ToListAsync());
    }

    [Fact]
    public async Task SetupSignIn_ADeploymentOnAnotherBackendInstanceSignsInAfterTheRestart()
    {
        Accept();
        var session = await SignIn(new IdentityOptions { BackendInstanceId = "other-fixture" })
            .SignInAsync(await Service().SaveAsync(Request(), default), "admin-fixture", "private-password-fixture", default);

        Assert.Null(session);
        verifier.Verify(item => item.SignInForDashboardAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetupSignIn_SubsonicKeepsTheSaltedTokenAPasswordSignInKeeps()
    {
        AcceptSubsonic();
        var session = await SignIn().SignInAsync(await Service().SaveAsync(SubsonicRequest(scans: true), default),
            "admin-fixture", "private-password-fixture", default);

        Assert.NotNull(session);
        Assert.Equal(("Admin-Fixture", "Subsonic", ""), (session.UserId, session.BackendType, session.JellyfinAccessToken));
        Assert.Equal("Admin-Fixture", session.SubsonicReadAuthentication!["u"]);
        Assert.DoesNotContain("p", session.SubsonicReadAuthentication.Keys);
        await using var db = new AllstarrDbContext(database.Options);
        // The same user the library grant was kept for, not a second one.
        var user = await db.Users.SingleAsync();
        Assert.Equal(user.Id, session.AllstarrUserId);
        Assert.DoesNotContain("private-password-fixture", (await db.AdminAuthSessions.SingleAsync()).ProtectedPayload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupSignIn_TheProcessWaitingToRestartLeavesTheNewSessionAndItsCookieAlone()
    {
        Accept();
        AcceptDashboard();
        var (setup, context) = SetupController(SignIn());
        Assert.IsType<OkObjectResult>(await setup.Save(Request(), default));
        var sessionId = context.Response.Headers.SetCookie.ToString().Split(';')[0].Split('=', 2)[1];
        var request = new DefaultHttpContext();
        request.Request.Headers.Cookie = $"{AdminAuthSessionService.SessionCookieName}={sessionId}";
        var sessions = Sessions(new IdentityOptions(), Mock.Of<IAdminBackendSessionValidator>(MockBehavior.Strict));
        var auth = new AdminAuthController(Options.Create(new JellyfinSettings()), Options.Create(new SubsonicSettings()),
            configuration, Mock.Of<IHttpClientFactory>(), sessions, NullLogger<AdminAuthController>.Instance,
            new MediaAssetResolver(new TestMemoryApplicationCache(), NullLogger<MediaAssetResolver>.Instance))
        { ControllerContext = new() { HttpContext = request } };

        var me = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await auth.GetCurrentSession()).Value);

        Assert.False(me.GetProperty("authenticated").GetBoolean());
        Assert.True(me.GetProperty("restartPending").GetBoolean());
        Assert.Empty(request.Response.Headers.SetCookie.ToString());
        await using var db = new AllstarrDbContext(database.Options);
        Assert.Equal(sessionId, (await db.AdminAuthSessions.SingleAsync()).Id);
    }
}
