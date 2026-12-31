using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols.Jellyfin;

// What a playlist says about each of its songs. Asking for all of it on every visit is what makes a long playlist slow, so
// both kinds of songs are kept between visits: the library's until Jellyfin says one changed, a service's until it is old.
public sealed partial class JellyfinVirtualPlaylistProtocolAdapter
{
    private const string FullItemFields =
        "AirTime,CanDelete,CanDownload,ChannelInfo,Chapters,Trickplay,ChildCount," +
        "CumulativeRunTimeTicks,CustomRating,DateCreated,DateLastMediaAdded,DisplayPreferencesId," +
        "Etag,ExternalUrls,Genres,ItemCounts,MediaSourceCount,MediaSources,OriginalTitle,Overview," +
        "ParentId,Path,People,PlayAccess,ProductionLocations,ProviderIds,PrimaryImageAspectRatio," +
        "RecursiveItemCount,Settings,SeriesStudio,SortName,SpecialEpisodeNumbers,Studios,Taglines," +
        "Tags,RemoteTrailers,MediaStreams,SeasonUserData,DateLastRefreshed,DateLastSaved,RefreshState," +
        "ChannelImage,EnableMediaSourceDisplay,Width,Height,ExtraIds,LocalTrailerCount,IsHD," +
        "SpecialFeatureCount";

    // What can change while the song itself doesn't. Jellyfin always adds the names, pictures, plays and hearts, and answers
    // this ten times faster than the full question.
    private const string ChangingItemFields = "Etag,CanDelete,CanDownload,PlayAccess";

    // A playlist waits this long for the details of streaming songs it has never shown, the same as an artist's page. A song
    // whose details aren't there by then is shown the way the playlist knows it.
    internal TimeSpan SongDetailsWait { get; init; } = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan SongDetailsLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SongDetailsFreshFor = TimeSpan.FromMinutes(10);
    private const int SongDetailsAtOnce = 8;

    private sealed record KeptItem(string Etag, JsonElement Item);

    // No song: its service had nothing to say about it, which is worth remembering for a while too.
    private sealed record KeptSong(Song? Song, long? DurationTicks, DateTimeOffset AskedAt, long LibraryRevision);

    private DateTimeOffset Now => readClock?.UtcNow ?? DateTimeOffset.UtcNow;

    private static string SongScope(ProtocolExecutionContext context, VirtualPlaylistReadModel playlist, string kind) =>
        kind + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{context.BackendInstanceId}\n{context.VerifiedBackendPrincipalId}\n{playlist.ProtocolId}")));

