using allstarr.Core.AudioMuse;
using allstarr.Core.Capabilities;
using allstarr.Core.Intelligence;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;

namespace allstarr.Core.Music;

public sealed partial class PersonalMixService
{
    // One search for more songs at the listener's services, for the mixes their own songs leave short.
    private sealed class FillRun
    {
        public required UserRecord User { get; init; }
        public required ProtocolExecutionContext Context { get; init; }
        public required CancellationToken Token { get; init; }
        public required ListeningEventRecord[] Events { get; init; }
        public required GenerationInputs Inputs { get; init; }
        public required PersonalMixDocument Document { get; init; }
        public required IReadOnlyDictionary<string, AudioMuseScores> Features { get; init; }
        public required IReadOnlyList<MixCandidate> Own { get; init; }
        public required List<MixCandidate> All { get; init; }
        public required IGrouping<string, ListeningEventRecord>[] PlayedArtists { get; init; }
        public required HashSet<string> PlayedNames { get; init; }
        public required IReadOnlyList<string> SeedArtists { get; init; }
        // Songs Uncharted offered lately don't count here, so it goes on looking for new ones.
        public required HashSet<string> Previous { get; init; }
        public required Dictionary<string, MixDraw> Draws { get; init; }
        public RecordingIndex Recordings { get; } = new();
        public HashSet<string> RelatedNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlyList<MixCandidate>> Selections { get; } = [];

        // The mix being filled now.
        public string Kind { get; private set; } = "";
        public MixRecipe Recipe { get; private set; } = null!;
        public HashSet<string> Searched { get; private set; } = [];
        // Related artists the saved songs already include, with how many songs by each Uncharted could still offer.
        public Dictionary<string, int> Saved { get; private set; } = [];

        public bool IsDaily => Kind.StartsWith("daily-", StringComparison.Ordinal);

