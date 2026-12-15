using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Playlists;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers.ClientApiV2;

public sealed record V2PlaylistLinkImport(
    [property: JsonPropertyName("url"), Description("A playlist link from a service the household reads.")][Required, StringLength(4096)] string Url,
    [property: JsonPropertyName("oneTime"), Description("Copy the playlist once instead of keeping it in step with its source.")] bool OneTime = false);

public sealed record V2PlaylistFileImport(
    [property: JsonPropertyName("name"), Description("The playlist's name; the file's own name when left out.")][StringLength(200)] string? Name = null);

public sealed record V2ImportedPlaylist(
    [property: JsonPropertyName("id"), Description("The imported playlist, for /export.")] string Id,
    [property: JsonPropertyName("playlistLibraryId"), Description("The media server's id for the playlist, which /Playlists routes take.")] string PlaylistLibraryId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("source")] string Source);

/// <summary>Bring a playlist in from a link or a file, and take one out as a file.</summary>
[Route("allstarr/v1/me/playlists")]
public sealed class PlaylistsController(PlaylistImports imports, PlaylistFiles files) : ClientApiV2ControllerBase
{
    [HttpPost("import")]
    [EndpointName("importMyPlaylistLinkV2")]
    [EndpointDescription("Imports the playlist a link names, as the dashboard's import does: it shows in the listener's apps and fills as its songs are matched (session feature playlistImports). Search answers a pasted playlist link with this playlist. Cannot be batched.")]
    [ProducesResponseType<V2ImportedPlaylist>(200)]
    [ProducesResponseType<ClientApiError>(409)]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> ImportLink([FromBody] V2PlaylistLinkImport request, [FromServices] IProviderRegistry registry,
        [FromServices] IProviderRouter router, [FromServices] IDbContextFactory<AllstarrDbContext> factory,
        [FromServices] IEffectiveProviderPolicyResolver? policies = null)
    {
        var actor = Execution.RequireActor();
        var owner = actor.EffectiveUserId!.Value;
        await using var db = await factory.CreateDbContextAsync(Execution.CancellationToken);
        var accounts = await db.ProviderAccounts.AsNoTracking().Where(item => item.Enabled &&
            (item.OwnerUserId == null || item.OwnerUserId == owner)).ToListAsync(Execution.CancellationToken);
        var preview = await new PlaylistUrlResolver(registry, router, policies)
            .PreviewAsync(request.Url, actor, accounts, Execution.CorrelationId, Execution.CancellationToken);
        if (preview.Unavailable) return Respond(new(409, new ClientApiError("source_unavailable", preview.Error ?? "The source cannot read this link now.")));
        if (preview.ErrorCode != null || preview.Playlist == null)
            return Respond(new(400, new ClientApiError(preview.ErrorCode?.Replace('-', '_') ?? "source_unavailable",
                preview.Error ?? preview.ReadError?.SafeMessage ?? "No source can read this link.")));
        var resolved = preview.Resolution;
        var imported = await imports.ImportAsync(Execution, resolved.Source!.Id, resolved.Resource!.Value, preview.ProviderAccountId,
            preview.Playlist.Name, request.OneTime ? PlaylistImportMode.OneTime : PlaylistImportMode.Linked, Execution.CancellationToken);
        return Respond(new(200, Imported(imported, preview.Playlist.Name, resolved.Source.Id)));
    }

    [HttpPost("files")]
    [EndpointName("previewMyPlaylistFileV2")]
    [EndpointDescription("Reads a playlist file sent as the body (CSV, TSV, text, M3U or M3U8, JSON; up to 2 MB) and answers with what it found, before anything is imported: the format, the columns and which one holds each fact, the songs (first 50) and lines that name no song (session feature playlistImports). Query fileName helps name the playlist. Cannot be batched.")]
    [ProducesResponseType<PlaylistFilePreview>(200)]
    [RequestSizeLimit(PlaylistFiles.MaximumBytes + 4096)]
    public Task<IActionResult> PreviewFile([FromQuery, StringLength(500)] string? fileName = null) => FileAsync(async () =>
        Respond(new(200, await files.PreviewAsync(Owner, fileName, Request.Body, Execution.CancellationToken))));

    [HttpPut("files/{uploadId}/mapping")]
    [EndpointName("mapMyPlaylistFileV2")]
    [EndpointDescription("Reads a previewed file again with the listener's choice of columns: {title,artist,album,duration,isrc,link}, each a column number from 0. Cannot be batched.")]
    [ProducesResponseType<PlaylistFilePreview>(200)]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> MapFile(string uploadId, [FromBody] PlaylistFileMapping mapping) => FileAsync(async () =>
        Respond(Guid.TryParse(uploadId, out var id) && await files.RemapAsync(Owner, id, mapping, Execution.CancellationToken) is { } preview
            ? new(200, preview) : new(404, null)));

    [HttpPost("files/{uploadId}/import")]
    [EndpointName("importMyPlaylistFileV2")]
    [EndpointDescription("Imports a previewed file as a playlist in the listener's apps. Its songs are matched like any playlist's; songs nothing matches stay listed as missing. Cannot be batched.")]
    [ProducesResponseType<V2ImportedPlaylist>(200)]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> ImportFile(string uploadId, [FromBody] V2PlaylistFileImport request) => FileAsync(async () =>
        Respond(Guid.TryParse(uploadId, out var id) && await files.ImportAsync(Execution, id, request.Name, Execution.CancellationToken) is { } imported
            ? new(200, Imported(imported, request.Name, PlaylistFiles.ProviderId)) : new(404, null)));

    [HttpGet("{id}/export")]
    [EndpointName("exportMyPlaylistV2")]
    [EndpointDescription("Downloads an imported playlist as m3u8, csv or json: every song in order, with where it plays from. Cannot be batched.")]
    [ProducesResponseType(typeof(byte[]), 200, "audio/x-mpegurl", "text/csv", "application/json")]
    [ProducesResponseType<ClientApiError>(409)]
    public async Task<IActionResult> Export(string id, [FromServices] DurablePlaylistProjectionReader projections,
        [FromQuery, Description("m3u8, csv or json; defaults to m3u8.")] string format = "m3u8")
    {
        if (!PlaylistExport.Formats.Contains(format.Trim().ToLowerInvariant())) return Respond(new(400, null));
        if (!Guid.TryParseExact(id, "N", out var linkId)) return Respond(new(404, null));
        var projection = await projections.ReadByLinkIdAsync(Owner, linkId, Execution.CancellationToken, Owner);
        if (projection == null) return Respond(new(409, new ClientApiError("playlist_not_synced", "This playlist has not finished its first sync.")));
        var export = PlaylistExport.Create(projection, format);
        Response.Headers.CacheControl = "no-store";
        return File(export.Content, export.ContentType, export.FileName);
    }

    private Guid Owner => Execution.RequireActor().EffectiveUserId!.Value;

    private static V2ImportedPlaylist Imported(PlaylistImportResult imported, string? name, string source) =>
        new(imported.Link.Id.ToString("N"), imported.PlaylistLibraryId, name, source);

    private async Task<IActionResult> FileAsync(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (PlaylistFileException error)
        {
            return Respond(new(400, new ClientApiError(error.Code, error.Message)));
        }
    }
}
