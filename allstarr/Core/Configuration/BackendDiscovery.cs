using System.Globalization;
using System.Net;
using System.Text.Json;

namespace allstarr.Core.Configuration;

public sealed record BackendCandidate(string Backend, string Url, string? Product, string? Version, string? ServerName, bool OpenSubsonic);

/// <summary>
/// Looks for a media server at the few addresses a Docker install usually gives it, so first-run setup can offer the
/// address instead of asking for it. Only a fixed list is probed (never a network range) and only before setup is done.
/// </summary>
public sealed class BackendDiscovery(IHttpClientFactory clients, Func<string?>? routeTable = null)
{
    public static readonly string[] Hosts = ["jellyfin", "navidrome", "gonic", "host.docker.internal"];
    public static readonly int[] Ports = [8096, 8920, 4533, 4747];
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, IReadOnlyList<BackendCandidate> Found)? _last;

    public async Task<IReadOnlyList<BackendCandidate>> FindAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            // Setup pages poll while the operator reads; one sweep every half minute is enough.
            if (_last is { } cached && DateTimeOffset.UtcNow - cached.At < CacheFor) return cached.Found;
            var hosts = Hosts.ToList();
            if (DefaultGateway((routeTable ?? (Func<string?>)ReadRouteTable)()) is { } gateway) hosts.Add(gateway);
            var probes = hosts.SelectMany(host => Ports.Select(port => ProbeAsync(host, port, token))).ToArray();
            var found = (await Task.WhenAll(probes)).Where(item => item != null).Select(item => item!)
                // The gateway and host.docker.internal often reach the same server; list it once.
                .DistinctBy(item => (item.Backend, item.Product, item.Version, item.ServerName, Port: new Uri(item.Url).Port))
                .ToArray();
            _last = (DateTimeOffset.UtcNow, found);
            return found;
        }
        finally { _gate.Release(); }
    }

    private async Task<BackendCandidate?> ProbeAsync(string host, int port, CancellationToken token)
    {
        var scheme = port == 8920 ? "https" : "http";
        var authority = host.Contains(':') ? $"[{host}]" : host;
        var baseUrl = $"{scheme}://{authority}:{port.ToString(CultureInfo.InvariantCulture)}";
        var jellyfin = JellyfinAsync(baseUrl, token);
        var subsonic = SubsonicAsync(baseUrl, token);
        return await jellyfin ?? await subsonic;
    }

    private async Task<BackendCandidate?> JellyfinAsync(string baseUrl, CancellationToken token)
    {
        using var document = await GetJsonAsync(baseUrl + "/System/Info/Public", token);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            Text(root, "ProductName") is not { } product || !product.StartsWith("Jellyfin", StringComparison.OrdinalIgnoreCase))
            return null;
        return new("Jellyfin", baseUrl, product, Text(root, "Version"), Text(root, "ServerName"), false);
    }

    private async Task<BackendCandidate?> SubsonicAsync(string baseUrl, CancellationToken token)
    {
        using var document = await GetJsonAsync(baseUrl + "/rest/ping.view?f=json&v=1.16.1&c=allstarr-setup", token);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("subsonic-response", out var response) || response.ValueKind != JsonValueKind.Object)
            return null;
        // An unauthenticated ping answers with an error but still names the server, which is all setup needs.
        var openSubsonic = response.TryGetProperty("openSubsonic", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new("Subsonic", baseUrl, Text(response, "type") ?? "Subsonic", Text(response, "serverVersion") ?? Text(response, "version"),
            null, openSubsonic);
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var client = clients.CreateClient(BackendConnectionVerifier.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Unauthorized) ||
                response.Content.Headers.ContentLength > 64 * 1024)
                return null;
            await response.Content.LoadIntoBufferAsync(64 * 1024, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or
            InvalidOperationException or IOException or System.Security.Authentication.AuthenticationException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 200 } text
            ? text : null;

    /// <summary>The IPv4 default gateway from a Linux <c>/proc/net/route</c> table, which inside a container is the Docker host.</summary>
    public static string? DefaultGateway(string? routeTable)
    {
        if (string.IsNullOrEmpty(routeTable)) return null;
        foreach (var line in routeTable.Split('\n').Skip(1))
        {
            var fields = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || fields[1] != "00000000" ||
                !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var gateway) || gateway == 0)
                continue;
            // The kernel prints the address as a little-endian number.
            return new IPAddress([(byte)gateway, (byte)(gateway >> 8), (byte)(gateway >> 16), (byte)(gateway >> 24)]).ToString();
        }
        return null;
    }

    private static string? ReadRouteTable()
    {
        try { return OperatingSystem.IsLinux() && File.Exists("/proc/net/route") ? File.ReadAllText("/proc/net/route") : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
