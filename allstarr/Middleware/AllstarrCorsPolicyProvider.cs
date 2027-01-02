using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;
using allstarr.Core.ClientApi;

namespace allstarr.Middleware;

public sealed class AllstarrCorsPolicyProvider(IOptions<CorsOptions> options, ClientApiAvailability availability)
    : ICorsPolicyProvider
{
    private const int AdminPort = 5275;
    private readonly DefaultCorsPolicyProvider _defaults = new(options);

    // Jellyfin and Navidrome answer a web page on any address unless their operator narrows that, and apps built like a browser
    // (Feishin) rely on it, so the music port does the same until origins are configured. No credentials are allowed, and the
    // dashboard and the client API stay closed.
    private static readonly CorsPolicy AnyAddress =
        new CorsPolicyBuilder().AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader().Build();

    private static bool IsMusicAppRequest(HttpContext context) =>
        context.Connection.LocalPort != AdminPort &&
        !context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/allstarr");

    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        // Only the dashboard's own pages use these, whatever origins are configured for music apps.
        if (context.Request.Path.StartsWithSegments("/api/admin")) return null;
        var policy = await _defaults.GetPolicyAsync(context, policyName);
        if (policy is { Origins.Count: 0 } && IsMusicAppRequest(context)) policy = AnyAddress;
        if (policy == null || !await availability.IsEnabledAsync(context)) return policy;
        var builder = new CorsPolicyBuilder(policy).WithExposedHeaders("X-Allstarr-Playback-Request", "X-Allstarr-Playback");
        if (policy.AllowAnyHeader) return builder.Build();
        var headers = context.Request.Headers.AccessControlRequestHeaders.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(header => header.StartsWith("X-Allstarr-", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).ToArray();
        return builder.WithHeaders(headers.Except(policy.Headers, StringComparer.OrdinalIgnoreCase).ToArray()).Build();
    }
}
