using allstarr.Services.Admin;
using System.Net;

namespace allstarr.Middleware;

/// <summary>
/// Restricts admin port (5275) access to loopback and configured trusted subnets.
/// </summary>
public class AdminNetworkAllowlistMiddleware
{
    private const int AdminPort = 5275;
    private const int LongestAccessForm = 512;
    private readonly RequestDelegate _next;
    private readonly ILogger<AdminNetworkAllowlistMiddleware> _logger;
    private readonly DashboardAccess _access;
    private readonly List<IPNetwork> _trustedSubnets;
    private readonly IReadOnlySet<IPAddress> _containerGateways;
    private readonly bool _guidanceOnly;
    private readonly Lazy<IReadOnlyList<IPNetwork>> _containerNetworks = new(AdminNetworkBindingPolicy.ReadContainerNetworks);

    public AdminNetworkAllowlistMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        ILogger<AdminNetworkAllowlistMiddleware> logger,
        DashboardAccess access)
    {
        _next = next;
        _logger = logger;
        _access = access;
        _trustedSubnets = AdminNetworkBindingPolicy.ParseTrustedSubnets(configuration);
        _containerGateways = AdminNetworkBindingPolicy.ResolveContainerGateways(configuration);
        _guidanceOnly = AdminNetworkBindingPolicy.AnswersOnlyWithGuidance(configuration);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort != AdminPort)
        {
            await _next(context);
            return;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        var normalizedRemoteIp = remoteIp == null ? null : AdminNetworkBindingPolicy.NormalizeAddress(remoteIp);
        // Guidance only: the listener answers so a browser gets instructions. The container itself is let in, and
        // so is a browser that entered an access code from the log.
        var allowed = _guidanceOnly
            ? (normalizedRemoteIp != null && IPAddress.IsLoopback(normalizedRemoteIp)) ||
              _access.IsPass(context.Request.Cookies[DashboardAccess.CookieName])
            : AdminNetworkBindingPolicy.IsRemoteIpAllowed(remoteIp, _trustedSubnets) ||
              (normalizedRemoteIp != null && _containerGateways.Contains(normalizedRemoteIp));
        if (allowed)
        {
            await _next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        // An access code is offered where the two lines are: never to an address on the public internet.
        var offersAccessCode = _guidanceOnly && normalizedRemoteIp != null &&
            AdminNetworkBindingPolicy.SuggestTrustedSubnet(normalizedRemoteIp, _containerNetworks.Value) != null;
        if (offersAccessCode && IsAccessForm(context.Request))
        {
            await AnswerAccessFormAsync(context, normalizedRemoteIp!);
            return;
        }

        _logger.LogWarning("Blocked admin-port request from untrusted IP {RemoteIp} to {Path}",
            remoteIp?.ToString() ?? "(null)", context.Request.Path);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (HttpMethods.IsGet(context.Request.Method) && normalizedRemoteIp != null &&
            context.Request.Headers.Accept.Any(value => value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true))
        {
            await WritePageAsync(context, normalizedRemoteIp,
                offersAccessCode ? new AdminAccessRefusalPage.AccessCodeOffer(_access.CodeTimeLeft()) : null);
            return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Access denied",
            message = "Admin UI is restricted to localhost and configured trusted subnets."
        });
    }

    private static bool IsAccessForm(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) &&
        request.Path.Value?.EndsWith("/" + AdminAccessRefusalPage.FormPath, StringComparison.Ordinal) == true &&
        request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true &&
        request.ContentLength is > 0 and <= LongestAccessForm;

    private async Task AnswerAccessFormAsync(HttpContext context, IPAddress remote)
    {
        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            form = FormCollection.Empty;
        }

        if (form[AdminAccessRefusalPage.StepField] == AdminAccessRefusalPage.WriteStep)
        {
            _access.WriteCode(remote);
            BackToThePage(context);
            return;
        }

        if (_access.TryUseCode(form[AdminAccessRefusalPage.CodeField]))
        {
            context.Response.Cookies.Append(DashboardAccess.CookieName, _access.CreatePass(), new CookieOptions
            {
                HttpOnly = true,
                Secure = context.Request.IsHttps,
                // Lax, so the return from a sign-in provider still carries the pass.
                SameSite = SameSiteMode.Lax,
                Path = "/",
                IsEssential = true,
                MaxAge = DashboardAccess.PassLifetime
            });
            _logger.LogWarning(
                "A browser at {RemoteIp} entered the dashboard access code and may reach the dashboard for {PassDays} days",
                remote.ToString(), (int)DashboardAccess.PassLifetime.TotalDays);
            BackToThePage(context);
            return;
        }

        _logger.LogWarning("A wrong or used-up dashboard access code was entered from {RemoteIp}", remote.ToString());
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await WritePageAsync(context, remote, new AdminAccessRefusalPage.AccessCodeOffer(_access.CodeTimeLeft(), CodeRefused: true));
    }

    /// <summary>Relative, so a dashboard served under a prefix returns to its own start page.</summary>
    private static void BackToThePage(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = "./";
    }

    private Task WritePageAsync(HttpContext context, IPAddress remote, AdminAccessRefusalPage.AccessCodeOffer? accessCode)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(AdminAccessRefusalPage.Render(remote, _containerNetworks.Value, accessCode));
    }
}
