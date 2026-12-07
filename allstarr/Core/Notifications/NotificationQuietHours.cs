using System.Globalization;

namespace allstarr.Core.Notifications;

/// <summary>
/// Hours when a channel holds good news back; what arrives meanwhile goes out together when they end. Problem alerts
/// are not held. Times are "HH:mm" in the channel's own time zone; an end before the start runs past midnight.
/// </summary>
public sealed record NotificationQuietHours(bool Enabled, string Start, string End, string TimeZoneId)
{
    public NotificationQuietHours Validated()
    {
        if (!TryTime(Start, out var start) || !TryTime(End, out var end) || start == end)
            throw new ArgumentException("Enter quiet hours as two different times like 22:00 and 07:00.");
        if (string.IsNullOrWhiteSpace(TimeZoneId) || TimeZoneId.Length > 100 || !TryZone(TimeZoneId.Trim(), out _))
            throw new ArgumentException("Enter a time zone such as Europe/Berlin or America/New_York.");
        return this with { Start = start.ToString("hh\\:mm", CultureInfo.InvariantCulture), End = end.ToString("hh\\:mm", CultureInfo.InvariantCulture), TimeZoneId = TimeZoneId.Trim() };
    }

    /// <summary>The earliest moment at or after <paramref name="at"/> outside quiet hours.</summary>
    public DateTimeOffset Release(DateTimeOffset at)
    {
        if (!Enabled || !TryTime(Start, out var start) || !TryTime(End, out var end) || !TryZone(TimeZoneId, out var zone)) return at;
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var time = local.TimeOfDay;
        var quiet = start < end ? time >= start && time < end : time >= start || time < end;
        if (!quiet) return at;
        var day = local.Date.Add(end);
        if (day <= local.DateTime) day = day.AddDays(1);
        // A clock change can skip the end time; the first valid minute after it is close enough.
        while (zone.IsInvalidTime(day)) day = day.AddMinutes(1);
        return new DateTimeOffset(day, zone.GetUtcOffset(day)).ToUniversalTime();
    }

    private static bool TryTime(string? value, out TimeSpan time) =>
        TimeSpan.TryParseExact(value?.Trim(), "hh\\:mm", CultureInfo.InvariantCulture, out time) && time < TimeSpan.FromDays(1);

    private static bool TryZone(string id, out TimeZoneInfo zone)
    {
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { zone = TimeZoneInfo.Utc; return false; }
    }
}
