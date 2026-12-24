using allstarr.Core.Configuration;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// Library songs without lyrics and albums without a cover, with a suggestion for one when it is asked for. For
/// administrators only, since approved lyrics go into the song's own file. Nothing here writes before that approval,
/// and covers are only suggested.
/// </summary>
[ApiController]
[Route("api/admin/library/lyrics-and-covers")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class LibraryLyricsAndCoversController(LibraryMissingLyrics lyrics, LibraryMissingCovers covers,
    AdminProtocolExecutionContextFactory contexts, IAntiforgery antiforgery) : ControllerBase
{
    private AdminAuthSession? Actor => HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;

    [HttpGet("songs")]
    public Task<IActionResult> Songs(CancellationToken token, [FromQuery] string? search = null, [FromQuery] int offset = 0, [FromQuery] int limit = 50) =>
        RunAsync(token, async execution =>
        {
            var page = await lyrics.ListAsync(execution, search, offset, limit);
            return Ok(new { page.Supported, page.Songs, page.Total, page.NotRead, csrfToken = AdminFormToken.Issue(antiforgery, HttpContext) });
        });

    [HttpGet("songs/{id:guid}/suggestion")]
    public Task<IActionResult> SuggestLyrics(Guid id, CancellationToken token) =>
        RunAsync(token, async execution => await lyrics.SuggestAsync(execution, id) is { } suggestion ? Ok(suggestion) : Gone("song"));

    [HttpPost("songs/{id:guid}/approve")]
    public Task<IActionResult> ApproveLyrics(Guid id, [FromBody] ApproveLyricsRequest request, CancellationToken token) =>
        RunAsync(token, async execution =>
        {
            if (!await antiforgery.IsRequestValidAsync(HttpContext))
                return BadRequest(new { error = "Reload the list before approving lyrics.", code = "lyrics_covers_csrf_required" });
            var approval = await lyrics.ApproveAsync(execution, id, request.Revision);
            return approval switch
            {
                null => Gone("song"),
                { JobId: { } job } => Accepted(new { jobId = job }),
                { Refused: "has-lyrics" } => Conflict(new { error = "This song has lyrics by now. Reload the list.", code = "has-lyrics" }),
                { Refused: "unreachable" } => Conflict(new
                {
                    error = "Allstarr can't reach this song's file. Add its music folder under Settings → Library.",
                    code = "unreachable"
                }),
                { Refused: LibraryFileLyrics.ReadOnly } => Conflict(new
                {
                    error = "Allstarr isn't allowed to write in this song's folder. Give it write access, then try again.",
                    code = LibraryFileLyrics.ReadOnly
                }),
                { Refused: "not-accepted" } => Conflict(new { error = "Allstarr couldn't take these lyrics. Choose another version in the song's lyrics.", code = "not-accepted" }),
                _ => Conflict(new { error = "The suggestion has changed. Open the song again to see the new one.", code = "changed" })
            };
        });

    [HttpGet("albums")]
    public Task<IActionResult> Albums(CancellationToken token, [FromQuery] string? search = null, [FromQuery] int offset = 0, [FromQuery] int limit = 50,
        [FromQuery] bool refresh = false) => RunAsync(token, async execution =>
        {
            var page = await covers.ListAsync(execution, search, offset, limit, refresh);
            return Ok(new { page.Albums, page.Total, server = execution.Protocol.ToString().ToLowerInvariant() });
        });

    [HttpGet("albums/{id}/suggestion")]
    public Task<IActionResult> SuggestCover(string id, CancellationToken token) =>
        RunAsync(token, async execution => await covers.SuggestAsync(execution, id) is { } suggestion ? Ok(suggestion) : Gone("album"));

    [HttpGet("albums/{id}/suggestion/image")]
    public Task<IActionResult> CoverImage(string id, CancellationToken token, [FromQuery] bool download = false) => RunAsync(token, execution =>
        Task.FromResult<IActionResult>(covers.Picture(execution, id) is not { } picture ? Gone("album")
            : download ? File(picture.Bytes, picture.ContentType, picture.FileName) : File(picture.Bytes, picture.ContentType)));

    private NotFoundObjectResult Gone(string kind) => NotFound(new { error = $"This {kind} isn't in the list any more. Reload the list." });

    private async Task<IActionResult> RunAsync(CancellationToken token, Func<ProtocolExecutionContext, Task<IActionResult>> action)
    {
        Response.Headers.CacheControl = "no-store";
        if (Actor is not { IsAdministrator: true, AllstarrUserId: not null } session) return Forbidden();
        try { return await action(await contexts.CreateAsync(session, HttpContext.TraceIdentifier, token)); }
        catch (BackendLibraryAccessException) { return Unavailable(); }
        catch (BackendAccessMissingException)
        {
            return StatusCode(503, new
            {
                error = "Allstarr doesn't have access to your media server yet. Give it access under Settings → Access → Media-server access.",
                code = BackendAccessMissingException.Code
            });
        }
        catch (UnauthorizedAccessException) { return Forbidden(); }
        // The media server is away; the services behind a suggestion answer for themselves.
        catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException ||
            error is TaskCanceledException && !token.IsCancellationRequested)
        {
            return Unavailable();
        }
    }

    private ObjectResult Forbidden() => StatusCode(403, new { error = "Administrator access required." });
    private ObjectResult Unavailable() => StatusCode(503, new { error = "Your media server didn't answer. Try again in a moment." });
}

public sealed record ApproveLyricsRequest(string? Revision);
