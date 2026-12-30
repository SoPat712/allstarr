using allstarr.Providers.Contracts;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.NewReleases;
using allstarr.Core.Settings;
using allstarr.Filters;
using allstarr.Services.Admin;
using allstarr.Services.Local;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/releases")]
[ListenerAccess]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class NewReleasesController(NewReleasesService releases, AdminProtocolExecutionContextFactory? protocolContexts = null,
    IProtocolProviderGateway? providers = null, PersonalMixService? mixes = null, RecordingKeptFiles? kept = null,
    IDurableRuntimeSettings? settings = null, IBackendLibraryAccessResolver? libraryAccess = null) : ControllerBase
{
    [HttpGet("artists")]
    public Task<IActionResult> List(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        await releases.EnsurePollingAsync(owner, cancellationToken);
        return Ok(await releases.ListAsync(owner, cancellationToken));
    });

    [HttpPut("artists")]
    public Task<IActionResult> Follow([FromBody] FollowReleaseArtistRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(async owner =>
        {
            await releases.FollowAsync(owner, new(request.ProviderId, request.ArtistId, request.DisplayName), cancellationToken);
            return NoContent();
        });

    [HttpDelete("artists/{providerId}/{artistId}")]
    public Task<IActionResult> Unfollow(string providerId, string artistId, CancellationToken cancellationToken,
        [FromQuery] string? libraryArtistId = null) =>
        ExecuteAsync(async owner =>
        {
            await releases.UnfollowAsync(owner, providerId, artistId, cancellationToken, libraryArtistId);
            return NoContent();
        });

    [HttpPost("check")]
    public Task<IActionResult> CheckNow(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(new { checking = await releases.CheckNowAsync(owner, cancellationToken) }));
    [HttpPost("artists/from-hearts")]
    public Task<IActionResult> FollowHearted(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(new { followed = await releases.FollowHeartedArtistsAsync(owner, cancellationToken) }));

    [HttpGet("artists/search")]
    public Task<IActionResult> Search([FromQuery] string? query, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(await releases.SearchArtistsAsync(owner, query ?? "", cancellationToken)));

    [HttpGet("artists/candidates")]
    public Task<IActionResult> Candidates([FromQuery] string libraryArtistId, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(await releases.ArtistCandidatesAsync(owner, libraryArtistId, cancellationToken)));

    [HttpPut("artists/choice")]
    public Task<IActionResult> Choose([FromBody] ChooseReleaseArtistRequest request, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(await releases.ChooseArtistAsync(owner, request.LibraryArtistId, request.ProviderId, request.ArtistId, cancellationToken)));

    // The household default every follow without its own rule uses; it is changed in settings.
    [HttpGet("rules/default")]
    public Task<IActionResult> DefaultRule(CancellationToken cancellationToken) => ExecuteAsync(async _ =>
        Ok(await releases.HouseholdRuleAsync(cancellationToken)));

    [HttpPut("artists/rule")]
    public Task<IActionResult> SetRule([FromBody] ReleaseFollowRuleRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(async owner =>
        {
            try
            {
                return Ok(await releases.SetRuleAsync(owner, request.ProviderId, request.ArtistId, request.LibraryArtistId,
                    request.Rule, cancellationToken));
            }
            catch (KeyNotFoundException) { return NotFound(new { error = "This artist is not followed." }); }
        });

    [HttpPost("artists/rule/preview")]
    public Task<IActionResult> PreviewRule([FromBody] ReleaseFollowRuleRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(async owner =>
        {
            try
            {
                return Ok(await releases.PreviewRuleAsync(owner, request.ProviderId, request.ArtistId, request.LibraryArtistId,
                    request.Rule, cancellationToken, await LibraryAsync(cancellationToken)));
            }
            catch (KeyNotFoundException) { return NotFound(new { error = "This artist is not followed." }); }
        });

    [HttpPost("artists/from-history")]
    public Task<IActionResult> FollowFromHistory(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(new { followed = await releases.FollowTopArtistsAsync(owner, cancellationToken) }));

    [HttpGet]
    public Task<IActionResult> Inbox(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        await releases.EnsurePollingAsync(owner, cancellationToken);
        return Ok(await releases.ReadAsync(owner, cancellationToken, await LibraryAsync(cancellationToken)));
    });

    // The listener's library, so singles already in it are left out; the inbox still opens when it cannot be read.
    private async Task<BackendLibraryAccessContext?> LibraryAsync(CancellationToken cancellationToken)
    {
        if (protocolContexts == null || libraryAccess == null ||
            HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session) return null;
        try
        {
            var execution = await protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
            return new(execution, await libraryAccess.ResolveAsync(execution, cancellationToken));
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return null; }
    }

    // The songs on a release, from the first source that can list them.
    [HttpGet("{entryId}/tracks")]
    public Task<IActionResult> Tracks(string entryId, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        var release = await ReleaseAlbumAsync(owner, entryId, cancellationToken);
        if (release.Failure is { } failure) return failure;
        if (release.Album == null) return Ok(new { providerId = (string?)null, tracks = Array.Empty<object>() });
        return Ok(new
        {
            providerId = release.ProviderId,
            tracks = release.Album.Songs.Select((song, index) => new
            {
                number = song.Track ?? index + 1,
                title = song.Title,
                artists = song.Artists.Count > 0 ? string.Join(", ", song.Artists) : song.Artist,
                durationMs = song.Duration * 1000L,
                isExplicit = song.ExplicitContentLyrics == 1
            }).ToArray()
        });
    });

    // Puts the release in the listener's apps as a mix with exactly its songs.
    [HttpPost("{entryId}/apps")]
    public Task<IActionResult> AddToApps(string entryId, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        if (mixes == null || settings == null) return StatusCode(503, new { error = "Mixes are unavailable." });
        if (!(bool)(await settings.GetAsync(PersonalMixService.PublishKey, cancellationToken)).Value)
            return StatusCode(403, new { error = "Adding mixes to apps is turned off for this household." });
        var release = await ReleaseAlbumAsync(owner, entryId, cancellationToken);
        if (release.Failure is { } failure) return failure;
        if (release.Album == null) return Conflict(new { error = "No source lists this release's songs yet." });
        if (release.Album.Songs.Count > 100)
            return Conflict(new { error = "This release has more than 100 songs and cannot be added to apps." });
        var entry = release.Entry!;
        var type = entry.Type.ToLowerInvariant() switch { "single" => "Single", "ep" => "EP", "album" => "Album", _ => "Release" };
        return await SaveReleaseAsync(() => mixes.SaveListAsync(owner, ReleaseGuid(owner, entryId, "apps"), entry.Title,
            $"{entry.Artist} · {type}", release.Album.Songs, "From the release", cancellationToken));
    });

    internal static async Task<IActionResult> SaveReleaseAsync(Func<Task<PersonalMix>> save)
    {
        try
        {
            var mix = await save();
            return new OkObjectResult(new { mixId = mix.Id, songCount = mix.Songs.Count });
        }
        catch (ArgumentException exception) { return new ConflictObjectResult(new { error = exception.Message }); }
        catch (InvalidOperationException) { return new ConflictObjectResult(new { error = "Your apps changed while saving this release. Try again." }); }
    }

    // Keeps every song on the release, the same way Keep works for one song.
    [HttpPost("{entryId}/keep")]
    public Task<IActionResult> KeepAlbum(string entryId, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true })
            return StatusCode(403, new { error = "Administrator access is required to keep albums." });
        if (kept == null) return StatusCode(503, new { error = "Keeping songs is unavailable." });
        var release = await ReleaseAlbumAsync(owner, entryId, cancellationToken);
        if (release.Failure is { } failure) return failure;
        if (release.Album == null) return Conflict(new { error = "No source lists this release's songs yet." });
        int queued = 0, skipped = 0;
        foreach (var song in release.Album.Songs)
        {
            var source = LocalLibraryService.ParseExternalResource(song.Id);
            if (!source.isExternal || source.type != "song") { skipped++; continue; }
            try
            {
                await providers!.RememberTrackAsync(release.Execution!, song.Id);
                var artists = song.Artists.Count > 0 ? song.Artists.ToArray() : [string.IsNullOrWhiteSpace(song.Artist) ? "Unknown artist" : song.Artist];
                var result = await kept.RequestKeepAsync(release.Execution!, new(source.provider!, ProviderResourceKind.Track, source.externalId!),
                    new(song.Title, artists, song.Album, song.Duration * 1000L, song.ExplicitContentLyrics, Track: song.Track, AlbumArtist: song.AlbumArtist),
                    Guid.CreateVersion7(), cancellationToken);
                if (result.Created) queued++; else skipped++;
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException) { skipped++; }
        }
        return Accepted(new { queued, skipped });
    });

    private sealed record ReleaseAlbum(ReleaseInboxEntry? Entry, ProtocolExecutionContext? Execution, string? ProviderId,
        Album? Album, IActionResult? Failure);

    private async Task<ReleaseAlbum> ReleaseAlbumAsync(Guid owner, string entryId, CancellationToken cancellationToken)
    {
        var inbox = await releases.ReadAsync(owner, cancellationToken);
        var entry = inbox.Find(entryId);
        if (entry == null) return new(null, null, null, null, NotFound());
        if (protocolContexts == null || providers == null) return new(entry, null, null, null, StatusCode(503, new { error = "Track lists are unavailable." }));
        var session = (AdminAuthSession)HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey]!;
        var execution = (await protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken)) with { IsReadOnly = false };
        var primary = ReleaseInboxProjection.PrimarySource(entry.Sources);
        foreach (var source in entry.Sources.OrderBy(item => item == primary ? 0 : 1))
        {
            var album = await providers.GetAlbumAsync(execution, source.ProviderId, source.AlbumId);
            if (album is { Songs.Count: > 0 }) return new(entry, execution, source.ProviderId, album, null);
        }
        return new(entry, execution, null, null, null);
    }

    // A release always maps to the same mix, so adding it again restores the existing one.
    private static Guid ReleaseGuid(Guid owner, string entryId, string action) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{owner:N}:{entryId}:{action}")).AsSpan(0, 16));

    [HttpGet("labels")]
    public Task<IActionResult> Labels(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(await releases.ListLabelsAsync(owner, cancellationToken)));

    [HttpGet("labels/search")]
    public Task<IActionResult> SearchLabels([FromQuery] string? query, CancellationToken cancellationToken) => ExecuteAsync(async _ =>
    {
        try { return Ok(await releases.SearchLabelsAsync(query ?? "", cancellationToken)); }
        catch (HttpRequestException) { return StatusCode(503, new { error = "MusicBrainz is unavailable. Try again later." }); }
    });

    [HttpPut("labels")]
    public Task<IActionResult> FollowLabel([FromBody] FollowedReleaseLabel label, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        await releases.FollowLabelAsync(owner, label, true, cancellationToken);
        return NoContent();
    });

    [HttpDelete("labels/{labelId}")]
    public Task<IActionResult> UnfollowLabel(string labelId, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
    {
        await releases.FollowLabelAsync(owner, new(labelId, ""), false, cancellationToken);
        return NoContent();
    });

    [HttpPut("upcoming/{id}/pre-add")]
    public Task<IActionResult> PreAdd(string id, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        await releases.PreAddAsync(owner, id, true, cancellationToken) is { } release ? Ok(release) : NotFound());

    [HttpDelete("upcoming/{id}/pre-add")]
    public Task<IActionResult> CancelPreAdd(string id, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        await releases.PreAddAsync(owner, id, false, cancellationToken) is { } release ? Ok(release) : NotFound());

    // The calendar is served on the music port; the dashboard shows its path and, when the music address is set, the full address.
    [HttpGet("calendar")]
    public Task<IActionResult> Calendar(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(await releases.CalendarAddressAsync(owner, false, null, cancellationToken)));

    [HttpPost("calendar/reset")]
    public Task<IActionResult> ResetCalendar(CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        Ok(await releases.CalendarAddressAsync(owner, true, null, cancellationToken)));

    [HttpDelete("{entryId}")]
    public Task<IActionResult> Dismiss(string entryId, CancellationToken cancellationToken) => ExecuteAsync(async owner =>
        await releases.DismissAsync(owner, entryId, cancellationToken) ? NoContent() : NotFound());

    private async Task<IActionResult> ExecuteAsync(Func<Guid, Task<IActionResult>> action)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session)
            return Unauthorized();
        if (session.AllstarrUserId is not { } owner)
            return StatusCode(403, new { error = "A linked backend user is required." });
        try { return await action(owner); }
        catch (UnauthorizedAccessException) { return StatusCode(403, new { error = "A linked listener is required." }); }
        catch (ArgumentException) { return BadRequest(new { error = "The followed artist is invalid." }); }
    }
}

public sealed record FollowReleaseArtistRequest(string ProviderId, string ArtistId, string DisplayName);
/// <summary>A follow, named as in unfollow, and its rule; a null rule means the household default.</summary>
public sealed record ReleaseFollowRuleRequest(string ProviderId, string ArtistId, string? LibraryArtistId, ReleaseFollowRule? Rule);
public sealed record ChooseReleaseArtistRequest(string LibraryArtistId, string? ProviderId, string? ArtistId);
