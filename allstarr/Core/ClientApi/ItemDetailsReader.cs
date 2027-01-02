using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using System.Diagnostics;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Favorites;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApi;

public sealed partial class ItemDetailsReader(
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
    // An app asks for these many times an hour, so only a slow read says in the regular log where its time went.
    private static readonly TimeSpan SlowRead = TimeSpan.FromSeconds(1);

    // Songs of one read whose match, lyrics or playback route are looked up side by side.
    private static readonly int ItemsAtOnce = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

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

    internal async Task<(ItemDetailsResponse Response, IReadOnlyDictionary<string, Song> Songs)> ReadWithSongsAsync(
        HttpContext http, ProtocolExecutionContext execution, string[] ids, bool resolveServingProvider = false,
        IReadOnlyDictionary<string, Song>? observedSongs = null, IReadOnlyDictionary<string, JsonElement>? libraryItems = null,
        bool matchSummaries = true)
    {
        using var building = RequestTiming.Current?.Stage("build");
        var read = new DetailsRead(http, execution, ids.Distinct(StringComparer.Ordinal).ToArray(), new TimedCache(cache));
        var timing = read.Timing;
        await FindLibraryCopiesAsync(read);
        timing.Step("library copies");
        await ReadLibraryItemsAsync(read, libraryItems);
        timing.Step("media server");
        await using var db = await factory.CreateDbContextAsync(read.Token);
        await ReadRecordingsAsync(read, db);
        timing.Step("recordings");
        await ReadSnapshotsAsync(read, db);
        timing.Step("snapshots");
        // Without summaries a song's match is its stored decision. A summary also weighs the library as it is now, which can
        // mean indexing all of it first, so it loads on its own connection beside the reads below.
        var summaries = matchSummaries && read.Snapshots.Length > 0 ? LoadMatchSummariesAsync(read) : null;
        await ReadDecisionsAsync(read, db);
        timing.Step("decisions");
        await ReadLinksAsync(read, db);
        timing.Step("links");
        await ReadStoredRecordsAsync(read, db);
        timing.Step("stored records");
        // The request's own items change from here on, so the summaries finish first.
        if (summaries != null) ItemMatchReader.UseSummaries(http, await summaries);
        timing.Step("match summaries");
        IReadOnlyList<FavoriteViewItem> saved = read.External.Length == 0 ? [] : await favorites.ReadForRequestAsync(http);
        read.Saved = saved.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
        timing.Step("favourites");
        await ReadFavoriteStatesAsync(read, db);
        timing.Step("favourite states");
        await ReadKeptFilesAsync(read, db);
        timing.Step("kept files");
        var found = await ReadStoredSongsAsync(read, db, observedSongs);
        timing.Step("stored songs");
        KeepSongs(read, found, await FetchUnreadSongsAsync(read, found));
        timing.Step("songs");
        await ReadGuestsAsync(read, db);
        timing.Step("guests");
        await ReadMatchedSongsAsync(read, db);
        await ReadPlaysAsync(read, db);
        timing.Step("plays");
        if (identities is ITrackMediaFactsStore mediaFacts)
            await mediaFacts.ApplyStoredMediaFactsAsync(execution.RequireActor(), read.Songs.Values.ToArray(), read.Token);
        timing.Step("media facts");
        if (resolveServingProvider) await PlanServingProvidersAsync(read);
        timing.Step("serving routes");
        await NameProvidersAsync(read);
        await ReadLyricsChoicesAsync(read, db);
        timing.Step("lyrics choices");
        read.LibraryProvider = read.Native.Count > 0 ? await http.RequestServices.GetRequiredService<LibraryProviderResolver>().ResolveAsync(http, execution) : null;
        http.Items[typeof(ItemMatchTiming)] = timing.MatchSteps;
        timing.Step("states and choices");
        var items = await BuildItemsAsync(read, resolveServingProvider, matchSummaries);
        timing.Log(logger, read.LyricsCache, read.Requested.Length);
        using var serialization = RequestTiming.Current?.Stage("serialize");
        var response = new ItemDetailsResponse(ids.Where(items.ContainsKey).Select(id => items[id]).ToArray(), ids.Where(id => !items.ContainsKey(id)).ToArray())
        {
            MatchesLeftOut = !matchSummaries && read.Snapshots.Length > 0
        };
        return (response, read.Songs);
    }

    private async Task FindLibraryCopiesAsync(DetailsRead read)
    {
        read.External = read.Requested.Where(id => id.Length <= 500).Select(id => (Id: id, Parsed: LocalLibraryService.ParseExternalResource(id)))
            .Where(item => item.Parsed.isExternal && item.Parsed.type == "song" && ValidProvider(item.Parsed.provider!))
            .Select(item => new Source(item.Id, registry.ResolveProviderId(item.Parsed.provider!), item.Parsed.externalId!)).ToArray();
        if (libraryIndex == null || read.External.Length == 0) return;
        var known = await identities.ResolveRecordingsAsync(read.Execution.RequireActor(), read.External.Select(source => source.Id).ToArray(), read.Token);
        foreach (var (id, recording) in known) read.Resolved[id] = recording;
        var lookups = read.External.Where(source => known.GetValueOrDefault(source.Id) != null).Select(source => new LibraryRecordingLookup(
            source.Id, known[source.Id]!.Id, known[source.Id]!.Isrc, source.Provider, source.ExternalId)).ToArray();
        if (lookups.Length > 0) read.LocalIds = await libraryIndex.FindKnownRecordingTracksAsync(read.Execution, lookups, read.Token);
    }

    private async Task ReadLibraryItemsAsync(DetailsRead read, IReadOnlyDictionary<string, JsonElement>? libraryItems)
    {
        var nativeIds = read.Requested.Where(id => !id.StartsWith("ext-", StringComparison.Ordinal) &&
            id.Length is > 0 and <= 500 && !id.Contains(',')).Concat(read.LocalIds.Values).Distinct(StringComparer.Ordinal).ToArray();
        read.Policy = read.Execution.Policy ?? await policies.ResolveForUserAsync(read.Owner, read.Token);
        read.Native = await ReadNativeAsync(read.Http, read.Execution, nativeIds, read.Policy, libraryItems);
        foreach (var pair in read.LocalIds)
            if (read.Native.TryGetValue(pair.Value, out var saved)) read.Native[pair.Key] = saved;
        read.NativeLookupIds = nativeIds.SelectMany(LibraryItemAccess.Spellings).Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task ReadRecordingsAsync(DetailsRead read, AllstarrDbContext db)
    {
        var (owner, protocol, instance, nativeLookupIds) = (read.Owner, read.Protocol, read.Execution.BackendInstanceId, read.NativeLookupIds);
        if (nativeLookupIds.Length > 0)
            read.Library = await db.LibraryTracks.AsNoTracking().Where(item => item.OwnerUserId == owner &&
                item.Protocol == protocol && item.BackendInstanceId == instance && nativeLookupIds.Contains(item.BackendItemId))
                .ToArrayAsync(read.Token);
        var remaining = read.External.Select(item => item.Id).Concat(read.Library.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value.ToString("D"))).Where(id => !read.Resolved.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (remaining.Length > 0)
            foreach (var item in await identities.ResolveRecordingsAsync(read.Execution.RequireActor(), remaining, read.Token)) read.Resolved[item.Key] = item.Value;
        read.RecordingIds = read.Resolved.Values.OfType<CanonicalRecordingIdentity>().Select(item => item.Id).Distinct().ToArray();
    }

    // The snapshots behind these songs are found through their hash, their linked identity or a decision naming the
    // recording: three indexed lookups, since one query asking all three scans every snapshot the listener has.
    private async Task ReadSnapshotsAsync(DetailsRead read, AllstarrDbContext db)
    {
        var (owner, protocol, instance, principal, recordingIds, token) =
            (read.Owner, read.Protocol, read.Execution.BackendInstanceId, read.Execution.VerifiedBackendPrincipalId, read.RecordingIds, read.Token);
        var hashes = read.External.Select(item => CanonicalCatalogKeys.Hash(item.ExternalId)).Distinct().ToArray();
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
        read.PlayedFrom = linkedIdentities.Select(item => item.Link).Where(link => link.ResourceKind == ProviderResourceKind.Track &&
            CatalogIdentityPolicy.IsPlaybackEligible(link) && registry.DeliversAudio(link.ProviderId))
            .ToLookup(link => link.CanonicalRecordingId, link => ServiceCatalog.Of(link.ProviderId));
        var decidedSnapshots = recordingIds.Length == 0 ? [] : await db.TrackMatches.AsNoTracking()
            .Where(match => match.OwnerUserId == owner && match.CanonicalRecordingId.HasValue && recordingIds.Contains(match.CanonicalRecordingId.Value))
            .Select(match => match.ExternalSnapshotId).Distinct().ToArrayAsync(token);
        // A song has many snapshots, mostly of plays, and only the chosen one's payload is read, so payloads load later.
        var found = new List<ExternalMetadataSnapshotRecord>();
        if (hashes.Length > 0) await AddAsync(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => hashes.Contains(item.ExternalIdHash)));
        if (linkedIds.Length > 0)
            await AddAsync(db.ExternalMetadataSnapshots.AsNoTracking()
                .Where(item => item.ProviderTrackIdentityId.HasValue && linkedIds.Contains(item.ProviderTrackIdentityId.Value)));
        if (decidedSnapshots.Length > 0) await AddAsync(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => decidedSnapshots.Contains(item.Id)));
        read.Snapshots = found.DistinctBy(item => item.Id).ToArray();

        async Task AddAsync(IQueryable<ExternalMetadataSnapshotRecord> query) => found.AddRange(await query.Where(item => item.OwnerUserId == owner &&
            item.Protocol == protocol && item.BackendInstanceId == instance && item.BackendPrincipalId == principal &&
            (item.ResourceKind == "track" || item.ResourceKind == "playback-metadata") &&
            (item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == owner)))).Select(WithoutPayload).ToArrayAsync(token));
    }

    private Task<ItemMatchReader.SummaryBatch> LoadMatchSummariesAsync(DetailsRead read)
    {
        var recordings = read.Requested.Select(id => (Id: id, Recording: read.Resolved.GetValueOrDefault(id)?.Id ?? read.LibraryTrack(id)?.CanonicalRecordingId))
            .SelectMany(item => item.Recording.HasValue ? new[] { item, (Id: CanonicalRecordingRecord.DefaultPublicId(item.Recording.Value), item.Recording) } : new[] { item })
            .DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => item.Recording, StringComparer.Ordinal);
        return matches.LoadSummariesAsync(read.Execution, recordings, read.LibraryMemo);
    }

    // Reads only fields stored before a decision's candidate list, its largest column: for one stored after it, such as when it was
    // decided, SQLite reads the whole list. The versions of a snapshot's decisions are unique, so the latest needs no time.
    private static async Task ReadDecisionsAsync(DetailsRead read, AllstarrDbContext db)
    {
        var (owner, snapshotIds) = (read.Owner, read.Snapshots.Select(item => item.Id).ToArray());
        if (snapshotIds.Length == 0) return;
        read.Decisions = await db.TrackMatches.AsNoTracking().Where(item => item.OwnerUserId == owner && snapshotIds.Contains(item.ExternalSnapshotId))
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
            .ToArrayAsync(read.Token);
        read.DecisionsBySnapshot = read.Decisions.ToLookup(item => item.ExternalSnapshotId);
        read.RecordingIds = read.RecordingIds.Concat(read.Decisions.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value)).Distinct().ToArray();
    }

    // A service copy can have a recording of its own although it was matched to another song, often one in the library,
    // whose plays are then its plays too. What the listener chose goes before what Allstarr found.
    private async Task ReadMatchedSongsAsync(DetailsRead read, AllstarrDbContext db)
    {
        var decided = read.Snapshots.Where(item => read.DecisionsBySnapshot.Contains(item.Id))
            .ToLookup(item => (item.ProviderId, item.ExternalIdHash));
        var matches = new List<(string Id, Guid? Recording, Guid? LibraryTrack)>();
        var chosenCopies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, snapshot) in read.SelectedSnapshots)
        {
            if (read.Overrides[snapshot.Id].Effective is { } choice)
            {
                if (choice.Decision != ManualOverrideDecision.Pin) continue;
                if (choice.LibraryTrackId is { } chosen) matches.Add((id, null, chosen));
                else if (choice.TargetProviderId != null) chosenCopies[id] = $"ext-{choice.TargetProviderId}-song-{choice.TargetExternalId}";
            }
            else
            {
                var decision = decided[(snapshot.ProviderId, snapshot.ExternalIdHash)].OrderByDescending(item => item.RetrievedAt)
                    .ThenByDescending(item => item.SnapshotVersion).Select(read.LatestDecision).FirstOrDefault();
                if (decision?.State is TrackMatchState.Accepted or TrackMatchState.Pinned)
                    matches.Add((id, decision.CanonicalRecordingId, decision.LibraryTrackId));
            }
        }
        if (chosenCopies.Count > 0)
        {
            var recordings = await identities.ResolveRecordingsAsync(read.Execution.RequireActor(), chosenCopies.Values.Distinct().ToArray(), read.Token);
            foreach (var (id, copy) in chosenCopies) matches.Add((id, recordings.GetValueOrDefault(copy)?.Id, null));
        }
        var trackIds = matches.Select(item => item.LibraryTrack).OfType<Guid>().Distinct().ToArray();
        var tracks = trackIds.Length == 0 ? [] : await db.LibraryTracks.AsNoTracking().Where(item => trackIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, read.Token);
        foreach (var (id, recording, libraryTrack) in matches)
        {
            var track = libraryTrack is { } trackId ? tracks.GetValueOrDefault(trackId) : null;
            read.Matched[id] = new(new[] { recording, track?.CanonicalRecordingId }.OfType<Guid>().ToArray(), track);
        }
    }

    private static async Task ReadPlaysAsync(DetailsRead read, AllstarrDbContext db)
    {
        var requested = read.Requested;
        var recordingIds = read.RecordingIds.Concat(read.Matched.Values.SelectMany(item => item.Recordings)).Distinct().ToArray();
        var matchedTracks = read.Matched.Values.Select(item => item.Track).OfType<LibraryTrackRecord>().ToArray();
        var libraryTrackIds = read.Library.Concat(matchedTracks).Select(item => item.Id).Distinct().ToArray();
        var nativeLookupIds = read.NativeLookupIds.Concat(matchedTracks.SelectMany(item => LibraryItemAccess.Spellings(item.BackendItemId)))
            .Distinct(StringComparer.Ordinal).ToArray();
        read.Plays = await ListeningStatsService.CountedPlays(db, new(read.Owner, read.Protocol, read.Execution.BackendInstanceId)).Where(item =>
                item.CanonicalRecordingId != null && recordingIds.Contains(item.CanonicalRecordingId.Value) ||
                item.LibraryTrackId != null && libraryTrackIds.Contains(item.LibraryTrackId.Value) ||
                requested.Contains(item.TrackReference) || nativeLookupIds.Contains(item.TrackReference))
            .GroupBy(item => new { item.CanonicalRecordingId, item.LibraryTrackId, item.TrackReference })
            .Select(group => new PlayTotal(group.Key.CanonicalRecordingId, group.Key.LibraryTrackId, group.Key.TrackReference,
                group.LongCount(), group.Max(item => item.ListenedAt ?? item.StartedAt)))
            .ToArrayAsync(read.Token);
    }

    private static async Task ReadLinksAsync(DetailsRead read, AllstarrDbContext db)
    {
        var (owner, recordingIds) = (read.Owner, read.RecordingIds);
        if (recordingIds.Length == 0) return;
        read.Links = await db.ProviderTrackIdentities.AsNoTracking().Where(item => recordingIds.Contains(item.CanonicalRecordingId) &&
            item.ResourceKind == ProviderResourceKind.Track && item.Verification == ProviderIdentityVerification.Verified &&
            item.VerificationMethod != "automatic-suggestion" && item.VerificationMethod != "source-snapshot-hash" &&
            item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
            item.VerificationMethod != ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod &&
            item.VerificationMethod != ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod &&
            (item.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == owner))))
            .ToArrayAsync(read.Token);
    }

    private static async Task ReadStoredRecordsAsync(DetailsRead read, AllstarrDbContext db)
    {
        read.Overrides = ManualTrackOverrides.Index(read.Snapshots, await ManualTrackOverrides.LoadAsync(db, read.Owner, read.Snapshots, read.Token), read.Owner);
        var recordingIds = read.RecordingIds;
        if (recordingIds.Length == 0) return;
        read.Recordings = await db.CanonicalRecordings.AsNoTracking().Where(item => recordingIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, read.Token);
        read.Isrcs = await db.RecordingIdentifiers.AsNoTracking().Where(item => recordingIds.Contains(item.RecordingId) && item.Kind == RecordingIdentifierKinds.Isrc)
            .ToArrayAsync(read.Token);
    }

    private static async Task ReadFavoriteStatesAsync(DetailsRead read, AllstarrDbContext db)
    {
        var (owner, protocol, instance, principal, requested, token) =
            (read.Owner, read.Protocol, read.Execution.BackendInstanceId, read.Execution.VerifiedBackendPrincipalId, read.Requested, read.Token);
        read.FavoriteStates = await (from state in db.FavoriteStates.AsNoTracking()
                                     join accepted in db.FavoriteEvents on state.LastEventId equals accepted.Id
                                     where state.OwnerUserId == owner && state.Protocol == protocol && state.BackendInstanceId == instance &&
                                         requested.Contains(state.ItemId) && accepted.OwnerUserId == owner && accepted.Protocol == state.Protocol &&
                                         accepted.BackendInstanceId == state.BackendInstanceId && accepted.ItemId == state.ItemId &&
                                         accepted.BackendPrincipalId == principal &&
                                         accepted.Operation == (state.IsFavorite ? FavoriteOperation.Favorite : FavoriteOperation.Unfavorite)
                                     select state).ToArrayAsync(token);
        var eventIds = read.FavoriteStates.Select(item => item.LastEventId).ToArray();
        if (eventIds.Length > 0)
            read.KeepActions = await (from action in db.FavoriteActions.AsNoTracking()
                                      join accepted in db.FavoriteEvents.AsNoTracking() on action.EventId equals accepted.Id
                                      where action.OwnerUserId == owner && accepted.OwnerUserId == owner && accepted.Protocol == protocol &&
                                          accepted.BackendInstanceId == instance && accepted.BackendPrincipalId == principal &&
                                          accepted.Operation == FavoriteOperation.Favorite && eventIds.Contains(accepted.Id) && action.ActionType == "download"
                                      select action).ToArrayAsync(token);
        var recordingIds = read.RecordingIds;
        if (recordingIds.Length > 0)
            read.KeptFiles = await (from route in db.Set<RecordingKeptRouteEntity>().AsNoTracking()
                                    join recording in db.CanonicalRecordings on route.CanonicalRecordingId equals recording.Id
                                    join file in db.ManagedFiles on route.ManagedFileId equals file.Id
                                    join artifact in db.ProviderDownloadArtifacts on route.SourceArtifactId equals artifact.Id
                                    where (recordingIds.Contains(recording.Id) || recording.MergedIntoId.HasValue && recordingIds.Contains(recording.MergedIntoId.Value)) &&
                                        file.IsManaged && file.RemovedAt == null && file.OwnerUserId == null && file.SourceJobId == null && file.Length > 0
                                    select new KeptFile(recording.MergedIntoId ?? recording.Id, file, artifact)).ToArrayAsync(token);
    }

    private static async Task ReadKeptFilesAsync(DetailsRead read, AllstarrDbContext db)
    {
        var placement = read.Http.RequestServices.GetRequiredService<FilePlacementService>();
        read.KeptFiles = read.KeptFiles.Where(item => AvailableFile(placement, item.File, read.Token)).ToArray();
        var (owner, token) = (read.Owner, read.Token);
        var fileIds = read.KeptFiles.Select(item => item.File.Id).ToArray();
        var heartKeys = read.FavoriteStates.Where(item => item.IsFavorite).Select(item => $"heart:{item.Id:N}").ToArray();
        if (fileIds.Length > 0 && heartKeys.Length > 0)
            read.KeptFor = await db.ManagedFileReferences.AsNoTracking().Where(item => fileIds.Contains(item.ManagedFileId) &&
                item.ReleasedAt == null && heartKeys.Contains(item.ReferenceKey)).ToArrayAsync(token);
        read.Accounts = await db.ProviderAccounts.AsNoTracking().Where(item => item.Enabled &&
            (item.OwnerUserId == owner || item.OwnerUserId == null) &&
            (item.SecretReferenceId == null || db.SecretReferences.Any(secret => secret.Id == item.SecretReferenceId && secret.RevokedAt == null)))
            .ToArrayAsync(token);
    }

    // Names the service each song would play from: the one its kept copy was downloaded from, else the one its route plays.
    // A song found through a service that can't play it (a ListenBrainz or Last.fm mix) needs a route as a recording does.
    private async Task PlanServingProvidersAsync(DetailsRead read)
    {
        Guid? RecordingOf(Source source) => read.Resolved.GetValueOrDefault(source.Id)?.Id ?? read.Songs.GetValueOrDefault(source.Id)?.CanonicalRecordingId;
        var routed = read.External.Where(source => read.Songs.ContainsKey(source.Id)).ToArray();
        var recordingIds = routed.Select(RecordingOf).OfType<Guid>().ToArray();
        var keptSources = routed.Length == 0 || keptRecordings == null ? new Dictionary<Guid, string>()
            : await keptRecordings.FindAsync(recordingIds, read.Token);
        var keptProviders = routed.Where(source => RecordingOf(source) is { } recording && keptSources.ContainsKey(recording))
            .ToDictionary(source => source.Id, source => keptSources[RecordingOf(source)!.Value], StringComparer.Ordinal);
        // Songs are planned a few at a time and share the listener's accounts and one read of the recordings' links.
        var routing = read.Execution with { RouteBatch = new(recordingIds.Distinct().ToArray()) };
        using var gate = new SemaphoreSlim(ItemsAtOnce);
        var planned = await Task.WhenAll(routed.Where(source => !keptProviders.ContainsKey(source.Id) &&
                (source.Provider == "allstarr" || !registry.DeliversAudio(source.Provider)))
            .Select(async source =>
            {
                using (RequestTiming.Current?.Stage("lock")) await gate.WaitAsync(read.Token);
                var recording = RecordingOf(source);
                try
                {
                    return (source.Id, Provider: gateway == null ? null : await gateway.GetStreamingProviderAsync(routing,
                        recording == null ? source.Provider : "allstarr", recording?.ToString("D") ?? source.ExternalId));
                }
                finally { gate.Release(); }
            }));
        foreach (var (id, provider) in planned) read.ServingProviders[id] = provider;
        foreach (var (id, provider) in keptProviders) read.ServingProviders[id] = provider;
    }

    private async Task NameProvidersAsync(DetailsRead read)
    {
        var providerIds = read.Songs.Values.Select(item => item.ExternalProvider!).Concat(read.ServingProviders.Values.OfType<string>())
            .Distinct(StringComparer.Ordinal).ToArray();
        var icons = await ProviderArtworkResolver.ResolveIconsAsync(read.Http.RequestServices, providerIds, read.Token);
        foreach (var providerId in providerIds)
            read.Providers[providerId] = registry.TryGet(providerId, out var descriptor)
                ? icons.GetValueOrDefault(providerId)?.Provider(providerId, descriptor!.DisplayName) ?? new(providerId, descriptor!.DisplayName, null) : null;
    }

    private async Task ReadLyricsChoicesAsync(DetailsRead read, AllstarrDbContext db)
    {
        var (owner, recordingIds) = (read.Owner, read.RecordingIds);
        if (recordingIds.Length > 0)
            read.LyricsChoices = await db.RecordingLyricsChoices.AsNoTracking().Where(item => recordingIds.Contains(item.CanonicalRecordingId) &&
                item.RevokedAt == null && (item.OwnerUserId == owner || item.OwnerUserId == null)).ToArrayAsync(read.Token);
        read.LyricsEndpoint = (await settings.GetAsync("LyricsPlus:BaseUrl", read.Token)).NormalizedValue;
        if (refreshStore != null) read.RetainedLyrics = await refreshStore.RetainedAsync(read.Execution, recordingIds);
    }

    private async Task<Dictionary<string, ItemDetails>> BuildItemsAsync(DetailsRead read, bool resolveServingProvider, bool matchSummaries)
    {
        using var gate = new SemaphoreSlim(ItemsAtOnce);
        var built = await Task.WhenAll(read.Requested.Select(async id =>
        {
            using (RequestTiming.Current?.Stage("lock")) await gate.WaitAsync(read.Token);
            var started = Stopwatch.GetTimestamp();
            try { return (Id: id, Details: await BuildItemAsync(read, id, resolveServingProvider, matchSummaries)); }
            finally
            {
                ReadTiming.Add(ref read.Timing.Items, started);
                gate.Release();
            }
        }));
        return built.Where(item => item.Details != null).ToDictionary(item => item.Id, item => item.Details!, StringComparer.Ordinal);
    }

    private async Task<ItemDetails?> BuildItemAsync(DetailsRead read, string id, bool resolveServingProvider, bool matchSummaries)
    {
        using var matching = RequestTiming.Current?.Stage("match");
        var lookupStarted = Stopwatch.GetTimestamp();
        var song = read.Songs.GetValueOrDefault(id);
        var native = read.Native.GetValueOrDefault(id);
        if (song == null && native == null) return null;
        var local = read.LibraryTrack(id);
        var identity = song == null && local?.CanonicalRecordingId is { } localRecording
            ? read.Resolved.GetValueOrDefault(localRecording.ToString("D")) : read.Resolved.GetValueOrDefault(id);
        var recordingId = identity?.Id ?? song?.CanonicalRecordingId;
        var recording = recordingId.HasValue ? read.Recordings.GetValueOrDefault(recordingId.Value) : null;
        var snapshot = read.SelectedSnapshots.GetValueOrDefault(id) ?? (recordingId is { } wanted ? Latest(read.SnapshotsByRecording[wanted]) : null);
        ReadTiming.Add(ref read.Timing.Lookups, lookupStarted);

        var match = StoredMatch(read, snapshot);
        if (snapshot != null && matchSummaries)
        {
            var matchStarted = Stopwatch.GetTimestamp();
            var matchId = local != null && recordingId.HasValue ? CanonicalRecordingRecord.DefaultPublicId(recordingId.Value) : id;
            var summary = await matches.ReadSummaryAsync(read.Http, read.Execution, matchId, read.LibraryMemo);
            ReadTiming.Add(ref read.Timing.Matches, matchStarted);
            if (summary != null) match = new(summary.State, summary.Confidence, summary.Authority);
        }

        var filesStarted = Stopwatch.GetTimestamp();
        var state = read.FavoriteStates.FirstOrDefault(item => item.ItemId == id && item.IsFavorite);
        var storedFile = read.KeptFiles.FirstOrDefault(item => item.RecordingId == recordingId && File.Exists(item.File.CanonicalPath));
        var kept = state == null ? null : read.KeptFiles.FirstOrDefault(item => item.RecordingId == recordingId &&
            read.KeptFor.Any(reference => reference.ManagedFileId == item.File.Id && reference.ReferenceKey == $"heart:{state.Id:N}") && File.Exists(item.File.CanonicalPath));
        var keep = kept != null ? new ItemDetailsKeep("kept", null)
            : ItemDetailsKeep.For(state == null ? null : read.KeepActions.FirstOrDefault(item => item.EventId == state.LastEventId));
        ReadTiming.Add(ref read.Timing.Files, filesStarted);

        var lyricsStarted = Stopwatch.GetTimestamp();
        var choice = read.LyricsChoices.Where(item => item.CanonicalRecordingId == recordingId).OrderByDescending(item => item.OwnerUserId == read.Owner).FirstOrDefault();
        var lyrics = await StoredItemLyrics.ReadAsync(read.LyricsCache, song ?? LibrarySong(id, local, native), recordingId, choice?.SourceId,
            storedFile?.File.CanonicalPath, read.Policy, read.LyricsEndpoint, read.Execution, read.Accounts, read.Links, read.Token,
            recordingDurationMs: recording?.DurationMilliseconds,
            automaticLyrics: choice == null && recordingId.HasValue ? read.RetainedLyrics.GetValueOrDefault(recordingId.Value) : null);
        ReadTiming.Add(ref read.Timing.Lyrics, lyricsStarted);

        var countStarted = Stopwatch.GetTimestamp();
        var matched = read.Matched.GetValueOrDefault(id);
        var plays = read.Plays.Where(item => matched?.Has(item) == true || recordingId.HasValue && item.RecordingId == recordingId ||
            local != null && item.LibraryTrackId == local.Id || item.TrackReference == id ||
            LibraryItemAccess.Same(item.TrackReference, read.LibraryId(id))).ToArray();
        ReadTiming.Add(ref read.Timing.Counts, countStarted);

        bool? explicitContent = (song?.ExplicitContentLyrics ?? native?.Rating) switch { 1 => true, 0 or 3 => false, _ => null };
        var isSong = song != null || local != null || native?.IsSong == true;
        var provider = song == null ? read.LibraryProvider : ServiceProvider(read, id, song, resolveServingProvider);
        return new ItemDetails(id, song != null, recordingId?.ToString("D"),
            identity?.Isrc ?? song?.Isrc ?? local?.Isrc ?? read.Isrcs.FirstOrDefault(item => item.RecordingId == recordingId)?.Value,
            provider, AudioOf(song, kept?.Artifact), explicitContent ?? recording?.IsExplicit,
            song == null ? native!.Saved : read.Saved.Contains(id), keep, match, lyrics)
        {
            Guests = read.Guests.GetValueOrDefault(id) ?? [],
            PlayCount = isSong ? plays.Sum(item => item.Count) : null,
            LastPlayedAt = isSong ? plays.Select(item => item.Last).Max() : null,
            OnlyAtProvider = song != null && local == null && provider != null && recordingId is { } played &&
                read.PlayedFrom[played].Distinct(StringComparer.Ordinal).ToArray() is [var service] && service == ServiceCatalog.Of(provider.Id)
        };
    }

    private static ItemDetailsMatch? StoredMatch(DetailsRead read, ExternalMetadataSnapshotRecord? snapshot)
    {
        if (snapshot == null) return null;
        var decision = read.LatestDecision(snapshot);
        var authority = read.Overrides[snapshot.Id];
        if (decision == null && authority.Effective == null) return null;
        return new(authority.Effective is { } effective ? effective.Decision == ManualOverrideDecision.Pin ? "pinned" : "rejected" : decision!.State.ToString().ToLowerInvariant(),
            decision != null && double.IsFinite(decision.Confidence) ? Math.Clamp(decision.Confidence, 0, 1) : null, authority.EffectiveScope);
    }

    // Without a route, a song names the service its metadata came from, and no service when that one cannot play it.
    private ItemDetailsProvider? ServiceProvider(DetailsRead read, string id, Song song, bool resolveServingProvider)
    {
        if (!resolveServingProvider) return read.Providers.GetValueOrDefault(song.ExternalProvider!);
        var provider = read.ServingProviders.GetValueOrDefault(id) ?? song.ExternalProvider;
        return registry.DeliversAudio(provider) ? read.Providers.GetValueOrDefault(provider) : null;
    }

    private static ItemDetailsAudio? AudioOf(Song? song, ProviderDownloadArtifactEntity? kept)
    {
        if (song is { } known && (known.Codec != null || known.BitDepth != null || known.SampleRate != null || known.Bitrate != null))
            return new(known.Codec, known.BitDepth, known.SampleRate, known.Bitrate);
        return kept != null && (kept.Codec != null || kept.BitDepth != null || kept.SampleRate != null || kept.Bitrate != null)
            ? new(kept.Codec, kept.BitDepth, kept.SampleRate, kept.Bitrate) : null;
    }

    // A library song as its lyrics are looked up.
    private static Song? LibrarySong(string id, LibraryTrackRecord? local, NativeDetails? native) => local == null ? null : new Song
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
        ExplicitContentLyrics = native?.Rating
    };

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
            foreach (var requestedId in requested.Where(requestedId => LibraryItemAccess.Same(id, requestedId)))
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
        // The media server answers a read by id also for a song in a library closed to the listener.
        var readable = await libraryAccess.ReadableSongsAsync(execution, unread);
        // The media server answers at most 100 items a request.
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

    private sealed record Source(string Id, string Provider, string ExternalId);
    private sealed record NativeDetails(bool Saved, int? Rating, bool IsSong);
    private sealed record PlayTotal(Guid? RecordingId, Guid? LibraryTrackId, string TrackReference, long Count, DateTimeOffset? Last);

    /// <summary>The song a service copy was matched to.</summary>
    private sealed record MatchedSong(Guid[] Recordings, LibraryTrackRecord? Track)
    {
        public bool Has(PlayTotal play) => play.RecordingId is { } recording && Recordings.Contains(recording) ||
            Track != null && (play.LibraryTrackId == Track.Id || LibraryItemAccess.Same(play.TrackReference, Track.BackendItemId));
    }

    private sealed record KeptFile(Guid RecordingId, ManagedFileOwnershipEntity File, ProviderDownloadArtifactEntity Artifact);

    // What one read of a list of songs has found so far: the steps fill it in, then every song is built from it.
    private sealed class DetailsRead(HttpContext http, ProtocolExecutionContext execution, string[] requested, TimedCache lyricsCache)
    {
        public readonly HttpContext Http = http;
        public readonly ProtocolExecutionContext Execution = execution;
        public readonly CancellationToken Token = execution.CancellationToken;
        public readonly Guid Owner = execution.RequireActor().EffectiveUserId!.Value;
        public readonly string Protocol = execution.Protocol.ToString().ToLowerInvariant();
        public readonly string[] Requested = requested;
        public readonly ReadTiming Timing = new();
        public readonly TimedCache LyricsCache = lyricsCache;
        public readonly TrackMatchLibraryMemo LibraryMemo = new();
        public Source[] External = [];
        public EffectiveProviderPolicySnapshot Policy = null!;

        // The library's own copies, by requested id.
        public IReadOnlyDictionary<string, string> LocalIds = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, NativeDetails> Native = [];
        public string[] NativeLookupIds = [];
        public LibraryTrackRecord[] Library = [];
        public ItemDetailsProvider? LibraryProvider;

        public readonly Dictionary<string, CanonicalRecordingIdentity?> Resolved = new(StringComparer.Ordinal);
        public Guid[] RecordingIds = [];
        public Dictionary<Guid, CanonicalRecordingRecord> Recordings = [];
        public RecordingIdentifierRecord[] Isrcs = [];
        public ProviderTrackIdentityRecord[] Links = [];
        public ILookup<Guid, string> PlayedFrom = Array.Empty<Guid>().ToLookup(id => id, _ => "");
        public ExternalMetadataSnapshotRecord[] Snapshots = [];
        public ILookup<Guid, ExternalMetadataSnapshotRecord> SnapshotsByRecording = null!;
        public TrackMatchRecord[] Decisions = [];
        public ILookup<Guid, TrackMatchRecord> DecisionsBySnapshot = Array.Empty<TrackMatchRecord>().ToLookup(item => item.ExternalSnapshotId);
        public IReadOnlyDictionary<Guid, ManualTrackOverrideLayers> Overrides = null!;
        public readonly Dictionary<string, MatchedSong> Matched = new(StringComparer.Ordinal);
        public PlayTotal[] Plays = [];

        public HashSet<string> Saved = [];
        public FavoriteStateRecord[] FavoriteStates = [];
        public FavoriteActionRecord[] KeepActions = [];
        public KeptFile[] KeptFiles = [];
        public ManagedFileReferenceEntity[] KeptFor = [];
        public ProviderAccountRecord[] Accounts = [];

        public readonly Dictionary<string, Song> Songs = new(StringComparer.Ordinal);
        public readonly Dictionary<string, IReadOnlyList<SongGuest>> Guests = new(StringComparer.Ordinal);
        public readonly Dictionary<string, ExternalMetadataSnapshotRecord> SelectedSnapshots = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string?> ServingProviders = new(StringComparer.Ordinal);
        public readonly Dictionary<string, ItemDetailsProvider?> Providers = new(StringComparer.Ordinal);
        public RecordingLyricsChoiceRecord[] LyricsChoices = [];
        public string LyricsEndpoint = "";
        public IReadOnlyDictionary<Guid, LyricsInfo> RetainedLyrics = new Dictionary<Guid, LyricsInfo>();

        public string LibraryId(string id) => LocalIds.GetValueOrDefault(id) ?? id;

        public LibraryTrackRecord? LibraryTrack(string id) => Library.FirstOrDefault(item => LibraryItemAccess.Same(item.BackendItemId, LibraryId(id)));

        public TrackMatchRecord? LatestDecision(ExternalMetadataSnapshotRecord snapshot) =>
            DecisionsBySnapshot[snapshot.Id].MaxBy(item => item.DecisionVersion);
    }

    // Where one read's time went. The totals add up songs that were built side by side.
    private sealed class ReadTiming
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly List<string> steps = [];
        private long mark = Stopwatch.GetTimestamp();
        public readonly ItemMatchTiming MatchSteps = new();
        public long Matches, Lyrics, Lookups, Files, Counts, Items;

        public void Step(string name)
        {
            var now = Stopwatch.GetTimestamp();
            steps.Add($"{name} {(int)Stopwatch.GetElapsedTime(mark, now).TotalMilliseconds}");
            mark = now;
        }

        public static void Add(ref long total, long since) => Interlocked.Add(ref total, Stopwatch.GetElapsedTime(since).Ticks);

        // Called once every song is built, so the last step's end is where building them began.
        public void Log(ILogger? logger, TimedCache lyrics, int songs) =>
            logger?.Log(Stopwatch.GetElapsedTime(started) >= SlowRead ? LogLevel.Information : LogLevel.Debug,
                "Item details timing: prepare {Prepare} ms ({PrepareSteps} ms), songs {Songs} ms, matches {Matches} ms ({MatchSteps} ms), lyrics {Lyrics} ms (stored reads {LyricsReads} ms over {LyricsReadCount}, {LyricsFound} found), lookups {Lookups} ms, files {Files} ms and counts {Counts} ms of {Items} ms summed over {Count} songs",
                (int)Stopwatch.GetElapsedTime(started, mark).TotalMilliseconds, string.Join(", ", steps),
                (int)Stopwatch.GetElapsedTime(mark).TotalMilliseconds,
                Milliseconds(Matches), MatchSteps, Milliseconds(Lyrics), Milliseconds(lyrics.Ticks), lyrics.Reads, lyrics.Found,
                Milliseconds(Lookups), Milliseconds(Files), Milliseconds(Counts), Milliseconds(Items), songs);

        private static int Milliseconds(long ticks) => (int)TimeSpan.FromTicks(ticks).TotalMilliseconds;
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

        public async Task<string?> GetStringAsync(string key) => Count(Stopwatch.GetTimestamp(), await inner.GetStringAsync(key));

        public async Task<T?> GetAsync<T>(string key) where T : class => Count(Stopwatch.GetTimestamp(), await inner.GetAsync<T>(key));

        public Task<bool> SetStringAsync(string key, string value, TimeSpan? expiry = null) => inner.SetStringAsync(key, value, expiry);

        public Task<bool> SetAsync<T>(string key, T value, TimeSpan? expiry = null) where T : class => inner.SetAsync(key, value, expiry);

        public Task<bool> DeleteAsync(string key) => inner.DeleteAsync(key);

        public Task<bool> ExistsAsync(string key) => inner.ExistsAsync(key);

        public Task<int> DeleteByPatternAsync(string pattern) => inner.DeleteByPatternAsync(pattern);

        public Task<int> PurgeAllAsync() => inner.PurgeAllAsync();

        private T? Count<T>(long started, T? value) where T : class
        {
            Interlocked.Add(ref ticks, Stopwatch.GetElapsedTime(started).Ticks);
            Interlocked.Increment(ref reads);
            if (value != null) Interlocked.Increment(ref found);
            return value;
        }
    }
}
