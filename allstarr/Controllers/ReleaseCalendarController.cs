using allstarr.Core.NewReleases;
using allstarr.Filters;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>A listener's private release calendar. Calendar apps cannot send a sign-in, so the address itself is the
/// key: it holds an unguessable token the listener can reset, and it opens nothing but this feed.</summary>
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("allstarr/v1/calendar")]
[ServiceFilter(typeof(MusicPortFilter))]
public sealed class ReleaseCalendarController(NewReleasesService releases) : ControllerBase
{
    [HttpGet("{file}")]
    public async Task<IActionResult> Feed(string file, CancellationToken cancellationToken)
    {
        var token = file.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
        var feed = await releases.CalendarAsync(token, cancellationToken);
        Response.Headers.CacheControl = "private, no-store";
        if (feed == null) return NotFound();
        return Content(feed, "text/calendar; charset=utf-8");
    }
}
