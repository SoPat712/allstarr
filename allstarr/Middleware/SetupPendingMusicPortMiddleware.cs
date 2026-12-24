using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using allstarr.Core.Operations;
using Microsoft.AspNetCore.Http.Features;

namespace allstarr.Middleware;

/// <summary>
/// Until a media server is saved (and Allstarr has restarted to use it) the music port has nothing to relay. A music
/// app gets that answer in its own protocol, so it can show the person what to do instead of a bare 400 or 403.
/// </summary>
public sealed class SetupPendingMusicPortMiddleware(RequestDelegate next, IConfiguration configuration,
    ILogger<SetupPendingMusicPortMiddleware> logger)
{
    internal const string NotSetUpMessage = "Allstarr isn't set up yet. Finish setup in its dashboard.";
    internal const string RestartingMessage = "Allstarr is finishing setup and restarts in a moment. Try again in a minute.";
    private const string SubsonicVersion = "1.16.1";
    private const string ServerType = "allstarr";
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);
    private long _lastLoggedTicks;

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort == 5275 || context.Request.Path.StartsWithSegments("/health") ||
            State(configuration) is not { } message)
            return next(context);
        return AnswerAsync(context, message);
    }

    /// <summary>The message for a music app while setup is unfinished; null once the saved media server is in use.</summary>
    internal static string? State(IConfiguration configuration) =>
        configuration["Setup:BackendConfigured"] == "false" ? NotSetUpMessage
        : configuration["Setup:BackendRestartRequired"] == "true" ? RestartingMessage
        : null;

    private async Task AnswerAsync(HttpContext context, string message)
    {
        var subsonic = context.Request.Path.StartsWithSegments("/rest");
        // Asked again and again by an app that keeps retrying, so one line a minute says it is happening.
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastLoggedTicks);
        if (now - last >= LogEvery.Ticks && Interlocked.CompareExchange(ref _lastLoggedTicks, now, last) == last)
            logger.LogInformation("A {Protocol} app asked for {Path} before setup was finished; it was told to finish setup in the dashboard",
                subsonic ? "Subsonic" : "Jellyfin", SafeOperationalText.Sanitize(context.Request.Path.Value, 200));
        context.Response.Headers.CacheControl = "no-store";
        // The line above says so once a minute; the request log does not warn about each 503.
        context.Items[RequestLoggingMiddleware.ExpectedRefusalItem] = true;
        if (subsonic)
        {
            await WriteSubsonicAsync(context, message);
            return;
        }
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "60";
        // Music apps never ask for a web page, so this is somebody who opened the music port in a browser.
        if (HttpMethods.IsGet(context.Request.Method) &&
            context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(Page(message, context.Request.Scheme, context.Request.Host), context.RequestAborted);
            return;
        }
        context.Response.ContentType = "application/problem+json";
        await JsonSerializer.SerializeAsync(context.Response.Body, new
        {
            type = "https://tools.ietf.org/html/rfc9110#section-15.6.4",
            title = message,
            status = StatusCodes.Status503ServiceUnavailable,
            detail = message
        }, cancellationToken: context.RequestAborted);
    }

    private static string Page(string message, string scheme, HostString host)
    {
        if (message == RestartingMessage)
            return StandalonePage.Render("Allstarr is finishing setup", "Allstarr is finishing setup",
                "<p>It restarts in a moment. Try again in a minute.</p>");
        return StandalonePage.Render("Allstarr isn't set up yet", "Allstarr is running, but it isn't set up yet",
            "<p>This address is for your music apps. Setup happens in the dashboard, which has its own port.</p>" +
            "<h2>Open the dashboard</h2><ul>" +
            "<li>On the computer that runs Allstarr, open <a href=\"http://localhost:5275\">http://localhost:5275</a>.</li>" +
            "<li>From another computer, run this there first. Then open the same link." +
            $"<pre class=\"command\">ssh -L 5275:127.0.0.1:5275 you@{WebUtility.HtmlEncode(host.Host.Length > 0 ? host.Host : "your-server")}</pre></li></ul>" +
            "<p>If you changed <code>ADMIN_PORT</code>, use that number instead of 5275.</p>" +
            $"<p>Once that's done, music apps connect to <code>{WebUtility.HtmlEncode(host.HasValue ? $"{scheme}://{host.Value}" : "this address")}</code>.</p>");
    }

    // Subsonic apps show an error's message only from a protocol answer, which servers send with status 200. With no
    // media server to learn the envelope fields from yet, the answer names Allstarr itself, so apps that read type,
    // serverVersion and openSubsonic find them on this answer as on every later one.
    private static async Task WriteSubsonicAsync(HttpContext context, string message)
    {
        var format = context.Request.Query["f"].ToString();
        if (format.Length == 0 && context.Request.HasFormContentType)
        {
            // Nobody is signed in yet, and the usual size limits come later.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 64 * 1024;
            try { format = (await context.Request.ReadFormAsync(context.RequestAborted))["f"].ToString(); }
            catch (Exception exception) when (exception is InvalidDataException or IOException) { }
        }
        context.Response.StatusCode = StatusCodes.Status200OK;
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(context.Response.Body, new Dictionary<string, object>
            {
                ["subsonic-response"] = new
                {
                    status = "failed",
                    version = SubsonicVersion,
                    type = ServerType,
                    serverVersion = AppVersion.Version,
                    openSubsonic = true,
                    error = new { code = 0, message }
                }
            }, cancellationToken: context.RequestAborted);
            return;
        }
        XNamespace ns = "http://subsonic.org/restapi";
        var document = new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "failed"), new XAttribute("version", SubsonicVersion), new XAttribute("type", ServerType),
            new XAttribute("serverVersion", AppVersion.Version), new XAttribute("openSubsonic", "true"),
            new XElement(ns + "error", new XAttribute("code", 0), new XAttribute("message", message))));
        context.Response.ContentType = "application/xml";
        await context.Response.WriteAsync(document.ToString(), context.RequestAborted);
    }
}
