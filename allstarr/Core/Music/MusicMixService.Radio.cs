using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Music;

public sealed partial class MusicMixService : IDisposable
{
    private readonly MemoryCache radioCache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private const int RadioChecks = 6;
    private const int AlbumLeads = 5;
    private static readonly IReadOnlySet<string> NoneListed = new HashSet<string>(StringComparer.Ordinal);

    // How many suggested names a radio looks up, and how many at a time.
    private const int RadioLookups = 25;
    private const int LookupsAtOnce = 5;
    // How long a lookup waits for the listener's first source before it asks the others too, and how long it gives those
    // once one of them has the song.
    private static readonly TimeSpan FirstSourceWait = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan LookupWait = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// A radio from a service song, album or artist. A song that search would list (its source streams to the listener now
    /// and it isn't known not to play) is taken as it is; for any other song a stream is resolved first, which can take
    /// seconds. With <paramref name="continuation"/> the radio goes on after a song the listener already has, as autoplay
    /// does: the seed is neither checked nor put first and its copies are left out. The answer says whether it is
    /// complete, so nothing keeps a radio that was cut short or whose service failed.
    /// </summary>
    public async Task<MusicRadio<TPayload>> RadioAsync<TPayload>(
        ProtocolExecutionContext context, string providerId, string resourceType, string externalId,
        string publicId, int limit, INativeMusicSearch<TPayload> native, CancellationToken cancellationToken = default,
        bool continuation = false)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, cancellationToken);
        caller.Token.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var deadline = clock.GetUtcNow().AddSeconds(5);
        if (context.Deadline < deadline) deadline = context.Deadline;
        if (deadline <= clock.GetUtcNow()) return new([], false);
        var budgetDuration = deadline - clock.GetUtcNow();
        using var timeout = new CancellationTokenSource(budgetDuration > TimeSpan.Zero ? budgetDuration : TimeSpan.Zero, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
        var token = bounded.Token;
        context = new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            context.Principal, context.CorrelationId, deadline, token, context.Client)
        { Policy = context.Policy };
        limit = Math.Clamp(limit, 1, 50);
        var result = new List<MusicSearchEntry<TPayload>>();
        var accepted = new List<Song>();
        var candidates = new List<Song>();
        var projection = musicSearch ?? new MusicSearchService(providers);
        string? cacheKey = null;
        var cached = false;
        string? seedArtist = null;
        var budgetCanceled = false;
        Task<MusicSearchEntry<TPayload>?>? seedCheck = null;
        Song? seedSong = null;
        using var seedSlot = new SemaphoreSlim(1);
        // Every source's songs are checked as they arrive, a few at a time, and kept in the sources' order: the
        // service's own similar songs first, then each suggestion in turn.
        var gate = new object();
        var taken = new List<(int Source, int Index, Song Song, MusicSearchEntry<TPayload> Row)>();
        var full = false;
        // The songs found are remembered for the next minute only when every source answered or the list filled up; a
        // source the budget cut off is asked again next time instead of leaving a short list for a minute.
        var cutShort = false;
        // The service's own songs could not be read. The songs others found are still remembered for that minute.
        var failed = false;
        // What the mix starts from stays in front, the song itself or some of the album's; taste orders what follows.
        IReadOnlyList<string> leads = [];
        using var checkSlots = new SemaphoreSlim(RadioChecks);
        // Ends the reads and checks once the list is full or the answer goes out.
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(token);

        bool IsCallerAbort() => cancellationToken.IsCancellationRequested ||
            (context.CancellationToken.IsCancellationRequested && !timeout.IsCancellationRequested && clock.GetUtcNow() < deadline);
        try
        {
            if (effectivePolicies != null)
                context = context with
                {
                    Policy = await (context.Actor?.EffectiveUserId is { } user
                    ? effectivePolicies.ResolveForUserAsync(user, token) : effectivePolicies.ResolveAsync(token)).WaitAsync(token)
                };
            cacheKey = JsonSerializer.Serialize(new
            {
                context.Protocol,
                context.BackendInstanceId,
                context.VerifiedBackendPrincipalId,
                context.Actor,
                context.Policy,
                providerId,
                resourceType,
                externalId,
                publicId,
                limit
            });
            if (radioCache.TryGetValue<CachedRadio>(cacheKey, out var previous) && previous!.ExpiresAt > clock.GetUtcNow())
            {
                cached = true;
                seedArtist = previous.SeedArtist;
                failed = previous.Failed;
                leads = previous.Leads;
                if (continuation) seedSong = previous.Seed;
                var starts = leads.Select(id => Array.Find(previous.Songs, song => song.Id == id)).OfType<Song>().ToArray();
                await GatherAsync([OfferAsync(starts, -1),
                    .. previous.Songs.Except(starts).Chunk(50).Select((batch, index) => OfferAsync(batch, index))]);
            }
            else if (resourceType == "song")
            {
                Song? seed;
                using (RequestTiming.Current?.Stage("sources")) seed = await providers.GetSongAsync(context, providerId, externalId).WaitAsync(token);
                if (seed == null) return new([], false);
                seedArtist = seed.Artist;
                // The song the radio starts from still leads, and only when it plays; but its check, which for a download
                // source resolves a stream and could use the whole budget, runs alongside the other songs' reads.
                candidates.Add(seed);
                seedSong = seed;
                leads = [seed.Id];
                if (!continuation)
                    seedCheck = context.Policy?.Includes(seed) == false ? Task.FromResult<MusicSearchEntry<TPayload>?>(null)
                        : CheckSeedAsync(seed);
                // The service's own similar songs and the Last.fm, ListenBrainz or Deezer suggestions are read side by
                // side, so a slow or cooling-down source leaves the songs the others found rather than the seed alone.
                await GatherAsync(SimilarAsync(providerId, externalId, 0), SuggestedAsync(seed, 1));
            }
            else if (resourceType == "album")
            {
                Album? album;
                using (RequestTiming.Current?.Stage("sources")) album = await providers.GetAlbumAsync(context, providerId, externalId).WaitAsync(token);
                if (album == null) return new([], false);
                seedArtist = album.Artist;
                await GatherAsync(AlbumAsync(album));
            }
            else if (resourceType == "artist")
            {
                var seed = await providers.GetArtistAsync(context, providerId, externalId).WaitAsync(token);
                if (seed == null) return new([], false);
                await GatherAsync(ArtistAsync());
            }
        }
        catch (OperationCanceledException) when (!IsCallerAbort())
        {
            budgetCanceled = true;
        }
        catch (Exception) when (!token.IsCancellationRequested) { failed = true; }

        accepted.AddRange(taken.Select(item => item.Song));
        result.AddRange(taken.Select(item => item.Row));
        if (seedCheck != null && seedSong != null) await LeadWithSeedAsync(seedSong, seedCheck);
        // A radio that goes on after the seed leaves out every copy of it, as leading with it would have.
        if (continuation && seedSong != null)
            for (var index = accepted.Count - 1; index >= 0; index--)
                if (SameRadioSong(accepted[index], seedSong))
                {
                    accepted.RemoveAt(index);
                    result.RemoveAt(index);
                }

        if (IsCallerAbort())
        {
            caller.Token.ThrowIfCancellationRequested();
        }

        if (!cached && cacheKey != null && candidates.Count > 0 && (full || !cutShort))
            radioCache.Set(cacheKey, new CachedRadio(clock.GetUtcNow().AddMinutes(1), candidates.ToArray(), seedArtist, seedSong, failed, leads),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
        if (taste != null && context.Actor?.EffectiveUserId is { } listener && accepted.Count > 0)
        {
            try
            {
                if (!budgetCanceled && !timeout.IsCancellationRequested && clock.GetUtcNow() < deadline)
                {
                    var front = leads.Select(id => accepted.Find(song => song.Id == id)).OfType<Song>().ToArray();
                    var ranked = await taste.RankAsync(listener, accepted.Where(song => !front.Contains(song)).ToArray(), seedArtist, token);
                    return new(front.Concat(ArtistSpread.Order(ranked, song => song.Artist, Before(front))).Select(song =>
                    {
                        var row = result[accepted.FindIndex(item => item.Id == song.Id)];
                        return row with { TasteReason = song.TasteReason, Song = row.Song?.WithTasteReason(song.TasteReason) };
                    }).ToArray(), IsComplete());
                }
            }
            catch (OperationCanceledException) when (!IsCallerAbort())
            {
                budgetCanceled = true;
            }
            catch (Exception) { }
        }

        if (budgetCanceled || timeout.IsCancellationRequested || clock.GetUtcNow() >= deadline)
        {
            var elapsed = clock.GetElapsedTime(started);
            logger?.LogInformation("Instant mix for external song {ItemId} timed out after {ElapsedMilliseconds} ms; returning {SongCount} songs",
                publicId, (long)elapsed.TotalMilliseconds, result.Count);
        }

        var led = leads.Select(id => accepted.FindIndex(song => song.Id == id)).Where(index => index >= 0).ToArray();
        return new(led.Concat(ArtistSpread.Order(Enumerable.Range(0, accepted.Count).Except(led).ToArray(), index => accepted[index].Artist,
            Before(led.Select(index => accepted[index])))).Select(index => result[index]).ToArray(), IsComplete());

        // The artists already heard when the spread songs begin: the ones in front, or the song autoplay goes on after.
        string?[] Before(IEnumerable<Song> front) => [.. (continuation && seedSong != null ? new[] { seedSong } : []).Concat(front).Select(song => song.Artist)];

        // A full list is complete whatever was still being read; any other needs every read to have answered in time.
        // The budget's own timer counts as well as the clock, because it can fire just before the deadline.
        bool IsComplete() => !budgetCanceled && !failed &&
            (full || !cutShort && !timeout.IsCancellationRequested && clock.GetUtcNow() < deadline);

        // The seed goes first once its check says it plays, in place of any copy of it already taken, and the list keeps
        // its limit.
        async Task LeadWithSeedAsync(Song seed, Task<MusicSearchEntry<TPayload>?> check)
        {
            MusicSearchEntry<TPayload>? row;
            if (check.IsCompletedSuccessfully) row = check.Result;
            else
            {
                try { row = await check.WaitAsync(token); }
                catch (OperationCanceledException) when (!IsCallerAbort()) { budgetCanceled = true; return; }
                catch (Exception) when (!token.IsCancellationRequested) { return; }
            }
            if (row == null) return;
            for (var index = accepted.Count - 1; index >= 0; index--)
            {
                if (!SameRadioSong(accepted[index], seed) && (row.Native == null || result[index].Native?.Id != row.Native.Id)) continue;
                accepted.RemoveAt(index);
                result.RemoveAt(index);
            }
            accepted.Insert(0, seed);
            result.Insert(0, row);
            if (result.Count > limit)
            {
                accepted.RemoveAt(accepted.Count - 1);
                result.RemoveAt(result.Count - 1);
            }
            if (context.Actor?.EffectiveUserId != null) providers.RememberListedTrack(context, seed.Id);
        }

        // Waits for the reads until they are done, the list is full or the budget ends; the songs already checked by
        // then are the answer. Nothing is changed once this returns.
        async Task GatherAsync(params Task[] reads)
        {
            try { await Task.WhenAll(reads).WaitAsync(enough.Token); }
            catch (OperationCanceledException) when (!IsCallerAbort()) { }
            finally
            {
                await enough.CancelAsync();
                try { await Task.WhenAll(reads); }
                catch (Exception) { }
            }
        }

        async Task SimilarAsync(string songProvider, string songId, int source)
        {
            IReadOnlyList<Song> similar;
            using (RequestTiming.Current?.Stage("sources"))
                similar = await ReadSourceAsync(providers.GetSimilarSongsAsync(context, songProvider, songId, limit), main: true) ?? [];
            await OfferAsync(similar, source);
        }

        // A few of the album's songs lead, the same ones each time, then the songs similar to the first of them. The rest
        // of the album fills a list those left short, or one whose similar songs are still missing at half time.
        async Task AlbumAsync(Album album)
        {
            var songs = album.Songs.OrderBy(song => StableOrder(publicId, song.Id), StringComparer.Ordinal).ToArray();
            leads = songs.Take(AlbumLeads).Select(song => song.Id).ToArray();
            var found = new List<Task> { OfferAsync(songs.Take(AlbumLeads).ToArray(), 0) };
            if (songs.FirstOrDefault(song => !string.IsNullOrWhiteSpace(song.ExternalId)) is { } lead)
            {
                found.Add(SimilarAsync(lead.ExternalProvider ?? providerId, lead.ExternalId!, 1));
                found.Add(SuggestedAsync(lead, 2));
            }
            var others = Task.WhenAll(found);
            await Task.WhenAny(others, Task.Delay(budgetDuration / 2, clock, enough.Token));
            await Task.WhenAll(others, OfferAsync(songs.Skip(AlbumLeads).ToArray(), int.MaxValue));
        }

        async Task SuggestedAsync(Song seed, int first)
        {
            if (similarSongs == null) return;
            IReadOnlyList<SimilarTrackSuggestion> suggestions;
            try
            {
                using (RequestTiming.Current?.Stage("sources"))
                    suggestions = (await similarSongs.FindAsync(context, seed.Artist, seed.Title, seed.Id,
                        Math.Min(limit, RadioLookups), enough.Token).WaitAsync(enough.Token)).Suggestions;
            }
            catch (OperationCanceledException) when (enough.IsCancellationRequested && !IsCallerAbort()) { cutShort = true; return; }
            catch (Exception) when (!IsCallerAbort()) { failed = true; return; }
            if (suggestions.Count == 0) return;
            var preferred = await FirstSourceAsync();
            // The suggestions are looked up a few at a time, and each one's songs are checked as soon as it is found.
            using var lookupSlots = new SemaphoreSlim(LookupsAtOnce);
            await Task.WhenAll(suggestions.Select(async (suggestion, index) =>
            {
                try { await lookupSlots.WaitAsync(enough.Token); }
                catch (OperationCanceledException) { cutShort = true; return; }
                IReadOnlyList<Song>? found;
                try
                {
                    using (RequestTiming.Current?.Stage("sources"))
                        found = await ReadSourceAsync(LookUpAsync(suggestion, preferred));
                }
                finally { lookupSlots.Release(); }
                await OfferAsync(found ?? [], first + index);
            }));
        }

        // The copies of one suggested song. The listener's first source usually has it, so the others are asked only when it
        // doesn't or takes too long. They answer soon after one has the song, as an app's search box does.
        async Task<IReadOnlyList<Song>> LookUpAsync(SimilarTrackSuggestion suggestion, string? preferred)
        {
            var name = $"{suggestion.Artist} {suggestion.Title}";
            var artist = FuzzyMatcher.NormalizeForMatching(suggestion.Artist);
            var title = FuzzyMatcher.NormalizeForMatching(suggestion.Title);
            if (preferred != null)
            {
                var asked = ReadRadioSourceAsync(providers.SearchAsync(context, name, 3, 0, 0, preferred), enough.Token);
                if (await Task.WhenAny(asked, Task.Delay(FirstSourceWait, clock, enough.Token)) == asked && Copies(await asked) is { Length: > 0 } there)
                    return there;
            }
            enough.Token.ThrowIfCancellationRequested();
            Task<allstarr.Models.Search.SearchResult> searching;
            using (ProtocolProviderGateway.AnswerAppBy(AppSearchAnswer.Start(Task.FromResult(false), LookupWait, clock, enough.Token)))
                searching = providers.SearchAsync(context, name, 3, 0, 0);
            return Copies(await searching);

            Song[] Copies(allstarr.Models.Search.SearchResult? result) => result?.Songs.Where(song =>
                MusicCatalogMerge.LeadArtistMatches(song.Artist, artist) && FuzzyMatcher.NormalizeForMatching(song.Title) == title).ToArray() ?? [];
        }

        // The first source in the listener's search order that can be read and played now.
        async Task<string?> FirstSourceAsync()
        {
            try { return (await providers.GetAlbumSourcesAsync(context).WaitAsync(enough.Token))?.FirstOrDefault(source => source.Available)?.ProviderId; }
            // Without it every source is asked.
            catch (Exception) { return null; }
        }

        async Task ArtistAsync()
        {
            var relating = ReadSourceAsync(providers.GetSimilarArtistsAsync(context, providerId, externalId, 5));
            var own = (await ReadSourceAsync(providers.GetArtistTracksAsync(context, providerId, externalId), main: true) ?? []).Take(10).ToArray();
            // A short radio is full after its first songs, so each artist offers only a share of it.
            var share = Math.Clamp(limit / 5, 3, 10);
            var lead = own.FirstOrDefault(song => !string.IsNullOrWhiteSpace(song.ExternalId));
            if (lead != null) leads = [lead.Id];
            var found = new List<Task> { OfferAsync(own.Take(share).ToArray(), 0) };
            var related = (await relating ?? []).Take(5)
                .Where(artist => !string.IsNullOrWhiteSpace(artist.ExternalId) && !string.IsNullOrWhiteSpace(artist.ExternalProvider)).ToArray();
            if (enough.IsCancellationRequested) cutShort = true;
            else if (related.Length > 0) found.AddRange(related.Select((artist, index) => RelatedAsync(artist, index + 1, share)));
            // Not every service names similar artists. The mix goes on like one from the artist's first song then.
            else if (lead != null)
            {
                found.Add(SimilarAsync(lead.ExternalProvider ?? providerId, lead.ExternalId!, 1));
                found.Add(SuggestedAsync(lead, 2));
            }
            if (own.Length <= share) { await Task.WhenAll(found); return; }
            // The artist's other songs fill what those left open, or a list whose related songs are still missing at half time.
            var others = Task.WhenAll(found);
            await Task.WhenAny(others, Task.Delay(budgetDuration / 2, clock, enough.Token));
            await Task.WhenAll(others, OfferAsync(own.Skip(share).ToArray(), int.MaxValue));
        }

        async Task RelatedAsync(Artist artist, int source, int share) =>
            await OfferAsync((await ReadSourceAsync(providers.GetArtistTracksAsync(context, artist.ExternalProvider!, artist.ExternalId!)) ?? [])
                .Take(share).ToArray(), source);

        // A source's answer, or nothing once the reads end. A source that had not answered by then marks the list short,
        // also when it stopped because the reads ended; the main source failing on its own marks the radio failed.
        async Task<T?> ReadSourceAsync<T>(Task<T> read, bool main = false)
        {
            var value = await ReadRadioSourceAsync(read, enough.Token);
            if (!read.IsCompletedSuccessfully)
            {
                if (enough.IsCancellationRequested) cutShort = true;
                else if (main) failed = true;
            }
            return value;
        }

        // One source's songs, each checked and taken when it plays. Taste and the spread of artists decide which are
        // checked first, so a list that fills up early has them; each keeps its place in the source, which the final
        // order weighs against taste.
        async Task OfferAsync(IReadOnlyList<Song> songs, int source)
        {
            if (songs.Count == 0) return;
            if (enough.IsCancellationRequested) { cutShort = true; return; }
            lock (gate) candidates.AddRange(songs.Take(50));
            var places = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < songs.Count; index++) places.TryAdd(songs[index].Id, index);
            if (taste != null && context.Actor?.EffectiveUserId is { } user)
            {
                try
                {
                    using (RequestTiming.Current?.Stage("rank")) songs = await taste.RankAsync(user, songs, seedArtist, enough.Token).WaitAsync(enough.Token);
                }
                catch (OperationCanceledException) when (!IsCallerAbort()) { return; }
                catch (Exception) when (!IsCallerAbort()) { }
            }
            // The seed, offered again among its similar songs, is checked on its own, or left out by a radio that goes on after it.
            var offered = ArtistSpread.Order(songs.Take(50).Where(song => context.Policy?.Includes(song) != false &&
                (seedSong == null || song.Id != seedSong.Id)).ToArray(), song => song.Artist);
            var listed = await ListedAsync(offered);
            await Task.WhenAll(offered.Select(song => TakeWhenPlayableAsync(song, source, places[song.Id], listed.Contains(song.Id))));
        }

        async Task<MusicSearchEntry<TPayload>?> CheckSeedAsync(Song seed) =>
            await CheckAsync(seed, seedSlot, token, (await ListedAsync([seed])).Contains(seed.Id));

        // The songs search would list, in one check for a source's songs: their source streams to the listener now
        // and they aren't known not to play.
        async Task<IReadOnlySet<string>> ListedAsync(IReadOnlyList<Song> songs)
        {
            if (songs.Count == 0) return NoneListed;
            try
            {
                IReadOnlyList<Song>? listed;
                using (RequestTiming.Current?.Stage("playable"))
                    listed = await providers.ListPlayableSongsAsync(context, songs).WaitAsync(enough.Token);
                return listed is null ? NoneListed : listed.Select(song => song.Id).ToHashSet(StringComparer.Ordinal);
            }
            // Without the answer every song is checked in full.
            catch (Exception) when (!IsCallerAbort()) { return NoneListed; }
        }

        async Task TakeWhenPlayableAsync(Song song, int source, int index, bool listed)
        {
            // A song whose recording is already taken from an earlier place in the sources needs no check.
            lock (gate)
                if (taken.Any(other => Earlier(other, source, index) && SameRadioSong(other.Song, song))) return;
            MusicSearchEntry<TPayload>? row;
            try { row = await CheckAsync(song, checkSlots, enough.Token, listed); }
            // A check that fails or is no longer needed leaves the song out.
            catch (Exception) { return; }
            if (row != null && Take(song, row, source, index) && context.Actor?.EffectiveUserId != null)
                providers.RememberListedTrack(context, song.Id);
        }

        // Keeps one row per recording, the one earliest in the sources' order, so a copy of a song that doesn't play
        // still lets another copy in.
        bool Take(Song song, MusicSearchEntry<TPayload> row, int source, int index)
        {
            bool filled;
            lock (gate)
            {
                if (full || taken.Any(other => Earlier(other, source, index) && Same(other))) return false;
                taken.RemoveAll(Same);
                var at = taken.FindIndex(other => !Earlier(other, source, index));
                taken.Insert(at < 0 ? taken.Count : at, (source, index, song, row));
                filled = full = taken.Count >= limit;
            }
            if (filled) enough.Cancel();
            return true;

            bool Same((int Source, int Index, Song Song, MusicSearchEntry<TPayload> Row) other) =>
                SameRadioSong(other.Song, song) || row.Native != null && other.Row.Native?.Id == row.Native.Id;
        }

        static bool Earlier((int Source, int Index, Song Song, MusicSearchEntry<TPayload> Row) other, int source, int index) =>
            other.Source < source || other.Source == source && other.Index < index;

        // A song's row as the listener would see it, or null when it can't be played or the check could not finish.
        async Task<MusicSearchEntry<TPayload>?> CheckAsync(Song song, SemaphoreSlim slots, CancellationToken checking, bool listed = false)
        {
            await slots.WaitAsync(checking);
            try
            {
                IReadOnlyList<MusicSearchEntry<TPayload>> rows;
                using (RequestTiming.Current?.Stage("match")) rows = await projection.ProjectSongsAsync(context, [song], native, checking).WaitAsync(checking);
                var row = rows.FirstOrDefault();
                if (row == null) return null;
                if (row.Native == null && !listed)
                    using (RequestTiming.Current?.Stage("playable"))
                        if (!await providers.CanPlaySongAsync(context, song).WaitAsync(checking)) return null;
                return row;
            }
            finally { slots.Release(); }
        }
    }

    private static async Task<T?> ReadRadioSourceAsync<T>(Task<T> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return default; }
        catch (Exception) when (!token.IsCancellationRequested) { return default; }
    }

    // A mix has a song once: its clean and explicit versions, and its copies on two albums, are different recordings to
    // the services, but the same song to somebody listening. A live version or a remix says so in its title.
    private static bool SameRadioSong(Song left, Song right) => SameRadioRecording(left, right) ||
        FuzzyMatcher.NormalizeForMatching(left.Title) is { Length: > 0 } title && title == FuzzyMatcher.NormalizeForMatching(right.Title) &&
        FuzzyMatcher.SplitCredits(left.Artist).FirstOrDefault() is { } artist &&
        MusicCatalogMerge.LeadArtistMatches(right.Artist, FuzzyMatcher.NormalizeForMatching(artist));

    internal static bool SameRadioRecording(Song left, Song right) =>
        left.Id == right.Id || left.CanonicalRecordingId is { } recording && recording != Guid.Empty && recording == right.CanonicalRecordingId ||
        RadioIsrc(left.Isrc) is { } isrc && isrc == RadioIsrc(right.Isrc) ||
        MusicSearchService.MetadataRecordingsMatch(left, right);

    private static string? RadioIsrc(string? value)
    {
        var normalized = value?.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        return normalized?.Length == 12 ? normalized : null;
    }

    public void Dispose() => radioCache.Dispose();

    private sealed record CachedRadio(DateTimeOffset ExpiresAt, Song[] Songs, string? SeedArtist, Song? Seed, bool Failed,
        IReadOnlyList<string> Leads);
}
