using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using allstarr.Core.Protocols;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private async Task<string?> ResolveKnownNativeTrackAsync(string publicId)
    {
        if (_libraryIndex == null) return null;
        var native = await _libraryIndex.ResolveKnownTrackAsync(HttpContext.RequireProtocolExecutionContext(), publicId, HttpContext.RequestAborted);
        return native != null && await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().AllowsAsync(HttpContext, native)
            ? native : null;
    }

    // The library's copy is another file than a service's, so a song a service already began to send goes on from there.
    private async Task<string?> ResolvePlayableNativeTrackAsync(string publicId)
    {
        var streams = HttpContext.RequestServices.GetService<PlaybackDeliveryActivityStore>();
        var context = HttpContext.RequireProtocolExecutionContext();
        if (streams?.ContinuesStream(context, publicId, Request.Headers.Range) == true) return null;
        var native = await ResolveKnownNativeTrackAsync(publicId) ?? await ResolveNamedNativeTrackAsync(publicId);
        if (native != null) streams?.LibraryOpened(context, publicId);
        return native;
    }

    // A play of a song only shown so far, from a service that can't play it, names its recording first, so a copy in
    // the library plays instead of another service's.
    private async Task<string?> ResolveNamedNativeTrackAsync(string publicId)
    {
        var parsed = LocalLibraryService.ParseExternalResource(publicId);
        if (!parsed.isExternal || parsed.type != "song" || parsed.provider is not { } provider || parsed.externalId is not { } external ||
            HttpContext.RequestServices.GetService<IProviderRegistry>() is not { } registry || !RecordingOnlySongs.IsRecordingOnly(registry, provider))
            return null;
        try
        {
            if (await _providerGateway.ResolveRecordingOnlySongAsync(HttpContext.RequireProtocolExecutionContext(), provider, external) == null)
                return null;
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            return null;
        }
        return await ResolveKnownNativeTrackAsync(publicId);
    }

    // A page never waits longer than this for the listener's copies of a service's songs.
    private static readonly TimeSpan LibraryCopyWait = TimeSpan.FromSeconds(3);

    // The songs of a service's album or artist that the listener has are their library copies, as search and the item
    // route read them: the media server's own object, unchanged, so its plays and hearts are the library's and its id is
    // the one copy every route reads. A copy stands in only where the media server returns it to this listener. A lookup
    // that fails or takes too long leaves the list as the service gives it; only a listener who left ends the request.
    private async Task<List<Dictionary<string, object?>>> WithLibraryCopiesAsync(List<Dictionary<string, object?>> rows, CancellationToken cancellationToken)
    {
        var places = rows.Where(_serviceSongs.ContainsKey).ToArray();
        if (_libraryIndex == null || places.Length == 0 ||
            HttpContext.GetProtocolExecutionContext() is not { VerifiedBackendPrincipalId: { Length: > 0 } principal } context) return rows;
        using var library = RequestTiming.Current?.Stage("library");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(LibraryCopyWait);
        IReadOnlyDictionary<string, string> copies;
        Dictionary<string, Dictionary<string, object?>> native;
        try
        {
            copies = await _libraryIndex.ResolveKnownTracksAsync(context, places.Select(row => _serviceSongs[row]).Where(song => !song.IsLocal)
                .Select(MusicSearchService.LibraryLookup).ToArray(), limit.Token);
            if (copies.Count == 0) return rows;
            native = await ReadLibraryCopiesAsync(context, principal, copies.Values.Distinct(JellyfinItemIdComparer.Instance).ToArray(), limit.Token);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is OperationCanceledException or TimeoutException)
        {
            _logger.LogDebug("Library copies of a service's songs were not read in time");
            return rows;
        }
        // A copy stands in for one song. Another place on an album with the same recording stays the service's, so the
        // album keeps its length; an artist's list names a song once.
        var used = new HashSet<string>(JellyfinItemIdComparer.Instance);
        var result = new List<Dictionary<string, object?>>(rows.Count);
        foreach (var row in rows)
        {
            var onAlbum = _albumPlaces.TryGetValue(row, out var place);
            if (!_serviceSongs.TryGetValue(row, out var song) || !copies.TryGetValue(song.Id, out var id) || !native.TryGetValue(id, out var copy))
                result.Add(row);
            else if (used.Add(id))
            {
                if (onAlbum) _albumPlaces[copy] = place;
                result.Add(copy);
            }
            else if (onAlbum) result.Add(row);
        }
        if (_albumPlaces.Count > 0 && used.Count > 0)
        {
            var added = result.Where(_serviceSongs.ContainsKey).ToArray();
            var discs = AlbumSongs.DiscsBeside(result.Except(added).Select(DiscOf), [.. added.Select(DiscOf)]);
            foreach (var (row, disc) in added.Zip(discs)) row["ParentIndexNumber"] = disc;
        }
        return result;
    }

    private static int? DiscOf(Dictionary<string, object?> row) =>
        int.TryParse(JellyfinProviderQuery.Text(row, "ParentIndexNumber"), out var disc) ? disc : null;

    private async Task<Dictionary<string, Dictionary<string, object?>>> ReadLibraryCopiesAsync(ProtocolExecutionContext context, string principal,
        string[] wanted, CancellationToken cancellationToken)
    {
        var cleanOnly = await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().IsActiveAsync(context);
        var native = new Dictionary<string, Dictionary<string, object?>>(JellyfinItemIdComparer.Instance);
        // A long album is asked for in parts, so its ids always fit in an address.
        foreach (var part in wanted.Chunk(100))
        {
            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Ids"] = string.Join(',', part),
                ["Limit"] = part.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["IncludeItemTypes"] = "Audio"
            };
            // The copies carry what the app asked of the album's songs.
            foreach (var name in new[] { "Fields", "EnableUserData", "EnableImages", "ImageTypeLimit", "EnableImageTypes" })
                if (Request.Query[name].ToString() is { Length: > 0 } value) query[name] = value;
            try
            {
                var (document, status) = await _proxyService.GetJsonAsync(JellyfinItemRoutes.Items(principal), query, Request.Headers, cancellationToken);
                using (document)
                {
                    if (status != 200 || document == null || !document.RootElement.TryGetProperty("Items", out var items) ||
                        items.ValueKind != JsonValueKind.Array) continue;
                    CaptureNativeQueryRows(document.RootElement);
                    foreach (var item in items.EnumerateArray())
                        if (item.Deserialize<Dictionary<string, object?>>() is { } row && JellyfinProviderQuery.Text(row, "Type") == "Audio" &&
                            JellyfinProviderQuery.Text(row, "Id") is { Length: > 0 } id &&
                            part.FirstOrDefault(copy => JellyfinItemIdComparer.Instance.Equals(copy, id)) is { } copy &&
                            // For a clean-only listener the row itself must pass the check a single copy's read makes.
                            (!cleanOnly || JsonNode.Parse(item.GetRawText()) is JsonObject read && CleanOnlyProtocolContent.AllowsRow(read, copy, context.Protocol)))
                            native.TryAdd(copy, row);
                }
            }
            // Without the copies the album still lists every song, as the service gives it.
            catch (Exception error) when (error is HttpRequestException or JsonException) { }
        }
        return native;
    }

    // An app that asked for a service song names that song as its media source too. The media server reads that value
    // as one of its own ids and fails on anything else, so a request passed on for the library copy names the copy.
    private string NativeQuery(string nativeId)
    {
        if (!Request.QueryString.HasValue) return "";
        return QueryString.Create(Request.Query.SelectMany(pair => pair.Value.Select(value => new KeyValuePair<string, string?>(pair.Key,
            pair.Key.Equals("MediaSourceId", StringComparison.OrdinalIgnoreCase) && !Guid.TryParse(value, out _) ? nativeId : value)))).Value ?? "";
    }
}
