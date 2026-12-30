using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Providers.Spotify;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApi;

// "Wrong song?" for one song: the copies of it in the library and on the listener's services, whether or not the song was
// ever in a synced playlist. A list of songs reads only what is saved.
public sealed partial class ItemMatchReader
{
    // What one read may cost: two searches at most, the second only when the first found nothing like the song, and one
    // look at the song's own page when nothing names it yet.
    private const int ChoiceSearches = 2, SongsPerSearch = 25, ChoicesListed = 20, NamingSources = 3;
    private static readonly TimeSpan SearchTime = TimeSpan.FromSeconds(3), SearchesTime = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan NamingTime = TimeSpan.FromSeconds(5);
    // What a copy that is another recording by its ISRC may count for: worth offering, never as sure as one that isn't.
    private const double OtherRecordingConfidence = .5;
    // Long enough to choose from the list that was shown. Nothing found can also mean that a service was away.
    private static readonly TimeSpan FoundFor = TimeSpan.FromMinutes(5), NothingFoundFor = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The song's match with other copies to choose from. A song only ever listed is named from its source first, so it has
    /// a match to read and to change like any other.
    /// </summary>
    public async Task<ClientItemMatch?> ReadChoicesAsync(HttpContext http, ProtocolExecutionContext execution, string itemId)
    {
        var match = await LoadAsync(http, execution, itemId);
        if (match == null && await NameAsync(execution, await NamingSourcesAsync(execution, itemId)))
            match = await LoadAsync(http, execution, itemId);
        return match == null ? null : Named(await WithChoicesAsync(http, execution, match, search: true));
    }

    // The sources that can say what the song is: its own, or for Allstarr's own id the services it is linked to.
    private async Task<string[]> NamingSourcesAsync(ProtocolExecutionContext execution, string itemId)
    {
        var (external, provider, kind, externalId) = localLibrary.ParseExternalId(itemId);
        if (!external || kind != "song") return [];
        provider = registry.ResolveProviderId(provider!);
        if (provider != "allstarr") return [$"ext-{provider}-song-{externalId}"];
        if (await identities.ResolveRecordingAsync(execution.RequireActor(), itemId, execution.CancellationToken) is not { } recording) return [];
        await using var db = await factory.CreateDbContextAsync(execution.CancellationToken);
        return (await db.ProviderTrackIdentities.AsNoTracking().Where(item => item.CanonicalRecordingId == recording.Id &&
                item.ResourceKind == ProviderResourceKind.Track && item.ProviderId != "allstarr")
            .OrderBy(item => item.Id).Select(item => new { item.ProviderId, item.ExternalId }).Take(NamingSources).ToArrayAsync(execution.CancellationToken))
            .Select(item => $"ext-{item.ProviderId}-song-{item.ExternalId}").ToArray();
    }

    private async Task<bool> NameAsync(ProtocolExecutionContext execution, IReadOnlyList<string> songs)
    {
        if (songs.Count == 0) return false;
        using var limit = Limit(execution, NamingTime, out var bounded);
        try
        {
            foreach (var song in songs)
                if (await providers.NameSongAsync(bounded, song)) return true;
        }
        catch (OperationCanceledException) when (!execution.CancellationToken.IsCancellationRequested) { }
        return false;
    }

