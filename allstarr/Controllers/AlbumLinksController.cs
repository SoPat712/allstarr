using System.Text.Json.Serialization;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Providers.Apple;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// Library albums and the service albums they are, for administrators. Apps show an album's service versions through
/// Allstarr's own client API, which only a Jellyfin deployment has.
/// </summary>
[ApiController]
[Route("api/admin/album-links")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class AlbumLinksController(LibraryAlbumReview review, LibraryAlbumLinks links, LibraryAlbumReviewJob jobs,
    AdminProtocolExecutionContextFactory contexts, IProviderRegistry registry) : ControllerBase
{
    public sealed record FixRequest
    {
        [JsonPropertyName("same")]
        public required bool Same { get; init; }
        [JsonPropertyName("scope")]
        public required string Scope { get; init; }
    }

    [HttpGet]
    public Task<IActionResult> Get([FromQuery] string filter = "needs-look", [FromQuery] string? q = null, [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50, CancellationToken cancellationToken = default) => WithAsync(async context =>
    {
        var (checking, problem) = await jobs.StateAsync(cancellationToken);
        return Ok(await review.ListAsync(context, filter, q, cursor, limit, cancellationToken) with { Checking = checking, Problem = problem });
    }, cancellationToken);

    [HttpGet("{libraryAlbumId}")]
    public Task<IActionResult> Detail(string libraryAlbumId, CancellationToken cancellationToken) => WithAsync(async context =>
        await review.DetailAsync(context, libraryAlbumId, cancellationToken) is { } row ? Ok(row) : NotFound(), cancellationToken);

    [HttpPut("{libraryAlbumId}/{providerId}/{albumId}")]
    public Task<IActionResult> Put(string libraryAlbumId, string providerId, string albumId, [FromBody] FixRequest request, CancellationToken cancellationToken) =>
        SetAsync(libraryAlbumId, providerId, albumId, request.Same, request.Scope, cancellationToken);

    [HttpDelete("{libraryAlbumId}/{providerId}/{albumId}")]
    public Task<IActionResult> Delete(string libraryAlbumId, string providerId, string albumId, [FromQuery] string scope, CancellationToken cancellationToken) =>
        SetAsync(libraryAlbumId, providerId, albumId, null, scope, cancellationToken);

    [HttpPost("review")]
    public Task<IActionResult> Review([FromQuery] bool newOnly = false, CancellationToken cancellationToken = default) => WithAsync(async context =>
    {
        var (queued, running) = await jobs.RequestAsync(context.RequireActor().EffectiveUserId!.Value, newOnly, cancellationToken);
        return Ok(new { queued, running });
    }, cancellationToken);

    private Task<IActionResult> SetAsync(string libraryAlbumId, string providerId, string albumId, bool? same, string scope, CancellationToken token) => WithAsync(async context =>
    {
        string provider;
        try
        {
            provider = registry.ResolveProviderId(AppleMusicClient.NormalizeProviderId(providerId));
            if (!registry.TryGet(provider, out _)) return BadRequest();
        }
        catch (ArgumentException) { return BadRequest(); }
        if (scope is not ("household" or "you") || string.IsNullOrWhiteSpace(albumId) || albumId.Length > 300 || albumId.Any(char.IsControl)) return BadRequest();
        if (await review.DetailAsync(context, libraryAlbumId, token) is not { } album) return NotFound();
        return await links.SetAsync(context.RequireActor().EffectiveUserId!.Value, album.Id, provider, albumId, same, token,
            household: scope == "household", release: album.Release)
            ? Ok(await review.DetailAsync(context, album.Id, token)) : BadRequest();
    }, token);

    private async Task<IActionResult> WithAsync(Func<ProtocolExecutionContext, Task<IActionResult>> act, CancellationToken token)
    {
        if (HttpContext.AdminSession() is not { } session)
            return Unauthorized(new { error = "Authentication required" });
        if (!session.AllstarrUserId.HasValue || !session.IsAdministrator) return StatusCode(403);
        try
        {
            var context = await contexts.CreateAsync(session, "album-review", token);
            return context.Protocol == ProtocolKind.Jellyfin ? await act(context) : NotFound();
        }
        catch (ArgumentException exception) { return BadRequest(new { error = exception.Message }); }
        catch (BackendLibraryAccessException exception) when (exception.Retryable) { return StatusCode(503, new { error = exception.Message }); }
        catch (UnauthorizedAccessException) { return StatusCode(403); }
    }
}
