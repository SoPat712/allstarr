using System.Globalization;
using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.Favorites;
using allstarr.Core.Intelligence;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

public sealed partial class PersonalMixService
{
    private sealed record HistoryRouteCheck(Song? Song);

    private sealed class GenerationInputs
    {
        internal int Reads, Failures, Offered, InboxEntries;
        internal MixGenerationDiagnostics Diagnostics = new();
        internal string Stage = "initial";
        internal HashSet<string> EligibleReleases = [];
        internal string Kind = "on-repeat";
        internal HashSet<string>? ReadKinds;
        internal bool ReusePicks;
        internal string? TagChartStatus;
        internal IReadOnlyList<string> SeedArtists = [];
        internal HashSet<string> Filled = [];
        internal HashSet<string> FreshSongs = [];
        internal Dictionary<string, HashSet<string>> HistoryReferences = [];
        internal HashSet<string> ReleaseArtists = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string[]> CachedTags = [];
        internal Dictionary<string, int> RecipeReads = [];
        // Finding your own top songs at a service is shared groundwork, so it has its own allowance. Charged to whichever
        // mix came first, a long history used that mix's whole allowance before it could look for anything new.
        internal const string HistoryLookups = "history-lookups", InboxLookups = "release-inbox", PlaybackChecks = "playback-checks", InboxPlaybackChecks = "release-playback-checks";
        internal int InboxLimit;
        internal int SharedReads => Reads - RecipeReads.GetValueOrDefault(InboxLookups) - RecipeReads.GetValueOrDefault(InboxPlaybackChecks);
        internal bool CanRead => (Kind == HistoryLookups ? ReadKinds is not { Count: 0 } : Kind == PlaybackChecks ? Playable.Length > 0
            : ReadKinds == null || ReadKinds.Contains(Kind == InboxLookups || Kind == InboxPlaybackChecks ? "release-radar" : Kind)) &&
            (Kind == InboxLookups || Kind == InboxPlaybackChecks || SharedReads < MixRecipes.GenerationReads) && RecipeReads.GetValueOrDefault(Kind) < (Kind switch
            {
                HistoryLookups => MixRecipes.HistoryLookupReads,
                InboxLookups => InboxLimit,
                InboxPlaybackChecks => InboxLimit * 2,
                PlaybackChecks => MixRecipes.PlaybackCheckReads,
                _ => MixRecipes.RecipeReads
            });
        internal string[] Playable = [];
        internal string? TimeZoneId;
        internal string Day = "";
        internal int Week;
        internal bool KeepToday;
        internal int ReadsLeft => CanRead ? Math.Min(MixRecipes.RecipeReads - RecipeReads.GetValueOrDefault(Kind), MixRecipes.GenerationReads - SharedReads) : 0;
        internal IReadOnlyDictionary<string, bool> SeasonalMarks = new Dictionary<string, bool>();
        internal bool InSeason;
        internal Dictionary<string, TogetherPartner> Partners = [];
        internal Dictionary<string, string> PartnerNames = [];
        // Library songs the other listener of a shared mix plays, read through this listener's own library access.
        internal HashSet<Guid> HouseholdTracks = [];
        internal Dictionary<string, int> Excluded = [];
        internal Dictionary<string, DateTimeOffset> ReleaseDates = [];
        internal Dictionary<string, HashSet<string>> ChartTags = [];
        internal Dictionary<string, (string? Seed, string? Tag, string Source, string? Release)> Evidence = [];
        internal void Exclude(string name, string? songId = null)
        {
            Excluded[name] = Excluded.GetValueOrDefault(name) + 1;
            Diagnostics.Count(Stage + ".excluded." + name);
            if (Diagnostics.CurrentEntry is { } current) current.Count(name);
            else if (Stage is "final" or "revalidate" && songId != null && Evidence.TryGetValue(songId, out var evidence))
                foreach (var entry in Diagnostics.Inbox.Where(entry => evidence.Release != null && entry.Keys.Contains(evidence.Release)))
                    entry.Count(Stage + "." + name);
        }
        internal void Failure(string provider, string kind)
        {
            Failures++;
            Diagnostics.Failure(provider, kind);
            Diagnostics.CurrentEntry?.Count("Provider " + kind);
        }
        internal async Task<T?> ReadAsync<T>(ProtocolExecutionContext context, Func<ProtocolExecutionContext, Task<T>> read,
            CancellationToken token, string provider = "unknown") where T : class?
        {
            if (!CanRead) { Diagnostics.Count(Kind + ".allowance exhausted"); return default; }
            using var phase = Diagnostics.Phase("provider");
            Diagnostics.Count(Kind + ".reads");
            Reads++;
            Diagnostics.Reads++;
            RecipeReads[Kind] = RecipeReads.GetValueOrDefault(Kind) + 1;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var bounded = new ProtocolExecutionContext(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
                context.Principal, context.CorrelationId, DateTimeOffset.UtcNow.AddSeconds(5), timeout.Token, context.Client)
            { Policy = context.Policy, IsReadOnly = false };
            try
            {
                var result = await read(bounded).WaitAsync(timeout.Token);
                if (result is ProviderOutcome<IReadOnlyList<Song>> { IsSuccess: false } outcome) Failure(provider, outcome.Error!.Kind.ToString());
                if (result == null) Diagnostics.Count(Kind + ".empty response");
                return result;
            }
            catch (Exception error) when (!token.IsCancellationRequested) { Failure(provider, MixGenerationDiagnostics.ErrorKind(error)); return default; }
        }
    }

