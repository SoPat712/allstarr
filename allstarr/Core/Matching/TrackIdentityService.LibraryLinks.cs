using System.Data;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using allstarr.Core.Protocols;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace allstarr.Core.Matching;

public sealed partial class TrackIdentityService
{
    private const int LibraryLinkBatchSize = 25;
    private const int LibraryLinkQuietRetries = 3;
    // One song searches every stored description a few times; above this many, reading all of them once is quicker.
    private const int LibraryTracksLinkedAlone = 10;

    public Task<LibraryRecordingLinkResult> LinkLibraryRecordingsAsync(ProviderActorContext actor,
        string correlationId, Guid? recordingId = null, Guid? libraryTrackId = null,
        CancellationToken cancellationToken = default) =>
        LinkLibraryRecordingsAsync(actor, correlationId, recordingId, libraryTrackId, null, cancellationToken);

    public async Task<LibraryRecordingLinkResult> LinkLibraryRecordingsAsync(ProviderActorContext actor,
        string correlationId, IReadOnlyCollection<Guid> recordingIds, CancellationToken cancellationToken = default)
    {
        var all = new LibraryRecordingLinkResult(0, 0, 0);
        foreach (var some in recordingIds.Distinct().Chunk(500))
        {
            var result = await LinkLibraryRecordingsAsync(actor, correlationId, null, null, some, cancellationToken);
            all = new(all.Scanned + result.Scanned, all.Linked + result.Linked, all.Conflicts + result.Conflicts);
        }
        return all;
    }

    public async Task<LibraryRecordingLinkResult> LinkLibraryTracksAsync(ProviderActorContext actor, string correlationId,
        IReadOnlyCollection<Guid> libraryTrackIds, CancellationToken cancellationToken = default)
    {
        if (libraryTrackIds.Count > LibraryTracksLinkedAlone)
            try
            {
                return await LinkLibraryRecordingsAsync(actor, correlationId,
                    await RecordingsNamedLikeAsync(actor, libraryTrackIds, cancellationToken), cancellationToken);
            }
            catch (DbUpdateException) { } // One song that can't be saved holds up the others, so they go one by one.
        var all = new LibraryRecordingLinkResult(0, 0, 0);
        DbUpdateException? failure = null;
        foreach (var id in libraryTrackIds)
            try
            {
                var result = await LinkLibraryRecordingsAsync(actor, correlationId, libraryTrackId: id, cancellationToken: cancellationToken);
                all = new(all.Scanned + result.Scanned, all.Linked + result.Linked, all.Conflicts + result.Conflicts);
            }
            catch (DbUpdateException exception) { failure ??= exception; }
        if (failure != null) ExceptionDispatchInfo.Throw(failure);
        return all;
    }

