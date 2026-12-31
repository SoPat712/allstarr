using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Caching;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Common;
using allstarr.Services.Local;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApiV2;

public sealed record AlbumReviewService(
    [property: JsonPropertyName("providerId")] string ProviderId,
    [property: JsonPropertyName("providerName")] string ProviderName,
    [property: JsonPropertyName("albumId")] string AlbumId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("year")] int? Year,
    [property: JsonPropertyName("songCount")] int? SongCount,
    [property: JsonPropertyName("imageUrl")] string ImageUrl,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonPropertyName("onlyHere"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<V2AlbumDifference>? OnlyHere = null,
    [property: JsonPropertyName("onlyThere"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<V2AlbumDifference>? OnlyThere = null);

public sealed record AlbumReviewRow(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("year")] int? Year,
    [property: JsonPropertyName("songCount")] int? SongCount,
    [property: JsonPropertyName("imageUrl")] string? ImageUrl,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("checkedAt")] DateTimeOffset? CheckedAt,
    [property: JsonPropertyName("services")] IReadOnlyList<AlbumReviewService> Services)
{
    // The album's MusicBrainz release, which an answer is kept under as well.
    internal string? Release { get; init; }
}

public sealed record AlbumReviewCounts(
    [property: JsonPropertyName("needsLook")] int NeedsLook,
    [property: JsonPropertyName("linked")] int Linked,
    [property: JsonPropertyName("decided")] int Decided,
    [property: JsonPropertyName("apart")] int Apart,
    [property: JsonPropertyName("unchecked")] int Unchecked,
    [property: JsonPropertyName("all")] int All);

public sealed record AlbumReviewPage(
    [property: JsonPropertyName("counts")] AlbumReviewCounts Counts,
    [property: JsonPropertyName("albums")] IReadOnlyList<AlbumReviewRow> Albums,
    [property: JsonPropertyName("nextCursor")] string? NextCursor,
    [property: JsonPropertyName("checking")] bool Checking = false,
    [property: JsonPropertyName("problem"), Description("Why the last check stopped before it was done.")] string? Problem = null);

