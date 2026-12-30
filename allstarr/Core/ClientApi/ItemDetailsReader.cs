using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Favorites;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApi;

public sealed class ItemDetailsReader(
    IDbContextFactory<AllstarrDbContext> factory,
    ITrackIdentityService identities,
    IEffectiveProviderPolicyResolver policies,
    IProviderRegistry registry,
    FavoriteViewReader favorites,
    JellyfinProxyService jellyfin,
    IApplicationCache cache,
    IDurableRuntimeSettings settings,
    ItemMatchReader matches,
    ILibraryItemAccess libraryAccess,
    IProtocolProviderGateway? gateway = null, ILibraryIndexService? libraryIndex = null, LyricsRefreshStore? refreshStore = null,
    ILogger<ItemDetailsReader>? logger = null, PersonalMixService? mixes = null, IKeptRecordingSources? keptRecordings = null)
{
    // Every snapshot column but the payload, the largest by far.
    internal static readonly System.Linq.Expressions.Expression<Func<ExternalMetadataSnapshotRecord, ExternalMetadataSnapshotRecord>> WithoutPayload =
        item => new ExternalMetadataSnapshotRecord
        {
            Id = item.Id,
            OwnerUserId = item.OwnerUserId,
            ProviderAccountId = item.ProviderAccountId,
            ProviderTrackIdentityId = item.ProviderTrackIdentityId,
            SourceJobId = item.SourceJobId,
            BackendInstanceId = item.BackendInstanceId,
            BackendPrincipalId = item.BackendPrincipalId,
            Protocol = item.Protocol,
            ProviderId = item.ProviderId,
            ResourceKind = item.ResourceKind,
            ExternalIdHash = item.ExternalIdHash,
            SnapshotVersion = item.SnapshotVersion,
            ProviderRevision = item.ProviderRevision,
            PayloadSha256 = item.PayloadSha256,
            CorrelationId = item.CorrelationId,
            RetrievedAt = item.RetrievedAt
        };

    public async Task<ItemDetailsResponse> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string[] ids,
        IReadOnlyDictionary<string, Song>? observedSongs = null) =>
        (await ReadWithSongsAsync(http, execution, ids, resolveServingProvider: true, observedSongs)).Response;

    private static int? LengthOf(string? payload, string provider)
    {
        try { return payload == null ? null : TrackIdentityService.ReadDisplaySong(payload, provider, "")?.Duration; }
        catch (JsonException) { return null; }
    }

    internal async Task<(ItemDetailsResponse Response, IReadOnlyDictionary<string, Song> Songs)> ReadWithSongsAsync(
        HttpContext http, ProtocolExecutionContext execution, string[] ids, bool resolveServingProvider = false,
        IReadOnlyDictionary<string, Song>? observedSongs = null, IReadOnlyDictionary<string, JsonElement>? libraryItems = null,
        bool matchSummaries = true)
    {
        using var building = RequestTiming.Current?.Stage("build");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        long matchTicks = 0, lyricsTicks = 0, lookupTicks = 0, fileTicks = 0, countTicks = 0, itemTicks = 0;
        var lyricsCache = new TimedCache(cache);
        var steps = new List<string>();
        var mark = started;
        void Step(string name)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            steps.Add($"{name} {(int)System.Diagnostics.Stopwatch.GetElapsedTime(mark, now).TotalMilliseconds}");
            mark = now;
        }
        var token = execution.CancellationToken;
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        var protocol = execution.Protocol.ToString().ToLowerInvariant();
        var requested = ids.Distinct(StringComparer.Ordinal).ToArray();
        var external = requested.Where(id => id.Length <= 500).Select(id => (Id: id, Parsed: LocalLibraryService.ParseExternalResource(id)))
            .Where(item => item.Parsed.isExternal && item.Parsed.type == "song" && ValidProvider(item.Parsed.provider!))
            .Select(item => new Source(item.Id, registry.ResolveProviderId(item.Parsed.provider!), item.Parsed.externalId!)).ToArray();
        IReadOnlyDictionary<string, string> localIds = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, CanonicalRecordingIdentity?> known = new Dictionary<string, CanonicalRecordingIdentity?>(StringComparer.Ordinal);
        if (libraryIndex != null && external.Length > 0)
        {
            known = await identities.ResolveRecordingsAsync(execution.RequireActor(), external.Select(source => source.Id).ToArray(), token);
            var lookups = external.Where(source => known.GetValueOrDefault(source.Id) != null).Select(source => new LibraryRecordingLookup(
                source.Id, known[source.Id]!.Id, known[source.Id]!.Isrc, source.Provider, source.ExternalId)).ToArray();
            if (lookups.Length > 0) localIds = await libraryIndex.FindKnownRecordingTracksAsync(execution, lookups, token);
        }
        Step("library copies");
        var nativeIds = requested.Where(id => !id.StartsWith("ext-", StringComparison.Ordinal) &&
            id.Length is > 0 and <= 500 && !id.Contains(',')).Concat(localIds.Values).Distinct(StringComparer.Ordinal).ToArray();
        var policy = execution.Policy ?? await policies.ResolveForUserAsync(owner, token);
        var native = await ReadNativeAsync(http, execution, nativeIds, policy, libraryItems);
        foreach (var pair in localIds)
            if (native.TryGetValue(pair.Value, out var nativeSaved)) native[pair.Key] = nativeSaved;
        Step("media server");
        var nativeLookupIds = nativeIds.SelectMany(id => Guid.TryParse(id, out var parsed)
            ? new[] { id, parsed.ToString("N"), parsed.ToString("D") } : [id]).Distinct(StringComparer.Ordinal).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        var library = nativeLookupIds.Length == 0 ? [] : await db.LibraryTracks.AsNoTracking().Where(item => item.OwnerUserId == owner &&
            item.Protocol == protocol && item.BackendInstanceId == execution.BackendInstanceId && nativeLookupIds.Contains(item.BackendItemId))
            .ToArrayAsync(token);
        var resolved = known.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var remaining = external.Select(item => item.Id).Concat(library.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value.ToString("D"))).Where(id => !resolved.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (remaining.Length > 0)
            foreach (var item in await identities.ResolveRecordingsAsync(execution.RequireActor(), remaining, token)) resolved[item.Key] = item.Value;
        var recordingIds = resolved.Values.OfType<CanonicalRecordingIdentity>().Select(item => item.Id).Distinct().ToArray();
        Step("recordings");
        var hashes = external.Select(item => CanonicalCatalogKeys.Hash(item.ExternalId)).Distinct().ToArray();
        // The snapshots behind these songs are found through their hash, their linked identity or a decision naming the
        // recording. Each is an indexed lookup; asking all three per snapshot scanned every snapshot the listener has.
        var linkedIdentities = recordingIds.Length == 0 ? [] : await db.ProviderTrackIdentities.AsNoTracking()
            .Where(link => recordingIds.Contains(link.CanonicalRecordingId)).Select(link => new
            {
                link.Id,
                Link = new ProviderTrackIdentityRecord
                {
                    CanonicalRecordingId = link.CanonicalRecordingId,
                    ProviderId = link.ProviderId,
                    ResourceKind = link.ResourceKind,
                    Verification = link.Verification,
                    VerificationMethod = link.VerificationMethod
                }
            }).ToArrayAsync(token);
        var linkedIds = linkedIdentities.Select(item => item.Id).ToArray();
        // Sources that only know songs, such as a playlist service, don't play them.
        var playedFrom = linkedIdentities.Select(item => item.Link).Where(link => link.ResourceKind == ProviderResourceKind.Track &&
            CatalogIdentityPolicy.IsPlaybackEligible(link) && registry.DeliversAudio(link.ProviderId))
            .ToLookup(link => link.CanonicalRecordingId, link => ServiceCatalog.Of(link.ProviderId));
        var decidedSnapshots = recordingIds.Length == 0 ? [] : await db.TrackMatches.AsNoTracking()
            .Where(match => match.OwnerUserId == owner && match.CanonicalRecordingId.HasValue && recordingIds.Contains(match.CanonicalRecordingId.Value))
            .Select(match => match.ExternalSnapshotId).Distinct().ToArrayAsync(token);
        IQueryable<ExternalMetadataSnapshotRecord> Visible(IQueryable<ExternalMetadataSnapshotRecord> query) => query.Where(item => item.OwnerUserId == owner &&
            item.Protocol == protocol && item.BackendInstanceId == execution.BackendInstanceId &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
            (item.ResourceKind == "track" || item.ResourceKind == "playback-metadata") &&
            (item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == owner))));
        // A song has many snapshots, mostly of plays, and only the chosen one's payload is read, so payloads load later.
        var found = new List<ExternalMetadataSnapshotRecord>();
        if (hashes.Length > 0)
            found.AddRange(await Visible(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => hashes.Contains(item.ExternalIdHash))).Select(WithoutPayload).ToArrayAsync(token));
        if (linkedIds.Length > 0)
            found.AddRange(await Visible(db.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => item.ProviderTrackIdentityId.HasValue && linkedIds.Contains(item.ProviderTrackIdentityId.Value))).Select(WithoutPayload).ToArrayAsync(token));
        if (decidedSnapshots.Length > 0)
            found.AddRange(await Visible(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => decidedSnapshots.Contains(item.Id))).Select(WithoutPayload).ToArrayAsync(token));
        var snapshots = found.DistinctBy(item => item.Id).ToArray();
        Step("snapshots");
        // Match summaries need only what is known by now, so they load on their own connection beside the stored reads below.
        // Without them a song's match is its stored decision; the summary also weighs the library as it is now, which can
        // mean reading and indexing the whole library first.
        var libraryMemo = new TrackMatchLibraryMemo();
        var summaries = !matchSummaries || snapshots.Length == 0 ? null : matches.LoadSummariesAsync(execution, requested.Select(id => (Id: id,
            Recording: resolved.GetValueOrDefault(id)?.Id ?? library.FirstOrDefault(item => SameNativeId(item.BackendItemId, localIds.GetValueOrDefault(id) ?? id))?.CanonicalRecordingId))
            .SelectMany(item => item.Recording.HasValue ? new[] { item, (Id: CanonicalRecordingRecord.DefaultPublicId(item.Recording.Value), item.Recording) } : new[] { item })
            .DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => item.Recording, StringComparer.Ordinal), libraryMemo);
        var snapshotIds = snapshots.Select(item => item.Id).ToArray();
        // Facts read only these few fields; a decision's candidate list is by far its largest column. They all come
        // before it in the row: a field stored after it (such as when it was decided) makes SQLite read the whole list from
        // its overflow pages, which cost about half a second for a page of songs on a cold cache. A snapshot's decision
        // versions are unique, so the latest is found without that time.
        var decisions = snapshotIds.Length == 0 ? [] : await db.TrackMatches.AsNoTracking().Where(item => item.OwnerUserId == owner && snapshotIds.Contains(item.ExternalSnapshotId))
            .Select(item => new TrackMatchRecord
            {
                Id = item.Id,
                OwnerUserId = item.OwnerUserId,
                ExternalSnapshotId = item.ExternalSnapshotId,
                CanonicalRecordingId = item.CanonicalRecordingId,
                LibraryTrackId = item.LibraryTrackId,
                State = item.State,
                Confidence = item.Confidence,
                DecisionVersion = item.DecisionVersion
            })
            .ToArrayAsync(token);
        recordingIds = recordingIds.Concat(decisions.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value)).Distinct().ToArray();
        Step("decisions");
        var libraryTrackIds = library.Select(item => item.Id).ToArray();
        var playQuery = ListeningStatsService.CountedPlays(db, new(owner, protocol, execution.BackendInstanceId));
        var playCounts = await playQuery.Where(item =>
                item.CanonicalRecordingId != null && recordingIds.Contains(item.CanonicalRecordingId.Value) ||
                item.LibraryTrackId != null && libraryTrackIds.Contains(item.LibraryTrackId.Value) ||
                requested.Contains(item.TrackReference) || nativeLookupIds.Contains(item.TrackReference))
            .GroupBy(item => new { item.CanonicalRecordingId, item.LibraryTrackId, item.TrackReference })
            .Select(group => new { group.Key, Count = group.LongCount(), Last = group.Max(item => item.ListenedAt ?? item.StartedAt) })
            .ToArrayAsync(token);
        Step("plays");
        var links = recordingIds.Length == 0 ? [] : await db.ProviderTrackIdentities.AsNoTracking().Where(item => recordingIds.Contains(item.CanonicalRecordingId) &&
            item.ResourceKind == ProviderResourceKind.Track && item.Verification == ProviderIdentityVerification.Verified &&
            item.VerificationMethod != "automatic-suggestion" && item.VerificationMethod != "source-snapshot-hash" &&
            item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
            item.VerificationMethod != ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod &&
            item.VerificationMethod != ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod &&
            (item.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == owner))))
            .ToArrayAsync(token);
        Step("links");
        var layers = ManualTrackOverrides.Index(snapshots, await ManualTrackOverrides.LoadAsync(db, owner, snapshots, token), owner);
        var recordings = recordingIds.Length == 0 ? new Dictionary<Guid, CanonicalRecordingRecord>() :
            await db.CanonicalRecordings.AsNoTracking().Where(item => recordingIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, token);
        var identifiers = recordingIds.Length == 0 ? [] : await db.RecordingIdentifiers.AsNoTracking().Where(item => recordingIds.Contains(item.RecordingId) && item.Kind == RecordingIdentifierKinds.Isrc)
            .ToArrayAsync(token);
        Step("stored records");
        // The request's own items change from here on, so the summaries finish first.
        if (summaries != null) ItemMatchReader.UseSummaries(http, await summaries);
        Step("match summaries");
        IReadOnlyList<FavoriteViewItem> view = external.Length == 0 ? [] : await favorites.ReadForRequestAsync(http);
        Step("favourites");
        var saved = view.Select(item => item.ItemId).ToHashSet(FavoriteViewReader.ItemComparer(view));
        var states = await (from state in db.FavoriteStates.AsNoTracking()
                            join accepted in db.FavoriteEvents on state.LastEventId equals accepted.Id
                            where state.OwnerUserId == owner && state.Protocol == protocol && state.BackendInstanceId == execution.BackendInstanceId &&
                                requested.Contains(state.ItemId) && accepted.OwnerUserId == owner && accepted.Protocol == state.Protocol &&
                                accepted.BackendInstanceId == state.BackendInstanceId && accepted.ItemId == state.ItemId &&
                                accepted.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                                accepted.Operation == (state.IsFavorite ? FavoriteOperation.Favorite : FavoriteOperation.Unfavorite)
                            select state).ToArrayAsync(token);
        var eventIds = states.Select(item => item.LastEventId).ToArray();
        var actions = eventIds.Length == 0 ? [] : await (from action in db.FavoriteActions.AsNoTracking()
                                                         join accepted in db.FavoriteEvents.AsNoTracking() on action.EventId equals accepted.Id
                                                         where action.OwnerUserId == owner && accepted.OwnerUserId == owner && accepted.Protocol == protocol &&
                                                             accepted.BackendInstanceId == execution.BackendInstanceId && accepted.BackendPrincipalId == execution.VerifiedBackendPrincipalId &&
                                                             accepted.Operation == FavoriteOperation.Favorite && eventIds.Contains(accepted.Id) && action.ActionType == "download"
                                                         select action).ToArrayAsync(token);
        var heartKeys = states.Where(item => item.IsFavorite).Select(item => $"heart:{item.Id:N}").ToArray();
        var retained = recordingIds.Length == 0 ? [] : await (from route in db.Set<RecordingKeptRouteEntity>().AsNoTracking()
                                                              join recording in db.CanonicalRecordings on route.CanonicalRecordingId equals recording.Id
                                                              join file in db.ManagedFiles on route.ManagedFileId equals file.Id
                                                              join artifact in db.ProviderDownloadArtifacts on route.SourceArtifactId equals artifact.Id
                                                              where (recordingIds.Contains(recording.Id) || recording.MergedIntoId.HasValue && recordingIds.Contains(recording.MergedIntoId.Value)) &&
                                                                  file.IsManaged && file.RemovedAt == null && file.OwnerUserId == null && file.SourceJobId == null && file.Length > 0
                                                              select new { RecordingId = recording.MergedIntoId ?? recording.Id, File = file, Artifact = artifact }).ToArrayAsync(token);
        Step("favourite states");
        var placement = http.RequestServices.GetRequiredService<FilePlacementService>();
        retained = retained.Where(item => AvailableFile(placement, item.File, token)).ToArray();
        var fileIds = retained.Select(item => item.File.Id).ToArray();
        var references = fileIds.Length == 0 || heartKeys.Length == 0 ? [] : await db.ManagedFileReferences.AsNoTracking().Where(item => fileIds.Contains(item.ManagedFileId) &&
            item.ReleasedAt == null && heartKeys.Contains(item.ReferenceKey)).ToArrayAsync(token);
        var accounts = await db.ProviderAccounts.AsNoTracking().Where(item => item.Enabled &&
            (item.OwnerUserId == owner || item.OwnerUserId == null) &&
            (item.SecretReferenceId == null || db.SecretReferences.Any(secret => secret.Id == item.SecretReferenceId && secret.RevokedAt == null)))
            .ToArrayAsync(token);
        Step("kept files");
        var songs = new Dictionary<string, Song>(StringComparer.Ordinal);
        var selectedSnapshots = new Dictionary<string, ExternalMetadataSnapshotRecord>(StringComparer.Ordinal);
        // A page of songs has thousands of snapshots, so each song looks its own up instead of comparing them all.
        var snapshotsByExternalId = snapshots.ToLookup(item => item.ExternalIdHash);
        var recordingsByKey = links.ToLookup(link => (link.ProviderId, link.ExternalIdHash), link => (Guid?)link.CanonicalRecordingId);
        var recordingsBySnapshot = decisions.ToLookup(match => match.ExternalSnapshotId, match => match.CanonicalRecordingId);
        var snapshotsByRecording = snapshots.SelectMany(snapshot => recordingsByKey[(snapshot.ProviderId, snapshot.ExternalIdHash)]
                .Concat(recordingsBySnapshot[snapshot.Id]).Where(id => id.HasValue).Distinct().Select(id => (Recording: id!.Value, Snapshot: snapshot)))
            .ToLookup(item => item.Recording, item => item.Snapshot);
        ExternalMetadataSnapshotRecord? Choose(string id, string provider, string externalId)
        {
            var recording = resolved.GetValueOrDefault(id);
            var candidates = provider == "allstarr" && recording != null
                ? snapshotsByRecording[recording.Id]
                : snapshotsByExternalId[CanonicalCatalogKeys.Hash(externalId)].Where(snapshot => registry.ResolveProviderId(snapshot.ProviderId) == provider);
            return candidates.OrderByDescending(item => item.ResourceKind == "track").ThenByDescending(item => item.RetrievedAt)
                .ThenByDescending(item => item.SnapshotVersion).FirstOrDefault();
        }
        var chosen = external.Where(source => !native.ContainsKey(source.Id)).Select(source => Choose(source.Id, source.Provider, source.ExternalId))
            .OfType<ExternalMetadataSnapshotRecord>().Select(item => item.Id).Distinct().ToArray();
        var payloads = chosen.Length == 0 ? new Dictionary<Guid, string>() : await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => chosen.Contains(item.Id)).ToDictionaryAsync(item => item.Id, item => item.PayloadJson, token);
        var readSongs = new List<(Source Source, CanonicalRecordingIdentity? Recording, ExternalMetadataSnapshotRecord? Snapshot, Song? Song)>();
        foreach (var source in external)
        {
            if (native.ContainsKey(source.Id)) continue;
            var recording = resolved.GetValueOrDefault(source.Id);
            var snapshot = Choose(source.Id, source.Provider, source.ExternalId);
            Song? song = null;
            if (snapshot != null)
            {
                var externalId = source.Provider == "allstarr" ? links.FirstOrDefault(link => link.ProviderId == snapshot.ProviderId && link.ExternalIdHash == snapshot.ExternalIdHash)?.ExternalId ?? "" : source.ExternalId;
                try { song = TrackIdentityService.ReadDisplaySong(payloads.GetValueOrDefault(snapshot.Id) ?? "{}", snapshot.ProviderId, externalId); }
                catch (JsonException) { }
            }
            if (source.Provider != "allstarr") song ??= await ReadCachedSongAsync(execution.RequireActor(), source.Provider, source.ExternalId, accounts, token);
            else if (song == null && recording != null)
                foreach (var link in links.Where(item => item.CanonicalRecordingId == recording.Id && policy.IsEnabled(item.ProviderId)))
                {
                    song = await ReadCachedSongAsync(execution.RequireActor(), link.ProviderId, link.ExternalId, accounts, token);
                    if (song != null) break;
                }
            song ??= observedSongs?.GetValueOrDefault(source.Id);
            readSongs.Add((source, recording, snapshot, song));
        }
        // A mix's songs are stored with the mix, so a read of them (its rows' facts, a page of its tracks) finds them
        // there instead of asking each song's service again, a few at a time.
        var unstored = readSongs.Where(item => item.Song == null && (item.Source.Provider != "allstarr" || item.Recording != null))
            .Select(item => item.Source.Id).ToArray();
        if (unstored.Length > 0 && mixes != null)
        {
            var kept = await mixes.StoredSongsAsync(execution, unstored);
            for (var index = 0; index < readSongs.Count && kept.Count > 0; index++)
                if (readSongs[index].Song == null && kept.GetValueOrDefault(readSongs[index].Source.Id) is { } mixSong)
                    readSongs[index] = readSongs[index] with { Song = mixSong };
        }
        // The copy that names a recording may not say how long it is: Last.fm never does. Another stored copy of it does.
        var unmeasured = readSongs.Where(item => item is { Song: { Duration: not > 0, PreciseDuration: null }, Recording: not null }).ToArray();
        if (unmeasured.Length > 0)
        {
            var copies = unmeasured.Select(item => item.Recording!.Id).Distinct().ToDictionary(id => id, id => snapshotsByRecording[id]
                .GroupBy(copy => (copy.ProviderId, copy.ExternalIdHash)).Select(versions => versions.MaxBy(copy => copy.RetrievedAt)!)
                .OrderByDescending(copy => copy.RetrievedAt).ToArray());
            var copyIds = copies.Values.SelectMany(items => items).Select(copy => copy.Id).Distinct().ToArray();
            var said = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => EF.Parameter(copyIds).Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.PayloadJson, token);
            foreach (var item in unmeasured)
                item.Song!.Duration = copies[item.Recording!.Id].Select(copy => LengthOf(said.GetValueOrDefault(copy.Id), copy.ProviderId))
                    .FirstOrDefault(length => length is > 0) ?? item.Song.Duration;
        }
        Step("stored songs");
        // A song nothing is stored or cached for here, such as a song played long ago, is still the song the media-server
        // item route opens: it is read from its service the same way, a few at a time and within a time limit, instead
        // of being reported missing. A recording is read from the services its verified links name.
        // A recording id that names no recording is unknown, and stays so.
        var unread = readSongs.Where(item => item.Song == null && (item.Source.Provider != "allstarr" || item.Recording != null))
            .Select(item => new SongFetch(item.Source, item.Source.Provider != "allstarr" ? [] : links
                .Where(link => link.CanonicalRecordingId == item.Recording!.Id && policy.IsEnabled(link.ProviderId))
                .Select(link => (link.ProviderId, link.ExternalId)).Distinct().Take(2).ToArray()))
            .ToArray();
        var fetched = unread.Length == 0 || gateway == null ? new Dictionary<string, Song>(StringComparer.Ordinal)
            : await FetchSongsAsync(execution, unread, policy);
        foreach (var (source, recording, snapshot, stored) in readSongs)
        {
            var song = stored ?? fetched.GetValueOrDefault(source.Id);
            if (song == null || source.Provider != "allstarr" && !policy.IsEnabled(song.ExternalProvider!) || !policy.Includes(song)) continue;
            song.Id = source.Id;
            song.CanonicalRecordingId = recording?.Id ?? (stored == null ? song.CanonicalRecordingId : null) ??
                decisions.Where(item => item.ExternalSnapshotId == snapshot?.Id).MaxBy(item => item.DecisionVersion)?.CanonicalRecordingId;
            song.Isrc = recording?.Isrc ?? song.Isrc;
            // Catalog metadata may advertise a format; only measured facts populate audio.
            song.Codec = null;
            song.BitDepth = null;
            song.SampleRate = null;
            song.Bitrate = null;
            songs[source.Id] = song;
            if (snapshot != null) selectedSnapshots[source.Id] = snapshot;
        }
        Step("songs");
        if (identities is ITrackMediaFactsStore mediaFacts)
            await mediaFacts.ApplyStoredMediaFactsAsync(execution.RequireActor(), songs.Values.ToArray(), token);
        Step("media facts");
        // A serving provider names the service a song would play from. A song the household keeps plays from that copy,
        // so it names the service the copy was downloaded from; any other song names its route's service, which a song
        // found through a service that cannot play it (a ListenBrainz or Last.fm mix) needs as much as a recording does.
        Guid? RecordingOf(Source source) => resolved.GetValueOrDefault(source.Id)?.Id ?? songs.GetValueOrDefault(source.Id)?.CanonicalRecordingId;
        var routed = resolveServingProvider ? external.Where(source => songs.ContainsKey(source.Id)).ToArray() : Array.Empty<Source>();
        var keptSources = routed.Length == 0 || keptRecordings == null ? new Dictionary<Guid, string>()
            : await keptRecordings.FindAsync(routed.Select(RecordingOf).OfType<Guid>().ToArray(), token);
        var keptProviders = routed.Where(source => RecordingOf(source) is { } recording && keptSources.ContainsKey(recording))
            .ToDictionary(source => source.Id, source => keptSources[RecordingOf(source)!.Value], StringComparer.Ordinal);
        // Each song's playback route is planned on its own, so a playlist's songs are planned a few at a time. They share
        // the listener's accounts and one read of the recordings' links.
        var routing = execution with { RouteBatch = new(routed.Select(RecordingOf).OfType<Guid>().Distinct().ToArray()) };
        using var routeGate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        var servingProviders = (await Task.WhenAll(routed.Where(source => !keptProviders.ContainsKey(source.Id) &&
                (source.Provider == "allstarr" || !registry.DeliversAudio(source.Provider)))
            .Select(async source =>
            {
                using (RequestTiming.Current?.Stage("lock")) await routeGate.WaitAsync(token);
                var recording = RecordingOf(source);
                try
                {
                    return (source.Id, Provider: gateway == null ? null : await gateway.GetStreamingProviderAsync(routing,
                        recording == null ? source.Provider : "allstarr", recording?.ToString("D") ?? source.ExternalId));
                }
                finally { routeGate.Release(); }
            }))).ToDictionary(item => item.Id, item => item.Provider, StringComparer.Ordinal);
        foreach (var (id, provider) in keptProviders) servingProviders[id] = provider;
        Step("serving routes");
        var providers = new Dictionary<string, ItemDetailsProvider?>(StringComparer.Ordinal);
        var providerIds = songs.Values.Select(item => item.ExternalProvider!).Concat(servingProviders.Values.OfType<string>()).Distinct(StringComparer.Ordinal).ToArray();
        var icons = await ProviderArtworkResolver.ResolveIconsAsync(http.RequestServices, providerIds, token);
        foreach (var providerId in providerIds)
        {
            providers[providerId] = registry.TryGet(providerId, out var descriptor)
                ? icons.GetValueOrDefault(providerId)?.Provider(providerId, descriptor!.DisplayName) ?? new(providerId, descriptor!.DisplayName, null) : null;
        }
        var choices = recordingIds.Length == 0 ? [] : await db.RecordingLyricsChoices.AsNoTracking().Where(item => recordingIds.Contains(item.CanonicalRecordingId) &&
            item.RevokedAt == null && (item.OwnerUserId == owner || item.OwnerUserId == null)).ToArrayAsync(token);
        var lyricsEndpoint = (await settings.GetAsync("LyricsPlus:BaseUrl", token)).NormalizedValue;
        var retainedLyrics = refreshStore == null ? new Dictionary<Guid, allstarr.Models.Lyrics.LyricsInfo>() :
            await refreshStore.RetainedAsync(execution, recordingIds);
        Step("lyrics choices");
        var libraryProvider = native.Count > 0 ? await http.RequestServices.GetRequiredService<LibraryProviderResolver>().ResolveAsync(http, execution) : null;
        // Each song's match and lyrics reads stand alone, so a batch reads a few songs at once instead of one after another.
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        var matchTiming = new ItemMatchTiming();
        http.Items[typeof(ItemMatchTiming)] = matchTiming;
        // Each song finds its snapshot and decision through these instead of scanning every snapshot against every
        // decision and link, which cost about ten milliseconds a song on a mix.
        var snapshotOrder = snapshots.Select((item, index) => (item.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var snapshotsById = snapshots.ToDictionary(item => item.Id);
        var snapshotsByKey = snapshots.ToLookup(item => (item.ProviderId, item.ExternalIdHash));
        var snapshotsDecidedFor = decisions.Where(item => item.CanonicalRecordingId.HasValue)
            .ToLookup(item => item.CanonicalRecordingId!.Value, item => item.ExternalSnapshotId);
        var linkedKeys = links.ToLookup(link => link.CanonicalRecordingId, link => (link.ProviderId, link.ExternalIdHash));
        var decisionsBySnapshot = decisions.ToLookup(item => item.ExternalSnapshotId);
        Step("states and choices");
        var prepared = System.Diagnostics.Stopwatch.GetTimestamp();
        var built = await Task.WhenAll(requested.Select(async id =>
        {
            using (RequestTiming.Current?.Stage("lock")) await gate.WaitAsync(token);
            var itemStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            try { return (Id: id, Details: await ReadItemAsync(id)); }
            finally
            {
                Interlocked.Add(ref itemTicks, System.Diagnostics.Stopwatch.GetElapsedTime(itemStarted).Ticks);
                gate.Release();
            }
        }));
        var items = built.Where(item => item.Details != null).ToDictionary(item => item.Id, item => item.Details!, StringComparer.Ordinal);
        logger?.Log(System.Diagnostics.Stopwatch.GetElapsedTime(started) >= SlowRead ? LogLevel.Information : LogLevel.Debug,
            "Item details timing: prepare {Prepare} ms ({PrepareSteps} ms), songs {Songs} ms, matches {Matches} ms ({MatchSteps} ms), lyrics {Lyrics} ms (stored reads {LyricsReads} ms over {LyricsReadCount}, {LyricsFound} found), lookups {Lookups} ms, files {Files} ms and counts {Counts} ms of {Items} ms summed over {Count} songs",
            (int)System.Diagnostics.Stopwatch.GetElapsedTime(started, prepared).TotalMilliseconds, string.Join(", ", steps),
            (int)System.Diagnostics.Stopwatch.GetElapsedTime(prepared).TotalMilliseconds,
            (int)TimeSpan.FromTicks(Interlocked.Read(ref matchTicks)).TotalMilliseconds, matchTiming,
            (int)TimeSpan.FromTicks(Interlocked.Read(ref lyricsTicks)).TotalMilliseconds,
            (int)TimeSpan.FromTicks(lyricsCache.Ticks).TotalMilliseconds, lyricsCache.Reads, lyricsCache.Found,
            (int)TimeSpan.FromTicks(Interlocked.Read(ref lookupTicks)).TotalMilliseconds,
            (int)TimeSpan.FromTicks(Interlocked.Read(ref fileTicks)).TotalMilliseconds,
            (int)TimeSpan.FromTicks(Interlocked.Read(ref countTicks)).TotalMilliseconds,
            (int)TimeSpan.FromTicks(Interlocked.Read(ref itemTicks)).TotalMilliseconds, requested.Length);
        using var serialization = RequestTiming.Current?.Stage("serialize");
        var response = new ItemDetailsResponse(ids.Where(items.ContainsKey).Select(id => items[id]).ToArray(), ids.Where(id => !items.ContainsKey(id)).ToArray())
        {
            MatchesLeftOut = !matchSummaries && snapshots.Length > 0
        };
        return (response, songs);

        // Without a route, a song names the service its metadata came from, and no service when that one cannot play it.
        ItemDetailsProvider? ServiceProvider(string id, Song song)
        {
            if (!resolveServingProvider) return providers.GetValueOrDefault(song.ExternalProvider!);
            var provider = servingProviders.GetValueOrDefault(id) ?? song.ExternalProvider;
            return registry.DeliversAudio(provider) ? providers.GetValueOrDefault(provider) : null;
        }

        async Task<ItemDetails?> ReadItemAsync(string id)
        {
            using var matching = RequestTiming.Current?.Stage("match");
            var lookupStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var song = songs.GetValueOrDefault(id);
            if (song == null && !native.ContainsKey(id)) return null;
            var local = library.FirstOrDefault(item => SameNativeId(item.BackendItemId, localIds.GetValueOrDefault(id) ?? id));
            var identity = song == null && local?.CanonicalRecordingId is { } localRecording
                ? resolved.GetValueOrDefault(localRecording.ToString("D")) : resolved.GetValueOrDefault(id);
            var recordingId = identity?.Id ?? song?.CanonicalRecordingId;
            var snapshot = selectedSnapshots.GetValueOrDefault(id);
            if (snapshot == null && recordingId is { } wanted)
                snapshot = snapshotsDecidedFor[wanted].Select(snapshotsById.GetValueOrDefault).OfType<ExternalMetadataSnapshotRecord>()
                    .Concat(linkedKeys[wanted].SelectMany(key => snapshotsByKey[key])).DistinctBy(item => item.Id)
                    .OrderByDescending(item => item.ResourceKind == "track").ThenByDescending(item => item.RetrievedAt)
                    .ThenByDescending(item => item.SnapshotVersion).ThenBy(item => snapshotOrder[item.Id]).FirstOrDefault();
            var decision = snapshot == null ? null : decisionsBySnapshot[snapshot.Id].MaxBy(item => item.DecisionVersion);
            var authority = snapshot == null ? null : layers[snapshot.Id];
            Interlocked.Add(ref lookupTicks, System.Diagnostics.Stopwatch.GetElapsedTime(lookupStarted).Ticks);
            var match = snapshot == null || decision == null && authority?.Effective == null ? null : new ItemDetailsMatch(
                authority?.Effective is { } effective ? effective.Decision == ManualOverrideDecision.Pin ? "pinned" : "rejected" : decision!.State.ToString().ToLowerInvariant(),
                decision != null && double.IsFinite(decision.Confidence) ? Math.Clamp(decision.Confidence, 0, 1) : null, authority?.EffectiveScope ?? "automatic");
            if (snapshot != null && matchSummaries)
            {
                var matchId = local != null && recordingId.HasValue ? CanonicalRecordingRecord.DefaultPublicId(recordingId.Value) : id;
                var matchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var effectiveMatch = await matches.ReadSummaryAsync(http, execution, matchId, libraryMemo);
                Interlocked.Add(ref matchTicks, System.Diagnostics.Stopwatch.GetElapsedTime(matchStarted).Ticks);
                if (effectiveMatch != null) match = new(effectiveMatch.State, effectiveMatch.Confidence, effectiveMatch.Authority);
            }
            var filesStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var state = states.FirstOrDefault(item => item.ItemId == id && item.IsFavorite);
            var storedFile = retained.FirstOrDefault(item => item.RecordingId == recordingId && File.Exists(item.File.CanonicalPath));
            var kept = state == null ? null : retained.FirstOrDefault(item => item.RecordingId == recordingId &&
                references.Any(reference => reference.ManagedFileId == item.File.Id && reference.ReferenceKey == $"heart:{state.Id:N}") && File.Exists(item.File.CanonicalPath));
            var action = state == null ? null : actions.FirstOrDefault(item => item.EventId == state.LastEventId);
            var keep = kept != null ? new ItemDetailsKeep("kept", null) : ItemDetailsKeep.For(action);
            Interlocked.Add(ref fileTicks, System.Diagnostics.Stopwatch.GetElapsedTime(filesStarted).Ticks);
            var choice = choices.Where(item => item.CanonicalRecordingId == recordingId).OrderByDescending(item => item.OwnerUserId == owner).FirstOrDefault();
            var lyricsSong = song ?? (local == null ? null : new Song
            {
                Id = id,
                Title = local.Title,
                Artist = local.Artist,
                Artists = [local.Artist],
                Album = local.Album ?? "",
                Isrc = local.Isrc,
                PreciseDuration = local.DurationMilliseconds is > 0 ? TimeSpan.FromMilliseconds(local.DurationMilliseconds.Value) : null,
                Duration = local.DurationMilliseconds is > 0 ? (int)(local.DurationMilliseconds.Value / 1000) : null,
                IsLocal = true,
                ExplicitContentLyrics = native[id].Rating
            });
            var lyricsStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var lyrics = await StoredItemLyrics.ReadAsync(lyricsCache, lyricsSong, recordingId, choice?.SourceId, storedFile?.File.CanonicalPath,
                policy, lyricsEndpoint, execution, accounts, links, token,
                recordingDurationMs: recordingId.HasValue ? recordings.GetValueOrDefault(recordingId.Value)?.DurationMilliseconds : null,
                automaticLyrics: choice == null && recordingId.HasValue ? retainedLyrics.GetValueOrDefault(recordingId.Value) : null);
            Interlocked.Add(ref lyricsTicks, System.Diagnostics.Stopwatch.GetElapsedTime(lyricsStarted).Ticks);
            var audio = song == null || song.Codec == null && song.BitDepth == null && song.SampleRate == null && song.Bitrate == null ? null :
                new ItemDetailsAudio(song.Codec, song.BitDepth, song.SampleRate, song.Bitrate);
            if (audio == null && kept?.Artifact is { } artifact &&
                (artifact.Codec != null || artifact.BitDepth != null || artifact.SampleRate != null || artifact.Bitrate != null))
                audio = new(artifact.Codec, artifact.BitDepth, artifact.SampleRate, artifact.Bitrate);
            var explicitContent = (song?.ExplicitContentLyrics ?? native.GetValueOrDefault(id)?.Rating) switch { 1 => true, 0 or 3 => false, _ => (bool?)null };
            explicitContent ??= recordingId.HasValue ? recordings.GetValueOrDefault(recordingId.Value)?.IsExplicit : null;
            var countStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var counted = playCounts.Where(item => recordingId.HasValue && item.Key.CanonicalRecordingId == recordingId ||
                local != null && item.Key.LibraryTrackId == local.Id || item.Key.TrackReference == id ||
                SameNativeId(item.Key.TrackReference, localIds.GetValueOrDefault(id) ?? id)).ToArray();
            Interlocked.Add(ref countTicks, System.Diagnostics.Stopwatch.GetElapsedTime(countStarted).Ticks);
            var isSong = song != null || local != null || native.GetValueOrDefault(id)?.IsSong == true;
            var provider = song == null ? libraryProvider : ServiceProvider(id, song);
            return new ItemDetails(id, song != null, recordingId?.ToString("D"), identity?.Isrc ?? song?.Isrc ?? local?.Isrc ?? identifiers.FirstOrDefault(item => item.RecordingId == recordingId)?.Value,
                provider, audio, explicitContent,
                song == null ? native[id].Saved : saved.Contains(id), keep, match, lyrics)
            {
                PlayCount = isSong ? counted.Sum(item => item.Count) : null,
                LastPlayedAt = isSong ? counted.Select(item => item.Last).Max() : null,
                OnlyAtProvider = song != null && local == null && provider != null && recordingId is { } played &&
                    playedFrom[played].Distinct(StringComparer.Ordinal).ToArray() is [var service] && service == ServiceCatalog.Of(provider.Id)
            };
        }
    }

    private async Task<Dictionary<string, NativeDetails>> ReadNativeAsync(HttpContext http, ProtocolExecutionContext execution, string[] ids,
        EffectiveProviderPolicySnapshot policy, IReadOnlyDictionary<string, JsonElement>? libraryItems)
    {
        var result = new Dictionary<string, NativeDetails>(StringComparer.Ordinal);
        if (ids.Length == 0) return result;
        void Use(JsonElement item, IEnumerable<string> requested)
        {
            if (!item.TryGetProperty("Id", out var value) || value.GetString() is not { } id) return;
            var rating = item.TryGetProperty("OfficialRating", out var field) && field.ValueKind == JsonValueKind.String
                ? CleanOnlyProtocolContent.Rating(field.GetString()) : null;
            if (policy.Preferences.ExplicitFilter == "CleanOnly" && rating is not (0 or 3)) return;
            foreach (var requestedId in requested.Where(requestedId => SameNativeId(id, requestedId)))
                result[requestedId] = new(item.TryGetProperty("UserData", out var data) && data.TryGetProperty("IsFavorite", out var favorite) && favorite.ValueKind == JsonValueKind.True, rating,
                    item.TryGetProperty("Type", out var type) && type.GetString() == "Audio");
        }
        // Songs the caller already read from the media server, with their user data, are not asked for again.
        var unread = new List<string>();
        foreach (var id in ids)
        {
            if (libraryItems != null && FindNative(libraryItems, id) is { } known) Use(known, [id]);
            else unread.Add(id);
        }
        // The media server answers a read by id for a song in any library, also one closed to the listener, so only songs
        // in the listener's own libraries are asked for at all.
        var readable = await libraryAccess.ReadableSongsAsync(execution, unread);
        // The media server answers at most 100 items a request, so longer lists are asked for 100 at a time.
        foreach (var batch in unread.Where(readable.Contains).GroupBy(id => Guid.TryParse(id, out _)).SelectMany(group => group.Chunk(100)))
        {
            var (body, status) = await jellyfin.GetJsonAsync(JellyfinItemRoutes.Items(execution.VerifiedBackendPrincipalId),
                new() { ["ids"] = string.Join(',', batch), ["limit"] = "100", ["enableUserData"] = "true" }, http.Request.Headers, execution.CancellationToken);
            using var responseBody = body;
            if (status is 400 or 401 or 403 or 404) continue;
            if (status != 200 || body == null) throw new HttpRequestException("Library details are unavailable.");
            if (!body.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray()) Use(item, batch);
        }
        return result;
    }

    /// <summary>The media server item read earlier for this id, by the same id or the same GUID spelled another way.</summary>
    internal static JsonElement? FindNative(IReadOnlyDictionary<string, JsonElement> items, string id) =>
        items.TryGetValue(id, out var exact) ? exact :
        Guid.TryParse(id, out var wanted) ? items.Where(pair => Guid.TryParse(pair.Key, out var key) && key == wanted)
            .Select(pair => (JsonElement?)pair.Value).FirstOrDefault() : null;

    private sealed record Source(string Id, string Provider, string ExternalId);
    private sealed record SongFetch(Source Source, IReadOnlyList<(string Provider, string ExternalId)> Linked);
    private sealed record NativeDetails(bool Saved, int? Rating, bool IsSong);

    private static bool SameNativeId(string first, string second) => first == second ||
        Guid.TryParse(first, out var firstId) && Guid.TryParse(second, out var secondId) && firstId == secondId;

    // How long a read waits for songs fetched from their services, how many it fetches at once, how long a fetch still
    // running then may go on to fill the cache for the next read, and how long a song its service doesn't know is not
    // asked for again.
    // An app is waiting on this read (a mix page, a facts batch), so it waits briefly; what is still running fills the
    // cache for the next read rather than holding the screen.
    private static readonly TimeSpan FetchBudget = TimeSpan.FromSeconds(3);
    private const int FetchConcurrency = 6;
    private static readonly TimeSpan FetchLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UnknownSongKept = TimeSpan.FromMinutes(5);
    // An app asks for these many times an hour, so only a slow read says in the regular log where its time went.
    private static readonly TimeSpan SlowRead = TimeSpan.FromSeconds(1);

    private async Task<Dictionary<string, Song>> FetchSongsAsync(ProtocolExecutionContext execution, IReadOnlyList<SongFetch> wanted,
        EffectiveProviderPolicySnapshot policy)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        var sources = wanted.Select(item => item.Source).ToArray();
        // Turning a source on lets a recording be read from more services, which is another question.
        string UnknownKey(SongFetch item) => $"item-details:unknown-song:{owner:N}:{item.Source.Provider}:{item.Source.ExternalId}" +
            string.Concat(item.Linked.Select(link => ":" + link.Provider).Order(StringComparer.Ordinal));
        // The fetches run on their own time limit, not the request's: one still running when the read stops waiting
        // finishes into the metadata cache, where the next read finds it.
        var limit = new CancellationTokenSource(FetchLimit);
        var detached = ClientApiV2.V2AutoplayReader.Bounded(execution, DateTimeOffset.UtcNow + FetchLimit, limit.Token);
        var gate = new SemaphoreSlim(FetchConcurrency);
        Task<(Song? Song, string Outcome)>[] fetches;
        // Nothing of the request travels with a fetch that may outlast it, except that somebody waits for it until then.
        using (ExecutionContext.SuppressFlow())
            fetches = wanted.Select(item => Task.Run(ProviderRequestPriority.StillWaitedFor<(Song? Song, string Outcome)>(async () =>
            {
                var source = item.Source;
                // A source the listener turned off is never asked; one that said it lacks the song isn't asked again soon.
                if (source.Provider != "allstarr" && !policy.IsEnabled(source.Provider)) return (null, "off");
                try
                {
                    if (cache.IsEnabled && await cache.ExistsAsync(UnknownKey(item))) return (null, "unknown");
                    await gate.WaitAsync(limit.Token);
                    Song? song = null;
                    // A recording is read from its linked services, else as stored: finding it a source anew means
                    // searching every service, which playback does when it is played, not a read of its details.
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
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        logger?.Log(elapsed >= SlowRead ? LogLevel.Information : LogLevel.Debug,
            "Item details fetched {Fetched} of {Wanted} songs from their services in {ElapsedMs} ms ({Outcomes}; by source {Sources})",
            songs.Count, sources.Length, (int)elapsed.TotalMilliseconds,
            string.Join(", ", results.GroupBy(item => item.Fetched.Outcome).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key} {group.Count()}")),
            string.Join(", ", results.GroupBy(item => item.Source.Provider).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key} {group.Count(item => item.Fetched.Song != null)}/{group.Count()}")));
        return songs;
    }

    private async Task<Song?> ReadCachedSongAsync(ProviderActorContext actor, string provider, string externalId,
        IReadOnlyList<ProviderAccountRecord> accounts, CancellationToken token)
    {
        var contexts = accounts.Where(item => item.ProviderId == provider).Select(item => new ProviderAccountContext(
            item.Id, item.ProviderId, item.Scope, item.Revision, ownerUserId: item.OwnerUserId, secretReferenceId: item.SecretReferenceId));
        foreach (var account in contexts.Cast<ProviderAccountContext?>().Prepend(null))
            foreach (var detail in new[] { true, false })
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var payload = await cache.GetStringAsync(ProtocolProviderGateway.MetadataCacheKey(actor, provider,
                        ProviderResourceKind.Track, externalId, detail, account));
                    if (payload == null || TrackIdentityService.ReadDisplaySong(payload, provider, externalId) is not { } song) continue;
                    return song;
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
        return null;
    }

    private static bool ValidProvider(string provider)
    {
        try { ProviderContractValidation.ProviderId(provider, nameof(provider)); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool AvailableFile(FilePlacementService placement, ManagedFileOwnershipEntity file, CancellationToken token)
    {
        try { placement.VerifyOwnedFileIdentity(EfManagedFileOwnershipStore.Map(file)!, token); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Counts how long lyric checks spend reading stored lyrics, apart from judging them.
    private sealed class TimedCache(IApplicationCache inner) : IApplicationCache
    {
        private long ticks;
        private int reads;
        private int found;
        public long Ticks => Interlocked.Read(ref ticks);
        public int Reads => Volatile.Read(ref reads);
        public int Found => Volatile.Read(ref found);
        public bool IsEnabled => inner.IsEnabled;

        public async Task<string?> GetStringAsync(string key) => Count(System.Diagnostics.Stopwatch.GetTimestamp(), await inner.GetStringAsync(key));

        public async Task<T?> GetAsync<T>(string key) where T : class => Count(System.Diagnostics.Stopwatch.GetTimestamp(), await inner.GetAsync<T>(key));

        public Task<bool> SetStringAsync(string key, string value, TimeSpan? expiry = null) => inner.SetStringAsync(key, value, expiry);

        public Task<bool> SetAsync<T>(string key, T value, TimeSpan? expiry = null) where T : class => inner.SetAsync(key, value, expiry);

        public Task<bool> DeleteAsync(string key) => inner.DeleteAsync(key);

        public Task<bool> ExistsAsync(string key) => inner.ExistsAsync(key);

        public Task<int> DeleteByPatternAsync(string pattern) => inner.DeleteByPatternAsync(pattern);

        public Task<int> PurgeAllAsync() => inner.PurgeAllAsync();

        private T? Count<T>(long started, T? value) where T : class
        {
            Interlocked.Add(ref ticks, System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks);
            Interlocked.Increment(ref reads);
            if (value != null) Interlocked.Increment(ref found);
            return value;
        }
    }
}
