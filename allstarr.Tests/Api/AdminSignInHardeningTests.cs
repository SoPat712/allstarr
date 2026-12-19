using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Controllers;
using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

/// <summary>
/// Dashboard sign-in with a media-server password and with single sign-on: the switch that leaves only single sign-on,
/// and the properties both paths have to keep.
/// </summary>
public sealed class AdminSignInHardeningTests
{
    private const string RightPassword = "right-password";

    [Fact]
    public async Task PasswordSignInOff_RefusesEveryPasswordAlike_WithoutAskingTheMediaServer()
    {
        await using var fixture = await SignInFixture.CreateAsync(storedPasswordSignIn: false);
        Assert.False(fixture.Policy.Allowed);

        var bodies = new List<string>();
        foreach (var (user, password) in new[] { ("alice", RightPassword), ("alice", "wrong"), ("nobody-here", "x") })
        {
            var result = await fixture.Auth(fixture.Context()).Login(new() { Username = user, Password = password });
            var refused = Assert.IsType<UnauthorizedObjectResult>(result);
            bodies.Add(JsonSerializer.Serialize(refused.Value));
        }

        Assert.Single(bodies.Distinct());
        Assert.Contains(AdminPasswordSignInPolicy.RefusalMessage, bodies[0]);
        Assert.Equal(0, fixture.Native.SignIns);
    }

    [Fact]
    public async Task PasswordSignInOff_StillTakesThePasswordInsideThePendingLinkStep_AndGivesAnSsoSession()
    {
        await using var fixture = await SignInFixture.CreateAsync(storedPasswordSignIn: false);
        var context = fixture.Context(pendingSubject: "subject-alice");

        var result = await fixture.Auth(context).Login(new()
        {
            Username = "alice",
            Password = RightPassword,
            RememberMe = true,
            LinkOidc = true
        });

        Assert.IsType<OkObjectResult>(result);
        var session = Assert.IsType<AdminAuthSession>(await fixture.Sessions.GetValidSessionAsync(SignInFixture.SessionCookie(context)));
        Assert.NotNull(session.OidcSecretReferenceId);
        Assert.False(session.IsPersistent);
        Assert.Null(fixture.Authentication.Pending);
        Assert.True(await fixture.Links.IsLinkedAsync(session, default));
    }

    [Fact]
    public async Task LinkStepWithoutAPendingSsoIdentity_IsRefused_EvenWhenPasswordsAreOff()
    {
        await using var fixture = await SignInFixture.CreateAsync(storedPasswordSignIn: false);

        var result = await fixture.Auth(fixture.Context()).Login(new()
        {
            Username = "alice",
            Password = RightPassword,
            LinkOidc = true
        });

        Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(0, fixture.Native.SignIns);
    }

    [Fact]
    public async Task TurningOff_EndsPasswordSessionsAtOnce_AndKeepsSsoSessions()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var listener = await fixture.PasswordSignInAsync("bob");
        var adminPassword = await fixture.PasswordSignInAsync("alice");
        var adminSso = await fixture.LinkAsync("alice");

        var saved = await fixture.Settings.SaveAsync(adminSso, passwordSignIn: false, expectedRevision: null, default);

