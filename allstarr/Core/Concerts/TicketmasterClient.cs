using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Matching;

namespace allstarr.Core.Concerts;

internal sealed record TicketmasterAttraction(string Id, string Name, string? Url, string? Segment, int UpcomingEvents);
internal sealed record TicketmasterEvents(IReadOnlyList<Concert> Events, int Total);

/// <summary>Why Ticketmaster was not asked or did not answer: paused, key_rejected or unavailable.</summary>
internal sealed class TicketmasterUnavailable(string reason, DateTimeOffset? until = null) : Exception(reason)
{
    internal const string Paused = "paused", KeyRejected = "key_rejected", Unavailable = "unavailable";
    internal string Reason { get; } = reason;
    internal DateTimeOffset? Until { get; } = until;
}

/// <summary>
/// The Ticketmaster Discovery API, asked only for a person looking at a page. Requests go out one at a time with a gap
/// that keeps well under the five a second a key allows, and stop until the reset time once the day's allowance is used.
/// </summary>
public sealed class TicketmasterClient
{
    internal const string HttpClientName = "Ticketmaster";
    internal const int EventPageSize = 100;
    internal static readonly TimeSpan DefaultSpacing = TimeSpan.FromMilliseconds(350);
    private static readonly Uri BaseUri = new("https://app.ticketmaster.com/discovery/v2/");
    private const int MaximumBytes = 6 * 1024 * 1024;
    private readonly IHttpClientFactory _clients;
    private readonly TimeProvider _clock;
    private readonly ILogger<TicketmasterClient>? _logger;
    private readonly PlatformLinkRateLimiter _pacer;
    private readonly object _gate = new();
    private (string Key, DateTimeOffset Until, string Reason)? _hold;

    public TicketmasterClient(IHttpClientFactory clients, TimeProvider clock, ILogger<TicketmasterClient>? logger = null)
        : this(clients, clock, DefaultSpacing, logger) { }

    internal TicketmasterClient(IHttpClientFactory clients, TimeProvider clock, TimeSpan spacing, ILogger<TicketmasterClient>? logger = null)
    {
        (_clients, _clock, _logger) = (clients, clock, logger);
        _pacer = new(1, spacing, clock);
    }

    /// <summary>Why this key is not being used right now, and until when; null while it may be used.</summary>
    internal (string Reason, DateTimeOffset Until)? Hold(string key)
    {
        lock (_gate)
            return _hold is { } hold && hold.Key == Print(key) && hold.Until > _clock.GetUtcNow() ? (hold.Reason, hold.Until) : null;
    }

    internal async Task<IReadOnlyList<TicketmasterAttraction>> AttractionsAsync(string key, string name, CancellationToken token)
    {
        var root = await GetAsync(key, "attractions.json?size=20&locale=*&keyword=" + Uri.EscapeDataString(name), token);
        return Items(root, "attractions").Select(item => new TicketmasterAttraction(Text(item, "id") ?? "", Text(item, "name") ?? "",
            HttpsUrl(Text(item, "url")), Segment(item),
            Property(Property(item, "upcomingEvents"), "_total") is { ValueKind: JsonValueKind.Number } total && total.TryGetInt32(out var count) ? count : 0))
            .Where(item => item.Id.Length > 0 && item.Name.Length > 0).ToArray();
    }

