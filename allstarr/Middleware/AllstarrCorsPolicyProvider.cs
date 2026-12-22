using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;
using allstarr.Core.ClientApi;
using allstarr.Models.Settings;

namespace allstarr.Middleware;

public sealed class AllstarrCorsPolicyProvider(IOptions<CorsOptions> options, ClientApiAvailability availability,
    BackendType backend) : ICorsPolicyProvider
{
    private const int AdminPort = 5275;
    private readonly DefaultCorsPolicyProvider _defaults = new(options);

    // Jellyfin answers a web page on any address unless its operator narrows that, so a browser app hosted elsewhere
    // (Feishin's web version, for one) works with it. The music port does the same until origins are configured. No
    // credentials are allowed, so a page still needs the listener's token; the dashboard and the client API stay closed.
    private static readonly CorsPolicy JellyfinDefault =
        new CorsPolicyBuilder().AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader().Build();

    private bool IsJellyfinAppRequest(HttpContext context) =>
        backend == BackendType.Jellyfin && context.Connection.LocalPort != AdminPort &&
        !context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/allstarr");

    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        var policy = await _defaults.GetPolicyAsync(context, policyName);
        if (policy is { Origins.Count: 0 } && IsJellyfinAppRequest(context)) policy = JellyfinDefault;
        if (policy == null || !await availability.IsEnabledAsync(context)) return policy;
        var builder = new CorsPolicyBuilder(policy).WithExposedHeaders("X-Allstarr-Playback-Request", "X-Allstarr-Playback");
        if (policy.AllowAnyHeader) return builder.Build();
        var headers = context.Request.Headers.AccessControlRequestHeaders.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(header => header.StartsWith("X-Allstarr-", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).ToArray();
        return builder.WithHeaders(headers.Except(policy.Headers, StringComparer.OrdinalIgnoreCase).ToArray()).Build();
    }
}
