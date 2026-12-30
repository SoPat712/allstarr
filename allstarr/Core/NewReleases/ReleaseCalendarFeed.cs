using System.Text;

namespace allstarr.Core.NewReleases;

/// <summary>A listener's releases as an iCalendar feed: one all-day event per release with a known day, from the last
/// month of New releases and the upcoming list.</summary>
internal static class ReleaseCalendarFeed
{
    private const int PastDays = 30;

    internal static string Write(ReleaseInbox inbox, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var events = inbox.Entries.Select(item => (item.Id, item.Title, item.Artist, item.Type, Day: NewReleasesService.ExactDay(item.ReleaseDate), Planned: false))
            .Where(item => item.Day >= today.AddDays(-PastDays))
            .Concat(inbox.Upcoming.Select(item => (item.Id, item.Title, item.Artist, item.Type, Day: NewReleasesService.ExactDay(item.ReleaseDate), Planned: item.PreAdded)))
            .Where(item => item.Day != null).OrderBy(item => item.Day).ThenBy(item => item.Id, StringComparer.Ordinal);
        var feed = new StringBuilder();
        void Line(string value)
        {
            // Lines longer than 75 characters continue on the next line after one space.
            for (var start = 0; start < value.Length; start += start == 0 ? 75 : 74)
                feed.Append(start == 0 ? "" : " ").Append(value.AsSpan(start, Math.Min(start == 0 ? 75 : 74, value.Length - start))).Append("\r\n");
        }
        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//Allstarr//New releases//EN");
        Line("CALSCALE:GREGORIAN");
        Line("METHOD:PUBLISH");
        Line("X-WR-CALNAME:New releases");
        var stamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var item in events)
        {
            var day = item.Day!.Value;
            Line("BEGIN:VEVENT");
            Line($"UID:{item.Id}@allstarr");
            Line($"DTSTAMP:{stamp}");
            Line($"DTSTART;VALUE=DATE:{day:yyyyMMdd}");
            Line($"DTEND;VALUE=DATE:{day.AddDays(1):yyyyMMdd}");
            Line($"SUMMARY:{Escape(item.Artist)} – {Escape(item.Title)}");
            Line($"DESCRIPTION:{Escape(Kind(item.Type) + (item.Planned ? ". Added to the library when it is out." : ""))}");
            Line("TRANSP:TRANSPARENT");
            Line("END:VEVENT");
        }
        Line("END:VCALENDAR");
        return feed.ToString();
    }

    private static string Kind(string type) => type switch { "single" => "Single", "ep" => "EP", "album" => "Album", _ => "Release" };

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(";", "\\;", StringComparison.Ordinal)
        .Replace(",", "\\,", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