    /// <summary>An attraction's upcoming events, soonest first: everywhere, or only those near a place.</summary>
    internal async Task<TicketmasterEvents> EventsAsync(string key, string attractionId, ConcertPlace? near, CancellationToken token)
    {
        var query = new StringBuilder("events.json?sort=date,asc&locale=*&size=").Append(EventPageSize)
            .Append("&attractionId=").Append(Uri.EscapeDataString(attractionId));
        if (near is { HasPoint: true })
            query.Append("&geoPoint=").Append(near.GeoHash()).Append("&unit=km&radius=").Append(near.RadiusKm);
        else if (near != null)
        {
            query.Append("&countryCode=").Append(near.CountryCode);
            if (near.City != null) query.Append("&city=").Append(Uri.EscapeDataString(near.City));
        }
        var root = await GetAsync(key, query.ToString(), token);
        var events = Items(root, "events").Select(Event).OfType<Concert>().ToArray();
        var total = Property(Property(root, "page"), "totalElements") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count)
            ? count : events.Length;
        return new(events, Math.Max(total, events.Length));
    }

    private async Task<JsonElement> GetAsync(string key, string relative, CancellationToken token)
    {
        ThrowIfHeld(key);
        await _pacer.WaitAsync(token);
        // The allowance may have run out while this request waited its turn.
        ThrowIfHeld(key);
        // The key travels in the address, as the API requires, so the address is never logged or put in an error.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, relative + "&apikey=" + Uri.EscapeDataString(key)));
        using var client = _clients.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new TicketmasterUnavailable(TicketmasterUnavailable.Unavailable);
        }
        using (response)
        {
            byte[] body;
            try
            {
                await response.Content.LoadIntoBufferAsync(MaximumBytes, token);
                body = await response.Content.ReadAsByteArrayAsync(token);
            }
            catch (Exception error) when (error is HttpRequestException or IOException ||
                error is OperationCanceledException && !token.IsCancellationRequested)
            {
                throw new TicketmasterUnavailable(TicketmasterUnavailable.Unavailable);
            }
            var now = _clock.GetUtcNow();
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // Too many in one second is over in moments; a used-up day lasts until the reset time the answer names.
                var until = ErrorCode(body).Contains("SpikeArrest", StringComparison.OrdinalIgnoreCase) ? now.AddSeconds(30) : Reset(response, now);
                SetHold(key, until, TicketmasterUnavailable.Paused);
                _logger?.LogWarning("Ticketmaster's request allowance is used up; concert lookups resume at {ResumeAt:u}", until);
                throw new TicketmasterUnavailable(TicketmasterUnavailable.Paused, until);
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var until = now.AddMinutes(10);
                SetHold(key, until, TicketmasterUnavailable.KeyRejected);
                _logger?.LogWarning("Ticketmaster did not accept the API key");
                throw new TicketmasterUnavailable(TicketmasterUnavailable.KeyRejected, until);
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Ticketmaster answered {StatusCode}", (int)response.StatusCode);
                throw new TicketmasterUnavailable(TicketmasterUnavailable.Unavailable);
            }
            if (Header(response, "Rate-Limit-Available") is <= 0) SetHold(key, Reset(response, now), TicketmasterUnavailable.Paused);
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.Clone();
            }
            catch (JsonException) { throw new TicketmasterUnavailable(TicketmasterUnavailable.Unavailable); }
        }
    }

    private void ThrowIfHeld(string key)
    {
        if (Hold(key) is { } hold) throw new TicketmasterUnavailable(hold.Reason, hold.Until);
    }

    private void SetHold(string key, DateTimeOffset until, string reason)
    {
        lock (_gate) _hold = (Print(key), until, reason);
    }

    // The reset time comes as milliseconds since 1970; without a usable one the pause lasts until the next UTC day.
    private static DateTimeOffset Reset(HttpResponseMessage response, DateTimeOffset now)
    {
        if (Header(response, "Rate-Limit-Reset") is long value && value > 0)
        {
            try
            {
                var reset = value > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);
                if (reset > now && reset <= now.AddHours(48)) return reset;
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
    }

    private static long? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) &&
        long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string ErrorCode(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return Text(Property(Property(document.RootElement, "fault"), "detail"), "errorcode") ?? "";
        }
        catch (JsonException) { return ""; }
    }

    private static Concert? Event(JsonElement item)
    {
        var id = Text(item, "id");
        var name = Text(item, "name");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) return null;
        var dates = Property(item, "dates");
        var start = Property(dates, "start");
        var dateKnown = !Flag(start, "dateTBD") && !Flag(start, "dateTBA");
        var timeKnown = dateKnown && !Flag(start, "timeTBA") && !Flag(start, "noSpecificTime");
        var date = dateKnown && DateOnly.TryParseExact(Text(start, "localDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        var time = date != null && timeKnown && TimeOnly.TryParse(Text(start, "localTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock)
            ? clock.ToString("HH:mm", CultureInfo.InvariantCulture) : null;
        var venue = Items(item, "venues").FirstOrDefault();
        var location = Property(venue, "location");
        var state = Property(venue, "state");
        var publicSale = Property(Property(item, "sales"), "public");
        return new(id, name, HttpsUrl(Text(item, "url")), date, time, time != null ? Moment(Text(start, "dateTime")) : null,
            Text(dates, "timezone") ?? Text(venue, "timezone"),
            Text(Property(dates, "status"), "code")?.ToLowerInvariant() switch
            {
                "onsale" => ConcertStatus.OnSale,
                "offsale" => ConcertStatus.OffSale,
                "canceled" or "cancelled" => ConcertStatus.Cancelled,
                "postponed" => ConcertStatus.Postponed,
                "rescheduled" => ConcertStatus.Rescheduled,
                _ => ConcertStatus.Unknown
            },
            Flag(publicSale, "startTBD") ? null : Moment(Text(publicSale, "startDateTime")),
            new(Text(venue, "name"), Text(Property(venue, "city"), "name"), Text(state, "name") ?? Text(state, "stateCode"),
                Text(Property(venue, "country"), "countryCode")?.ToUpperInvariant(), Coordinate(location, "latitude", 90), Coordinate(location, "longitude", 180)));
    }

    // The segment of the classification marked primary, or of the first one: Music, Sports, Arts & Theatre and so on.
    private static string? Segment(JsonElement attraction)
    {
        if (Property(attraction, "classifications") is not { ValueKind: JsonValueKind.Array } list) return null;
        var items = list.EnumerateArray().ToArray();
        var chosen = items.FirstOrDefault(item => Flag(item, "primary"));
        if (chosen.ValueKind != JsonValueKind.Object) chosen = items.FirstOrDefault();
        return Text(Property(chosen, "segment"), "name");
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        Property(Property(root, "_embedded"), name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];
    private static JsonElement Property(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 and <= 2000 } text ? text : null;
    private static bool Flag(JsonElement root, string name) => Property(root, name).ValueKind == JsonValueKind.True;
    private static DateTimeOffset? Moment(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var moment) ? moment : null;
    // Coordinates arrive as text.
    private static double? Coordinate(JsonElement location, string name, double limit)
    {
        var value = Property(location, name);
        double number;
        if (value.ValueKind == JsonValueKind.Number) number = value.GetDouble();
        else if (value.ValueKind != JsonValueKind.String ||
            !double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return null;
        return double.IsFinite(number) && Math.Abs(number) <= limit ? number : null;
    }
    // Ticket pages are opened in a browser, so only an ordinary secure address is passed on.
    private static string? HttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;
    // Holds are remembered for a key without keeping the key itself.
    private static string Print(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

public static class ConcertStatus
{
    public const string OnSale = "onSale", OffSale = "offSale", NotYetOnSale = "notYetOnSale", Cancelled = "cancelled",
        Postponed = "postponed", Rescheduled = "rescheduled", Unknown = "unknown";
}
