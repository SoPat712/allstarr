namespace allstarr.Middleware;

public sealed class AdminResponseHeadersMiddleware(RequestDelegate next)
{
    /// <summary>Script sources the dashboard page allows for its own inline scripts (their hashes).</summary>
    public const string ScriptSourcesItemKey = "allstarr.admin.script-sources";

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort == 5275)
        {
            context.Response.OnStarting(static state =>
            {
                var http = (HttpContext)state;
                var response = http.Response;
                var scripts = http.Items.TryGetValue(ScriptSourcesItemKey, out var allowed) && allowed is string sources
                    ? sources : "'self'";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                response.Headers["X-Frame-Options"] = "DENY";
                // Dashboard addresses carry ids that other sites have no need to see.
                response.Headers["Referrer-Policy"] = "same-origin";
                response.Headers.Append("Content-Security-Policy",
                    $"script-src {scripts}; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'");
                return Task.CompletedTask;
            }, context);
        }

        return next(context);
    }
}
