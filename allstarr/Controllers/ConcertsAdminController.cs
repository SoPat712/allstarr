using System.Text.Json.Serialization;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Concerts;
using allstarr.Core.Settings;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// Concerts for the dashboard. The lists use the same shapes as the client API's concert routes; the settings, with
/// the Ticketmaster key, are for administrators.
/// </summary>
[ApiController]
[Route("api/admin/concerts")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class ConcertsAdminController(ConcertService concerts, ConcertSettings settings, TimeProvider clock) : ControllerBase
{
    // Looks up at most `lookups` followed artists that are not in memory; `pending` says how many are left.
    [HttpGet]
    public Task<IActionResult> Followed([FromQuery] int? lookups, CancellationToken token) => ExecuteAsync(async session =>
    {
        if (lookups is < 0 or > ConcertService.MaximumLookups)
            return BadRequest(new { error = $"lookups must be between 0 and {ConcertService.MaximumLookups}." });
        return Ok(V2Concerts.From(await concerts.FollowedAsync(session.AllstarrUserId!.Value, lookups ?? ConcertService.MaximumLookups, token), clock.GetUtcNow()));
    });

    [HttpGet("artist")]
    public Task<IActionResult> Artist([FromQuery] string? name, CancellationToken token) => ExecuteAsync(async session =>
        Ok(V2Concerts.From(await concerts.ArtistAsync(session.AllstarrUserId!.Value, name ?? "", token), clock.GetUtcNow())));

    [HttpGet("place")]
    public Task<IActionResult> Place(CancellationToken token) => ExecuteAsync(async session =>
        Ok(V2Concerts.From(await concerts.PlacesAsync(session.AllstarrUserId!.Value, token))));

    // The signed-in listener's own place, used instead of the household's.
    [HttpPut("place")]
    public Task<IActionResult> SetPlace([FromBody] V2SetConcertPlace request, CancellationToken token) => ExecuteAsync(async session =>
        Ok(V2Concerts.From(await concerts.SetPlaceAsync(session.AllstarrUserId!.Value,
            ConcertPlace.Create(request.CountryCode, request.City, request.Latitude, request.Longitude, request.RadiusKm), token))));

    [HttpDelete("place")]
    public Task<IActionResult> ClearPlace(CancellationToken token) => ExecuteAsync(async session =>
        Ok(V2Concerts.From(await concerts.SetPlaceAsync(session.AllstarrUserId!.Value, null, token))));

    [HttpGet("settings")]
    public Task<IActionResult> Settings(CancellationToken token) => ExecuteAsync(async _ => Ok(await SettingsAsync(token)), administrator: true);

    // The key is write-only: it is saved encrypted and never sent back.
    [HttpPut("settings")]
    public Task<IActionResult> Configure([FromBody] ConcertSettingsRequest request, CancellationToken token) => ExecuteAsync(async session =>
    {
        await settings.ApplyAsync(session, new(request.ApiKey, request.CountryCode, request.City, request.Latitude, request.Longitude,
            request.RadiusKm, request.Revision), token);
        return Ok(await SettingsAsync(token));
    }, administrator: true);

    private async Task<ConcertSettingsResponse> SettingsAsync(CancellationToken token)
    {
        var saved = await settings.GetAsync(token);
        var availability = await concerts.AvailabilityAsync(token);
        return new(saved.KeyConfigured, V2Concerts.From(saved.Place), saved.Revision, availability.Status, availability.ResumesAt);
    }

    private async Task<IActionResult> ExecuteAsync(Func<AdminAuthSession, Task<IActionResult>> action, bool administrator = false)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session) return Unauthorized();
        if (administrator && !session.IsAdministrator) return StatusCode(403, new { error = "Administrator access is required." });
        if (session.AllstarrUserId == null) return StatusCode(403, new { error = "A linked backend user is required." });
        try { return await action(session); }
        catch (UnauthorizedAccessException) { return StatusCode(403, new { error = "A linked listener is required." }); }
        catch (ArgumentException error) { return BadRequest(new { error = error.Message }); }
        catch (RuntimeSettingConflictException) { return Conflict(new { error = "The concert settings changed. Reload before saving." }); }
    }
}

/// <summary>A null apiKey keeps the saved key and an empty one removes it. An empty countryCode removes the place.</summary>
public sealed class ConcertSettingsRequest
{
    public string? ApiKey { get; init; }
    public string? CountryCode { get; init; }
    public string? City { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public int? RadiusKm { get; init; }
    public string? Revision { get; init; }
}

public sealed record ConcertSettingsResponse(
    [property: JsonPropertyName("keyConfigured")] bool KeyConfigured,
    [property: JsonPropertyName("place")] V2ConcertPlace? Place,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("resumesAt")] DateTimeOffset? ResumesAt);