/// <summary>
/// The library's albums beside the service albums they are, for the dashboard. What a check found is saved per album, so the
/// list asks no service; people's answers stay with <see cref="LibraryAlbumLinks"/>.
/// </summary>
public sealed class LibraryAlbumReview(IDbContextFactory<AllstarrDbContext> factory, V2LibraryAlbums versions, V2AlbumEndpoints albums,
    V2TrackReader tracks, LibraryAlbumLinks links, IBackendLibraryAccessResolver access, IBackendLibraryPermissionSource permissions,
    AlbumPlaceSuggestions suggestions, IApplicationCache cache, IPlatformClock clock, IServiceProvider services)
{
    private const string Kind = "library-album-review";
    // Nobody waits on a check, so every service gets the time an album page doesn't have.
    private static readonly TimeSpan SearchWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CheckTime = TimeSpan.FromSeconds(50);
    // A linked album is looked at again now and then: services add and drop releases.
    private static readonly TimeSpan LinkedFor = TimeSpan.FromDays(30);
    // An album not found while a service didn't answer gets another chance, but not at every visit: a service may stay broken.
    private static readonly TimeSpan PartialFor = TimeSpan.FromDays(1);

    private sealed record LibraryAlbum(string Id, string Title, string Artist, int? Year, int? Songs, string? ImageUrl, string? Release = null);
    private sealed record SavedAlbum(string ProviderId, string AlbumId, string ProviderName, string Title, int? Year, int? Songs, string? Reason,
        IReadOnlyList<V2AlbumDifference>? OnlyHere = null, IReadOnlyList<V2AlbumDifference>? OnlyThere = null);
    /// <param name="Failed">The album could not be checked at all; it still counts as never checked.</param>
    /// <param name="Partial">Not every service answered, so what isn't here may still exist.</param>
    private sealed record Saved(string Album, DateTimeOffset At, SavedAlbum[] Links, SavedAlbum[] Candidates, bool Failed = false, bool Partial = false);
    private sealed record Cursor(string Scope, string Title, string Id);

    public async Task<AlbumReviewPage> ListAsync(ProtocolExecutionContext context, string filter, string? q, string? cursor, int limit, CancellationToken token)
    {
        if (filter is not ("needs-look" or "linked" or "decided" or "apart" or "all") || limit is < 1 or > 100 || q?.Length > 300)
            throw new ArgumentException("The album filter, search, or limit is invalid.");
        var query = FuzzyMatcher.NormalizeForMatching(q ?? "");
        var scope = CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new { context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, filter, query }));
        Cursor? after = null;
        if (cursor != null)
        {
            try { after = JsonSerializer.Deserialize<Cursor>(WebEncoders.Base64UrlDecode(cursor)); }
            catch (Exception error) when (error is FormatException or JsonException) { throw new ArgumentException("The album cursor is invalid."); }
            if (after == null || after.Scope != scope) throw new ArgumentException("The album cursor is invalid.");
        }
        var library = (await ReadLibraryAsync(context, token)).Where(album =>
            FuzzyMatcher.NormalizeForMatching($"{album.Title} {album.Artist}").Contains(query, StringComparison.Ordinal)).ToArray();
        var saved = await ReadSavedAsync(context, null, token);
        var releases = library.ToDictionary(album => album.Id, album => album.Release, StringComparer.Ordinal);
        var answers = await links.ReadAsync(context, [.. releases.Keys], token, releases.GetValueOrDefault);
        var rows = library.Select(album => Shape(album, saved.GetValueOrDefault(LibraryAlbumLinks.IdKey(album.Id)), answers.GetValueOrDefault(album.Id))).ToArray();
        int Count(string status) => rows.Count(row => row.Status == status);
        var page = rows.Where(row => filter == "all" || row.Status == filter).Select(row => (Row: row, Sort: FuzzyMatcher.NormalizeForMatching(row.Title)))
            .OrderBy(item => item.Sort, StringComparer.Ordinal).ThenBy(item => item.Row.Id, StringComparer.Ordinal)
            .SkipWhile(item => after != null && (string.CompareOrdinal(item.Sort, after.Title) is var order && (order < 0 || order == 0 && string.CompareOrdinal(item.Row.Id, after.Id) <= 0)))
            .Take(limit + 1).ToArray();
        return new(new(Count("needs-look"), Count("linked"), Count("decided"), Count("apart"), rows.Count(row => row.CheckedAt == null), rows.Length),
            [.. page.Take(limit).Select(item => item.Row)], page.Length <= limit ? null
                : WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new Cursor(scope, page[limit - 1].Sort, page[limit - 1].Row.Id))));
    }

    /// <summary>One library album; one that was never checked is checked now.</summary>
    public async Task<AlbumReviewRow?> DetailAsync(ProtocolExecutionContext context, string id, CancellationToken token)
    {
        if ((await ReadLibraryAsync(context, token)).FirstOrDefault(item => LibraryAlbumLinks.IdKey(item.Id) == LibraryAlbumLinks.IdKey(id)) is not { } album) return null;
        var key = LibraryAlbumLinks.IdKey(album.Id);
        var saved = (await ReadSavedAsync(context, key, token)).GetValueOrDefault(key) is { Failed: false } known ? known : await CheckAsync(context, album.Id, false, token);
        return Shape(album, saved, (await links.ReadAsync(context, [album.Id], token, _ => album.Release)).GetValueOrDefault(album.Id));
    }

    /// <summary>The albums a check that began at <paramref name="since"/> still has to look at, and in <c>Done</c> how many it has looked at.</summary>
    internal async Task<(IReadOnlyList<string> Left, int Done)> DueAsync(ProtocolExecutionContext context, DateTimeOffset since, bool newOnly, CancellationToken token)
    {
        var library = await ReadLibraryAsync(context, token);
        var saved = await ReadSavedAsync(context, null, token);
        var known = library.Select(album => (album.Id, Saved: saved.GetValueOrDefault(LibraryAlbumLinks.IdKey(album.Id)))).ToArray();
        return ([.. known.Where(item => item.Saved is not { } last || last.At < since && (last.Failed || (last.Links.Length == 0
                ? !newOnly || last.Partial && last.At < since - PartialFor : !newOnly && last.At < since - LinkedFor)))
            .OrderBy(item => item.Saved != null).ThenBy(item => item.Id, StringComparer.Ordinal).Select(item => item.Id)],
            known.Count(item => item.Saved?.At >= since));
    }

    internal async Task CheckOneAsync(ProtocolExecutionContext context, string id, CancellationToken token) => await CheckAsync(context, id, true, token);

    // Compares the album's songs with the services' the way its page in an app does, and saves what that says.
    private async Task<Saved> CheckAsync(ProtocolExecutionContext context, string id, bool barcodes, CancellationToken token)
    {
        V2AlbumLinksResponse? found = null;
        var search = new AlbumSearchReport { ReadBarcodes = barcodes };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(CheckTime);
        try
        {
            var bounded = V2AutoplayReader.Bounded(context, DateTimeOffset.UtcNow + CheckTime, stop.Token);
            var http = await RequestAsync(bounded, stop.Token);
            if (await albums.LibraryAlbumAsync(http, bounded, id) is { } own)
            {
                if (own.Album.MusicBrainz is { } ids) await links.KeepByReleaseAsync(bounded, id, ids.Release, stop.Token);
                found = await versions.LinksAsync(http, bounded, albums, tracks, id, own.Album, SearchWait, search);
            }
        }
        // An album that can't be read now keeps what was found before and doesn't hold up the others.
        catch (Exception error) when (!token.IsCancellationRequested && error is OperationCanceledException or HttpRequestException or TimeoutException or JsonException) { }
        SavedAlbum[] Keep(IEnumerable<V2AlbumTwinRef> items) => [.. items.Select(item =>
            V2Ids.ServiceSource(item.Id, V2IdKind.Album) is { } source && LocalLibraryService.ParseExternalResource(source) is { isExternal: true, provider: { } provider, externalId: { } albumId }
                ? new SavedAlbum(provider, albumId, item.Provider?.Name ?? provider, item.Title, item.Year, item.SongCount, item.Reason, item.OnlyHere, item.OnlyThere) : null).OfType<SavedAlbum>()];
        var album = LibraryAlbumLinks.IdKey(id);
        // A service that is down says nothing about the album, so a check it spoilt takes nothing away.
        var failed = found == null || !search.Searched;
        var before = failed || !search.Complete ? (await ReadSavedAsync(context, album, token)).GetValueOrDefault(album) : null;
        // What someone answered is no finding of the check: taken back, the album is a question again.
        var linked = Keep(found?.Links.Where(item => item.Scope == null) ?? []);
        var open = Keep((found?.Candidates ?? []).Concat(found?.Links.Where(item => item.Scope != null) ?? []).Concat(found?.NotSame ?? []));
        // Only of a service that gave nothing this time; the others' newer answers stand.
        SavedAlbum[] Still(SavedAlbum[]? items) => [.. (items ?? []).Where(item => !linked.Concat(open).Any(now => now.ProviderId == item.ProviderId))];
        var (oldLinks, oldOpen) = (Still(before?.Links), Still(before?.Candidates));
        var saved = new Saved(album, clock.UtcNow, [.. linked, .. oldLinks], [.. open, .. oldOpen],
            Failed: failed && linked.Length + open.Length == 0 && before is null or { Failed: true }, Partial: !search.Complete);
        await using var db = await factory.CreateDbContextAsync(token);
        var key = Key(context, album);
        var owner = context.RequireActor().EffectiveUserId!.Value;
        var previous = await AllstarrSnapshots.LatestAsync(db, owner, Kind, key, token);
        await AllstarrSnapshots.SaveAsync(db, context, Kind, key, saved, "check", previous, clock.UtcNow, token);
        // Only the newest finding is ever read.
        if (previous != null)
            await db.ExternalMetadataSnapshots.Where(item => item.OwnerUserId == owner && item.ProviderId == "allstarr" && item.ResourceKind == Kind &&
                item.ExternalIdHash == key && item.SnapshotVersion <= previous.SnapshotVersion).ExecuteDeleteAsync(token);
        await suggestions.SuggestAsync(context, search.SamePlaces, token);
        return saved;
    }

    private static string Key(ProtocolExecutionContext context, string album) =>
        CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new { context.Protocol, context.BackendInstanceId, Album = album }));

    private async Task<IReadOnlyDictionary<string, Saved>> ReadSavedAsync(ProtocolExecutionContext context, string? album, CancellationToken token)
    {
        var owner = context.RequireActor().EffectiveUserId!.Value;
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner && item.ProviderId == "allstarr" && item.ResourceKind == Kind &&
            item.BackendInstanceId == context.BackendInstanceId);
        if (album != null)
        {
            var key = Key(context, album);
            rows = rows.Where(item => item.ExternalIdHash == key);
        }
        var result = new Dictionary<string, Saved>(StringComparer.Ordinal);
        foreach (var payload in await rows.OrderBy(item => item.SnapshotVersion).Select(item => item.PayloadJson).ToArrayAsync(token))
            try
            {
                if (JsonSerializer.Deserialize<Saved>(payload) is { Album: { Length: > 0 } id, Links: not null, Candidates: not null } saved) result[id] = saved;
            }
            // One that can't be read counts as never checked.
            catch (JsonException) { }
        return result;
    }

    private static AlbumReviewRow Shape(LibraryAlbum album, Saved? saved, IReadOnlyList<LibraryAlbumFix>? answers)
    {
        answers ??= [];
        AlbumReviewService Service(SavedAlbum item, string state)
        {
            var fix = answers.FirstOrDefault(answer => answer.Covers(item.ProviderId, item.AlbumId));
            return new(item.ProviderId, item.ProviderName, item.AlbumId, item.Title, item.Year, item.Songs,
                $"/api/admin/releases/artwork/{Uri.EscapeDataString(item.ProviderId)}/{Uri.EscapeDataString(item.AlbumId)}",
                fix == null ? state : fix.Same ? "same" : "not-same", fix == null ? null : fix.Household ? "household" : "you", fix == null ? item.Reason : null,
                fix == null ? item.OnlyHere : null, fix == null ? item.OnlyThere : null);
        }
        var listed = (saved?.Links ?? []).Select(item => Service(item, "songs")).Concat((saved?.Candidates ?? []).Select(item => Service(item, "candidate"))).ToList();
        // An answer given in an app about a release no check has seen goes by the library album's title.
        listed.AddRange(answers.Where(fix => !listed.Any(item => fix.Covers(item.ProviderId, item.AlbumId)))
            .Select(fix => Service(new(fix.ProviderId, fix.AlbumId, fix.ProviderId, album.Title, null, null, null), "candidate")));
        return new(album.Id, album.Title, album.Artist, album.Year, album.Songs, album.ImageUrl, ArtistReviewRow.StatusFor(listed.Select(item => item.State)),
            saved is { Failed: false } ? saved.At : null, listed)
        { Release = album.Release };
    }

    // The server's own media-server credentials stand in for a listener's request, as in the recap warm-up.
    private async Task<HttpContext> RequestAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        using var authentication = await permissions.CreateRequestAsync(context, token) ?? throw new UnauthorizedAccessException();
        var http = new DefaultHttpContext { RequestServices = services };
        foreach (var header in authentication.Headers) http.Request.Headers[header.Key] = header.Value.ToArray();
        return http;
    }

    private async Task<IReadOnlyList<LibraryAlbum>> ReadLibraryAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        var allowed = await access.ResolveAsync(context, token);
        if (!allowed.Succeeded) throw new BackendLibraryAccessException(allowed);
        var key = "album-review:library:" + CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new { context.BackendInstanceId, context.VerifiedBackendPrincipalId, allowed.LibraryIds }));
        if (await cache.GetAsync<LibraryAlbum[]>(key) is { } kept) return kept;
        var http = await RequestAsync(context, token);
        var found = new Dictionary<string, LibraryAlbum>(StringComparer.Ordinal);
        foreach (var library in allowed.LibraryIds)
            for (var offset = 0; ; offset += 500)
            {
                using var document = await albums.LibraryAsync(http, context, new()
                {
                    ["parentId"] = library,
                    ["includeItemTypes"] = "MusicAlbum",
                    ["recursive"] = "true",
                    ["fields"] = "ChildCount,ProviderIds",
                    ["sortBy"] = "SortName",
                    ["limit"] = "500",
                    ["startIndex"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }) ?? throw new HttpRequestException("Library albums are unavailable.");
                var items = V2AlbumEndpoints.LibraryAlbums(document);
                foreach (var item in items)
                    if (V2Ids.LibrarySource(item.Id, V2IdKind.Album) is { } id && !string.IsNullOrWhiteSpace(item.Title))
                        found.TryAdd(id, new(id, item.Title, string.Join(", ", item.Artists.Select(artist => artist.Name)), item.Year, item.SongCount,
                            item.Artwork == null ? null : $"/api/admin/downloads/artwork/{Uri.EscapeDataString(id)}", item.MusicBrainz?.Release));
                if (V2AlbumEndpoints.Items(document).Count() < 500) break;
            }
        LibraryAlbum[] result = [.. found.Values];
        await cache.SetAsync(key, result, TimeSpan.FromMinutes(2));
        return result;
    }
}
