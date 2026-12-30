using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Builds the one native track shape. A song in the library is read from the library, so local files always win;
/// everything else comes from the stored service metadata. Saved, plays, keep, match and lyrics come from the same
/// reader the v1 item details use, which also applies the listener's source and explicit-content choices.
/// </summary>
public sealed class V2TrackReader(
    ItemDetailsReader details,
    JellyfinProxyService jellyfin,
    ITrackIdentityService identities,
    IProviderRegistry registry,
    ILibraryIndexService libraryIndex,
    ILibraryItemAccess libraryAccess,
    V2LibraryArtists? libraryArtists = null,
    V2RowIds? rowIds = null,
    Music.LibraryFileDamage? fileDamage = null)
{
    internal const string LibraryFields = "MediaSources,ProviderIds";
    private static readonly HashSet<string> LosslessCodecs = new(StringComparer.OrdinalIgnoreCase)
        { "flac", "alac", "wav", "aiff", "ape", "wavpack", "pcm_s16le", "pcm_s24le", "pcm_s32le" };

    /// <summary>
    /// <paramref name="storedSongs"/>, by id, are the copies the caller already holds of some of the songs, such as a
    /// playlist's stored rows; a song nothing fresher is stored for is read from them instead of from its service.
    /// </summary>
    public async Task<V2TracksResponse> ReadAsync(HttpContext http, ProtocolExecutionContext execution, IReadOnlyList<string> ids,
        bool includeAlbums, IReadOnlyDictionary<string, Song>? storedSongs = null) =>
        (await ReadWithSourcesAsync(http, execution, ids, includeAlbums, storedSongs: storedSongs)).Response;

    /// <summary>
    /// Also returns, for each returned track id, the library or service item it was read from. A service song reads as
    /// a library copy only when <paramref name="keepCopies"/>, when given, keeps that copy. Library songs found in
    /// <paramref name="libraryItems"/>, read by the caller with user data and <see cref="LibraryFields"/>, are not read again.
    /// Without <paramref name="matchSummaries"/>, a track's match is its stored decision, not weighed against the library.
    /// </summary>
    internal async Task<(V2TracksResponse Response, IReadOnlyDictionary<string, string> Sources)> ReadWithSourcesAsync(HttpContext http,
        ProtocolExecutionContext execution, IReadOnlyList<string> ids, bool includeAlbums,
        IReadOnlyDictionary<string, Song>? searchSongs = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>>? keepCopies = null,
        IReadOnlyDictionary<string, JsonElement>? libraryItems = null, bool matchSummaries = true,
        IReadOnlyDictionary<string, Song>? storedSongs = null)
    {
        var token = execution.CancellationToken;
        var requested = ids.Distinct(StringComparer.Ordinal).ToArray();
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in requested)
            if (V2Ids.TryDecode(id, V2IdKind.Track, out var decoded))
                sources[id] = decoded.Recording is { } recording ? CanonicalRecordingRecord.DefaultPublicId(recording) : decoded.Source!;
        var resolveAs = await V2RowIds.ResolveAsAsync(libraryIndex, execution, sources);

        // A service song that is also in the library reads as the library copy.
        var external = resolveAs.Values.Where(IsExternal).Distinct(StringComparer.Ordinal).ToArray();
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (external.Length > 0)
        {
            IReadOnlyDictionary<string, CanonicalRecordingIdentity?> known;
            using (RequestTiming.Current?.Stage("resolve"))
                known = await identities.ResolveRecordingsAsync(execution.RequireActor(), external, token);
            // A song from a service that can't play it, such as a ListenBrainz like, reads as its recording.
            foreach (var id in external)
                if (known.GetValueOrDefault(id) is { } recording &&
                    RecordingOnlySongs.IsRecordingOnly(registry, LocalLibraryService.ParseExternalResource(id).provider))
                    copies[id] = CanonicalRecordingRecord.DefaultPublicId(recording.Id);
            var lookups = external.Where(id => known.GetValueOrDefault(id) != null).Select(id =>
            {
                var parsed = LocalLibraryService.ParseExternalResource(id);
                var identity = known[id]!;
                return new LibraryRecordingLookup(id, identity.Id, identity.Isrc, registry.ResolveProviderId(parsed.provider!), parsed.externalId);
            }).ToArray();
            if (lookups.Length > 0)
                using (RequestTiming.Current?.Stage("owned"))
                    foreach (var pair in await KeptAsync(await libraryIndex.FindKnownRecordingTracksAsync(execution, lookups, token))) copies[pair.Key] = pair.Value;
        }
        // A library song read as its recording keeps its own file when the recording names no copy.
        var targets = sources.ToDictionary(pair => pair.Key, pair => copies.GetValueOrDefault(resolveAs[pair.Key]) ?? pair.Value, StringComparer.Ordinal);
        var targetIds = targets.Values.Distinct(StringComparer.Ordinal).ToArray();

        // Facts also decide what this listener may see: anything they leave out is reported missing.
        // Songs the search read are also the fuller copies below; stored copies only stand in for what nothing else holds.
        var observedSongs = storedSongs is not { Count: > 0 } ? searchSongs
            : searchSongs is not { Count: > 0 } ? storedSongs
            : storedSongs.Concat(searchSongs).GroupBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal);
        var (read, detailSongs) = await details.ReadWithSongsAsync(http, execution, targetIds, observedSongs: observedSongs, libraryItems: libraryItems,
            matchSummaries: matchSummaries);
        var facts = read.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var matchesLeftOut = read.MatchesLeftOut;
        // A service song not played or saved yet has no recording to find its library copy by; its ISRC still names one.
        var unowned = targetIds.Where(id => IsExternal(id) && !copies.ContainsValue(id) &&
            !string.IsNullOrWhiteSpace((detailSongs.GetValueOrDefault(id) ?? searchSongs?.GetValueOrDefault(id))?.Isrc)).Select(id =>
        {
            var parsed = LocalLibraryService.ParseExternalResource(id);
            return parsed.provider is null or "allstarr" || parsed.externalId == null ? null : new LibraryRecordingLookup(id, null,
                (detailSongs.GetValueOrDefault(id) ?? searchSongs!.GetValueOrDefault(id))!.Isrc, registry.ResolveProviderId(parsed.provider), parsed.externalId);
        }).OfType<LibraryRecordingLookup>().ToArray();
        if (unowned.Length > 0)
        {
            IReadOnlyDictionary<string, string> owned;
            using (RequestTiming.Current?.Stage("owned"))
                owned = await KeptAsync(await libraryIndex.FindKnownRecordingTracksAsync(execution, unowned, token));
            if (owned.Count > 0)
            {
                targets = targets.ToDictionary(pair => pair.Key, pair => owned.GetValueOrDefault(pair.Value) ?? pair.Value, StringComparer.Ordinal);
                var added = owned.Values.Distinct(StringComparer.Ordinal).Where(id => !facts.ContainsKey(id)).ToArray();
                targetIds = targets.Values.Distinct(StringComparer.Ordinal).ToArray();
                if (added.Length > 0)
                {
                    var (copiesRead, _) = await details.ReadWithSongsAsync(http, execution, added, matchSummaries: matchSummaries);
                    foreach (var item in copiesRead.Items) facts[item.Id] = item;
                    matchesLeftOut |= copiesRead.MatchesLeftOut;
                }
            }
        }
        // A song the search already read is the fuller copy; it gets the same stored media facts as the rest.
        var songs = new Dictionary<string, Song>(detailSongs, StringComparer.Ordinal);
        var observed = searchSongs?.Where(pair => songs.ContainsKey(pair.Key)).ToArray() ?? [];
        foreach (var (id, song) in observed) songs[id] = song;
        if (observed.Length > 0 && identities is ITrackMediaFactsStore mediaFacts)
            using (RequestTiming.Current?.Stage("store"))
                await mediaFacts.ApplyStoredMediaFactsAsync(execution.RequireActor(), observed.Select(pair => pair.Value).ToArray(), execution.CancellationToken);
        Dictionary<string, LibraryItem> library;
        using (RequestTiming.Current?.Stage("library"))
            library = await ReadLibraryAsync(http, execution, targetIds.Where(id => !IsExternal(id) && facts.ContainsKey(id)).ToArray(), libraryItems);
        // Library songs Allstarr added carry the transitions it measured then; it never reads the media server's other files.
        IReadOnlyDictionary<Guid, Music.TrackTransitions>? libraryTransitions = null;
        var libraryRecordings = library.Keys.Select(id => Guid.TryParse(facts.GetValueOrDefault(id)?.CanonicalRecordingId, out var recording) ? recording : (Guid?)null)
            .OfType<Guid>().Distinct().ToArray();
        if (libraryRecordings.Length > 0 && identities is ITrackMediaFactsStore transitionsStore)
            using (RequestTiming.Current?.Stage("transitions"))
                libraryTransitions = await transitionsStore.ReadRecordingTransitionsAsync(libraryRecordings, token);
        IReadOnlyDictionary<string, Music.LibraryFileDamageMark>? damaged = null;
        if (library.Count > 0 && fileDamage != null)
            using (RequestTiming.Current?.Stage("damage"))
                damaged = await fileDamage.ReadAsync(execution, library.Keys, token);

        var tracks = new List<V2Track>();
        var albums = includeAlbums ? new Dictionary<string, V2AlbumSummary>(StringComparer.Ordinal) : null;
        var missing = new List<string>();
        var returned = new Dictionary<string, int>(StringComparer.Ordinal);
        var readFrom = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in requested)
        {
            var target = targets.GetValueOrDefault(id);
            var item = target == null ? null : facts.GetValueOrDefault(target);
            // A song with no title to show is not a track: it is reported missing, like one this listener can't see.
            var built = item == null ? null : library.TryGetValue(target!, out var local)
                ? FromLibrary(target!, local, item, albums, MeasuredOnAdding(item.CanonicalRecordingId))
                : songs.TryGetValue(target!, out var song) ? FromSong(target!, song, item, albums) : null;
            if (built == null)
            {
                missing.Add(id);
                continue;
            }
            if (damaged?.GetValueOrDefault(target!) is { } damage) built = built with { FileDamage = V2FileDamage.From(damage) };
            var aliases = Aliases(built.Id, id, sources[id], target!, item!.CanonicalRecordingId);
            // Two spellings of one song return it once, answering to both.
            if (returned.TryGetValue(built.Id, out var index))
                tracks[index] = tracks[index] with { Aliases = tracks[index].Aliases.Union(aliases, StringComparer.Ordinal).ToArray() };
            else
            {
                returned[built.Id] = tracks.Count;
                readFrom[built.Id] = target!;
                tracks.Add(built with { Aliases = aliases });
            }
        }
        IReadOnlyList<V2Track> linked = tracks;
        if (libraryArtists != null)
            using (RequestTiming.Current?.Stage("linked"))
                linked = await libraryArtists.LinkAsync(http, execution, tracks);
        return (new(linked, missing) { Albums = albums, MatchesLeftOut = matchesLeftOut }, readFrom);

        V2TrackTransitions? MeasuredOnAdding(string? recording) =>
            Guid.TryParse(recording, out var parsed) ? V2TrackTransitions.From(libraryTransitions?.GetValueOrDefault(parsed)) : null;

        async Task<IReadOnlyDictionary<string, string>> KeptAsync(IReadOnlyDictionary<string, string> found)
        {
            if (keepCopies == null || found.Count == 0) return found;
            var kept = (await keepCopies(found.Values.Distinct(StringComparer.Ordinal).ToArray(), token)).ToHashSet(StringComparer.Ordinal);
            return found.Where(pair => kept.Contains(pair.Value)).ToDictionary(StringComparer.Ordinal);
        }
    }

    private static bool IsExternal(string id) => id.StartsWith("ext-", StringComparison.Ordinal);

    /// <summary>Reads what linking service songs to library artists needs, for a caller about to read tracks.</summary>
    internal Task WarmArtistLinksAsync(HttpContext http, ProtocolExecutionContext execution) =>
        libraryArtists?.WarmAsync(http, execution) ?? Task.CompletedTask;

    /// <summary>
    /// Only the listener's facts for each song, read the way the facts themselves are stored: no media-server metadata,
    /// library-copy lookup or artist linking, so a list of rows costs no more than its facts.
    /// </summary>
    internal async Task<V2TrackFactsResponse> ReadFactsAsync(HttpContext http, ProtocolExecutionContext execution, IReadOnlyList<string> ids)
    {
        var requested = ids.Distinct(StringComparer.Ordinal).ToArray();
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in requested)
            if (V2Ids.TryDecode(id, V2IdKind.Track, out var decoded))
                sources[id] = decoded.Recording is { } recording ? CanonicalRecordingRecord.DefaultPublicId(recording) : decoded.Source!;
        // A recording or service song the listener has in the library names that copy, as a track read does; so does a
        // library song whose recording names another of the listener's files, and its facts are that copy's.
        var copies = rowIds == null ? null : await rowIds.ResolveAsync(execution, sources.Values);
        string ReadAs(string source) => !IsExternal(source) && copies?.GetValueOrDefault(source)?.LibraryItemId is { } copy ? copy : source;
        var (read, songs) = await details.ReadWithSongsAsync(http, execution, sources.Values.Select(ReadAs).Distinct(StringComparer.Ordinal).ToArray(),
            resolveServingProvider: true);
        var facts = read.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        // One read for the whole list, and only songs the facts say this listener may see are in it.
        var damaged = fileDamage == null ? null : await fileDamage.ReadAsync(execution, facts.Keys.Where(id => !IsExternal(id)).ToArray(), execution.CancellationToken);
        var tracks = new List<V2TrackFacts>();
        var returned = new Dictionary<string, int>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var id in requested)
        {
            if (!sources.TryGetValue(id, out var source) || !facts.TryGetValue(ReadAs(source), out var item))
            {
                missing.Add(id);
                continue;
            }
            var trackId = TrackId(source, item.CanonicalRecordingId);
            var copy = IsExternal(source) ? copies?.GetValueOrDefault(source)?.LibraryItemId : ReadAs(source);
            var aliases = Aliases(trackId, id, source, copy ?? source, item.CanonicalRecordingId);
            if (returned.TryGetValue(trackId, out var index))
            {
                tracks[index] = tracks[index] with { Aliases = tracks[index].Aliases.Union(aliases, StringComparer.Ordinal).ToArray() };
                continue;
            }
            var externalIds = new Dictionary<string, string>(StringComparer.Ordinal);
            if (item.Isrc is { Length: > 0 } isrc) externalIds["isrc"] = isrc;
            if (IsExternal(source) && LocalLibraryService.ParseExternalResource(source) is { provider: { } provider, externalId: { } external } &&
                provider != "allstarr")
                externalIds[provider] = external;
            returned[trackId] = tracks.Count;
            tracks.Add(new(trackId, aliases, item.IsExternal, copy, item.CanonicalRecordingId,
                Provider(item.Provider), externalIds,
                item.Audio is { } audio ? FormatOf(null, audio.Codec, audio.Bitrate, audio.SampleRate, audio.BitDepth, null) : null,
                item.Explicit, item.Saved, item.PlayCount, V2TrackShape.Timestamp(item.LastPlayedAt), Keep(item.Keep), Match(item.Match), Lyrics(item.Lyrics),
                Finite(songs.GetValueOrDefault(ReadAs(source))?.ReplayGain?.TrackGain), Finite(songs.GetValueOrDefault(ReadAs(source))?.ReplayGain?.AlbumGain))
            { FileDamage = V2FileDamage.From(damaged?.GetValueOrDefault(ReadAs(source))), OnlyAtProvider = OnlyAtProvider(item, copy) });
        }
        return new(tracks, missing);
    }

    private static string TrackId(string target, string? recording) =>
        Guid.TryParse(recording, out var parsed) ? V2Ids.Track(parsed) : V2Ids.TrackSource(target);

    /// <summary>Every other id this track answers to, so a client can match ids it already holds from older routes.</summary>
    private static IReadOnlyList<string> Aliases(string id, string requested, string source, string target, string? recording) =>
        new[] { requested, source, target, Guid.TryParse(recording, out var parsed) ? CanonicalRecordingRecord.DefaultPublicId(parsed) : null }
            .OfType<string>().Where(alias => alias != id).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Every track is built here and completed by <see cref="V2TrackShape"/>; null when it has no title to show.</summary>
    private static V2Track? Compose(string id, ItemDetails item, string? libraryItemId, IReadOnlyDictionary<string, string> externalIds,
        string? title, IReadOnlyList<V2Ref> artists, IReadOnlyList<V2Ref> albumArtists, V2AlbumRef? album, int? disc, int? track,
        long? durationMs, int? year, V2Artwork? artwork, V2Format? format, double? trackGain, double? albumGain)
    {
        artists = V2TrackShape.Refs(artists);
        albumArtists = V2TrackShape.Refs(albumArtists);
        return V2TrackShape.Complete(new(id, [], item.IsExternal, libraryItemId, Provider(item.Provider),
            externalIds, title!, artists, albumArtists, Featuring(artists, albumArtists), album, disc, track, durationMs, year,
            item.Explicit, artwork, format,
            Finite(trackGain), Finite(albumGain), item.Saved, item.PlayCount, item.LastPlayedAt, Keep(item.Keep), Match(item.Match), Lyrics(item.Lyrics))
        { CanonicalRecordingId = item.CanonicalRecordingId, OnlyAtProvider = OnlyAtProvider(item, libraryItemId) });
    }

    private static bool? OnlyAtProvider(ItemDetails item, string? libraryItemId) => item.OnlyAtProvider && libraryItemId == null ? true : null;

    private static V2Provider? Provider(ItemDetailsProvider? source)
    {
        if (source == null || string.IsNullOrWhiteSpace(source.Id)) return null;
        var provider = V2ProviderUrls.For(source);
        return V2TrackShape.Provider(new(provider.Id, provider.Name, provider.IconUrl, provider.GlyphUrl));
    }

    private static V2Keep Keep(ItemDetailsKeep? keep) =>
        V2TrackShape.Keep(keep == null ? null : new(keep.State, keep.Progress) { WaitingUntil = keep.WaitingUntil });

    private static V2Match? Match(ItemDetailsMatch? match) =>
        V2TrackShape.Match(match == null ? null : new(match.State, match.Confidence, match.Authority));

    private static V2LyricsAvailability Lyrics(ItemDetailsLyrics? lyrics) =>
        V2TrackShape.Lyrics(lyrics == null ? null : new(lyrics.Available, lyrics.Format, lyrics.Source));

    /// <summary>A library song as a track, from the media server's item; null when the item has no title.</summary>
    internal static V2Track? FromLibrary(string target, JsonElement element, ItemDetails item) =>
        FromLibrary(target, LibraryItem.Read(target, element), item, null, null);

    private static V2Track? FromLibrary(string target, LibraryItem local, ItemDetails item, Dictionary<string, V2AlbumSummary>? albums,
        V2TrackTransitions? transitions)
    {
        var externalIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (item.Isrc is { Length: > 0 } isrc) externalIds["isrc"] = isrc;
        if (local.MusicBrainzRecording is { Length: > 0 } musicBrainz) externalIds["musicbrainzRecording"] = musicBrainz;
        var album = LibraryAlbum(local);
        var albumArtwork = V2ArtworkUrls.For(local.AlbumId, local.AlbumImageTag);
        // Named by the item's own id as the media server writes it, so every spelling of the song gives one url.
        var artwork = V2ArtworkUrls.ForLibrarySong(local.ItemId, local.ImageTag, local.AlbumId, local.AlbumImageTag);
        var format = local.Format;
        if (format == null && item.Audio is { } audio) format = FormatOf(null, audio.Codec, audio.Bitrate, audio.SampleRate, audio.BitDepth, null);
        var built = Compose(TrackId(target, item.CanonicalRecordingId), item, target, externalIds, local.Title, local.Artists,
            local.AlbumArtists, album, local.Disc, local.Track, local.DurationMs, local.Year,
            artwork, format, local.TrackGain, null);
        if (built == null) return null;
        if (album != null && albums != null)
            albums.TryAdd(album.Id!, new(album.Id!, album.Name, built.AlbumArtists, local.Year, false, albumArtwork));
        return built with { SourceVersion = local.SourceVersion, Transitions = transitions };
    }

    /// <summary>
    /// A service song as a track, from whatever its service or stored copy gave. Credits without a name are left out
    /// and a song without artists is credited to its album artist; null when the song has no title at all.
    /// </summary>
    internal static V2Track? FromSong(string target, Song song, ItemDetails item, Dictionary<string, V2AlbumSummary>? albums)
    {
        var externalIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (item.Isrc is { Length: > 0 } isrc) externalIds["isrc"] = isrc;
        if (song.ExternalProvider is { Length: > 0 } provider && song.ExternalId is { Length: > 0 } externalId && provider != "allstarr")
            externalIds[provider] = externalId;
        // A service may send its lists as null, and an artist as an id alone; ids stay with the names they came with.
        var names = song.Artists ?? [];
        var ids = song.ArtistIds ?? [];
        var credits = new List<(string Name, string? Id)>();
        for (var index = 0; index < names.Count; index++)
            if (!string.IsNullOrWhiteSpace(names[index]))
                credits.Add((names[index].Trim(), names.Count == ids.Count ? ids[index] : credits.Count == 0 ? song.ArtistId : null));
        if (credits.Count == 0 && !string.IsNullOrWhiteSpace(song.Artist)) credits.Add((song.Artist.Trim(), ids.Count == 1 ? ids[0] : song.ArtistId));
        if (credits.Count == 0 && !string.IsNullOrWhiteSpace(song.AlbumArtist)) credits.Add((song.AlbumArtist.Trim(), song.ArtistId));
        var artists = credits.Select(credit => new V2Ref(ArtistId(credit.Id), credit.Name)).ToArray();
        var albumArtistName = !string.IsNullOrWhiteSpace(song.AlbumArtist) ? song.AlbumArtist.Trim() : credits.Select(credit => credit.Name).FirstOrDefault();
        V2Ref[] albumArtists = albumArtistName == null ? [] : [new(ArtistId(song.ArtistId), albumArtistName)];
        var album = song.AlbumId is { } albumId && V2Ids.IsValidSource(albumId, V2IdKind.Album) && !string.IsNullOrWhiteSpace(song.Album)
            ? new V2AlbumRef(V2Ids.Album(albumId), song.Album) : null;
        var artwork = V2ArtworkUrls.ForServiceSong(target, song.ExternalProvider, song.ExternalId);
        var format = item.Audio is { } audio
            ? FormatOf(song.Container, audio.Codec, audio.Bitrate, audio.SampleRate, audio.BitDepth, song.Channels) : null;
        var title = !string.IsNullOrWhiteSpace(song.Title) ? song.Title : song.AlternateTitles?.FirstOrDefault(other => !string.IsNullOrWhiteSpace(other));
        var built = Compose(TrackId(target, item.CanonicalRecordingId), item, null, externalIds, title, artists, albumArtists, album,
            song.DiscNumber is > 0 ? song.DiscNumber : null, song.Track is > 0 ? song.Track : null, LengthMs(song), song.Year, artwork, format,
            song.ReplayGain?.TrackGain, song.ReplayGain?.AlbumGain);
        if (built == null) return null;
        if (album != null && albums != null)
            albums.TryAdd(album.Id!, new(album.Id!, album.Name, albumArtists, song.Year, true, V2ArtworkUrls.ForServiceAlbum(song.AlbumId)));
        return built with { Transitions = V2TrackTransitions.From(song.Transitions) };
    }

    /// <summary>How long a service says its song is.</summary>
    internal static long? LengthMs(Song song) => song.PreciseDuration is { TotalMilliseconds: > 0 } precise ? (long)precise.TotalMilliseconds
        : song.Duration is > 0 and var seconds ? seconds * 1000L : null;

    /// <summary>The first artist leads the track, so a compilation's lead artist is never listed as featured.</summary>
    private static IReadOnlyList<V2Ref> Featuring(IReadOnlyList<V2Ref> artists, IReadOnlyList<V2Ref> albumArtists) =>
        artists.Skip(1).Where(artist => !albumArtists.Any(albumArtist => artist.Id != null && albumArtist.Id == artist.Id ||
            string.Equals(albumArtist.Name, artist.Name, StringComparison.OrdinalIgnoreCase))).ToArray();

    private static string? ArtistId(string? source) => V2Ids.ArtistRef(source);

    private static double? Finite(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    private static V2Format? FormatOf(string? container, string? codec, int? bitrate, int? sampleRate, int? bitDepth, int? channels) =>
        container == null && codec == null && bitrate == null && sampleRate == null && bitDepth == null ? null :
            new(container, codec?.ToLowerInvariant(), bitrate, sampleRate, bitDepth, channels,
                codec == null ? null : LosslessCodecs.Contains(codec));

    internal sealed record LibraryRefs(IReadOnlyList<V2Ref> Artists, V2AlbumRef? Album, V2Artwork? Artwork);

    /// <summary>Each library song's artists, album and picture as a track read shows them, from one media-server read.</summary>
    internal async Task<IReadOnlyDictionary<string, LibraryRefs>> LibraryRefsAsync(HttpContext http, ProtocolExecutionContext execution, string[] ids)
    {
        // Only songs in the listener's own libraries: the media server reads any library's song by id.
        var readable = await libraryAccess.ReadableSongsAsync(execution, ids);
        ids = ids.Where(readable.Contains).ToArray();
        return ids.Length == 0 ? new Dictionary<string, LibraryRefs>() : (await ReadLibraryAsync(http, execution, ids)).ToDictionary(pair => pair.Key,
            pair => new LibraryRefs(pair.Value.Artists, LibraryAlbum(pair.Value),
                V2ArtworkUrls.ForLibrarySong(pair.Value.ItemId, pair.Value.ImageTag, pair.Value.AlbumId, pair.Value.AlbumImageTag)), StringComparer.Ordinal);
    }

    private static V2AlbumRef? LibraryAlbum(LibraryItem local) =>
        local.AlbumId is { } albumId && V2Ids.IsValidSource(albumId, V2IdKind.Album) && local.Album is { } albumName
            ? new V2AlbumRef(V2Ids.Album(albumId), albumName) : null;

    private async Task<Dictionary<string, LibraryItem>> ReadLibraryAsync(HttpContext http, ProtocolExecutionContext execution, string[] ids,
        IReadOnlyDictionary<string, JsonElement>? known = null)
    {
        var result = new Dictionary<string, LibraryItem>(StringComparer.Ordinal);
        var unread = new List<string>();
        foreach (var id in ids)
        {
            if (known != null && ItemDetailsReader.FindNative(known, id) is { } element && String(element, "Id") is { } found)
            {
                if (String(element, "Type") == "Audio") result[id] = LibraryItem.Read(found, element);
            }
            else unread.Add(id);
        }
        foreach (var batch in unread.Chunk(V2Contract.MaximumIdsPerRequest))
        {
            var (body, status) = await jellyfin.GetJsonAsync(JellyfinItemRoutes.Items(execution.VerifiedBackendPrincipalId),
                new() { ["ids"] = string.Join(',', batch), ["limit"] = "100", ["fields"] = LibraryFields, ["enableUserData"] = "false" },
                http.Request.Headers, execution.CancellationToken);
            using var document = body;
            if (status is 400 or 401 or 403 or 404) continue;
            if (status != 200 || document == null) throw new HttpRequestException("Library details are unavailable.");
            if (!document.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var element in items.EnumerateArray())
            {
                if (String(element, "Id") is not { } id || String(element, "Type") != "Audio") continue;
                var requested = batch.FirstOrDefault(candidate => candidate == id ||
                    Guid.TryParse(candidate, out var first) && Guid.TryParse(id, out var second) && first == second);
                if (requested != null) result[requested] = LibraryItem.Read(id, element);
            }
        }
        return result;
    }

    internal static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    internal static IReadOnlyList<V2Ref> Refs(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(artist => (Name: String(artist, "Name"), Id: String(artist, "Id")))
                .Where(artist => !string.IsNullOrWhiteSpace(artist.Name))
                .Select(artist => new V2Ref(ArtistId(artist.Id), artist.Name!)).ToArray()
            : [];

    private sealed record LibraryItem(string ItemId, string Title, IReadOnlyList<V2Ref> Artists, IReadOnlyList<V2Ref> AlbumArtists, string? AlbumId,
        string? Album, string? AlbumImageTag, string? ImageTag, int? Disc, int? Track, long? DurationMs, int? Year, V2Format? Format,
        double? TrackGain, string? MusicBrainzRecording, string? SourceVersion)
    {
        internal static LibraryItem Read(string id, JsonElement element)
        {
            var ticks = element.TryGetProperty("RunTimeTicks", out var runtime) && runtime.ValueKind == JsonValueKind.Number &&
                runtime.TryGetInt64(out var value) && value > 0 ? value : (long?)null;
            var imageTag = element.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object ? String(tags, "Primary") : null;
            var gain = element.TryGetProperty("NormalizationGain", out var normalization) && normalization.ValueKind == JsonValueKind.Number
                ? normalization.GetDouble() : (double?)null;
            // Jellyfin's "track" is the song's place on one release. Older versions had only that name for the recording.
            var musicBrainz = element.TryGetProperty("ProviderIds", out var providers) && providers.ValueKind == JsonValueKind.Object
                ? String(providers, "MusicBrainzRecording") ?? String(providers, "MusicBrainzTrack") : null;
            return new(String(element, "Id") ?? id, String(element, "Name") ?? "", Refs(element, "ArtistItems"), Refs(element, "AlbumArtists"), String(element, "AlbumId"),
                String(element, "Album"), String(element, "AlbumPrimaryImageTag"), imageTag, Int(element, "ParentIndexNumber"),
                Int(element, "IndexNumber"), ticks / TimeSpan.TicksPerMillisecond, Int(element, "ProductionYear"), ReadFormat(element), gain,
                musicBrainz, String(element, "DateModified"));
        }

        private static V2Format? ReadFormat(JsonElement element)
        {
            if (!element.TryGetProperty("MediaSources", out var sources) || sources.ValueKind != JsonValueKind.Array) return null;
            foreach (var source in sources.EnumerateArray())
            {
                var stream = source.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array
                    ? streams.EnumerateArray().FirstOrDefault(item => String(item, "Type") == "Audio") : default;
                var hasStream = stream.ValueKind == JsonValueKind.Object;
                return FormatOf(String(source, "Container")?.ToLowerInvariant(), hasStream ? String(stream, "Codec") : null,
                    Int(source, "Bitrate") ?? (hasStream ? Int(stream, "BitRate") : null), hasStream ? Int(stream, "SampleRate") : null,
                    hasStream ? Int(stream, "BitDepth") : null, hasStream ? Int(stream, "Channels") : null);
            }
            return null;
        }
    }
}
