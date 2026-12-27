using System.Text.Json.Nodes;
using System.Threading.Channels;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.ClientApiV2;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using System.Globalization;

namespace allstarr.Controllers.ClientApi;

internal sealed record RankedSearchRow(JsonObject Item, string Section, Song? Song = null, Artist? Artist = null,
    Album? Album = null, ExternalPlaylist? Playlist = null, NativeMusicItem<object>? Native = null)
{
    internal Dictionary<string, double> Scores { get; } = new(StringComparer.Ordinal);
    /// <summary>The library song Allstarr matched this service song to, which proves the two are one recording.</summary>
    internal string? LibraryCopy { get; init; }
    /// <summary>"Explicit" or "Clean" once both editions of this album are listed.</summary>
    internal string? Edition { get; set; }
    /// <summary>
    /// Where the row stands among equally good ones: the listener's order of services, then the service's own order, by the
    /// best placed of its copies. A service lists the well-known song first, whichever copy of it the row shows.
    /// </summary>
    internal (int Service, int Index) Place { get; set; }
    /// <summary>How well an album fits what was typed, before another artist's album steps back for the one named.</summary>
    internal double? AlbumFit { get; set; }
    /// <summary>The row's names as the top result's rule compares them.</summary>
    internal SearchTopName? TopName { get; set; }
    /// <summary>
    /// Services whose copy joined this row, id to name. It keeps the ones alsoOn leaves out because their copy has an id
    /// already listed.
    /// </summary>
    private Dictionary<string, string> Joined { get; } = new(StringComparer.Ordinal);

    /// <summary>Every service this row stands for, the library included, id to name.</summary>
    internal IReadOnlyDictionary<string, string> Sources()
    {
        var sources = new Dictionary<string, string>(Joined, StringComparer.Ordinal);
        // A combined artist is labelled Allstarr, which is not a service; its parts are all in alsoOn.
        foreach (var part in (Item["alsoOn"] as JsonArray)?.OfType<JsonObject>().Prepend(Item) ?? [Item])
            if (part["source"]?.GetValue<string>() is { Length: > 0 } id && id != V2SearchStream.CombinedSource)
                sources.TryAdd(id, part["sourceName"]?.GetValue<string>() ?? id);
        return sources;
    }

    internal void StandsForToo(RankedSearchRow copy)
    {
        foreach (var (id, name) in copy.Sources()) Joined.TryAdd(id, name);
    }

    private string? recordingTitle;
    internal string RecordingTitle => recordingTitle ??= SearchRelevanceRanker.RecordingTitle(Song?.Title ?? Native!.Name,
        Song?.Artist ?? Native?.ArtistText, Song?.AlbumArtist ?? Native?.AlbumArtistText);

    internal double ScoreFor(string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Scores.TryGetValue(query, out var cached)) return cached;
        var value = this switch
        {
            { Song: { } song } => SearchRelevanceRanker.ScoreSong(query, song, cancellationToken: token),
            { Native: { Kind: MusicItemKind.Song } native } => SearchRelevanceRanker.ScoreSong(query, native.Name, native.ArtistText,
                native.AlbumText, native.AlbumArtistText, native.DurationSeconds, provenRecording: true, cancellationToken: token),
            { Native: { Kind: MusicItemKind.Artist } native } => SearchRelevanceRanker.ScoreArtist(query, native.Name, native.ArtistText, token),
            { Native: { } native } => SearchRelevanceRanker.Score(query, native.Name, native.ArtistText, cancellationToken: token),
            { Album: { } album } => SearchRelevanceRanker.ScoreAlbum(query, album, token),
            { Artist: { } artist } => SearchRelevanceRanker.ScoreArtist(query, artist.Name, cancellationToken: token),
            { Playlist: { } playlist } => SearchRelevanceRanker.Score(query, playlist.Name, playlist.CuratorName, cancellationToken: token),
            _ => 0
        };
        Scores[query] = value;
        return value;
    }

    internal static double WithKnownDuration(double score)
    {
        var evidence = score % 5 == 1 ? 1 : 0;
        var adjusted = Math.Max(0, score - evidence - 25);
        return adjusted > 0 ? adjusted + evidence : 0;
    }

    internal double Score
    {
        get
        {
            if (!Item.TryGetPropertyValue("score", out var node) || node is null)
            {
                return 0.0;
            }
            if (node is JsonValue val)
            {
                if (val.TryGetValue<double>(out var d))
                {
                    return d;
                }
                var obj = val.GetValue<object>();
                if (obj is System.Text.Json.JsonElement elem && elem.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    return elem.GetDouble();
                }
                return Convert.ToDouble(obj, CultureInfo.InvariantCulture);
            }
            return 0.0;
        }
    }
}

