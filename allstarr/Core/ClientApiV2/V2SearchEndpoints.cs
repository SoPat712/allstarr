using System.Text.Json;
using allstarr.Controllers.ClientApi;
using allstarr.Core.ClientApi;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Local;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Core.ClientApiV2;

public sealed class V2SearchEndpoints(V2SearchStream stream, V2TrackReader tracks, LyricsSearchReader lyrics,
    ILogger<V2SearchEndpoints>? logger = null, ListeningLibraries? libraries = null)
{
    private static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal) { "songs", "albums", "artists", "playlists" };

    public async Task<IActionResult> StreamAsync(HttpContext http, ProtocolExecutionContext execution, string? q, int limit, string? types,
        string? sources = null)
    {
        var query = q?.Trim() ?? "";
        if (query.Length is < 1 or > 200 || limit is < 1 or > 200 ||
            !V2Query.TryNames(types, Types, out var selected) || (types != null || http.Request.Query.ContainsKey("types")) && selected.Count == 0 ||
            new[] { "q", "limit", "types", "sources" }.Any(key => http.Request.Query[key].Count > 1)) return new BadRequestResult();
        HashSet<string>? named = null;
        if ((sources != null || http.Request.Query.ContainsKey("sources")) && !V2Query.TrySources(sources, out named)) return new BadRequestResult();
        if (types == null) selected = new(Types, StringComparer.Ordinal);
        var requested = selected.Select(type => type switch { "songs" => "Audio", "albums" => "MusicAlbum", "artists" => "MusicArtist", _ => "Playlist" })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Snapshots are written until the listener leaves; the stream swaps the request's own token for its search deadline.
        var disconnected = http.RequestAborted;
        var reads = new V2SearchSongReads(http, execution, tracks, libraries, requested.Contains("Audio"), logger);
        try
        {
            return await stream.StreamAsync(http, execution, query, limit, requested, PublishAsync, reads.Queue, reads.LibraryItems, named);
        }
        finally { await reads.FinishAsync(); }

        async Task PublishAsync(RankedSearchBatch batch, CancellationToken token)
        {
            IEnumerable<RankedSearchRow> top = batch.Top == null ? [] : [batch.Top];
            var rows = batch.Sections.Values.SelectMany(rows => rows).Concat(batch.Items).Concat(top).DistinctBy(row => row.Id).ToArray();
            var songs = rows.Where(row => row.Section == "songs").ToArray();
            reads.Queue(songs, token);
            // A snapshot waits only for the songs an app shows first and leaves out one further down that nobody has read
            // yet; the last snapshot waits for every song it lists to be read in full.
            var shown = (batch.Sections.GetValueOrDefault("songs") ?? []).Take(V2SearchSongReads.ShownFirst)
                .Concat(batch.Items.Take(V2SearchSongReads.ShownFirst)).Concat(top).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var revision = batch.Revision;
            // When every service answered before anything was shown, as a repeated search's often do, the last snapshot is
            // also the first. It is then sent twice: once after the first reads, and once more when the full reads are done.
            if (batch.Late != null && !reads.Published && reads.FullReadsPending(songs))
            {
                await reads.WaitAsync(songs, shown, full: false, token);
                await V2SearchStream.WriteResponseAsync(http, Snapshot(batch, rows, reads.Tracks, revision++, null), disconnected);
            }
            await reads.WaitAsync(songs, shown, full: batch.Late != null, token);
            await V2SearchStream.WriteResponseAsync(http, Snapshot(batch, rows, reads.Tracks, revision, batch.Late), disconnected);
        }
    }

    private static V2SearchSnapshot Snapshot(RankedSearchBatch batch, RankedSearchRow[] rows, IReadOnlyDictionary<string, V2Track?> read,
        int revision, IReadOnlyList<string>? late)
    {
        var hits = rows.Select(row => Project(row, read.GetValueOrDefault(row.Id))).Where(hit => hit.HasValue)
            .Select(hit => hit!.Value).ToDictionary(hit => hit.Key, hit => hit.Value);
        V2SearchHit[] Hits(IEnumerable<RankedSearchRow> values) => OneHitPerTrack(values
            .Select(row => (Source: row.Id, Hit: hits.GetValueOrDefault(row.Id))).Where(pair => pair.Hit != null)
            .Select(pair => (pair.Source, pair.Hit!)));
        var items = Hits(batch.Items);
        var sections = batch.Sections.ToDictionary(pair => pair.Key, pair => Hits(pair.Value));
        var first = batch.Top == null ? null : hits.GetValueOrDefault(batch.Top.Id);
        // The top hit carries the same alsoOn as its row in the lists.
        var top = first == null ? null : sections.Values.SelectMany(values => values).Concat(items)
            .FirstOrDefault(hit => hit.Kind == first.Kind && hit.Id == first.Id) ?? first;
        var (matches, sourceNames) = Matches(batch.Ranked, read);
        return new(revision, late != null, batch.Providers, matches, sourceNames, top, items, sections, late);
    }

    public async Task<V2Result> LyricsAsync(HttpContext http, ProtocolExecutionContext execution, string? q, int limit)
    {
        var query = q?.Trim() ?? "";
        if (query.Length is < 2 or > 200 || limit is < 1 or > 50 ||
            new[] { "q", "limit" }.Any(key => http.Request.Query[key].Count > 1)) return new(400, null);
        // The read that checks library hits are visible also brings what their tracks need.
        var library = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var result = await lyrics.ReadAsync(http, execution, query, limit, V2TrackReader.LibraryFields, library);
        var found = (await tracks.ReadWithSourcesAsync(http, execution, result.Results.Select(hit => hit.ItemId).ToArray(), false,
            libraryItems: library)).Response;
        var byId = Index(found.Tracks);
        // A service song whose lyrics were found before anyone played it has no stored details yet; its hit names it.
        var named = result.Results.Where(hit => hit.IsExternal && !byId.ContainsKey(hit.ItemId))
            .Select(hit => (Hit: hit, Parsed: LocalLibraryService.ParseExternalResource(hit.ItemId)))
            .Where(item => item.Parsed is { isExternal: true, type: "song", provider: not null, externalId: not null })
            .DistinctBy(item => item.Hit.ItemId)
            .ToDictionary(item => item.Hit.ItemId, item => new Song
            {
                Id = item.Hit.ItemId,
                Title = item.Hit.Title,
                Artist = item.Hit.Artist,
                Artists = [item.Hit.Artist],
                Album = item.Hit.Album ?? "",
                AlbumId = item.Hit.AlbumId,
                ExternalProvider = item.Parsed.provider,
                ExternalId = item.Parsed.externalId
            }, StringComparer.Ordinal);
        if (named.Count > 0)
            foreach (var pair in Index((await tracks.ReadWithSourcesAsync(http, execution, named.Keys.ToArray(), false, named)).Response.Tracks))
                byId.TryAdd(pair.Key, pair.Value);
        var hits = result.Results.Where(hit => byId.ContainsKey(hit.ItemId)).Select(hit =>
            new V2LyricsSearchHit(byId[hit.ItemId], hit.Line, hit.Highlights, hit.Score, hit.Source)).ToArray();
        return new(200, new V2LyricsSearchResponse(hits, result.Truncated));
    }

    internal static Dictionary<string, V2Track> Index(IReadOnlyList<V2Track> values) => values
        .SelectMany(track => track.Aliases.Prepend(track.Id).Select(id => (Id: id, Track: track)))
        .GroupBy(item => item.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Track, StringComparer.Ordinal);

    // Hits per service and section before the cut. Songs already read count as the lists show them: one per track id, and
    // none for a song that couldn't be read. Songs below the cut are not read, so each counts as ranked.
    private static (IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Matches, IReadOnlyDictionary<string, string> Names) Matches(
        IReadOnlyDictionary<string, RankedSearchRow[]> ranked, IReadOnlyDictionary<string, V2Track?> read)
    {
        var matches = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (section, rows) in ranked)
        {
            var counted = new HashSet<(string Source, string Hit)>();
            foreach (var row in rows)
            {
                var source = row.Id;
                var hit = section == "songs" && !read.ContainsKey(source) ? source : HitId(section, source, read.GetValueOrDefault(source));
                if (hit == null) continue;
                foreach (var (id, name) in row.Sources())
                {
                    if (!counted.Add((id, hit))) continue;
                    names.TryAdd(id, name);
                    if (!matches.TryGetValue(id, out var sections)) matches[id] = sections = new Dictionary<string, int>(StringComparer.Ordinal);
                    var counts = (Dictionary<string, int>)sections;
                    counts[section] = counts.GetValueOrDefault(section) + 1;
                }
            }
        }
        return (matches, names);
    }

    // Song rows the track read finds to be one recording share a track id, so they are one hit: the first keeps its place
    // and lists the others' sources in alsoOn.
    private static V2SearchHit[] OneHitPerTrack(IEnumerable<(string Source, V2SearchHit Hit)> values)
    {
        var result = new List<(string Source, V2SearchHit Hit)>();
        foreach (var (source, hit) in values)
        {
            var index = hit.Kind == "track" ? result.FindIndex(known => known.Hit.Kind == "track" && known.Hit.Id == hit.Id) : -1;
            if (index < 0)
            {
                result.Add((source, hit));
                continue;
            }
            var known = result[index];
            var also = (known.Hit.AlsoOn ?? Own(known.Hit, known.Source)).ToList();
            foreach (var entry in hit.AlsoOn ?? Own(hit, source))
                if (also.All(item => item.Source != entry.Source)) also.Add(entry);
            result[index] = (known.Source, known.Hit with { AlsoOn = also });
        }
        return result.Select(item => item.Hit).ToArray();
    }

    private static IReadOnlyList<V2SearchSource> Own(V2SearchHit hit, string source) =>
        V2Ids.IsValidSource(source, V2IdKind.Track) ? [new(hit.Source, hit.SourceName, V2Ids.TrackSource(source))] : [];

    // A service album often comes without an artist id, so its media-server item has no AlbumArtists entry; the album's
    // own credits still name the artist, with an id when the service gave one.
    private static IReadOnlyList<V2Ref> AlbumArtists(JsonElement item, Album? album)
    {
        var credits = V2TrackReader.Refs(item, "AlbumArtists");
        if (album == null) return credits;
        // The media-server item marks service names for other apps; here the album says itself that it is external.
        if (credits.Count > 0) return credits.Select(credit => credit with { Name = ExternalTrackPresentation.Unmarked(credit.Name) }).ToArray();
        if (!string.IsNullOrWhiteSpace(album.Artist)) return [new V2Ref(V2Ids.ArtistRef(album.ArtistId), album.Artist.Trim())];
        return album.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist.Name))
            .Select(artist => new V2Ref(V2Ids.ArtistRef(artist.Id), artist.Name.Trim())).ToArray();
    }

    // Null for a row that can't be a hit: a song without its track, or an id this API has no form for.
    private static string? HitId(string section, string source, V2Track? track) => section switch
    {
        "songs" => track?.Id,
        "albums" => V2Ids.IsValidSource(source, V2IdKind.Album) ? V2Ids.Album(source) : null,
        "artists" => V2Ids.ArtistRef(source),
        _ => V2Ids.IsValidSource(source, V2IdKind.Playlist) ? V2Ids.Playlist(source) : null
    };

    private static KeyValuePair<string, V2SearchHit>? Project(RankedSearchRow row, V2Track? track)
    {
        var item = JsonSerializer.SerializeToElement(row.Item);
        var source = row.Id;
        var name = row.Artist?.Name ?? row.Album?.Title ?? row.Playlist?.Name ?? row.Native?.Name ?? Text(item, "Name") ?? "";
        var external = row.Native == null;
        var artwork = V2ArtworkUrls.For(source, item.TryGetProperty("ImageTags", out var tags) ? Text(tags, "Primary") : null);
        var kind = row.Section switch { "songs" => "track", "albums" => "album", "artists" => "artist", _ => "playlist" };
        var id = HitId(row.Section, source, track);
        if (id == null) return null;
        var hit = new V2SearchHit(id, kind, row.Score, Text(item, "source") ?? "", Text(item, "sourceName") ?? "");
        IReadOnlyList<V2SearchSource>? Copies(V2IdKind copyKind, Func<string, string> v2) => Entries(item, "alsoOn")
            .Where(entry => Text(entry, "id") is { } value && V2Ids.IsValidSource(value, copyKind))
            .Select(entry => new V2SearchSource(Text(entry, "source") ?? "", Text(entry, "sourceName") ?? "", v2(Text(entry, "id")!)))
            .ToArray() is { Length: > 0 } listed ? listed : null;
        hit = kind switch
        {
            "track" => hit with { Track = track, AlsoOn = Copies(V2IdKind.Track, V2Ids.TrackSource) },
            "album" => hit with
            {
                Album = new(id, row.Edition == null ? name : $"{name} ({row.Edition})", AlbumArtists(item, row.Album),
                    V2TrackReader.Int(item, "ProductionYear"), external, artwork)
                { Explicit = row.Album?.IsExplicit, SongCount = SongCount(item, row.Album) },
                AlsoOn = Copies(V2IdKind.Album, V2Ids.Album)
            },
            "artist" => hit with
            {
                Artist = new(id, name, external, artwork, Entries(item, "alsoOn")
                .Where(entry => Text(entry, "id") is { } value && V2Ids.IsValidSource(value, V2IdKind.Artist))
                .Select(entry => new V2SearchSource(Text(entry, "source") ?? "", Text(entry, "sourceName") ?? "", V2Ids.Artist(Text(entry, "id")!))).ToArray(),
                Entries(item, "namesakes").Where(entry => Text(entry, "id") is { } value && V2Ids.IsValidSource(value, V2IdKind.Artist))
                    .Select(entry => new V2Ref(V2Ids.Artist(Text(entry, "id")!), Text(entry, "name") ?? "")).ToArray())
            },
            _ => hit with
            {
                Playlist = new(id, name, row.Playlist?.CuratorName ?? Text(item, "AlbumArtist"),
                row.Playlist?.TrackCount ?? V2TrackReader.Int(item, "ChildCount"), external, artwork)
            }
        };
        return new(source, hit);
    }

    private static string? Text(JsonElement item, string name) => V2TrackReader.String(item, name);
    private static IEnumerable<JsonElement> Entries(JsonElement item, string name) =>
        item.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray() : [];

    // The media server's count of the songs it holds for a library album; a service album's own track count.
    private static int? SongCount(JsonElement item, Album? album)
    {
        if (V2TrackReader.Int(item, "ChildCount") is > 0 and var held) return held;
        if (album?.SongCount is > 0) return album.SongCount;
        return album?.Songs.Count is > 0 and var listed ? listed : null;
    }
}
