using allstarr.Core.ClientApiV2;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using allstarr.Core.Music;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

/// <summary>The signed-in listener's smart playlists, for the dashboard's editor.</summary>
[ApiController]
[Route("api/admin/smart-playlists")]
[ListenerAccess]
[ServiceFilter(typeof(AdminPortFilter))]
[RequestSizeLimit(65536)]
public sealed class SmartPlaylistsController(SmartPlaylistService playlists, IDbContextFactory<AllstarrDbContext> factory,
    IPlatformClock clock) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> List(CancellationToken token) => ExecuteAsync(async user =>
        (await playlists.ListAsync(user.Id, token)).Select(Card).ToArray(), token);

    [HttpGet("fields")]
    public Task<IActionResult> Fields(CancellationToken token) => ExecuteAsync(_ =>
        Task.FromResult(V2SmartPlaylistEndpoints.Fields().Body!), token);

    [HttpGet("{id:guid}")]
    public Task<IActionResult> Get(Guid id, CancellationToken token) => ExecuteAsync(async user =>
    {
        var playlist = await playlists.GetAsync(user.Id, id, token);
        return new { playlist = Card(playlist), songs = playlist.Songs };
    }, token);

    [HttpPost("preview")]
    public Task<IActionResult> Preview(SmartPlaylistInput request, CancellationToken token) => ExecuteAsync(async user =>
        await playlists.PreviewAsync(user.Id, request.ToRequest(), token), token);

    [HttpPost]
    public Task<IActionResult> Create(SmartPlaylistInput request, CancellationToken token) => ExecuteAsync(async user =>
        Card(await playlists.CreateAsync(user.Id, request.ToRequest(), token)), token);

    [HttpPut("{id:guid}")]
    public Task<IActionResult> Update(Guid id, SmartPlaylistInput request, CancellationToken token) => ExecuteAsync(async user =>
        Card(await playlists.UpdateAsync(user.Id, id, request.ToRequest(), request.ExpectedRevision, token)), token);

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken token) => ExecuteAsync(async user =>
    {
        await playlists.DeleteAsync(user.Id, id, token);
        return new { deleted = id };
    }, token);

    [HttpPost("{id:guid}/refresh")]
    public Task<IActionResult> Refresh(Guid id, CancellationToken token) => ExecuteAsync(async user =>
        new { jobId = await playlists.QueueRefreshAsync(user.Id, id, token) }, token);

    private static object Card(SmartPlaylist playlist) => new
    {
        playlist.Id,
        playlist.Kind,
        playlist.Name,
        playlist.Description,
        playlist.Rules,
        playlist.Sort,
        playlist.Order,
        playlist.Limit,
        playlist.InApps,
        playlist.TimeZoneId,
        playlist.Recipe,
        playlist.Revision,
        songCount = playlist.Songs.Count,
        playlist.Matched,
        playlist.Shortfall,
        updatedAt = playlist.RefreshedAt,
        playlist.DefinitionUpdatedAt,
        playlistId = playlist.PlaylistId,
        coverArtwork = MixCoverArt.Pick(playlist.Songs.Select(item => item.Song)).Select(song => song.Id).ToArray()
    };

    private async Task<IActionResult> ExecuteAsync(Func<UserRecord, Task<object>> action, CancellationToken token)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session ||
            session.ExpiresAtUtc <= clock.UtcNow.UtcDateTime) return Unauthorized();
        await using var db = await factory.CreateDbContextAsync(token);
        var backend = session.BackendType.ToLowerInvariant();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == session.AllstarrUserId && item.Enabled &&
            item.BackendType == backend && item.BackendInstanceId == session.BackendInstanceId &&
            item.BackendPrincipalId == session.UserId && item.IsAdmin == session.IsAdministrator, token);
        if (user == null) return StatusCode(403);
        try { return Ok(await action(user)); }
        catch (UnauthorizedAccessException) { return StatusCode(403); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (ArgumentException error) { return BadRequest(new { error = error.Message }); }
        catch (SmartPlaylistConflictException error) { return Conflict(new { error = error.Message }); }
    }
}

public sealed record SmartPlaylistInput(string Name, System.Text.Json.JsonElement? Rules = null, string? Sort = null, string? Order = null,
    int? Limit = null, bool InApps = true, string? TimeZoneId = null, long? ExpectedRevision = null, MixRecipeRequest? Recipe = null)
{
    public SmartPlaylistRequest ToRequest() => new(Name, Rules, Sort, Order, Limit, InApps, TimeZoneId, Recipe);
}
