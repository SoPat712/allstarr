using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Secrets;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using allstarr.Models.Settings;
using allstarr.Services.Jellyfin;

namespace allstarr.Core.Playlists.Targets;

public sealed class JellyfinPlaylistTarget : IBackendPlaylistTarget
{
    private readonly HttpClient _client;
    private readonly EncryptedSecretStore? _secrets;
    private readonly Uri? _baseUri;
    private readonly IBackendPlaylistAuthenticationResolver _authentication;

    public JellyfinPlaylistTarget(IHttpClientFactory clients, IOptions<JellyfinSettings> settings, EncryptedSecretStore? secrets = null)
        : this(
            clients.CreateClient(JellyfinProxyService.HttpClientName),
            Uri.TryCreate(settings.Value.Url, UriKind.Absolute, out var endpoint) ? endpoint : null,
            new JellyfinConfiguredAuthentication(settings.Value), secrets)
    {
    }

    public JellyfinPlaylistTarget(HttpClient client, Uri? baseUri, IBackendPlaylistAuthenticationResolver? authentication = null, EncryptedSecretStore? secrets = null)
    {
        _client = client;
        _secrets = secrets;
        _baseUri = baseUri == null ? null : new Uri(baseUri.ToString().TrimEnd('/') + "/");
        _authentication = authentication ?? new NoAuthenticationResolver();
    }

    public BackendPlaylistFamily Family => BackendPlaylistFamily.Jellyfin;

    public BackendPlaylistTargetCapabilities Capabilities { get; } = new(
        CanCreate: true,
        CanReadMembership: true,
        CanReconcileMembership: true,
        PreservesRequestedOrder: true,
        CanWriteName: true,
        CanWriteDescription: true,
        CanWriteArtwork: true,
        HasNativeRevision: false,
        HasStagedReplacement: true);

    public async Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListAsync(
        BackendPlaylistTargetContext context,
        string? query,
        int limit,
        CancellationToken cancellationToken) =>
        await ListPageAsync(context, query, 0, limit, cancellationToken);

    public Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListPageAsync(
        BackendPlaylistTargetContext context, string? query, int offset, int limit, CancellationToken cancellationToken) =>
        ListPageAsync(context, query, offset, limit, cancellationToken, includeWriteAccess: true);

