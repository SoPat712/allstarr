using allstarr.Core.Playlists;
using allstarr.Filters;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public sealed partial class PlaylistLinksController
{
    // A playlist file is read on the server and previewed before anything is imported.
    [HttpPost("file-preview")]
    [ListenerAccess]
    [RequestSizeLimit(PlaylistFiles.MaximumBytes + 4096)]
    public Task<IActionResult> PreviewFile([FromQuery] string? fileName, [FromServices] PlaylistFiles files,
        CancellationToken cancellationToken) => Execute(session => FileAsync(async () =>
        Ok(await files.PreviewAsync(session.AllstarrUserId!.Value, fileName, Request.Body, cancellationToken))));

    [HttpPut("file-preview/{uploadId:guid}/mapping")]
    [ListenerAccess]
    public Task<IActionResult> MapFile(Guid uploadId, [FromBody] PlaylistFileMapping mapping, [FromServices] PlaylistFiles files,
        CancellationToken cancellationToken) => Execute(session => FileAsync(async () =>
        await files.RemapAsync(session.AllstarrUserId!.Value, uploadId, mapping, cancellationToken) is { } preview ? Ok(preview) : NotFound()));

    [HttpPost("file-preview/{uploadId:guid}/import")]
    [ListenerAccess]
    public Task<IActionResult> ImportFile(Guid uploadId, [FromBody] ImportPlaylistFileRequest request, [FromServices] PlaylistFiles files,
        CancellationToken cancellationToken) => Execute(session => FileAsync(async () =>
    {
        var context = await CreateExecutionAsync(session, cancellationToken);
        var imported = await files.ImportAsync(context, uploadId, request.Name, cancellationToken);
        return imported == null ? NotFound() : Ok(ToDto(imported.Link, imported.JobId));
    }));

    private async Task<IActionResult> FileAsync(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (PlaylistFileException error) { return BadRequest(new { error = error.Message, code = error.Code }); }
    }
}

public sealed record ImportPlaylistFileRequest(string? Name = null);