    private static CancellationTokenSource Limit(ProtocolExecutionContext execution, TimeSpan time, out ProtocolExecutionContext bounded)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(execution.CancellationToken);
        limit.CancelAfter(time);
        var deadline = DateTimeOffset.UtcNow + time;
        bounded = execution.Detached(deadline < execution.Deadline ? deadline : execution.Deadline, limit.Token);
        return limit;
    }

    private async Task<Match> WithChoicesAsync(HttpContext http, ProtocolExecutionContext execution, Match match, bool search)
    {
        if (TrackSnapshotMetadata.MatchingSource(match.Snapshot, match.SourceIdentity) is not { } source) return match;
        var token = execution.CancellationToken;
        var order = await OrderAsync(http, execution);
        var policy = await PolicyAsync(http, execution);
        var scope = Scope(match.Snapshot);
        var matcher = new TrackMatchDecisionEngine();
        var cleanOnly = policy.Preferences.ExplicitFilter == "CleanOnly";
        // The same rule the choice itself is held to: clean-only needs a copy known to be clean, and a song known to be
        // clean isn't swapped for an explicit one.
        bool Allowed(bool? isExplicit) => cleanOnly ? isExplicit == false : source.IsExplicit != false || isExplicit != true;

        var tracks = match.LibraryTracks.Where(item => item.BackendInstanceId == match.Snapshot.BackendInstanceId)
            .DistinctBy(item => item.BackendItemId, StringComparer.Ordinal).ToArray();
        if (tracks.Length > 0 && (cleanOnly || source.IsExplicit == false))
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var recordings = tracks.Select(item => item.CanonicalRecordingId).OfType<Guid>().Distinct().ToArray();
            var known = await db.CanonicalRecordings.AsNoTracking().Where(item => recordings.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.IsExplicit, token);
            tracks = tracks.Where(item => Allowed(item.CanonicalRecordingId is { } recording ? known.GetValueOrDefault(recording) : null)).ToArray();
        }

        // The song as its own source has it is always a choice, so a wrong library copy can be swapped for it.
        var own = match.SourceId is { } id ? TrackIdentityService.ReadDisplaySong(match.Snapshot.PayloadJson, match.Snapshot.ProviderId, id) : null;
        var songs = (await FoundAsync(execution, match.Snapshot, source, order, policy, scope, matcher, search))
            .Concat(own == null ? [] : [own]).Where(song => Playable(song, order) && policy.IsEnabled(song.ExternalProvider!) && policy.Includes(song) &&
                Allowed(TrackMatchPlayableSearch.ToCandidate(song, scope).IsExplicit)).ToArray();
        // One service's song is one choice, whichever of the listener's sources for that service found it.
        var listed = match.Candidates.Where(item => item.ExternalId != null)
            .Select(item => ServiceCatalog.Key(item.ProviderId!, item.ExternalId!)).ToHashSet(StringComparer.Ordinal);
        songs = songs.Where(song => listed.Add(ServiceCatalog.Key(song.ExternalProvider!, song.ExternalId!))).ToArray();
        var saved = match.Candidates.ToLookup(item => item.LibraryTrackId ?? TrackMatchPlayableSearch.CandidateId(item.ProviderId!, item.ExternalId!));
        tracks = tracks.Where(track => !saved.Contains(track.Id)).ToArray();
        if (songs.Length == 0 && tracks.Length == 0) return match;

        var bySong = songs.ToDictionary(song => TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId!));
        var byTrack = tracks.ToDictionary(track => track.Id);
        var compared = tracks.Select(LocalCopyPreference.ToCandidate)
            .Concat(songs.Select(song => TrackMatchPlayableSearch.ToCandidate(song, scope)))
            .Concat(match.Candidates.Select(item => Saved(item, match, scope)).OfType<LocalTrackMatchCandidate>())
            .DistinctBy(item => item.LibraryTrackId).ToArray();
        var scores = WithOtherRecordings(matcher, source, compared, matcher.ScoreCandidates(source, compared, order), order);
        var ranked = new List<Candidate>();
        // One service has a recording on several albums (the single, a deluxe edition, a compilation), and each plays the
        // same. It is offered once, so the list has room for copies that are different. The song itself is always a choice.
        var offered = match.Candidates.Where(item => item.ProviderId != null)
            .Select(item => (Service: ServiceCatalog.Of(item.ProviderId!), item.Value.Isrc, item.Value.DurationMs))
            .Append((Service: ServiceCatalog.Of(match.Snapshot.ProviderId), source.Isrc, DurationMs: source.DurationMilliseconds)).ToList();
        bool Itself(Song song) => match.SourceId is { } listedId &&
            ServiceCatalog.Same(song.ExternalProvider!, song.ExternalId!, match.Snapshot.ProviderId, listedId);
        bool Repeats(Song song) => !Itself(song) && !string.IsNullOrWhiteSpace(song.Isrc) && offered.Any(item => item.Service == ServiceCatalog.Of(song.ExternalProvider!) &&
            string.Equals(item.Isrc, song.Isrc, StringComparison.OrdinalIgnoreCase) &&
            (item.DurationMs == null || Milliseconds(song) is not { } length || Math.Abs(item.DurationMs.Value - length) <= 2000));
        foreach (var score in scores)
        {
            if (saved[score.LibraryTrackId].FirstOrDefault() is { } kept) ranked.Add(kept);
            else if (ranked.Count >= ChoicesListed || score.Confidence <= 0 || !TrackMatchReviewCandidates.Credible(score)) continue;
            else if (byTrack.TryGetValue(score.LibraryTrackId, out var track))
                ranked.Add(new(Value($"local:{track.Id}", track.Title, track.Artist, track.Album, track.DurationMilliseconds, track.Isrc ?? track.FileIsrc,
                    await libraryProvider.ResolveAsync(http, execution), false, score), track.Id, null, null));
            else if (bySong.TryGetValue(score.LibraryTrackId, out var song) && !Repeats(song))
            {
                offered.Add((ServiceCatalog.Of(song.ExternalProvider!), song.Isrc, Milliseconds(song)));
                // Under the id a saved copy has, so an app sees one service and the same candidate once it is picked.
                var service = registry.ResolveProviderId(song.ExternalProvider!);
                ranked.Add(new(Value($"{service}:{song.ExternalId}", song.Title, song.Artist, song.Album, Milliseconds(song), song.Isrc,
                    await ServiceAsync(http, service, token), true, score), null, service, song.ExternalId));
            }
        }
        // The matcher already puts a library copy that is the song before every service's.
        var all = ranked.Concat(match.Candidates).DistinctBy(item => item.Value.CandidateId).ToArray();
        return match with { Value = match.Value with { Candidates = all.Select(item => item.Value).ToArray() }, Candidates = all };
    }

    // The matcher never takes a copy whose ISRC names another recording. A person may be after exactly that one, a remaster
    // or the album's version, so those that are the song by title, artist and length come after the copies it does take.
    private static IEnumerable<TrackMatchCandidateScore> WithOtherRecordings(TrackMatchDecisionEngine matcher, ExternalTrackMatchSnapshot source,
        IReadOnlyList<LocalTrackMatchCandidate> compared, IReadOnlyList<TrackMatchCandidateScore> scores, IReadOnlyList<string> order)
    {
        var others = scores.Where(score => score.Confidence <= 0 && score.Reasons.Any(reason => reason is "isrc_conflict" or "musicbrainz_recording_isrc_conflict"))
            .Select(score => score.LibraryTrackId).ToHashSet();
        if (others.Count == 0) return scores;
        var unnumbered = matcher.ScoreCandidates(source with { Isrc = null, MusicBrainzRecordingId = null, MusicBrainzRecordingIsrcs = null },
            compared.Where(item => others.Contains(item.LibraryTrackId)).Select(item => item with { Isrc = null, FileIsrc = null, MusicBrainzRecordingId = null }).ToArray(), order);
        return scores.Where(score => !others.Contains(score.LibraryTrackId)).Concat(unnumbered.Select(score => score with
        {
            Confidence = Math.Min(score.Confidence, OtherRecordingConfidence),
            Reasons = [.. score.Reasons, "isrc_conflict"]
        }));
    }

    private async Task<IReadOnlyList<Song>> FoundAsync(ProtocolExecutionContext execution, ExternalMetadataSnapshotRecord snapshot,
        ExternalTrackMatchSnapshot source, IReadOnlyList<string> order, EffectiveProviderPolicySnapshot policy, TrackMatchScope scope,
        TrackMatchDecisionEngine matcher, bool search)
    {
        if (order.Count == 0) return [];
        var key = CacheKeyBuilder.BuildMatchChoicesKey(snapshot.OwnerUserId, snapshot.ProviderId, snapshot.ExternalIdHash, snapshot.PayloadSha256,
            policy.Preferences.ExplicitFilter, string.Join(',', order));
        if (cache?.IsEnabled == true && await cache.GetAsync<List<Song>>(key) is { } kept) return kept;
        if (!search) return [];
        var found = new List<Song>();
        using var limit = Limit(execution, SearchesTime, out var bounded);
        foreach (var query in TrackMatchPlayableSearch.SearchQueries(source).Take(ChoiceSearches))
        {
            try
            {
                found.AddRange((await providers.SearchPlayableSongsWithinAsync(bounded, query.Length > 500 ? query[..500] : query, SongsPerSearch, SearchTime) ?? [])
                    .Where(song => Playable(song, order)));
            }
            // A service that is away leaves its copies out; what is saved and what the library has is still offered.
            catch (Exception error) when (!execution.CancellationToken.IsCancellationRequested && error is not OutOfMemoryException) { break; }
            if (limit.IsCancellationRequested || matcher.ScoreCandidates(source, found.Select(song => TrackMatchPlayableSearch.ToCandidate(song, scope)).ToArray(), order)
                .Any(score => score.Confidence > 0 && TrackMatchReviewCandidates.Credible(score))) break;
        }
        execution.CancellationToken.ThrowIfCancellationRequested();
        found = found.DistinctBy(song => TrackMatchPlayableSearch.CandidateId(song.ExternalProvider!, song.ExternalId!)).ToList();
        if (cache?.IsEnabled == true) await cache.SetAsync(key, found, found.Count == 0 ? NothingFoundFor : FoundFor);
        return found;
    }

    private static bool Playable(Song song, IReadOnlyList<string> order) => !string.IsNullOrWhiteSpace(song.ExternalId) &&
        !string.IsNullOrWhiteSpace(song.ExternalProvider) && !string.IsNullOrWhiteSpace(song.Title) && !string.IsNullOrWhiteSpace(song.Artist) &&
        order.Any(provider => ExternalTrackPlaybackPolicy.Normalize(provider) == ExternalTrackPlaybackPolicy.Normalize(song.ExternalProvider));

    // A candidate a saved decision lists, so it takes its place among the found ones.
    private static LocalTrackMatchCandidate? Saved(Candidate item, Match match, TrackMatchScope scope)
    {
        if (item.LibraryTrackId is { } id)
            return match.LibraryTracks.FirstOrDefault(track => track.Id == id) is { } track ? LocalCopyPreference.ToCandidate(track) : null;
        return string.IsNullOrWhiteSpace(item.Value.Title) || string.IsNullOrWhiteSpace(item.Value.Artist) ? null :
            new(TrackMatchPlayableSearch.CandidateId(item.ProviderId!, item.ExternalId!), scope.UserId, scope.BackendInstanceId, null, item.ExternalId!, null,
                item.Value.Title, item.Value.Artist, item.Value.Album, null, item.Value.DurationMs, item.Value.Isrc, null, null,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [item.ProviderId!] = item.ExternalId! }, IsLocal: false,
                ExternalProvider: item.ProviderId);
    }

    private static ClientMatchCandidate Value(string key, string title, string artist, string? album, long? milliseconds, string? isrc,
        ItemDetailsProvider provider, bool external, TrackMatchCandidateScore score) => new(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))), title, artist, album, milliseconds,
            string.IsNullOrWhiteSpace(isrc) ? null : isrc, provider, external, Finite(score.Confidence), score.Reasons);

    private async Task<ItemDetailsProvider> ServiceAsync(HttpContext http, string providerId, CancellationToken token)
    {
        registry.TryGet(providerId, out var descriptor);
        var name = descriptor?.DisplayName ?? providerId;
        return (await ProviderArtworkResolver.ResolveIconsAsync(http.RequestServices, [providerId], token)).GetValueOrDefault(providerId)?.Provider(providerId, name)
            ?? new(providerId, name, null);
    }

    private static long? Milliseconds(Song song) =>
        song.PreciseDuration is { } precise ? (long)precise.TotalMilliseconds : song.Duration * 1000L;

    private static TrackMatchScope Scope(ExternalMetadataSnapshotRecord snapshot) =>
        new(snapshot.OwnerUserId, snapshot.BackendInstanceId, null, 1, snapshot.SnapshotVersion, new HashSet<string>());

    private async Task<Song?> ReadStoredCopyAsync(AllstarrDbContext db, ProtocolExecutionContext execution, ExternalMetadataSnapshotRecord source,
        string providerId, string externalId, CancellationToken token)
    {
        var stored = await StoredCopies(db, execution, source, [.. new[] { providerId, registry.ResolveProviderId(providerId) }.Distinct(StringComparer.Ordinal)], externalId)
            .Select(item => item.PayloadJson).FirstOrDefaultAsync(token);
        return stored == null ? null : TrackIdentityService.ReadDisplaySong(stored, providerId, externalId);
    }

    private static ClientMatchCandidate AsCopy(ClientMatchCandidate candidate, Song copy, ExternalMetadataSnapshotRecord snapshot,
        ProviderTrackIdentityRecord? identity)
    {
        if (string.IsNullOrWhiteSpace(copy.Title) || string.IsNullOrWhiteSpace(copy.Artist)) return candidate;
        var score = TrackSnapshotMetadata.MatchingSource(snapshot, identity) is { } source
            ? new TrackMatchDecisionEngine().ScoreCandidates(source, [TrackMatchPlayableSearch.ToCandidate(copy, Scope(snapshot))]).FirstOrDefault() : null;
        return candidate with
        {
            Title = copy.Title,
            Artist = copy.Artist,
            Album = copy.Album,
            DurationMs = Milliseconds(copy),
            Confidence = Finite(score?.Confidence) ?? candidate.Confidence,
            Reasons = score?.Reasons ?? candidate.Reasons
        };
    }

    // The songs among these that someone answered "Wrong song?" for.
    private static async Task<HashSet<(string, string)>> AnsweredSourcesAsync(AllstarrDbContext db, Guid user,
        IReadOnlyCollection<ExternalMetadataSnapshotRecord> snapshots, CancellationToken token) =>
        (await ManualTrackOverrides.LoadAsync(db, user, snapshots, token))
            .Select(item => (item.SourceProviderId, item.SourceExternalIdHash)).ToHashSet();

    // The order and policy are the same for every song a request reads, so they are read once per request.
    private Task<IReadOnlyList<string>> OrderAsync(HttpContext http, ProtocolExecutionContext execution) =>
        PerRequest(http, ProviderOrderKey, () => providers.GetPlayableProviderOrderAsync(execution.RequireActor(), execution.CancellationToken));

    // The request already resolved this listener's policy; only another listener's is read again.
    private Task<EffectiveProviderPolicySnapshot> PolicyAsync(HttpContext http, ProtocolExecutionContext execution)
    {
        var user = Actor(execution).UserId;
        return PerRequest(http, "match-policy", () => execution.Policy is { } known && known.UserId == user
            ? Task.FromResult(known) : policies.ResolveForUserAsync(user, execution.CancellationToken));
    }
}
