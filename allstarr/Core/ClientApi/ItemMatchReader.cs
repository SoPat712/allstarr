using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Local;
using allstarr.Providers.Spotify;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApi;

public sealed partial class ItemMatchReader(
    IDbContextFactory<AllstarrDbContext> factory,
    ItemLyricsReader items,
    ILocalLibraryService localLibrary,
    TrackMatchCommandService commands,
    IProtocolProviderGateway providers,
    IProviderRegistry registry,
    ITrackIdentityService identities,
    IEffectiveProviderPolicyResolver policies, LibraryProviderResolver libraryProvider, IApplicationCache? cache = null)
{
    /// <summary>What is known of the song's match, with the copies its last <see cref="ReadChoicesAsync"/> found; no service is asked.</summary>
    public async Task<ClientItemMatch?> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string itemId) =>
        await LoadAsync(http, execution, itemId) is { } match ? Named(await WithChoicesAsync(http, execution, match, search: false)) : null;

    // Item details need only the state, confidence and who decided, so the candidates' ISRCs, icons and revision are skipped.
    public async Task<ClientItemMatch?> ReadSummaryAsync(HttpContext http, ProtocolExecutionContext execution, string itemId,
        TrackMatchLibraryMemo libraryMemo) =>
        await LoadAsync(http, execution, itemId, libraryMemo, summary: true) is { } match ? Named(match) : null;

    /// <summary>The summaries later reads of these songs use, once <see cref="UseSummaries"/> hands them to the request.</summary>
    internal async Task<SummaryBatch> LoadSummariesAsync(ProtocolExecutionContext execution,
        IReadOnlyDictionary<string, Guid?> recordings, TrackMatchLibraryMemo libraryMemo)
    {
        // SQLite answers its "async" reads before returning, so without this the caller's next read waits for all of it.
        await Task.Yield();
        var owner = Actor(execution).UserId;
        var token = execution.CancellationToken;
        // Every song's summary needs the listener's playable services; asked for beside these reads, they are ready by then.
        var order = Task.Run(() => providers.GetPlayableProviderOrderAsync(execution.RequireActor(), token), token);
        var recordingIds = recordings.Values.OfType<Guid>().Distinct().ToArray();
        var hashes = recordings.Keys.Select(LocalLibraryService.ParseExternalResource).Where(item => item.isExternal)
            .Select(item => CanonicalCatalogKeys.Hash(item.externalId!)).Distinct().ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        var decisions = await db.TrackMatches.AsNoTracking().Where(item => item.OwnerUserId == owner &&
                item.CanonicalRecordingId.HasValue && recordingIds.Contains(item.CanonicalRecordingId.Value))
            .Select(item => new { item.ExternalSnapshotId, item.CanonicalRecordingId }).ToArrayAsync(token);
        var links = await db.ProviderTrackIdentities.AsNoTracking().Where(item => recordingIds.Contains(item.CanonicalRecordingId)).ToArrayAsync(token);
        var snapshotIds = decisions.Select(item => item.ExternalSnapshotId).ToArray();
        var identityIds = links.Select(item => (Guid?)item.Id).ToArray();
        hashes = hashes.Concat(links.Select(item => item.ExternalIdHash)).Distinct().ToArray();
        var protocol = execution.Protocol.ToString().ToLowerInvariant();
        IQueryable<ExternalMetadataSnapshotRecord> Visible(IQueryable<ExternalMetadataSnapshotRecord> query) => query.Where(item => item.OwnerUserId == owner &&
            item.ResourceKind == "track" && item.ProviderId != "allstarr" && item.Protocol == protocol &&
            item.BackendInstanceId == execution.BackendInstanceId && item.BackendPrincipalId == execution.VerifiedBackendPrincipalId);
        // Three lookups that each use an index; one filter joining them with "or" walked every snapshot the listener has.
        // Rows load without payloads, which only the chosen snapshots need.
        var rows = new List<ExternalMetadataSnapshotRecord>();
        if (snapshotIds.Length > 0)
            rows.AddRange(await Visible(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => snapshotIds.Contains(item.Id))).Select(ItemDetailsReader.WithoutPayload).ToArrayAsync(token));
        if (identityIds.Length > 0)
            rows.AddRange(await Visible(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => identityIds.Contains(item.ProviderTrackIdentityId))).Select(ItemDetailsReader.WithoutPayload).ToArrayAsync(token));
        if (hashes.Length > 0)
            rows.AddRange(await Visible(db.ExternalMetadataSnapshots.AsNoTracking().Where(item => hashes.Contains(item.ExternalIdHash))).Select(ItemDetailsReader.WithoutPayload).ToArrayAsync(token));
        var snapshots = rows.DistinctBy(item => item.Id).OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
            .ThenByDescending(item => item.Id).ToArray();
        var answered = await AnsweredSourcesAsync(db, owner, snapshots, token);
        var selected = new Dictionary<string, ExternalMetadataSnapshotRecord>(StringComparer.Ordinal);
        foreach (var (itemId, recording) in recordings)
        {
            var parsed = LocalLibraryService.ParseExternalResource(itemId);
            if (parsed.isExternal && parsed.type != "song") continue;
            var provider = parsed.isExternal ? registry.ResolveProviderId(parsed.provider!) : null;
            var hash = parsed.isExternal ? CanonicalCatalogKeys.Hash(parsed.externalId!) : null;
            var snapshot = parsed.isExternal && provider != "allstarr" ? snapshots.FirstOrDefault(item =>
                (item.ProviderId == provider || item.ProviderId == parsed.provider) && item.ExternalIdHash == hash) : null;
            if (recording.HasValue)
            {
                var decided = decisions.Where(item => item.CanonicalRecordingId == recording).Select(item => item.ExternalSnapshotId).ToHashSet();
                var linked = links.Where(item => item.CanonicalRecordingId == recording).ToArray();
                var recorded = snapshots.Where(item => decided.Contains(item.Id) || linked.Any(link => link.Id == item.ProviderTrackIdentityId ||
                    link.ProviderId == item.ProviderId && link.ExternalIdHash == item.ExternalIdHash))
                    .OrderByDescending(item => decided.Contains(item.Id))
                    .ThenByDescending(item => answered.Contains((item.ProviderId, item.ExternalIdHash))).FirstOrDefault();
                if (recorded != null && (snapshot == null || decided.Contains(recorded.Id))) snapshot = recorded;
            }
            if (snapshot != null) selected[itemId] = snapshot;
        }
        var chosen = selected.Values.Select(item => item.Id).Distinct().ToArray();
        var payloads = chosen.Length == 0 ? new Dictionary<Guid, string>() : await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => chosen.Contains(item.Id)).ToDictionaryAsync(item => item.Id, item => item.PayloadJson, token);
        foreach (var snapshot in selected.Values) snapshot.PayloadJson = payloads.GetValueOrDefault(snapshot.Id) ?? "{}";
        var reviews = await commands.GetClientReviewsAsync(Actor(execution), chosen, token, libraryMemo);
        return new SummaryBatch(selected.Where(item => reviews.ContainsKey(item.Value.Id))
            .ToDictionary(item => item.Key, item => new SummaryEntry(item.Value, reviews[item.Value.Id]), StringComparer.Ordinal), order);
    }

    private const string ProviderOrderKey = "match-provider-order";

    internal static void UseSummaries(HttpContext http, SummaryBatch batch)
    {
        lock (http.Items)
        {
            http.Items[typeof(SummaryBatch)] = batch;
            if (batch.Order != null && http.Items[ProviderOrderKey] is not Task<IReadOnlyList<string>>) http.Items[ProviderOrderKey] = batch.Order;
        }
    }

    internal sealed record SummaryEntry(ExternalMetadataSnapshotRecord Snapshot, TrackMatchReviewData Review);
    internal sealed record SummaryBatch(IReadOnlyDictionary<string, SummaryEntry> Items, Task<IReadOnlyList<string>>? Order = null);

    public async Task<ClientItemMatch?> SetAsync(HttpContext http, ProtocolExecutionContext execution, string itemId, SetClientMatchRequest request)
    {
        var match = await LoadAsync(http, execution, itemId);
        if (match == null) return null;
        RequireRevision(match, request.ExpectedRevision);
        var candidate = match.Candidates.SingleOrDefault(item => item.Value.CandidateId == request.CandidateId);
        if (candidate == null)
        {
            candidate = (await WithChoicesAsync(http, execution, match, search: true)).Candidates
                .SingleOrDefault(item => item.Value.CandidateId == request.CandidateId) ?? throw new ArgumentException("The candidate is unavailable.");
            // Remembered before it is chosen: the choice checks what is stored of it against the clean-only setting.
            if (candidate is { ProviderId: { } service, ExternalId: { } copy })
                await NameAsync(execution, [$"ext-{service}-song-{copy}"]);
        }
        var result = await commands.ResolveSnapshotAsync(Actor(execution), match.Snapshot.Id,
            new(candidate.LibraryTrackId.HasValue ? "local" : "provider", candidate.LibraryTrackId,
                ExternalProvider: candidate.ProviderId, ExternalId: candidate.ExternalId, AuthorityScope: "personal",
                ExpectedAuthority: Stamp(match.Personal), ExpectedMatchRevision: request.ExpectedRevision),
            http.TraceIdentifier, execution.CancellationToken);
        RequireSuccess(result.Succeeded, result.Failure);
        return await ReadAsync(http, execution, itemId);
    }

    public async Task<ClientItemMatch?> RejectAsync(HttpContext http, ProtocolExecutionContext execution, string itemId, RejectClientMatchRequest request)
    {
        var match = await LoadAsync(http, execution, itemId);
        if (match == null) return null;
        RequireRevision(match, request.ExpectedRevision);
        var result = await commands.ResolveSnapshotAsync(Actor(execution), match.Snapshot.Id,
            new("reject", AuthorityScope: "personal", ExpectedAuthority: Stamp(match.Personal), ExpectedMatchRevision: request.ExpectedRevision),
            http.TraceIdentifier, execution.CancellationToken);
        RequireSuccess(result.Succeeded, result.Failure);
        return await ReadAsync(http, execution, itemId);
    }

    public async Task<ClientItemMatch?> ClearAsync(HttpContext http, ProtocolExecutionContext execution, string itemId, string expectedRevision)
    {
        var match = await LoadAsync(http, execution, itemId);
        if (match == null) return null;
        RequireRevision(match, expectedRevision);
        if (match.Personal == null) return Named(match);
        var result = await commands.ClearClientMatchAsync(Actor(execution), match.Snapshot.Id, match.Personal,
            expectedRevision, http.TraceIdentifier, execution.CancellationToken);
        RequireSuccess(result.Succeeded, result.Failure);
        return await ReadAsync(http, execution, itemId);
    }

    /// <summary>What the listener's app gets: each copy with its track id, and two sources of one name told apart.</summary>
    private ClientItemMatch Named(Match match)
    {
        var value = match.Value;
        var copies = match.Candidates.ToDictionary(item => item.Value.CandidateId, item => TrackId(match, item), StringComparer.Ordinal);
        var names = SourceNames.Apart(value.Candidates.Append(value.Current).OfType<ClientMatchCandidate>().Select(item => (item.Provider.Id, item.Provider.Name)),
            id => registry.TryGet(id, out var source) && source?.Origin == ProviderOrigin.Extension);
        ClientMatchCandidate Shown(ClientMatchCandidate item) => item with
        {
            TrackId = copies.GetValueOrDefault(item.CandidateId),
            Provider = names.TryGetValue(item.Provider.Id, out var name) ? item.Provider with { Name = name } : item.Provider
        };
        return value with { Current = value.Current is { } current ? Shown(current) : null, Candidates = value.Candidates.Select(Shown).ToArray() };
    }

    private static string? TrackId(Match match, Candidate copy)
    {
        var source = copy.LibraryTrackId is { } id ? match.LibraryTracks.FirstOrDefault(track => track.Id == id)?.BackendItemId
            : $"ext-{copy.ProviderId}-song-{copy.ExternalId}";
        return source != null && ClientApiV2.V2Ids.IsValidSource(source, ClientApiV2.V2IdKind.Track) ? ClientApiV2.V2Ids.TrackSource(source) : null;
    }

    private async Task<Match?> LoadAsync(HttpContext http, ProtocolExecutionContext execution, string itemId,
        TrackMatchLibraryMemo? libraryMemo = null, bool summary = false)
    {
        var actor = Actor(execution);
        var token = execution.CancellationToken;
        var timing = summary ? http.Items[typeof(ItemMatchTiming)] as ItemMatchTiming : null;
        var mark = Stopwatch.GetTimestamp();
        await using var db = await factory.CreateDbContextAsync(token);
        var (external, provider, kind, externalId) = localLibrary.ParseExternalId(itemId);
        if (external && kind != "song") return null;
        var requestedProvider = provider;
        if (external) provider = registry.ResolveProviderId(provider!);
        ExternalMetadataSnapshotRecord? snapshot;
        TrackMatchReviewData review;
        var revision = "";
        if (summary && http.Items[typeof(SummaryBatch)] is SummaryBatch batch)
        {
            if (!batch.Items.TryGetValue(itemId, out var entry)) return null;
            snapshot = entry.Snapshot;
            review = entry.Review;
        }
        else
        {
            var query = db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == actor.UserId &&
                item.ResourceKind == "track" && item.ProviderId != "allstarr" &&
                item.Protocol == execution.Protocol.ToString().ToLowerInvariant() && item.BackendInstanceId == execution.BackendInstanceId &&
                item.BackendPrincipalId == execution.VerifiedBackendPrincipalId);
            snapshot = null;
            if (external && provider != "allstarr")
            {
                var hash = CanonicalCatalogKeys.Hash(externalId!);
                snapshot = await query.Where(item => (item.ProviderId == provider || item.ProviderId == requestedProvider) && item.ExternalIdHash == hash)
                    .OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
                    .ThenByDescending(item => item.Id).FirstOrDefaultAsync(token);
            }
            var recording = external
                ? (await identities.ResolveRecordingAsync(execution.RequireActor(), itemId, token))?.Id
                : await items.ResolveRecordingIdAsync(http, execution, itemId);
            timing?.Add(ref timing.Resolve, ref mark);
            if (recording.HasValue) snapshot = await PreferRecordedAsync(db, query, actor.UserId, recording.Value, snapshot, token);
            timing?.Add(ref timing.Snapshots, ref mark);
            if (snapshot == null) return null;
            revision = summary ? "" : await TrackMatchRevision.ReadAsync(db, snapshot, actor.UserId, token);
            review = await commands.GetClientReviewDataAsync(actor, snapshot.Id, token, libraryMemo);
        }
        timing?.Add(ref timing.Review, ref mark);
        snapshot = review.Snapshots.OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
            .ThenByDescending(item => item.Id).FirstOrDefault();
        if (snapshot == null) return null;
        var decision = review.LatestDecisions.OrderByDescending(item => item.DecidedAt).ThenByDescending(item => item.DecisionVersion).FirstOrDefault();
        var layers = ManualTrackOverrides.Select(review.ActiveOverrides.DistinctBy(item => item.Id), actor.UserId);
        var sourceIdentity = review.ProviderIdentities.FirstOrDefault(identity => identity.Id == snapshot.ProviderTrackIdentityId) ??
            review.ProviderIdentities.FirstOrDefault(identity => identity.ProviderId == snapshot.ProviderId && identity.ExternalIdHash == snapshot.ExternalIdHash);
        var order = await OrderAsync(http, execution);
        var policy = await PolicyAsync(http, execution);
        timing?.Add(ref timing.Policy, ref mark);
        var sourceSong = TrackIdentityService.ReadDisplaySong(snapshot.PayloadJson, snapshot.ProviderId, externalId ?? "stored");
        if (policy.Preferences.ExplicitFilter == "CleanOnly" && (sourceSong == null || !policy.Includes(sourceSong))) return null;
        // A copy somebody picked stays the choice, and listed, also while its source can't play.
        var listed = layers.Effective?.TargetProviderId is { } picked && policy.IsEnabled(picked) && registry.TryGet(registry.ResolveProviderId(picked), out _)
            ? [.. order, picked] : order;
        var projection = TrackRouteProjector.Project(snapshot, decision, layers.Effective, sourceIdentity,
            review.LibraryTracks, review.ProviderIdentities, listed, policy);
        var playableProviders = listed.Select(ExternalTrackPlaybackPolicy.Normalize).ToHashSet(StringComparer.Ordinal);
        var library = review.LibraryTracks.ToDictionary(item => item.Id);
        var rows = TrackMatchReviewCandidates.Build(snapshot, decision, projection, library, playableProviders, library.Keys.ToHashSet());
        var reading = new Reading(http, execution, db, summary, snapshot, review, sourceIdentity, policy, playableProviders);
        List<Candidate> candidates = [];
        ClientMatchCandidate? current = null;
        foreach (var row in rows.Select(item => JsonSerializer.SerializeToElement(item)))
        {
            if (await ReadCandidateAsync(reading, row) is not { } candidate) continue;
            candidates.Add(candidate);
            if (row.GetProperty("isCurrent").GetBoolean() && projection.ReviewState != TrackMatchState.Rejected) current = candidate.Value;
        }
        // What plays once a listener takes their choice back stays a choice too.
        Candidate? automatic = null;
        if (!summary && layers.Personal != null)
        {
            var without = TrackRouteProjector.Project(snapshot, decision, layers.Household, sourceIdentity, review.LibraryTracks, review.ProviderIdentities, order, policy);
            var row = TrackMatchReviewCandidates.Build(snapshot, decision, without, library, playableProviders, library.Keys.ToHashSet())
                .Select(item => JsonSerializer.SerializeToElement(item)).FirstOrDefault(item => item.GetProperty("isCurrent").GetBoolean());
            if (row.ValueKind == JsonValueKind.Object) automatic = await ReadCandidateAsync(reading, row);
            if (automatic != null && candidates.All(item => item.Value.CandidateId != automatic.Value.CandidateId)) candidates.Add(automatic);
        }
        var state = projection.ReviewState;
        var confidence = Finite(decision?.Confidence);
        var nativeSource = external && provider != "allstarr" && provider == registry.ResolveProviderId(snapshot.ProviderId) &&
            CanonicalCatalogKeys.Hash(externalId!) == snapshot.ExternalIdHash;
        if (current == null && nativeSource && decision == null && layers.Effective == null &&
            playableProviders.Contains(ExternalTrackPlaybackPolicy.Normalize(provider)) && policy.IsAutomatic(provider!) &&
            await ReadOwnSourceAsync(reading, provider!, externalId!) is { } own)
        {
            current = own;
            candidates.Insert(0, new(current, null, provider, externalId));
            state = TrackMatchState.Accepted;
        }
        if (current is { IsExternal: true } && state is TrackMatchState.Accepted or TrackMatchState.Pinned &&
            decision?.CanonicalRecordingId == null && external && provider != "allstarr" &&
            candidates.Any(item => item.Value.CandidateId == current.CandidateId && item.ExternalId == externalId &&
                registry.ResolveProviderId(item.ProviderId!) == provider))
        {
            current = current with { Confidence = 1, Reasons = current.Reasons.Append("same_song").Distinct(StringComparer.Ordinal).ToArray() };
            for (var index = 0; index < candidates.Count; index++)
                if (candidates[index].Value.CandidateId == current.CandidateId) candidates[index] = candidates[index] with { Value = current };
            confidence = 1;
        }
        candidates = OncePerSource(candidates, current, automatic?.Value, sourceIdentity?.ExternalId ?? (nativeSource ? externalId : null), snapshot.ProviderId);
        timing?.Add(ref timing.Routes, ref mark);
        if (!summary && revision != await TrackMatchRevision.ReadAsync(db, snapshot, actor.UserId, token))
            throw new DbUpdateConcurrencyException("The match changed.");
        return new(new(state.ToString().ToLowerInvariant(), confidence, layers.EffectiveScope,
            current, candidates.Select(item => item.Value).DistinctBy(item => item.CandidateId).ToArray(), revision),
            snapshot, layers.Personal, candidates.DistinctBy(item => item.Value.CandidateId).ToArray())
        {
            SourceIdentity = sourceIdentity,
            SourceId = nativeSource ? externalId : sourceIdentity?.ExternalId,
            LibraryTracks = review.LibraryTracks
        };
    }

    // Of the listener's stored songs of one recording, the one a decision was made for goes before the song asked for.
    private static async Task<ExternalMetadataSnapshotRecord?> PreferRecordedAsync(AllstarrDbContext db, IQueryable<ExternalMetadataSnapshotRecord> songs,
        Guid owner, Guid recording, ExternalMetadataSnapshotRecord? requested, CancellationToken token)
    {
        // Decisions and identities first, so only their snapshots are read and not every song the listener has.
        var decided = (await db.TrackMatches.AsNoTracking().Where(decision => decision.OwnerUserId == owner &&
                decision.CanonicalRecordingId == recording).Select(decision => decision.ExternalSnapshotId).ToArrayAsync(token)).ToHashSet();
        var linked = await db.ProviderTrackIdentities.AsNoTracking().Where(identity => identity.CanonicalRecordingId == recording)
            .Select(identity => new { identity.Id, identity.ProviderId, identity.ExternalIdHash }).ToArrayAsync(token);
        var decidedIds = decided.ToArray();
        var identityIds = linked.Select(identity => (Guid?)identity.Id).ToArray();
        var hashes = linked.Select(identity => identity.ExternalIdHash).Distinct(StringComparer.Ordinal).ToArray();
        var stored = (await songs.Where(item => decidedIds.Contains(item.Id) || identityIds.Contains(item.ProviderTrackIdentityId) ||
                hashes.Contains(item.ExternalIdHash)).ToArrayAsync(token))
            .Where(item => decided.Contains(item.Id) || linked.Any(identity => identity.Id == item.ProviderTrackIdentityId ||
                identity.ProviderId == item.ProviderId && identity.ExternalIdHash == item.ExternalIdHash)).ToArray();
        // A copy chosen for the song can be the same recording, and it was stored after the song it was chosen for.
        var answered = await AnsweredSourcesAsync(db, owner, stored, token);
        var recorded = stored
            .OrderByDescending(item => decided.Contains(item.Id))
            .ThenByDescending(item => answered.Contains((item.ProviderId, item.ExternalIdHash))).ThenByDescending(item => item.RetrievedAt)
            .ThenByDescending(item => item.SnapshotVersion).ThenByDescending(item => item.Id).FirstOrDefault();
        return recorded != null && (requested == null || decided.Contains(recorded.Id)) ? recorded : requested;
    }

    // What the candidates of one match are read with.
    private sealed record Reading(HttpContext Http, ProtocolExecutionContext Execution, AllstarrDbContext Db, bool Summary,
        ExternalMetadataSnapshotRecord Snapshot, TrackMatchReviewData Review, ProviderTrackIdentityRecord? SourceIdentity,
        EffectiveProviderPolicySnapshot Policy, IReadOnlySet<string> PlayableProviders);

    private async Task<Candidate?> ReadCandidateAsync(Reading reading, JsonElement row)
    {
        var (http, execution, db, summary, snapshot, review, _, policy, playable) = reading;
        var token = execution.CancellationToken;
        var local = row.GetProperty("isLocal").GetBoolean();
        Guid? libraryId = local && Guid.TryParse(Text(row, "libraryTrackId"), out var id) ? id : null;
        var routes = row.GetProperty("providerTrackIds");
        var route = !local && routes.ValueKind == JsonValueKind.Object ? routes.EnumerateObject()
            .FirstOrDefault(pair => playable.Contains(ExternalTrackPlaybackPolicy.Normalize(pair.Name))) : default;
        var library = local && !summary ? await libraryProvider.ResolveAsync(http, execution) : null;
        // An older stored spelling of a service is that service.
        var providerId = local ? library?.Id ?? "library" : string.IsNullOrEmpty(route.Name) ? null : registry.ResolveProviderId(route.Name);
        var targetId = local ? null : route.Value.GetString();
        if (string.IsNullOrEmpty(providerId) || !local && string.IsNullOrWhiteSpace(targetId)) return null;
        var track = local ? review.LibraryTracks.FirstOrDefault(item => item.Id == libraryId) : null;
        if (policy.Preferences.ExplicitFilter == "CleanOnly")
        {
            if (local)
            {
                var recording = track?.CanonicalRecordingId;
                if (!await db.CanonicalRecordings.AnyAsync(item => item.Id == recording && item.IsExplicit == false, token)) return null;
            }
            else if (await providers.GetStoredSongAsync(execution, providerId, targetId!) is not { } song || !policy.Includes(song)) return null;
        }
        var isrc = Text(row, "candidateIsrc");
        if (string.IsNullOrWhiteSpace(isrc) && !summary)
            isrc = local ? track?.Isrc ?? track?.FileIsrc
                : await ReadStoredIsrcAsync(db, execution, snapshot, review.ProviderIdentities, providerId, targetId!, token);
        var candidate = new ClientMatchCandidate(CandidateId(local ? $"local:{libraryId}" : $"{providerId}:{targetId}"),
            Text(row, "title"), Text(row, "artist"), Text(row, "album"), Milliseconds(row), isrc,
            library ?? await ReadProviderAsync(reading, providerId, execution.Protocol.ToString()), !local,
            Number(row, "confidence"), Strings(row, "reasons"));
        // A chosen copy that no saved decision lists would otherwise be shown under the title of the song it stands for.
        if (!summary && !local && row.GetProperty("isCurrent").GetBoolean() && row.GetProperty("components").ValueKind != JsonValueKind.Object &&
            (ExternalTrackPlaybackPolicy.Normalize(providerId) != ExternalTrackPlaybackPolicy.Normalize(snapshot.ProviderId) ||
             CanonicalCatalogKeys.Hash(targetId!) != snapshot.ExternalIdHash) &&
            await ReadStoredCopyAsync(db, execution, snapshot, providerId, targetId!, token) is { } copy)
            candidate = AsCopy(candidate, copy, snapshot, reading.SourceIdentity);
        return new(candidate, libraryId, local ? null : providerId, targetId);
    }

    // The song itself, for a match nobody and nothing has decided yet.
    private async Task<ClientMatchCandidate?> ReadOwnSourceAsync(Reading reading, string provider, string externalId)
    {
        var song = TrackIdentityService.ReadDisplaySong(reading.Snapshot.PayloadJson, provider, externalId);
        if (song == null || !reading.Policy.Includes(song)) return null;
        var isrc = reading.Summary ? null : await ReadStoredIsrcAsync(reading.Db, reading.Execution, reading.Snapshot,
            reading.Review.ProviderIdentities, provider, externalId, reading.Execution.CancellationToken);
        return new(CandidateId($"{provider}:{externalId}"), song.Title, song.Artist, song.Album,
            song.PreciseDuration.HasValue ? (long)song.PreciseDuration.Value.TotalMilliseconds : song.Duration * 1000L, isrc,
            await ReadProviderAsync(reading, provider, provider), true, 1, ["same_song"]);
    }

    private async Task<ItemDetailsProvider> ReadProviderAsync(Reading reading, string providerId, string fallbackName)
    {
        registry.TryGet(providerId, out var descriptor);
        var name = descriptor?.DisplayName ?? fallbackName;
        var icon = reading.Summary ? null : (await ProviderArtworkResolver.ResolveIconsAsync(reading.Http.RequestServices, [providerId],
            reading.Execution.CancellationToken)).GetValueOrDefault(providerId);
        return icon?.Provider(providerId, name) ?? new(providerId, name, null);
    }

    private static string CandidateId(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    // A source has one recording on several albums (the single, a compilation), and each plays the same, so it is one choice.
    // The copy in use and the song itself always stay, and so does another source of the service: it may play it better.
    private static List<Candidate> OncePerSource(List<Candidate> candidates, ClientMatchCandidate? current, ClientMatchCandidate? automatic,
        string? sourceId, string sourceProvider)
    {
        bool Stays(Candidate item) => item.ProviderId == null || item.Value.CandidateId == current?.CandidateId || item.Value.CandidateId == automatic?.CandidateId ||
            sourceId != null && ServiceCatalog.Same(item.ProviderId, item.ExternalId!, sourceProvider, sourceId);
        var kept = candidates.Where(Stays).ToList();
        foreach (var item in candidates.Where(item => !Stays(item)))
            if (string.IsNullOrWhiteSpace(item.Value.Isrc) || !kept.Any(other => other.ProviderId == item.ProviderId &&
                    string.Equals(other.Value.Isrc, item.Value.Isrc, StringComparison.OrdinalIgnoreCase) &&
                    (other.Value.DurationMs is not { } length || item.Value.DurationMs is not { } own || Math.Abs(length - own) <= 2000)))
                kept.Add(item);
        return candidates.Where(kept.Contains).ToList();
    }

    private async Task<string?> ReadStoredIsrcAsync(AllstarrDbContext db, ProtocolExecutionContext execution,
        ExternalMetadataSnapshotRecord source, IReadOnlyList<ProviderTrackIdentityRecord> links, string providerId, string externalId,
        CancellationToken token)
    {
        providerId = registry.ResolveProviderId(providerId);
        var storedProviders = links.Select(item => item.ProviderId).Append(source.ProviderId).Append(providerId)
            .Where(item => registry.ResolveProviderId(item) == providerId).Distinct(StringComparer.Ordinal).ToArray();
        var snapshots = await StoredCopies(db, execution, source, storedProviders, externalId).ToArrayAsync(token);
        foreach (var snapshot in snapshots)
        {
            try
            {
                using var payload = JsonDocument.Parse(snapshot.PayloadJson);
                var isrc = Text(payload.RootElement, "Isrc") ?? Text(payload.RootElement, "isrc") ?? Text(payload.RootElement, "ISRC");
                if (!string.IsNullOrWhiteSpace(isrc)) return isrc;
            }
            catch (JsonException) { }
        }
        var recordingIds = links.Where(item => registry.ResolveProviderId(item.ProviderId) == providerId && item.ExternalId == externalId &&
            CatalogIdentityPolicy.IsPlaybackEligible(item)).Select(item => item.CanonicalRecordingId).Distinct().ToArray();
        return await db.RecordingIdentifiers.AsNoTracking().Where(item => recordingIds.Contains(item.RecordingId) &&
            item.Kind == RecordingIdentifierKinds.Isrc).OrderBy(item => item.CreatedAt).Select(item => item.Value).FirstOrDefaultAsync(token);
    }

    // Everything stored of one service's song that this listener may see, the latest first.
    private static IOrderedQueryable<ExternalMetadataSnapshotRecord> StoredCopies(AllstarrDbContext db, ProtocolExecutionContext execution,
        ExternalMetadataSnapshotRecord source, string[] storedProviders, string externalId)
    {
        var hash = CanonicalCatalogKeys.Hash(externalId);
        return db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == source.OwnerUserId &&
            item.Protocol == source.Protocol && item.BackendInstanceId == source.BackendInstanceId &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId && storedProviders.Contains(item.ProviderId) && item.ExternalIdHash == hash &&
            (item.ResourceKind == "track" || item.ResourceKind == "playback-metadata") &&
            (item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId && account.Enabled &&
                (account.OwnerUserId == null || account.OwnerUserId == source.OwnerUserId))))
            .OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion);
    }

    private static TrackMatchActor Actor(ProtocolExecutionContext execution) => new(execution.RequireActor().EffectiveUserId!.Value, false);
    private static ManualAuthorityRevision? Stamp(ManualTrackOverrideRecord? authority) => authority == null ? null : new(authority.Id, authority.Revision);
    private static void RequireRevision(Match match, string revision)
    {
        if (match.Value.Revision != revision) throw new DbUpdateConcurrencyException("The match changed.");
    }
    private static void RequireSuccess(bool succeeded, TrackMatchCommandFailure failure)
    {
        if (succeeded) return;
        if (failure == TrackMatchCommandFailure.Conflict) throw new DbUpdateConcurrencyException("The match changed.");
        if (failure is TrackMatchCommandFailure.NotFound or TrackMatchCommandFailure.Forbidden) throw new KeyNotFoundException();
        throw new ArgumentException("The match selection is invalid.");
    }
    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static double? Finite(double? value) => value.HasValue && double.IsFinite(value.Value) ? Math.Clamp(value.Value, 0, 1) : null;
    private static double? Number(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? Finite(number) : null;
    private static long? Milliseconds(JsonElement item) => item.GetProperty("durationMilliseconds") is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 && number < long.MaxValue ? (long)Math.Round(number) : null;
    private static string[] Strings(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(part => part.ValueKind == JsonValueKind.String).Select(part => part.GetString()!).ToArray() : [];
    private sealed record Candidate(ClientMatchCandidate Value, Guid? LibraryTrackId, string? ProviderId, string? ExternalId);
    private sealed record Match(ClientItemMatch Value, ExternalMetadataSnapshotRecord Snapshot, ManualTrackOverrideRecord? Personal, IReadOnlyList<Candidate> Candidates)
    {
        public ProviderTrackIdentityRecord? SourceIdentity { get; init; }
        /// <summary>The song's own id at its source, when it is known; a snapshot keeps only its hash.</summary>
        public string? SourceId { get; init; }
        /// <summary>The library's songs that could be this one, as the review found them.</summary>
        public IReadOnlyList<LibraryTrackRecord> LibraryTracks { get; init; } = [];
    }

    private static Task<T> PerRequest<T>(HttpContext http, string key, Func<Task<T>> load)
    {
        lock (http.Items)
        {
            if (http.Items[key] is not Task<T> task) http.Items[key] = task = load();
            return task;
        }
    }
}

// Where a batch of match summaries spends its time, summed across songs.
internal sealed class ItemMatchTiming
{
    public long Resolve, Snapshots, Review, Policy, Routes;

    public void Add(ref long phase, ref long mark)
    {
        var now = Stopwatch.GetTimestamp();
        Interlocked.Add(ref phase, now - mark);
        mark = now;
    }

    public override string ToString() =>
        $"resolve {Ms(ref Resolve)}, snapshots {Ms(ref Snapshots)}, review {Ms(ref Review)}, policy {Ms(ref Policy)}, routes {Ms(ref Routes)}";

    private static int Ms(ref long ticks) => (int)(Interlocked.Read(ref ticks) * 1000 / Stopwatch.Frequency);
}
