using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.Providers.LastFm;

/// <summary>
/// Since 1 December 2026 Last.fm answers read methods only for API keys whose owner has Last.fm Pro; it refuses
/// the rest with error 33. Scrobbling, love and sign-in are not affected. A refused key is remembered for a few
/// hours so reads that cannot succeed are not sent, and any later successful read forgets the refusal.
/// </summary>
public sealed class LastFmReadAccess(TimeProvider? time = null, ILogger<LastFmReadAccess>? logger = null)
{
    public static readonly TimeSpan RefusalLifetime = TimeSpan.FromHours(6);
    private const int ProRequiredError = 33;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, DateTimeOffset> _refusedUntil = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public bool IsRefused(string apiKey)
    {
        lock (_gate)
            return _refusedUntil.TryGetValue(Key(apiKey), out var until) && until > _time.GetUtcNow();
    }

    public void Refused(string apiKey)
    {
        var now = _time.GetUtcNow();
        bool started;
        lock (_gate)
        {
            var key = Key(apiKey);
            started = !_refusedUntil.TryGetValue(key, out var until) || until <= now;
            _refusedUntil[key] = now + RefusalLifetime;
        }
        if (started)
            logger?.LogWarning("Last.fm refused a read because the API key's owner has no Last.fm Pro subscription. " +
                "Last.fm reads for this key pause for {Hours} hours; scrobbling is not affected.", RefusalLifetime.TotalHours);
    }

    public void Succeeded(string apiKey)
    {
        bool ended;
        lock (_gate)
            ended = _refusedUntil.Remove(Key(apiKey), out var until) && until > _time.GetUtcNow();
        if (ended) logger?.LogInformation("Last.fm answers reads for this API key again.");
    }

    /// <summary>True when a Last.fm answer is the Pro-only refusal (error 33), whatever its HTTP status.</summary>
    public static bool IsProRequired(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) &&
        (error.ValueKind == JsonValueKind.Number && error.TryGetInt32(out var number) && number == ProRequiredError ||
         error.ValueKind == JsonValueKind.String && int.TryParse(error.GetString(), NumberStyles.None,
             CultureInfo.InvariantCulture, out var text) && text == ProRequiredError);

    /// <summary>Reads a bounded failed answer and reports whether it is the Pro-only refusal.</summary>
    public static async Task<bool> IsProRequiredAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return false;
        try
        {
            await response.Content.LoadIntoBufferAsync(16 * 1024, token);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return IsProRequired(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException) { return false; }
    }

    private static string Key(string apiKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey.Trim())));
}
