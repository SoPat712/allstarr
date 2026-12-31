using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Controllers;
using allstarr.Controllers.ClientApi;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using LibraryItem = allstarr.Core.Music.NativeMusicItem<System.Collections.Generic.Dictionary<string, object?>>;

namespace allstarr.Core.ClientApiV2;

// The library's side of a search: what the media server finds, as rows beside the services'.
public sealed partial class V2SearchStream
{
    // Songs found by the query's words join the media server's own results. A pasted link keeps only what it names.
    private async Task<IReadOnlyList<LibraryItem>> ReadLibraryAsync(SearchRun search, SearchLinkTarget? target)
    {
        var found = await FindInLibraryAsync(search, search.Query, search.Native.ReadAsync(search.Query, search.Token));
        return target == null ? found : found.Where(item => SearchLinkResolver.Keeps(item, target)).ToArray();
    }

    private Task<IReadOnlyList<LibraryItem>> FindInLibraryAsync(SearchRun search, string query, Task<IReadOnlyList<LibraryItem>> searched) =>
        music.WithLibraryWordsAsync(search.Execution, query, search.Requested.Contains("Audio") ? search.Limit : 0, search.Native,
            searched, search.Token, search.Native.KeepChosenAsync);

    private async Task AddLibraryRowsAsync(SearchRun search)
    {
        try
        {
            var owned = await search.Owned;
            if (owned.Count == 0) return;
            var links = await search.SavedLinks;
            var rows = BuildLibraryRows(search, owned, links, search.Native.Spelled);
            await ReadAlbumAnswersAsync(search, rows);
            if (rows.Count > 0) await search.Snapshots.AddLibraryAsync(rows, search.Token, MusicSearchService.LinkedKeys(links), search.Native.Spelled);
        }
        catch (OperationCanceledException) when (search.Token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    // The library knows no typos. Once the services agree on what a misspelt search means, it is asked for that too.
    private void AskLibraryForMeant(SearchRun search, string provider, SearchListing? listing)
    {
        if (listing == null || !search.AsksLibrary || search.FromLink) return;
        search.TopNames.Add((ServiceCatalog.Of(provider), listing.TopNames));
        if (SearchSpelling.Agreed(search.Query, search.TopNames) is { } meant && !search.AskedAgain.ContainsKey(meant))
            search.AskedAgain[meant] = AskLibraryAgainAsync(search, meant);
    }

    private async Task AskLibraryAgainAsync(SearchRun search, string meant)
    {
        await Task.Yield();
        try
        {
            var found = await FindInLibraryAsync(search, meant, search.Native.SearchAgainAsync(meant, search.Token));
            var known = (await search.Owned).Select(item => (item.Kind, item.Id)).ToHashSet();
            // They rank by the words people mean for as long as the services agree on them, so they carry no wording of their own.
            var more = found.Where(item => !known.Contains((item.Kind, item.Id))).Select(item => item with { LibrarySpelling = null }).ToArray();
            if (more.Length == 0) return;
            var links = await music.SavedArtistLinksAsync(search.Execution, ArtistNames(more), search.Token);
            var rows = BuildLibraryRows(search, more, links, null);
            await ReadAlbumAnswersAsync(search, rows);
            if (rows.Count > 0) await search.Snapshots.AddLibraryAsync(rows, search.Token, MusicSearchService.LinkedKeys(links));
        }
        catch (OperationCanceledException) when (search.Token.IsCancellationRequested) { }
        catch (Exception error) { logger?.LogDebug("The library could not be asked for a corrected search ({ErrorType})", error.GetType().Name); }
    }

    // Without the answers an album stays a row of its own: someone may have said that it is another one.
    private async Task ReadAlbumAnswersAsync(SearchRun search, IReadOnlyList<RankedSearchRow> rows)
    {
        var albums = rows.Where(row => row.Native?.Kind == MusicItemKind.Album).ToArray();
        if (albumLinks == null || albums.Length == 0) return;
        try
        {
            var releases = albums.ToLookup(row => row.Native!.Id, row => AlbumMusicBrainzIds.Of(row.Native!.AlbumMetadata?.ProviderIds ?? [])?.Release);
            var answers = await albumLinks.ReadAsync(search.Execution, [.. albums.Select(row => row.Native!.Id)], search.Token,
                id => releases[id].FirstOrDefault());
            foreach (var row in albums) row.AlbumFixes = answers.GetValueOrDefault(row.Native!.Id) ?? [];
        }
        catch (Exception error) when (error is not OperationCanceledException || !search.Token.IsCancellationRequested)
        {
            logger?.LogDebug("Album answers could not be read for a search ({ErrorType})", error.GetType().Name);
        }
    }

    // How well a library item fits what was typed and the library's own spelling of it, and the best of all, which it is ranked by.
    private readonly record struct LibraryFit(double Typed, double? Respelled, double Best);

    private List<RankedSearchRow> BuildLibraryRows(SearchRun search, IReadOnlyList<LibraryItem> owned,
        IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>> links, string? spelled)
    {
        var (query, policy, token) = (search.Query, search.Execution.Policy, search.Token);
        var rows = new List<RankedSearchRow>();

        LibraryFit Fit(Func<string, double> score, string? ownWording = null)
        {
            token.ThrowIfCancellationRequested();
            var typed = score(query);
            double? respelled = spelled == null ? null : score(spelled);
            var best = Math.Max(typed, respelled ?? typed);
            return new(typed, respelled, ownWording == null ? best : Math.Max(best, score(ownWording)));
        }
        IEnumerable<(LibraryItem Item, LibraryFit Fit)> Ranked(string type, MusicItemKind kind, Func<LibraryItem, LibraryFit> fit) =>
            !search.Requested.Contains(type) ? [] : owned.Where(item => item.Kind == kind)
                .Where(item => kind switch
                {
                    MusicItemKind.Song => policy?.Includes(item.ExplicitContentLyrics) != false,
                    MusicItemKind.Album => policy?.Preferences.ExplicitFilter != "CleanOnly" || policy.Includes(item.ExplicitContentLyrics),
                    _ => true
                })
                .Select(item => (Item: item, Fit: fit(item))).OrderByDescending(item => item.Fit.Best).Take(search.Limit);
        RankedSearchRow Add(string section, LibraryItem item, LibraryFit fit, double typed)
        {
            var row = new RankedSearchRow(LabelledItem(item.Payload, fit.Best, search.Library.Id, search.Library.Name), section, Native: AsObjectPayload(item));
            row.Scores[query] = typed;
            rows.Add(row);
            return row;
        }

        // A song found by the query's words in another spelling or order also scores against the library's own wording.
        foreach (var (song, fit) in Ranked("Audio", MusicItemKind.Song, song => Fit(text => SearchRelevanceRanker.ScoreSong(text, song.Name, song.ArtistText,
                     song.AlbumText, song.AlbumArtistText, song.DurationSeconds, provenRecording: true, cancellationToken: token), song.LibrarySpelling)))
        {
            var row = Add("songs", song, fit, song.LibrarySpelling != null ? fit.Best : fit.Typed);
            if (spelled != null && fit.Respelled is { } respelled) row.Scores[spelled] = respelled;
        }
        foreach (var (album, fit) in Ranked("MusicAlbum", MusicItemKind.Album, album => Fit(text => album.AlbumMetadata != null
                     ? SearchRelevanceRanker.ScoreAlbum(text, album.AlbumMetadata, token) : ScoreName(text, album, token))))
            Add("albums", album, fit, ScoreName(query, album, token));
        foreach (var (artist, fit) in Ranked("MusicArtist", MusicItemKind.Artist, artist => Fit(text =>
                     SearchRelevanceRanker.ScoreArtist(text, artist.Name, artist.ArtistText, cancellationToken: token))))
        {
            var row = Add("artists", artist, fit, fit.Typed);
            if (links.GetValueOrDefault(artist.Name) is { Count: > 0 } linked) Combine(row.Item, artist, search.Library, linked);
        }
        foreach (var (playlist, fit) in Ranked("Playlist", MusicItemKind.Playlist, playlist => Fit(text => ScoreName(text, playlist, token))))
            Add("playlists", playlist, fit, fit.Typed);
        return rows;
    }

    private static double ScoreName(string query, LibraryItem item, CancellationToken token) =>
        SearchRelevanceRanker.Score(query, item.Name, item.ArtistText, cancellationToken: token);

    // A library artist that songs tie to service artists is one combined entry: labelled Allstarr, with every part in alsoOn.
    private void Combine(JsonObject item, LibraryItem artist, ItemDetailsProvider library, IReadOnlyList<LibraryArtistLink> linked)
    {
        item["alsoOn"] = JsonSerializer.SerializeToNode(new[] { new { source = library.Id, sourceName = library.Name, id = artist.Id } }
            .Concat(linked.Select(link => new
            {
                source = link.ProviderId,
                sourceName = registry.TryGet(link.ProviderId, out var descriptor) ? descriptor!.DisplayName : link.ProviderId,
                id = ProtocolProviderGateway.ProtocolItemId(new(link.ProviderId, ProviderResourceKind.Artist, link.ArtistId))
            })));
        item["source"] = CombinedSource;
        item["sourceName"] = CombinedSourceName;
    }

    private static NativeMusicItem<object> AsObjectPayload(LibraryItem item) =>
        new(item.Kind, item.Id, item.Name, item.ArtistText, item.Payload)
        {
            AlbumMetadata = item.AlbumMetadata,
            DurationSeconds = item.DurationSeconds,
            PlayCount = item.PlayCount,
            ExplicitContentLyrics = item.ExplicitContentLyrics,
            AlbumText = item.AlbumText,
            AlbumArtistText = item.AlbumArtistText,
            LibrarySpelling = item.LibrarySpelling
        };

    // The media server's search. With libraryItems, the songs it finds also bring what their tracks are built from and are
    // kept there, so building the tracks doesn't read them again.
    private sealed class NativeSearch(JellyfinProxyService proxy, IHeaderDictionary headers, ProtocolExecutionContext context,
        ILibrarySpellings? spellings, ListeningLibraries? libraries, ConcurrentDictionary<string, JsonElement>? libraryItems,
        int limit, HashSet<string> types) : INativeMusicSearch<Dictionary<string, object?>>
    {
        // The music libraries the listener chose, when that is fewer than they can open; null searches all of them.
        private Task<IReadOnlyList<string>?>? chosen;

        /// <summary>The library's own spelling of the query, when it differs ("cybersex" → "Cyber Sex").</summary>
        public string? Spelled { get; private set; }

        public async Task<IReadOnlyList<LibraryItem>> ReadAsync(string query, CancellationToken token)
        {
            // Both searches share the listener's choice of libraries, read once.
            chosen ??= ChosenAsync(token);
            // The media server can't split a joined word, so it is asked again with the library's own spelling. That starts
            // first because it leaves this thread at once, and the typed search may not.
            var respelled = RespelledAsync(query, token);
            var typed = QueryAsync(query, token);
            var found = await typed;
            var more = await respelled;
            return more.Count == 0 ? found : found.Concat(more).DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }

        private async Task<IReadOnlyList<LibraryItem>> RespelledAsync(string query, CancellationToken token)
        {
            if (spellings == null) return [];
            // The spelling is read from the database, which answers on the calling thread.
            await Task.Yield();
            try { Spelled = await spellings.RespellAsync(context, query, token); }
            catch (Exception error) when (error is not OperationCanceledException) { Spelled = null; }
            return Spelled == null ? [] : await QueryAsync(Spelled, token);
        }

        public Task<IReadOnlyList<LibraryItem>> SearchAgainAsync(string spelling, CancellationToken token) => QueryAsync(spelling, token);

        // The stream starts its library search itself, through ReadAsync.
        public Task<IReadOnlyList<LibraryItem>> SearchAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<LibraryItem>>([]);

        private async Task<IReadOnlyList<string>?> ChosenAsync(CancellationToken token)
        {
            if (libraries == null) return null;
            try { return await libraries.NarrowedAsync(context, token); }
            // Search never fails over the choice; it searches every library instead.
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
        }

        /// <summary>Keeps the library songs in the libraries the listener chose; all of them without a choice.</summary>
        public async Task<IReadOnlyList<string>> KeepChosenAsync(IReadOnlyList<string> ids, CancellationToken token) =>
            libraries != null && await (chosen ??= ChosenAsync(token)) is { } selected
                ? await libraries.KeepInAsync(context, ids, selected, token) : ids;

        // One search per chosen library. Playlists belong to no music library, so they are searched on their own.
        private async Task<IReadOnlyList<LibraryItem>> QueryAsync(string query, CancellationToken token)
        {
            var selected = await (chosen ??= ChosenAsync(token));
            if (selected == null) return await QueryAsync(query, types.ToArray(), null, token);
            var inLibraries = types.Where(type => !type.Equals("Playlist", StringComparison.OrdinalIgnoreCase)).ToArray();
            var searches = inLibraries.Length == 0 ? [] : selected.Select(library => QueryAsync(query, inLibraries, library, token)).ToList();
            if (inLibraries.Length < types.Count) searches.Add(QueryAsync(query, ["Playlist"], null, token));
            return (await Task.WhenAll(searches)).SelectMany(found => found).DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }

        private async Task<IReadOnlyList<LibraryItem>> QueryAsync(string query, string[] queryTypes, string? library, CancellationToken token)
        {
            var parameters = new Dictionary<string, string>
            {
                ["SearchTerm"] = query,
                ["IncludeItemTypes"] = string.Join(',', queryTypes),
                ["Fields"] = "ProviderIds",
                ["Recursive"] = "true",
                ["Limit"] = limit.ToString(CultureInfo.InvariantCulture)
            };
            if (library != null) parameters["ParentId"] = library;
            if (queryTypes.Contains("Audio", StringComparer.OrdinalIgnoreCase)) AskForTracks(parameters);
            // An album hit says how many of its songs the library holds.
            if (queryTypes.Contains("MusicAlbum", StringComparer.OrdinalIgnoreCase)) parameters["Fields"] += ",ChildCount";
            try { return await ReadItemsAsync(parameters, token); }
            catch (HttpRequestException) { return []; }
        }

        public async Task<IReadOnlyList<LibraryItem>> GetSongsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
        {
            if (ids.Count == 0) return [];
            var parameters = new Dictionary<string, string>
            {
                ["Ids"] = string.Join(',', ids),
                ["IncludeItemTypes"] = "Audio",
                ["Limit"] = ids.Count.ToString(CultureInfo.InvariantCulture)
            };
            AskForTracks(parameters);
            return (await ReadItemsAsync(parameters, cancellationToken))
                .Where(item => item.Kind == MusicItemKind.Song && ids.Contains(item.Id, StringComparer.Ordinal))
                .DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }

        private void AskForTracks(Dictionary<string, string> parameters)
        {
            if (libraryItems == null) return;
            parameters["Fields"] = V2TrackReader.LibraryFields;
            parameters["enableUserData"] = "true";
        }

        private async Task<IReadOnlyList<LibraryItem>> ReadItemsAsync(Dictionary<string, string> parameters, CancellationToken token)
        {
            var (body, status) = await proxy.GetJsonAsync(JellyfinItemRoutes.Items(context.VerifiedBackendPrincipalId), parameters, headers, token);
            using (body)
            {
                if (status != 200 || body?.RootElement.TryGetProperty("Items", out var rows) != true) return [];
                Keep(rows);
                return rows.EnumerateArray().Select(Read).OfType<LibraryItem>().ToArray();
            }
        }

        // A song that came back without its media or the listener's data was not read as asked; its track reads it again.
        private void Keep(JsonElement rows)
        {
            if (libraryItems == null) return;
            foreach (var item in rows.EnumerateArray())
                if (item.TryGetProperty("Type", out var type) && type.GetString() == "Audio" &&
                    item.TryGetProperty("Id", out var id) && id.GetString() is { Length: > 0 } itemId &&
                    item.TryGetProperty("MediaSources", out var media) && media.ValueKind == JsonValueKind.Array &&
                    item.TryGetProperty("UserData", out var data) && data.ValueKind == JsonValueKind.Object)
                    libraryItems[itemId] = item.Clone();
        }

        public async Task<LibraryItem?> GetSongAsync(string id, CancellationToken cancellationToken)
        {
            var (body, status) = await proxy.GetJsonAsync(JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, id),
                null, headers, cancellationToken);
            using (body)
            {
                if (status != 200 || body == null || !body.RootElement.TryGetProperty("Id", out var found) || found.GetString() != id)
                    return null;
                return Read(body.RootElement) is { Kind: MusicItemKind.Song } song ? song : null;
            }
        }

        private static LibraryItem? Read(JsonElement item) =>
            JellyfinController.ToNativeSearchItem(item.Deserialize<Dictionary<string, object?>>() ?? []);
    }
}
