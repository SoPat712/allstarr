using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApiV2;

[Description("Links to a song for somebody who doesn't use this server.")]
public sealed record V2TrackShareLinks(
    [property: JsonPropertyName("services"), Description("The song at each service it is known at, in the server's order of sources.")] IReadOnlyList<V2ServiceLink> Services);

public sealed record V2ServiceLink(
    [property: JsonPropertyName("provider"), Description("The service, such as `spotify` or `deezer`.")] string Provider,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url);

/// <summary>
/// Finds public links for a song from the service copies Allstarr already linked to it. A library song without one is looked
/// up at the listener's first service, the way its radio is.
/// </summary>
public sealed partial class V2TrackShare(V2TrackReader reader, IDbContextFactory<AllstarrDbContext> factory, ILocalLibraryService localLibrary,
    AutoplaySeedRoutes routes, IEffectiveProviderPolicyResolver policies)
{
    // Best known first. A song somebody uploaded to their own account has an id of another shape, and nobody else could open it.
    private static readonly (string Id, string Name, Regex Song)[] Services =
    [
        ("spotify", "Spotify", SpotifyId()),
        ("apple-music", "Apple Music", Number()),
        ("deezer", "Deezer", Number()),
        ("tidal", "TIDAL", Number()),
        ("youtube", "YouTube Music", YouTubeId()),
        ("qobuz", "Qobuz", Number()),
        ("amazon", "Amazon Music", AmazonId())
    ];

    public async Task<V2Result> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string id)
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out _)) return new(400, null);
        var (read, sources) = await reader.ReadWithSourcesAsync(http, execution, [id], false);
        if (read.Tracks.FirstOrDefault() is not { } track) return new(404, null);
        return await FindAsync(execution, track, sources[track.Id]) is { } links ? new(200, links)
            : new(404, new ClientApiError("no_link", "None of the services with public links is known to have this song."));
    }

    private async Task<V2TrackShareLinks?> FindAsync(ProtocolExecutionContext execution, V2Track track, string source)
    {
        var songs = await LinkedAsync(track, source, execution.CancellationToken);
        var links = Links(songs);
        if (links.Count == 0 && !V2Ids.IsExternal(source))
        {
            var seed = new AutoplayLibrarySeed(source, Recording(track), track.Title, track.Artists.FirstOrDefault()?.Name ?? "",
                track.ExternalIds.GetValueOrDefault("isrc"));
            links = Links((await routes.FindAsync(execution, [seed], search: true, execution.CancellationToken)).Values
                .Select(song => (song.Provider, song.ExternalId)));
        }
        if (links.Count == 0) return null;
        var policy = execution.Policy ?? await policies.ResolveAsync(execution.CancellationToken);
        var order = policy.GetProviderOrder(ProviderCapabilityKind.Metadata).Select(ServiceCatalog.Of).Distinct(StringComparer.Ordinal).ToList();
        return new(links.OrderBy(link => order.IndexOf(ServiceCatalog.Of(link.Provider)) is >= 0 and var place ? place : int.MaxValue).ToArray());
    }

    private async Task<IReadOnlyList<(string Provider, string Id)>> LinkedAsync(V2Track track, string source, CancellationToken token)
    {
        var songs = new List<(string, string)>();
        // The very song the listener is looking at counts before another copy at the same service.
        if (localLibrary.ParseExternalId(source) is (true, { } provider, "song", { } id)) songs.Add((provider, id));
        if (Recording(track) is not { } recording) return songs;
        await using var db = await factory.CreateDbContextAsync(token);
        var linked = await db.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.CanonicalRecordingId == recording && item.ResourceKind == ProviderResourceKind.Track).ToArrayAsync(token);
        songs.AddRange(CatalogIdentityPolicy.OrderForPlayback(linked.Where(CatalogIdentityPolicy.IsPlaybackEligible))
            .Select(item => (item.ProviderId, item.ExternalId)));
        return songs;
    }

    private static List<V2ServiceLink> Links(IEnumerable<(string Provider, string Id)> songs)
    {
        var byService = songs.ToLookup(song => ServiceCatalog.Of(song.Provider), song => ServiceCatalog.IdAt("", song.Provider, song.Id));
        var links = new List<V2ServiceLink>();
        foreach (var (service, name, shape) in Services)
            if (byService[ServiceCatalog.Of(service)].FirstOrDefault(shape.IsMatch) is { } id && OdesliService.BuildTrackUrl(service, id) is { } url)
                links.Add(new(service, name, url));
        return links;
    }

    private static Guid? Recording(V2Track track) => Guid.TryParse(track.CanonicalRecordingId, out var recording) ? recording : null;

    [GeneratedRegex("^[0-9A-Za-z]{22}$")]
    private static partial Regex SpotifyId();

    [GeneratedRegex("^[0-9]{1,20}$")]
    private static partial Regex Number();

    [GeneratedRegex("^[0-9A-Za-z_-]{11}$")]
    private static partial Regex YouTubeId();

    [GeneratedRegex("^B[0-9A-Z]{9}$")]
    private static partial Regex AmazonId();
}
