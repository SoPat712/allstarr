using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Services.Local;

namespace allstarr.Core.ClientApiV2;

public sealed record V2AlbumLinksResponse(
    [property: JsonPropertyName("links"), Description("Service albums shown as this library album, each with `by` and, for a person's answer, `scope`.")] IReadOnlyList<V2AlbumTwinRef> Links,
    [property: JsonPropertyName("notSame"), Description("Service albums someone said are another album; album pages leave them out.")] IReadOnlyList<V2AlbumTwinRef> NotSame,
    [property: JsonPropertyName("candidates"), Description("Service albums with the same artist and title that nothing settles; `reason` says what differs. " +
        "A person decides with the link routes. A service that already has its album in `links` offers none.")] IReadOnlyList<V2AlbumTwinRef> Candidates);

public sealed record V2AlbumLinkRequest
{
    [JsonPropertyName("same"), Description("`true`: the same album. `false`: another album.")]
    public required bool Same { get; init; }
}

/// <summary>
/// "Same album" and "Not the same": a person's answer when the songs could not tie a library album to a service album,
/// or tied the wrong one. An administrator's answer covers the whole household and a listener's covers only them; a
/// listener's own answer wins over the household's for that listener.
/// </summary>
public sealed class V2AlbumLinkEndpoints(LibraryAlbumLinks links, V2LibraryAlbums libraryAlbums, V2AlbumEndpoints albums, V2TrackReader tracks,
    IBackendLibraryAccessResolver libraryAccess)
{
    public async Task<V2Result> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string libraryAlbumId)
    {
        if (execution.Actor?.EffectiveUserId is not { }) return new(401, null);
        if (await LibraryAlbumAsync(http, execution, libraryAlbumId) is not { } library) return new(404, null);
        return new(200, await libraryAlbums.LinksAsync(http, execution, albums, tracks, library.Id, library.Album));
    }

    public async Task<V2Result> SetAsync(HttpContext http, ProtocolExecutionContext execution, string libraryAlbumId, string serviceAlbumId, bool? same)
    {
        if (execution.Actor?.EffectiveUserId is not { } owner) return new(401, null);
        if (V2Ids.ServiceSource(serviceAlbumId, V2IdKind.Album) is not { } service ||
            LocalLibraryService.ParseExternalResource(service) is not { isExternal: true, type: "album", provider: { } provider, externalId: { } albumId } ||
            string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(albumId)) return new(400, null);
        if (await LibraryAlbumAsync(http, execution, libraryAlbumId) is not { } library) return new(404, null);
        var given = ((await links.ReadAsync(execution, [library.Id], http.RequestAborted)).GetValueOrDefault(library.Id) ?? [])
            .FirstOrDefault(fix => fix.Covers(provider, albumId));
        if (same == null)
        {
            // A listener undoes only their own answer; the household's stays, and their own answer overrides it for them.
            var authority = await libraryAccess.ResolveUserAsync(owner, http.RequestAborted);
            if (!(authority.Access.Succeeded && authority.Context?.Principal?.IsAdministrator == true) && given is { Household: true })
                return new(403, new ClientApiError("household_fix", "This was set for the whole household. Give your own answer to change it for you."));
        }
        // An answer an administrator gave only for themselves wins over the household's for them, so it is the one that changes.
        if (!await links.SetAsync(owner, library.Id, provider, albumId, same, http.RequestAborted, household: given is not { Household: false }))
            return new(400, null);
        return new(200, await libraryAlbums.LinksAsync(http, execution, albums, tracks, library.Id, library.Album));
    }

    private async Task<(string Id, V2AlbumSummary Album)?> LibraryAlbumAsync(HttpContext http, ProtocolExecutionContext execution, string libraryAlbumId) =>
        V2Ids.LibrarySource(libraryAlbumId, V2IdKind.Album) is { } id && await albums.LibraryAlbumAsync(http, execution, id) is { } library
            ? (id, library.Album) : null;
}
