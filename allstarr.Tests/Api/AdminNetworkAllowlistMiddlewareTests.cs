using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using allstarr.Middleware;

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
        out Func<bool> nextInvoked)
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
            NullLogger<AdminNetworkAllowlistMiddleware>.Instance);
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