    // The recordings that have a title or code of one of these songs, or a description that does. Whether they are the same
    // song is decided when they are linked.
    private async Task<Guid[]> RecordingsNamedLikeAsync(ProviderActorContext actor, IReadOnlyCollection<Guid> libraryTrackIds,
        CancellationToken cancellationToken)
    {
        EnsureStorageReady();
        var user = actor.EffectiveUserId ?? throw new UnauthorizedAccessException("Library linking requires a user.");
        var access = _libraryAccess == null ? null : await _libraryAccess.ResolveUserAsync(user, cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await ValidateActorAsync(db, actor, cancellationToken);
        var ids = libraryTrackIds.ToArray();
        var tracks = await (access == null ? db.LibraryTracks.Where(item => item.OwnerUserId == user) : LibraryTrackAccess.Query(db, access))
            .AsNoTracking().Where(item => EF.Parameter(ids).Contains(item.Id)).ToArrayAsync(cancellationToken);
        var titles = tracks.Select(item => LibraryLinkTitle(item.Title, item.Artist)).Where(title => title.Length > 0).ToHashSet(StringComparer.Ordinal);
        var isrcs = tracks.Select(LibraryIsrc).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var mbids = tracks.Select(item => LibraryMbid(item.MusicBrainzRecordingId)).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var attached = new HashSet<Guid>();
        // A description saved before its source was known is tied to it by service and id.
        var loose = new HashSet<(string Provider, string IdHash)>();
        await foreach (var snapshot in db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == user &&
                (item.ResourceKind == "track" || item.ResourceKind == "playback-metadata"))
            .Select(item => new { item.ProviderTrackIdentityId, item.ProviderId, item.ExternalIdHash, item.PayloadJson })
            .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (ReadLibraryLinkEvidence(snapshot.PayloadJson) is not { } evidence || !titles.Contains(evidence.Title) &&
                !(evidence.Isrc is { } isrc && isrcs.Contains(isrc)) && !(evidence.Mbid is { } mbid && mbids.Contains(mbid))) continue;
            if (snapshot.ProviderTrackIdentityId is { } link) attached.Add(link);
            else loose.Add((snapshot.ProviderId, snapshot.ExternalIdHash));
        }

        var (linkIds, hashes) = (attached.ToArray(), loose.Select(item => item.IdHash).Distinct().ToArray());
        var links = await db.ProviderTrackIdentities.AsNoTracking().Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                (EF.Parameter(linkIds).Contains(item.Id) || EF.Parameter(hashes).Contains(item.ExternalIdHash)))
            .Select(item => new { item.Id, item.ProviderId, item.ExternalIdHash, item.CanonicalRecordingId }).ToArrayAsync(cancellationToken);
        var (codes, musicBrainz) = (isrcs.ToArray(), mbids.ToArray());
        var coded = await db.RecordingIdentifiers.AsNoTracking().Where(item =>
                item.Kind == RecordingIdentifierKinds.Isrc && EF.Parameter(codes).Contains(item.Value) ||
                item.Kind == RecordingIdentifierKinds.MusicBrainz && EF.Parameter(musicBrainz).Contains(item.Value))
            .Select(item => item.RecordingId).ToArrayAsync(cancellationToken);
        return links.Where(item => attached.Contains(item.Id) || loose.Contains((item.ProviderId, item.ExternalIdHash)))
            .Select(item => item.CanonicalRecordingId).Concat(coded).Concat(tracks.Select(item => item.CanonicalRecordingId).OfType<Guid>())
            .Distinct().ToArray();
    }

    private async Task<LibraryRecordingLinkResult> LinkLibraryRecordingsAsync(ProviderActorContext actor,
        string correlationId, Guid? recordingId, Guid? libraryTrackId, Guid[]? onlyRecordings,
        CancellationToken cancellationToken)
    {
        EnsureStorageReady();
        _ = actor.EffectiveUserId ?? throw new UnauthorizedAccessException("Library linking requires a user.");
        correlationId = ProviderContractValidation.RequiredText(correlationId, nameof(correlationId), 100);
        var access = _libraryAccess == null ? null :
            await _libraryAccess.ResolveUserAsync(actor.EffectiveUserId.Value, cancellationToken);
        LibraryLinkCandidates candidates;
        LibraryLinkPlan[] plans;
        await using (var discovery = await _contextFactory.CreateDbContextAsync(cancellationToken))
        {
            discovery.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            await ValidateActorAsync(discovery, actor, cancellationToken);
            candidates = await ReadLibraryLinkCandidatesAsync(discovery, actor, recordingId, libraryTrackId, onlyRecordings, null, access, cancellationToken);
            var prepared = new List<LibraryLinkPlan>();
            foreach (var recording in candidates.Recordings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (PlanLibraryLink(candidates, recording, libraryTrackId) is { } plan) prepared.Add(plan);
            }
            plans = prepared.ToArray();
        }
        var positions = candidates.Recordings.Select((item, index) => (item.Id, index))
            .ToDictionary(item => item.Id, item => item.index);
        var skipped = new HashSet<Guid>();
        var linked = 0;
        var conflicts = 0;
        foreach (var batch in plans.Chunk(LibraryLinkBatchSize))
        {
            var recordingIds = batch.Select(item => item.Recording.Id).ToArray();
            var applied = false;
            var retries = 0;
            while (!applied)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using (var db = await _contextFactory.CreateDbContextAsync(cancellationToken))
                {
                    // data_version must be compared on the same open connection across preparation and locking.
                    await db.Database.OpenConnectionAsync(cancellationToken);
                    db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
                    var version = await ReadLibraryLinkDataVersionAsync(db, cancellationToken);
                    await ValidateActorAsync(db, actor, cancellationToken);
                    var prepared = await ReadLibraryLinkCandidatesAsync(db, actor, null, libraryTrackId,
                        recordingIds, null, access, cancellationToken);
                    var preparedPlans = prepared.Recordings.Select(item => PlanLibraryLink(prepared, item, libraryTrackId))
                        .OfType<LibraryLinkPlan>().ToArray();
                    if (preparedPlans.Length == 0) { applied = true; continue; }
                    var libraryIds = preparedPlans.SelectMany(item => item.Selected).Select(item => item.Id).Distinct().ToArray();
                    db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                    // The pairs are read again under the writer lock, which makes the change safe. Waiting for a quiet
                    // moment only keeps the lock short, and on a busy server it may never come, so after a few tries the
                    // lock is taken anyway.
                    if (version == await ReadLibraryLinkDataVersionAsync(db, cancellationToken) || ++retries > LibraryLinkQuietRetries)
                    {
                        // Only the prepared pairs are reloaded under the writer lock; changed snapshots retry outside it.
                        var current = await ReadLibraryLinkCandidatesAsync(db, actor, null, libraryTrackId,
                            recordingIds, libraryIds, access, cancellationToken);
                        foreach (var recording in current.Recordings)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (recording.MergedIntoId != null) continue;
                            var plan = PlanLibraryLink(current, recording, libraryTrackId);
                            if (plan == null) continue;
                            if (plan.Conflict) { conflicts++; continue; }
                            var result = await ApplyLibraryLinkAsync(db, actor, correlationId, plan, current.Overrides, cancellationToken);
                            linked += result.Linked;
                            conflicts += result.Conflicts;
                            foreach (var merged in db.CanonicalRecordings.Local.Where(item => item.MergedIntoId != null))
                                if (positions.TryGetValue(merged.Id, out var position) && position > positions[recording.Id])
                                    skipped.Add(merged.Id);
                        }
                        var renames = PendingRenames(db);
                        await db.SaveChangesAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        PublishRenames(renames);
                        applied = true;
                    }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }
        }
        var scanned = candidates.Recordings.Length - skipped.Count;
        return new(scanned, linked, conflicts);
    }

    private async Task<LibraryLinkCandidates> ReadLibraryLinkCandidatesAsync(AllstarrDbContext db,
        ProviderActorContext actor, Guid? recordingId, Guid? libraryTrackId, Guid[]? recordingIds, Guid[]? libraryIds,
        BackendLibraryAccessContext? access, CancellationToken cancellationToken)
    {
        var user = actor.EffectiveUserId!.Value;
        var libraryQuery = access == null ? db.LibraryTracks.Where(item => item.OwnerUserId == user) : LibraryTrackAccess.Query(db, access);
        libraryQuery = db.ChangeTracker.QueryTrackingBehavior == QueryTrackingBehavior.TrackAll
            ? libraryQuery.AsTracking() : libraryQuery.AsNoTracking();
        var focusTrack = libraryTrackId.HasValue ? await libraryQuery.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == libraryTrackId.Value, cancellationToken) : null;
        if (libraryTrackId.HasValue && focusTrack == null) return EmptyLibraryLinkCandidates();
        if (recordingId.HasValue)
        {
            recordingId = (await FindSurvivorAsync(db, recordingId.Value, cancellationToken))?.Id;
            if (recordingId == null) return EmptyLibraryLinkCandidates();
        }
        // A large library's id lists go to the database as one value each: SQLite refuses a query with too many.
        var linkQuery = db.ProviderTrackIdentities.Where(item => item.ResourceKind == ProviderResourceKind.Track &&
            (!recordingId.HasValue || item.CanonicalRecordingId == recordingId.Value) &&
            (item.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account =>
                account.Id == item.ProviderAccountId && account.Enabled &&
                (account.OwnerUserId == null || account.OwnerUserId == user))));
        if (recordingIds != null) linkQuery = linkQuery.Where(item => EF.Parameter(recordingIds).Contains(item.CanonicalRecordingId));
        ProviderTrackIdentityRecord[] links;
        if (focusTrack != null)
        {
            var focusIsrc = LibraryIsrc(focusTrack);
            var focusMbid = LibraryMbid(focusTrack.MusicBrainzRecordingId);
            var titleWord = LibraryLinkTitle(focusTrack.Title, focusTrack.Artist).Split(' ').FirstOrDefault() ?? "";
            // Some services write "Déjà" and some "Deja": the title's own spelling is looked for beside the plain one.
            var spelled = focusTrack.Title.Split(' ').FirstOrDefault(word => word.All(char.IsLetterOrDigit) &&
                FuzzyMatcher.NormalizeForMatching(word) == titleWord) ?? titleWord;
            // The words hold letters and digits only, so no pattern has a wildcard of its own. LIKE ignores case, and
            // lower() would copy every stored description.
            var escapedWord = JsonEncodedText.Encode(spelled).ToString();
            var (plain, accented, escaped, differs) = ($"%{titleWord}%", $"%{spelled}%", $"%{escapedWord}%", escapedWord != titleWord);
            // The sources that mention the song's first title word are found first, in one pass. Asked per source, the
            // database read every unattached snapshot once for each: minutes per song, much of it holding the write lock.
            var mentioned = titleWord == "" ? [] : await db.ExternalMetadataSnapshots.AsNoTracking().Where(snapshot => snapshot.OwnerUserId == user &&
                    (snapshot.ResourceKind == "track" || snapshot.ResourceKind == "playback-metadata") &&
                    (EF.Functions.Like(snapshot.PayloadJson, plain) || differs &&
                        (EF.Functions.Like(snapshot.PayloadJson, accented) || EF.Functions.Like(snapshot.PayloadJson, escaped))))
                .Select(snapshot => new { snapshot.ProviderTrackIdentityId, snapshot.ProviderId, snapshot.ExternalIdHash })
                .Distinct().ToArrayAsync(cancellationToken);
            var attached = mentioned.Where(item => item.ProviderTrackIdentityId != null)
                .Select(item => item.ProviderTrackIdentityId!.Value).Distinct().ToArray();
            var unattached = mentioned.Where(item => item.ProviderTrackIdentityId == null)
                .Select(item => (item.ProviderId, item.ExternalIdHash)).ToHashSet();
            var unattachedHashes = unattached.Select(item => item.ExternalIdHash).Distinct().ToArray();
            var named = await linkQuery.Where(link => link.CanonicalRecordingId == focusTrack.CanonicalRecordingId ||
                db.RecordingIdentifiers.Any(identifier => identifier.RecordingId == link.CanonicalRecordingId &&
                    (focusIsrc != null && identifier.Kind == RecordingIdentifierKinds.Isrc && identifier.Value == focusIsrc ||
                     focusMbid != null && identifier.Kind == RecordingIdentifierKinds.MusicBrainz && identifier.Value == focusMbid)) ||
                EF.Parameter(attached).Contains(link.Id)).ToArrayAsync(cancellationToken);
            // A snapshot saved before its source was known is tied to it by service and id; the id alone may be shared.
            var loose = unattachedHashes.Length == 0 ? [] : (await linkQuery.Where(link => EF.Parameter(unattachedHashes).Contains(link.ExternalIdHash))
                .ToArrayAsync(cancellationToken)).Where(link => unattached.Contains((link.ProviderId, link.ExternalIdHash)));
            links = named.Concat(loose).DistinctBy(link => link.Id).ToArray();
        }
        else links = await linkQuery.ToArrayAsync(cancellationToken);
        var automaticProviders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in links.Select(item => item.ProviderId).Distinct())
            if (await CanAutomaticallyLinkAsync(actor, provider, cancellationToken)) automaticProviders.Add(provider);
        var sourceIds = links.Where(item => automaticProviders.Contains(item.ProviderId) && IsLibraryLinkSource(item))
            .Select(item => item.CanonicalRecordingId).Distinct().ToArray();
        var recordings = await db.CanonicalRecordings.Include(item => item.Identifiers)
            .Where(item => item.MergedIntoId == null && EF.Parameter(sourceIds).Contains(item.Id))
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).ToArrayAsync(cancellationToken);
        var hashes = links.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == user &&
            (item.ResourceKind == "track" || item.ResourceKind == "playback-metadata") && EF.Parameter(hashes).Contains(item.ExternalIdHash))
            .ToArrayAsync(cancellationToken);
        var snapshotsBySource = snapshots.ToLookup(item => (item.ProviderId, item.ExternalIdHash));
        var linksByRecording = links.ToLookup(item => item.CanonicalRecordingId);
        if (libraryIds != null)
            libraryQuery = libraryQuery.Where(item => EF.Parameter(libraryIds).Contains(item.Id));
        else if (recordingId.HasValue || recordingIds != null || libraryTrackId.HasValue)
        {
            var storedEvidence = snapshots.Select(item => ReadLibraryLinkEvidence(item.PayloadJson)).OfType<LibraryLinkEvidence>().ToArray();
            var isrcs = recordings.SelectMany(item => item.Identifiers).Where(item => item.Kind == RecordingIdentifierKinds.Isrc)
                .Select(item => item.Value).Concat(storedEvidence.Select(item => item.Isrc).OfType<string>()).ToHashSet(StringComparer.Ordinal);
            var mbids = recordings.SelectMany(item => item.Identifiers).Where(item => item.Kind == RecordingIdentifierKinds.MusicBrainz)
                .Select(item => item.Value).Concat(storedEvidence.Select(item => item.Mbid).OfType<string>()).ToHashSet(StringComparer.Ordinal);
            var titles = storedEvidence.Select(item => item.Title).ToHashSet(StringComparer.Ordinal);
            var labels = await libraryQuery.AsNoTracking()
                .Select(item => new { item.Id, item.Title, item.Artist, Isrc = item.Isrc ?? item.FileIsrc, item.MusicBrainzRecordingId })
                .ToArrayAsync(cancellationToken);
            var matchingIds = labels.Where(item => item.Id == libraryTrackId ||
                NormalizeLibraryIsrc(item.Isrc) is { } isrc && isrcs.Contains(isrc) ||
                LibraryMbid(item.MusicBrainzRecordingId) is { } mbid && mbids.Contains(mbid) ||
                titles.Count > 0 && titles.Contains(LibraryLinkTitle(item.Title, item.Artist)))
                .Select(item => item.Id).ToArray();
            libraryQuery = libraryQuery.Where(item => EF.Parameter(matchingIds).Contains(item.Id));
        }
        var libraries = await libraryQuery.ToArrayAsync(cancellationToken);
        var candidateIds = libraries.Select(item => item.Id).ToArray();
        var overrides = await db.ManualTrackOverrides.AsNoTracking().Where(item => item.RevokedAt == null &&
            (EF.Parameter(hashes).Contains(item.SourceExternalIdHash) || item.LibraryTrackId != null && EF.Parameter(candidateIds).Contains(item.LibraryTrackId.Value)))
            .ToArrayAsync(cancellationToken);
        var byTitle = libraries.ToLookup(item => LibraryLinkTitle(item.Title, item.Artist));
        var byIsrc = libraries.Where(item => LibraryIsrc(item) != null).ToLookup(item => LibraryIsrc(item)!);
        var byMbid = libraries.Where(item => LibraryMbid(item.MusicBrainzRecordingId) != null).ToLookup(item => LibraryMbid(item.MusicBrainzRecordingId)!);
        return new(recordings, linksByRecording, snapshotsBySource, automaticProviders, overrides, byTitle, byIsrc, byMbid);
    }

    private static LibraryLinkPlan? PlanLibraryLink(LibraryLinkCandidates data, CanonicalRecordingRecord recording,
        Guid? libraryTrackId)
    {
        var recordingLinks = data.Links[recording.Id].ToArray();
        if (recordingLinks.Any(item => item.Verification == ProviderIdentityVerification.Pinned ||
                item.VerificationMethod is ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
                    ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod) ||
            data.Overrides.Any(choice => recordingLinks.Any(link => choice.SourceProviderId == link.ProviderId &&
                choice.SourceExternalIdHash == link.ExternalIdHash))) return null;
        var evidence = recordingLinks.Where(item => data.AutomaticProviders.Contains(item.ProviderId) && IsLibraryLinkSource(item))
            .Select(link => data.Snapshots[(link.ProviderId, link.ExternalIdHash)].Where(snapshot =>
                    (snapshot.ProviderTrackIdentityId == null || snapshot.ProviderTrackIdentityId == link.Id) &&
                    (link.Scope == ProviderIdentityScope.Catalog && snapshot.ProviderAccountId == null ||
                     link.Scope == ProviderIdentityScope.Account && snapshot.ProviderAccountId == link.ProviderAccountId))
                .OrderByDescending(snapshot => snapshot.RetrievedAt).ThenByDescending(snapshot => snapshot.SnapshotVersion)
                .ThenBy(snapshot => snapshot.ResourceKind == "track" ? 0 : 1)
                .Select(snapshot => ReadLibraryLinkEvidence(snapshot.PayloadJson)).FirstOrDefault(item => item != null))
            .OfType<LibraryLinkEvidence>().ToArray();
        var codes = recording.Identifiers.Where(item => item.Kind == RecordingIdentifierKinds.Isrc).Select(item => item.Value)
            .Concat(evidence.Select(item => item.Isrc).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var mbids = recording.Identifiers.Where(item => item.Kind == RecordingIdentifierKinds.MusicBrainz).Select(item => item.Value)
            .Concat(evidence.Select(item => item.Mbid).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var candidates = new Dictionary<Guid, (LibraryTrackRecord Track, int Strength)>();
        foreach (var code in codes)
            foreach (var track in data.ByIsrc[code]) candidates[track.Id] = (track, 3);
        foreach (var mbid in mbids)
            foreach (var track in data.ByMbid[mbid]) candidates.TryAdd(track.Id, (track, 2));
        foreach (var item in evidence)
            foreach (var track in data.ByTitle[item.Title])
                if (HasLibraryCreditEvidence(item, track) &&
                    (codes.Count == 0 || NormalizeLibraryIsrc(track.Isrc) is not { } localCode || codes.Contains(localCode)))
                    candidates.TryAdd(track.Id, (track, 1));
        if (candidates.Count == 0)
            foreach (var item in evidence)
                foreach (var track in data.ByTitle[item.Title])
                    if (HasLibraryAlbumEvidence(item, track) && (codes.Count == 0 || LibraryIsrc(track) is not { } localCode || codes.Contains(localCode)))
                        candidates.TryAdd(track.Id, (track, 0));
        if (candidates.Count == 0) return null;
        var strongest = candidates.Values.Max(item => item.Strength);
        var best = candidates.Values.Where(item => item.Strength == strongest)
            .Where(item => !data.Overrides.Any(choice => choice.LibraryTrackId == item.Track.Id)).ToArray();
        if (best.Length == 0) return null;
        // Multiple copies of one established recording are safe; competing recordings remain separate.
        var groups = best.GroupBy(item => LibraryLinkKey(item.Track)).ToArray();
        if (groups.Length != 1) return new(recording, best.Select(item => item.Track).ToArray(), 0, mbids, true);
        var selected = groups[0].Select(item => item.Track).ToArray();
        if (libraryTrackId.HasValue && !selected.Any(item => item.Id == libraryTrackId.Value)) return null;
        var localMbid = selected.Select(item => LibraryMbid(item.MusicBrainzRecordingId)).OfType<string>().Distinct().ToArray();
        if (localMbid.Concat(mbids).Distinct().Count() > 1) return new(recording, selected, 0, mbids, true);
        return new(recording, selected, strongest, mbids, false);
    }

    private async Task<LibraryRecordingLinkResult> ApplyLibraryLinkAsync(AllstarrDbContext db, ProviderActorContext actor,
        string correlationId, LibraryLinkPlan plan, ManualTrackOverrideRecord[] overrides, CancellationToken cancellationToken)
    {
        var user = actor.EffectiveUserId!.Value;
        var recording = plan.Recording;
        var selected = plan.Selected;
        var strongest = plan.Strength;
        var mbids = plan.Mbids;
        var localMbid = selected.Select(item => LibraryMbid(item.MusicBrainzRecordingId)).OfType<string>().Distinct().ToArray();
        var local = selected[0];
        CanonicalRecordingRecord? target;
        try
        {
            target = local.CanonicalRecordingId is { } localId
                ? await FindSurvivorAsync(db, localId, cancellationToken)
                : await FindCanonicalByExactSignalsAsync(db, NormalizeLibraryIsrc(local.Isrc), LibraryMbid(local.MusicBrainzRecordingId), cancellationToken);
            var exact = await FindCanonicalByExactSignalsAsync(db, NormalizeLibraryIsrc(local.Isrc),
                LibraryMbid(local.MusicBrainzRecordingId), cancellationToken);
            if (exact != null && target != null && exact.Id != target.Id && exact.Id != recording.Id)
                return new(0, 0, 1);
        }
        catch (InvalidOperationException) { return new(0, 0, 1); }
        if (target != null && target.Id != recording.Id)
        {
            var targetLinks = await db.ProviderTrackIdentities.Where(item => item.CanonicalRecordingId == target.Id).ToArrayAsync(cancellationToken);
            if (await HasAvailabilityAuthorityConflictAsync(db, targetLinks, user, cancellationToken) ||
                overrides.Any(choice => targetLinks.Any(link => choice.SourceProviderId == link.ProviderId &&
                    choice.SourceExternalIdHash == link.ExternalIdHash)) ||
                !await HasAutomaticProviderIdentityAsync(db, target.Id, actor, cancellationToken) ||
                target.Identifiers.Where(item => item.Kind == RecordingIdentifierKinds.MusicBrainz).Select(item => item.Value)
                    .Concat(mbids).Concat(localMbid).Distinct().Count() > 1)
                return new(0, 0, 1);
        }
        var now = _clock.UtcNow;
        var previousRecordingId = recording.Id;
        var previousLocalRecordingId = target?.Id;
        var changedTracks = selected.Where(item => item.CanonicalRecordingId != recording.Id).Select(item => item.Id).ToHashSet();
        if (target != null && target.Id != recording.Id)
        {
            try { recording = await MergeRecordsAsync(db, recording, target, actor, correlationId, now, cancellationToken); }
            catch (RecordingMergeConflictException) { return new(0, 0, 1); }
        }
        var changed = changedTracks.Count > 0;
        foreach (var track in selected)
        {
            if (track.CanonicalRecordingId == recording.Id) continue;
            track.CanonicalRecordingId = recording.Id;
            track.UpdatedAt = now;
            track.Revision++;
        }
        var enriched = AttachIdentifier(db, recording, RecordingIdentifierKinds.MusicBrainz,
            localMbid.FirstOrDefault(), "library-link", now);
        foreach (var code in selected.Select(item => NormalizeLibraryIsrc(item.Isrc)).OfType<string>().Distinct())
            enriched |= AttachIdentifier(db, recording, RecordingIdentifierKinds.Isrc, code, "library-link", now);
        if (enriched)
        {
            recording.IsProvisional = Identifier(recording, RecordingIdentifierKinds.MusicBrainz) == null;
            recording.Revision++;
            recording.UpdatedAt = now;
        }
        if (changed || previousRecordingId != recording.Id || previousLocalRecordingId != null && previousLocalRecordingId != recording.Id)
            AddAudit(db, actor, correlationId, "canonical-recording.library-link", "linked", new
            {
                recordingId = recording.Id,
                sourceRecordingId = previousRecordingId,
                localRecordingId = previousLocalRecordingId,
                libraryTrackIds = selected.Select(item => item.Id),
                evidence = strongest switch { 3 => "isrc", 2 => "musicbrainz", 1 => "title-artist-duration", _ => "title-album-duration" }
            });
        return new(0, changedTracks.Count, 0);
    }

    private static async Task<long> ReadLibraryLinkDataVersionAsync(AllstarrDbContext db, CancellationToken cancellationToken)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA data_version";
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private sealed record LibraryLinkCandidates(CanonicalRecordingRecord[] Recordings,
        ILookup<Guid, ProviderTrackIdentityRecord> Links,
        ILookup<(string, string), ExternalMetadataSnapshotRecord> Snapshots,
        HashSet<string> AutomaticProviders, ManualTrackOverrideRecord[] Overrides,
        ILookup<string, LibraryTrackRecord> ByTitle, ILookup<string, LibraryTrackRecord> ByIsrc,
        ILookup<string, LibraryTrackRecord> ByMbid);

    private sealed record LibraryLinkPlan(CanonicalRecordingRecord Recording, LibraryTrackRecord[] Selected,
        int Strength, HashSet<string> Mbids, bool Conflict);

    private static LibraryLinkCandidates EmptyLibraryLinkCandidates() => new([], Array.Empty<ProviderTrackIdentityRecord>()
        .ToLookup(item => item.CanonicalRecordingId), Array.Empty<ExternalMetadataSnapshotRecord>()
        .ToLookup(item => (item.ProviderId, item.ExternalIdHash)), new(StringComparer.Ordinal), [],
        Array.Empty<LibraryTrackRecord>().ToLookup(item => item.Title),
        Array.Empty<LibraryTrackRecord>().ToLookup(item => item.Isrc!),
        Array.Empty<LibraryTrackRecord>().ToLookup(item => item.MusicBrainzRecordingId!));

    private static bool IsLibraryLinkSource(ProviderTrackIdentityRecord link) =>
        link.Verification == ProviderIdentityVerification.Verified && CatalogIdentityPolicy.IsPlaybackEligible(link) &&
        link.VerificationMethod != "automatic-suggestion" && link.VerificationMethod != "source-snapshot-hash";

    private static string LibraryLinkKey(LibraryTrackRecord track) => track.CanonicalRecordingId?.ToString("D") ??
        (LibraryMbid(track.MusicBrainzRecordingId) is { } mbid ? "mbid:" + mbid :
         LibraryIsrc(track) is { } isrc ? "isrc:" + isrc : "track:" + track.Id.ToString("D"));

    /// <summary>The song's recording code: the media server's own, or the one in the file, which proves only what it matches.</summary>
    internal static string? LibraryIsrc(LibraryTrackRecord track) => NormalizeLibraryIsrc(track.Isrc) ?? NormalizeLibraryIsrc(track.FileIsrc);

    internal static string? NormalizeLibraryIsrc(string? value)
    {
        var cleaned = value?.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        return cleaned != null && IsrcPattern.IsMatch(cleaned) ? cleaned : null;
    }

    private static string? LibraryMbid(string? value) =>
        Guid.TryParse(value, out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static string LinkText(string value) => string.Join(' ', UnicodeText.Normalize(value, NormalizationForm.FormKC)
        .ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"\s*[\(\[]\s*prod(?:uced)?\.?(?:\s+by)?\s+[^\)\]]+[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProductionCreditRegex();

    private static string LibraryLinkTitle(string title, string? artists) => FuzzyMatcher.NormalizeTitleForMatching(
        ProductionCreditRegex().Replace(title, match => FuzzyMatcher.RecordingVersionTags(match.Value).Count == 0 ? " " : match.Value), artists);

    private sealed record LibraryLinkEvidence(string Title, HashSet<string>[] Credits, long? Duration, string? Isrc, string? Mbid,
        string FullTitle, string? Album, bool? Explicit);

    private static bool HasLibraryCreditEvidence(LibraryLinkEvidence evidence, LibraryTrackRecord track)
    {
        if (evidence.Title.Length == 0 || evidence.Duration is not > 0 || track.DurationMilliseconds is not > 0 ||
            Math.Abs(evidence.Duration.Value - track.DurationMilliseconds.Value) > 2000 || evidence.Credits.Length == 0) return false;
        return new[] { track.Artist, track.AlbumArtist }.OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).Any(credit =>
        {
            var names = FuzzyMatcher.SplitCredits(credit).Select(LinkText).Distinct().ToArray();
            if (names.Length != evidence.Credits.Length || names.Any(name => name is "VARIOUS ARTISTS" or "VARIOUS")) return false;
            var matches = names.Select(name => evidence.Credits.Select((aliases, index) => (aliases, index))
                .Where(item => item.aliases.Contains(name)).Select(item => item.index).ToArray()).ToArray();
            return matches.All(item => item.Length == 1) && matches.Select(item => item[0]).Distinct().Count() == names.Length;
        });
    }

    // Services credit a song's guests, composers and singers each in their own way. The same title, version and length on the
    // same album and by one of the library song's artists is that song all the same, unless a title names a guest that the
    // other side doesn't know: an album can hold a song with and without one.
    private static bool HasLibraryAlbumEvidence(LibraryLinkEvidence evidence, LibraryTrackRecord track)
    {
        if (evidence.Duration is not > 0 || track.DurationMilliseconds is not > 0 ||
            Math.Abs(evidence.Duration.Value - track.DurationMilliseconds.Value) > 2000) return false;
        var album = FuzzyMatcher.AlbumTitleKey(FuzzyMatcher.AlbumNameForMatching(evidence.Album));
        if (album.Length == 0 || album != FuzzyMatcher.AlbumTitleKey(FuzzyMatcher.AlbumNameForMatching(track.Album))) return false;
        if (FuzzyMatcher.AlbumExplicitness(track.Album) is { } own && (evidence.Explicit ?? FuzzyMatcher.AlbumExplicitness(evidence.Album)) is { } other &&
            own != other) return false;
        if (!FuzzyMatcher.RecordingVersionsMatch(track.Title, track.Album, evidence.FullTitle, evidence.Album) ||
            !FuzzyMatcher.TitleAnnotationsMatch(track.Title, track.Artist, evidence.FullTitle,
                string.Join(", ", evidence.Credits.Select(names => names.First())))) return false;
        var artists = FuzzyMatcher.SplitCredits(track.Artist).Concat(FuzzyMatcher.SplitCredits(track.AlbumArtist))
            .Select(FuzzyMatcher.NormalizeForMatching).Where(name => name is not ("" or "various" or "various artists")).ToHashSet(StringComparer.Ordinal);
        var credited = evidence.Credits.SelectMany(names => names).Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal);
        if (!artists.Overlaps(credited)) return false;
        var (guests, creditedGuests) = (FuzzyMatcher.TitleFeatureCredits(track.Title), FuzzyMatcher.TitleFeatureCredits(evidence.FullTitle));
        return guests.All(name => credited.Contains(name) || creditedGuests.Contains(name)) &&
            creditedGuests.All(name => artists.Contains(name) || guests.Contains(name));
    }

    private static LibraryLinkEvidence? ReadLibraryLinkEvidence(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var title = Text(root.Property("Title", "Name"));
            if (string.IsNullOrWhiteSpace(title)) return null;
            var credits = new List<HashSet<string>>();
            void Add(JsonElement value, HashSet<string> names)
            {
                var name = Text(value) ?? Text(value.Property("Name"));
                if (!string.IsNullOrWhiteSpace(name)) names.Add(LinkText(name));
            }
            void Aliases(JsonElement value, HashSet<string> names)
            {
                if (value.ValueKind == JsonValueKind.Array)
                    foreach (var alias in value.EnumerateArray()) Add(alias, names);
            }
            if (root.Property("Artists", "ArtistCredit", "artist-credit") is { ValueKind: JsonValueKind.Array } artists)
                foreach (var artist in artists.EnumerateArray())
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    Add(artist, names);
                    Aliases(artist.Property("Aliases"), names);
                    var creditedArtist = artist.Property("Artist");
                    Add(creditedArtist, names);
                    Aliases(creditedArtist.Property("Aliases"), names);
                    if (names.Count > 0) credits.Add(names);
                }
            if (credits.Count == 0 && Text(root.Property("Artist")) is { } artistName)
                credits.AddRange(FuzzyMatcher.SplitCredits(artistName).Select(name => new HashSet<string>(StringComparer.Ordinal) { LinkText(name) }));
            if (credits.Count == 1) Aliases(root.Property("ArtistAliases"), credits[0]);
            long? Number(params ReadOnlySpan<string> fields) => root.Property(fields) is { ValueKind: JsonValueKind.Number } value &&
                value.TryGetInt64(out var number) ? number : null;
            var duration = Number("DurationMilliseconds", "DurationMs", "Length") ?? Number("Duration") * 1000;
            if (duration == null && TimeSpan.TryParse(Text(root.Property("Duration")), CultureInfo.InvariantCulture, out var precise))
                duration = (long)precise.TotalMilliseconds;
            if (duration is <= 0 or > 86400000) duration = null;
            return new(LibraryLinkTitle(title, string.Join(", ", credits.SelectMany(item => item))), credits.ToArray(), duration, NormalizeLibraryIsrc(Text(root.Property("Isrc"))),
                LibraryMbid(Text(root.Property("MusicBrainzRecordingId"))), title,
                root.Property("Album") is var album && Text(album) is { } name ? name : Text(album.Property("Title", "Name")),
                root.Property("ExplicitContentLyrics") is { ValueKind: JsonValueKind.Number } rating && rating.TryGetInt32(out var rated)
                    ? rated switch { 1 => true, 0 or 3 => false, _ => null } : null);
        }
        catch (JsonException) { return null; }
    }
}
