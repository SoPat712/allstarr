using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Capabilities;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using System.Collections.Concurrent;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Names service artists and albums by their service, and points a streamed song's artist at the listener's library
/// artist of the same name, so Go to Artist opens the library page. A service artist the listener marked as someone
/// else keeps its own page.
/// </summary>
public sealed class V2LibraryArtists(JellyfinProxyService jellyfin, IProviderRegistry registry, LibraryArtistIndex? links = null)
{
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<(string Backend, string Principal), (DateTimeOffset At, IReadOnlyDictionary<string, string> Names)> listings = new();

    internal V2Provider? ServiceProvider(string? id, V2IdKind kind)
    {
        if (V2Ids.ServiceSource(id, kind) is not { } source) return null;
        var parsed = LocalLibraryService.ParseExternalResource(source);
        if (!parsed.isExternal || parsed.provider is not { Length: > 0 } provider) return null;
        var name = registry.TryGet(provider, out var descriptor) && descriptor != null ? descriptor.DisplayName : provider;
        var url = $"/allstarr/v2/providers/{Uri.EscapeDataString(provider)}/icon";
        return new(provider, name, url, url + "?variant=glyph");
    }

    internal async Task<IReadOnlyList<V2Track>> LinkAsync(HttpContext http, ProtocolExecutionContext execution, IReadOnlyList<V2Track> tracks)
    {
        if (!tracks.Any(track => track.IsExternal)) return tracks;
        var library = await ByNameAsync(http, execution);
        var owner = execution.Actor?.EffectiveUserId;
        // A service artist sharing a library artist's name links to it unless someone said it is another artist.
        string? Answerable(V2Ref artist) => owner != null && links != null &&
            V2Ids.ServiceSource(artist.Id, V2IdKind.Artist) is { } source &&
            LocalLibraryService.ParseExternalResource(source) is { isExternal: true, provider: { } provider, externalId: { } external }
                ? ServiceCatalog.Key(provider, external) : null;
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var artist in tracks.Where(track => track.IsExternal).SelectMany(track => track.Artists.Concat(track.AlbumArtists).Concat(track.Featuring)))
            if (artist.LibraryId == null && Answerable(artist) != null && FuzzyMatcher.NormalizeForMatching(artist.Name) is { Length: > 0 } key &&
                library.ContainsKey(key)) named.TryAdd(key, artist.Name);
        // Every such name's answers in one read. Without them the service artists stay, rather than risk a link someone refused.
        Dictionary<string, HashSet<string>>? refused = null;
        if (named.Count > 0)
            try
            {
                var fixes = await links!.ReadFixesAsync(owner!.Value, named.Values.ToArray(), execution.CancellationToken);
                refused = named.ToDictionary(pair => pair.Key, pair => (fixes.GetValueOrDefault(pair.Value) ?? []).Where(fix => !fix.Same)
                    .Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId)).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            }
            catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested) { }
        V2Ref Link(V2Ref artist)
        {
            if (artist.LibraryId != null) return artist;
            var key = FuzzyMatcher.NormalizeForMatching(artist.Name);
            if (key.Length == 0 || !library.TryGetValue(key, out var libraryId) ||
                Answerable(artist) is { } service && (refused == null || refused[key].Contains(service)))
                return artist with { Provider = ServiceProvider(artist.Id, V2IdKind.Artist) };
            return new V2Ref(V2Ids.Artist(libraryId), artist.Name);
        }
        return tracks.Select(track => !track.IsExternal ? track : track with
        {
            Artists = track.Artists.Select(Link).ToList(),
            AlbumArtists = track.AlbumArtists.Select(Link).ToList(),
            Featuring = track.Featuring.Select(Link).ToList(),
            Album = track.Album is { } album ? album with { Provider = ServiceProvider(album.Id, V2IdKind.Album) } : null
        }).ToList();
    }

    /// <summary>Reads the listener's library artists ahead of a track read that will need them; kept as usual.</summary>
    internal Task WarmAsync(HttpContext http, ProtocolExecutionContext execution) => ByNameAsync(http, execution);

    internal const string SameNameReason = "Same name. No matched song or shared album yet.";

    /// <summary>
    /// For a service artist: the library artist it is proven to be, or the same-named library artist it could be. A
    /// shared album among the albums the page already loaded is proof; a person's "not the same" leaves both empty.
    /// </summary>
    internal async Task<(V2LibraryArtistRef? Library, IReadOnlyList<V2LibraryArtistRef>? CouldBe)> IdentifyAsync(HttpContext http,
        ProtocolExecutionContext execution, string provider, string artistId, string name, IReadOnlyCollection<Models.Domain.Album>? albums)
    {
        if (links == null || execution.Actor?.EffectiveUserId is not { } owner) return (null, null);
        var key = FuzzyMatcher.NormalizeForMatching(name);
        if (key.Length == 0 || !(await ByNameAsync(http, execution)).TryGetValue(key, out var libraryId)) return (null, null);
        string? by;
        try
        {
            var proof = await links.ReadProofAsync(owner, name, execution.CancellationToken);
            var fix = proof.Fixes.FirstOrDefault(item => ServiceCatalog.Same(item.ProviderId, item.ArtistId, provider, artistId));
            if (fix is { Same: false }) return (null, null);
            by = fix != null ? "fix" : proof.Songs.Any(link => ServiceCatalog.Same(link.ProviderId, link.ArtistId, provider, artistId)) ? "songs"
                : proof.Albums.Any(link => ServiceCatalog.Same(link.ProviderId, link.ArtistId, provider, artistId)) ? "albums" : null;
            if (by == null && albums is { Count: > 0 } &&
                await links.ProveByAlbumsAsync(owner, name, provider, artistId, albums, execution.CancellationToken)) by = "albums";
        }
        // Without the saved ties, say nothing rather than suggest one a person refused.
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
        V2Artwork? artwork = null;
        var shown = name;
        try
        {
            var (body, status) = await jellyfin.GetJsonAsync(
                $"Users/{Uri.EscapeDataString(execution.VerifiedBackendPrincipalId)}/Items/{Uri.EscapeDataString(libraryId)}",
                null, http.Request.Headers, execution.CancellationToken);
            using (body)
                if (status == 200 && body != null)
                {
                    if (body.RootElement.TryGetProperty("Name", out var libraryName) && libraryName.GetString() is { Length: > 0 } value) shown = value;
                    artwork = V2ArtworkUrls.For(libraryId, body.RootElement.TryGetProperty("ImageTags", out var tags) &&
                        tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("Primary", out var primary) ? primary.GetString() : null);
                }
        }
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested) { }
        var library = new V2LibraryArtistRef(V2Ids.Artist(libraryId), shown, artwork);
        return by != null ? (library with { By = by }, null) : (null, [library with { Reason = SameNameReason }]);
    }

    // One listing of the listener's library artists, kept briefly; a name two library artists share links to neither.
    private async Task<IReadOnlyDictionary<string, string>> ByNameAsync(HttpContext http, ProtocolExecutionContext execution)
    {
        var key = (execution.BackendInstanceId, execution.VerifiedBackendPrincipalId);
        if (listings.TryGetValue(key, out var kept) && DateTimeOffset.UtcNow - kept.At < Kept) return kept.Names;
        var named = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            var (document, status) = await jellyfin.GetJsonAsync("Artists", new()
            {
                ["userId"] = execution.VerifiedBackendPrincipalId,
                ["Recursive"] = "true",
                ["EnableImages"] = "false",
                ["EnableUserData"] = "false"
            }, http.Request.Headers, execution.CancellationToken);
            using (document)
            {
                if (status == 200 && document?.RootElement.TryGetProperty("Items", out var items) == true && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray())
                    {
                        var id = item.TryGetProperty("Id", out var idValue) ? idValue.GetString() : null;
                        var name = item.TryGetProperty("Name", out var nameValue) ? FuzzyMatcher.NormalizeForMatching(nameValue.GetString() ?? "") : "";
                        if (id == null || name.Length == 0 || id.StartsWith("ext-", StringComparison.Ordinal) || !V2Ids.IsValidSource(id, V2IdKind.Artist)) continue;
                        named[name] = named.ContainsKey(name) ? null : id;
                    }
            }
        }
        // Linking is a convenience: a listing that fails for any reason leaves songs with their service artists.
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested)
        {
            return new Dictionary<string, string>();
        }
        var map = named.Where(item => item.Value != null).ToDictionary(item => item.Key, item => item.Value!, StringComparer.Ordinal);
        listings[key] = (DateTimeOffset.UtcNow, map);
        return map;
    }
}
