using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Capabilities;
using allstarr.Models.Domain;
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
        var url = $"/allstarr/v1/providers/{Uri.EscapeDataString(provider)}/icon";
        return new(provider, name, url, url + "?variant=glyph");
    }

    internal bool IsExtension(string providerId) =>
        registry.TryGet(providerId, out var descriptor) && descriptor?.Origin == ProviderOrigin.Extension;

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

    internal const string SameNameReason = "Same name. No shared songs yet.";

    /// <summary>
    /// For a service artist: the library artist it is proven to be, or the same-named library artist it could be. Only
    /// shared songs, MusicBrainz (the same artist id on both, or its list of the artist's pages) or a person's answer prove it, and reading the page never
    /// saves a link; a person's "not the same" leaves both empty, and so do two different MusicBrainz artist ids. A
    /// library artist it could be comes with what a person compares the two by; the service artist's albums are
    /// compared only when the page loaded them (<paramref name="serviceAlbums"/>).
    /// </summary>
    /// <param name="musicBrainz">The MusicBrainz artist id the service gives its artist, when it gives one.</param>
    internal async Task<(V2LibraryArtistRef? Library, IReadOnlyList<V2LibraryArtistRef>? CouldBe)> IdentifyAsync(HttpContext http,
        ProtocolExecutionContext execution, string provider, string artistId, string name, V2AlbumEndpoints? albums = null,
        IReadOnlyCollection<Album>? serviceAlbums = null, Guid? musicBrainz = null)
    {
        if (links == null || execution.Actor?.EffectiveUserId is not { } owner) return (null, null);
        var key = FuzzyMatcher.NormalizeForMatching(name);
        if (key.Length == 0 || !(await ByNameAsync(http, execution)).TryGetValue(key, out var libraryId)) return (null, null);
        string? by;
        LibraryArtistComparison comparison;
        LibraryArtistFix? fix;
        try
        {
            comparison = await links.ReadComparisonAsync(owner, name, execution.CancellationToken);
            var proof = comparison.Proof;
            fix = proof.Fixes.FirstOrDefault(item => ServiceCatalog.Same(item.ProviderId, item.ArtistId, provider, artistId));
            if (fix is { Same: false }) return (null, null);
            by = proof.By(provider, artistId);
        }
        // Without the saved ties, say nothing rather than suggest one a person refused.
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
        // The library artist itself and, when it is only a possibility, its newest albums, read side by side.
        var itemRead = LibraryArtistAsync(http, execution, libraryId);
        var albumsRead = by == null && albums != null ? LibraryAlbumsAsync(http, execution, albums, libraryId)
            : Task.FromResult<(IReadOnlyList<V2AlbumSummary>? Albums, int? Count)>((null, null));
        await Task.WhenAll(itemRead, albumsRead);
        var (shown, artwork, genres, libraryMusicBrainz) = await itemRead;
        // Both sides naming a MusicBrainz artist settles it either way, unless a person already answered.
        if (fix == null && ArtistMusicBrainzIds.Same(libraryMusicBrainz, musicBrainz) is { } sameAct)
        {
            if (!sameAct) return (null, null);
            by ??= "musicbrainz";
        }
        var library = new V2LibraryArtistRef(V2Ids.Artist(libraryId), shown ?? name, artwork);
        if (by != null) return (library with { By = by }, null);
        var (newest, albumCount) = await albumsRead;
        return (null, [library with
        {
            Reason = SameNameReason,
            AlbumCount = albumCount ?? comparison.AlbumTitles?.Count,
            SongCount = comparison.SongCount,
            Genres = genres is { Count: > 0 } ? genres : null,
            Albums = newest == null ? null : V2ArtistComparison.Newest(newest.Select(V2ArtistComparison.Preview)),
            InCommon = V2ArtistComparison.InCommon(name, comparison.AlbumTitles, serviceAlbums, comparison.SharedSongs(provider, artistId),
                comparison.GuestAlbums)
        }]);
    }

    /// <summary>
    /// The service artists proven to be a library artist, each with why: a person's answer (<c>fix</c>), songs with the
    /// same ISRC or an album with the same songs on both sides (<c>songs</c>), or a page MusicBrainz lists for the artist or a
    /// same-named service artist carrying the library artist's MusicBrainz artist id (<c>musicbrainz</c>). A service artist a
    /// person refused, or one whose MusicBrainz artist id differs from the library's, is left out even when songs tie it.
    /// Also whether the artist was never compared with the services, or so long ago that it is worth doing again.
    /// </summary>
    internal async Task<(IReadOnlyList<ArtistServiceLink> Links, bool Due)> ServiceArtistsAsync(ProtocolExecutionContext execution, string name, Guid? musicBrainz,
        IProtocolProviderGateway providers)
    {
        if (links == null || execution.Actor?.EffectiveUserId is not { } owner) return ([], false);
        var token = execution.CancellationToken;
        LibraryArtistProof proof;
        IReadOnlyList<LibraryArtistEvidence> candidates = [];
        try
        {
            proof = await links.ReadProofAsync(owner, name, token);
            if (musicBrainz != null)
                candidates = (await links.ReadReviewAsync(owner, [name], token)).GetValueOrDefault(name)?.Candidates ?? [];
        }
        // Without the saved ties the page shows the library alone rather than a link someone may have refused.
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return ([], false); }
        var settled = proof.Fixes.Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId)).ToHashSet(StringComparer.Ordinal);
        var found = proof.Fixes.Where(fix => fix.Same).Select(fix => new ArtistServiceLink(fix.ProviderId, fix.ArtistId, "fix")).ToList();
        async Task<bool?> SameActAsync(string provider, string artistId)
        {
            if (musicBrainz == null) return null;
            try
            {
                return ArtistMusicBrainzIds.Same(musicBrainz,
                    ArtistMusicBrainzIds.Of((await providers.GetStoredArtistAsync(execution, provider, artistId))?.ProviderIds));
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
        }
        foreach (var link in proof.Songs)
        {
            var by = proof.By(link.ProviderId, link.ArtistId) ?? "songs";
            // A page MusicBrainz lists is the same act already, so the service isn't asked for its id.
            if (settled.Add(ServiceCatalog.Key(link.ProviderId, link.ArtistId)) &&
                (by == "musicbrainz" || await SameActAsync(link.ProviderId, link.ArtistId) != false))
                found.Add(new(link.ProviderId, link.ArtistId, by));
        }
        foreach (var candidate in candidates.Take(MusicBrainzCandidates))
            if (!settled.Contains(ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId)) &&
                await SameActAsync(candidate.ProviderId, candidate.ArtistId) == true &&
                settled.Add(ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId)))
                found.Add(new(candidate.ProviderId, candidate.ArtistId, "musicbrainz"));
        return (await ListenerArtistSources.OwnAsync(providers, execution, found),
            proof.Songs.Count == 0 && found.Count == 0 || !(DateTimeOffset.UtcNow - proof.MusicBrainzAskedAt < LibraryArtistIndex.PagesFor));
    }

    private const int MusicBrainzCandidates = 8;

    // The library artist's name, picture, genres and MusicBrainz artist id as the media server has them; nothing when
    // it does not answer.
    private async Task<(string? Name, V2Artwork? Artwork, IReadOnlyList<string>? Genres, Guid? MusicBrainz)> LibraryArtistAsync(HttpContext http,
        ProtocolExecutionContext execution, string libraryId)
    {
        try
        {
            var (body, status) = await jellyfin.GetJsonAsync(
                JellyfinItemRoutes.Item(execution.VerifiedBackendPrincipalId, libraryId),
                null, http.Request.Headers, execution.CancellationToken);
            using (body)
            {
                if (status != 200 || body == null) return (null, null, null, null);
                var root = body.RootElement;
                return (root.TryGetProperty("Name", out var libraryName) && libraryName.ValueKind == JsonValueKind.String &&
                        libraryName.GetString() is { Length: > 0 } value ? value : null,
                    V2ArtworkUrls.For(libraryId, root.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object &&
                        tags.TryGetProperty("Primary", out var primary) ? primary.GetString() : null),
                    V2ArtistEndpoints.Genres(root), V2ArtistEndpoints.MusicBrainz(root));
            }
        }
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested)
        {
            return (null, null, null, null);
        }
    }

    // The library artist's newest albums and how many it has, as its own page lists them; nothing when the media server
    // does not answer, so the comparison falls back to what the library index knows.
    private static async Task<(IReadOnlyList<V2AlbumSummary>? Albums, int? Count)> LibraryAlbumsAsync(HttpContext http,
        ProtocolExecutionContext execution, V2AlbumEndpoints albums, string libraryId)
    {
        try
        {
            using var document = await albums.LibraryAsync(http, execution, new()
            {
                ["albumArtistIds"] = libraryId,
                ["includeItemTypes"] = "MusicAlbum",
                ["recursive"] = "true",
                ["sortBy"] = "ProductionYear,SortName",
                ["sortOrder"] = "Descending,Ascending",
                ["limit"] = "4"
            });
            if (document == null) return (null, null);
            var shown = V2AlbumEndpoints.LibraryAlbums(document);
            return (shown, document.RootElement.TryGetProperty("TotalRecordCount", out var total) && total.TryGetInt32(out var count) && count >= shown.Count
                ? count : null);
        }
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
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
