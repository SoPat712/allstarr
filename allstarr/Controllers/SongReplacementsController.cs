using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// Replaces library songs with a version from a service. For administrators only: a new file is only fetched and compared
/// until one of them approves the swap, and the old file is kept until one of them deletes it.
/// </summary>
[ApiController]
[Route("api/admin/library/replacements")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class SongReplacementsController(SongReplacements replacements, AdminProtocolExecutionContextFactory contexts,
    IAntiforgery antiforgery) : ControllerBase
{
    private static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".flac"] = "audio/flac",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".mp4"] = "audio/mp4",
        [".aac"] = "audio/aac",
        [".ogg"] = "audio/ogg",
        [".oga"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".wav"] = "audio/wav"
    };

    [HttpGet]
    public Task<IActionResult> List(CancellationToken token) => ReadAsync(token, async context => Ok(new
    {
        supported = SongReplacements.Supports(context),
        replacements = await replacements.ListAsync(context, token),
        csrfToken = AdminFormToken.Issue(antiforgery, HttpContext)
    }));

    [HttpGet("file")]
    public Task<IActionResult> LibraryFile([FromQuery] Guid track, CancellationToken token) =>
        ReadAsync(token, async context => Ok(await replacements.FileAsync(context, track, token)));

    // An empty answer means that the service doesn't say; the page then shows what the search told it.
    [HttpGet("sound")]
    public Task<IActionResult> Sound([FromQuery] string provider, [FromQuery] string song, CancellationToken token) =>
        ReadAsync(token, async context => Ok(new { sound = await replacements.SoundAsync(context, provider, song, token) }));

    [HttpGet("{id:guid}")]
    public Task<IActionResult> Get(Guid id, CancellationToken token) =>
        ReadAsync(token, async context => Ok(await replacements.GetAsync(context, id, token)));

    [HttpGet("{id:guid}/audio/{which:regex(^(old|new)$)}")]
    public Task<IActionResult> Audio(Guid id, string which, CancellationToken token) => ReadAsync(token, async context =>
        await replacements.AudioAsync(context, id, which == "old", token) is { } path
            ? PhysicalFile(path, Types.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream"), enableRangeProcessing: true)
            : NotFound(new { error = "This file isn't there." }));

    [HttpGet("{id:guid}/lyrics/{which:regex(^(old|new)$)}")]
    public Task<IActionResult> Lyrics(Guid id, string which, CancellationToken token) =>
        ReadAsync(token, async context => Ok(await replacements.LyricsAsync(context, id, which == "old", token)));

    [HttpPost]
    public Task<IActionResult> Start([FromBody] StartSongReplacement request, CancellationToken token) =>
        ChangeAsync(token, async context => Accepted(await replacements.StartAsync(context, request, token)));

    [HttpPost("{id:guid}/replace")]
    public Task<IActionResult> Replace(Guid id, CancellationToken token) =>
        ChangeAsync(token, async context => Accepted(await replacements.ApproveAsync(context, id, token)));

    [HttpPost("{id:guid}/undo")]
    public Task<IActionResult> Undo(Guid id, CancellationToken token) =>
        ChangeAsync(token, async context => Accepted(await replacements.UndoAsync(context, id, token)));

    [HttpPost("{id:guid}/retry")]
    public Task<IActionResult> Retry(Guid id, CancellationToken token) =>
        ChangeAsync(token, async context => Accepted(await replacements.RetryAsync(context, id, token)));

    [HttpPost("{id:guid}/delete-old")]
    public Task<IActionResult> DeleteOld(Guid id, CancellationToken token) =>
        ChangeAsync(token, async context => Ok(await replacements.DeleteOldAsync(context, id, token)));

    [HttpPost("{id:guid}/discard")]
    public Task<IActionResult> Discard(Guid id, CancellationToken token) => ChangeAsync(token, async context =>
    {
        await replacements.DiscardAsync(context, id, token);
        return Ok(new { discarded = true });
    });

    private async Task<IActionResult> ChangeAsync(CancellationToken token, Func<ProtocolExecutionContext, Task<IActionResult>> action)
    {
        if (!await antiforgery.IsRequestValidAsync(HttpContext))
            return BadRequest(new { error = "Reload the page before changing a replacement.", code = "replacements_csrf_required" });
        return await ReadAsync(token, action);
    }

    private async Task<IActionResult> ReadAsync(CancellationToken token, Func<ProtocolExecutionContext, Task<IActionResult>> action)
    {
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true, AllstarrUserId: not null } session)
            return Forbidden();
        try { return await action(await contexts.CreateAsync(session, HttpContext.TraceIdentifier, token)); }
        catch (SongReplacementException error) { return StatusCode(error.Status, new { error = error.Message }); }
        catch (UnauthorizedAccessException) { return Forbidden(); }
    }

    private ObjectResult Forbidden() => StatusCode(403, new { error = "Administrator access required." });
}