    private async Task<IReadOnlyDictionary<string, Song>> ReadExternalSongsAsync(
        ProtocolExecutionContext context, VirtualPlaylistReadModel playlist, IReadOnlyCollection<VirtualPlaylistTrack> tracks)
    {
        using var sources = RequestTiming.Current?.Stage("sources");
        var result = new Dictionary<string, Song>(StringComparer.Ordinal);
        if (providerGateway == null) return result;

        var external = tracks.Where(HasServiceSong).DistinctBy(track => track.BackendItemId).ToArray();
        if (external.Length == 0) return result;
        var store = new PlaylistSongStore<KeptSong>(readCache, SongScope(context, playlist, "service"));
        var known = await store.LoadAsync(external.Select(track => track.BackendItemId));
        foreach (var (id, kept) in known)
            if (SongOf(kept) is { } song) result[id] = song;
        // Old details, and those from before the listener's library or matches changed, are looked up again behind the page.
        var revision = await LibraryRevisionAsync(context);
        var due = external.Where(track => !known.TryGetValue(track.BackendItemId, out var kept) ||
            kept.LibraryRevision != revision || Now - kept.AskedAt >= SongDetailsFreshFor).ToArray();
        if (due.Length == 0) return result;

        // The lookups outlive the page, so the next visit finds what this one didn't wait for.
        var stop = new CancellationTokenSource(SongDetailsLimit);
        var background = ClientApiV2.V2AutoplayReader.Bounded(context, DateTimeOffset.UtcNow.Add(SongDetailsLimit), stop.Token);
        // Every service has places of its own: one that hangs holds up its own songs only.
        var places = due.Select(track => track.RouteProviderId!).Distinct(StringComparer.Ordinal)
            .ToDictionary(provider => provider, _ => new SemaphoreSlim(SongDetailsAtOnce), StringComparer.Ordinal);
        var work = due.ToDictionary(track => track.BackendItemId, track => Task.Run(() => AskAsync(track)), StringComparer.Ordinal);
        var members = playlist.Tracks.Where(HasServiceSong).Select(track => track.BackendItemId).ToHashSet(StringComparer.Ordinal);
        var saved = new HashSet<string>(StringComparer.Ordinal);
        // Only songs never shown before are worth waiting for.
        try { await Task.WhenAll(work.Where(item => !known.ContainsKey(item.Key)).Select(item => item.Value)).WaitAsync(SongDetailsWait, context.CancellationToken); }
        catch (TimeoutException) { }
        await SaveAnsweredAsync();
        foreach (var id in saved)
            if (SongOf(work[id].Result) is { } song) result[id] = song;
        _ = Task.Run(SaveTheRestAsync);
        return result;

        async Task SaveAnsweredAsync()
        {
            var answered = work.Where(item => item.Value.IsCompletedSuccessfully && saved.Add(item.Key)).ToArray();
            // A lookup that found nothing never replaces what is known.
            await store.SaveAsync(answered.Where(item => item.Value.Result.Song != null || !known.ContainsKey(item.Key))
                .Select(item => KeyValuePair.Create(item.Key, item.Value.Result)), members);
        }

        // Saved as they come in, so that a service that hangs doesn't keep the others' answers from the next visit.
        async Task SaveTheRestAsync()
        {
            var all = Task.WhenAll(work.Values);
            while (saved.Count < work.Count)
            {
                await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(1)));
                await SaveAnsweredAsync();
            }
            stop.Dispose();
        }

        async Task<KeptSong> AskAsync(VirtualPlaylistTrack track)
        {
            try
            {
                var place = places[track.RouteProviderId!];
                await place.WaitAsync(background.CancellationToken);
                try
                {
                    var song = await _readCoalescer.RunAsync($"playlist-song:{context.Actor?.EffectiveUserId}:{track.BackendItemId}", () =>
                        providerGateway.GetSongAsync(background, track.RouteProviderId!, track.RouteExternalId!), background.CancellationToken);
                    return new(song, song?.PreciseDuration?.Ticks, Now, revision);
                }
                finally { place.Release(); }
            }
            catch (OperationCanceledException) when (background.CancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "Could not hydrate a {ProviderId} virtual playlist track", track.RouteProviderId);
            }
            return new(null, null, Now, revision);
        }
    }

    private async Task<long> LibraryRevisionAsync(ProtocolExecutionContext context)
    {
        if (readContexts == null) return 0;
        await using var db = await readContexts.CreateDbContextAsync(context.CancellationToken);
        return db.FeedReadLibraryRevisionFor(context.Actor?.EffectiveUserId);
    }

    private static bool HasServiceSong(VirtualPlaylistTrack track) => track.RouteKind == TrackRouteKind.External &&
        !string.IsNullOrWhiteSpace(track.RouteProviderId) && !string.IsNullOrWhiteSpace(track.RouteExternalId);

    private static Song? SongOf(KeptSong kept)
    {
        if (kept.Song is { } song) song.PreciseDuration = kept.DurationTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null;
        return kept.Song;
    }

    private async Task<IReadOnlyDictionary<string, JsonObject>> ReadOriginalItemsAsync(ProtocolExecutionContext context,
        VirtualPlaylistReadModel playlist, IReadOnlyList<VirtualPlaylistTrack> tracks, IHeaderDictionary? clientHeaders, IQueryCollection? clientQuery)
    {
        var originals = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var track in tracks.Where(track => track.RouteKind == TrackRouteKind.Local && track.NativeEntryJson != null))
            if (JsonNode.Parse(track.NativeEntryJson!) is JsonObject item)
                originals.TryAdd(track.BackendItemId, item);
        var ids = tracks.Where(IsLibrarySong).Select(track => track.BackendItemId)
            .Where(id => !originals.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0 || proxyService == null) return originals;

        var store = new PlaylistSongStore<KeptItem>(readCache, SongScope(context, playlist, "library"));
        var known = await store.LoadAsync(ids);
        var unknown = ReadItemsAsync(ids.Where(id => !known.ContainsKey(id)), FullItemFields);
        var changed = new List<string>();
        foreach (var (id, now) in await ReadItemsAsync(known.Keys, ChangingItemFields))
            if (now["Etag"]?.GetValue<string>() == known[id].Etag) originals[id] = Current(known[id].Item, now);
            else changed.Add(id);
        var read = (await unknown).Concat(await ReadItemsAsync(changed, FullItemFields)).ToArray();
        foreach (var (id, item) in read) originals[id] = item;
        await store.SaveAsync(read.Where(item => item.Value["Etag"] is JsonValue).Select(item => KeyValuePair.Create(item.Key,
                new KeptItem(item.Value["Etag"]!.GetValue<string>(), JsonSerializer.SerializeToElement(item.Value)))),
            playlist.Tracks.Where(IsLibrarySong).Select(track => track.BackendItemId).ToHashSet(StringComparer.Ordinal));
        return originals;

        async Task<IReadOnlyDictionary<string, JsonObject>> ReadItemsAsync(IEnumerable<string> wanted, string fields) =>
            (await Task.WhenAll(wanted.Chunk(100).Select(batch => ReadBatchAsync(context, batch, fields, clientHeaders, clientQuery))))
            .SelectMany(batch => batch).Where(item => item["Id"] is JsonValue)
            .DistinctBy(item => item["Id"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(item => item["Id"]!.GetValue<string>(), StringComparer.Ordinal);
    }

    private static bool IsLibrarySong(VirtualPlaylistTrack track) => track.RouteKind == TrackRouteKind.Local;

    // The kept song with everything Jellyfin just said about it.
    private static JsonObject Current(JsonElement kept, JsonObject now)
    {
        var item = JsonObject.Create(kept)!;
        // The album's cover can go without the song changing.
        item.Remove("AlbumPrimaryImageTag");
        foreach (var (name, value) in now.ToArray())
        {
            now.Remove(name);
            item[name] = value;
        }
        return item;
    }

    private async Task<JsonObject[]> ReadBatchAsync(ProtocolExecutionContext context, string[] ids, string fields,
        IHeaderDictionary? clientHeaders, IQueryCollection? clientQuery)
    {
        var query = new Dictionary<string, string>
        {
            ["Ids"] = string.Join(',', ids),
            ["UserId"] = context.VerifiedBackendPrincipalId,
            ["Recursive"] = "true",
            ["EnableImages"] = "true",
            ["EnableUserData"] = "true",
            ["Fields"] = fields,
            ["Limit"] = ids.Length.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var name in new[] { "api_key", "access_token", "ApiKey" })
            if (clientQuery?.TryGetValue(name, out var value) == true && !string.IsNullOrWhiteSpace(value))
                query[name] = value.ToString();

        var (body, statusCode) = await proxyService!.GetJsonAsync("Items", query, clientHeaders);
        using (body)
        {
            if (statusCode is < 200 or >= 300 || body == null || !body.RootElement.TryGetProperty("Items", out var items))
                throw new InvalidOperationException($"Jellyfin item hydration failed with status {statusCode}.");
            return items.EnumerateArray().Select(item => JsonNode.Parse(item.GetRawText())!.AsObject()).ToArray();
        }
    }
}
