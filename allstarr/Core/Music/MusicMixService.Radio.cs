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
    /// A radio from a service song, album or artist. A seed that search wouldn't list is resolved first, which can take
    /// seconds; with <paramref name="continuation"/> it is neither checked nor put first, and its copies are left out.
    /// A song that is already <paramref name="known"/> isn't asked for at its service, which may not answer or not have it.
    /// The answer says whether it is complete, so nothing keeps a radio that was cut short.
    /// </summary>
    public async Task<MusicRadio<TPayload>> RadioAsync<TPayload>(
        ProtocolExecutionContext context, string providerId, string resourceType, string externalId,
        string publicId, int limit, INativeMusicSearch<TPayload> native, CancellationToken cancellationToken = default,
        bool continuation = false, Song? known = null)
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
        using var seedSlot = new SemaphoreSlim(1);
        using var checkSlots = new SemaphoreSlim(RadioChecks);
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(token);
        var run = new RadioRun<TPayload>
        {
            Context = context,
            Native = native,
            Projection = musicSearch ?? new MusicSearchService(providers),
            ProviderId = providerId,
            ExternalId = externalId,
            PublicId = publicId,
            Limit = limit,
            Continuation = continuation,
            SeedSong = known,
            Clock = clock,
            Started = started,
            Deadline = deadline,
            Budget = budgetDuration,
            Caller = cancellationToken,
            Timeout = timeout,
            Token = token,
            Enough = enough,
            SeedSlot = seedSlot,
            CheckSlots = checkSlots
        };
        string? cacheKey = null;
        var cached = false;
        try
        {
            if (effectivePolicies != null)
                run.Context = run.Context with
                {
                    Policy = await (run.Context.Actor?.EffectiveUserId is { } user
                    ? effectivePolicies.ResolveForUserAsync(user, token) : effectivePolicies.ResolveAsync(token)).WaitAsync(token)
                };
            cacheKey = JsonSerializer.Serialize(new
            {
                run.Context.Protocol,
                run.Context.BackendInstanceId,
                run.Context.VerifiedBackendPrincipalId,
                run.Context.Actor,
                run.Context.Policy,
                providerId,
                resourceType,
                externalId,
                publicId,
                limit
            });
            if (radioCache.TryGetValue<CachedRadio>(cacheKey, out var previous) && previous!.ExpiresAt > clock.GetUtcNow())
            {
                cached = true;
                await RepeatAsync(run, previous);
            }
            else if (!await FindSongsAsync(run, resourceType)) return new([], false);
        }
        catch (OperationCanceledException) when (!run.IsCallerAbort())
        {
            run.BudgetCanceled = true;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger?.LogInformation("A radio could not read what it starts from at {ProviderId} ({ErrorType})", providerId, error.GetType().Name);
            run.Failed = true;
        }

        var accepted = run.Taken.Select(item => item.Song).ToList();
        var result = run.Taken.Select(item => item.Row).ToList();
        if (run.SeedCheck != null && run.SeedSong != null) await LeadWithSeedAsync(run, accepted, result, run.SeedSong, run.SeedCheck);
        // A radio that goes on after the seed leaves out every copy of it, as leading with it would have.
        if (run.Continuation && run.SeedSong != null)
            for (var index = accepted.Count - 1; index >= 0; index--)
                if (SameRadioSong(accepted[index], run.SeedSong))
                {
                    accepted.RemoveAt(index);
                    result.RemoveAt(index);
                }

        if (run.IsCallerAbort())
        {
            caller.Token.ThrowIfCancellationRequested();
        }

        if (!cached && cacheKey != null && run.Candidates.Count > 0 && (run.Full || !run.CutShort))
            radioCache.Set(cacheKey, new CachedRadio(run.Clock.GetUtcNow().AddMinutes(1), run.Candidates.ToArray(), run.SeedArtist, run.SeedSong, run.Failed, run.Leads),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
        return await OrderAsync(run, accepted, result);
    }

    /// <summary>One radio being put together: what it starts from, its time budget, and the songs taken so far.</summary>
    private sealed class RadioRun<TPayload>
    {
        public required ProtocolExecutionContext Context { get; set; }
        public required INativeMusicSearch<TPayload> Native { get; init; }
        public required MusicSearchService Projection { get; init; }
        public required string ProviderId { get; init; }
        public required string ExternalId { get; init; }
        public required string PublicId { get; init; }
        public required int Limit { get; init; }
        public required bool Continuation { get; init; }
        public required TimeProvider Clock { get; init; }
        public required long Started { get; init; }
        public required DateTimeOffset Deadline { get; init; }
        public required TimeSpan Budget { get; init; }
        public required CancellationToken Caller { get; init; }
        public required CancellationTokenSource Timeout { get; init; }
        public required CancellationToken Token { get; init; }
        // Ends the reads and checks once the list is full or the answer goes out.
        public required CancellationTokenSource Enough { get; init; }
        public required SemaphoreSlim SeedSlot { get; init; }
        public required SemaphoreSlim CheckSlots { get; init; }

        public string? SeedArtist { get; set; }
        public Song? SeedSong { get; set; }
        public Task<MusicSearchEntry<TPayload>?>? SeedCheck { get; set; }
        // What the mix starts from stays in front, the song itself or some of the album's; taste orders what follows.
        public IReadOnlyList<string> Leads { get; set; } = [];
        public List<Song> Candidates { get; } = [];
        // Every source's songs are checked as they arrive, a few at a time, and kept in the sources' order: the
        // service's own similar songs first, then each suggestion in turn.
        public object Gate { get; } = new();
        public List<(int Source, int Index, Song Song, MusicSearchEntry<TPayload> Row)> Taken { get; } = [];

        public bool Full { get; private set; }
        // A source the budget cut off. The list is then not remembered, so the source is asked again next time.
        public bool CutShort { get; set; }
        // The service's own songs could not be read. The songs others found are still remembered for a minute.
        public bool Failed { get; set; }
        public bool BudgetCanceled { get; set; }

        // The budget's own timer counts as well as the clock, because it can fire just before the deadline.
        public bool IsOver => Timeout.IsCancellationRequested || Clock.GetUtcNow() >= Deadline;

        // The budget's token ends a moment before the one linked to it, so a source that stops with it can answer in between.
        public bool HasEnded => Enough.IsCancellationRequested || Token.IsCancellationRequested;

        public bool IsCallerAbort() => Caller.IsCancellationRequested || Context.CancellationToken.IsCancellationRequested && !IsOver;

        // A full list is complete whatever was still being read; any other needs every read to have answered in time.
        public bool IsComplete() => !BudgetCanceled && !Failed && (Full || !CutShort && !IsOver);

        // The artists already heard when the spread songs begin: the ones in front, or the song autoplay goes on after.
        public string?[] Before(IEnumerable<Song> front) =>
            [.. (Continuation && SeedSong != null ? new[] { SeedSong } : []).Concat(front).Select(song => song.Artist)];

        // Keeps one row per recording, the one earliest in the sources' order, so a copy of a song that doesn't play
        // still lets another copy in.
        public bool Take(Song song, MusicSearchEntry<TPayload> row, int source, int index)
        {
            bool filled;
            lock (Gate)
            {
                if (Full || Taken.Any(other => Earlier(other, source, index) && Same(other))) return false;
                Taken.RemoveAll(Same);
                var at = Taken.FindIndex(other => !Earlier(other, source, index));
                Taken.Insert(at < 0 ? Taken.Count : at, (source, index, song, row));
                filled = Full = Taken.Count >= Limit;
            }
            if (filled) Enough.Cancel();
            return true;

            bool Same((int Source, int Index, Song Song, MusicSearchEntry<TPayload> Row) other) =>
                SameRadioSong(other.Song, song) || row.Native != null && other.Row.Native?.Id == row.Native.Id;
        }

        public bool IsTaken(Song song, int source, int index)
        {
            lock (Gate) return Taken.Any(other => Earlier(other, source, index) && SameRadioSong(other.Song, song));
        }

        private static bool Earlier((int Source, int Index, Song Song, MusicSearchEntry<TPayload> Row) other, int source, int index) =>
            other.Source < source || other.Source == source && other.Index < index;
    }

    // Checks the songs of a radio made less than a minute ago again, in the order they had.
    private async Task RepeatAsync<TPayload>(RadioRun<TPayload> run, CachedRadio previous)
    {
        run.SeedArtist = previous.SeedArtist;
        run.Failed = previous.Failed;
        run.Leads = previous.Leads;
        if (run.Continuation) run.SeedSong = previous.Seed;
        var starts = run.Leads.Select(id => Array.Find(previous.Songs, song => song.Id == id)).OfType<Song>().ToArray();
        await GatherAsync(run, [OfferAsync(run, starts, -1),
            .. previous.Songs.Except(starts).Chunk(50).Select((batch, index) => OfferAsync(run, batch, index))]);
    }

    // Reads the radio's songs from the services; false when nothing is known by that id.
    private async Task<bool> FindSongsAsync<TPayload>(RadioRun<TPayload> run, string resourceType)
    {
        if (resourceType == "song")
        {
            var seed = run.SeedSong;
            if (seed == null)
                using (RequestTiming.Current?.Stage("sources")) seed = await providers.GetSongAsync(run.Context, run.ProviderId, run.ExternalId).WaitAsync(run.Token);
            if (seed == null) return false;
            run.SeedArtist = seed.Artist;
            run.SeedSong = seed;
            // The song the radio starts from still leads, and only when it plays; but its check, which for a download
            // source resolves a stream and could use the whole budget, runs alongside the other songs' reads.
            if (!run.Continuation)
            {
                run.Candidates.Add(seed);
                run.Leads = [seed.Id];
                run.SeedCheck = run.Context.Policy?.Includes(seed) == false ? Task.FromResult<MusicSearchEntry<TPayload>?>(null)
                    : CheckSeedAsync(run, seed);
            }
            // The service's own similar songs and the Last.fm, ListenBrainz or Deezer suggestions are read side by
            // side, so a slow or cooling-down source leaves the songs the others found rather than the seed alone.
            await GatherAsync(run, run.ExternalId.Length == 0 ? Task.CompletedTask : AddSimilarAsync(run, run.ProviderId, run.ExternalId, 0),
                AddSuggestedAsync(run, seed, 1));
        }
        else if (resourceType == "album")
        {
            Album? album;
            using (RequestTiming.Current?.Stage("sources")) album = await providers.GetAlbumAsync(run.Context, run.ProviderId, run.ExternalId).WaitAsync(run.Token);
            if (album == null) return false;
            run.SeedArtist = album.Artist;
            await GatherAsync(run, AddAlbumAsync(run, album));
        }
        else if (resourceType == "artist")
        {
            var seed = await providers.GetArtistAsync(run.Context, run.ProviderId, run.ExternalId).WaitAsync(run.Token);
            if (seed == null) return false;
            await GatherAsync(run, AddArtistAsync(run));
        }
        return true;
    }

    private async Task<MusicRadio<TPayload>> OrderAsync<TPayload>(RadioRun<TPayload> run, List<Song> accepted, List<MusicSearchEntry<TPayload>> result)
    {
        if (taste != null && run.Context.Actor?.EffectiveUserId is { } listener && accepted.Count > 0)
        {
            try
            {
                if (!run.BudgetCanceled && !run.IsOver)
                {
                    var front = run.Leads.Select(id => accepted.Find(song => song.Id == id)).OfType<Song>().ToArray();
                    var ranked = await taste.RankAsync(listener, accepted.Where(song => !front.Contains(song)).ToArray(), run.SeedArtist, run.Token);
                    return new(front.Concat(ArtistSpread.Order(ranked, song => song.Artist, run.Before(front))).Select(song =>
                    {
                        var row = result[accepted.FindIndex(item => item.Id == song.Id)];
                        return row with { TasteReason = song.TasteReason, Song = row.Song?.WithTasteReason(song.TasteReason) };
                    }).ToArray(), run.IsComplete());
                }
            }
            catch (OperationCanceledException) when (!run.IsCallerAbort())
            {
                run.BudgetCanceled = true;
            }
            catch (Exception) { }
        }

        if (run.BudgetCanceled || run.IsOver)
        {
            var elapsed = run.Clock.GetElapsedTime(run.Started);
            logger?.LogInformation("Instant mix for external song {ItemId} timed out after {ElapsedMilliseconds} ms; returning {SongCount} songs",
                run.PublicId, (long)elapsed.TotalMilliseconds, result.Count);
        }

        var led = run.Leads.Select(id => accepted.FindIndex(song => song.Id == id)).Where(index => index >= 0).ToArray();
        return new(led.Concat(ArtistSpread.Order(Enumerable.Range(0, accepted.Count).Except(led).ToArray(), index => accepted[index].Artist,
            run.Before(led.Select(index => accepted[index])))).Select(index => result[index]).ToArray(), run.IsComplete());
    }

    // The seed goes first once its check says it plays, in place of any copy of it already taken, and the list keeps
    // its limit.
    private async Task LeadWithSeedAsync<TPayload>(RadioRun<TPayload> run, List<Song> accepted, List<MusicSearchEntry<TPayload>> result,
        Song seed, Task<MusicSearchEntry<TPayload>?> check)
    {
        MusicSearchEntry<TPayload>? row;
        if (check.IsCompletedSuccessfully) row = check.Result;
        else
        {
            try { row = await check.WaitAsync(run.Token); }
            catch (OperationCanceledException) when (!run.IsCallerAbort()) { run.BudgetCanceled = true; return; }
            catch (Exception) when (!run.Token.IsCancellationRequested) { return; }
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
        if (result.Count > run.Limit)
        {
            accepted.RemoveAt(accepted.Count - 1);
            result.RemoveAt(result.Count - 1);
        }
        if (run.Context.Actor?.EffectiveUserId != null) providers.RememberListedTrack(run.Context, seed.Id);
    }

    // Waits for the reads until they are done, the list is full or the budget ends; the songs already checked by
    // then are the answer. Nothing is changed once this returns.
    private static async Task GatherAsync<TPayload>(RadioRun<TPayload> run, params Task[] reads)
    {
        try { await Task.WhenAll(reads).WaitAsync(run.Enough.Token); }
        catch (OperationCanceledException) when (!run.IsCallerAbort()) { }
        finally
        {
            await run.Enough.CancelAsync();
            try { await Task.WhenAll(reads); }
            catch (Exception) { }
        }
    }

    private async Task AddSimilarAsync<TPayload>(RadioRun<TPayload> run, string songProvider, string songId, int source)
    {
        IReadOnlyList<Song> similar;
        using (RequestTiming.Current?.Stage("sources"))
            similar = await ReadSourceAsync(run, providers.GetSimilarSongsAsync(run.Context, songProvider, songId, run.Limit), main: true) ?? [];
        await OfferAsync(run, similar, source);
    }

    // A few of the album's songs lead, the same ones each time, then the songs similar to the first of them. The rest
    // of the album fills a list those left short, or one whose similar songs are still missing at half time.
    private async Task AddAlbumAsync<TPayload>(RadioRun<TPayload> run, Album album)
    {
        var songs = album.Songs.OrderBy(song => StableOrder(run.PublicId, song.Id), StringComparer.Ordinal).ToArray();
        run.Leads = songs.Take(AlbumLeads).Select(song => song.Id).ToArray();
        var found = new List<Task> { OfferAsync(run, songs.Take(AlbumLeads).ToArray(), 0) };
        if (songs.FirstOrDefault(song => !string.IsNullOrWhiteSpace(song.ExternalId)) is { } lead)
        {
            found.Add(AddSimilarAsync(run, lead.ExternalProvider ?? run.ProviderId, lead.ExternalId!, 1));
            found.Add(AddSuggestedAsync(run, lead, 2));
        }
        var others = Task.WhenAll(found);
        await Task.WhenAny(others, Task.Delay(run.Budget / 2, run.Clock, run.Enough.Token));
        await Task.WhenAll(others, OfferAsync(run, songs.Skip(AlbumLeads).ToArray(), int.MaxValue));
    }

    private async Task AddSuggestedAsync<TPayload>(RadioRun<TPayload> run, Song seed, int first)
    {
        if (similarSongs == null) return;
        IReadOnlyList<SimilarTrackSuggestion> suggestions;
        try
        {
            using (RequestTiming.Current?.Stage("sources"))
                suggestions = (await similarSongs.FindAsync(run.Context, seed.Artist, seed.Title, seed.Id,
                    Math.Min(run.Limit, RadioLookups), run.Enough.Token).WaitAsync(run.Enough.Token)).Suggestions;
        }
        catch (OperationCanceledException) when (run.HasEnded && !run.IsCallerAbort()) { run.CutShort = true; return; }
        catch (Exception) when (!run.IsCallerAbort()) { run.Failed = true; return; }
        if (suggestions.Count == 0) return;
        var preferred = await FirstSourceAsync(run);
        // The suggestions are looked up a few at a time, and each one's songs are checked as soon as it is found.
        using var lookupSlots = new SemaphoreSlim(LookupsAtOnce);
        await Task.WhenAll(suggestions.Select(async (suggestion, index) =>
        {
            try { await lookupSlots.WaitAsync(run.Enough.Token); }
            catch (OperationCanceledException) { run.CutShort = true; return; }
            IReadOnlyList<Song>? found;
            try
            {
                using (RequestTiming.Current?.Stage("sources"))
                    found = await ReadSourceAsync(run, LookUpAsync(run, suggestion, preferred));
            }
            finally { lookupSlots.Release(); }
            await OfferAsync(run, found ?? [], first + index);
        }));
    }

    // The copies of one suggested song. The listener's first source usually has it, so the others are asked only when it
    // doesn't or takes too long. They answer soon after one has the song, as an app's search box does.
    private async Task<IReadOnlyList<Song>> LookUpAsync<TPayload>(RadioRun<TPayload> run, SimilarTrackSuggestion suggestion, string? preferred)
    {
        var name = $"{suggestion.Artist} {suggestion.Title}";
        var artist = FuzzyMatcher.NormalizeForMatching(suggestion.Artist);
        var title = FuzzyMatcher.NormalizeForMatching(suggestion.Title);
        if (preferred != null)
        {
            var asked = ReadRadioSourceAsync(providers.SearchAsync(run.Context, name, 3, 0, 0, preferred), run.Enough.Token);
            if (await Task.WhenAny(asked, Task.Delay(FirstSourceWait, run.Clock, run.Enough.Token)) == asked && Copies(await asked) is { Length: > 0 } there)
                return there;
        }
        run.Enough.Token.ThrowIfCancellationRequested();
        Task<allstarr.Models.Search.SearchResult> searching;
        using (ProtocolProviderGateway.AnswerAppBy(AppSearchAnswer.Start(Task.FromResult(false), LookupWait, run.Clock, run.Enough.Token)))
            searching = providers.SearchAsync(run.Context, name, 3, 0, 0);
        return Copies(await searching);

        Song[] Copies(allstarr.Models.Search.SearchResult? result) => result?.Songs.Where(song =>
            MusicCatalogMerge.LeadArtistMatches(song.Artist, artist) && FuzzyMatcher.NormalizeForMatching(song.Title) == title).ToArray() ?? [];
    }

    // The first source in the listener's search order that can be read and played now.
    private async Task<string?> FirstSourceAsync<TPayload>(RadioRun<TPayload> run)
    {
        try { return (await providers.GetAlbumSourcesAsync(run.Context).WaitAsync(run.Enough.Token))?.FirstOrDefault(source => source.Available)?.ProviderId; }
        // Without it every source is asked.
        catch (Exception) { return null; }
    }

    private async Task AddArtistAsync<TPayload>(RadioRun<TPayload> run)
    {
        var relating = ReadSourceAsync(run, providers.GetSimilarArtistsAsync(run.Context, run.ProviderId, run.ExternalId, 5));
        var own = (await ReadSourceAsync(run, providers.GetArtistTracksAsync(run.Context, run.ProviderId, run.ExternalId), main: true) ?? []).Take(10).ToArray();
        // A short radio is full after its first songs, so each artist offers only a share of it.
        var share = Math.Clamp(run.Limit / 5, 3, 10);
        var lead = own.FirstOrDefault(song => !string.IsNullOrWhiteSpace(song.ExternalId));
        if (lead != null) run.Leads = [lead.Id];
        var found = new List<Task> { OfferAsync(run, own.Take(share).ToArray(), 0) };
        var related = (await relating ?? []).Take(5)
            .Where(artist => !string.IsNullOrWhiteSpace(artist.ExternalId) && !string.IsNullOrWhiteSpace(artist.ExternalProvider)).ToArray();
        if (run.HasEnded) run.CutShort = true;
        else if (related.Length > 0) found.AddRange(related.Select((artist, index) => AddRelatedAsync(run, artist, index + 1, share)));
        // Not every service names similar artists. The mix goes on like one from the artist's first song then.
        else if (lead != null)
        {
            found.Add(AddSimilarAsync(run, lead.ExternalProvider ?? run.ProviderId, lead.ExternalId!, 1));
            found.Add(AddSuggestedAsync(run, lead, 2));
        }
        if (own.Length <= share) { await Task.WhenAll(found); return; }
        // The artist's other songs fill what those left open, or a list whose related songs are still missing at half time.
        var others = Task.WhenAll(found);
        await Task.WhenAny(others, Task.Delay(run.Budget / 2, run.Clock, run.Enough.Token));
        await Task.WhenAll(others, OfferAsync(run, own.Skip(share).ToArray(), int.MaxValue));
    }

    private async Task AddRelatedAsync<TPayload>(RadioRun<TPayload> run, Artist artist, int source, int share) =>
        await OfferAsync(run, (await ReadSourceAsync(run, providers.GetArtistTracksAsync(run.Context, artist.ExternalProvider!, artist.ExternalId!)) ?? [])
            .Take(share).ToArray(), source);

    // A source's answer, or nothing once the reads end. A source that had not answered by then marks the list short,
    // also when it stopped because the reads ended; the main source failing on its own marks the radio failed.
    private static async Task<T?> ReadSourceAsync<TPayload, T>(RadioRun<TPayload> run, Task<T> read, bool main = false)
    {
        var value = await ReadRadioSourceAsync(read, run.Enough.Token);
        if (!read.IsCompletedSuccessfully)
        {
            if (run.HasEnded) run.CutShort = true;
            else if (main) run.Failed = true;
        }
        return value;
    }

    // One source's songs, each checked and taken when it plays. Taste and the spread of artists decide which are
    // checked first, so a list that fills up early has them; each keeps its place in the source, which the final
    // order weighs against taste.
    private async Task OfferAsync<TPayload>(RadioRun<TPayload> run, IReadOnlyList<Song> songs, int source)
    {
        if (songs.Count == 0) return;
        if (run.HasEnded) { run.CutShort = true; return; }
        lock (run.Gate) run.Candidates.AddRange(songs.Take(50));
        var places = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < songs.Count; index++) places.TryAdd(songs[index].Id, index);
        if (taste != null && run.Context.Actor?.EffectiveUserId is { } user)
        {
            try
            {
                using (RequestTiming.Current?.Stage("rank")) songs = await taste.RankAsync(user, songs, run.SeedArtist, run.Enough.Token).WaitAsync(run.Enough.Token);
            }
            catch (OperationCanceledException) when (!run.IsCallerAbort()) { return; }
            catch (Exception) when (!run.IsCallerAbort()) { }
        }
        // The seed, offered again among its similar songs, is checked on its own, or left out by a radio that goes on after it.
        var offered = ArtistSpread.Order(songs.Take(50).Where(song => run.Context.Policy?.Includes(song) != false &&
            (run.SeedSong == null || song.Id != run.SeedSong.Id)).ToArray(), song => song.Artist);
        var listed = await ListedAsync(run, offered);
        await Task.WhenAll(offered.Select(song => TakeWhenPlayableAsync(run, song, source, places[song.Id], listed.Contains(song.Id))));
    }

    private async Task<MusicSearchEntry<TPayload>?> CheckSeedAsync<TPayload>(RadioRun<TPayload> run, Song seed) =>
        await CheckAsync(run, seed, run.SeedSlot, run.Token, (await ListedAsync(run, [seed])).Contains(seed.Id));

    // The songs search would list, in one check for a source's songs: their source streams to the listener now
    // and they aren't known not to play.
    private async Task<IReadOnlySet<string>> ListedAsync<TPayload>(RadioRun<TPayload> run, IReadOnlyList<Song> songs)
    {
        if (songs.Count == 0) return NoneListed;
        try
        {
            IReadOnlyList<Song>? listed;
            using (RequestTiming.Current?.Stage("playable"))
                listed = await providers.ListPlayableSongsAsync(run.Context, songs).WaitAsync(run.Enough.Token);
            return listed is null ? NoneListed : listed.Select(song => song.Id).ToHashSet(StringComparer.Ordinal);
        }
        // Without the answer every song is checked in full.
        catch (Exception) when (!run.IsCallerAbort()) { return NoneListed; }
    }

    private async Task TakeWhenPlayableAsync<TPayload>(RadioRun<TPayload> run, Song song, int source, int index, bool listed)
    {
        // A song whose recording is already taken from an earlier place in the sources needs no check.
        if (run.IsTaken(song, source, index)) return;
        MusicSearchEntry<TPayload>? row;
        try { row = await CheckAsync(run, song, run.CheckSlots, run.Enough.Token, listed); }
        // A check that fails or is no longer needed leaves the song out.
        catch (Exception) { return; }
        if (row != null && run.Take(song, row, source, index) && run.Context.Actor?.EffectiveUserId != null)
            providers.RememberListedTrack(run.Context, song.Id);
    }

    // A song's row as the listener would see it, or null when it can't be played or the check could not finish.
    private async Task<MusicSearchEntry<TPayload>?> CheckAsync<TPayload>(RadioRun<TPayload> run, Song song, SemaphoreSlim slots,
        CancellationToken checking, bool listed = false)
    {
        await slots.WaitAsync(checking);
        try
        {
            IReadOnlyList<MusicSearchEntry<TPayload>> rows;
            using (RequestTiming.Current?.Stage("match")) rows = await run.Projection.ProjectSongsAsync(run.Context, [song], run.Native, checking).WaitAsync(checking);
            var row = rows.FirstOrDefault();
            if (row == null) return null;
            if (row.Native == null && !listed)
                using (RequestTiming.Current?.Stage("playable"))
                    if (!await providers.CanPlaySongAsync(run.Context, song).WaitAsync(checking)) return null;
            return row;
        }
        finally { slots.Release(); }
    }

    private static async Task<T?> ReadRadioSourceAsync<T>(Task<T> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return default; }
        catch (Exception) when (!token.IsCancellationRequested) { return default; }
    }

    // A mix has a song once: its clean and explicit versions, and its copies on two albums, are different recordings to
    // the services, but the same song to somebody listening. A live version or a remix says so in its title.
    internal static bool SameRadioSong(Song left, Song right) => SameRadioRecording(left, right) ||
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
