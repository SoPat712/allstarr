using allstarr.Core.Music;
using allstarr.Filters;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace allstarr.Controllers;

/// <summary>The last answer of each similar-song and tag-chart source (Last.fm, ListenBrainz, Deezer), in the order they are asked.</summary>
[ApiController]
[Route("api/admin/similar-sources")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class SimilarSourcesController(SimilarSourceStatus status, IOptions<PlaybackSettings> playback) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        Response.Headers.CacheControl = "private, no-store";
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession) return Unauthorized();
        var settings = playback.Value;
        return Ok(status.Snapshot().Select(source => new
        {
            id = source.Id,
            name = source.Name,
            enabled = source.Id switch
            {
                SimilarSourceStatus.LastFm => settings.LastFmSimilarEnabled,
                SimilarSourceStatus.ListenBrainz => settings.ListenBrainzSimilarEnabled,
                _ => settings.DeezerSimilarEnabled
            },
            needsAccount = source.Id == SimilarSourceStatus.LastFm,
            state = source.State,
            checkedAt = source.CheckedAt,
            detail = source.Detail
        }));
    }
}