    internal async Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListPageAsync(
        BackendPlaylistTargetContext context, string? query, int offset, int limit, CancellationToken cancellationToken,
        bool includeWriteAccess)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 200);
        var search = string.IsNullOrWhiteSpace(query)
            ? string.Empty
            : $"&SearchTerm={Escape(query.Trim())}";
        var path = $"Items?userId={Escape(context.VerifiedPrincipalId)}&IncludeItemTypes=Playlist&Recursive=true&Fields=Overview,ChildCount,PrimaryImageTag,DateCreated&StartIndex={offset}&Limit={limit}{search}";
        var response = await SendAsync(context, HttpMethod.Get, path, null, cancellationToken);
        if (!response.IsSuccess)
            return ConvertFailure<IReadOnlyList<BackendPlaylistSummary>>(response);

        using var document = JsonDocument.Parse(response.Body!);
        var values = new List<BackendPlaylistSummary>();
        foreach (var item in document.RootElement.GetPropertyOrDefault("Items").EnumerateArrayOrEmpty())
        {
            var id = item.StringOrNull("Id");
            var name = item.StringOrNull("Name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
            int? trackCount = item.GetPropertyOrDefault("ChildCount").TryGetInt32(out var count) ? count : null;
            var imageTag = item.StringOrNull("PrimaryImageTag")
                ?? item.GetPropertyOrDefault("ImageTags").StringOrNull("Primary");
            values.Add(new BackendPlaylistSummary(
                id,
                name,
                trackCount,
                item.StringOrNull("Overview"),
                string.IsNullOrWhiteSpace(imageTag) ? null : $"jellyfin:{id}:{imageTag}",
                includeWriteAccess && await CanWriteAsync(context, id, cancellationToken),
                DateTimeOffset.TryParse(item.StringOrNull("DateCreated"), out var created) ? created : null));
        }

        return new(BackendPlaylistTargetStatus.Success, values, response.Status);
    }

    public async Task<BackendPlaylistTargetResult<BackendPlaylistArtwork>> ReadArtworkAsync(
        BackendPlaylistTargetContext context,
        string backendPlaylistId,
        string? artworkReference,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            context,
            HttpMethod.Get,
            $"Items/{Escape(backendPlaylistId)}/Images/Primary",
            null,
            cancellationToken);
        if (!response.IsSuccess || response.Body is not { Length: > 0 })
            return ConvertFailure<BackendPlaylistArtwork>(response);
        var contentType = response.ContentType is "image/png" or "image/webp" ? response.ContentType : "image/jpeg";
        return new(BackendPlaylistTargetStatus.Success, new BackendPlaylistArtwork(response.Body, contentType), response.Status);
    }

    public async Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot?>> FindByNameAsync(
        BackendPlaylistTargetContext context,
        string name,
        CancellationToken cancellationToken)
    {
        var path = $"Items?userId={Escape(context.VerifiedPrincipalId)}&IncludeItemTypes=Playlist&Recursive=true&SearchTerm={Escape(name)}";
        var response = await SendAsync(context, HttpMethod.Get, path, null, cancellationToken);
        if (!response.IsSuccess) return ConvertFailure<BackendPlaylistSnapshot?>(response);

        using var document = JsonDocument.Parse(response.Body!);
        foreach (var item in document.RootElement.GetPropertyOrDefault("Items").EnumerateArrayOrEmpty())
        {
            if (item.StringOrNull("Name")?.Equals(name, StringComparison.OrdinalIgnoreCase) != true) continue;
            var id = item.StringOrNull("Id");
            if (id == null) continue;
            var read = await ReadAsync(context, id, cancellationToken);
            return read.IsSuccess
                ? new(BackendPlaylistTargetStatus.Success, read.Value, read.UpstreamStatus)
                : ConvertFailure<BackendPlaylistSnapshot?, BackendPlaylistSnapshot>(read);
        }

        return new(BackendPlaylistTargetStatus.Success, null, response.Status);
    }

    public async Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistMember>>> ReadItemsAsync(
        BackendPlaylistTargetContext context, IReadOnlyList<string> backendItemIds, CancellationToken cancellationToken)
    {
        var members = new List<BackendPlaylistMember>();
        foreach (var batch in backendItemIds.Distinct(StringComparer.Ordinal).Chunk(100))
        {
            var response = await SendAsync(context, HttpMethod.Get,
                $"Items?userId={Escape(context.VerifiedPrincipalId)}&Ids={Csv(batch)}&Fields=RunTimeTicks&Limit=100",
                null, cancellationToken);
            if (!response.IsSuccess) return ConvertFailure<IReadOnlyList<BackendPlaylistMember>>(response);
            using var document = JsonDocument.Parse(response.Body!);
            members.AddRange(document.RootElement.GetPropertyOrDefault("Items").EnumerateArrayOrEmpty()
                .Select(item => new BackendPlaylistMember(
                    item.StringOrNull("Id") ?? throw new JsonException("Jellyfin item has no Id."),
                    durationMilliseconds: MillisecondsFromTicks(item.Int64OrNull("RunTimeTicks")),
                    nativeEntryJson: item.GetRawText())));
        }
        return new(BackendPlaylistTargetStatus.Success, members);
    }

    // Jellyfin answers a playlist's members a page at a time.
    internal const int MemberPageSize = 200;
    // Pages of one playlist requested at once: a long playlist opens in a few round trips instead of one per page,
    // while one read stays well inside the media server client's connection limit.
    internal const int ConcurrentMemberPages = 4;

    public async Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot>> ReadAsync(
        BackendPlaylistTargetContext context,
        string backendPlaylistId,
        CancellationToken cancellationToken)
    {
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(ConcurrentMemberPages);
        var pages = new Dictionary<int, Task<HttpResult>>();
        // The metadata and the first page of members don't depend on each other, so both are asked for together.
        var metadataRead = SendAsync(context, HttpMethod.Get, JellyfinItemRoutes.Item(context.VerifiedPrincipalId, backendPlaylistId), null, reads.Token);
        pages[0] = ReadPageAsync(0);
        try
        {
            var metadataResponse = await metadataRead;
            if (!metadataResponse.IsSuccess) return ConvertFailure<BackendPlaylistSnapshot>(metadataResponse);
            using var metadata = JsonDocument.Parse(metadataResponse.Body!);
            var root = metadata.RootElement;
            var memberList = new List<BackendPlaylistMember>();
            int? reportedCount = null;
            while (true)
            {
                if (!pages.TryGetValue(memberList.Count, out var pageRead))
                    pages[memberList.Count] = pageRead = ReadPageAsync(memberList.Count);
                var membersResponse = await pageRead;
                if (!membersResponse.IsSuccess) return ConvertFailure<BackendPlaylistSnapshot>(membersResponse);
                using var members = JsonDocument.Parse(membersResponse.Body!);
                var page = members.RootElement.GetPropertyOrDefault("Items").EnumerateArrayOrEmpty().ToArray();
                reportedCount = members.RootElement.Int64OrNull("TotalRecordCount") is { } count && count is >= 0 and <= int.MaxValue
                    ? (int)count : null;
                memberList.AddRange(page.Select(item => new BackendPlaylistMember(
                    item.StringOrNull("Id") ?? throw new JsonException("Jellyfin playlist member has no Id."),
                    item.StringOrNull("PlaylistItemId"),
                    MillisecondsFromTicks(item.Int64OrNull("RunTimeTicks")), item.GetRawText())));
                if (reportedCount.HasValue ? memberList.Count >= reportedCount : page.Length < MemberPageSize) break;
                if (page.Length == 0)
                    return new(BackendPlaylistTargetStatus.BackendFailure, ErrorCode: "incomplete-playlist-response");
                // Once the first full page reports the total, the remaining pages are known and are asked for together.
                // Each is still read in order at the offset the members so far reach, so a page that comes back short
                // or with another total sends the read back to one page at a time, as before.
                if (pages.Count == 1 && reportedCount is { } total && page.Length == MemberPageSize)
                    for (var start = MemberPageSize; start < total; start += MemberPageSize)
                        pages[start] = ReadPageAsync(start);
            }
            var name = root.StringOrNull("Name") ?? backendPlaylistId;
            var description = root.StringOrNull("Overview");
            var artwork = root.GetPropertyOrDefault("ImageTags").StringOrNull("Primary");
            var duration = MillisecondsFromTicks(root.Int64OrNull("RunTimeTicks")) ??
                           (memberList.Count == 0
                               ? 0
                               : memberList.All(item => item.DurationMilliseconds.HasValue)
                                   ? memberList.Sum(item => item.DurationMilliseconds!.Value)
                                   : null);
            var fingerprint = BackendPlaylistSnapshot.ComputeFingerprint(backendPlaylistId, name, memberList, description, artwork);
            return new(BackendPlaylistTargetStatus.Success,
                new(backendPlaylistId, name, memberList, fingerprint, null, description, artwork,
                    reportedCount ?? memberList.Count, duration),
                metadataResponse.Status);
        }
        finally
        {
            // A failed read, or a page that changed the plan, leaves pages that are no longer needed.
            reads.Cancel();
            // A request the read already waited for has reported its own failure, and one it no longer needs must not
            // turn a finished read into an error, so any failure here is only waited out.
            foreach (var pending in pages.Values.Append(metadataRead))
            {
                try { await pending; }
                catch (Exception) { }
            }
        }

        async Task<HttpResult> ReadPageAsync(int startIndex)
        {
            await gate.WaitAsync(reads.Token);
            try
            {
                return await SendAsync(context, HttpMethod.Get,
                    $"Playlists/{Escape(backendPlaylistId)}/Items?UserId={Escape(context.VerifiedPrincipalId)}&Fields=RunTimeTicks&StartIndex={startIndex}&Limit={MemberPageSize}",
                    null, reads.Token);
            }
            finally { gate.Release(); }
        }
    }

    public async Task<bool> CanWriteAsync(BackendPlaylistTargetContext context, string backendPlaylistId,
        CancellationToken cancellationToken)
    {
        // An empty add checks the selected user's owner/share permissions without changing membership.
        var result = await SendAsync(context, HttpMethod.Post,
            $"Playlists/{Escape(backendPlaylistId)}/Items?UserId={Escape(context.VerifiedPrincipalId)}",
            null, cancellationToken);
        return result.Status == HttpStatusCode.NoContent;
    }

    public async Task<BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>> WriteAsync(
        BackendPlaylistTargetContext context, BackendPlaylistWriteRequest request, CancellationToken cancellationToken)
    {
        if (_secrets == null || request.PreserveExistingOrder || context.UseConfiguredAuthentication)
            return await WriteCoreAsync(context, request, cancellationToken);
        var grant = await _secrets.GetJellyfinPlaylistGrantAsync(context.BackendInstanceId,
            context.VerifiedPrincipalId, cancellationToken: cancellationToken);
        if (grant == null) return await WriteCoreAsync(context, request, cancellationToken);
        var fallbackRequest = request;
        if (!grant.NeedsSignIn)
        {
            try
            {
                using var token = await _secrets.OpenJellyfinPlaylistTokenAsync(context.BackendInstanceId,
                    context.VerifiedPrincipalId, grant, cancellationToken);
                var authenticated = context with
                {
                    AuthenticationOverride = new(new Dictionary<string, string>
                    {
                        ["Authorization"] = JellyfinPlaylistSignIn.Authorization(grant.UserId!.Value, token.ReadUtf8())
                    }, [])
                    { ActsAsUser = true }
                };
                var result = await WriteCoreAsync(authenticated, request, cancellationToken);
                if (result.Status != BackendPlaylistTargetStatus.Unauthorized &&
                    result.UpstreamStatus is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) return result;
                if (result.RecoveryPlaylistId != null)
                    fallbackRequest = new(request.Mode, request.Metadata, request.OrderedBackendItemIds, request.IdempotencyKey,
                        request.BackendPlaylistId ?? result.RecoveryPlaylistId,
                        syncOwnedBackendItemIds: request.SyncOwnedBackendItemIds,
                        removeStaleSyncOwnedItems: request.RemoveStaleSyncOwnedItems,
                        recoveryPlaylistId: result.RecoveryPlaylistId);
                await _secrets.RejectJellyfinPlaylistGrantAsync(context.BackendInstanceId,
                    context.VerifiedPrincipalId, grant, cancellationToken);
            }
            catch (UnauthorizedAccessException) { return await WriteCoreAsync(context, request, cancellationToken); }
        }
        var configured = await _authentication.ResolveAsync(context, cancellationToken);
        var fallback = await WriteCoreAsync(context with { AuthenticationOverride = configured with { ActsAsUser = false } },
            fallbackRequest, cancellationToken);
        return fallback.Value == null ? fallback : fallback with
        {
            Value = fallback.Value with
            {
                UnsupportedMetadataFields = fallback.Value.UnsupportedMetadataFields
                    .Where(item => item is not ("order" or "removal")).Append("credential_expired").ToArray()
            }
        };
    }

    private async Task<BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>> WriteCoreAsync(
        BackendPlaylistTargetContext context,
        BackendPlaylistWriteRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request.BackendPlaylistId != null &&
                !await CanWriteAsync(context, request.BackendPlaylistId, cancellationToken))
                return new(BackendPlaylistTargetStatus.Unauthorized, ErrorCode: "playlist-write-forbidden");
            if (request.Mode == BackendPlaylistWriteMode.Recreate && !request.PreserveExistingOrder)
            {
                var created = request.RecoveryPlaylistId == null
                    ? await CreateAsync(context, request, cancellationToken)
                    : await WriteCoreAsync(context, new BackendPlaylistWriteRequest(
                        BackendPlaylistWriteMode.Reconcile,
                        request.Metadata,
                        request.OrderedBackendItemIds,
                        request.IdempotencyKey,
                        request.RecoveryPlaylistId,
                        syncOwnedBackendItemIds: request.OrderedBackendItemIds,
                        removeStaleSyncOwnedItems: true), cancellationToken);
                if (!created.IsSuccess) return created;
                return created with
                {
                    Value = created.Value! with
                    {
                        ReplacementRequiresCleanup = request.BackendPlaylistId != null,
                        ReplacedPlaylistId = request.BackendPlaylistId
                    },
                    RecoveryPlaylistId = created.Value!.Snapshot.BackendPlaylistId
                };
            }

            if (request.BackendPlaylistId == null)
                return await CreateAsync(context, request, cancellationToken);

            var currentResult = await ReadAsync(context, request.BackendPlaylistId, cancellationToken);
            if (!currentResult.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt, BackendPlaylistSnapshot>(currentResult);
            var current = currentResult.Value!;
            if (Conflicts(request, current))
                return new(BackendPlaylistTargetStatus.Conflict, UpstreamStatus: currentResult.UpstreamStatus, ErrorCode: "target-revision-conflict");

            // Every entry as the write leaves it, extra copies of a song included; moves place each song's first entry.
            var wanted = request.FinalOrder(current.Members.Select(member => member.BackendItemId));
            var desired = wanted.Distinct(StringComparer.Ordinal).ToArray();
            var metadataMatches = current.Name == request.Metadata.Name && current.Description == request.Metadata.Description;
            if (current.Members.Select(member => member.BackendItemId).SequenceEqual(wanted) && metadataMatches && request.Metadata.Artwork == null)
                return Success(current, changed: false, []);

            // Jellyfin resolves reorder and removal permissions from the caller's user, so a server
            // key can only insert items; anything it cannot change is reported instead of retried.
            var actsAsUser = (context.AuthenticationOverride ?? await _authentication.ResolveAsync(context, cancellationToken)).ActsAsUser;
            var unsupported = new List<string>();
            var changed = false;
            var staleOwned = request.SyncOwnedBackendItemIds.ToHashSet(StringComparer.Ordinal);
            var staleMembers = current.Members
                .Where(member => !request.PreserveExistingOrder && request.RemoveStaleSyncOwnedItems &&
                                 staleOwned.Contains(member.BackendItemId) &&
                                 !request.OrderedBackendItemIds.Contains(member.BackendItemId, StringComparer.Ordinal))
                // The sync added the song once; another copy of it is the listener's.
                .DistinctBy(member => member.BackendItemId, StringComparer.Ordinal)
                .ToArray();
            var remaining = current.Members.Select(member => member.BackendItemId).ToList();
            if (staleMembers.Length > 0 && !actsAsUser)
            {
                unsupported.Add("removal");
            }
            else if (staleMembers.Length > 0)
            {
                var remove = await SendAsync(context, HttpMethod.Delete,
                    $"Playlists/{Escape(current.BackendPlaylistId)}/Items?EntryIds={Csv(staleMembers.Select(member => member.EntryId ?? member.BackendItemId))}",
                    null, cancellationToken);
                if (!remove.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt>(remove, current.BackendPlaylistId);
                foreach (var member in staleMembers) remaining.Remove(member.BackendItemId);
                changed = true;
            }

            foreach (var insert in PlanInserts(remaining, request.PreserveExistingOrder
                         ? remaining.Concat(desired).Distinct(StringComparer.Ordinal).ToArray() : desired))
            {
                var add = await SendAsync(context, HttpMethod.Post,
                    $"Playlists/{Escape(current.BackendPlaylistId)}/Items?Ids={Csv(insert.Ids)}&position={insert.Position}&UserId={Escape(context.VerifiedPrincipalId)}",
                    JsonContent.Create(new { }), cancellationToken);
                if (!add.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt>(add, current.BackendPlaylistId);
                changed = true;
            }

            var afterMembership = await ReadAsync(context, current.BackendPlaylistId, cancellationToken);
            if (!afterMembership.IsSuccess)
                return ConvertFailure<BackendPlaylistWriteReceipt, BackendPlaylistSnapshot>(afterMembership, current.BackendPlaylistId);
            // Jellyfin leaves out a song it no longer has without an error, so a planned song can be missing here. The
            // songs that are there are still put in order; the missing one shows as a count the sync couldn't verify.
            // Stopping instead would leave the songs just added at the end, and unowned once the next sync finds them.
            var landed = afterMembership.Value!.Members.Select(member => member.BackendItemId).ToHashSet(StringComparer.Ordinal);
            var placed = desired.Where(landed.Contains).ToArray();
            var desiredSet = placed.ToHashSet(StringComparer.Ordinal);
            if (!request.PreserveExistingOrder && !actsAsUser)
            {
                if (!afterMembership.Value!.Members.Select(member => member.BackendItemId)
                        .Where(desiredSet.Contains).SequenceEqual(placed))
                    unsupported.Add("order");
            }
            else if (!request.PreserveExistingOrder)
            {
                foreach (var movePlan in PlanMoves(afterMembership.Value!.Members, placed))
                {
                    var move = await SendAsync(context, HttpMethod.Post,
                        $"Playlists/{Escape(current.BackendPlaylistId)}/Items/{Escape(movePlan.EntryId)}/Move/{movePlan.TargetIndex}",
                        JsonContent.Create(new { }), cancellationToken);
                    if (!move.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt>(move, current.BackendPlaylistId);
                    changed = true;
                }
            }

            if (!metadataMatches || request.Metadata.Artwork != null)
            {
                var metadata = await WriteMetadataAsync(context, current.BackendPlaylistId, request.Metadata, cancellationToken);
                if (!metadata.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt>(metadata, current.BackendPlaylistId);
                changed = true;
            }
            var final = await ReadAsync(context, current.BackendPlaylistId, cancellationToken);
            return final.IsSuccess
                ? Success(final.Value!, changed, unsupported)
                : ConvertFailure<BackendPlaylistWriteReceipt, BackendPlaylistSnapshot>(final, current.BackendPlaylistId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(BackendPlaylistTargetStatus.Cancelled, ErrorCode: "cancelled", RecoveryPlaylistId: request.BackendPlaylistId);
        }
    }

    public async Task<BackendPlaylistTargetResult<bool>> DeleteAsync(BackendPlaylistTargetContext context,
        string backendPlaylistId, CancellationToken cancellationToken)
    {
        var result = await SendAsync(context, HttpMethod.Delete, $"Items/{Escape(backendPlaylistId)}", null, cancellationToken);
        return result.IsSuccess || result.Status == HttpStatusCode.NotFound
            ? new(BackendPlaylistTargetStatus.Success, true, result.Status)
            : ConvertFailure<bool>(result);
    }

    public async Task<bool> FavoriteAsync(BackendPlaylistTargetContext context, string backendItemId, CancellationToken cancellationToken) =>
        (await SendAsync(context, HttpMethod.Post, $"UserFavoriteItems/{Escape(backendItemId)}?userId={Escape(context.VerifiedPrincipalId)}", null, cancellationToken)).IsSuccess;

    public async Task<bool> UnfavoriteAsync(BackendPlaylistTargetContext context, string backendItemId, CancellationToken cancellationToken) =>
        (await SendAsync(context, HttpMethod.Delete, $"UserFavoriteItems/{Escape(backendItemId)}?userId={Escape(context.VerifiedPrincipalId)}", null, cancellationToken)).IsSuccess;

    private async Task<BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>> CreateAsync(
        BackendPlaylistTargetContext context,
        BackendPlaylistWriteRequest request,
        CancellationToken cancellationToken)
    {
        var create = await SendAsync(context, HttpMethod.Post,
            $"Playlists?Name={Escape(request.Metadata.Name)}&Ids={Csv(request.OrderedBackendItemIds)}&UserId={Escape(context.VerifiedPrincipalId)}",
            request.Metadata.Private ? JsonContent.Create(new { IsPublic = false }) : JsonContent.Create(new { }), cancellationToken);
        if (!create.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt>(create);
        using var document = JsonDocument.Parse(create.Body!);
        var id = document.RootElement.StringOrNull("Id") ?? throw new JsonException("Jellyfin create-playlist response has no Id.");
        try
        {
            var metadata = await WriteMetadataAsync(context, id, request.Metadata, cancellationToken);
            if (!metadata.IsSuccess) return ConvertFailure<BackendPlaylistWriteReceipt>(metadata, id);
            var snapshot = await ReadAsync(context, id, cancellationToken);
            return snapshot.IsSuccess
                ? Success(snapshot.Value!, changed: true, [])
                : ConvertFailure<BackendPlaylistWriteReceipt, BackendPlaylistSnapshot>(snapshot, id);
        }
        catch (JsonException)
        {
            return new(BackendPlaylistTargetStatus.BackendFailure, ErrorCode: "invalid-playlist-response", RecoveryPlaylistId: id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(BackendPlaylistTargetStatus.Cancelled, ErrorCode: "cancelled", RecoveryPlaylistId: id);
        }
    }

    private async Task<HttpResult> WriteMetadataAsync(
        BackendPlaylistTargetContext context,
        string id,
        BackendPlaylistMetadata metadata,
        CancellationToken cancellationToken)
    {
        var update = await SendAsync(context, HttpMethod.Post, $"Items/{Escape(id)}",
            JsonContent.Create(new { metadata.Name, Overview = metadata.Description }), cancellationToken);
        if (!update.IsSuccess || metadata.Artwork == null) return update;
        var result = await WriteArtworkOnlyAsync(context, id,
            new(metadata.Artwork, metadata.ArtworkContentType ?? "image/jpeg"), cancellationToken);
        return result.IsSuccess ? update : new(result.UpstreamStatus ?? HttpStatusCode.ServiceUnavailable, null, result.ErrorCode);
    }

    public async Task<BackendPlaylistTargetResult<bool>> WriteArtworkOnlyAsync(BackendPlaylistTargetContext context,
        string id, BackendPlaylistArtwork image, CancellationToken cancellationToken)
    {
        if (image.Bytes.Length == 0)
            return new(BackendPlaylistTargetStatus.BackendFailure, ErrorCode: "playlist-artwork-empty");
        var currentArtwork = await ReadArtworkAsync(context, id, null, cancellationToken);
        if (currentArtwork.IsSuccess && currentArtwork.Value is { } existingArtwork &&
            existingArtwork.Bytes.AsSpan().SequenceEqual(image.Bytes))
            return new(BackendPlaylistTargetStatus.Success, false);
        using var artwork = new StringContent(Convert.ToBase64String(image.Bytes));
        artwork.Headers.ContentType = new(image.ContentType);
        var response = await SendAsync(context, HttpMethod.Post, $"Items/{Escape(id)}/Images/Primary", artwork, cancellationToken);
        if (!response.IsSuccess) return ConvertFailure<bool>(response);
        var saved = await ReadArtworkAsync(context, id, null, cancellationToken);
        return saved.IsSuccess && saved.Value?.Bytes.Length > 0
            ? new(BackendPlaylistTargetStatus.Success, true)
            : new(BackendPlaylistTargetStatus.BackendFailure, UpstreamStatus: HttpStatusCode.ServiceUnavailable,
                ErrorCode: "playlist-artwork-readback-empty");
    }

    private async Task<HttpResult> SendAsync(
        BackendPlaylistTargetContext context,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        if (_baseUri == null)
        {
            content?.Dispose();
            return new(HttpStatusCode.ServiceUnavailable, null, "backend-not-configured");
        }
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path)) { Content = content };
        BackendPlaylistAuthentication authentication;
        try { authentication = context.AuthenticationOverride ?? await _authentication.ResolveAsync(context, cancellationToken); }
        catch (BackendAccessMissingException) { return new(HttpStatusCode.ServiceUnavailable, null, BackendAccessMissingException.Code); }
        foreach (var header in authentication.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        try
        {
            using var response = await _client.SendAsync(request, cancellationToken);
            var body = response.Content.Headers.ContentLength == 0
                ? []
                : await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return new(response.StatusCode, body, ContentType: response.Content.Headers.ContentType?.MediaType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // A backend that does not answer before the HTTP client gives up failed like one that dropped the
        // connection; only the caller's own cancellation is a cancellation.
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            return new(HttpStatusCode.ServiceUnavailable, null, "transport-failure");
        }
    }

    private static bool Conflicts(BackendPlaylistWriteRequest request, BackendPlaylistSnapshot current) =>
        request.ExpectedFingerprint != null && request.ExpectedFingerprint != current.Fingerprint ||
        request.ExpectedRevision != null && request.ExpectedRevision != current.NativeRevision;

    private static long? MillisecondsFromTicks(long? ticks) =>
        ticks > 0 ? ticks / TimeSpan.TicksPerMillisecond : null;

    internal static IReadOnlyList<(IReadOnlyList<string> Ids, int Position)> PlanInserts(
        IReadOnlyList<string> current,
        IReadOnlyList<string> desired)
    {
        var working = current.ToList();
        var present = working.ToHashSet(StringComparer.Ordinal);
        var inserts = new List<(IReadOnlyList<string> Ids, int Position)>();
        var pending = new List<string>();
        string? previous = null;
        foreach (var id in desired)
        {
            if (!present.Contains(id))
            {
                pending.Add(id);
                continue;
            }
            Flush();
            previous = id;
        }
        Flush();
        return inserts;

        void Flush()
        {
            if (pending.Count == 0) return;
            var position = previous == null ? 0 : working.IndexOf(previous) + 1;
            working.InsertRange(position, pending);
            present.UnionWith(pending);
            inserts.Add((pending.ToArray(), position));
            previous = pending[^1];
            pending.Clear();
        }
    }

    internal static IReadOnlyList<(string EntryId, int TargetIndex)> PlanMoves(
        IReadOnlyList<BackendPlaylistMember> current,
        IReadOnlyList<string> desired)
    {
        if (desired.Count == 0)
            return [];
        var currentById = current
            .Select((member, index) => (member, index))
            .GroupBy(item => item.member.BackendItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var positions = desired.Select(item => currentById[item].index).ToArray();
        var tails = new int[positions.Length];
        var previous = Enumerable.Repeat(-1, positions.Length).ToArray();
        var length = 0;
        for (var index = 0; index < positions.Length; index++)
        {
            var low = 0;
            var high = length;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (positions[tails[middle]] < positions[index]) low = middle + 1;
                else high = middle;
            }
            if (low > 0) previous[index] = tails[low - 1];
            tails[low] = index;
            if (low == length) length++;
        }

        var kept = new bool[positions.Length];
        for (var index = tails[length - 1]; index >= 0; index = previous[index])
            kept[index] = true;
        var lastKept = Array.LastIndexOf(kept, true);
        var moveOrder = Enumerable.Range(0, lastKept)
            .Where(index => !kept[index])
            .Concat(Enumerable.Range(lastKept + 1, desired.Count - lastKept - 1)
                .Where(index => !kept[index])
                .Reverse());
        return moveOrder
            .Select(index =>
            {
                var member = currentById[desired[index]].member;
                return (member.EntryId ?? member.BackendItemId, index);
            })
            .ToArray();
    }

    private static BackendPlaylistTargetResult<BackendPlaylistWriteReceipt> Success(
        BackendPlaylistSnapshot snapshot, bool changed, IReadOnlyList<string> unsupported) =>
        new(BackendPlaylistTargetStatus.Success, new(snapshot, changed, unsupported));

    private static BackendPlaylistTargetResult<T> ConvertFailure<T>(
        HttpResult result, string? recoveryId = null) =>
        new(MapStatus(result.Status), UpstreamStatus: result.Status, ErrorCode: result.ErrorCode ?? $"upstream-{(int)result.Status}", RecoveryPlaylistId: recoveryId);

    private static BackendPlaylistTargetResult<T> ConvertFailure<T, TSource>(
        BackendPlaylistTargetResult<TSource> result, string? recoveryId = null) =>
        new(result.Status, UpstreamStatus: result.UpstreamStatus, ErrorCode: result.ErrorCode, RecoveryPlaylistId: recoveryId ?? result.RecoveryPlaylistId);

    private static BackendPlaylistTargetStatus MapStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound => BackendPlaylistTargetStatus.NotFound,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BackendPlaylistTargetStatus.Unauthorized,
        HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => BackendPlaylistTargetStatus.Conflict,
        _ => BackendPlaylistTargetStatus.BackendFailure
    };

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string Csv(IEnumerable<string> values) => Escape(string.Join(',', values));
    private sealed record HttpResult(HttpStatusCode Status, byte[]? Body, string? ErrorCode = null, string? ContentType = null)
    {
        public bool IsSuccess => (int)Status is >= 200 and < 300;
    }

    private sealed class NoAuthenticationResolver : IBackendPlaylistAuthenticationResolver
    {
        public ValueTask<BackendPlaylistAuthentication> ResolveAsync(BackendPlaylistTargetContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(BackendPlaylistAuthentication.None);
    }

    private sealed class JellyfinConfiguredAuthentication(JellyfinSettings settings) : IBackendPlaylistAuthenticationResolver
    {
        public ValueTask<BackendPlaylistAuthentication> ResolveAsync(BackendPlaylistTargetContext context, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw new BackendAccessMissingException();
            var authorization = $"MediaBrowser Client=\"{settings.ClientName}\", Device=\"{settings.DeviceName}\", " +
                                $"DeviceId=\"{settings.DeviceId}\", Version=\"{settings.ClientVersion}\", Token=\"{settings.ApiKey}\"";
            return ValueTask.FromResult(new BackendPlaylistAuthentication(
                new Dictionary<string, string> { ["Authorization"] = authorization }, [])
            {
                ActsAsUser = settings.ServiceCredentialKind == "user-token"
            });
        }
    }
}

internal static class PlaylistTargetJsonExtensions
{
    public static JsonElement GetPropertyOrDefault(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    public static string? StringOrNull(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static long? Int64OrNull(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.TryGetInt64(out var number)
            ? number
            : null;

    public static IEnumerable<JsonElement> EnumerateArrayOrEmpty(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray().ToArray() : [];
}
