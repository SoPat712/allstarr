using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using allstarr.Middleware;
using allstarr.Services.Admin;

namespace allstarr.Tests;

public class AdminNetworkAllowlistMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_AdminPortLoopback_AllowsRequest()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>(), out var nextInvoked);
        var context = CreateContext(5275, "127.0.0.1");

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked());
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AdminPortUntrustedSubnet_BlocksRequest()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>(), out var nextInvoked);
        var context = CreateContext(5275, "192.168.1.25");

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AdminPortTrustedSubnet_AllowsRequest()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>
        {
            ["Admin:TrustedSubnets"] = "192.168.1.0/24"
        }, out var nextInvoked);
        var context = CreateContext(5275, "192.168.1.25");

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked());
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_DefaultContainerGateway_AllowsHostPublishedLoopbackRequest()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>
        {
            ["Admin:Containerized"] = "true",
            ["Admin:ContainerGateway"] = "172.17.0.1"
        }, out var nextInvoked);
        var context = CreateContext(5275, "172.17.0.1");

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked());
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ExplicitLanMode_DoesNotImplicitlyTrustContainerGateway()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>
        {
            ["Admin:BindAnyIp"] = "true",
            ["Admin:Containerized"] = "true",
            ["Admin:ContainerGateway"] = "172.17.0.1"
        }, out var nextInvoked);
        var context = CreateContext(5275, "172.17.0.1");

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_NonAdminPort_BypassesAllowlist()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>(), out var nextInvoked);
        var context = CreateContext(8080, "8.8.8.8");

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked());
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    // A version 2 compose file with its default settings: the port answers, and nobody new is let in.
    private static readonly Dictionary<string, string?> Version2Defaults = new()
    {
        ["Storage:LegacyLayout"] = "true",
        ["Admin:BindAnyIp"] = "false"
    };

    [Theory]
    [InlineData("192.168.1.25")]
    [InlineData("172.18.0.1")]
    [InlineData("::ffff:10.0.0.7")]
    public async Task Version2Layout_WithDefaults_RefusesEveryOtherComputer(string remote)
    {
        // Trusted subnets did nothing in version 2 until ADMIN_BIND_ANY_IP was on, and still do nothing here.
        var middleware = CreateMiddleware(new Dictionary<string, string?>(Version2Defaults)
        {
            ["Admin:TrustedSubnets"] = "192.168.1.0/24,172.18.0.0/16,10.0.0.0/8",
            ["Admin:ContainerGateway"] = "172.18.0.1"
        }, out var nextInvoked);
        var context = CreateContext(5275, remote);

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task Version2Layout_WithDefaults_StillAnswersTheContainerItself(string remote)
    {
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked);
        var context = CreateContext(5275, remote);

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked());
    }

    [Fact]
    public async Task Version2Layout_WithDefaults_TellsABrowserWhichLinesToSet()
    {
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked);
        var context = CreateContext(5275, "192.168.1.25");
        context.Request.Method = "GET";
        context.Request.Path = "/";
        context.Request.Headers.Accept = "text/html,application/xhtml+xml";

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.StartsWith("text/html", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        var page = await ReadBody(context);
        Assert.Contains("192.168.1.25", page);
        Assert.Contains("ADMIN_BIND_ANY_IP=true\nADMIN_TRUSTED_SUBNETS=192.168.1.0/24", page);
        Assert.Contains("Music apps are not affected", page);
    }

    [Fact]
    public async Task Version2Layout_WithDefaults_OffersABrowserAnAccessCode()
    {
        var middleware = CreateMiddleware(Version2Defaults, out _);
        var context = CreateBrowserContext("192.168.1.25");

        await middleware.InvokeAsync(context);

        var page = await ReadBody(context);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Contains("<h2>Open it from this browser</h2>", page);
        Assert.Contains("<form method=\"post\" action=\"dashboard-access\"><input type=\"hidden\" name=\"step\" value=\"write\">", page);
        Assert.Contains("docker compose logs --since 20m allstarr | grep -o '\"AccessCode\":\"[^\"]*\"' | tail -n 1</pre>", page);
        Assert.Contains("name=\"code\"", page);
        Assert.Contains("stays allowed for 30 days", page);
        Assert.Contains("<h2>Or allow a whole network</h2>", page);
        Assert.Contains("ADMIN_BIND_ANY_IP=true\nADMIN_TRUSTED_SUBNETS=192.168.1.0/24", page);
    }

    [Fact]
    public async Task AskingForACode_WritesOneToTheLog_AndThePageThenSaysItIsWaiting()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked, access);
        var asked = CreateFormContext("192.168.1.25", "step=write");

        await middleware.InvokeAsync(asked);
        await middleware.InvokeAsync(CreateFormContext("192.168.1.77", "step=write"));

        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status303SeeOther, asked.Response.StatusCode);
        Assert.Equal("./", asked.Response.Headers.Location.ToString());
        Assert.Equal("no-store", asked.Response.Headers.CacheControl.ToString());
        Assert.Equal(0, asked.Response.Headers.SetCookie.Count);
        Assert.Single(access.Codes);

        access.Clock.Now += TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1);
        var context = CreateBrowserContext("192.168.1.25");
        await middleware.InvokeAsync(context);

        var page = await ReadBody(context);
        Assert.Contains("An access code is waiting in Allstarr's log. It works once, for 12 minutes more.", page);
        Assert.DoesNotContain("value=\"write\"", page);
        Assert.DoesNotContain(access.Codes[0], page);
    }

    [Fact]
    public async Task TheCodeFromTheLog_LetsThatBrowserIn_AndNobodyElse()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked, access);
        await middleware.InvokeAsync(CreateFormContext("172.18.0.1", "step=write"));
        var code = Assert.Single(access.Codes);

        // A dashboard served under a prefix posts to its own path and returns to its own start page.
        var entered = CreateFormContext("172.18.0.1", "code=" + Uri.EscapeDataString(code.ToLowerInvariant()), "/allstarr/dashboard-access");
        await middleware.InvokeAsync(entered);

        Assert.Equal(StatusCodes.Status303SeeOther, entered.Response.StatusCode);
        Assert.Equal("./", entered.Response.Headers.Location.ToString());
        var cookie = entered.Response.Headers.SetCookie.ToString();
        Assert.Contains("; max-age=2592000", cookie);
        Assert.Contains("; path=/", cookie);
        Assert.Contains("; samesite=lax", cookie);
        Assert.Contains("; httponly", cookie);
        Assert.DoesNotContain("; secure", cookie);
        var pass = PassFrom(entered);
        Assert.False(nextInvoked());

        // On Synology and Docker Desktop every computer has this address: only the browser with the pass gets in.
        var other = CreateBrowserContext("172.18.0.1");
        await middleware.InvokeAsync(other);
        Assert.Equal(StatusCodes.Status403Forbidden, other.Response.StatusCode);
        Assert.False(nextInvoked());

        var again = CreateFormContext("172.18.0.1", "code=" + code);
        await middleware.InvokeAsync(again);
        Assert.Equal(StatusCodes.Status403Forbidden, again.Response.StatusCode);
        Assert.Equal(0, again.Response.Headers.SetCookie.Count);
        Assert.Contains("That code did not work.", await ReadBody(again));

        var allowed = CreateBrowserContext("172.18.0.1", pass);
        allowed.Request.Path = "/api/admin/providers/status";
        await middleware.InvokeAsync(allowed);
        Assert.True(nextInvoked());
        Assert.Equal(StatusCodes.Status204NoContent, allowed.Response.StatusCode);
    }

    [Fact]
    public async Task ASecureRequest_GetsASecurePass()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out _, access);
        await middleware.InvokeAsync(CreateFormContext("192.168.1.25", "step=write"));
        var entered = CreateFormContext("192.168.1.25", "code=" + access.Codes[0]);
        entered.Request.Scheme = "https";

        await middleware.InvokeAsync(entered);

        Assert.Contains("; secure", entered.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task AWrongCode_GetsThePageAgain_AndNoPass()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked, access);
        await middleware.InvokeAsync(CreateFormContext("192.168.1.25", "step=write"));
        var context = CreateFormContext("192.168.1.25", "code=0000-0000-0000");

        await middleware.InvokeAsync(context);

        var page = await ReadBody(context);
        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.StartsWith("text/html", context.Response.ContentType);
        Assert.Equal(0, context.Response.Headers.SetCookie.Count);
        Assert.Contains("role=\"alert\">That code did not work.", page);
        Assert.Contains("An access code is waiting in Allstarr's log.", page);
        Assert.DoesNotContain("0000-0000-0000", page);
    }

    [Fact]
    public async Task APass_StopsWorkingAfterThirtyDays()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked, access);
        var pass = access.Service.CreatePass();
        access.Clock.Now += DashboardAccess.PassLifetime;

        var context = CreateBrowserContext("192.168.1.25", pass);
        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked());
        Assert.Contains("<h2>Open it from this browser</h2>", await ReadBody(context));
    }

    [Fact]
    public async Task AnAddressOnThePublicInternet_IsNotOfferedACode_AndCannotAskForOne()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked, access);
        var browser = CreateBrowserContext("203.0.113.9");
        var form = CreateFormContext("203.0.113.9", "step=write");

        await middleware.InvokeAsync(browser);
        await middleware.InvokeAsync(form);

        var page = await ReadBody(browser);
        Assert.Contains("public internet", page);
        Assert.DoesNotContain("dashboard-access", page);
        Assert.DoesNotContain("access code", page, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(StatusCodes.Status403Forbidden, form.Response.StatusCode);
        Assert.StartsWith("application/json", form.Response.ContentType);
        Assert.Empty(access.Codes);
        Assert.False(nextInvoked());
    }

    [Theory]
    [InlineData("application/json", "{\"step\":\"write\"}", "/dashboard-access")]
    [InlineData("application/x-www-form-urlencoded", "step=write", "/api/admin/auth/login")]
    [InlineData("multipart/form-data; boundary=x", "step=write", "/dashboard-access")]
    public async Task OnlyThePagesOwnForm_CanAskForACode(string contentType, string body, string path)
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out var nextInvoked, access);
        var context = CreateFormContext("192.168.1.25", body, path);
        context.Request.ContentType = contentType;

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Empty(access.Codes);
        Assert.False(nextInvoked());
    }

    [Fact]
    public async Task AnOverlongForm_IsNotRead()
    {
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(Version2Defaults, out _, access);
        var context = CreateFormContext("192.168.1.25", "step=write&padding=" + new string('a', 600));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Empty(access.Codes);
    }

    [Fact]
    public async Task WithRemoteAccessOn_ThereIsNoAccessCode_AndAPassOpensNothing()
    {
        // Once ADMIN_BIND_ANY_IP is on, the trusted networks decide alone, as in version 2.
        var access = new DashboardAccessHarness();
        var middleware = CreateMiddleware(new Dictionary<string, string?>
        {
            ["Storage:LegacyLayout"] = "true",
            ["Admin:BindAnyIp"] = "true",
            ["Admin:TrustedSubnets"] = "10.0.0.0/8"
        }, out var nextInvoked, access);
        var browser = CreateBrowserContext("192.168.1.25", access.Service.CreatePass());
        var form = CreateFormContext("192.168.1.25", "step=write");

        await middleware.InvokeAsync(browser);
        await middleware.InvokeAsync(form);

        var page = await ReadBody(browser);
        Assert.False(nextInvoked());
        Assert.Equal(StatusCodes.Status403Forbidden, browser.Response.StatusCode);
        Assert.Contains("<h2>To allow it</h2>", page);
        Assert.DoesNotContain("dashboard-access", page);
        Assert.Equal(StatusCodes.Status403Forbidden, form.Response.StatusCode);
        Assert.Empty(access.Codes);
    }

    [Fact]
    public async Task ARefusedProgram_StillGetsTheJsonAnswer()
    {
        var middleware = CreateMiddleware(Version2Defaults, out _);
        var context = CreateContext(5275, "192.168.1.25");
        context.Request.Method = "GET";
        context.Request.Headers.Accept = "application/json";

        await middleware.InvokeAsync(context);

        Assert.StartsWith("application/json", context.Response.ContentType);
        Assert.Contains("\"error\":\"Access denied\"", await ReadBody(context));
    }

    [Fact]
    public async Task ARefusedBrowserOnThePublicInternet_IsNotToldHowToGetIn()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?> { ["Admin:BindAnyIp"] = "true" }, out _);
        var context = CreateContext(5275, "203.0.113.9");
        context.Request.Method = "GET";
        context.Request.Headers.Accept = "text/html";

        await middleware.InvokeAsync(context);

        var page = await ReadBody(context);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Contains("public internet", page);
        Assert.DoesNotContain("ADMIN_TRUSTED_SUBNETS", page);
    }

    [Fact]
    public async Task Version2Layout_WithRemoteAccessOn_UsesTrustedSubnetsAsBefore()
    {
        var middleware = CreateMiddleware(new Dictionary<string, string?>
        {
            ["Storage:LegacyLayout"] = "true",
            ["Admin:BindAnyIp"] = "true",
            ["Admin:TrustedSubnets"] = "192.168.1.0/24"
        }, out var nextInvoked);

        await middleware.InvokeAsync(CreateContext(5275, "192.168.1.25"));

        Assert.True(nextInvoked());
    }

    private static async Task<string> ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    private static AdminNetworkAllowlistMiddleware CreateMiddleware(
        IDictionary<string, string?> configValues,
        out Func<bool> nextInvoked,
        DashboardAccessHarness? access = null)
    {
        var invoked = false;
        nextInvoked = () => invoked;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        return new AdminNetworkAllowlistMiddleware(
            context =>
            {
                invoked = true;
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            },
            configuration,
            NullLogger<AdminNetworkAllowlistMiddleware>.Instance,
            (access ?? new DashboardAccessHarness()).Service);
    }

    private static DefaultHttpContext CreateBrowserContext(string remoteIp, string? pass = null)
    {
        var context = CreateContext(5275, remoteIp);
        context.Request.Method = "GET";
        context.Request.Path = "/";
        context.Request.Headers.Accept = "text/html,application/xhtml+xml";
        if (pass != null) context.Request.Headers.Cookie = $"{DashboardAccess.CookieName}={pass}";
        return context;
    }

    private static DefaultHttpContext CreateFormContext(string remoteIp, string body, string path = "/dashboard-access")
    {
        var context = CreateContext(5275, remoteIp);
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }

    private static string PassFrom(HttpContext context)
    {
        var cookie = context.Response.Headers.SetCookie.ToString();
        Assert.StartsWith(DashboardAccess.CookieName + "=", cookie);
        return cookie[(DashboardAccess.CookieName.Length + 1)..cookie.IndexOf(';')];
    }

    private static DefaultHttpContext CreateContext(int localPort, string remoteIp)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = localPort;
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.Request.Path = "/api/admin/providers/status";
        context.Response.Body = new MemoryStream();
        return context;
    }
}
