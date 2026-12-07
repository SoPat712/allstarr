using System.Globalization;
using System.Runtime.CompilerServices;
using allstarr.Core.ClientApi;
using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;

namespace allstarr.Core.ClientApiV2;

public sealed class V2MeEndpoints(ClientListeningHistory history, ListeningHistoryImportService imports,
    ListeningHistoryResolution resolution, ListeningStatsService stats, TasteService taste, SoundProfileService sound,
    IDurableRuntimeSettings settings, V2TrackReader tracks, ListeningLibraries libraries, V2RowIds rowIds, V2RowRefs? rowRefs = null,
    V2RowIdMemo? rowIdMemo = null, V2StatsSongMemo? songMemo = null, V2StatsRowsWarmer? warmer = null)
{
    /// <summary>Set on a warm-up's own request: its rows are worked out afresh, for listeners' reads to answer from.</summary>
    internal static readonly object FreshRows = new();

    internal async Task<V2Result> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string resource)
    {
        var query = http.Request.Query;
        var allowed = resource switch
        {
            "history" or "history/rows" => new[] { "limit", "before" },
            "stats" => ["period", "year", "timeZoneId"],
            "history/imports/recheck" => ["examples"],
            _ => []
        };
        if (query.Any(item => allowed.Contains(item.Key) && item.Value.Count != 1)) return new(400, null);
        string? Value(string key) => query.TryGetValue(key, out var value) ? value.ToString() : null;
        var token = execution.CancellationToken;
        var owner = execution.Principal!.UserId;
        try
        {
            switch (resource)
            {
                case "history":
                    if (!int.TryParse(Value("limit") ?? "50", NumberStyles.None, CultureInfo.InvariantCulture, out var limit)) return new(400, null);
                    var page = await history.ReadAsync(execution, limit, Value("before"));
                    var historyTracks = await TrackMapAsync(http, execution, page.Plays.Select(play => play.ItemId));
                    // A known song shows its own cover, as everywhere else; looking art up by name is for songs no longer found.
                    return new(200, new V2HistoryPage(page.Plays.Select(play => play.ItemId == null ? null : historyTracks.GetValueOrDefault(play.ItemId))
                        .Zip(page.Plays, (track, play) => new V2HistoryPlay(track, play.Title, play.Artist, play.Album, play.DurationMs,
                            track?.Artwork ?? (string.IsNullOrWhiteSpace(play.Artist) ? null : V2ListeningStats.Artwork(play.Artist, title: play.Title)),
                            play.PlayedAt, play.IsExternal, play.Provider)
                        { PlayId = play.PlayId }).ToArray(), page.Next));
                case "history/rows":
                    if (!int.TryParse(Value("limit") ?? "50", NumberStyles.None, CultureInfo.InvariantCulture, out var rowLimit)) return new(400, null);
                    return new(200, await HistoryRowsAsync(http, execution, await history.ReadAsync(execution, rowLimit, Value("before"))));
                case "history/imports":
                    return new(200, await imports.ListAsync(new(owner, execution.Protocol.ToString().ToLowerInvariant(), execution.BackendInstanceId), 50, token));
                case "history/imports/recheck":
                    if (Value("examples") is not (null or "true" or "false")) return new(400, null);
                    var recheck = await resolution.RecheckAsync(execution, token);
                    // An app that shows only the counts asks without the examples, which are 200 songs read in full.
                    if (Value("examples") == "false") recheck = recheck with { Examples = [] };
                    var matched = await TrackMapAsync(http, execution, recheck.Examples.Select(song => V2Ids.Track(song.RecordingId)));
                    return new(200, new V2HistoryRecheck(recheck.Songs, recheck.Unchecked, recheck.Doubtful, recheck.DoubtfulPlays,
                        recheck.Examples.Select(song => new V2HistoryRecheckSong(matched.GetValueOrDefault(V2Ids.Track(song.RecordingId)),
                            V2Ids.Track(song.RecordingId), song.Title, song.Artist, song.Album, song.MatchedTitle, song.MatchedArtist,
                            song.MatchedAlbum, song.Verdict, song.Plays)).ToArray()));
                case "stats":
                    int? year = null;
                    if (Value("year") is { } value)
                    {
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return new(400, null);
                        year = parsed;
                    }
                    var listening = await stats.GetAsync(execution, Value("period"), year, token, Value("timeZoneId"));
                    return new(200, new V2ListeningStats(listening, await StatsSongsAsync(http, execution, listening),
                        listening.FirstSong == null ? null : (await StatsSongsAsync(http, execution, listening with { TopSongs = [listening.FirstSong] }, remember: false)).Single()));
                case "sound":
                    var profile = await sound.GetAsync(owner, token);
                    return profile == null ? new(404, null) : new(200, profile);
                case "taste":
                    var tasteProfile = await taste.GetCachedAsync(owner, token);
                    return new(200, new V2TasteProfile(ClientTasteLayer.From(tasteProfile.Lately), ClientTasteLayer.From(tasteProfile.Usually),
                        tasteProfile.LatelyWeight, tasteProfile.Paused, tasteProfile.UseImportedHistory, tasteProfile.Nudges));
                case "preferences":
                    return new(200, await PreferencesAsync(execution));
                default:
                    return new(404, null);
            }
        }
        catch (ArgumentException) { return new(400, null); }
        catch (UnauthorizedAccessException) { return new(404, null); }
    }

    /// <summary>Changes only the fields sent: the heart action, the chosen libraries, the starting artists, or several.</summary>
    public async Task<V2Result> UpdatePreferencesAsync(ProtocolExecutionContext execution, V2Preferences request)
    {
        if (request.HeartAction == null && request.Libraries == null && request.StartingArtists == null && request.PrivateListening == null ||
            request.HeartAction is not (null or "heart" or "keep" or "addToLibrary")) return new(400, null);
        try
        {
            if (request.HeartAction != null)
                await settings.UpdateHeartActionAsync(execution.Principal!.UserId, request.HeartAction, execution.CancellationToken);
            if (request.StartingArtists != null)
                await settings.UpdateStartingArtistsAsync(execution.Principal!.UserId, request.StartingArtists, execution.CancellationToken);
            if (request.PrivateListening is { } privateListening)
                await taste.SetPausedAsync(execution.Principal!.UserId, privateListening, execution.CancellationToken);
            if (request.Libraries != null && await libraries.UpdateAsync(execution, request.Libraries.Selected, execution.CancellationToken) == null)
                return new(503, null);
            return new(200, await PreferencesAsync(execution));
        }
        catch (RuntimeSettingConflictException) { return new(409, null); }
        catch (ArgumentException) { return new(400, null); }
        catch (HttpRequestException) { return new(503, null); }
    }

    private async Task<V2Preferences> PreferencesAsync(ProtocolExecutionContext execution)
    {
        var token = execution.CancellationToken;
        var heart = (await settings.GetPreferencesAsync(execution.Principal!.UserId, token)).Values.HeartAction ?? "keep";
        var starting = (await settings.GetStartingArtistsAsync(execution.Principal!.UserId, token))?.Names ?? [];
        var privateListening = (await taste.GetCachedAsync(execution.Principal!.UserId, token)).Paused;
        ListeningLibraryChoice? choice;
        try { choice = await libraries.ReadAsync(execution, token); }
        catch (HttpRequestException) { choice = null; }
        return new(heart, choice == null ? null
            : new(choice.Selected, choice.Available.Select(library => new V2MusicLibrary(library.Id, library.Name)).ToArray(), choice.Revision), starting, privateListening);
    }

    // Plays as light rows: the ids a track read gives each song, beside what the play recorded, so a long history shows
    // at once and listener facts come from /tracks/facts.
    private async Task<V2HistoryRows> HistoryRowsAsync(HttpContext http, ProtocolExecutionContext execution, ClientHistoryPage page)
    {
        var rows = await RowsAsync(http, execution, page.Plays.Select(play => play.ItemId));
        return new(page.Plays.Select(play =>
        {
            var byName = string.IsNullOrWhiteSpace(play.Artist) ? null : V2ListeningStats.Artwork(play.Artist, title: play.Title);
            if (play.ItemId == null || !rows.TryGetValue(play.ItemId, out var row))
                return new V2HistoryRow(null, [], null, play.Title, string.IsNullOrWhiteSpace(play.Artist) ? [] : [new(null, play.Artist)],
                    string.IsNullOrWhiteSpace(play.Album) ? null : new(null, play.Album), play.DurationMs, byName, play.PlayedAt, play.IsExternal, play.Provider)
                { PlayId = play.PlayId };
            var inLibrary = row.Id.LibraryItemId != null;
            // A service song's current details can lack an album or artist the play recorded; the recorded one stands in, without an id.
            IReadOnlyList<V2Ref> artists = row.Refs.Artists.Count > 0 || string.IsNullOrWhiteSpace(play.Artist) ? row.Refs.Artists : [new(null, play.Artist)];
            var album = row.Refs.Album ?? (string.IsNullOrWhiteSpace(play.Album) ? null : new V2AlbumRef(null, play.Album));
            return new V2HistoryRow(row.Id.Id, row.Id.Aliases, row.Id.LibraryItemId, play.Title, artists, album, play.DurationMs,
                inLibrary ? row.Refs.Artwork : row.Refs.Artwork ?? byName, play.PlayedAt, !inLibrary, inLibrary ? null : play.Provider)
            { PlayId = play.PlayId };
        }).ToArray(), page.Next);
    }

    // A recap stays the same until the listener plays again, so its rows are worked out once for it, not on every open.
    // The warm-up works them out afresh after each play, for the app's next open to find.
    private async Task<IReadOnlyList<V2StatsSong>> StatsSongsAsync(HttpContext http, ProtocolExecutionContext execution, ListeningStats listening, bool remember = true)
    {
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        if (remember && !http.Items.ContainsKey(FreshRows) && songMemo?.Get(owner, listening) is { } known) return known;
        // Top songs are light rows, as history is: a recap reads them on every open, so their ids are remembered.
        var songRows = await RowsAsync(http, execution, listening.TopSongs.Select(song => song.ItemId), remembered: true);
        var songs = listening.TopSongs.Select(song =>
        {
            var byName = V2ListeningStats.Artwork(song.Artist, title: song.Title);
            IReadOnlyList<V2Ref> counted = string.IsNullOrWhiteSpace(song.Artist) ? [] : [new(null, song.Artist)];
            if (song.ItemId == null || !songRows.TryGetValue(song.ItemId, out var row))
                return new V2StatsSong(null, [], null, song.Title, song.Artist, counted,
                    string.IsNullOrWhiteSpace(song.Album) ? null : new(null, song.Album), song.PlayCount, byName);
            // Names read as the plays were counted, as v1 shows them; the refs give the ids pages open by.
            return new V2StatsSong(row.Id.Id, row.Id.Aliases, row.Id.LibraryItemId, song.Title, song.Artist,
                row.Refs.Artists.Count > 0 ? row.Refs.Artists : counted,
                string.IsNullOrWhiteSpace(song.Album) ? row.Refs.Album : new(row.Refs.Album?.Id, song.Album), song.PlayCount, row.Refs.Artwork ?? byName);
        }).ToArray();
        if (remember) songMemo?.Set(owner, listening, songs);
        return songs;
    }

    // Each song's track ids and refs as a track read gives them, without reading the tracks. Library songs take their
    // artists, album and picture from one media-server read; only the few service songs need a whole track read. Songs
    // repeat from read to read, so each song's refs are kept for a while. A song neither read returns is left out; a
    // remembered read also remembers that for a while, so a recap does not ask for it on every open.
    private async Task<Dictionary<string, (V2RowId Id, V2RowRefs.Entry Refs)>> RowsAsync(HttpContext http, ProtocolExecutionContext execution,
        IEnumerable<string?> itemIds, bool remembered = false)
    {
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        var wanted = itemIds.OfType<string>().Where(id => V2Ids.TryDecode(id, V2IdKind.Track, out _)).Distinct(StringComparer.Ordinal).ToArray();
        var fresh = http.Items.ContainsKey(FreshRows);
        var ids = remembered && rowIdMemo != null
            ? await RememberedIdsAsync(execution, owner, wanted, fresh, rowIdMemo)
            : await rowIds.ResolveAsync(execution, wanted);
        var refs = new Dictionary<string, V2RowRefs.Entry?>(StringComparer.Ordinal);
        // Kept per song and library copy, so a song added to the library since is read again as that copy.
        string Kept(string source) => source + "\n" + ids[source].LibraryItemId;
        // The warm-up asks again for songs not found before; a listener's recap answers from what it found.
        foreach (var source in ids.Keys)
            if (rowRefs?.Get(owner, Kept(source), missing: remembered && !fresh) is { } known) refs[source] = known;
        var kept = refs.Keys.ToHashSet(StringComparer.Ordinal);
        var library = ids.Where(pair => pair.Value.LibraryItemId != null && !refs.ContainsKey(pair.Key)).ToArray();
        var read = await tracks.LibraryRefsAsync(http, execution, library.Select(pair => pair.Value.LibraryItemId!).Distinct(StringComparer.Ordinal).ToArray());
        foreach (var (source, id) in library)
            refs[source] = read.GetValueOrDefault(id.LibraryItemId!) is { } local ? new(local.Artists, local.Album, local.Artwork) : null;
        var services = ids.Where(pair => pair.Value.LibraryItemId == null && !refs.ContainsKey(pair.Key)).Select(pair => pair.Key).ToArray();
        var serviceTracks = await TrackMapAsync(http, execution, services);
        foreach (var source in services)
            refs[source] = serviceTracks.GetValueOrDefault(source) is { } track ? new(track.Artists, track.Album, track.Artwork) : null;
        var result = new Dictionary<string, (V2RowId Id, V2RowRefs.Entry Refs)>(StringComparer.Ordinal);
        foreach (var (source, entry) in refs)
        {
            // Only what was just read is kept, so an entry ages out from when it was read, not from when it was last used.
            if (!kept.Contains(source) && (entry != null || remembered)) rowRefs?.Set(owner, Kept(source), entry ?? V2RowRefs.Missing);
            if (entry == null || ReferenceEquals(entry, V2RowRefs.Missing)) continue;
            result[source] = (ids[source], entry);
        }
        return result;
    }

    // Only songs never worked out, or out for too long, are worked out now; each song's ids stand on their own. Ids
    // past their time still answer while the warm-up works them out again behind this read.
    private async Task<IReadOnlyDictionary<string, V2RowId>> RememberedIdsAsync(ProtocolExecutionContext execution, Guid owner,
        string[] wanted, bool fresh, V2RowIdMemo memo)
    {
        var ids = new Dictionary<string, V2RowId>(StringComparer.Ordinal);
        var due = false;
        if (!fresh)
            foreach (var source in wanted)
                if (memo.Get(owner, source, out var old) is { } id)
                {
                    ids[source] = id;
                    due |= old;
                }
        var unknown = wanted.Where(source => !ids.ContainsKey(source)).ToArray();
        if (unknown.Length > 0)
            foreach (var (source, id) in await rowIds.ResolveAsync(execution, unknown))
            {
                ids[source] = id;
                memo.Set(owner, source, id);
            }
        if (due) warmer?.Request(owner);
        return ids;
    }

    private async Task<Dictionary<string, V2Track>> TrackMapAsync(HttpContext http, ProtocolExecutionContext execution, IEnumerable<string?> ids)
    {
        var valid = ids.OfType<string>().Where(id => V2Ids.TryDecode(id, V2IdKind.Track, out _)).Distinct(StringComparer.Ordinal).ToArray();
        if (valid.Length == 0) return new(StringComparer.Ordinal);
        var read = await tracks.ReadAsync(http, execution, valid, false);
        return read.Tracks.SelectMany(track => track.Aliases.Append(track.Id).Select(id => (Id: id, Track: track)))
            .DistinctBy(item => item.Id, StringComparer.Ordinal).ToDictionary(item => item.Id, item => item.Track, StringComparer.Ordinal);
    }
}

/// <summary>
/// Each recap's top songs as rows, kept beside the recap they were worked out for and gone with it. The recap service
/// answers with the same recap until the listener's plays change, so opening it again reads no song.
/// </summary>
public sealed class V2StatsSongMemo
{
    private sealed record Kept(Guid Owner, IReadOnlyList<V2StatsSong> Songs);
    private readonly ConditionalWeakTable<ListeningStats, Kept> entries = new();

    public IReadOnlyList<V2StatsSong>? Get(Guid owner, ListeningStats recap) =>
        entries.TryGetValue(recap, out var kept) && kept.Owner == owner ? kept.Songs : null;

    public void Set(Guid owner, ListeningStats recap, IReadOnlyList<V2StatsSong> songs) => entries.AddOrUpdate(recap, new(owner, songs));
}
