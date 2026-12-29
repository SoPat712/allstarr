using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;

namespace allstarr.Core.ClientApiV2;

/// <summary>One service artist tied to a library artist, and why.</summary>
public sealed record V2ArtistLink(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases"), Description("The same artist's older id, as search and artist pages use it today.")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("sourceName")] string SourceName,
    [property: JsonPropertyName("by"), Description("`songs` when they share songs (the same ISRC in the library and on the service, or the same songs on `album`), `musicbrainz` when MusicBrainz lists it as the artist's page on that service, `fix` when a person said so.")] string By,
    [property: JsonPropertyName("scope"), Description("For a fix: `household` when an administrator set it for everyone, `you` when it is this listener's own.")] string? Scope)
{
    [JsonPropertyName("album"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On a `songs` link that stands by an album both have with the same songs on it: that album's title, as the library has it. Absent when ISRCs prove the link.")]
    public string? Album { get; init; }

    [JsonPropertyName("albumFrom"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("When the library doesn't have `album`: the name of the service whose artist, already linked to this library artist, has it with the same songs.")]
    public string? AlbumFrom { get; init; }
}

/// <summary>A service artist with the library artist's name that nothing ties to it yet.</summary>
public sealed record V2ArtistCandidate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases"), Description("The same artist's older id, as search and artist pages use it today.")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("sourceName")] string SourceName,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork,
    [property: JsonPropertyName("reason"), Description("What agrees and what is missing, as a short sentence to show.")] string Reason)
{
    [JsonPropertyName("albumCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("How many albums the service lists for the artist.")]
    public int? AlbumCount { get; init; }

    [JsonPropertyName("songCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("Its albums' song counts added up, when the service gives every one.")]
    public int? SongCount { get; init; }

    [JsonPropertyName("genres"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The genres the service gave the artist.")]
    public IReadOnlyList<string>? Genres { get; init; }

    [JsonPropertyName("albums"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("Up to four of its albums on the service, newest first and those without a year last.")]
    public IReadOnlyList<V2AlbumPreview>? Albums { get; init; }

    [JsonPropertyName("inCommon"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("What it shares with the library artist; absent when nothing could be compared.")]
    public V2ArtistInCommon? InCommon { get; init; }
}

public sealed record V2ArtistLinksResponse(
    [property: JsonPropertyName("links"), Description("Service artists shown as this library artist.")] IReadOnlyList<V2ArtistLink> Links,
    [property: JsonPropertyName("notSame"), Description("Service artists someone said are a different act; search keeps them apart.")] IReadOnlyList<V2ArtistLink> NotSame)
{
    [JsonPropertyName("candidates"), Description("Service artists with the same name that nothing ties to this artist: no shared song, no album with the same songs, no page MusicBrainz lists and no answer. " +
        "They could be the same artist; a person decides with the link routes.")]
    public IReadOnlyList<V2ArtistCandidate> Candidates { get; init; } = [];

    [JsonPropertyName("checking"), Description("`true` while Allstarr is still comparing the artist with the services, which usually takes less than a minute. " +
        "Some candidates can turn into links on their own, so read again shortly before asking a person.")]
    public bool Checking { get; init; }
}

public sealed record V2ArtistLinkRequest
{
    [JsonPropertyName("same"), Description("`true`: the same artist. `false`: a different act.")]
    public required bool Same { get; init; }
}

/// <summary>
/// "Same artist" and "Not the same": a person's answer when matched songs could not tie a library artist to a service
/// artist, or tied the wrong one. An administrator's answer covers the whole household and a listener's covers only
/// them; a listener's own answer wins over the household's for that listener.
/// </summary>
public sealed class V2ArtistLinkEndpoints(ILibraryArtistLinks index, JellyfinProxyService jellyfin, IProviderRegistry registry,
    IBackendLibraryAccessResolver libraryAccess, IProtocolProviderGateway providers)
{
    public async Task<V2Result> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string libraryArtistId)
    {
        if (execution.Actor?.EffectiveUserId is not { } owner) return new(401, null);
        if (await LibraryArtistNameAsync(http, execution, libraryArtistId) is not { } name) return new(404, null);
        // The first read of an artist asks the services who answers to the name; a slow answer finishes for the next read.
        try { await index.DiscoverAsync(owner, name, CancellationToken.None).WaitAsync(DiscoverWait, http.RequestAborted); }
        catch (TimeoutException) { }
        return new(200, await ResponseAsync(execution, owner, name, readAlbums: true, http.RequestAborted));
    }

    public async Task<V2Result> SetAsync(HttpContext http, ProtocolExecutionContext execution, string libraryArtistId,
        string serviceArtistId, bool? same)
    {
        if (execution.Actor?.EffectiveUserId is not { } owner) return new(401, null);
        if (!TryServiceArtist(serviceArtistId, out var provider, out var artistId)) return new(400, null);
        if (await LibraryArtistNameAsync(http, execution, libraryArtistId) is not { } name) return new(404, null);
        var authority = same == null ? await libraryAccess.ResolveUserAsync(owner, http.RequestAborted) : null;
        if (same == null && !(authority?.Access.Succeeded == true && authority.Context?.Principal?.IsAdministrator == true))
        {
            // A listener undoes only their own answer; the household's stays, and their own "not the same" overrides it for them.
            var (_, fixes) = await index.ReadPartsAsync(owner, name, http.RequestAborted);
            if (!fixes.Any(fix => !fix.Household && Is(fix, provider, artistId)) && fixes.Any(fix => fix.Household && Is(fix, provider, artistId)))
                return new(403, new ClientApiError("household_fix", "This was set for the whole household. Mark it as not the same to change it for you."));
        }
        if (!await index.SetFixAsync(owner, name, provider, artistId, same, http.RequestAborted)) return new(400, null);
        // An app answering several artists at once sends one answer each; none waits for the services' albums, which the
        // read showed already.
        return new(200, await ResponseAsync(execution, owner, name, readAlbums: false, http.RequestAborted));
    }

    private async Task<V2ArtistLinksResponse> ResponseAsync(ProtocolExecutionContext execution, Guid owner, string name, bool readAlbums,
        CancellationToken token)
    {
        var comparison = await index.ReadComparisonAsync(owner, name, token);
        var proof = comparison.Proof;
        var fixes = proof.Fixes;
        string SourceName(string provider) => registry.TryGet(provider, out var descriptor) ? descriptor!.DisplayName : provider;
        V2ArtistLink Shape(string provider, string artistId, LibraryArtistFix? fix)
        {
            var legacy = ProtocolProviderGateway.ProtocolItemId(new(provider, ProviderResourceKind.Artist, artistId));
            var album = fix != null ? null : proof.Albums.FirstOrDefault(album => ServiceCatalog.Same(album.ProviderId, album.ArtistId, provider, artistId));
            return new(V2Ids.Artist(legacy), [legacy], provider, SourceName(provider), fix != null ? "fix" : proof.By(provider, artistId) ?? "songs",
                fix == null ? null : fix.Household ? "household" : "you")
            {
                Album = album?.Title,
                AlbumFrom = album?.Via is { } via ? SourceName(via) : null
            };
        }
        var tied = proof.Songs.DistinctBy(link => ServiceCatalog.Key(link.ProviderId, link.ArtistId), StringComparer.Ordinal).ToArray();
        var links = LibraryArtistIndex.Apply(tied, fixes).Select(link =>
            Shape(link.ProviderId, link.ArtistId, fixes.FirstOrDefault(fix => fix.Same && Is(fix, link.ProviderId, link.ArtistId)))).ToArray();
        var notSame = fixes.Where(fix => !fix.Same).Select(fix => Shape(fix.ProviderId, fix.ArtistId, fix)).ToArray();
        // One row per service: a service's two sources name the same artist by the same id.
        var settled = tied.Select(link => ServiceCatalog.Key(link.ProviderId, link.ArtistId))
            .Concat(fixes.Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId))).ToHashSet(StringComparer.Ordinal);
        // A service lists an artist once: where one is already tied, its other same-named accounts are not offered, and
        // an untied service offers its first two at most.
        var tiedServices = links.Select(link => ServiceCatalog.Of(link.Source)).ToHashSet(StringComparer.Ordinal);
        var offered = (await index.ReadCandidatesAsync(owner, name, token))
            .Where(candidate => !settled.Contains(ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId)) &&
                !tiedServices.Contains(ServiceCatalog.Of(candidate.ProviderId)))
            .DistinctBy(candidate => ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId), StringComparer.Ordinal)
            .GroupBy(candidate => ServiceCatalog.Of(candidate.ProviderId), StringComparer.Ordinal).SelectMany(service => service.Take(CandidatesPerService))
            .ToArray();
        // An artist the library has little of shares more with one of its linked service artists, whose albums are read as well.
        var linked = offered.Length == 0 ? null : LibraryArtistIndex.Apply(tied, fixes).FirstOrDefault(link => !ServiceCatalog.TakesUploads(link.ProviderId));
        var albums = readAlbums ? await AlbumsAsync(execution, linked == null ? offered : [.. offered, new(linked.ProviderId, linked.ArtistId, name, 0, [], true)], token)
            : new List<Album>?[offered.Length];
        var linkedAlbums = linked == null || !readAlbums ? null : albums[^1];
        var candidates = offered.Select((candidate, at) =>
        {
            var legacy = ProtocolProviderGateway.ProtocolItemId(new(candidate.ProviderId, ProviderResourceKind.Artist, candidate.ArtistId));
            var found = albums[at];
            return new V2ArtistCandidate(V2Ids.Artist(legacy), [legacy], candidate.ProviderId, SourceName(candidate.ProviderId), candidate.Name,
                V2ArtworkUrls.For(legacy, JellyfinItemArtwork.PrimaryImageTag(legacy, false)), CandidateReason)
            {
                AlbumCount = found?.Count ?? candidate.AlbumCount,
                SongCount = V2ArtistComparison.SongCount(found),
                Genres = candidate.Genres is { Count: > 0 } genres ? genres : null,
                Albums = found == null ? null : V2ArtistComparison.Newest(name, found),
                InCommon = V2ArtistComparison.InCommon(name, comparison.AlbumTitles, found,
                    comparison.SharedSongs(candidate.ProviderId, candidate.ArtistId), comparison.GuestAlbums, linkedAlbums == null ? null :
                    (linked!.ProviderId, SourceName(linked.ProviderId), linkedAlbums))
            };
        }).ToArray();
        // Where anyone can upload, nothing but a person's answer settles it, so there is nothing to wait for.
        var checking = (offered.Length == 0 || offered.Any(candidate => !ServiceCatalog.TakesUploads(candidate.ProviderId))) &&
            await index.IsCheckingAsync(owner, name, token);
        return new(links, notSame) { Candidates = candidates, Checking = checking };
    }

    /// <summary>
    /// Each offered artist's albums on its service, read side by side for a person comparing it with the library artist.
    /// An artist whose albums are not back within the wait is offered without them; the service's answer is still kept
    /// by the provider gateway's metadata cache for the next read. An empty list says nothing, so it counts as unread.
    /// </summary>
    private async Task<List<Album>?[]> AlbumsAsync(ProtocolExecutionContext execution, IReadOnlyList<LibraryArtistEvidence> offered,
        CancellationToken token)
    {
        var result = new List<Album>?[offered.Count];
        if (offered.Count == 0) return result;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        var lookup = V2AutoplayReader.Bounded(execution, execution.Deadline, wait.Token);
        var reads = offered.Select(candidate => Task.Run(() => providers.GetArtistAlbumsAsync(lookup, candidate.ProviderId, candidate.ArtistId),
            wait.Token)).ToArray();
        try { await Task.WhenAll(reads).WaitAsync(AlbumsWait, token); }
        // A service that is slow or failing leaves its artist without albums; the others keep theirs.
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
        finally { await wait.CancelAsync(); }
        for (var at = 0; at < reads.Length; at++)
        {
            if (reads[at].IsCompletedSuccessfully) result[at] = reads[at].Result is { Count: > 0 } albums ? albums : null;
            // Reads still under way end with the wait; their failures are seen here so they are not left unobserved.
            else _ = reads[at].ContinueWith(static read => { _ = read.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return result;
    }

    internal const string CandidateReason = "Same name. No shared songs yet.";
    private const int CandidatesPerService = 2;
    private static readonly TimeSpan DiscoverWait = TimeSpan.FromSeconds(3);
    // Long enough for a service that answers normally, short enough that a slow one does not hold the sheet.
    private static readonly TimeSpan AlbumsWait = TimeSpan.FromSeconds(2);

    private static bool Is(LibraryArtistFix fix, string provider, string artistId) =>
        ServiceCatalog.Same(fix.ProviderId, fix.ArtistId, provider, artistId);

    // The library side is a media server artist; its name is what links are kept under.
    private async Task<string?> LibraryArtistNameAsync(HttpContext http, ProtocolExecutionContext execution, string libraryArtistId)
    {
        if (!V2Ids.TryDecode(libraryArtistId, V2IdKind.Artist, out var id) || id.Source is not { } source ||
            source.StartsWith("ext-", StringComparison.Ordinal)) return null;
        var (body, status) = await jellyfin.GetJsonAsync(
            JellyfinItemRoutes.Item(execution.VerifiedBackendPrincipalId, source),
            null, http.Request.Headers, http.RequestAborted);
        using (body)
        {
            if (status != 200 || body == null || !body.RootElement.TryGetProperty("Type", out var type) || type.GetString() != "MusicArtist" ||
                !body.RootElement.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String) return null;
            return name.GetString();
        }
    }

    private bool TryServiceArtist(string serviceArtistId, out string provider, out string artistId)
    {
        provider = artistId = "";
        if (!V2Ids.TryDecode(serviceArtistId, V2IdKind.Artist, out var id) || id.Source is not { } source) return false;
        var parsed = LocalLibraryService.ParseExternalResource(source);
        if (!parsed.isExternal || parsed.type != "artist" || string.IsNullOrWhiteSpace(parsed.provider) || string.IsNullOrWhiteSpace(parsed.externalId))
            return false;
        provider = registry.ResolveProviderId(AppleMusicClient.NormalizeProviderId(parsed.provider));
        artistId = parsed.externalId;
        return true;
    }
}