/// <param name="Ranked">Every section before the cut by the limit.</param>
internal sealed record RankedSearchBatch(int Revision, IReadOnlyList<string> Providers, RankedSearchRow? Top,
    IReadOnlyList<RankedSearchRow> Items, IReadOnlyDictionary<string, RankedSearchRow[]> Sections, IReadOnlyList<string>? Late,
    IReadOnlyDictionary<string, RankedSearchRow[]> Ranked);

/// <param name="publish">Given each snapshot when it is due; the last one has its late providers set.</param>
/// <param name="prepare">
/// Told, whenever answers arrive, which songs now rank within the limit, so the caller can start on them before the next
/// snapshot is due. It must return at once; a snapshot may still list songs it was not told about.
/// </param>
/// <param name="sourceOrder">
/// The listener's order of services. It decides which service's copy leads a row several services list, and breaks ties,
/// so the same answers give the same snapshot whichever service answered first.
/// </param>
internal sealed partial class RankedSearchSnapshots(string query, int limit, IReadOnlyList<string> requested,
    string? preferred, TimeProvider clock, Func<RankedSearchBatch, CancellationToken, Task> publish,
    Func<IReadOnlyList<RankedSearchRow>, CancellationToken, Task>? refresh = null,
    Action<IReadOnlyList<RankedSearchRow>, CancellationToken>? prepare = null,
    IReadOnlyList<string>? sourceOrder = null)
{
    private sealed record Update(string? Provider, IReadOnlyList<RankedSearchRow> Rows,
        IReadOnlyList<string>? Late, TaskCompletionSource? Accepted = null, IReadOnlySet<string>? Linked = null,
        IReadOnlyList<(string Id, JsonObject Entry)>? AlsoOn = null, string? Spelled = null);
    private readonly Channel<Update> updates = Channel.CreateUnbounded<Update>(new() { SingleReader = true });
    private readonly Dictionary<string, List<RankedSearchRow>> sections = requested.ToDictionary(section => section, _ => new List<RankedSearchRow>());
    private readonly List<string> providers = [];
    private readonly List<RankedSearchRow> mixed = [];
    private readonly List<RankedSearchRow> fresh = [];
    // Listed rows that a copy from a later answer gave a better place.
    private readonly HashSet<RankedSearchRow> raised = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, ScoreNode?> sectionOrder = new(StringComparer.Ordinal);
    private ScoreNode? mixedOrder;
    private bool resetOrder;
    private RankedSearchRow? pinned;
    private RankedSearchRow? top;
    private int revision;
    // Service artists that matched songs tie to a library artist; they live in that artist's alsoOn instead.
    private IReadOnlySet<string> linked = new HashSet<string>();
    // Library artists by normalized name, so a same-named service artist can name the one it might be.
    private ILookup<string, RankedSearchRow> libraryArtists = Array.Empty<RankedSearchRow>().ToLookup(row => "");
    // The library's own spelling of the query ("Cyber Sex" for "cybersex"); every row scores against both.
    private string? spelled;

    /// <param name="alsoOn">Service artists proven to be an artist already listed; each joins that row's alsoOn.</param>
    internal async Task AddAsync(string provider, IReadOnlyList<RankedSearchRow> rows, CancellationToken token,
        IReadOnlyList<(string Id, JsonObject Entry)>? alsoOn = null)
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await updates.Writer.WriteAsync(new(provider, rows, null, accepted, AlsoOn: alsoOn), token);
        await accepted.Task.WaitAsync(token);
    }

    internal async Task AddLibraryAsync(IReadOnlyList<RankedSearchRow> rows, CancellationToken token,
        IReadOnlySet<string>? linkedArtists = null, string? spelling = null)
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await updates.Writer.WriteAsync(new(null, rows, null, accepted, linkedArtists, Spelled: spelling), token);
        await accepted.Task.WaitAsync(token);
    }

    internal void Complete(IReadOnlyList<string> late)
    {
        updates.Writer.TryWrite(new(null, [], late));
        updates.Writer.TryComplete();
    }

    /// <param name="token">Stops the snapshots outright: the listener left.</param>
    /// <param name="waitLimit">
    /// After this nothing a snapshot waits for (artwork, the caller's reads) is waited for any more, but snapshots, the
    /// final one above all, are still published with what is known. <c>refresh</c>, <c>prepare</c> and <c>publish</c>
    /// are given a token that ends at either.
    /// </param>
    internal async Task RunAsync(CancellationToken token, CancellationToken waitLimit = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, waitLimit);
        var firstPaint = clock.GetUtcNow().AddMilliseconds(400);
        DateTimeOffset? last = null;
        IReadOnlyList<string>? late = null;
        var dirty = true;
        var unprepared = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                while (updates.Reader.TryRead(out var update))
                {
                    token.ThrowIfCancellationRequested();
                    if (update.Provider is { } provider && !providers.Contains(provider, StringComparer.Ordinal)) providers.Add(provider);
                    if (update.Linked is { Count: > 0 } artists) linked = artists;
                    if (update.Spelled is { Length: > 0 } spelling) spelled = spelling;
                    if (update.Provider == null && update.Rows.Count > 0)
                    {
                        PruneLinkedArtists();
                        libraryArtists = update.Rows.Where(row => row.Native?.Kind == MusicItemKind.Artist)
                            .ToLookup(row => FuzzyMatcher.NormalizeForMatching(row.Native!.Name));
                    }
                    var service = SourceRank(update.Provider);
                    foreach (var (row, index) in update.Rows.Select((row, index) => (row, index)))
                    {
                        token.ThrowIfCancellationRequested();
                        // Services the listener's order doesn't name stay in the order they answered.
                        row.Place = row.Native != null ? (-1, index) : (service, service == int.MaxValue ? 0 : index);
                        if (IsLinked(row) || !sections.TryGetValue(row.Section, out var rows)) continue;
                        if (row.Native != null)
                            // A library copy wins: it takes the place of every service row proven to be it.
                            while (Twin(row, token) is { } listed) Replace(listed, row);
                        else if (Twin(row, token) is { } listed)
                        {
                            // The copy from the service listed first in the listener's order leads, whichever came first.
                            var (before, place) = (listed.Place, row.Place);
                            var leads = Leads(row, listed);
                            if (leads) TakeOver(listed, row);
                            else Join(listed, row);
                            var joined = leads ? row : listed;
                            joined.Place = before.CompareTo(place) <= 0 ? before : place;
                            if (raised.Remove(listed) || joined.Place != before) raised.Add(joined);
                            continue;
                        }
                        rows.Add(row);
                        fresh.Add(row);
                    }
                    TagNamesakes(token);
                    foreach (var (id, entry) in update.AlsoOn ?? [])
                        if (sections.GetValueOrDefault("artists")?.FirstOrDefault(row => row.Item["Id"]?.GetValue<string>() == id) is { } listed)
                        {
                            // The first joined part makes the row a combined entry: labelled Allstarr, listing its own part first.
                            if (listed.Item["alsoOn"] is not JsonArray also)
                            {
                                listed.Item["alsoOn"] = also = [new JsonObject
                                {
                                    ["source"] = listed.Item["source"]?.DeepClone(),
                                    ["sourceName"] = listed.Item["sourceName"]?.DeepClone(),
                                    ["id"] = id
                                }];
                                listed.Item["source"] = V2SearchStream.CombinedSource;
                                listed.Item["sourceName"] = V2SearchStream.CombinedSourceName;
                            }
                            also.Add(entry);
                        }
                    late = update.Late ?? late;
                    dirty = true;
                    unprepared |= update.Rows.Count > 0;
                    update.Accepted?.TrySetResult();
                }
                if (unprepared && prepare != null && sections.TryGetValue("songs", out var songs) && songs.Count > 0)
                    prepare(songs.OrderByDescending(row => spelled == null ? row.ScoreFor(query, token)
                            : Math.Max(row.ScoreFor(query, token), row.ScoreFor(spelled, token)))
                        .ThenBy(row => row.Place).Take(limit).ToArray(), waiting.Token);
                unprepared = false;
                var ready = providers.Count >= 2 && (preferred == null || providers.Contains(preferred, StringComparer.Ordinal));
                var due = last?.AddMilliseconds(250) ?? (ready ? clock.GetUtcNow() : firstPaint);
                if (dirty && (late != null || clock.GetUtcNow() >= due))
                {
                    await EmitAsync(late, token, waiting.Token);
                    last = clock.GetUtcNow();
                    dirty = false;
                    if (late != null) return;
                }
                if (!dirty)
                {
                    if (!await updates.Reader.WaitToReadAsync(token)) return;
                    continue;
                }
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                var incoming = updates.Reader.WaitToReadAsync(wake.Token).AsTask();
                var timer = Task.Delay(MaxDelay(due - clock.GetUtcNow()), clock, wake.Token);
                await Task.WhenAny(incoming, timer);
                if (incoming.IsCompletedSuccessfully && !incoming.Result) await timer;
                await wake.CancelAsync();
                token.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            updates.Writer.TryComplete();
            while (updates.Reader.TryRead(out var unread)) unread.Accepted?.TrySetCanceled();
        }
    }

    // A service artist that shares a library artist's name without being tied to it lists that library artist, so an app can ask "Same artist?".
    private void TagNamesakes(CancellationToken token)
    {
        if (!sections.TryGetValue("artists", out var rows)) return;
        foreach (var row in rows.Where(row => row.Native == null && row.Artist != null && row.Item["namesakes"] == null))
        {
            token.ThrowIfCancellationRequested();
            if (libraryArtists[FuzzyMatcher.NormalizeForMatching(row.Artist!.Name)].ToArray() is { Length: > 0 } namesakes)
                row.Item["namesakes"] = new JsonArray(namesakes.Select(library => (JsonNode)new JsonObject
                {
                    ["id"] = library.Native!.Id,
                    ["name"] = library.Native.Name
                }).ToArray());
        }
    }

    private bool IsLinked(RankedSearchRow row) => row.Native == null && row.Artist != null && MusicSearchService.IsLinked(row.Artist, linked);

    private void PruneLinkedArtists()
    {
        resetOrder = true;
        if (linked.Count > 0)
        {
            if (sections.TryGetValue("artists", out var artistRows)) artistRows.RemoveAll(IsLinked);
            mixed.RemoveAll(IsLinked);
            if (pinned != null && IsLinked(pinned)) pinned = null;
            if (top != null && IsLinked(top)) top = null;
        }
    }

    // One row per recording: a copy proven to be a listed song (the same service song from another source, say), or another service's copy of a listed album, joins that row.
    // Same-named library albums stay separate rows, and so does any copy without proof.
    private RankedSearchRow? Twin(RankedSearchRow row, CancellationToken token) =>
        row.Section is "songs" or "albums" && sections.TryGetValue(row.Section, out var rows)
            ? rows.FirstOrDefault(listed => { token.ThrowIfCancellationRequested(); return Same(listed, row); }) : null;

    private static bool Same(RankedSearchRow listed, RankedSearchRow row)
    {
        if (ReferenceEquals(listed, row) || listed.Native != null && row.Native != null) return false;
        // A song Allstarr knows has one id whichever service answers with it.
        if (row.Song is { Id.Length: > 0 } same && (listed.Song?.Id == same.Id ||
            listed.Item["alsoOn"] is JsonArray joined && joined.OfType<JsonObject>().Any(part => IdOf(part) == same.Id))) return true;
        if (listed.Section == "albums") return listed.Album != null && row.Album != null && MusicSearchService.SameSearchRelease(listed.Album, row.Album);
        if (listed.LibraryCopy != null && (listed.LibraryCopy == row.LibraryCopy || listed.LibraryCopy == row.Native?.Id) ||
            row.LibraryCopy != null && row.LibraryCopy == listed.Native?.Id) return true;
        // Two sources reading one service's catalogue (the Deezer extension and the built-in Deezer) name its song by the same id.
        if (listed.Song is { ExternalProvider: { Length: > 0 } provider, ExternalId: { Length: > 0 } id } &&
            row.Song is { ExternalProvider: { Length: > 0 } otherProvider, ExternalId: { Length: > 0 } otherId } &&
            ServiceCatalog.Same(provider, id, otherProvider, otherId)) return true;
        return (listed.Song ?? AsSong(listed.Native)) is { } left && (row.Song ?? AsSong(row.Native)) is { } right &&
            MusicSearchService.SameSearchRecording(left, right);
    }

    private static Song? AsSong(NativeMusicItem<object>? native) => native?.Kind != MusicItemKind.Song ? null : new Song
    {
        Title = native.Name,
        Artist = native.ArtistText ?? "",
        Album = native.AlbumText ?? "",
        PreciseDuration = native.DurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
        ExplicitContentLyrics = native.ExplicitContentLyrics
    };

    // The listed row keeps its place and names every copy in alsoOn, its own first and then the others in the listener's
    // order of services (services it doesn't name in the order they answered), one entry per service. A copy from a source already listed adds nothing, so a row joined only by
    // its own service's copies has no alsoOn. Neither does a copy with an id already listed: choosing it would play the same song.
    private void Join(RankedSearchRow listed, RankedSearchRow copy)
    {
        listed.StandsForToo(copy);
        var listedAlso = listed.Item["alsoOn"] as JsonArray;
        var also = listedAlso ?? [Entry(listed)];
        foreach (var entry in copy.Item["alsoOn"] is JsonArray copies ? copies.OfType<JsonObject>().Select(part => part.DeepClone().AsObject()) : [Entry(copy)])
            if (!also.OfType<JsonObject>().Any(known => known["source"]?.GetValue<string>() == entry["source"]?.GetValue<string>() || IdOf(known) == IdOf(entry)))
                also.Add(entry);
        if (also.Count > 2)
        {
            var others = also.Skip(1).OfType<JsonObject>().OrderBy(entry => SourceRank(entry["source"]?.GetValue<string>())).ToArray();
            for (var index = also.Count - 1; index > 0; index--) also.RemoveAt(index);
            foreach (var entry in others) also.Add(entry);
        }
        if (listedAlso == null && also.Count > 1) listed.Item["alsoOn"] = also;
    }

    private int SourceRank(string? source)
    {
        if (sourceOrder == null || source == null) return int.MaxValue;
        for (var index = 0; index < sourceOrder.Count; index++)
            if (string.Equals(sourceOrder[index], source, StringComparison.OrdinalIgnoreCase)) return index;
        return int.MaxValue;
    }

    private int RowRank(RankedSearchRow row) => row.Native != null ? -1 : SourceRank(row.Item["source"]?.GetValue<string>());

    // A song already known keeps its ID, so a copy nobody has linked to it joins it wherever its source stands in the order.
    private bool Leads(RankedSearchRow copy, RankedSearchRow listed) => listed.Native == null && copy.Native == null &&
        (Known(copy) == Known(listed) ? RowRank(copy) < RowRank(listed) : Known(copy));

    private static bool Known(RankedSearchRow row) => row.Song?.CanonicalRecordingId != null;

    // The new copy takes the listed row's place, and the row it replaces becomes one of its copies.
    private void TakeOver(RankedSearchRow listed, RankedSearchRow copy)
    {
        static IEnumerable<JsonObject> Parts(RankedSearchRow row) => row.Item["alsoOn"] is JsonArray parts
            ? parts.OfType<JsonObject>().Select(part => part.DeepClone().AsObject()) : [Entry(row)];
        copy.StandsForToo(listed);
        var own = copy.Item["source"]?.GetValue<string>();
        var also = new JsonArray(Entry(copy));
        foreach (var part in Parts(copy).Skip(1).Concat(Parts(listed))
                     .Where(part => part["source"]?.GetValue<string>() != own && IdOf(part) != copy.Item["Id"]?.GetValue<string>())
                     .DistinctBy(part => part["source"]?.GetValue<string>())
                     .OrderBy(part => SourceRank(part["source"]?.GetValue<string>())).ToArray())
            also.Add(part);
        if (also.Count > 1) copy.Item["alsoOn"] = also;
        foreach (var list in new[] { sections[listed.Section], mixed, fresh })
            if (list.FindIndex(row => ReferenceEquals(row, listed)) is var at and >= 0) list[at] = copy;
        if (ReferenceEquals(top, listed)) top = copy;
        if (ReferenceEquals(pinned, listed)) pinned = copy;
        if (sectionOrder.GetValueOrDefault(listed.Section) is { } order) Swap(order, listed, copy);
        if (mixedOrder != null) Swap(mixedOrder, listed, copy);
    }

    private static string? IdOf(JsonObject part) => part["id"]?.GetValue<string>();

    private static JsonObject Entry(RankedSearchRow row) => new()
    {
        ["source"] = row.Item["source"]?.DeepClone(),
        ["sourceName"] = row.Item["sourceName"]?.DeepClone(),
        ["id"] = row.Item["Id"]?.DeepClone()
    };

    // Explicit and clean editions stay separate rows; once both are listed each says which it is, as artist pages do.
    private void LabelEditions()
    {
        if (!sections.TryGetValue("albums", out var albums)) return;
        foreach (var family in albums.Where(row => row.Native == null && row.Album?.IsExplicit != null)
                     .GroupBy(row => MusicAlbumReleases.FamilyKey(row.Album!), StringComparer.Ordinal))
        {
            if (!family.Any(row => row.Album!.IsExplicit == true) || !family.Any(row => row.Album!.IsExplicit == false)) continue;
            foreach (var row in family.Where(row => row.Edition == null &&
                         !EditionSuffix().IsMatch(row.Album!.Title)))
            {
                row.Edition = row.Album!.IsExplicit == true ? "Explicit" : "Clean";
                if (row.Item["Name"]?.GetValue<string>() is { } name)
                    row.Item["Name"] = name.EndsWith(" [A]", StringComparison.Ordinal)
                        ? $"{name[..^4]} ({row.Edition}) [A]" : $"{name} ({row.Edition})";
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[\(\[](?:explicit|clean)[\)\]]\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex EditionSuffix();

    private void Replace(RankedSearchRow listed, RankedSearchRow library)
    {
        Join(library, listed);
        sections[listed.Section].Remove(listed);
        mixed.Remove(listed);
        fresh.Remove(listed);
        if (ReferenceEquals(top, listed)) top = library;
        resetOrder = true;
    }


    private async Task EmitAsync(IReadOnlyList<string>? late, CancellationToken token, CancellationToken waiting)
    {
        var all = sections.Values.SelectMany(rows => rows).ToArray();
        if (refresh != null)
            // Past the wait limit a snapshot goes out without what the refresh would have added.
            try { await refresh(all, waiting); }
            catch (OperationCanceledException) when (waiting.IsCancellationRequested && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        LabelEditions();
        var knownDurationTitles = all.Where(row => (row.Song?.PreciseDuration?.TotalSeconds ?? row.Song?.Duration ?? row.Native?.DurationSeconds) is > 0)
            .Select(row => row.RecordingTitle).ToHashSet(StringComparer.Ordinal);
        var named = all.Any(IsSong) ? SearchRelevanceRanker.NamedArtist(query, all.Where(IsSong).Select(Credits))
            : SearchRelevanceRanker.ArtistNamedByAlbums(query, all.Where(IsAlbum).Select(Credits));
        var added = fresh.ToHashSet(ReferenceEqualityComparer.Instance);
        double DurationScore(RankedSearchRow row, double score)
        {
            if ((row.Song?.PreciseDuration?.TotalSeconds ?? row.Song?.Duration ?? row.Native?.DurationSeconds) is > 0 ||
                !knownDurationTitles.Contains(row.RecordingTitle)) return score;
            return RankedSearchRow.WithKnownDuration(score);
        }
        foreach (var row in all)
        {
            token.ThrowIfCancellationRequested();
            if (!IsSong(row) && !IsAlbum(row)) continue;
            var score = IsAlbum(row) ? row.AlbumFit ??= row.Score : row.ScoreFor(query, token);
            if (IsSong(row))
            {
                if (spelled != null) score = Math.Max(score, row.ScoreFor(spelled, token));
                score = DurationScore(row, score);
            }
            if (named != null)
            {
                var (title, artist, albumArtist) = Credits(row);
                score = SearchRelevanceRanker.ForNamedArtist(score, named, artist, albumArtist, (row.Native != null || row.LibraryCopy != null) &&
                    (SearchRelevanceRanker.IsTitled(query, title, artist, albumArtist) ||
                     spelled != null && SearchRelevanceRanker.IsTitled(spelled, title, artist, albumArtist)));
            }
            if (row.Score != score && !added.Contains(row)) resetOrder = true;
            row.Item["score"] = score;
        }
        foreach (var (section, rows) in sections)
        {
            sectionOrder.TryGetValue(section, out var order);
            order = revision == 0 || resetOrder ? null : Raise(order);
            // Ties go by the listener's order of services and the service's own, not by which service answered first.
            foreach (var row in (revision == 0 || resetOrder ? rows : fresh.Where(row => row.Section == section))
                         .OrderBy(row => row.Place).ToArray())
            {
                token.ThrowIfCancellationRequested();
                order = InsertScore(order, row, revision == 0);
            }
            sectionOrder[section] = order;
            rows.Clear();
            rows.AddRange(Ordered(order));
        }
        var included = mixed.ToHashSet(ReferenceEqualityComparer.Instance);
        var newcomers = all.Where(row => !included.Contains(row))
            .OrderByDescending(row => IsSong(row) || IsAlbum(row) ? row.Score : row.ScoreFor(query, token))
            .ThenBy(row => row.Native == null)
            .ThenBy(row => row.Section switch { "artists" => 0, "albums" => 1, "playlists" => 2, _ => 3 })
            .ThenBy(row => row.Place).ToArray();
        mixedOrder = revision == 0 || resetOrder ? null : Raise(mixedOrder);
        foreach (var row in revision == 0 || resetOrder ? mixed.Concat(newcomers) : newcomers)
        {
            token.ThrowIfCancellationRequested();
            mixedOrder = InsertScore(mixedOrder, row, revision == 0);
        }
        mixed.Clear();
        mixed.AddRange(Ordered(mixedOrder));
        fresh.Clear();
        raised.Clear();
        resetOrder = false;
        string? ArtistName(RankedSearchRow row) => row.Artist?.Name ?? (row.Native?.Kind == MusicItemKind.Artist ? row.Native.Name : null);
        bool Exact(RankedSearchRow row)
        {
            token.ThrowIfCancellationRequested();
            return ArtistName(row) is { } name &&
                (FuzzyMatcher.NormalizeForMatching(name) == FuzzyMatcher.NormalizeForMatching(query) ||
                 spelled != null && FuzzyMatcher.NormalizeForMatching(name) == FuzzyMatcher.NormalizeForMatching(spelled));
        }
        var exact = all.Where(Exact).OrderByDescending(row => row.Score).ThenBy(row => row.Native == null).FirstOrDefault();
        if (exact != null && (pinned == null || exact.Native != null && pinned.Native == null))
            pinned = exact;
        pinned ??= exact;
        var nearArtists = all.Where(row => ArtistName(row) != null && row.Score >= 95).ToArray();
        var candidates = nearArtists.Length > 0 ? nearArtists : all;
        // While services are still answering, a row that hardly fits isn't shown as the answer: what was meant may be on its way.
        var best = candidates.Where(row => late != null || row.Score >= FittingScore)
            .OrderByDescending(row => row.Score).ThenBy(row => row.Native == null).FirstOrDefault();
        top = pinned ?? (top != null && candidates.Contains(top) && (best == null || !ShouldMoveUp(best, top)) ? top : best);
        var visible = sections.ToDictionary(pair => pair.Key, pair => pair.Value.Take(limit).ToArray());
        // The best fit by its names is only proposed. Whether it leads is for the rest of the answer to say.
        var lead = Lead(top, visible, token);
        if (lead != null && !visible[lead.Section].Contains(lead))
            visible[lead.Section] = visible[lead.Section].Take(limit - 1).Append(lead).ToArray();
        ++revision;
        await publish(new(revision, providers.ToArray(), lead, mixed.Take(limit).ToArray(), visible, late,
            sections.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray())), waiting);
    }

    private RankedSearchRow? Lead(RankedSearchRow? proposed, Dictionary<string, RankedSearchRow[]> visible, CancellationToken token)
    {
        SearchTopCandidate[] Listed(string section) => visible.TryGetValue(section, out var rows)
            ? rows.Select(Candidate).OfType<SearchTopCandidate>().ToArray() : [];
        token.ThrowIfCancellationRequested();
        var candidate = proposed == null ? null : Candidate(proposed);
        // A row without names of its own can't be weighed and stands as proposed.
        if (proposed != null && candidate == null) return proposed;
        return SearchTopResult.Pick(query, candidate, Listed("songs"), Listed("albums"), Listed("artists"))?.Row as RankedSearchRow;
    }

    private static SearchTopCandidate? Candidate(RankedSearchRow row)
    {
        var kind = IsSong(row) ? SearchTopKind.Song : IsAlbum(row) ? SearchTopKind.Album
            : row.Artist != null || row.Native?.Kind == MusicItemKind.Artist ? SearchTopKind.Artist
            : row.Playlist != null ? SearchTopKind.Playlist : (SearchTopKind?)null;
        if (kind == null) return null;
        row.TopName ??= kind switch
        {
            SearchTopKind.Song => new(row.Song?.Title ?? row.Native!.Name,
                row.Song is { Artists.Count: > 0 } song ? string.Join(", ", song.Artists) : row.Song?.Artist ?? row.Native?.ArtistText,
                row.Song?.Album ?? row.Native?.AlbumText),
            SearchTopKind.Album => new(row.Album?.Title ?? row.Native!.Name, row.Album?.Artist ?? row.Native?.ArtistText),
            SearchTopKind.Artist => new(row.Artist?.Name ?? row.Native!.Name),
            _ => new(row.Playlist!.Name),
        };
        return new(kind.Value, row.TopName, row.Native != null, Math.Max(1, row.Sources().Count),
            row.Album?.SongCount ?? row.Native?.AlbumMetadata?.SongCount, row);
    }

    private static bool IsSong(RankedSearchRow row) => row.Song != null || row.Native?.Kind == MusicItemKind.Song;

    private static bool IsAlbum(RankedSearchRow row) => row.Album != null || row.Native?.Kind == MusicItemKind.Album;

    private static (string Title, string? Artist, string? AlbumArtist) Credits(RankedSearchRow row) => (
        row.Song?.Title ?? row.Album?.Title ?? row.Native!.Name, row.Song?.Artist ?? row.Album?.Artist ?? row.Native?.ArtistText,
        row.Song?.AlbumArtist ?? row.Native?.AlbumArtistText);

    // Below a mistyped name ("bohemain rapsody" scores 65), above letters found inside another word.
    private const double FittingScore = 60;

    private static bool ShouldMoveUp(RankedSearchRow current, RankedSearchRow previous)
    {
        if (current.Native != null && previous.Native == null)
            return current.Score >= previous.Score;
        return current.Score >= previous.Score + 5;
    }

    private static TimeSpan MaxDelay(TimeSpan delay) => delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
}
