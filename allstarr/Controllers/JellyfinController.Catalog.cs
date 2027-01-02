using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private async Task<IActionResult?> TryReadNativeCatalogAsync(
        string? artistIds, string? parentId, string? includeItemTypes, string? userId)
    {
        var artistAlbums = !string.IsNullOrWhiteSpace(artistIds) && !artistIds.Contains(',') &&
                           string.Equals(includeItemTypes, "MusicAlbum", StringComparison.OrdinalIgnoreCase);
        var albumSongs = string.IsNullOrWhiteSpace(artistIds) && !string.IsNullOrWhiteSpace(parentId) &&
                         (string.IsNullOrWhiteSpace(includeItemTypes) ||
                          string.Equals(includeItemTypes, "Audio", StringComparison.OrdinalIgnoreCase));
        if (!artistAlbums && !albumSongs) return null;
        var parent = artistAlbums ? artistIds! : parentId!;
        var context = HttpContext.RequireProtocolExecutionContext();
        // ArtistIds is an explicit artist relation. ParentId alone does not identify an album.
        if (albumSongs && (parent == _settings.LibraryId ||
            _virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(parent) ||
            await _cache.GetStringAsync(NativeCatalogTypeKey(parent)) != "MusicAlbum")) return null;
        var endpoint = userId == null ? $"Items{Request.QueryString}" : JellyfinItemRoutes.Items(userId, Request.QueryString.Value);
        var unfiltered = IsUnfilteredNativeCatalogView(artistAlbums ? parent : null);
        var upstreamTask = _proxyService.SendPassthroughResponseAsync(
            Request, endpoint, HttpContext.RequestAborted, readHere: unfiltered);
        using var detailCancellation = albumSongs && unfiltered
            ? CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted) : null;
        var detailTask = albumSongs && unfiltered ? _proxyService.GetJsonAsync(
            JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, parent),
            null, Request.Headers, detailCancellation!.Token) : null;
        HttpResponseMessage? upstream = null;
        try
        {
            upstream = await upstreamTask;
            if (!unfiltered) return new ProtocolRelayResponseResult(upstream);
            if (!upstream.IsSuccessStatusCode) return new ProtocolRelayResponseResult(upstream);
            var bytes = await upstream.Content.ReadAsByteArrayAsync(HttpContext.RequestAborted);
            using var snapshot = JsonDocument.Parse(bytes);
            CaptureNativeQueryRows(snapshot.RootElement);
            var envelope = JsonNode.Parse(bytes) as JsonObject;
            if (envelope?["Items"] is not JsonArray original) return new ProtocolRelayResponseResult(upstream);
            var (detail, status) = await (detailTask ?? _proxyService.GetJsonAsync(
                JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, parent),
                null, Request.Headers));
            detailTask = null;
            using (detail)
            {
                var expectedType = artistAlbums ? "MusicArtist" : "MusicAlbum";
                if (status != 200 || detail == null ||
                    !detail.RootElement.TryGetProperty("Type", out var type) || type.GetString() != expectedType ||
                    !detail.RootElement.TryGetProperty("Name", out var name))
                    return new ProtocolRelayResponseResult(upstream);
                var owned = await ReadAllNativeCatalogRowsAsync(endpoint, envelope, original);
                if (owned == null) return new ProtocolRelayResponseResult(upstream);
                var titles = owned.Select(row => row["Name"]?.GetValue<string>() ?? "").ToArray();
                var merge = HttpContext.RequestServices.GetService<MusicCatalogMerge>() ?? new MusicCatalogMerge(_providerGateway);
                var additions = new List<Dictionary<string, object?>>();
                if (artistAlbums)
                {
                    var nativeAlbums = owned.Select(row => NativeAlbumMetadata(row.Deserialize<Dictionary<string, object?>>() ?? []))
                        .ToArray();
                    foreach (var nativeAlbum in nativeAlbums)
                        if (string.IsNullOrWhiteSpace(nativeAlbum.Artist)) nativeAlbum.Artist = name.GetString() ?? "";
                    foreach (var album in await merge.MissingArtistAlbumsAsync(context, name.GetString() ?? "", nativeAlbums))
                    {
                        var item = _responseBuilder.ConvertAlbumForQuery(album);
                        item["Name"] = ExternalTrackPresentation.Title(album.Title, false, context.Policy?.Preferences);
                        item["SortName"] = item["Name"];
                        var parentCredit = new[] { new { Id = parent, Name = name.GetString() } };
                        item["Artists"] = new[] { name.GetString() };
                        item["AlbumArtist"] = name.GetString();
                        item["ArtistItems"] = parentCredit;
                        item["AlbumArtists"] = parentCredit;
                        additions.Add(item);
                    }
                }
                else
                {
                    var artist = detail.RootElement.TryGetProperty("AlbumArtist", out var credit) ? credit.GetString() : null;
                    if (string.IsNullOrWhiteSpace(artist) && detail.RootElement.TryGetProperty("Artists", out var artists) &&
                        artists.ValueKind == JsonValueKind.Array)
                        artist = artists.EnumerateArray().FirstOrDefault().ValueKind == JsonValueKind.String
                            ? artists[0].GetString() : null;
                    var missing = await merge.MissingAlbumSongsAsync(context, name.GetString() ?? "", artist ?? "", titles, parent,
                        AlbumMusicBrainzIds.Of(detail.RootElement)?.Release);
                    additions.AddRange(await AlbumAdditionsAsync(missing, owned.Select(row => row["Id"]?.GetValue<string>() ?? "")));
                    var discs = AlbumSongs.DiscsBeside(owned.Select(row => row["ParentIndexNumber"]?.GetValue<int>()),
                        [.. additions.Select(DiscOf)]);
                    foreach (var (row, disc) in additions.Zip(discs)) row["ParentIndexNumber"] = disc;
                }
                if (additions.Count == 0) return new ProtocolRelayResponseResult(upstream);
                var combined = owned.Select(row => row.Deserialize<Dictionary<string, object?>>() ?? []).Concat(additions).ToList();
                var query = new JellyfinProviderQuery(Request.Query);
                var page = query.Apply(combined, out var total, nativeAlreadyFiltered: true, reconcile: ReconcileQueryRows);
                foreach (var item in page.Where(IsProviderQueryItem)) new JellyfinItemFields(Request.Query).Apply(item);
                envelope!["Items"] = JsonSerializer.SerializeToNode(page);
                envelope["TotalRecordCount"] = total;
                envelope["StartIndex"] = query.StartIndex;
                var result = Content(PreserveNativeQueryRows(envelope.ToJsonString()), "application/json");
                result.StatusCode = (int)upstream.StatusCode;
                upstream.Dispose();
                return result;
            }
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            upstream?.Dispose();
            throw;
        }
        catch (Exception error)
        {
            if (upstream == null) throw;
            _logger.LogDebug("Provider catalog additions were unavailable ({ExceptionType})", error.GetType().Name);
            return new ProtocolRelayResponseResult(upstream);
        }
        finally
        {
            detailCancellation?.Cancel();
            if (detailTask != null)
            {
                try
                {
                    var (detail, _) = await detailTask;
                    detail?.Dispose();
                }
                catch
                {
                    // The primary response and reconciliation fallback own the result.
                }
            }
        }
    }

    private bool IsUnfilteredNativeCatalogView(string? artistId)
    {
        // Unknown query options stay native until their filtering semantics are understood.
        string[] neutral = ["ArtistIds", "AlbumArtistIds", "ContributingArtistIds", "ParentId", "IncludeItemTypes",
            "UserId", "StartIndex", "Limit", "Fields", "Recursive", "EnableImages", "EnableUserData",
            "EnableTotalRecordCount", "ImageTypeLimit", "EnableImageTypes", "api_key", "ApiKey", "access_token",
            "SortBy", "SortOrder", "CollapseBoxSetItems", "ExcludeLocationTypes"];
        return Request.Query.All(pair => string.IsNullOrWhiteSpace(pair.Value) ||
            neutral.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) ||
            pair.Key.Equals("IsMissing", StringComparison.OrdinalIgnoreCase) &&
                bool.TryParse(pair.Value, out var missing) && !missing ||
            // Web excludes the artist itself from its album list; no album can have that ID.
            pair.Key.Equals("ExcludeItemIds", StringComparison.OrdinalIgnoreCase) && artistId != null &&
                string.Equals(pair.Value, artistId, StringComparison.OrdinalIgnoreCase));
    }

    private string NativeCatalogTypeKey(string id)
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        return $"jellyfin:catalog-type:{Uri.EscapeDataString(context.BackendInstanceId)}:{Uri.EscapeDataString(context.VerifiedBackendPrincipalId)}:{Uri.EscapeDataString(id)}";
    }

    private static bool AreSongsOfAlbum(JsonElement list, string id) =>
        list.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0 &&
        items.EnumerateArray().All(item => JellyfinItemIdComparer.Instance.Equals(TryReadStringProperty(item, "AlbumId"), id));

    private readonly HashSet<string> _rememberedNativeCatalogTypes = new(StringComparer.Ordinal);

    private async Task RememberNativeCatalogTypesAsync(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return;
        if (item.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in items.EnumerateArray()) await RememberNativeCatalogTypesAsync(child);
            return;
        }
        if (item.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String &&
            item.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.String &&
            type.GetString() == "MusicAlbum" && _rememberedNativeCatalogTypes.Add(id.GetString()!))
            await _cache.SetStringAsync(NativeCatalogTypeKey(id.GetString()!), type.GetString()!, TimeSpan.FromDays(1));
    }

    private async Task<List<JsonNode>?> ReadAllNativeCatalogRowsAsync(string endpoint, JsonObject? envelope, JsonArray original)
    {
        var total = envelope?["TotalRecordCount"]?.GetValue<int>();
        var start = int.TryParse(Request.Query["StartIndex"], out var offset) ? Math.Max(0, offset) : 0;
        if (start == 0 && (!total.HasValue || total.Value == original.Count))
            return original.OfType<JsonObject>().Cast<JsonNode>().ToList();
        if (!total.HasValue || total.Value < 0) return null;
        var rows = new List<JsonNode>();
        var query = Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        while (rows.Count < total.Value)
        {
            query["StartIndex"] = rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            query["Limit"] = Math.Min(500, total.Value - rows.Count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var (page, status) = await _proxyService.GetJsonAsync(endpoint, query, Request.Headers);
            using (page)
            {
                if (status != 200 || page == null || !page.RootElement.TryGetProperty("Items", out var items) ||
                    items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) return null;
                if (page.RootElement.TryGetProperty("TotalRecordCount", out var currentTotal) && currentTotal.GetInt32() != total)
                    return null;
                CaptureNativeQueryRows(page.RootElement);
                rows.AddRange(items.EnumerateArray().Select(item => JsonNode.Parse(item.GetRawText())!));
                if (rows.Count > total.Value) return null;
            }
        }
        return rows;
    }
}
