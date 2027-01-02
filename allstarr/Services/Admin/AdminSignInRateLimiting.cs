using System.Globalization;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace allstarr.Services.Admin;

public static class AdminSignInRateLimiting
{
    public const string PolicyName = "admin-sign-in";

    private const int PerAddressPermitLimit = 20;
    private const int GlobalPermitLimit = 300;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const string UnknownAddressPartition = "unknown";
    private const string UnrestrictedPartition = "unrestricted";
    private const string DashboardPartition = "all-dashboard-sign-ins";
    private const string MusicAppPartition = "all-music-app-sign-ins";
    internal const string RejectionMessage = "Too many sign-in attempts. Try again later.";

    public static IServiceCollection AddAdminSignInRateLimiting(this IServiceCollection services) =>
        services.AddAdminSignInRateLimiting(Window, PerAddressPermitLimit, GlobalPermitLimit);

    internal static IServiceCollection AddAdminSignInRateLimiting(
        this IServiceCollection services,
        TimeSpan window,
        int perAddressPermitLimit,
        int globalPermitLimit)
    {
        if (window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window));
        if (perAddressPermitLimit <= 0)
            throw new ArgumentOutOfRangeException(nameof(perAddressPermitLimit));
        if (globalPermitLimit <= 0)
            throw new ArgumentOutOfRangeException(nameof(globalPermitLimit));

        services.AddRateLimiter(options =>
        {
            // ASP.NET asks this one before the policy and never hands its permit back. So the address is counted here: what one
            // address tries beyond its own limit then takes nothing from the limit everybody shares.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                IsSignInEndpoint(context)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        AddressPartition(context),
                        _ => CreateFixedWindowOptions(window, perAddressPermitLimit))
                    : RateLimitPartition.GetNoLimiter(UnrestrictedPartition));

            options.AddPolicy(PolicyName, context =>
                IsSignInEndpoint(context)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        // Somebody trying passwords on the public music address must not keep administrators out.
                        context.Request.Path.StartsWithSegments("/api/admin") ? DashboardPartition : MusicAppPartition,
                        _ => CreateFixedWindowOptions(window, globalPermitLimit))
                    : RateLimitPartition.GetNoLimiter(UnrestrictedPartition));

            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = WriteRejectionAsync;
        });

        return services;
    }

    private static bool IsSignInEndpoint(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (!string.Equals(endpoint?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName,
                PolicyName, StringComparison.Ordinal)) return false;

        // The proxy also handles normalized sign-in paths outside the dedicated action.
        return endpoint!.Metadata.GetMetadata<NativeSignInFallbackAttribute>() is null ||
               HttpMethods.IsPost(context.Request.Method) &&
               string.Equals(context.Request.Path.Value?.Trim().Trim('/'),
                   "Users/AuthenticateByName", StringComparison.OrdinalIgnoreCase);
    }

    private static string AddressPartition(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } remote) return UnknownAddressPartition;
        var address = AdminNetworkBindingPolicy.NormalizeAddress(remote);
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        // One IPv6 connection comes with a whole /64 of addresses.
        return Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8));
    }

    private static FixedWindowRateLimiterOptions CreateFixedWindowOptions(
        TimeSpan window,
        int permitLimit) =>
        new()
        {
            AutoReplenishment = true,
            PermitLimit = permitLimit,
            Window = window,
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        };

    private static async ValueTask WriteRejectionAsync(
        OnRejectedContext context,
        CancellationToken cancellationToken)
    {
        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers["Retry-After"] = RetryAfterSeconds(context.Lease);

        try
        {
            await response.WriteAsJsonAsync(
                new { error = RejectionMessage },
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested ||
            context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The rate-limit middleware still disposes its leases when a client disconnects.
        }
    }

    private static string RetryAfterSeconds(RateLimitLease lease)
    {
        var seconds = 60L;
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter) &&
            retryAfter > TimeSpan.Zero)
        {
            seconds = Math.Max(1L, (long)Math.Ceiling(retryAfter.TotalSeconds));
        }

        return seconds.ToString(CultureInfo.InvariantCulture);
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeSignInFallbackAttribute : Attribute { }

/// <summary>
/// Refuses a username after ten failed dashboard passwords in fifteen minutes, whatever address they came from. Music apps'
/// own sign-in isn't counted.
/// </summary>
public sealed class AdminSignInAttemptLimiter(TimeProvider time)
{
    public const int FailureLimit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private const int MaximumTracked = 10_000;
    private readonly Dictionary<string, (int Failures, DateTimeOffset Ends)> _failures = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>How long this username has to wait, or null when it may try now.</summary>
    public TimeSpan? RetryAfter(string username)
    {
        var key = Key(username);
        lock (_gate)
        {
            if (!_failures.TryGetValue(key, out var entry)) return null;
            var left = entry.Ends - time.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                _failures.Remove(key);
                return null;
            }
            return entry.Failures >= FailureLimit ? left : null;
        }
    }

    public void RecordFailure(string username)
    {
        var key = Key(username);
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_failures.Count >= MaximumTracked)
                foreach (var expired in _failures.Where(item => item.Value.Ends <= now).Select(item => item.Key).ToArray())
                    _failures.Remove(expired);
            if (_failures.TryGetValue(key, out var entry) && entry.Ends > now)
                _failures[key] = (entry.Failures + 1, entry.Ends);
            else if (_failures.Count < MaximumTracked)
                _failures[key] = (1, now + Window);
        }
    }

    private static string Key(string username) => username.Trim().ToUpperInvariant();
}