    private async Task<(IReadOnlyList<MixCandidate> Candidates, string? SeedName)> CandidatesAsync(AllstarrDbContext db, UserRecord user,
        ListeningEventRecord[] events, CancellationToken token, MixStartRequest? start = null, GenerationInputs? inputs = null, IReadOnlyList<MixFillSong>? saved = null,
        SeedMixDiagnostics? diagnostics = null)
    {
        ProtocolExecutionContext context;
        BackendLibraryAccess access;
        using (diagnostics?.Phase("access"))
        {
            context = await ContextAsync(user, token);
            access = await libraryAccess.ResolveAsync(context, token);
        }
        if (start != null) return await StartCandidatesAsync(db, context, access, user, events, start, token, diagnostics);
        var known = events.Select(item => item.LibraryTrackId).OfType<Guid>().Distinct().ToArray();
        var historyRecordings = events.Select(play => play.CanonicalRecordingId).OfType<Guid>().ToHashSet();
        var query = LibraryTrackAccess.Query(db, context, access);
        var library = await query.OrderByDescending(item => known.Contains(item.Id) ||
                item.CanonicalRecordingId != null && historyRecordings.Contains(item.CanonicalRecordingId.Value))
            .ThenBy(item => item.BackendItemId).Take(600).ToArrayAsync(token);
        var rows = new List<(Song Song, string Source, DateTimeOffset? Release)>();
        var hearts = (await new FavoriteViewReader(factory).ReadAsync(context, token)).Where(item => item.Display.Kind == "song").Take(300).ToArray();
        rows.AddRange(hearts.Select(item =>
        {
            var song = item.Song();
            song.Genres = item.Display.Genres.ToList();
            return (song, "heart", (DateTimeOffset?)null);
        }));
        rows.AddRange(library.Select(track => (LibrarySong(track), "library", (DateTimeOffset?)null)));
        inputs ??= new();
        if (inputs.HouseholdTracks.Count > 0)
        {
            var shared = inputs.HouseholdTracks.Except(library.Select(track => track.Id)).ToArray();
            rows.AddRange((await query.Where(item => shared.Contains(item.Id)).OrderBy(item => item.BackendItemId).Take(300).ToArrayAsync(token))
                .Select(track => (LibrarySong(track), "household", (DateTimeOffset?)null)));
        }
        inputs.Diagnostics.Count("library", library.Length);
        inputs.Diagnostics.Count("hearts", hearts.Length);
        inputs.Diagnostics.Count("saved", (saved ?? []).Count);
        var historyReferences = events.Select(play => play.TrackReference).ToHashSet();
        rows.AddRange((saved ?? []).Where(row => row.Filled || row.Source != "history" || historyReferences.Contains(row.Song.Id) ||
            row.Song.CanonicalRecordingId is { } id && historyRecordings.Contains(id)).Select(row => (row.Song, row.Source, row.Release)));
        var recent = RecentHistory(events);
        inputs.Playable = (await providers.GetPlayableProviderOrderAsync(context.Actor!, token) ?? []).Where(provider => context.Policy?.IsAutomatic(provider) != false).ToArray();
        var identities = await db.ProviderTrackIdentities.AsNoTracking().Where(item => historyRecordings.Contains(item.CanonicalRecordingId) &&
            item.ResourceKind == ProviderResourceKind.Track &&
            db.CanonicalRecordings.Any(recording => recording.Id == item.CanonicalRecordingId && recording.MergedIntoId == null) &&
            (item.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == user.Id || account.OwnerUserId == null)))).ToArrayAsync(token);
        var routes = identities.Where(CatalogIdentityPolicy.IsPlaybackEligible).Where(item => inputs.Playable.Contains(item.ProviderId))
            .GroupBy(item => item.CanonicalRecordingId).ToDictionary(group => group.Key,
                group => CatalogIdentityPolicy.OrderForPlayback(group).OrderBy(item => Array.IndexOf(inputs.Playable, item.ProviderId)).ToArray());
        var lookup = new HistoryLookup(context, inputs, routes, new(user.Id, user.BackendInstanceId, null, 2, 1, access.LibraryIds.ToHashSet()),
            new TrackMatchDecisionEngine().WithLocalPriorityWindow(context.Policy?.LocalPreferenceWindow ?? .07,
                context.Policy?.Preferences.ExplicitFilter == "CleanOnly" ? ProviderExplicitContentPolicy.CleanOnly : ProviderExplicitContentPolicy.Allow), token);
        var recipeKind = inputs.Kind;
        inputs.Kind = GenerationInputs.HistoryLookups;
        var unresolvedRoutes = await AddHistorySongsAsync(lookup, events, recent, rows);
        inputs.Kind = recipeKind;
        var unavailableRoutes = new List<Song>();
        var ranked = (await RankCandidatesAsync(rows, context, user, events, hearts, token, inputs, unavailableRoutes: unavailableRoutes)).ToList();
        inputs.Kind = GenerationInputs.HistoryLookups;
        var resolved = new List<(Song Song, string Source, DateTimeOffset? Release)>();
        foreach (var (play, original) in unresolvedRoutes)
        {
            if (!unavailableRoutes.Contains(original)) continue;
            var song = await FindHistorySongAsync(lookup, play);
            if (song == null) { inputs.Diagnostics.Count("history.unresolved playback"); continue; }
            song.CanonicalRecordingId ??= play.CanonicalRecordingId;
            resolved.Add((song, "history", null));
        }
        if (resolved.Count > 0) ranked.AddRange(await RankCandidatesAsync(resolved, context, user, events, hearts, token, inputs));
        inputs.Kind = recipeKind;
        return (ranked, null);
    }

    private sealed record HistoryLookup(ProtocolExecutionContext Context, GenerationInputs Inputs,
        Dictionary<Guid, ProviderTrackIdentityRecord[]> Routes, TrackMatchScope Scope, TrackMatchDecisionEngine Matcher, CancellationToken Token);

    // Adds the played songs the mixes choose from that have no row yet; answers with those whose service can't play them.
    private async Task<List<(ListeningEventRecord Play, Song Song)>> AddHistorySongsAsync(HistoryLookup lookup, ListeningEventRecord[] events,
        HashSet<Guid> recent, List<(Song Song, string Source, DateTimeOffset? Release)> rows)
    {
        var (context, inputs, token) = (lookup.Context, lookup.Inputs, lookup.Token);
        var unresolvedRoutes = new List<(ListeningEventRecord Play, Song Song)>();
        var history = events.Where(item => item.State == ListeningEventState.Completed)
            .GroupBy(item => item.CanonicalRecordingId?.ToString("D") ?? item.TrackReference).ToArray();
        var rotation = history.OrderByDescending(group => group.Count(play => recent.Contains(play.Id)))
            .ThenByDescending(group => group.Count(play => play.ListenedAt >= clock.UtcNow.AddDays(-MixRecipes.RotationDays)))
            .ThenByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).Take(PersonalMixRules.TopSongs);
        var lost = history.Where(group => group.Count() >= MixRecipes.LostPlays &&
                group.Max(play => play.ListenedAt ?? play.UpdatedAt) <= clock.UtcNow.AddMonths(-MixRecipes.LostMonths))
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).Take(PersonalMixRules.TopSongs);
        var metadataProviders = providers.GetProviderOrder(allstarr.Core.Capabilities.ProviderCapabilityKind.Metadata) ?? [];
        foreach (var group in rotation.Concat(lost).Concat(TimeHistory(history, inputs.TimeZoneId)).DistinctBy(group => group.Key))
        {
            var play = group.OrderByDescending(item => item.ListenedAt).First();
            var existing = rows.Where(item => item.Song.Id == play.TrackReference || play.CanonicalRecordingId != null &&
                item.Song.CanonicalRecordingId == play.CanonicalRecordingId).Select(item => item.Song).ToArray();
            if (existing.Length > 0)
            {
                inputs.Diagnostics.Count("history.existing row");
                var imported = existing.Any(song => song.IsLocal) ? null : await ResolvedHistorySongAsync(lookup, group);
                if (imported is { Song: null })
                {
                    inputs.Diagnostics.Count("history.unavailable resolved route");
                    rows.RemoveAll(row => existing.Contains(row.Song));
                    continue;
                }
                if (imported?.Song is { } resolvedSong && !existing.Any(song => song.Id == resolvedSong.Id)) rows.Add((resolvedSong, "history", null));
                if (group.Any(item => item.CanonicalRecordingId != null && item.SourceKind is "import" or "listenbrainz-api") &&
                    (imported != null || existing.Any(song => song.IsLocal || inputs.Playable.Contains(song.ExternalProvider))))
                    inputs.Diagnostics.Count("history.resolved from history import");
                if (imported != null) continue;
                unresolvedRoutes.AddRange(existing.Where(song => !song.IsLocal && !inputs.Playable.Contains(song.ExternalProvider)).Select(song => (play, song)));
                continue;
            }
            inputs.Diagnostics.Count("history.lookup");
            var parsed = LocalLibraryService.ParseExternalResource(play.TrackReference);
            var resolvedHistory = await ResolvedHistorySongAsync(lookup, group);
            if (resolvedHistory is { Song: null }) { inputs.Diagnostics.Count("history.unavailable resolved route"); continue; }
            Song? song = resolvedHistory?.Song;
            if (song == null && play.CanonicalRecordingId is { } recording)
                song = await providers.GetStoredSongAsync(context, "allstarr", recording.ToString("D"));
            if (song == null && parsed.isExternal && parsed.type == "song")
            {
                song = await providers.GetStoredSongAsync(context, parsed.provider!, parsed.externalId!);
                if (song == null && (inputs.Playable.Contains(parsed.provider) || metadataProviders.Contains(parsed.provider)))
                {
                    song = await inputs.ReadAsync(context, c => providers.GetSongAsync(c, parsed.provider!, parsed.externalId!), token, parsed.provider!);
                    if (song != null) inputs.FreshSongs.Add(song.Id);
                }
            }
            if (song != null) inputs.Diagnostics.Count("history.stored or original route");
            if (song != null && group.Any(item => item.CanonicalRecordingId != null && item.SourceKind is "import" or "listenbrainz-api") &&
                (song.IsLocal || inputs.Playable.Contains(song.ExternalProvider))) inputs.Diagnostics.Count("history.resolved from history import");
            if (song == null) song = await FindHistorySongAsync(lookup, play);
            else if (!song.IsLocal && !inputs.Playable.Contains(song.ExternalProvider)) unresolvedRoutes.Add((play, song));
            if (song != null) { song.CanonicalRecordingId ??= play.CanonicalRecordingId; rows.Add((song, "history", null)); }
            else inputs.Diagnostics.Count("history.unresolved");
        }
        return unresolvedRoutes;
    }

    // The song at the source it was played from or was matched to; null without such a source, an empty check when none has it any more.
    private async Task<HistoryRouteCheck?> ResolvedHistorySongAsync(HistoryLookup lookup, IGrouping<string, ListeningEventRecord> group)
    {
        var plays = group.Where(play => play.CanonicalRecordingId != null).OrderByDescending(play => play.ListenedAt).ToArray();
        var attempted = new HashSet<string>();
        foreach (var play in plays.DistinctBy(play => play.TrackReference))
        {
            var parsed = LocalLibraryService.ParseExternalResource(play.TrackReference);
            if (parsed.isExternal && parsed.type == "song" && lookup.Inputs.Playable.Contains(parsed.provider))
            {
                attempted.Add(play.TrackReference);
                if (await PlayableRouteAsync(lookup, play, parsed.provider!, parsed.externalId!) is { } song) return new(song);
            }
        }
        var latest = plays.FirstOrDefault();
        foreach (var identity in latest?.CanonicalRecordingId is { } recording ? lookup.Routes.GetValueOrDefault(recording) ?? [] : [])
        {
            if (!attempted.Add($"ext-{identity.ProviderId}-song-{identity.ExternalId}")) continue;
            if (await PlayableRouteAsync(lookup, latest!, identity.ProviderId, identity.ExternalId) is { } song) return new(song);
        }
        return attempted.Count > 0 ? new((Song?)null) : null;
    }

    private async Task<Song?> PlayableRouteAsync(HistoryLookup lookup, ListeningEventRecord play, string provider, string id)
    {
        var (context, inputs, token) = (lookup.Context, lookup.Inputs, lookup.Token);
        var stored = await providers.GetStoredSongAsync(context, provider, id);
        if (stored == null)
        {
            var kind = inputs.Kind;
            inputs.Kind = GenerationInputs.PlaybackChecks;
            HistoryRouteCheck? check;
            try
            {
                check = await inputs.ReadAsync(context, async c =>
                {
                    try { return new HistoryRouteCheck(await providers.GetSongAsync(c, provider, id)); }
                    catch (FileNotFoundException) { return new((Song?)null); }
                    catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                    { return new((Song?)null); }
                }, token, provider);
            }
            finally { inputs.Kind = kind; }
            if (check is { Song: null }) return null;
            stored = check?.Song;
            if (stored != null) inputs.FreshSongs.Add($"ext-{provider}-song-{id}");
        }
        // The saved reference is the selected playback route; cached canonical metadata can prefer a different source.
        var song = stored?.WithTasteReason(stored.TasteReason) ?? new Song
        {
            Title = MusicLyrics.StripPresentationLabels(play.Title),
            Artist = MusicLyrics.StripPresentationLabels(play.Artist),
            Album = MusicLyrics.StripPresentationLabels(play.Album),
            AlbumArtist = play.AlbumArtist,
            Duration = (int?)(play.DurationMilliseconds / 1000),
            Isrc = play.Isrc
        };
        song.Id = $"ext-{provider}-song-{id}";
        song.IsLocal = false;
        song.ExternalProvider = provider;
        song.ExternalId = id;
        song.CanonicalRecordingId = play.CanonicalRecordingId;
        return song;
    }

    // Searches the listener's services for a play that has only its title and artist.
    private async Task<Song?> FindHistorySongAsync(HistoryLookup lookup, ListeningEventRecord play)
    {
        var (context, inputs, token) = (lookup.Context, lookup.Inputs, lookup.Token);
        if (play.LibraryTrackId != null || string.IsNullOrWhiteSpace(play.Title) || string.IsNullOrWhiteSpace(play.Artist)) return null;
        var seed = new ExternalTrackMatchSnapshot(play.Id.ToString("D"), "history", play.TrackReference,
            MusicLyrics.StripPresentationLabels(play.Title), MusicLyrics.StripPresentationLabels(play.Artist),
            MusicLyrics.StripPresentationLabels(play.Album), play.AlbumArtist, play.DurationMilliseconds, play.Isrc,
            play.RecordingMusicBrainzId, FuzzyMatcher.HasCleanRecordingLabel(play.Title) ? false : null);
        static bool Accepted(TrackMatchDecision decision) => decision.State == TrackMatchReviewState.Accepted && !decision.RequiresReview;
        foreach (var provider in inputs.Playable)
        {
            var found = await inputs.ReadAsync(context, c => providers.SearchAutomaticProviderSongsAsync(c, provider, seed.Title + " " + seed.Artist, 3), token, provider);
            if (found?.IsSuccess == true)
            {
                var matches = found.RequireValue();
                inputs.Diagnostics.Count("history.search results", matches.Count);
                var candidates = matches.Where(song => !song.IsLocal && !string.IsNullOrWhiteSpace(song.ExternalProvider) &&
                        !string.IsNullOrWhiteSpace(song.ExternalId)).DistinctBy(song => (song.ExternalProvider, song.ExternalId))
                    .Select(song => TrackMatchPlayableSearch.ToCandidate(song, lookup.Scope)).ToArray();
                var matching = candidates.Where(candidate => Accepted(lookup.Matcher.Decide(lookup.Scope, seed, [candidate], providerPriority: inputs.Playable))).ToArray();
                var matchingIds = matching.Select(candidate => candidate.LibraryTrackId).ToHashSet();
                var decision = lookup.Matcher.Decide(lookup.Scope, seed, candidates, providerPriority: inputs.Playable);
                var selected = Accepted(decision) ? candidates.FirstOrDefault(candidate => candidate.LibraryTrackId == decision.SelectedLibraryTrackId) : null;
                var song = selected == null ? null : matches.First(candidate => candidate.ExternalProvider == selected.ExternalProvider && candidate.ExternalId == selected.BackendItemId);
                inputs.Diagnostics.Count("history.metadata mismatch", matches.Count(candidate => string.IsNullOrWhiteSpace(candidate.ExternalProvider) ||
                    string.IsNullOrWhiteSpace(candidate.ExternalId) || !matchingIds.Contains(TrackMatchPlayableSearch.CandidateId(candidate.ExternalProvider, candidate.ExternalId))));
                if (song != null)
                {
                    inputs.Diagnostics.Count("history.metadata matched");
                    if (!inputs.HistoryReferences.TryGetValue(song.Id, out var references)) inputs.HistoryReferences[song.Id] = references = [];
                    references.Add(play.TrackReference);
                    inputs.FreshSongs.Add(song.Id);
                    return song;
                }
                if (matching.Length > 0) inputs.Diagnostics.Count("history.metadata needs review");
            }
        }
        return null;
    }

    internal sealed class RecordingIndex
    {
        private readonly Dictionary<string, List<(Song Song, int Position)>> buckets = [];
        private int count;
        private static IEnumerable<string> Keys(Song song)
        {
            yield return "id:" + song.Id;
            if (song.CanonicalRecordingId is { } id && id != Guid.Empty) yield return "recording:" + id;
            var isrc = song.Isrc?.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
            if (isrc?.Length == 12) yield return "isrc:" + isrc;
            yield return "title:" + FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(song.Title));
        }
        internal void Add(Song song)
        {
            foreach (var key in Keys(song))
            {
                if (!buckets.TryGetValue(key, out var bucket)) buckets[key] = bucket = [];
                bucket.Add((song, count));
            }
            count++;
        }
        internal Song? Find(Song song) => Keys(song).SelectMany(key => buckets.GetValueOrDefault(key) ?? [])
            .DistinctBy(row => row.Position).OrderBy(row => row.Position)
            .FirstOrDefault(row => MusicMixService.SameRadioRecording(song, row.Song)).Song;
    }

    private async Task<IReadOnlyList<MixCandidate>> RankCandidatesAsync(List<(Song Song, string Source, DateTimeOffset? Release)> rows,
        ProtocolExecutionContext context, UserRecord user, ListeningEventRecord[] events, FavoriteViewItem[] hearts, CancellationToken token, GenerationInputs? inputs = null, bool recount = false,
        SeedMixDiagnostics? diagnostics = null, bool deferPlayback = false, ICollection<Song>? unavailableRoutes = null)
    {
        using var phase = diagnostics?.Phase("rank");
        if (inputs != null && !recount) inputs.Offered += rows.Count;
        inputs?.Diagnostics.Count(inputs.Stage + ".offered", rows.Count);
        var unique = new List<(Song Song, string Source, DateTimeOffset? Release)>();
        var recordings = new RecordingIndex();
        foreach (var row in rows.OrderByDescending(item => item.Release).ThenByDescending(item => item.Song.IsLocal).ThenBy(item => item.Song.Id, StringComparer.Ordinal))
            if (inputs != null) unique.Add(row);
            else if (unique.Count < 1000 && recordings.Find(row.Song) == null) { unique.Add(row); recordings.Add(row.Song); }
        var songs = unique.ToArray();
        foreach (var row in songs) diagnostics?.Count(row.Source, "unique");
        IReadOnlyDictionary<Guid, SharedSongTags> profiles;
        using (diagnostics?.Phase("rank-tags"))
            profiles = await tags.GetTags(songs.Select(item => item.Song.CanonicalRecordingId).OfType<Guid>().Distinct().ToArray(), token);
        (IReadOnlyDictionary<Song, TasteScore> scores, IReadOnlyList<TasteNudge> nudges) ranking;
        using (diagnostics?.Phase("rank-taste"))
            ranking = await taste.ScoreManyAsync(user.Id, songs.Select(item => item.Song).ToArray(), profiles, token, deferPlayback ? events : null);
        var (scores, nudges) = ranking;
        using var rules = diagnostics?.Phase("rank-rules");
        var listening = MixHistory.PlaysBySong(events);
        var recentIds = RecentHistory(events);
        var result = new List<MixCandidate>();
        var failed = false;
        foreach (var row in songs)
        {
            var score = scores[row.Song];
            if (string.IsNullOrWhiteSpace(row.Song.Id) || string.IsNullOrWhiteSpace(row.Song.Title) || string.IsNullOrWhiteSpace(row.Song.Artist))
            { inputs?.Exclude("Missing song details", row.Song.Id); continue; }
            diagnostics?.Count(row.Source, "details");
            inputs?.Diagnostics.Count(inputs.Stage + ".details");
            if (context.Policy?.Includes(row.Song) == false) { inputs?.Exclude("Listening policy", row.Song.Id); continue; }
            diagnostics?.Count(row.Source, "policy");
            inputs?.Diagnostics.Count(inputs.Stage + ".policy");
            if (score.Blocked) { inputs?.Exclude("Never", row.Song.Id); continue; }
            diagnostics?.Count(row.Source, "never");
            inputs?.Diagnostics.Count(inputs.Stage + ".never");
            if (inputs != null && (recordings.Find(row.Song) != null || result.Count >= 1000))
            {
                inputs.Exclude(result.Count >= 1000 ? "Candidate limit" : "Duplicate recordings", row.Song.Id);
                continue;
            }
            inputs?.Diagnostics.Count(inputs.Stage + ".unique");
            try
            {
                using var playback = !deferPlayback ? diagnostics?.Phase("playback") : null;
                var playable = deferPlayback || row.Song.IsLocal || (inputs != null ? recount || inputs.Playable.Contains(row.Song.ExternalProvider)
                    : await providers.CanPlaySongAsync(context, row.Song));
                if (!playable && inputs != null)
                {
                    var kind = inputs.Kind;
                    inputs.Kind = kind == GenerationInputs.InboxLookups ? GenerationInputs.InboxPlaybackChecks : GenerationInputs.PlaybackChecks;
                    try { playable = await inputs.ReadAsync(context, async c => await providers.CanPlaySongAsync(c, row.Song) ? row.Song : null, token, row.Song.ExternalProvider ?? "unknown") != null; }
                    finally { inputs.Kind = kind; }
                }
                if (!playable) { inputs?.Exclude("No playable route", row.Song.Id); unavailableRoutes?.Add(row.Song); continue; }
            }
            catch (Exception) when (!token.IsCancellationRequested) { failed = true; inputs?.Exclude("No playable route", row.Song.Id); unavailableRoutes?.Add(row.Song); continue; }
            if (!deferPlayback || row.Song.IsLocal) diagnostics?.Count(row.Source, "playable");
            inputs?.Diagnostics.Count(inputs.Stage + ".playable");
            var matched = PersonalMixRules.IdentityKeys(row.Song).Concat(inputs?.HistoryReferences.GetValueOrDefault(row.Song.Id) ?? [])
                .SelectMany(key => listening[key]).SelectMany(plays => plays)
                .DistinctBy(play => play.Id).ToArray();
            var played = matched.Where(play => play.State == ListeningEventState.Completed).ToArray();
            var skipped = matched.Count(play => play.State == ListeningEventState.Skipped && play.UpdatedAt >= clock.UtcNow.AddDays(-PersonalMixRules.SkipDays) &&
                play.UpdatedAt <= clock.UtcNow && play.PositionTicks is >= 0 && (play.PositionTicks < TimeSpan.FromSeconds(30).Ticks ||
                play.DurationMilliseconds > 0 && play.PositionTicks / 10000d < play.DurationMilliseconds * .25)) >= 3;
            if (skipped) { inputs?.Exclude("Three early skips", row.Song.Id); continue; }
            diagnostics?.Count(row.Source, "skips");
            inputs?.Diagnostics.Count(inputs.Stage + ".skips");
            var evidence = inputs?.Evidence.GetValueOrDefault(row.Song.Id) ?? default;
            var features = row.Song.CanonicalRecordingId is { } id && profiles.TryGetValue(id, out var profile)
                ? profile.Tags.Where(item => item.Score > 0 && (inputs?.Evidence.ContainsKey(row.Song.Id) != true || item.Evidence.Any(tag => tag.Source == "lastfm-track" || tag.Source == "provider" && tag.IsGenre))).ToDictionary(item => item.Tag, item => item.Score) : new Dictionary<string, double>();
            foreach (var tag in inputs?.CachedTags.GetValueOrDefault(row.Song.Id) ?? []) features.TryAdd(tag, 1);
            foreach (var genre in row.Song.Genres.Append(row.Song.Genre).OfType<string>())
                if (SharedTagNormalization.Canonical(genre, []) is { } canonical) features.TryAdd(canonical, 1);
            var lastFmTags = row.Song.CanonicalRecordingId is { } recording && profiles.TryGetValue(recording, out var savedTags)
                ? savedTags.Tags.Where(tag => tag.Evidence.Any(item => item.Source == "lastfm-track")).Select(tag => tag.Tag).ToList() : [];
            if (inputs?.ChartTags.TryGetValue(row.Song.Id, out var chartTags) == true)
                foreach (var tag in chartTags) { features[tag] = 1; lastFmTags.Add(tag); }
            if (nudges.Any(nudge => nudge.Mode == "never" && nudge.Kind == "tag" && features.ContainsKey(nudge.Name)))
            { inputs?.Exclude("Never", row.Song.Id); continue; }
            diagnostics?.Count(row.Source, "filters");
            inputs?.Diagnostics.Count(inputs.Stage + ".filters");
            bool Asked(string mode) => nudges.Any(nudge => nudge.Mode == mode && (nudge.Kind == "song" && nudge.Name == PersonalMixRules.Key(row.Song) ||
                nudge.Kind == "artist" && string.Equals(nudge.Name, row.Song.Artist, StringComparison.OrdinalIgnoreCase) ||
                nudge.Kind == "tag" && features.ContainsKey(nudge.Name)));
            if (inputs != null) recordings.Add(row.Song);
            result.Add(new(inputs == null ? row.Song.WithTasteReason(row.Song.TasteReason ?? score.Reasons.FirstOrDefault()) : row.Song, features, played.Length, played.Count(play => recentIds.Contains(play.Id)),
                matched.Select(play => (DateTimeOffset?)(play.ListenedAt ?? play.UpdatedAt)).DefaultIfEmpty().Max(),
                false, row.Source, score.Score, row.Release, matched.Length > 0, hearts.Any(item => item.ItemId == row.Song.Id),
                played.Count(play => play.ListenedAt >= clock.UtcNow.AddDays(-MixRecipes.For("on-repeat").FallbackDays)), inputs?.Filled.Contains(row.Song.Id) == true,
                evidence.Seed, evidence.Tag, evidence.Source, evidence.Release, Asked("less"), lastFmTags.Distinct().ToArray(), More: Asked("more")));
        }
        if (inputs == null && result.Count == 0 && failed) throw new InvalidOperationException("Mix sources are unavailable. Try again later.");
        inputs?.Diagnostics.Count(inputs.Stage + ".ranked", result.Count);
        return result;
    }

    private DateTimeOffset? ReleaseDate(string? value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) && date <= DateOnly.FromDateTime(clock.UtcNow.UtcDateTime)
        ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null;
}