        public void Begin(string kind)
        {
            Inputs.Kind = Kind = kind;
            Recipe = MixRecipes.For(kind);
            Searched = new(StringComparer.OrdinalIgnoreCase);
            Saved = kind != "discover-weekly" ? [] : All.Where(row => row.RelatedTo != null).GroupBy(row => row.Song.Artist, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(artist => artist.Key, artist => artist.Count(row => !row.Heard && !PersonalMixRules.IdentityKeys(row.Song).Any(Previous.Contains)),
                    StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task<IReadOnlyList<MixCandidate>> FillAsync(UserRecord user, IReadOnlyList<MixCandidate> own,
        ListeningEventRecord[] events, GenerationInputs inputs, string[] kinds, PersonalMixDocument document,
        IReadOnlyDictionary<string, AudioMuseScores> features, CancellationToken token)
    {
        var inbox = kinds.Contains("release-radar") ? await releases.ReadAsync(user.Id, token) : null;
        inputs.InboxEntries = inbox?.Entries.Count ?? 0;
        foreach (var entry in inbox?.Entries ?? []) inputs.Diagnostics.Inbox.Add(new(entry.Sources.Select(source => source.Key).ToArray()));
        var followed = kinds.Contains("release-radar") ? await releases.ListAsync(user.Id, token) : [];
        inputs.ReleaseArtists = followed.Select(artist => artist.DisplayName).Concat(events.Where(play => play.State == ListeningEventState.Completed)
            .GroupBy(play => play.Artist, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() >= MixRecipes.FrequentPlays)
            .Select(group => group.Key).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        inputs.EligibleReleases = (inbox?.Entries ?? []).Where(entry => inputs.ReleaseArtists.Contains(entry.Artist))
            .SelectMany(entry => entry.Sources).Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        if (inputs.Playable.Length == 0)
        {
            foreach (var entry in inputs.Diagnostics.Inbox) entry.Count("No enabled playback provider");
            return own;
        }
        var context = await ContextAsync(user, token);
        var playedArtists = events.Where(item => item.State == ListeningEventState.Completed && !string.IsNullOrWhiteSpace(item.Artist))
            .GroupBy(item => item.Artist!, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
        inputs.SeedArtists = await SeedArtistsAsync(user, playedArtists.Select(group => group.Key).ToArray(),
            kinds.Contains("discover-weekly"), inputs, token);
        var run = new FillRun
        {
            User = user,
            Context = context,
            Token = token,
            Events = events,
            Inputs = inputs,
            Document = document,
            Features = features,
            Own = own,
            All = own.ToList(),
            PlayedArtists = playedArtists,
            PlayedNames = playedArtists.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase),
            SeedArtists = inputs.SeedArtists,
            Previous = Offered(document, inputs).Keys.ToHashSet(),
            Draws = kinds.ToDictionary(kind => kind, kind => Draw(kind, document, inputs))
        };
        foreach (var row in own) run.Recordings.Add(row.Song);
        // Uncharted looks for new artists each week even when the saved songs would fill it, after every mix that is short.
        var shortKinds = kinds.Where(kind => kind is "release-radar" or "discover-weekly" || Selected(run, kind).Count < MixRecipes.For(kind).Target)
            .OrderBy(kind => Selected(run, kind).Count >= (PersonalMixMoods.Kinds.Contains(kind) ? 25 : 1))
            .ThenBy(kind => kind == "discover-weekly" && Selected(run, kind).Count >= MixRecipes.For(kind).Target).ToArray();
        foreach (var kind in shortKinds)
        {
            if (kind.StartsWith("daily-", StringComparison.Ordinal) && document.Mixes[kind].CoverTag == null) continue;
            run.Begin(kind);
            if (kind == "discover-weekly") await FindUnchartedAsync(run);
            await FindTagChartSongsAsync(run);
            if (NeedsSongs(run) && (run.IsDaily || PersonalMixMoods.Kinds.Contains(kind))) await FindRelatedAsync(run);
            if (kind != "release-radar") continue;
            await AddInboxReleasesAsync(run, inbox!);
            await FindArtistReleasesAsync(run, inbox!, followed);
        }
        return run.All;
    }

    private IReadOnlyList<MixCandidate> Selected(FillRun run, string kind) => run.Selections.TryGetValue(kind, out var cached) ? cached
        : run.Selections[kind] = PersonalMixRules.Select(kind, RecipePool(kind, run.Document.Mixes[kind].CoverTag, run.All, run.Features, run.All),
            clock.UtcNow, run.Previous, draw: run.Draws[kind]);

    private bool NeedsSongs(FillRun run) => run.Inputs.CanRead && Selected(run, run.Kind).Count < run.Recipe.Target;

    private async Task<List<Song>> SearchSongsAsync(FillRun run, string provider, string query, int count = 100)
    {
        var found = await run.Inputs.ReadAsync(run.Context, c => providers.SearchAutomaticProviderSongsAsync(c, provider, query, count), run.Token, provider);
        return found?.IsSuccess == true ? found.RequireValue().ToList() : [];
    }

    private async Task AddSongsAsync(FillRun run, IEnumerable<Song> songs, string source, string? seed = null, string? tag = null,
        DateTimeOffset? release = null, string? releaseKey = null)
    {
        var inputs = run.Inputs;
        var selected = Selected(run, run.Kind);
        var rows = new List<(Song Song, string Source, DateTimeOffset? Release)>();
        foreach (var song in songs)
        {
            // Discard results this mix cannot use before recording comparisons or ranking.
            inputs.Diagnostics.Count("fill.found");
            inputs.Diagnostics.CurrentEntry?.Count("Tracks");
            if (run.Context.Policy?.Includes(song) == false)
            { inputs.Diagnostics.Count("fill.excluded.Listening policy"); inputs.Diagnostics.CurrentEntry?.Count("Listening policy"); continue; }
            if (run.Kind != "release-radar" && selected.Count(row => string.Equals(row.Song.Artist, song.Artist, StringComparison.OrdinalIgnoreCase)) >= run.Recipe.ArtistLimit) continue;
            if (run.IsDaily && !run.PlayedNames.Contains(song.Artist)) continue;
            var native = run.Recordings.Find(song);
            var id = native?.Id ?? song.Id;
            inputs.FreshSongs.Add(id);
            var prior = inputs.Evidence.GetValueOrDefault(id);
            inputs.Evidence[id] = (seed ?? prior.Seed, tag ?? prior.Tag, seed != null || prior.Source == null ? source : prior.Source, releaseKey ?? prior.Release);
            if (release != null) inputs.ReleaseDates[id] = release.Value;
            if (tag != null)
            {
                if (!inputs.ChartTags.TryGetValue(id, out var tags)) inputs.ChartTags[id] = tags = [];
                tags.Add(tag);
            }
            if (native != null) { inputs.Diagnostics.CurrentEntry?.Count("Existing recording"); continue; }
            inputs.Filled.Add(song.Id);
            rows.Add((song, source, release));
            if (run.Kind != "release-radar") run.Recordings.Add(song);
        }
        if (run.Kind == "release-radar")
        {
            foreach (var row in rows)
            {
                var ranked = await RankCandidatesAsync([row], run.Context, run.User, run.Events, [], run.Token, inputs);
                if (ranked.Count == 0) continue;
                run.All.Add(ranked[0]);
                inputs.Diagnostics.CurrentEntry?.Count("Playable track");
                inputs.Diagnostics.CurrentEntry?.Count("After first playable track", rows.Count - rows.IndexOf(row) - 1);
                run.Recordings.Add(ranked[0].Song);
                break;
            }
        }
        else if (rows.Count > 0) run.All.AddRange(await RankCandidatesAsync(rows, run.Context, run.User, run.Events, [], run.Token, inputs));
        ApplyEvidence(run);
    }

    // Puts what the searches found out about each song on its row, and chooses the mixes anew.
    private static void ApplyEvidence(FillRun run)
    {
        var (inputs, all) = (run.Inputs, run.All);
        run.Selections.Clear();
        for (var i = 0; i < all.Count; i++)
        {
            var row = all[i];
            if (!inputs.Evidence.TryGetValue(row.Song.Id, out var evidence)) continue;
            var labels = row.Tags.ToDictionary();
            if (inputs.ChartTags.TryGetValue(row.Song.Id, out var chartTags)) foreach (var tag in chartTags) labels[tag] = 1;
            all[i] = row with
            {
                RelatedTo = evidence.Seed,
                EvidenceTag = evidence.Tag,
                EvidenceSource = evidence.Source,
                Tags = labels,
                ReleasedAt = inputs.ReleaseDates.GetValueOrDefault(row.Song.Id, row.ReleasedAt ?? default),
                ReleaseKey = evidence.Release,
                ChartTags = inputs.ChartTags.GetValueOrDefault(row.Song.Id)?.ToArray()
            };
        }
    }

    private async Task FindRelatedAsync(FillRun run)
    {
        foreach (var seed in run.SeedArtists)
        {
            if (!NeedsSongs(run)) break;
            await foreach (var _ in RelatedSongsAsync(run, seed, () => NeedsSongs(run))) { }
        }
    }

    // Uncharted hears a few related artists from each of several played artists, starting from others every week.
    // Looking up one more played artist costs reads as well, so it waits when they are needed to fill the mix.
    private async Task FindUnchartedAsync(FillRun run)
    {
        var inputs = run.Inputs;
        // Artists picked to start with are only for a listener whose played artists do not fill the mix.
        var turns = run.SeedArtists.Where(run.PlayedNames.Contains).ToArray();
        if (turns.Length == 0) turns = [.. run.SeedArtists];
        var start = inputs.Week * WeeklySeeds % Math.Max(1, turns.Length);
        var waiting = new Queue<string>([.. turns[start..], .. turns[..start]]);
        var spare = new Queue<string>(run.SeedArtists.Except(turns));
        var open = new Queue<IAsyncEnumerator<bool>>();
        var (asked, lookup) = (0, SeedReads);
        try
        {
            while (inputs.CanRead)
            {
                var missing = Math.Max(0, run.Recipe.Target - Selected(run, run.Kind).Count);
                var share = 1;
                IAsyncEnumerator<bool> next;
                if (missing > 0 && waiting.Count == 0 && open.Count == 0 && spare.TryDequeue(out var picked)) waiting.Enqueue(picked);
                if (waiting.Count > 0 && (missing > 0 || asked < WeeklySeeds) &&
                    (open.Count == 0 || inputs.ReadsLeft > lookup + (missing + run.Recipe.ArtistLimit - 1) / run.Recipe.ArtistLimit))
                {
                    next = RelatedSongsAsync(run, waiting.Dequeue(), () => inputs.CanRead).GetAsyncEnumerator(run.Token);
                    share = PersonalMixRules.SeedShare / run.Recipe.ArtistLimit;
                    asked++;
                }
                else if (missing > 0 && open.Count > 0) next = open.Dequeue();
                else break;
                var (more, before, artists) = (true, inputs.ReadsLeft, 0);
                try
                {
                    for (; artists < share && more; artists++) more = await next.MoveNextAsync();
                }
                catch { await next.DisposeAsync(); throw; }
                // A service that doesn't know the played artist makes finding one take more reads.
                lookup = Math.Max(lookup, before - inputs.ReadsLeft - artists);
                if (more) open.Enqueue(next); else await next.DisposeAsync();
            }
        }
        finally { foreach (var left in open) await left.DisposeAsync(); }
    }

    // The songs of one played artist's related artists, one related artist at a time.
    private async IAsyncEnumerable<bool> RelatedSongsAsync(FillRun run, string seed, Func<bool> wanted)
    {
        var (inputs, context, token) = (run.Inputs, run.Context, run.Token);
        var reached = false;
        foreach (var provider in inputs.Playable)
        {
            if (!wanted()) break;
            var found = await inputs.ReadAsync(context, c => providers.SearchAsync(c, seed, 0, 0, 5, provider), token, provider);
            var artist = found?.Artists.FirstOrDefault(item => FuzzyMatcher.NormalizeForMatching(item.Name) == FuzzyMatcher.NormalizeForMatching(seed));
            if (artist?.ExternalId == null) continue;
            if (run.Kind != "discover-weekly" && NeedsSongs(run))
                await AddSongsAsync(run, (await SearchSongsAsync(run, provider, artist.Name)).Where(song => string.Equals(song.Artist, artist.Name, StringComparison.OrdinalIgnoreCase)), provider);
            // Artists new to the saved songs are asked first; the order is the service's for everything else.
            foreach (var related in (await inputs.ReadAsync(context, c => providers.GetSimilarArtistsAsync(c, provider, artist.ExternalId, 50), token, provider) ?? [])
                .OrderBy(related => run.Saved.ContainsKey(related.Name)))
            {
                run.RelatedNames.Add(related.Name);
                if (related.ExternalId == null || !wanted() ||
                    run.IsDaily && !run.PlayedNames.Contains(related.Name)) continue;
                // Another played artist led here already, or the saved songs hold enough by this one.
                if (run.Kind == "discover-weekly" && (!run.Searched.Add(related.Name) || run.Saved.GetValueOrDefault(related.Name) >= run.Recipe.ArtistLimit))
                { reached = true; continue; }
                var songs = (await SearchSongsAsync(run, related.ExternalProvider ?? provider, related.Name))
                    .Where(song => string.Equals(song.Artist, related.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                await AddSongsAsync(run, songs, provider, seed);
                reached |= songs.Length > 0;
                yield return true;
            }
            if (reached) break;
        }
        var track = run.Own.Where(row => string.Equals(row.Song.Artist, seed, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(row => row.Plays).ThenBy(row => row.Song.Id, StringComparer.Ordinal).FirstOrDefault();
        if (!reached && NeedsSongs(run) && track != null && similarSongs?.HasSimilarSources == true)
        {
            var failures = inputs.Failures;
            var suggestions = await inputs.ReadAsync(context,
                c => similarSongs.FindAsync(c, seed, track.Song.Title, track.Song.Id, 10, c.CancellationToken), token, "lastfm");
            // Set only when Last.fm failed for a reason other than the Pro-only refusal and no later source
            // had suggestions; the mix is retried rather than published short.
            if (suggestions?.Error is { } error)
            {
                inputs.Failure("lastfm", error.Kind.ToString());
                throw new PlaylistSourceUnavailableException("source_unavailable", error, "lastfm");
            }
            if (inputs.Failures > failures)
                throw new PlaylistSourceUnavailableException("source_unavailable", new(ProviderErrorKind.TransientFailure), "lastfm");
            foreach (var suggestion in suggestions?.Suggestions ?? [])
                foreach (var provider in inputs.Playable)
                {
                    if (!NeedsSongs(run)) break;
                    var song = (await SearchSongsAsync(run, provider, suggestion.Artist + " " + suggestion.Title, 3))
                        .FirstOrDefault(song => MusicSearchService.MetadataRecordingsMatch(new Song { Title = suggestion.Title, Artist = suggestion.Artist }, song, allowSparse: true));
                    if (song != null) { run.RelatedNames.Add(song.Artist); await AddSongsAsync(run, [song], suggestions!.Source ?? "Last.fm", seed); break; }
                }
        }
    }

    private async Task FindTagChartSongsAsync(FillRun run)
    {
        var (inputs, context, token) = (run.Inputs, run.Context, run.Token);
        var styles = run.IsDaily ? new[] { run.Document.Mixes[run.Kind].CoverTag }.OfType<string>()
            : PersonalMixMoods.Kinds.Contains(run.Kind) ? PersonalMixMoods.Wanted(run.Kind) : [];
        foreach (var tag in styles)
        {
            if (!NeedsSongs(run) || similarSongs == null) break;
            if (!await similarSongs.CanReadTagChartsAsync(context, token))
            {
                inputs.TagChartStatus = "No tag chart source is available (no usable Last.fm key, ListenBrainz and Deezer off); tag charts skipped without reads.";
                break;
            }
            var answer = await inputs.ReadAsync(context, c => similarSongs.TagTracksAsync(c, tag, c.CancellationToken), token, "tag-charts");
            var chart = answer?.Suggestions ?? [];
            if (answer is { Source: null }) inputs.TagChartStatus = "No tag chart source had songs for " + tag + ": " + answer.Outcome;
            foreach (var artist in chart.GroupBy(track => track.Artist, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => run.PlayedNames.Contains(group.Key) ? 0 : run.RelatedNames.Contains(group.Key) ? 1 : 2))
            {
                if (!NeedsSongs(run)) break;
                if (run.IsDaily && !run.PlayedNames.Contains(artist.Key) ||
                    Selected(run, run.Kind).Count(row => string.Equals(row.Song.Artist, artist.Key, StringComparison.OrdinalIgnoreCase)) >= run.Recipe.ArtistLimit) continue;
                foreach (var provider in inputs.Playable)
                {
                    if (!NeedsSongs(run)) break;
                    var found = await SearchSongsAsync(run, provider, artist.Key);
                    await AddSongsAsync(run, found.Where(song => artist.Any(track => MusicSearchService.MetadataRecordingsMatch(
                        new Song { Title = track.Title, Artist = track.Artist }, song, allowSparse: true))), answer?.Source ?? "Last.fm", tag: tag);
                    if (found.Count > 0) break;
                }
            }
        }
    }

    private async Task AddInboxReleasesAsync(FillRun run, ReleaseInbox inbox)
    {
        var (inputs, context, token) = (run.Inputs, run.Context, run.Token);
        inputs.InboxLimit = Math.Min(inbox.Entries.Count, run.Recipe.Target);
        inputs.Kind = GenerationInputs.InboxLookups;
        var entryOrder = inbox.Entries.Select((entry, index) => (Entry: entry, Counts: inputs.Diagnostics.Inbox[index]))
            .OrderByDescending(item => item.Entry.ReleaseDate, StringComparer.Ordinal).ThenBy(item => item.Entry.Id, StringComparer.Ordinal);
        var considered = 0;
        foreach (var (entry, counts) in entryOrder)
        {
            inputs.Diagnostics.CurrentEntry = counts;
            if (ReleaseDate(entry.ReleaseDate) is not { } release || release < clock.UtcNow.AddDays(-run.Recipe.WindowDays))
            { counts.Count("Outside release window"); continue; }
            if (++considered > run.Recipe.Target) { counts.Count("Entry limit"); continue; }
            if (!inputs.CanRead) { counts.Count("Service allowance"); continue; }
            var source = entry.Sources.Where(source => context.Policy?.IsAutomatic(source.ProviderId) != false)
                .OrderByDescending(source => inputs.Playable.Contains(source.ProviderId)).FirstOrDefault();
            if (source == null) { counts.Count("No automatic source"); continue; }
            var found = await inputs.ReadAsync(context, c => providers.GetAlbumAsync(c, source.ProviderId, source.AlbumId), token, source.ProviderId);
            if (found == null) { counts.Count("Album unavailable"); continue; }
            if (found.Songs.Count == 0) counts.Count("Album has no tracks");
            await AddSongsAsync(run, found.Songs.OrderBy(song => song.Track ?? int.MaxValue).ThenBy(song => song.Id, StringComparer.Ordinal),
                source.ProviderId, release: release, releaseKey: source.Key);
        }
        inputs.Diagnostics.CurrentEntry = null;
        inputs.Kind = run.Kind;
    }

    // New songs by followed and often played artists that the inbox doesn't list.
    private async Task FindArtistReleasesAsync(FillRun run, ReleaseInbox inbox, IReadOnlyList<FollowedReleaseArtist> followed)
    {
        var (inputs, context, token) = (run.Inputs, run.Context, run.Token);
        var inboxSources = inbox.Entries.SelectMany(entry => entry.Sources).Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        var releaseArtists = followed.Select(artist => (Name: artist.DisplayName, Provider: (string?)artist.ProviderId, Id: (string?)artist.ArtistId))
            .Concat(run.PlayedArtists.Where(group => group.Count() >= run.Recipe.MinimumPlays).Select(group => (Name: group.Key, Provider: (string?)null, Id: (string?)null)))
            .DistinctBy(artist => artist.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var seed in releaseArtists)
            foreach (var provider in seed.Provider == null ? inputs.Playable : inputs.Playable.Where(provider => provider == seed.Provider))
            {
                if (!NeedsSongs(run)) break;
                var found = seed.Id == null ? await SearchSongsAsync(run, provider, seed.Name) : [];
                var artistSongs = found.Where(song => string.Equals(song.Artist, seed.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (var song in artistSongs)
                    if (ReleaseDate(song.ReleaseDate) is { } at && at >= clock.UtcNow.AddDays(-run.Recipe.WindowDays) && song.AlbumId != null)
                    {
                        var key = provider + ":" + (LocalLibraryService.ParseExternalResource(song.AlbumId).externalId ?? song.AlbumId);
                        if (!inboxSources.Contains(key)) await AddSongsAsync(run, [song], provider, release: at, releaseKey: key);
                    }
                if (NeedsSongs(run) && (artistSongs.Length == 0 || artistSongs.Any(song => ReleaseDate(song.ReleaseDate) == null)))
                {
                    var artistId = seed.Id ?? artistSongs.SelectMany(song => song.ArtistIds)
                        .Select(LocalLibraryService.ParseExternalResource).Where(id => id.isExternal && id.type == "artist" && id.provider == provider)
                        .Select(id => id.externalId).FirstOrDefault();
                    if (artistId == null)
                    {
                        var artists = await inputs.ReadAsync(context, c => providers.SearchAsync(c, seed.Name, 0, 0, 5, provider), token, provider);
                        artistId = artists?.Artists.FirstOrDefault(artist => string.Equals(artist.Name, seed.Name, StringComparison.OrdinalIgnoreCase))?.ExternalId;
                    }
                    if (artistId != null)
                        foreach (var album in (await inputs.ReadAsync(context, c => providers.GetArtistAlbumsAsync(c, provider, artistId), token, provider) ?? [])
                            .OrderByDescending(album => album.ReleaseDate))
                        {
                            if (!NeedsSongs(run)) break;
                            if (ReleaseDate(album.ReleaseDate) is not { } at || at < clock.UtcNow.AddDays(-run.Recipe.WindowDays)) continue;
                            var id = album.ExternalId ?? LocalLibraryService.ParseExternalResource(album.Id).externalId;
                            if (id == null || inboxSources.Contains(provider + ":" + id)) continue;
                            var release = await inputs.ReadAsync(context, c => providers.GetAlbumAsync(c, provider, id), token, provider);
                            await AddSongsAsync(run, (release?.Songs ?? []).Where(song => string.Equals(song.Artist, seed.Name, StringComparison.OrdinalIgnoreCase))
                                .OrderBy(song => song.Track ?? int.MaxValue).ThenBy(song => song.Id, StringComparer.Ordinal),
                                provider, release: at, releaseKey: provider + ":" + id);
                        }
                }
                if (found.Count > 0 || seed.Id != null) break;
            }
    }
}
