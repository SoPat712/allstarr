using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private WritablePlaylistMembership WritablePlaylists => HttpContext.RequestServices.GetRequiredService<WritablePlaylistMembership>();

    [HttpGet("Playlists/{playlistId}/Users", Order = 1)]
    [HttpGet("Playlists/{playlistId}/Users/{userId}", Order = 1)]
    public async Task<IActionResult> GetPlaylistPermissions(string playlistId, string? userId = null)
    {
        var protocol = HttpContext.RequireProtocolExecutionContext();
        var fork = await WritablePlaylists.ReadForkAsync(protocol, playlistId, HttpContext.RequestAborted);
        var imported = fork == null ? await WritablePlaylists.FindImportedPlaylistAsync(protocol, playlistId, HttpContext.RequestAborted) : null;
        if (fork != null || imported != null)
        {
            if (fork == null && await _virtualPlaylistProtocolAdapter.ReadOriginalAsync(protocol,
                    PlaylistVirtualizationService.CreateProtocolId(imported!.Id), HttpContext.RequestAborted) == null) return NotFound();
            var permission = new { UserId = protocol.VerifiedBackendPrincipalId, CanEdit = true };
            return userId == null ? new JsonResult(new[] { permission }) :
                new JsonResult(new { UserId = userId, CanEdit = userId == protocol.VerifiedBackendPrincipalId });
        }
        if (_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(playlistId))
        {
            var target = await _virtualPlaylistProtocolAdapter.GetTargetPlaylistIdAsync(protocol, playlistId, HttpContext.RequestAborted);
            if (target != null) playlistId = target;
            else
            {
                var definition = await _virtualPlaylistProtocolAdapter.ReadDefinitionAsync(protocol, playlistId, HttpContext.RequestAborted);
                if (definition == null) return NotFound();
                return userId == null ? new JsonResult(Array.Empty<object>()) : new JsonResult(new { UserId = userId, CanEdit = false });
            }
        }
        if (allstarr.Core.Playlists.PlaylistIdHelper.IsExternalPlaylist(playlistId))
            return userId == null ? new JsonResult(Array.Empty<object>()) : new JsonResult(new { UserId = userId, CanEdit = false });
        var path = $"Playlists/{Uri.EscapeDataString(playlistId)}/Users" + (userId == null ? "" : $"/{Uri.EscapeDataString(userId)}");
        var (body, status) = await _proxyService.GetJsonAsync(path + Request.QueryString.Value, null, Request.Headers);
        return HandleProxyResponse(body, status);
    }

    // Linked playlists take their count and length from their source; the listeners' own take the media server's, plus the
    // streamed songs it doesn't hold.
    private async Task<HashSet<string>> OverlayPlaylistSummariesAsync(IReadOnlyCollection<JsonObject> items,
        IReadOnlyList<VirtualPlaylistReadModel> virtualPlaylists, ProtocolExecutionContext context)
    {
        var (aliasedProtocolIds, linkedRows) = OverlayLinkedPlaylistSummaries(items, virtualPlaylists, context);
        await AddStreamedSongsToSummariesAsync(items.Where(item => !linkedRows.Contains(item)), context);
        return aliasedProtocolIds;
    }

    private async Task<bool> AddStreamedSongsToSummariesAsync(IEnumerable<JsonObject> items, ProtocolExecutionContext context)
    {
        if (context.Actor == null) return false;
        var rows = items.Where(item => item["Type"]?.ToString() == "Playlist")
            .Select(item => (Item: item, Id: item["Id"]?.ToString() ?? ""))
            .Where(row => row.Id.Length > 0 && !JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(row.Id)).ToArray();
        if (rows.Length == 0) return false;
        var totals = await WritablePlaylists.ReadStreamedTotalsAsync(context, rows.Select(row => row.Id).ToArray(), HttpContext.RequestAborted);
        if (totals.Count == 0) return false;
        var asksCumulative = JellyfinItemFields.ForRequest(HttpContext).Includes("CumulativeRunTimeTicks");
        foreach (var (item, id) in rows)
        {
            if (!totals.TryGetValue(id, out var streamed)) continue;
            var nativeCount = Number(item, "ChildCount");
            foreach (var key in new[] { "ChildCount", "RecursiveItemCount" })
                if (Number(item, key) is { } count) item[key] = count + streamed.Songs;
            foreach (var key in new[] { "RunTimeTicks", "CumulativeRunTimeTicks" })
            {
                var carried = Number(item, key);
                if (carried == null && key == "CumulativeRunTimeTicks" && !asksCumulative) continue;
                // The media server gives an empty playlist no length; for any other, a missing one stays unknown.
                if ((nativeCount == 0 ? 0 : carried) is { } ticks) item[key] = ticks + streamed.Seconds * TimeSpan.TicksPerSecond;
            }
        }
        return true;

        static long? Number(JsonObject item, string key) =>
            item[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
    }

    private async Task<IActionResult?> TryDeleteWritablePlaylistAsync(string path)
    {
        var segments = path.Trim('/').Split('/');
        if (!HttpMethods.IsDelete(Request.Method) || segments.Length != 2 ||
            !segments[0].Equals("Items", StringComparison.OrdinalIgnoreCase)) return null;
        var id = segments[1];
        var protocol = HttpContext.RequireProtocolExecutionContext();
        if (JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(id))
        {
            if (!_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(id)) return Conflict(new { error = "Playlist is read-only." });
            var route = await _virtualPlaylistProtocolAdapter.ResolveMutationAsync(protocol, id, HttpContext.RequestAborted);
            if (route == null) return NotFound();
            if (!route.Writable || string.IsNullOrWhiteSpace(route.TargetPlaylistId)) return Conflict(new { error = "Playlist is read-only." });
            id = route.TargetPlaylistId;
        }
        else if (await WritablePlaylists.ReadAsync(protocol, id, HttpContext.RequestAborted) == null) return null;
        using var lease = await WritablePlaylists.LockAsync(HttpContext.RequestAborted);
        var (response, status) = await _proxyService.SendAsync(HttpMethod.Delete,
            $"Items/{Uri.EscapeDataString(id)}" + Request.QueryString.Value, null, Request.Headers);
        using (response)
        {
            if (status is >= 200 and < 300 && protocol.Actor != null)
            {
                if (protocol.Principal?.IsSynthetic == true)
                    await WritablePlaylists.ForgetSyntheticDeletedPlaylistAsync(protocol, id, HttpContext.RequestAborted);
                else await WritablePlaylists.SaveAsync(protocol, id, [], HttpContext.RequestAborted);
            }
            return status == StatusCodes.Status204NoContent ? NoContent() : HandleProxyResponse(response, status);
        }
    }

    // A virtual playlist id comes with the view already read for it.
    private async Task<IActionResult?> ReadWritablePlaylistDefinitionAsync(string playlistId, VirtualPlaylistReadModel? view)
    {
        var protocol = HttpContext.RequireProtocolExecutionContext();
        if (await WritablePlaylists.ReadForkAsync(protocol, playlistId, HttpContext.RequestAborted) != null) return null;
        var id = _virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(playlistId)
            ? JellyfinVirtualPlaylistProtocolAdapter.WritableTargetId(view)
            : playlistId;
        if (id == null) return null;
        var saved = await WritablePlaylists.ReadAsync(protocol, id, HttpContext.RequestAborted);
        if (saved == null) return null;
        var handover = await HandoverWritablePlaylistAsync(id, saved);
        if (handover.Error is { } error) return StatusCode(error);
        saved = handover.Saved;
        var (definition, status) = await _proxyService.GetJsonAsync($"Playlists/{Uri.EscapeDataString(id)}" + Request.QueryString.Value, null, Request.Headers);
        using (definition)
        {
            if (definition == null || status is < 200 or >= 300) return StatusCode(status);
            var native = await ReadWritableNativeItemsAsync(id);
            if (native.Envelope is not { } envelope) return StatusCode(native.Status);
            var members = WritablePlaylistMembership.Reconcile(saved, NativeMembers(envelope));
            var result = JsonNode.Parse(definition.RootElement.GetRawText())!.AsObject();
            result["ItemIds"] = new JsonArray(members.Select(member => (JsonNode?)JsonValue.Create(member.ItemId)).ToArray());
            return Content(result.ToJsonString(), "application/json");
        }
    }

    // The songs a change names, from its body or its address, or what is wrong with it.
    private async Task<(JsonObject? Body, string[] Ids, string? Mistake)> ReadPlaylistChangeAsync(bool readsBody)
    {
        JsonObject? dto = null;
        if (readsBody)
        {
            Request.EnableBuffering();
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync(HttpContext.RequestAborted);
            Request.Body.Position = 0;
            // A body that is not JSON, or nests past the reader's depth, is the client's mistake, as the media server says too.
            try { if (!string.IsNullOrWhiteSpace(body)) dto = JsonNode.Parse(body) as JsonObject; }
            catch (JsonException) { return (null, [], "The playlist body is not valid JSON."); }
        }
        if (dto?["Ids"] is not JsonArray array)
            return (dto, Request.Query["Ids"].SelectMany(value => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)).ToArray(), null);
        return array.Any(item => item is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            ? (dto, [], "Every playlist item id must be a string.")
            : (dto, array.Select(item => item!.GetValue<string>()).ToArray(), null);
    }

    private async Task<IActionResult?> TryWritablePlaylistAsync(string path)
    {
        var segments = path.Trim('/').Split('/');
        var isRead = HttpMethods.IsGet(Request.Method) || HttpMethods.IsHead(Request.Method);
        if (!segments[0].Equals("Playlists", StringComparison.OrdinalIgnoreCase)) return null;
        var create = segments.Length == 1 && HttpMethods.IsPost(Request.Method);
        var items = segments.Length == 3 && segments[2].Equals("Items", StringComparison.OrdinalIgnoreCase);
        var replace = segments.Length == 2 && HttpMethods.IsPost(Request.Method);
        var move = segments.Length == 6 && segments[2].Equals("Items", StringComparison.OrdinalIgnoreCase) &&
                   segments[4].Equals("Move", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(Request.Method);
        if (!create && !items && !replace && !move) return null;
        var protocol = HttpContext.RequireProtocolExecutionContext();
        var id = create ? null : segments[1];
        if (isRead && id != null && await _virtualPlaylistProtocolAdapter.ReadForkAsync(protocol, id, HttpContext.RequestAborted) != null) return null;
        var originalId = id;
        if (id != null && JellyfinMusicEndpointPolicy.IsSynthesizedPlaylistId(id))
        {
            if (isRead && _virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(id))
            {
                var target = await _virtualPlaylistProtocolAdapter.GetTargetPlaylistIdAsync(protocol, id, HttpContext.RequestAborted);
                var membership = target == null ? null : await WritablePlaylists.ReadAsync(protocol, target, HttpContext.RequestAborted);
                return membership == null ? null : await ReadWritablePlaylistItemsAsync(target!, membership);
            }
            if (!_virtualPlaylistProtocolAdapter.IsVirtualPlaylistId(id))
                return isRead ? null : Conflict(new { error = "Playlist is read-only." });
            var route = await _virtualPlaylistProtocolAdapter.ResolveMutationAsync(protocol, id, HttpContext.RequestAborted);
            if (route == null) return NotFound();
            if (!route.Writable || string.IsNullOrWhiteSpace(route.TargetPlaylistId))
                return isRead ? null : Conflict(new { error = "Playlist is read-only." });
            id = route.TargetPlaylistId;
            segments[1] = id;
            path = string.Join('/', segments);
        }
        var saved = id == null ? null : await WritablePlaylists.ReadAsync(protocol, id, HttpContext.RequestAborted);
        if (isRead)
            return saved == null ? null : await ReadWritablePlaylistItemsAsync(id!, saved);
        var (dto, ids, mistake) = await ReadPlaylistChangeAsync(readsBody: create || replace);
        if (mistake != null) return BadRequest(new { error = mistake });
        if (saved == null && !WritablePlaylistMembership.HasProviderIds(ids))
            return id != originalId ? await RelayCurrentRequestAsync(path) : null;
        if (protocol.Actor == null) return StatusCode(StatusCodes.Status403Forbidden);
        if (ids.Length > WritablePlaylistMembership.MaximumSongsPerChange) return BadRequest(new { error = WritablePlaylistMembership.TooManySongs });
        var token = HttpContext.RequestAborted;
        if (id != null)
        {
            // The backend checks the caller's owner/share permissions before a service is asked or any membership is changed.
            var (permission, permissionStatus) = await _proxyService.PostJsonAsync(
                $"Playlists/{Uri.EscapeDataString(id)}/Items?UserId={Uri.EscapeDataString(protocol.VerifiedBackendPrincipalId)}", "{}", Request.Headers);
            permission?.Dispose();
            if (permissionStatus != StatusCodes.Status204NoContent) return StatusCode(permissionStatus);
        }
        var named = create || replace && dto?["Ids"] is JsonArray || items && HttpMethods.IsPost(Request.Method)
            ? await WritablePlaylists.ResolveAsync(protocol, ids, token) : [];
        using var lease = await WritablePlaylists.LockAsync(token);
        saved = id == null ? null : await WritablePlaylists.ReadAsync(protocol, id, token);
        var current = new List<WritablePlaylistMember>();
        if (id != null)
        {
            var read = await ReadWritableNativeItemsAsync(id);
            if (read.Envelope is not { } envelope) return StatusCode(read.Status);
            current = WritablePlaylistMembership.Reconcile(saved, NativeMembers(envelope)).ToList();
        }
        IReadOnlyList<WritablePlaylistMember> desired;
        if (create || replace && dto?["Ids"] is JsonArray)
        {
            desired = WritablePlaylistMembership.PreserveOccurrences(current, named);
            dto ??= new JsonObject();
            dto["Ids"] = new JsonArray(desired.Where(member => !member.IsProvider).Select(member => (JsonNode?)JsonValue.Create(member.ItemId)).ToArray());
        }
        else if (items && HttpMethods.IsPost(Request.Method))
        {
            desired = current.Concat(named).ToArray();
            var query = Request.Query.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            query["Ids"] = string.Join(',', named.Where(member => !member.IsProvider).Select(member => member.ItemId));
            path = QueryHelpers.AddQueryString(path, query);
        }
        else if (items && HttpMethods.IsDelete(Request.Method))
        {
            var entries = Request.Query["EntryIds"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            // At the media server an entry's id is its song's id, and apps like Jellify send that one. A song added twice has
            // the same id in both rows, and removing it removes both, as the media server itself does.
            bool Named(WritablePlaylistMember member) => entries.Contains(member.OccurrenceId) || entries.Contains(member.ItemId);
            var removed = current.Where(Named).ToArray();
            if (!entries.All(entry => removed.Any(member => member.OccurrenceId == entry || member.ItemId == entry)))
                return BadRequest(new { error = "A playlist occurrence is unavailable." });
            desired = current.Where(member => !Named(member)).ToArray();
            var nativeEntries = removed.Where(member => !member.IsProvider).Select(member => member.NativeEntryId)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (nativeEntries.Length == 0)
            {
                await WritablePlaylists.SaveAsync(protocol, id!, desired, token);
                return NoContent();
            }
            var query = Request.Query.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            query["EntryIds"] = string.Join(',', nativeEntries);
            path = QueryHelpers.AddQueryString(path, query);
        }
        else if (move)
        {
            var index = current.FindIndex(member => member.OccurrenceId == segments[3]);
            if (index < 0) index = current.FindIndex(member => member.ItemId == segments[3]);
            if (index < 0 || !int.TryParse(segments[5], NumberStyles.None, CultureInfo.InvariantCulture, out var destination) ||
                destination < 0 || destination >= current.Count) return BadRequest();
            var member = current[index];
            current.RemoveAt(index);
            current.Insert(destination, member);
            desired = current;
            if (member.IsProvider)
            {
                await WritablePlaylists.SaveAsync(protocol, id!, desired, token);
                return NoContent();
            }
            var nativePosition = current.Take(destination).Count(item => !item.IsProvider);
            path = $"Playlists/{Uri.EscapeDataString(id!)}/Items/{Uri.EscapeDataString(member.NativeEntryId!)}/Move/{nativePosition}";
        }
        else
        {
            desired = current;
        }
        if (!path.Contains('?') && Request.QueryString.HasValue)
        {
            var query = Request.Query.Where(pair => dto == null || !pair.Key.Equals("Ids", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
            path = QueryHelpers.AddQueryString(path, query);
        }
        var (response, status) = await _proxyService.SendAsync(new HttpMethod(Request.Method), path, dto?.ToJsonString(), Request.Headers,
            dto == null ? null : "application/json");
        using (response)
        {
            if (status is < 200 or >= 300) return HandleProxyResponse(response, status);
            if (create)
            {
                if (response == null || !response.RootElement.TryGetProperty("Id", out var createdId) || string.IsNullOrWhiteSpace(createdId.GetString()))
                    return StatusCode(StatusCodes.Status502BadGateway);
                id = createdId.GetString();
            }
            var read = await ReadWritableNativeItemsAsync(id!);
            if (read.Envelope is not { } envelope) return StatusCode(read.Status);
            var stored = WritablePlaylistMembership.Reconcile(new(desired), NativeMembers(envelope));
            await WritablePlaylists.SaveAsync(protocol, id!, stored, token);
            return create ? new ContentResult { StatusCode = status, ContentType = "application/json", Content = response!.RootElement.GetRawText() }
                : status == StatusCodes.Status204NoContent ? NoContent() : HandleProxyResponse(response, status);
        }
    }

    private async Task<(JsonElement? Envelope, int Status)> ReadWritableNativeItemsAsync(string id)
    {
        // Fetch full membership before reconciling occurrences and applying the client's query.
        var query = Request.Query.Where(pair => pair.Key.Equals("Fields", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("EnableUserData", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("EnableImages", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("EnableImageTypes", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("ImageTypeLimit", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var fields = JellyfinProviderQuery.Values(Request.Query["Fields"].ToString()).ToList();
        if (JellyfinProviderQuery.Values(Request.Query["SortBy"].ToString()).Contains("SortName", StringComparer.OrdinalIgnoreCase))
            fields.Add("SortName");
        if (!string.IsNullOrWhiteSpace(Request.Query["Genres"]) || !string.IsNullOrWhiteSpace(Request.Query["GenreIds"]))
            fields.Add("Genres");
        if (fields.Count > 0) query["Fields"] = string.Join(',', fields.Distinct(StringComparer.OrdinalIgnoreCase));
        if (bool.TryParse(Request.Query["IsFavorite"], out _) ||
            JellyfinProviderQuery.Values(Request.Query["Filters"].ToString()).Contains("IsFavorite", StringComparer.OrdinalIgnoreCase))
            query["EnableUserData"] = "true";
        query["UserId"] = HttpContext.RequireProtocolExecutionContext().VerifiedBackendPrincipalId;
        var (body, status) = await _proxyService.GetJsonAsync(QueryHelpers.AddQueryString($"Playlists/{Uri.EscapeDataString(id)}/Items", query), null, Request.Headers);
        using (body)
            return (status is >= 200 and < 300 && body?.RootElement.ValueKind == JsonValueKind.Object ? body.RootElement.Clone() : null, status);
    }

    private static IEnumerable<JsonElement> NativeRows(JsonElement envelope) =>
        envelope.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object) : [];

    private static IReadOnlyList<WritablePlaylistMember> NativeMembers(JsonElement envelope) =>
        NativeRows(envelope).Select(item => (Id: item.GetProperty("Id").GetString()!, Entry: item.StringOrNull("PlaylistItemId")))
            .Select(item => new WritablePlaylistMember(item.Entry ?? item.Id, item.Id, NativeEntryId: item.Entry)).ToArray();

    private async Task<IActionResult> ReadWritablePlaylistItemsAsync(string id, WritablePlaylistState saved)
    {
        var handover = await HandoverWritablePlaylistAsync(id, saved);
        if (handover.Error is { } error) return StatusCode(error);
        saved = handover.Saved;
        var read = await ReadWritableNativeItemsAsync(id);
        if (read.Envelope is not { } envelope) return StatusCode(read.Status);
        HttpContext.Items[JellyfinItemFields.PlaylistMembersKey] = true;
        var members = WritablePlaylistMembership.Reconcile(saved, NativeMembers(envelope));
        var query = new JellyfinProviderQuery(Request.Query);
        // Making a row costs more than reading it, so a page of a long playlist makes its own rows only.
        var onePage = !query.SortsOrFilters;
        var native = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in NativeRows(envelope)) native.TryAdd(row.StringOrNull("PlaylistItemId") ?? row.GetProperty("Id").GetString()!, row);
        var rows = new List<Dictionary<string, object?>>();
        var originals = new List<string>();
        var copies = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var member in onePage ? members.Skip(query.StartIndex).Take(query.Limit) : members)
        {
            if (member.Song != null)
            {
                var row = _responseBuilder.ConvertPlaylistSongToJellyfinItem(member.Song,
                    ExternalTrackPresentation.Preferences(HttpContext), saved.StoredAt);
                row.TryAdd("ParentId", id);
                row["PlaylistItemId"] = member.OccurrenceId;
                rows.Add(row);
            }
            else if (native.TryGetValue(member.NativeEntryId ?? member.ItemId, out var original))
            {
                rows.Add(original.Deserialize<Dictionary<string, object?>>()!);
                originals.Add(original.GetRawText());
            }
            else if (member.PromotionSourceId != null)
            {
                if (!copies.TryGetValue(member.ItemId, out var copy))
                {
                    var context = HttpContext.RequireProtocolExecutionContext();
                    var (body, status) = await _proxyService.GetJsonAsync(
                        JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, member.ItemId),
                        new Dictionary<string, string> { ["Fields"] = Request.Query["Fields"].ToString() }, Request.Headers);
                    using (body)
                    {
                        if (status is < 200 or >= 300) return StatusCode(status);
                        if (body?.RootElement.ValueKind != JsonValueKind.Object ||
                            !body.RootElement.TryGetProperty("Id", out var itemId) || itemId.GetString() != member.ItemId)
                            return StatusCode(StatusCodes.Status502BadGateway);
                        copies[member.ItemId] = copy = body.RootElement.Deserialize<Dictionary<string, object?>>()!;
                    }
                }
                rows.Add(new Dictionary<string, object?>(copy) { ["PlaylistItemId"] = member.OccurrenceId });
            }
        }
        var response = await ShapeProviderQueryAsync(rows, deduplicate: false, totalRecordCount: members.Count, onePage: onePage);
        var answer = new JsonObject();
        foreach (var property in envelope.EnumerateObject().Where(property => property.Name is not ("Items" or "TotalRecordCount" or "StartIndex")))
            answer[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        answer["Items"] = JsonNode.Parse(response.Content!)!["Items"]!.DeepClone();
        answer["TotalRecordCount"] = members.Count;
        answer["StartIndex"] = query.StartIndex;
        return Content(NativeItemText.PreserveJson(originals, answer.ToJsonString(), "Id"), "application/json");
    }

    private async Task<(WritablePlaylistState Saved, int? Error)> HandoverWritablePlaylistAsync(string id, WritablePlaylistState saved)
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        var token = HttpContext.RequestAborted;
        var resolved = await WritablePlaylists.PreferLibraryCopiesAsync(context, saved, token);
        if (!resolved.Members.Any(item => item.PromotionSourceId != null)) return (saved, null);
        using var lease = await WritablePlaylists.LockAsync(token);
        saved = await WritablePlaylists.ReadAsync(context, id, token) ?? saved;
        var read = await ReadWritableNativeItemsAsync(id);
        if (read.Envelope is not { } envelope) return (saved, read.Status);
        var natives = NativeMembers(envelope);
        if (saved.Members.Any(item => item.PromotionSourceId != null)) resolved = saved;
        else
        {
            var current = new WritablePlaylistState(WritablePlaylistMembership.Reconcile(saved, natives));
            resolved = await WritablePlaylists.PreferLibraryCopiesAsync(context, current, token);
            var (permission, status) = await _proxyService.PostJsonAsync(
                $"Playlists/{Uri.EscapeDataString(id)}/Items?UserId={Uri.EscapeDataString(context.VerifiedBackendPrincipalId)}", "{}", Request.Headers);
            permission?.Dispose();
            if (status == StatusCodes.Status403Forbidden) return (resolved, null);
            if (status != StatusCodes.Status204NoContent) return (saved, status);
            await WritablePlaylists.SaveAsync(context, id, resolved.Members, token);
        }
        var missing = resolved.Members.Where(item => !item.IsProvider).GroupBy(item => item.ItemId)
            .SelectMany(group => Enumerable.Repeat(group.Key, Math.Max(0, group.Count() - natives.Count(item => item.ItemId == group.Key)))).ToArray();
        if (missing.Length > 0)
        {
            var (body, status) = await _proxyService.PostJsonAsync(QueryHelpers.AddQueryString($"Playlists/{Uri.EscapeDataString(id)}/Items",
                new Dictionary<string, string?> { ["UserId"] = context.VerifiedBackendPrincipalId, ["Ids"] = string.Join(',', missing) }), "{}", Request.Headers);
            body?.Dispose();
            if (status == StatusCodes.Status403Forbidden) return (resolved, null);
            if (status is < 200 or >= 300) return (saved, status);
            read = await ReadWritableNativeItemsAsync(id);
            if (read.Envelope is not { } updated) return (saved, read.Status);
            natives = NativeMembers(updated);
        }
        if (resolved.Members.Where(item => !item.IsProvider).GroupBy(item => item.ItemId)
            .Any(group => natives.Count(item => item.ItemId == group.Key) < group.Count())) return (saved, StatusCodes.Status502BadGateway);
        var confirmed = new WritablePlaylistState(WritablePlaylistMembership.Reconcile(resolved, natives));
        await WritablePlaylists.SaveAsync(context, id, confirmed.Members, token);
        return (confirmed, null);
    }
}
