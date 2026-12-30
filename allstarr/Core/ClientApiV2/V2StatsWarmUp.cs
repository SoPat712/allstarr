using allstarr.Core.Protocols;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Reads a listener's recaps as their app's first open does, with the server's own media-server credentials, so the ids and refs
/// behind each recap's top songs are known when the app asks.
/// </summary>
public sealed class V2StatsWarmUp(V2MeEndpoints me, IBackendLibraryPermissionSource permissions, IServiceProvider services)
{
    private static readonly string[] Periods = ["30d", "7d", "year", "all"];

    public async Task WarmAsync(ProtocolExecutionContext execution, string? timeZoneId, CancellationToken token)
    {
        using var authentication = await permissions.CreateRequestAsync(execution, token);
        if (authentication == null) return;
        var http = new DefaultHttpContext { RequestServices = services };
        // The warm-up works the rows out afresh; listeners' own reads answer from what it found.
        http.Items[V2MeEndpoints.FreshRows] = true;
        foreach (var header in authentication.Headers) http.Request.Headers[header.Key] = header.Value.ToArray();
        var zone = timeZoneId == null ? "" : "&timeZoneId=" + Uri.EscapeDataString(timeZoneId);
        // Apps also ask for this calendar year by number, which is a recap of its own.
        foreach (var query in Periods.Select(period => "period=" + period).Append("year=" + DateTimeOffset.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        {
            token.ThrowIfCancellationRequested();
            http.Request.QueryString = new("?" + query + zone);
            await me.ReadAsync(http, execution, "stats");
        }
    }
}
