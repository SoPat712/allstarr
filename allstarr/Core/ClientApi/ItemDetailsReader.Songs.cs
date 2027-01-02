using System.Diagnostics;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApi;

// The songs behind a read's service ids: what is stored of each, and for the rest what their services say.
public sealed partial class ItemDetailsReader
{
    // An app waits on this read, so it waits briefly for songs their services still have to give; a fetch may go on until
    // the limit and fill the cache for the next read.
    private static readonly TimeSpan FetchBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FetchLimit = TimeSpan.FromSeconds(30);
    private const int FetchConcurrency = 6;
    private static readonly TimeSpan UnknownSongKept = TimeSpan.FromMinutes(5);

    private sealed record FoundSong(Source Source, CanonicalRecordingIdentity? Recording, ExternalMetadataSnapshotRecord? Snapshot)
    {
        public Song? Song { get; set; }

        /// <summary>Nothing is stored of it, but it names a song: a recording id nobody knows doesn't.</summary>
        public bool Unread => Song == null && (Source.Provider != "allstarr" || Recording != null);
    }

    private sealed record SongFetch(Source Source, IReadOnlyList<(string Provider, string ExternalId)> Linked);

    private async Task<List<FoundSong>> ReadStoredSongsAsync(DetailsRead read, AllstarrDbContext db, IReadOnlyDictionary<string, Song>? observedSongs)
    {
        // A page of songs has thousands of snapshots, so each song looks its own up instead of comparing them all.
        var byExternalId = read.Snapshots.ToLookup(item => item.ExternalIdHash);
        var recordingsByKey = read.Links.ToLookup(link => (link.ProviderId, link.ExternalIdHash), link => (Guid?)link.CanonicalRecordingId);
        read.SnapshotsByRecording = read.Snapshots.SelectMany(snapshot => recordingsByKey[(snapshot.ProviderId, snapshot.ExternalIdHash)]
                .Concat(read.DecisionsBySnapshot[snapshot.Id].Select(match => match.CanonicalRecordingId))
                .Where(id => id.HasValue).Distinct().Select(id => (Recording: id!.Value, Snapshot: snapshot)))
            .ToLookup(item => item.Recording, item => item.Snapshot);
        var found = read.External.Where(source => !read.Native.ContainsKey(source.Id)).Select(source =>
        {
            var recording = read.Resolved.GetValueOrDefault(source.Id);
            return new FoundSong(source, recording, Latest(source.Provider == "allstarr" && recording != null
                ? read.SnapshotsByRecording[recording.Id]
                : byExternalId[CanonicalCatalogKeys.Hash(source.ExternalId)].Where(snapshot => registry.ResolveProviderId(snapshot.ProviderId) == source.Provider)));
        }).ToList();
        var chosen = found.Select(item => item.Snapshot?.Id).OfType<Guid>().Distinct().ToArray();
        var payloads = chosen.Length == 0 ? [] : await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => chosen.Contains(item.Id)).ToDictionaryAsync(item => item.Id, item => item.PayloadJson, read.Token);
        foreach (var item in found)
            item.Song = StoredSong(read, item, payloads) ?? await ReadCachedSongAsync(read, item) ?? observedSongs?.GetValueOrDefault(item.Source.Id);
        await AddMixSongsAsync(read, found);
        await AddLengthsAsync(read, db, found);
        return found;
    }

    private static ExternalMetadataSnapshotRecord? Latest(IEnumerable<ExternalMetadataSnapshotRecord> snapshots) =>
        snapshots.OrderByDescending(item => item.ResourceKind == "track").ThenByDescending(item => item.RetrievedAt)
            .ThenByDescending(item => item.SnapshotVersion).FirstOrDefault();

    private static Song? StoredSong(DetailsRead read, FoundSong item, Dictionary<Guid, string> payloads)
    {
        if (item.Snapshot is not { } snapshot) return null;
        var externalId = item.Source.Provider != "allstarr" ? item.Source.ExternalId : read.Links.FirstOrDefault(link =>
            link.ProviderId == snapshot.ProviderId && link.ExternalIdHash == snapshot.ExternalIdHash)?.ExternalId ?? "";
        try { return TrackIdentityService.ReadDisplaySong(payloads.GetValueOrDefault(snapshot.Id) ?? "{}", snapshot.ProviderId, externalId); }
        catch (JsonException) { return null; }
    }

    private async Task<Song?> ReadCachedSongAsync(DetailsRead read, FoundSong item)
    {
        if (item.Source.Provider != "allstarr") return await ReadCachedSongAsync(read, item.Source.Provider, item.Source.ExternalId);
        if (item.Recording == null) return null;
        foreach (var link in read.Links.Where(link => link.CanonicalRecordingId == item.Recording.Id && read.Policy.IsEnabled(link.ProviderId)))
            if (await ReadCachedSongAsync(read, link.ProviderId, link.ExternalId) is { } song) return song;
        return null;
    }

    private async Task<Song?> ReadCachedSongAsync(DetailsRead read, string provider, string externalId)
    {
        var actor = read.Execution.RequireActor();
        var contexts = read.Accounts.Where(item => item.ProviderId == provider).Select(item => new ProviderAccountContext(
            item.Id, item.ProviderId, item.Scope, item.Revision, ownerUserId: item.OwnerUserId, secretReferenceId: item.SecretReferenceId));
        foreach (var account in contexts.Cast<ProviderAccountContext?>().Prepend(null))
            foreach (var detail in new[] { true, false })
            {
                read.Token.ThrowIfCancellationRequested();
                try
                {
                    var payload = await cache.GetStringAsync(ProtocolProviderGateway.MetadataCacheKey(actor, provider,
                        ProviderResourceKind.Track, externalId, detail, account));
                    if (payload != null && TrackIdentityService.ReadDisplaySong(payload, provider, externalId) is { } song) return song;
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
        return null;
    }

    // A mix's songs are stored with the mix, so they are found there instead of asking each song's service again.
    private async Task AddMixSongsAsync(DetailsRead read, List<FoundSong> found)
    {
        var unread = found.Where(item => item.Unread).ToArray();
        if (unread.Length == 0 || mixes == null) return;
        var kept = await mixes.StoredSongsAsync(read.Execution, unread.Select(item => item.Source.Id).ToArray());
        foreach (var item in unread) item.Song = kept.GetValueOrDefault(item.Source.Id);
    }

    // The copy that names a recording may not say how long it is: Last.fm never does. Another stored copy of it does.
    private static async Task AddLengthsAsync(DetailsRead read, AllstarrDbContext db, List<FoundSong> found)
    {
        var unmeasured = found.Where(item => item is { Song: { Duration: not > 0, PreciseDuration: null }, Recording: not null }).ToArray();
        if (unmeasured.Length == 0) return;
        var copies = unmeasured.Select(item => item.Recording!.Id).Distinct().ToDictionary(id => id, id => read.SnapshotsByRecording[id]
            .GroupBy(copy => (copy.ProviderId, copy.ExternalIdHash)).Select(versions => versions.MaxBy(copy => copy.RetrievedAt)!)
            .OrderByDescending(copy => copy.RetrievedAt).ToArray());
        var copyIds = copies.Values.SelectMany(items => items).Select(copy => copy.Id).Distinct().ToArray();
        var payloads = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => EF.Parameter(copyIds).Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.PayloadJson, read.Token);
        foreach (var item in unmeasured)
            item.Song!.Duration = copies[item.Recording!.Id].Select(copy => LengthOf(payloads.GetValueOrDefault(copy.Id), copy.ProviderId))
                .FirstOrDefault(length => length is > 0) ?? item.Song.Duration;
    }

    private static async Task ReadGuestsAsync(DetailsRead read, AllstarrDbContext db)
    {
        var files = (from id in read.Requested
                     where !read.Songs.ContainsKey(id)
                     let track = read.LibraryTrack(id)
                     where track?.CanonicalRecordingId != null
                     select (Id: id, Track: track)).ToLookup(file => file.Track.CanonicalRecordingId!.Value);
        var links = read.Links.Where(link => files.Contains(link.CanonicalRecordingId)).ToDictionary(link => link.Id);
        if (links.Count == 0) return;
        // A service says the same of a song to everybody, so any listener's copy of it will do.
        var linkIds = links.Keys.ToArray();
        var copies = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(copy => copy.ResourceKind == "track" && copy.ProviderTrackIdentityId != null &&
                EF.Parameter(linkIds).Contains(copy.ProviderTrackIdentityId.Value))
            .Select(copy => new { Link = copy.ProviderTrackIdentityId!.Value, copy.RetrievedAt, copy.PayloadJson }).ToArrayAsync(read.Token);
        foreach (var recording in copies.GroupBy(copy => copy.Link).Select(same => same.MaxBy(copy => copy.RetrievedAt)!)
            .GroupBy(copy => links[copy.Link].CanonicalRecordingId))
        {
            var described = recording.Select(copy => Described(copy.PayloadJson, links[copy.Link].ProviderId)).OfType<Song>().ToArray();
            foreach (var (id, track) in files[recording.Key])
                if (SongGuests.MissingFrom(track.Artist, described) is { Count: > 0 } guests) read.Guests[id] = guests;
        }
    }

    private static int? LengthOf(string? payload, string provider) => Described(payload, provider)?.Duration;

    private static Song? Described(string? payload, string provider)
    {
        try { return payload == null ? null : TrackIdentityService.ReadDisplaySong(payload, provider, ""); }
        catch (JsonException) { return null; }
    }

    // A song nothing is stored of, such as one played long ago, is read from its service instead of being reported missing;
    // a recording is read from the services its verified links name.
    private async Task<Dictionary<string, Song>> FetchUnreadSongsAsync(DetailsRead read, List<FoundSong> found)
    {
        var unread = found.Where(item => item.Unread).Select(item => new SongFetch(item.Source, item.Source.Provider != "allstarr" ? [] : read.Links
                .Where(link => link.CanonicalRecordingId == item.Recording!.Id && read.Policy.IsEnabled(link.ProviderId))
                .Select(link => (link.ProviderId, link.ExternalId)).Distinct().Take(2).ToArray()))
            .ToArray();
        return unread.Length == 0 || gateway == null ? [] : await FetchSongsAsync(read.Execution, unread, read.Policy);
    }

    // Keeps the songs this listener may see, with what is known of their recordings.
    private static void KeepSongs(DetailsRead read, List<FoundSong> found, Dictionary<string, Song> fetched)
    {
        foreach (var item in found)
        {
            var id = item.Source.Id;
            var song = item.Song ?? fetched.GetValueOrDefault(id);
            if (song == null || item.Source.Provider != "allstarr" && !read.Policy.IsEnabled(song.ExternalProvider!) || !read.Policy.Includes(song)) continue;
            song.Id = id;
            song.CanonicalRecordingId = item.Recording?.Id ?? (item.Song == null ? song.CanonicalRecordingId : null) ??
                (item.Snapshot == null ? null : read.LatestDecision(item.Snapshot)?.CanonicalRecordingId);
            song.Isrc = item.Recording?.Isrc ?? song.Isrc;
            // Catalog metadata may advertise a format; only measured facts populate audio.
            song.Codec = null;
            song.BitDepth = null;
            song.SampleRate = null;
            song.Bitrate = null;
            read.Songs[id] = song;
            if (item.Snapshot != null) read.SelectedSnapshots[id] = item.Snapshot;
        }
    }

    private async Task<Dictionary<string, Song>> FetchSongsAsync(ProtocolExecutionContext execution, IReadOnlyList<SongFetch> wanted,
        EffectiveProviderPolicySnapshot policy)
    {
        var started = Stopwatch.GetTimestamp();
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        var sources = wanted.Select(item => item.Source).ToArray();
        // The key names the linked services: turning one on makes the recording worth asking for again.
        string UnknownKey(SongFetch item) => $"item-details:unknown-song:{owner:N}:{item.Source.Provider}:{item.Source.ExternalId}" +
            string.Concat(item.Linked.Select(link => ":" + link.Provider).Order(StringComparer.Ordinal));
        // The fetches run on their own time limit, not the request's, so one this read stops waiting for still fills the cache.
        var limit = new CancellationTokenSource(FetchLimit);
        var detached = ClientApiV2.V2AutoplayReader.Bounded(execution, DateTimeOffset.UtcNow + FetchLimit, limit.Token);
        var gate = new SemaphoreSlim(FetchConcurrency);
        Task<(Song? Song, string Outcome)>[] fetches;
        // A fetch may outlast the request, so nothing of the request flows into it but that somebody still waits for it.
        using (ExecutionContext.SuppressFlow())
            fetches = wanted.Select(item => Task.Run(ProviderRequestPriority.StillWaitedFor<(Song? Song, string Outcome)>(async () =>
            {
                var source = item.Source;
                if (source.Provider != "allstarr" && !policy.IsEnabled(source.Provider)) return (null, "off");
                try
                {
                    if (cache.IsEnabled && await cache.ExistsAsync(UnknownKey(item))) return (null, "unknown");
                    await gate.WaitAsync(limit.Token);
                    Song? song = null;
                    // A recording without a linked service is read as stored: finding it a source means searching every
                    // service, which only playing it is worth.
                    try
                    {
                        if (source.Provider != "allstarr") song = await gateway!.GetSongAsync(detached, source.Provider, source.ExternalId);
                        else
                        {
                            foreach (var (provider, externalId) in item.Linked)
                            {
                                try { song = await gateway!.GetSongAsync(detached, provider, externalId); }
                                catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException) { }
                                if (song != null) break;
                            }
                            song ??= await gateway!.GetStoredSongAsync(detached, source.Provider, source.ExternalId);
                        }
                    }
                    finally { gate.Release(); }
                    if (song == null && cache.IsEnabled) await cache.SetStringAsync(UnknownKey(item), "1", UnknownSongKept);
                    return (song, song == null ? "unknown" : "found");
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    return (null, error is OperationCanceledException ? "unfinished" : "failed");
                }
            }))).ToArray();
        var all = Task.WhenAll(fetches);
        _ = all.ContinueWith(_ => { limit.Dispose(); gate.Dispose(); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try { await all.WaitAsync(FetchBudget, execution.CancellationToken); }
        catch (TimeoutException) { }
        var results = sources.Select((source, index) => (Source: source, Fetched: fetches[index].IsCompletedSuccessfully
            ? fetches[index].Result : (Song: (Song?)null, Outcome: "unfinished"))).ToArray();
        var songs = results.Where(item => item.Fetched.Song != null)
            .ToDictionary(item => item.Source.Id, item => item.Fetched.Song!, StringComparer.Ordinal);
        var elapsed = Stopwatch.GetElapsedTime(started);
        logger?.Log(elapsed >= SlowRead ? LogLevel.Information : LogLevel.Debug,
            "Item details fetched {Fetched} of {Wanted} songs from their services in {ElapsedMs} ms ({Outcomes}; by source {Sources})",
            songs.Count, sources.Length, (int)elapsed.TotalMilliseconds,
            string.Join(", ", results.GroupBy(item => item.Fetched.Outcome).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key} {group.Count()}")),
            string.Join(", ", results.GroupBy(item => item.Source.Provider).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key} {group.Count(item => item.Fetched.Song != null)}/{group.Count()}")));
        return songs;
    }
}
