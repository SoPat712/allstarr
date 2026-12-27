using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using Microsoft.AspNetCore.WebUtilities;
using System.Globalization;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Continues a track through the existing mix sources, retaining the page when a later source times out. A library song
/// gets the same service radio, similar songs and taste ranking as a service song through the service copy of its
/// recording, with the library's own mix blended in; the listener's other recent songs raise the songs near all of them.
/// </summary>
public sealed class V2AutoplayReader(V2TrackReader tracks, MusicMixService mixes, IProtocolProviderGateway providers,
    JellyfinProxyService jellyfin, IEffectiveProviderPolicyResolver policies, TimeProvider clock, ILogger<V2AutoplayReader> logger,
    ListeningLibraries? libraries = null, AutoplaySeedRoutes? routes = null, TasteService? taste = null)
{
    private const int SourceLimit = 200;
    private const int MaximumSeen = 200;
    private const int NeighbourLimit = 50;
    private const int SharedLimit = 10;
    internal const int MaximumSeeds = 3;
    internal const int MaximumExcluded = 200;
    // A page waits until this long after its request came in for a service: a service song's radio, a library song's
    // service radio or similar songs, and the similar songs of the listener's other recent songs, all at once. A slow
    // service never holds back the library's own mix or the seed's other sources.
    private static readonly TimeSpan FirstAnswer = TimeSpan.FromSeconds(1.25);
    // A lookup the page stopped waiting for goes on this long in the background, so the next page has its answer.
    private static readonly TimeSpan BackgroundBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan NeighboursKept = TimeSpan.FromMinutes(10);
    // A list that was cut short, that a service failed to give or that came back empty is asked again this soon. It is
    // kept that long so pages don't wait on a service that just failed again and again.
    private static readonly TimeSpan ShortKept = TimeSpan.FromMinutes(1);
    // The sources of a page whose seed was slow to read still get this long, so such a page never passes them by unasked.
    private static readonly TimeSpan LeastForSources = TimeSpan.FromMilliseconds(500);
    // How long before the page stops waiting for its sources it goes on without the library's own list.
    private static readonly TimeSpan LibraryReserve = TimeSpan.FromMilliseconds(200);
    // What a page keeps back before AnswerBy to shape the songs its sources found.
    private static readonly TimeSpan RenderReserve = TimeSpan.FromMilliseconds(750);
    // A page answers this long after its request came in at the latest, with the songs that are ready by then.
    private static readonly TimeSpan AnswerBy = TimeSpan.FromSeconds(2.5);
    private static readonly object Late = new();
    private static readonly JsonSerializerOptions CursorJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal sealed record Cursor(string Seed, int Source, int Offset, string[] Seen);

    // What the page's lookups tell it: when the services' first answer is due, whether a list it uses was finished
    // after an earlier page had gone on without it, and the earliest source whose lookup this page went on without.
    private sealed class Arrivals
    {
        private int pending = int.MaxValue;

        public DateTimeOffset FirstBy { get; init; }

        public DateTimeOffset LibraryBy { get; init; }

        public bool Late { get; set; }

        public int? Pending => pending == int.MaxValue ? null : pending;

        public void Wait(int stage)
        {
            int current;
            do current = pending; while (stage < current && Interlocked.CompareExchange(ref pending, stage, current) != current);
        }
    }

    /// <summary>The listener's other recent songs, which raise their shared neighbours, and songs never to return.</summary>
    internal sealed record Hints(IReadOnlyList<string> Seeds, IReadOnlyList<string> Exclude)
    {
        public static readonly Hints None = new([], []);
    }

    /// <summary>A song a source suggested, with what it knows of the recording so several sources can be compared.</summary>
    internal sealed record Candidate(string Id, string? Title = null, string? Artist = null, string? Isrc = null);

    /// <summary>The songs near the listener's other recent songs, one key set per seed, and those songs' own keys.</summary>
    internal sealed record Neighbourhood(IReadOnlyList<IReadOnlySet<string>> Sets, IReadOnlyList<Candidate> Shared, IReadOnlySet<string> Seeds)
    {
        public static readonly Neighbourhood None = new([], [], new HashSet<string>());

        // One list per other recent song; library songs on two or more of them join a seed's list even when it missed them.
        public static Neighbourhood From(IReadOnlyList<IReadOnlyList<Candidate>> lists, IReadOnlySet<string> seeds)
        {
            var sets = lists.Select(list => (IReadOnlySet<string>)list.SelectMany(CandidateKeys).ToHashSet(StringComparer.Ordinal)).ToArray();
            var shared = lists.SelectMany(list => list).Where(candidate => !IsExternal(candidate.Id)).DistinctBy(candidate => candidate.Id)
                .Where(candidate => sets.Count(set => CandidateKeys(candidate).Any(set.Contains)) >= 2).Take(SharedLimit).ToArray();
            return new(sets, shared, seeds);
        }
    }

    internal static bool TryCursor(string id, string? value, out Cursor cursor)
    {
        cursor = new(id, 0, 0, []);
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out _)) return false;
        if (value == null) return true;
        if (value.Length is 0 or > 7600 || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.'))) return false;
        try
        {
            var parts = value.Split('.');
            if (parts.Length != 2) return false;
            var bytes = WebEncoders.Base64UrlDecode(parts[0]);
            if (WebEncoders.Base64UrlEncode(bytes) != parts[0] || Fingerprint(bytes) != parts[1]) return false;
            var read = JsonSerializer.Deserialize<Cursor>(bytes, CursorJson);
            if (read == null || read.Seed == null || !read.Seed.StartsWith("trk_", StringComparison.Ordinal) ||
                !V2Ids.TryDecode(read.Seed, V2IdKind.Track, out _) || read.Source is < 0 or > 3 || read.Offset is < 0 or >= SourceLimit ||
                read.Seen == null || read.Seen.Length is 0 or > MaximumSeen || read.Seen.Distinct(StringComparer.Ordinal).Count() != read.Seen.Length ||
                read.Seen.Any(key => key == null || key.Length != 22 || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))) ||
                !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(read, CursorJson))) return false;
            cursor = read;
            return true;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException) { return false; }
    }

    /// <summary>
    /// Reads the optional <c>seed</c> and <c>exclude</c> lists, each given as repeated values, comma-separated ids or
    /// both. False for an empty entry, an id that cannot be a song, or more than 3 seeds or 200 excluded ids.
    /// </summary>
    internal static bool TryHints(string id, IEnumerable<string?> seeds, IEnumerable<string?> exclude, out Hints hints)
    {
        hints = Hints.None;
        if (!TryList(seeds, MaximumSeeds, out var seedIds) || !TryList(exclude, MaximumExcluded, out var excluded)) return false;
        hints = seedIds.Length == 0 && excluded.Length == 0 ? Hints.None
            : new(seedIds.Where(seed => seed != id).ToArray(), excluded);
        return true;

        static bool TryList(IEnumerable<string?> values, int maximum, out string[] ids)
        {
            ids = values.OfType<string>().SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)).ToArray();
            if (ids.Any(item => item.Length == 0 || !V2Ids.TryDecode(item, V2IdKind.Track, out _))) return false;
            ids = ids.Distinct(StringComparer.Ordinal).ToArray();
            return ids.Length <= maximum;
        }
    }

    internal async Task<(V2AutoplayResponse Page, bool Partial)> ReadAsync(HttpContext http, ProtocolExecutionContext execution,
        V2Track seed, string source, Cursor cursor, int limit, Hints? hints = null, DateTimeOffset? requestStarted = null)
    {
        hints ??= Hints.None;
        // One clock for the whole page, started when the request came in: the services get until FirstAnswer, every
        // source until the render reserve before AnswerBy, and the page answers with what is ready by then.
        var started = requestStarted ?? clock.GetUtcNow();
        var deadline = started.AddSeconds(5);
        if (execution.Deadline < deadline) deadline = execution.Deadline;
        var answerBy = started + AnswerBy < deadline ? started + AnswerBy : deadline;
        var sourcesBy = answerBy - RenderReserve;
        var firstBy = started + FirstAnswer;
        var least = clock.GetUtcNow() + LeastForSources;
        if (sourcesBy < least)
        {
            sourcesBy = least < deadline ? least : deadline;
            firstBy = sourcesBy - LibraryReserve;
            if (answerBy < sourcesBy) answerBy = sourcesBy;
        }
        var arrivals = new Arrivals { FirstBy = firstBy < sourcesBy ? firstBy : sourcesBy, LibraryBy = sourcesBy - LibraryReserve };
        using var timeout = new CancellationTokenSource(Remaining(deadline), clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, execution.CancellationToken);
        using var neighbourStop = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        using var lookupStop = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        using var sourcesTimeout = new CancellationTokenSource(Remaining(sourcesBy), clock);
        using var sourcing = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, sourcesTimeout.Token);
        var context = Bounded(execution, deadline, caller.Token);
        var result = new List<V2Track>();
        var seen = cursor.Seen.ToHashSet(StringComparer.Ordinal);
        seen.UnionWith(Keys(seed));
        // The other seeds are never suggested either; excluded ids are matched however the client spelled them.
        var excluded = hints.Exclude.Concat(hints.Seeds).SelectMany(IdKeys).ToHashSet(StringComparer.Ordinal);
        var stage = cursor.Source;
        var offset = cursor.Offset;
        var partial = false;
        Task<Neighbourhood>? neighbours = null;
        Task neighboursRead = Task.CompletedTask;
        Neighbourhood? near = null;
        // Each source is asked once per page; a source asked ahead of its turn is read from here when the page gets to it.
        var lookups = new Task<IReadOnlyList<Candidate>>?[4];
        Task<IReadOnlyList<Candidate>> Lookup(int at)
        {
            var by = clock.GetUtcNow().AddSeconds(3);
            return lookups[at] ??= SourceAsync(http, Bounded(context, by < deadline ? by : deadline, lookupStop.Token), seed, source, at, arrivals);
        }
        try
        {
            context = context with { Policy = execution.Policy ?? await policies.ResolveForUserAsync(execution.RequireActor().EffectiveUserId!.Value, caller.Token).WaitAsync(caller.Token) };
            // Only the seed's radio and similar songs are reordered; the artist and album keep their own order.
            if (hints.Seeds.Count > 0 && stage < 2)
                (neighbours, neighboursRead) = Neighbours(http, Bounded(context, deadline, neighbourStop.Token), hints.Seeds, arrivals);
            // A service song's radio not worked out yet is the slow case: its similar songs and its artist are asked
            // beside it, so a page whose radio is late still has the seed's next sources ready.
            if (stage == 0 && IsExternal(source) && !RadioKnown(context, ServiceSource(seed, source)))
            {
                _ = Lookup(0);
                _ = Lookup(1);
                _ = Lookup(2);
            }
            while (stage < 4 && result.Count < limit && seen.Count <= MaximumSeen - 4)
            {
                // Past the time for sources, only a source that has already answered still adds songs, and once the page is
                // due it answers with the songs it has.
                var ready = lookups[stage] is { IsCompleted: true };
                if ((!ready && clock.GetUtcNow() >= sourcesBy) || (result.Count > 0 && clock.GetUtcNow() >= answerBy))
                {
                    partial = true;
                    break;
                }
                IReadOnlyList<string> ids;
                try
                {
                    var found = await Lookup(stage).WaitAsync(sourcing.Token);
                    if (stage < 2 && neighbours != null)
                    {
                        // The neighbours end by the first answer on their own.
                        near ??= await neighbours.WaitAsync(caller.Token);
                        found = Boost(found, near);
                    }
                    // Blending and moving songs up can put one artist's songs side by side again.
                    if (stage < 2) found = ArtistSpread.Order(found, candidate => candidate.Artist, [seed.Artists.FirstOrDefault()?.Name]);
                    // A list that has gained a service's songs since the last page reads from its top again; the songs
                    // that page returned are skipped as seen.
                    if (arrivals.Late && stage == cursor.Source) offset = 0;
                    arrivals.Late = false;
                    // Library songs come only from the libraries this listener chose; service songs are unaffected.
                    ids = found.Select(candidate => candidate.Id).ToArray();
                    if (libraries != null)
                        using (RequestTiming.Current?.Stage("owned"))
                            ids = await libraries.KeepChosenAsync(context, ids, caller.Token).WaitAsync(caller.Token);
                }
                catch (OperationCanceledException) when (!execution.CancellationToken.IsCancellationRequested)
                {
                    partial = true;
                    break;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger.LogWarning(error, "Autoplay source {Source} is unavailable", stage);
                    stage++;
                    offset = 0;
                    continue;
                }
                while (offset < ids.Count && result.Count < limit && seen.Count <= MaximumSeen - 4)
                {
                    // A page that has songs answers on time rather than shaping more of them.
                    if (result.Count > 0 && clock.GetUtcNow() >= answerBy)
                    {
                        partial = true;
                        break;
                    }
                    var chunk = ids.Skip(offset).Take(Math.Min(25, limit - result.Count + 4)).ToArray();
                    V2TracksResponse page;
                    // The other seeds are read by the same track reader, which is never used twice at once.
                    await neighboursRead.WaitAsync(caller.Token);
                    using (RequestTiming.Current?.Stage("render"))
                        page = await tracks.ReadAsync(http, context, chunk, false).WaitAsync(caller.Token);
                    foreach (var id in chunk)
                    {
                        if (result.Count >= limit || seen.Count > MaximumSeen - 4) break;
                        // Aliases retain every requested id, including ids merged into one returned track.
                        var track = page.Tracks.FirstOrDefault(track => track.Id == id || track.Aliases.Contains(id, StringComparer.Ordinal));
                        offset++;
                        if (track == null || excluded.Count > 0 && TrackKeys(track).Any(excluded.Contains)) continue;
                        var keys = Keys(track).ToArray();
                        if (keys.Any(seen.Contains) || near != null && keys.Any(near.Seeds.Contains)) continue;
                        seen.UnionWith(keys);
                        result.Add(track);
                    }
                }
                if (partial) break;
                if (offset >= ids.Count) { stage++; offset = 0; }
            }
        }
        catch (OperationCanceledException) when (!execution.CancellationToken.IsCancellationRequested) { partial = true; }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Autoplay page is incomplete");
            partial = true;
        }
        finally
        {
            // Neighbours and sources still being read are not needed once the page is done; lookups a page went on
            // without finish in the background on their own.
            await neighbourStop.CancelAsync();
            await lookupStop.CancelAsync();
            foreach (var read in new Task?[] { neighbours }.Concat(lookups).OfType<Task>())
            {
                try { await read; }
                catch (Exception error) when (error is OperationCanceledException or HttpRequestException) { }
                catch (Exception error) { logger.LogDebug("Autoplay stopped a source it no longer needed ({ErrorType})", error.GetType().Name); }
            }
        }
        execution.CancellationToken.ThrowIfCancellationRequested();
        // A service lookup this page went on without is read from its top on the next page, before the sources the
        // page moved on to; the songs this page returned are skipped there as seen.
        var waiting = arrivals.Pending;
        if (waiting < stage)
        {
            stage = waiting.Value;
            offset = 0;
        }
        // A page that ran out of time without a single song moves past the source that held it, so a source that never
        // answers in time cannot keep returning empty pages that each point back at it. A lookup that goes on in the
        // background is the exception: it answers within its own budget, and the next page reads it. So is a source this
        // page never came to ask.
        if (partial && lookups[cursor.Source] != null && result.Count == 0 && stage == cursor.Source && offset == cursor.Offset && stage < 4 && waiting != stage)
        {
            stage++;
            offset = 0;
        }
        var next = stage < 4 && offset < SourceLimit && seen.Count <= MaximumSeen - 4
            ? Encode(new(Identity(seed), stage, offset, seen.Order(StringComparer.Ordinal).ToArray())) : null;
        return (new(result, next), partial);
    }

    // A library song with a service copy is radioed through that copy.
    private static string ServiceSource(V2Track seed, string source) =>
        LocalLibraryService.ParseExternalResource(source).provider == "allstarr" && ServiceOf(seed, source) is { } copy ? copy.Id : source;

    private static string RadioKey(Guid user, string source) => $"radio:{user:N}:{source}";

    private bool RadioKnown(ProtocolExecutionContext context, string source) =>
        routes == null || context.Actor?.EffectiveUserId is not { } user || routes.TryRemembered(RadioKey(user, source), out Candidate[] _);

    private async Task<IReadOnlyList<Candidate>> SourceAsync(HttpContext http, ProtocolExecutionContext context, V2Track seed, string source, int stage,
        Arrivals arrivals)
    {
        source = ServiceSource(seed, source);
        var parsed = LocalLibraryService.ParseExternalResource(source);
        if (parsed.isExternal)
        {
            using var timed = RequestTiming.Current?.Stage(stage == 0 ? "radio" : "similar");
            if (stage == 0) return await ServiceRadioAsync(http.Request.Headers, context, parsed.provider!, parsed.externalId!, source, arrivals);
            if (stage == 1) return await SimilarAsync(context, parsed.provider!, parsed.externalId!, source);
        }
        if (stage < 2) return await LibraryMixAsync(http, context, seed, source, stage, arrivals);
        var reference = stage == 2 ? seed.Artists.FirstOrDefault(artist => artist.Id != null)?.Id : seed.Album?.Id;
        if (!V2Ids.TryDecode(reference, stage == 2 ? V2IdKind.Artist : V2IdKind.Album, out var decoded) || decoded.Source == null) return [];
        var related = LocalLibraryService.ParseExternalResource(decoded.Source);
        if (related.isExternal)
        {
            var songs = stage == 2 ? await providers.GetArtistTracksAsync(context, related.provider!, related.externalId!).WaitAsync(context.CancellationToken)
                : (await providers.GetAlbumAsync(context, related.provider!, related.externalId!).WaitAsync(context.CancellationToken))?.Songs ?? [];
            return songs.Where(song => context.Policy?.Includes(song) != false).Take(SourceLimit).Select(FromSong).ToArray();
        }
        return await NativeCandidatesAsync(http, context, JellyfinItemRoutes.Items(context.VerifiedBackendPrincipalId),
            new()
            {
                [stage == 2 ? "artistIds" : "parentId"] = decoded.Source,
                ["includeItemTypes"] = "Audio",
                ["recursive"] = "true",
                ["limit"] = SourceLimit.ToString(CultureInfo.InvariantCulture),
                ["sortBy"] = stage == 2 ? "SortName" : "ParentIndexNumber,IndexNumber",
                ["sortOrder"] = "Ascending"
            });
    }

    // A service song's radio is worked out once per listener and song and kept for the following pages. A page waits
    // for it until the first answer is due; a radio not back by then is finished in the background and read next page.
    private Task<IReadOnlyList<Candidate>> ServiceRadioAsync(IHeaderDictionary headers, ProtocolExecutionContext context, string provider,
        string externalId, string publicId, Arrivals arrivals)
    {
        if (routes == null || context.Actor?.EffectiveUserId is not { } user)
            return Songs(RadioAsync(headers, Bounded(context, arrivals.FirstBy, context.CancellationToken), provider, externalId, publicId));
        var key = RadioKey(user, publicId);
        if (routes.TryRemembered(key, out Candidate[] known))
        {
            arrivals.Late |= Arrived(key);
            return Task.FromResult<IReadOnlyList<Candidate>>(known);
        }
        var copy = Copy(headers);
        var running = routes.Continue(key, async () =>
        {
            var budget = clock.GetUtcNow().Add(BackgroundBudget);
            try
            {
                // The radio keeps what it gathered when its budget runs out or its service fails, and says so.
                var (found, complete) = await RadioAsync(copy, Bounded(context, budget, CancellationToken.None), provider, externalId, publicId);
                routes.Remember(key, found, Kept(found, complete));
                return found;
            }
            catch (Exception error)
            {
                logger.LogInformation("Autoplay could not read a service song's radio ({ErrorType})", error.GetType().Name);
                routes.Remember(key, Array.Empty<Candidate>(), ShortKept);
                return [];
            }
        });
        return WaitBrieflyAsync(key, 0, running, context, arrivals, arrivals.FirstBy);

        static async Task<IReadOnlyList<Candidate>> Songs(Task<(Candidate[] Found, bool Complete)> radio) => (await radio).Found;
    }

    private static TimeSpan Kept(Candidate[] found, bool complete) => complete && found.Length > 0 ? NeighboursKept : ShortKept;

    // Waits for a lookup that goes on in the background until the page has to go on (due). One not back by then
    // marks the list late, so the page that later reads it starts it from its top, and the page goes on without it.
    private async Task<IReadOnlyList<Candidate>> WaitBrieflyAsync(string key, int stage, Task<Candidate[]> running, ProtocolExecutionContext context,
        Arrivals arrivals, DateTimeOffset due)
    {
        var answerBy = context.Deadline < due ? context.Deadline : due;
        using var timeout = new CancellationTokenSource(Remaining(answerBy), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeout.Token);
        try
        {
            // A page that joins a lookup an earlier page gave up on also reads the list from its top.
            var result = await running.WaitAsync(stop.Token);
            arrivals.Late |= Arrived(key);
            return result;
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            routes!.Remember(key + ":late", Late, NeighboursKept);
            arrivals.Wait(stage);
            return [];
        }
    }

    // Autoplay goes on after the seed the listener already has, so its radio neither checks nor leads with the seed.
    private async Task<(Candidate[] Found, bool Complete)> RadioAsync(IHeaderDictionary headers, ProtocolExecutionContext context, string provider, string externalId,
        string publicId)
    {
        var radio = await mixes.RadioAsync(context, provider, "song", externalId, publicId, 50, new NativeSearch(headers, context, jellyfin),
            continuation: true);
        return (radio.Select(row => (row.Native?.Id ?? row.Song?.Id) is { } id
                ? new Candidate(id, row.Song?.Title ?? row.Origin?.Title ?? row.Native?.Name, row.Song?.Artist ?? row.Origin?.Artist ?? row.Native?.ArtistText,
                    row.Song?.Isrc ?? row.Origin?.Isrc)
                : null)
            .OfType<Candidate>().ToArray(), radio.Complete);
    }

    private async Task<IReadOnlyList<Candidate>> SimilarAsync(ProtocolExecutionContext context, string provider, string externalId, string publicId) =>
        (await mixes.SimilarSongsAsync(context, provider, externalId, publicId, SourceLimit))
            .Where(song => context.Policy?.Includes(song) != false).Select(FromSong).ToArray();

    /// <summary>
    /// A library song's radio (stage 0) or similar songs (stage 1): the service copy's, already ranked by taste, with
    /// the library's own InstantMix or Similar list, ranked by taste as well, blended in. A song with no service copy, or
    /// whose service answers nothing in time, keeps the library's own list.
    /// </summary>
    private async Task<IReadOnlyList<Candidate>> LibraryMixAsync(HttpContext http, ProtocolExecutionContext context, V2Track seed, string source, int stage,
        Arrivals arrivals)
    {
        var service = ServiceMixAsync(http, context, seed, source, stage, arrivals);
        IReadOnlyList<Candidate> library;
        try
        {
            using (RequestTiming.Current?.Stage("library"))
                library = await LibraryListAsync(http, context, source, stage, arrivals);
        }
        catch (OperationCanceledException)
        {
            // The service read stops with the same token; it is not left running after the page.
            try { await service; }
            catch (OperationCanceledException) { }
            throw;
        }
        catch (Exception error)
        {
            // The library's own list failing still leaves the service's.
            var gathered = await service;
            if (gathered.Count == 0) throw;
            logger.LogInformation("Autoplay used only the service list because the library mix is unavailable ({ErrorType})", error.GetType().Name);
            return gathered.Where(candidate => !Same(candidate.Id, source)).ToArray();
        }
        // The radio starts with the seed's own library copy, which would only take a service song's place in the blend.
        var ranked = await RankAsync(context, library, seed.Artists.FirstOrDefault()?.Name);
        return Blend((await service).Where(candidate => !Same(candidate.Id, source)).ToArray(), ranked);

        static bool Same(string id, string other) => id == other || Guid.TryParse(id, out var first) && Guid.TryParse(other, out var second) && first == second;
    }

    // The library's own list, read apart from the page: a media server slow to make it doesn't hold back the service's
    // songs, and its songs come with the next page. A list in time belongs to its page only, so another autoplay from the
    // same song gets a fresh mix; one a page went on without is kept for the following pages.
    private async Task<IReadOnlyList<Candidate>> LibraryListAsync(HttpContext http, ProtocolExecutionContext context, string source, int stage,
        Arrivals arrivals)
    {
        var path = $"Items/{Uri.EscapeDataString(source)}/{(stage == 0 ? "InstantMix" : "Similar")}";
        var query = new Dictionary<string, string> { ["userId"] = context.VerifiedBackendPrincipalId, ["limit"] = SourceLimit.ToString(CultureInfo.InvariantCulture) };
        if (routes == null || context.Actor?.EffectiveUserId is not { } user) return await NativeCandidatesAsync(http, context, path, query);
        var key = $"library-mix:{user:N}:{stage}:{source}";
        if (routes.TryRemembered(key, out Candidate[] known))
        {
            arrivals.Late |= Arrived(key);
            return known;
        }
        var headers = Copy(http.Request.Headers);
        var running = routes.Continue(key, async () =>
        {
            var budget = clock.GetUtcNow().Add(BackgroundBudget);
            using var timeout = new CancellationTokenSource(BackgroundBudget, clock);
            try
            {
                var found = (await NativeCandidatesAsync(headers, Bounded(context, budget, timeout.Token), path, query)).ToArray();
                if (WentOnWithout()) routes.Remember(key, found, Kept(found, true));
                return found;
            }
            catch (Exception error)
            {
                if (WentOnWithout()) routes.Remember(key, Array.Empty<Candidate>(), ShortKept);
                // A page still waiting sees the failure itself; its own time running out means something else to it.
                if (error is OperationCanceledException) throw new HttpRequestException("Library mix is unavailable.", error);
                throw;
            }
        });
        // Seen here too, for a failure that comes after the page has gone.
        _ = running.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await WaitBrieflyAsync(key, stage, running, context, arrivals, arrivals.LibraryBy);

        bool WentOnWithout() => routes.TryRemembered(key + ":late", out object _);
    }

    // The service list is worked out once per listener, song and source and kept for the following pages. A page waits
    // for it only briefly; a list not back by then is finished in the background, and the page goes on with the
    // library's own mix.
    private async Task<IReadOnlyList<Candidate>> ServiceMixAsync(HttpContext http, ProtocolExecutionContext context, V2Track seed, string source, int stage,
        Arrivals arrivals)
    {
        if (routes == null || context.Actor?.EffectiveUserId is not { } user) return [];
        using var timed = RequestTiming.Current?.Stage(stage == 0 ? "radio" : "similar");
        var key = $"service-mix:{user:N}:{stage}:{source}";
        if (routes.TryRemembered(key, out Candidate[] known))
        {
            arrivals.Late |= Arrived(key);
            return known;
        }
        var headers = Copy(http.Request.Headers);
        var librarySeed = LibrarySeed(seed, source);
        var running = routes.Continue(key, () => ServiceMixInBackgroundAsync(headers, context, librarySeed, stage, key));
        return await WaitBrieflyAsync(key, stage, running, context, arrivals, arrivals.FirstBy);
    }

    private async Task<Candidate[]> ServiceMixInBackgroundAsync(IHeaderDictionary headers, ProtocolExecutionContext page, AutoplayLibrarySeed seed,
        int stage, string key)
    {
        var budget = clock.GetUtcNow().Add(BackgroundBudget);
        using var timeout = new CancellationTokenSource(BackgroundBudget, clock);
        var context = Bounded(page, budget, timeout.Token);
        try
        {
            var found = await routes!.FindAsync(context, [seed], search: true, timeout.Token);
            // The radio and similar songs keep what they gathered when the budget runs out rather than failing.
            var gathering = Bounded(page, budget, CancellationToken.None);
            var (result, complete) = !found.TryGetValue(seed.Source, out var song) ? ([], true)
                : stage == 0 ? await RadioAsync(headers, gathering, song.Provider, song.ExternalId, song.Id)
                    : ((await SimilarAsync(gathering, song.Provider, song.ExternalId, song.Id)).ToArray(), true);
            // A list cut short is kept only briefly, so a later page soon asks the service again.
            routes.Remember(key, result, Kept(result, complete && clock.GetUtcNow() < budget));
            return result;
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                logger.LogInformation("Autoplay could not use the service copy of a library song ({ErrorType})", error.GetType().Name);
            routes!.Remember(key, Array.Empty<Candidate>(), ShortKept);
            return [];
        }
    }

    // True once for a list a page had to go on without and that has arrived since.
    private bool Arrived(string key)
    {
        if (routes == null || !routes.TryRemembered(key + ":late", out object _)) return false;
        routes.Forget(key + ":late");
        return true;
    }

    // Background lookups outlive the request, so they keep their own copy of the headers the media server reads.
    private static HeaderDictionary Copy(IHeaderDictionary headers) =>
        new(headers.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

    /// <summary>Two service songs, then one from the library's own mix, so both have a say near the top.</summary>
    internal static IReadOnlyList<Candidate> Blend(IReadOnlyList<Candidate> service, IReadOnlyList<Candidate> library)
    {
        if (service.Count == 0) return library;
        var result = new List<Candidate>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int fromService = 0, fromLibrary = 0;
        while (fromService < service.Count || fromLibrary < library.Count)
        {
            for (var taken = 0; taken < 2 && fromService < service.Count; fromService++)
                if (ids.Add(service[fromService].Id)) { result.Add(service[fromService]); taken++; }
            for (var taken = 0; taken < 1 && fromLibrary < library.Count; fromLibrary++)
                if (ids.Add(library[fromLibrary].Id)) { result.Add(library[fromLibrary]); taken++; }
        }
        return result.Take(SourceLimit).ToArray();
    }

    /// <summary>
    /// Songs near more of the listener's other recent songs come first; the source's own order breaks ties. Library
    /// songs that two or more of those songs share join the list even when the seed's own sources missed them.
    /// </summary>
    internal static IReadOnlyList<Candidate> Boost(IReadOnlyList<Candidate> found, Neighbourhood near)
    {
        if (near.Sets.Count == 0) return found;
        var known = found.SelectMany(CandidateKeys).ToHashSet(StringComparer.Ordinal);
        var joined = near.Shared.Where(candidate => !CandidateKeys(candidate).Any(known.Contains)).Take(SharedLimit);
        return found.Concat(joined)
            .Select((candidate, index) => (Candidate: candidate, Index: index, Score: near.Sets.Count(set => CandidateKeys(candidate).Any(set.Contains))))
            .OrderByDescending(item => item.Score).ThenBy(item => item.Index).Select(item => item.Candidate).Take(SourceLimit).ToArray();
    }

    // Taste moves the listener's favourite artists up and their skipped ones down, and leaves out songs and artists
    // they never want to hear. A failed ranking keeps the source's order.
    private async Task<IReadOnlyList<Candidate>> RankAsync(ProtocolExecutionContext context, IReadOnlyList<Candidate> found, string? seedArtist)
    {
        if (taste == null || found.Count == 0 || context.Actor?.EffectiveUserId is not { } user) return found;
        var songs = found.Select(candidate => new Song
        {
            Id = candidate.Id,
            Title = candidate.Title ?? "",
            Artist = candidate.Artist ?? "",
            Artists = candidate.Artist is { Length: > 0 } artist ? [artist] : [],
            Isrc = candidate.Isrc,
            IsLocal = true
        }).ToArray();
        try
        {
            IReadOnlyList<Song> ranked;
            using (RequestTiming.Current?.Stage("rank"))
                ranked = await taste.RankAsync(user, songs, seedArtist, context.CancellationToken).WaitAsync(context.CancellationToken);
            var byId = new Dictionary<string, Candidate>(StringComparer.Ordinal);
            foreach (var candidate in found) byId.TryAdd(candidate.Id, candidate);
            return ranked.Select(song => byId[song.Id]).ToArray();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogDebug("Autoplay kept the library order because taste ranking failed ({ErrorType})", error.GetType().Name);
            return found;
        }
    }

    /// <summary>
    /// Starts reading the songs near the listener's other recent songs beside the page's own sources. The seeds
    /// themselves are read first; the second task ends once they are, so the page waits for it before its own track
    /// reads and the track reader is never used twice at once. The library's mixes are read for the page; the
    /// services' similar songs are waited for only briefly and otherwise finish in the background. Kept for a while
    /// per listener and seeds, so following pages ask nothing again.
    /// </summary>
    private (Task<Neighbourhood> Near, Task Read) Neighbours(HttpContext http, ProtocolExecutionContext context, IReadOnlyList<string> seeds,
        Arrivals arrivals)
    {
        var key = $"neighbours:{context.RequireActor().EffectiveUserId:N}:{string.Join(',', seeds.Order(StringComparer.Ordinal))}";
        if (routes != null && routes.TryRemembered(key, out Neighbourhood known))
        {
            arrivals.Late |= Arrived(key);
            return (Task.FromResult(known), Task.CompletedTask);
        }
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (GatherAsync(), read.Task);

        async Task<Neighbourhood> GatherAsync()
        {
            using var timed = RequestTiming.Current?.Stage("neighbours");
            // The neighbours share the page's first answer with its own sources and are asked beside them.
            var answerBy = context.Deadline < arrivals.FirstBy ? context.Deadline : arrivals.FirstBy;
            using var timeout = new CancellationTokenSource(Remaining(answerBy), clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeout.Token);
            var bounded = Bounded(context, answerBy, stop.Token);
            try
            {
                V2TracksResponse others;
                IReadOnlyDictionary<string, string> sources;
                try { (others, sources) = await tracks.ReadWithSourcesAsync(http, bounded, seeds, false); }
                finally { read.TrySetResult(); }
                var library = others.Tracks.Where(track => !IsExternal(sources[track.Id])).Select(track => LibrarySeed(track, sources[track.Id])).ToArray();
                var copies = routes == null || library.Length == 0 ? new Dictionary<string, AutoplayServiceSong>()
                    : await routes.FindAsync(bounded, library, search: false, stop.Token);
                var services = others.Tracks.Select(track => (copies.GetValueOrDefault(sources[track.Id]) ?? ServiceOf(track, sources[track.Id])) is { } song &&
                    context.Policy?.IsAutomatic(song.Provider) != false ? ServiceNeighboursAsync(context, song) : Task.FromResult<IReadOnlyList<Candidate>>([])).ToArray();
                var mixesRead = await Task.WhenAll(others.Tracks.Select(track => IsExternal(sources[track.Id])
                    ? Task.FromResult<IReadOnlyList<Candidate>>([])
                    : Quiet(NativeCandidatesAsync(http.Request.Headers, bounded, $"Items/{Uri.EscapeDataString(sources[track.Id])}/InstantMix",
                        new() { ["userId"] = context.VerifiedBackendPrincipalId, ["limit"] = NeighbourLimit.ToString(CultureInfo.InvariantCulture) }))));
                var keys = others.Tracks.SelectMany(Keys).ToHashSet(StringComparer.Ordinal);
                Neighbourhood Near() => Neighbourhood.From(mixesRead.Select((mix, index) =>
                    mix.Concat(services[index].IsCompletedSuccessfully ? services[index].Result : []).ToArray()).ToArray(), keys);
                var all = Task.WhenAll(services);
                try { await all.WaitAsync(stop.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
                {
                    // The page boosts by the library's mixes and the services that answered; the rest finish in the
                    // background and the next page reads all of them.
                    if (routes != null)
                    {
                        routes.Remember(key + ":late", Late, NeighboursKept);
                        _ = all.ContinueWith(_ => routes.Remember(key, Near(), NeighboursKept), CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                    return Near();
                }
                var result = Near();
                routes?.Remember(key, result, NeighboursKept);
                return result;
            }
            catch (Exception error) when (error is not OperationCanceledException || timeout.IsCancellationRequested)
            {
                if (error is not OperationCanceledException)
                    logger.LogInformation("Autoplay could not read what is near the listener's other recent songs ({ErrorType})", error.GetType().Name);
                return Neighbourhood.None;
            }
        }

        static async Task<IReadOnlyList<Candidate>> Quiet(Task<IReadOnlyList<Candidate>> read)
        {
            try { return await read; }
            catch (Exception error) when (error is not OperationCanceledException) { return []; }
        }
    }

    // A service song's similar songs for the neighbours, asked once per listener and song and finished in the
    // background when a page stops waiting; a service that fails or runs out of time adds nothing.
    private Task<IReadOnlyList<Candidate>> ServiceNeighboursAsync(ProtocolExecutionContext page, AutoplayServiceSong song)
    {
        var key = $"near:{page.RequireActor().EffectiveUserId:N}:{song.Id}";
        if (routes == null) return Task.FromResult<IReadOnlyList<Candidate>>([]);
        if (routes.TryRemembered(key, out Candidate[] known)) return Task.FromResult<IReadOnlyList<Candidate>>(known);
        return routes.Continue<IReadOnlyList<Candidate>>(key, async () =>
        {
            using var timeout = new CancellationTokenSource(BackgroundBudget, clock);
            try
            {
                var found = (await SimilarServiceSongsAsync(Bounded(page, clock.GetUtcNow().Add(BackgroundBudget), timeout.Token), song)).ToArray();
                routes.Remember(key, found, NeighboursKept);
                return found;
            }
            catch (Exception) { return []; }
        });
    }

    private async Task<IReadOnlyList<Candidate>> SimilarServiceSongsAsync(ProtocolExecutionContext context, AutoplayServiceSong song) =>
        (await providers.GetSimilarSongsAsync(context, song.Provider, song.ExternalId, NeighbourLimit))
            .Where(item => context.Policy?.Includes(item) != false).Select(FromSong).ToArray();

    /// <summary>The service song a track read from a service stands for, or null for a library song.</summary>
    private static AutoplayServiceSong? ServiceOf(V2Track track, string source)
    {
        var parsed = LocalLibraryService.ParseExternalResource(source);
        if (parsed.isExternal && parsed.provider != "allstarr" && parsed.type == "song" && parsed.externalId != null)
            return new(parsed.provider!, parsed.externalId);
        if (parsed.provider != "allstarr") return null;
        var service = track.ExternalIds.FirstOrDefault(pair => pair.Key is not ("isrc" or "musicbrainzRecording"));
        return service.Key != null && V2Ids.IsValidSource($"ext-{service.Key}-song-{service.Value}", V2IdKind.Track)
            ? new(service.Key, service.Value) : null;
    }

    private static AutoplayLibrarySeed LibrarySeed(V2Track track, string source) => new(source,
        Guid.TryParse(track.CanonicalRecordingId, out var recording) ? recording : null, track.Title,
        track.Artists.FirstOrDefault()?.Name ?? "", track.ExternalIds.GetValueOrDefault("isrc"));

    private static Candidate FromSong(Song song) => new(song.Id, song.Title, song.Artist, song.Isrc);

    private Task<IReadOnlyList<Candidate>> NativeCandidatesAsync(HttpContext http, ProtocolExecutionContext context, string path, Dictionary<string, string> query) =>
        NativeCandidatesAsync(http.Request.Headers, context, path, query);

    private async Task<IReadOnlyList<Candidate>> NativeCandidatesAsync(IHeaderDictionary headers, ProtocolExecutionContext context, string path, Dictionary<string, string> query)
    {
        var (body, status) = await jellyfin.GetJsonAsync(path, query, headers, context.CancellationToken);
        using var document = body;
        if (status != 200 || document == null) throw new HttpRequestException("Library mix is unavailable.");
        if (!document.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var result = new List<Candidate>();
        foreach (var item in items.EnumerateArray())
        {
            if (V2TrackReader.String(item, "Id") is not { } id || !V2Ids.IsValidSource(id, V2IdKind.Track)) continue;
            var artist = V2TrackReader.Refs(item, "ArtistItems").FirstOrDefault()?.Name ?? V2TrackReader.Refs(item, "AlbumArtists").FirstOrDefault()?.Name ??
                (item.TryGetProperty("Artists", out var names) && names.ValueKind == JsonValueKind.Array
                    ? names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()).FirstOrDefault() : null);
            result.Add(new(id, V2TrackReader.String(item, "Name"), artist));
            if (result.Count == SourceLimit) break;
        }
        return result;
    }

    private static bool IsExternal(string id) => id.StartsWith("ext-", StringComparison.Ordinal);

    // What a source suggestion is recognised by across sources: its id, its ISRC and its lead artist and title.
    private static IEnumerable<string> CandidateKeys(Candidate candidate)
    {
        yield return "id:" + (Guid.TryParse(candidate.Id, out var native) ? native.ToString("N") : candidate.Id);
        if (AutoplaySeedRoutes.Isrc(candidate.Isrc) is { } isrc) yield return "isrc:" + isrc;
        if (string.IsNullOrWhiteSpace(candidate.Title) || string.IsNullOrWhiteSpace(candidate.Artist)) yield break;
        var artist = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(candidate.Artist).FirstOrDefault() ?? candidate.Artist);
        var title = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(candidate.Title));
        if (artist.Length > 0 && title.Length > 0) yield return "name:" + artist + "|" + title;
    }

    // Every spelling of a song id reduces to its recording or its library or service id, so an excluded song is
    // recognised whichever of its ids the client holds.
    private static IEnumerable<string> IdKeys(string? id)
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out var decoded)) yield break;
        if (decoded.Recording is { } recording)
        {
            yield return "rec:" + recording.ToString("N");
            yield break;
        }
        var source = decoded.Source!;
        var parsed = LocalLibraryService.ParseExternalResource(source);
        if (parsed.provider == "allstarr" && Guid.TryParse(parsed.externalId, out var canonical)) yield return "rec:" + canonical.ToString("N");
        else yield return "src:" + (Guid.TryParse(source, out var native) ? native.ToString("N") : source);
    }

    private static IEnumerable<string> TrackKeys(V2Track track)
    {
        foreach (var id in track.Aliases.Prepend(track.Id).Append(track.LibraryItemId ?? track.Id))
            foreach (var key in IdKeys(id)) yield return key;
        if (Guid.TryParse(track.CanonicalRecordingId, out var recording)) yield return "rec:" + recording.ToString("N");
    }

    private static IEnumerable<string> Keys(V2Track track)
    {
        yield return Fingerprint(Encoding.UTF8.GetBytes("id:" + Identity(track)));
        foreach (var kind in new[] { "isrc", "musicbrainzRecording" })
            if (track.ExternalIds.TryGetValue(kind, out var value) && !string.IsNullOrWhiteSpace(value))
                yield return Fingerprint(Encoding.UTF8.GetBytes(kind + ":" + value.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant()));
    }

    internal static string Identity(V2Track track) =>
        V2Ids.TryDecode(track.Id, V2IdKind.Track, out var id) && id.Recording == null && Guid.TryParse(id.Source, out var native)
            ? V2Ids.TrackSource(native.ToString("N")) : track.Id;

    // This checksum detects damaged cursors; their unsigned contents are always treated as untrusted input.
    private static string Fingerprint(byte[] bytes) => WebEncoders.Base64UrlEncode(SHA256.HashData(bytes)[..16]);

    private static string Encode(Cursor cursor)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(cursor, CursorJson);
        return WebEncoders.Base64UrlEncode(bytes) + "." + Fingerprint(bytes);
    }

    private TimeSpan Remaining(DateTimeOffset deadline)
    {
        var duration = deadline - clock.GetUtcNow();
        return duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
    }

    internal static ProtocolExecutionContext Bounded(ProtocolExecutionContext context, DateTimeOffset deadline, CancellationToken token) =>
        new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal, context.CorrelationId, deadline, token, context.Client)
        { Policy = context.Policy, IsReadOnly = context.IsReadOnly, UseStoredBackendCredentials = context.UseStoredBackendCredentials, BackendCredentialReferenceId = context.BackendCredentialReferenceId };

    private sealed class NativeSearch(IHeaderDictionary headers, ProtocolExecutionContext context, JellyfinProxyService proxy) : INativeMusicSearch<string>
    {
        public Task<IReadOnlyList<NativeMusicItem<string>>> SearchAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<NativeMusicItem<string>>>([]);

        public async Task<NativeMusicItem<string>?> GetSongAsync(string id, CancellationToken cancellationToken)
        {
            var (body, status) = await proxy.GetJsonAsync(JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, id), null, headers, cancellationToken);
            using var document = body;
            if (status != 200 || document == null || !document.RootElement.TryGetProperty("Id", out var itemId) || itemId.GetString() != id ||
                !document.RootElement.TryGetProperty("Type", out var type) || type.GetString() != "Audio" ||
                !document.RootElement.TryGetProperty("Name", out var name)) return null;
            var rating = document.RootElement.TryGetProperty("OfficialRating", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new(MusicItemKind.Song, id, name.GetString() ?? "", null, id)
            { ExplicitContentLyrics = CleanOnlyProtocolContent.Rating(rating) };
        }
    }
}