        Assert.False(saved.PasswordSignIn);
        Assert.False(saved.Effective);
        Assert.False(fixture.Policy.Allowed);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var ids = await db.AdminAuthSessions.Select(item => item.Id).ToListAsync();
            Assert.DoesNotContain(listener.SessionId, ids);
            Assert.DoesNotContain(adminPassword.SessionId, ids);
            Assert.Contains(adminSso.SessionId, ids);
        }
        Assert.NotNull(await fixture.Sessions.GetValidSessionAsync(adminSso.SessionId));
        var stored = await fixture.RuntimeSettings.GetAsync(AdminPasswordSignInPolicy.SettingKey);
        Assert.Equal(RuntimeSettingOrigin.Durable, stored.Origin);
        Assert.Equal("false", stored.NormalizedValue);

        var back = await fixture.Settings.SaveAsync(adminSso, passwordSignIn: true, stored.Revision, default);
        Assert.True(back.Effective);
        Assert.True(fixture.Policy.Allowed);
    }

    [Fact]
    public async Task APasswordSessionTheSwitchMissed_EndsOnItsNextRequest()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var session = await fixture.PasswordSignInAsync("bob");

        fixture.Policy.Store(false);

        Assert.Null(await fixture.Sessions.GetValidSessionAsync(session.SessionId));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.False(await db.AdminAuthSessions.AnyAsync(item => item.Id == session.SessionId));
    }

    [Fact]
    public async Task TurningOff_IsRefused_UnlessSsoWorksForTheAdministratorRightNow()
    {
        await using (var noSso = await SignInFixture.CreateAsync(ssoEnabled: false))
        {
            var admin = await noSso.PasswordSignInAsync("alice");
            var refused = await Assert.ThrowsAsync<AdminSignInLockoutException>(() =>
                noSso.Settings.SaveAsync(admin, false, null, default));
            Assert.Contains("Set up single sign-on first", refused.Message);
            Assert.True(noSso.Policy.Allowed);
        }

        await using var fixture = await SignInFixture.CreateAsync();
        var unlinked = await fixture.PasswordSignInAsync("alice");
        var notLinked = await Assert.ThrowsAsync<AdminSignInLockoutException>(() =>
            fixture.Settings.SaveAsync(unlinked, false, null, default));
        Assert.Contains("Link your own account", notLinked.Message);
        Assert.Contains("Link your own account", (await fixture.Settings.GetAsync(unlinked, default)).CannotTurnOffReason);

        var sso = await fixture.LinkAsync("alice");
        var passwordSession = await fixture.PasswordSignInAsync("alice");
        var notThroughSso = await Assert.ThrowsAsync<AdminSignInLockoutException>(() =>
            fixture.Settings.SaveAsync(passwordSession, false, null, default));
        Assert.Contains("Sign out and back in with single sign-on", notThroughSso.Message);

        var listener = await fixture.PasswordSignInAsync("bob");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Settings.SaveAsync(listener, true, null, default));

        Assert.True(fixture.Policy.Allowed);
        Assert.Null((await fixture.Settings.GetAsync(sso, default)).CannotTurnOffReason);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.False(await db.RuntimeSettings.AnyAsync(item => item.Key == AdminPasswordSignInPolicy.SettingKey));
    }

    [Theory]
    [InlineData(true, "false", null, false)]
    [InlineData(true, "false", "true", true)]
    [InlineData(true, "true", "false", false)]
    [InlineData(true, "true", "", true)]
    [InlineData(true, null, null, true)]
    // Without working single sign-on, passwords always work, whatever was saved or set.
    [InlineData(false, "false", null, true)]
    [InlineData(false, "true", "false", true)]
    public void TheContainerValueWins_AndPasswordsReturnWithoutSso(bool ssoEnabled, string? stored, string? environment,
        bool allowed)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AdminPasswordSignInPolicy.SettingKey] = stored,
            [AdminPasswordSignInPolicy.OverrideKey] = environment
        }).Build();

        var policy = new AdminPasswordSignInPolicy(configuration, new AdminOidcOptions { Enabled = ssoEnabled });

        Assert.Equal(allowed, policy.Allowed);
        Assert.Equal(bool.TryParse(environment, out var value) ? value : null, policy.EnvironmentOverride);
    }

    [Fact]
    public void TheRecoveryValueComesFromTheContainer()
    {
        var mapping = Assert.Single(RuntimeEnvConfiguration.MapEnvVarToConfiguration("ADMIN_PASSWORD_SIGN_IN", "true"));
        Assert.Equal(AdminPasswordSignInPolicy.OverrideKey, mapping.Key);
        Assert.Equal("true", mapping.Value);
        var root = Directory.CreateTempSubdirectory("allstarr-env-");
        try
        {
            var path = Path.Combine(root.FullName, ".env");
            File.WriteAllText(path, "ADMIN_PASSWORD_SIGN_IN=true\n");
            var configuration = new ConfigurationManager();
            RuntimeEnvConfiguration.AddBootstrapOverrides(configuration, path);
            Assert.Equal("true", configuration[AdminPasswordSignInPolicy.OverrideKey]);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task EnvironmentRecovery_LetsPasswordsBackIn_AfterTheyWereTurnedOff()
    {
        await using var fixture = await SignInFixture.CreateAsync(storedPasswordSignIn: false, environmentOverride: "true");

        var result = await fixture.Auth(fixture.Context()).Login(new() { Username = "alice", Password = RightPassword });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, fixture.Native.SignIns);
    }

    [Fact]
    public async Task Disconnecting_IsRefusedWhileSsoIsTheOnlyWayIn()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var sso = await fixture.LinkAsync("alice");
        await fixture.Settings.SaveAsync(sso, false, null, default);

        var context = fixture.Context(sso.SessionId);
        var refused = Assert.IsType<ConflictObjectResult>(await fixture.OidcController(context).Unlink(default));
        Assert.Contains("only way in", JsonSerializer.Serialize(refused.Value));
        Assert.True(await fixture.Links.IsLinkedAsync(sso, default));
        Assert.NotNull(await fixture.Sessions.GetValidSessionAsync(sso.SessionId));

        using var status = await fixture.StatusAsync(sso.SessionId);
        Assert.False(status.RootElement.GetProperty("passwordSignIn").GetBoolean());
        Assert.True(status.RootElement.GetProperty("signedInWithSso").GetBoolean());
        Assert.True(status.RootElement.GetProperty("linked").GetBoolean());
    }

    [Fact]
    public async Task Disconnecting_NeedsASessionAndTheFormToken_ThenEndsSsoSessions()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var sso = await fixture.LinkAsync("alice");

        Assert.IsType<UnauthorizedResult>(await fixture.OidcController(fixture.Context()).Unlink(default));
        fixture.FormTokenValid = false;
        Assert.IsType<BadRequestObjectResult>(await fixture.OidcController(fixture.Context(sso.SessionId)).Unlink(default));
        Assert.True(await fixture.Links.IsLinkedAsync(sso, default));

        fixture.FormTokenValid = true;
        var context = fixture.Context(sso.SessionId);
        Assert.IsType<OkObjectResult>(await fixture.OidcController(context).Unlink(default));
        Assert.Null(await fixture.Sessions.GetValidSessionAsync(sso.SessionId));
        Assert.Contains(context.Response.Headers.SetCookie,
            cookie => cookie!.StartsWith(AdminAuthSessionService.SessionCookieName + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SigningIn_ReplacesTheSessionTheBrowserAlreadyHad()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var earlier = await fixture.PasswordSignInAsync("alice");

        var context = fixture.Context(earlier.SessionId);
        Assert.IsType<OkObjectResult>(await fixture.Auth(context).Login(new() { Username = "alice", Password = RightPassword }));

        var next = SignInFixture.SessionCookie(context);
        Assert.NotEqual(earlier.SessionId, next);
        Assert.Null(await fixture.Sessions.GetValidSessionAsync(earlier.SessionId));
        Assert.NotNull(await fixture.Sessions.GetValidSessionAsync(next));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSessionCookieIsHttpOnlyStrictAndSecureOverHttps(bool https)
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var context = fixture.Context(https: https);

        Assert.IsType<OkObjectResult>(await fixture.Auth(context).Login(new() { Username = "alice", Password = RightPassword }));

        var cookie = Assert.Single(context.Response.Headers.SetCookie,
            item => item!.StartsWith(AdminAuthSessionService.SessionCookieName + "=", StringComparison.Ordinal))!.ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        Assert.Contains("path=/", cookie);
        Assert.Equal(https, cookie.Contains("; secure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SigningOut_EndsTheSessionOnTheServer()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var session = await fixture.PasswordSignInAsync("alice");

        Assert.IsType<OkObjectResult>(await fixture.Auth(fixture.Context(session.SessionId)).Logout());

        Assert.Null(await fixture.Sessions.GetValidSessionAsync(session.SessionId));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.False(await db.AdminAuthSessions.AnyAsync(item => item.Id == session.SessionId));
    }

    [Fact]
    public async Task TooManyWrongPasswordsForOneName_StopThatName_FromAnyAddress()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        for (var attempt = 0; attempt < AdminSignInAttemptLimiter.FailureLimit; attempt++)
            Assert.IsType<UnauthorizedObjectResult>(await fixture.Auth(fixture.Context(address: $"198.51.100.{attempt + 1}"))
                .Login(new() { Username = attempt % 2 == 0 ? "alice" : " ALICE ", Password = "wrong" }));

        var context = fixture.Context(address: "192.0.2.77");
        var limited = Assert.IsType<ObjectResult>(await fixture.Auth(context).Login(new() { Username = "alice", Password = RightPassword }));

        Assert.Equal(StatusCodes.Status429TooManyRequests, limited.StatusCode);
        Assert.Contains(AdminSignInRateLimiting.RejectionMessage, JsonSerializer.Serialize(limited.Value));
        Assert.True(int.Parse(context.Response.Headers.RetryAfter.ToString(), System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.Equal(AdminSignInAttemptLimiter.FailureLimit, fixture.Native.SignIns);
        Assert.IsType<OkObjectResult>(await fixture.Auth(fixture.Context()).Login(new() { Username = "bob", Password = RightPassword }));
    }

    [Fact]
    public void UsernameLimit_EndsWithItsWindow()
    {
        var time = new ManualTime();
        var limiter = new AdminSignInAttemptLimiter(time);
        for (var attempt = 0; attempt < AdminSignInAttemptLimiter.FailureLimit - 1; attempt++) limiter.RecordFailure("alice");
        Assert.Null(limiter.RetryAfter("alice"));
        limiter.RecordFailure("Alice");
        Assert.InRange(limiter.RetryAfter("alice")!.Value, TimeSpan.FromMinutes(14), AdminSignInAttemptLimiter.Window);
        Assert.Null(limiter.RetryAfter("bob"));
        time.Now += AdminSignInAttemptLimiter.Window;
        Assert.Null(limiter.RetryAfter("alice"));
    }

    [Fact]
    public async Task SsoStart_GoesOnlyToTheConfiguredAddress_WhateverTheRequestAsks()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var context = fixture.Context();
        context.Request.QueryString = new("?returnUrl=https%3A%2F%2Fattacker.example.com&redirect_uri=https%3A%2F%2Fattacker.example.com");

        var challenge = Assert.IsType<ChallengeResult>(await fixture.OidcController(context).Login());
        Assert.Equal("https://music.example.com/api/admin/auth/oidc/complete", challenge.Properties!.RedirectUri);
        Assert.Equal(new[] { AdminOidcOptions.Scheme }, challenge.AuthenticationSchemes);

        var failed = Assert.IsType<RedirectResult>(await fixture.OidcController(fixture.Context()).Complete(default));
        Assert.Equal("https://music.example.com/?oidc=failed", failed.Url);
    }

    [Fact]
    public async Task SsoCompletion_ForALinkedIdentity_ReplacesTheEarlierSession()
    {
        await using var fixture = await SignInFixture.CreateAsync();
        var linked = await fixture.LinkAsync("alice");
        var earlier = await fixture.PasswordSignInAsync("alice");

        var context = fixture.Context(earlier.SessionId, pendingSubject: "subject-alice");
        var done = Assert.IsType<RedirectResult>(await fixture.OidcController(context).Complete(default));

        Assert.Equal("https://music.example.com/", done.Url);
        Assert.Null(await fixture.Sessions.GetValidSessionAsync(earlier.SessionId));
        var next = SignInFixture.SessionCookie(context);
        Assert.NotEqual(linked.SessionId, next);
        Assert.NotNull((await fixture.Sessions.GetValidSessionAsync(next))!.OidcSecretReferenceId);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

internal sealed partial class SignInFixture : IAsyncDisposable
{
    private readonly SqliteTestDatabase _database;
    private readonly DirectoryInfo _keys;
    private readonly IConfiguration _configuration;
    private readonly JellyfinSettings _jellyfin = new() { Url = "http://jellyfin.test" };
    private readonly BackendIdentityResolver _identities;
    private readonly EncryptedSecretStore _secrets;
    private readonly AdminSignInAttemptLimiter _attempts = new(TimeProvider.System);
    private readonly IServiceProvider _services;

    private SignInFixture(SqliteTestDatabase database, DirectoryInfo keys, bool ssoEnabled, bool storedPasswordSignIn,
        string? environmentOverride)
    {
        _database = database;
        _keys = keys;
        Factory = new AdminAuthTestDbContextFactory(database.Options);
        var identity = new IdentityOptions();
        var storage = new DurableStorageState(database.StorageOptions);
        storage.Set(DurableStorageReadiness.Ready);
        _identities = new BackendIdentityResolver(Factory, storage, identity, new SystemPlatformClock());
        var secretOptions = new SecretStoreOptions { KeyRingPath = Path.Combine(keys.FullName, "keys.json") };
        File.WriteAllText(secretOptions.KeyRingPath, JsonSerializer.Serialize(new
        {
            activeKeyId = "fixture",
            keys = new Dictionary<string, string> { ["fixture"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(secretOptions.KeyRingPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _secrets = new EncryptedSecretStore(Factory, new(secretOptions), secretOptions, new SystemPlatformClock());
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backend:Type"] = "Jellyfin",
            [AdminPasswordSignInPolicy.SettingKey] = storedPasswordSignIn ? "true" : "false",
            [AdminPasswordSignInPolicy.OverrideKey] = environmentOverride
        }).Build();
        Oidc = new AdminOidcOptions
        {
            Enabled = ssoEnabled,
            ClientId = "allstarr-test",
            DisplayName = "Home SSO",
            PublicUrl = "https://music.example.com"
        };
        Policy = new AdminPasswordSignInPolicy(_configuration, Oidc);
        var clients = new Clients(Native);
        var backend = new AdminOidcBackendAuthentication(_configuration, Options.Create(_jellyfin),
            Options.Create(new SubsonicSettings()), clients);
        Sessions = new AdminAuthSessionService(new EfAdminAuthSessionStore(Factory), new EphemeralDataProtectionProvider(),
            NullLogger<AdminAuthSessionService>.Instance, Factory, Oidc, backend, identity, passwordSignIn: Policy);
        Links = new AdminOidcLinks(Factory, _secrets, identity, backend, _identities, Sessions);
        RuntimeSettings = new DurableRuntimeSettingsService(Factory, _configuration, new SystemPlatformClock(),
            new RuntimeSettingsChangeSignal());
        Settings = new AdminPasswordSignInSettingsService(Factory, RuntimeSettings, Policy, Oidc, Links, Sessions);
        _services = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(Authentication)
            .AddSingleton(Oidc)
            .BuildServiceProvider();
    }

    public static async Task<SignInFixture> CreateAsync(bool ssoEnabled = true, bool storedPasswordSignIn = true,
        string? environmentOverride = null) =>
        new(await SqliteTestDatabase.CreateAsync(), Directory.CreateTempSubdirectory("allstarr-sign-in-tests-"),
            ssoEnabled, storedPasswordSignIn, environmentOverride);

    public IDbContextFactory<AllstarrDbContext> Factory { get; }
    public AdminOidcOptions Oidc { get; }
    public AdminPasswordSignInPolicy Policy { get; }
    public AdminAuthSessionService Sessions { get; }
    public AdminOidcLinks Links { get; }
    public DurableRuntimeSettingsService RuntimeSettings { get; }
    public AdminPasswordSignInSettingsService Settings { get; }
    public JellyfinFixture Native { get; } = new();
    public PendingSignIn Authentication { get; } = new();
    public bool FormTokenValid { get; set; } = true;

    public DefaultHttpContext Context(string? sessionId = null, bool https = true, string? pendingSubject = null,
        string address = "192.0.2.10")
    {
        if (pendingSubject != null)
            Authentication.Pending = new(new ClaimsIdentity(
                [new Claim("iss", "https://idp.example.com"), new Claim("sub", pendingSubject)], AdminOidcOptions.Scheme));
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Request.Scheme = https ? "https" : "http";
        context.Request.Host = new("music.example.com");
        context.Connection.LocalPort = 5275;
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        if (sessionId != null) context.Request.Headers.Cookie = AdminAuthSessionService.SessionCookieName + "=" + sessionId;
        return context;
    }

    public AdminAuthController Auth(HttpContext context)
    {
        var csrf = new Mock<IAntiforgery>();
        csrf.Setup(item => item.IsRequestValidAsync(It.IsAny<HttpContext>())).ReturnsAsync(() => FormTokenValid);
        return new AdminAuthController(Options.Create(_jellyfin), Options.Create(new SubsonicSettings()), _configuration,
            new Clients(Native), Sessions, NullLogger<AdminAuthController>.Instance, null!, _identities,
            oidcOptions: Oidc, oidcLinks: Links, antiforgery: csrf.Object, secrets: _secrets, passwordSignIn: Policy,
            attempts: _attempts)
        {
            ControllerContext = new() { HttpContext = context }
        };
    }

    public AdminOidcController OidcController(HttpContext context)
    {
        var csrf = new Mock<IAntiforgery>();
        csrf.Setup(item => item.IsRequestValidAsync(It.IsAny<HttpContext>())).ReturnsAsync(() => FormTokenValid);
        csrf.Setup(item => item.GetAndStoreTokens(It.IsAny<HttpContext>()))
            .Returns(new AntiforgeryTokenSet("fixture-token", "fixture-cookie", "form", "X-Allstarr-CSRF"));
        return new AdminOidcController(Oidc, Links, Sessions, csrf.Object, NullLogger<AdminOidcController>.Instance, Policy)
        {
            ControllerContext = new() { HttpContext = context }
        };
    }

    public async Task<AdminAuthSession> PasswordSignInAsync(string user)
    {
        var context = Context();
        Assert.IsType<OkObjectResult>(await Auth(context).Login(new() { Username = user, Password = "right-password" }));
        return (await Sessions.GetValidSessionAsync(SessionCookie(context)))!;
    }

    public async Task<AdminAuthSession> LinkAsync(string user)
    {
        var context = Context(pendingSubject: "subject-" + user);
        Assert.IsType<OkObjectResult>(await Auth(context).Login(new()
        {
            Username = user,
            Password = "right-password",
            LinkOidc = true
        }));
        var session = (await Sessions.GetValidSessionAsync(SessionCookie(context)))!;
        Assert.NotNull(session.OidcSecretReferenceId);
        return session;
    }

    public async Task<JsonDocument> StatusAsync(string sessionId)
    {
        var ok = Assert.IsType<OkObjectResult>(await OidcController(Context(sessionId)).Status(default));
        return JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
    }

    public static string SessionCookie(HttpContext context)
    {
        var header = context.Response.Headers.SetCookie.Last(item =>
            item!.StartsWith(AdminAuthSessionService.SessionCookieName + "=", StringComparison.Ordinal))!;
        return header[(AdminAuthSessionService.SessionCookieName.Length + 1)..header.IndexOf(';')];
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        _keys.Delete(true);
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    /// <summary>A Jellyfin server with two accounts: alice (an administrator) and bob.</summary>
    internal sealed partial class JellyfinFixture : HttpMessageHandler
    {
        public int SignIns { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/AuthenticateByName")
            {
                SignIns++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var name = body.RootElement.GetProperty("Username").GetString();
                if (body.RootElement.GetProperty("Pw").GetString() != "right-password" || name is not ("alice" or "bob"))
                    return new(HttpStatusCode.Unauthorized);
                return Json(new { AccessToken = "token-" + name, ServerId = "server-1", User = User(name) });
            }
            if (path == "/Users/Me")
            {
                var match = TokenPattern().Match(request.Headers.GetValues("Authorization").Single());
                return match.Success ? Json(User(match.Groups[1].Value)) : new(HttpStatusCode.Unauthorized);
            }
            return new(HttpStatusCode.NotFound);
        }

        private static object User(string name) => new
        {
            Id = name,
            Name = name == "alice" ? "Alice" : "Bob",
            Policy = new { IsAdministrator = name == "alice", IsDisabled = false }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        [GeneratedRegex("Token=\"token-([a-z]+)\"")]
        private static partial Regex TokenPattern();
    }

    /// <summary>Stands in for the cookie that holds an identity just back from the identity provider.</summary>
    internal sealed class PendingSignIn : IAuthenticationService
    {
        public ClaimsPrincipal? Pending { get; set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(scheme == AdminOidcOptions.PendingScheme && Pending != null
                ? AuthenticateResult.Success(new AuthenticationTicket(Pending, scheme))
                : AuthenticateResult.NoResult());

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            Task.CompletedTask;

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            if (scheme == AdminOidcOptions.PendingScheme) Pending = null;
            return Task.CompletedTask;
        }
    }
}
