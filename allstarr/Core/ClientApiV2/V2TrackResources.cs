using allstarr.Core.ClientApi;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApiV2;

public sealed class V2TrackResources(ItemLyricsReader lyrics, ItemMatchReader matches, ItemAppearancesReader appearances,
    V2RowIds? rowIds = null, ILibraryItemAccess? libraryAccess = null)
{
    public Task<V2Result> LyricsAsync(HttpContext http, ProtocolExecutionContext execution, string id, string? sourceId) =>
        WithSourceAsync(execution, id, async source => await lyrics.ReadAsync(http, execution, await ReadFromAsync(execution, source), sourceId));

    public Task<V2Result> LyricsSourcesAsync(HttpContext http, ProtocolExecutionContext execution, string id, bool includeLyrics) =>
        WithSourceAsync(execution, id, async source => await lyrics.SourcesAsync(http, execution, await ReadFromAsync(execution, source), includeLyrics));

    public Task<V2Result> ChooseLyricsAsync(HttpContext http, ProtocolExecutionContext execution, string id, SetClientLyricsSourceRequest request) =>
        WithSourceAsync(execution, id, async source => await lyrics.SetAsync(http, execution, await ReadFromAsync(execution, source), request));

    public Task<V2Result> ResetLyricsAsync(HttpContext http, ProtocolExecutionContext execution, string id, ClearClientLyricsSourceRequest request) =>
        WithSourceAsync(execution, id, async source => await lyrics.ClearAsync(http, execution, await ReadFromAsync(execution, source), request));

    // A track read reads a service song or recording the listener has in the library from the library copy, and so do its
    // lyrics views; lyrics and appearances do the same, so lyrics answer from what is stored for that copy instead of
    // asking services, and appearances skip finding the copy again.
    private async Task<string> ReadFromAsync(ProtocolExecutionContext execution, string source) =>
        rowIds == null || !V2RowIds.IsExternal(source) ? source
            : (await rowIds.ResolveAsync(execution, [source])).GetValueOrDefault(source)?.LibraryItemId ?? source;

    /// <param name="search">Asks the listener's services for other copies. A batch can hold dozens of songs, so there only what is known is read.</param>
    public Task<V2Result> MatchAsync(HttpContext http, ProtocolExecutionContext execution, string id, bool search = true) =>
        WithSourceAsync(execution, id, source => search ? matches.ReadChoicesAsync(http, execution, source) : matches.ReadAsync(http, execution, source));

    public Task<V2Result> ChooseMatchAsync(HttpContext http, ProtocolExecutionContext execution, string id, SetClientMatchRequest request) =>
        WithSourceAsync(execution, id, source => matches.SetAsync(http, execution, source, request));

    public Task<V2Result> ResetMatchAsync(HttpContext http, ProtocolExecutionContext execution, string id, string expectedRevision) =>
        WithSourceAsync(execution, id, source => matches.ClearAsync(http, execution, source, expectedRevision));

    public Task<V2Result> RejectMatchAsync(HttpContext http, ProtocolExecutionContext execution, string id, RejectClientMatchRequest request) =>
        WithSourceAsync(execution, id, source => matches.RejectAsync(http, execution, source, request));

    public Task<V2Result> AppearancesAsync(HttpContext http, ProtocolExecutionContext execution, string id) =>
        WithSourceAsync(execution, id, async source =>
        {
            var result = await appearances.ReadAsync(http, execution, await ReadFromAsync(execution, source));
            V2Ids.TryDecode(id, V2IdKind.Track, out var decoded);
            return new V2TrackAppearances(decoded.Recording is { } recording ? V2Ids.Track(recording) : V2Ids.TrackSource(source),
                result.SongCount, Appearances(result));
        });

    /// <summary>The mixes and playlists holding any of an album's songs, for an album page's "featured on".</summary>
    public async Task<V2Result> AlbumAppearancesAsync(HttpContext http, ProtocolExecutionContext execution, string id)
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Album, out var decoded) || decoded.Source is not { } source) return new(400, null);
        return await ReadAsync(async () =>
        {
            var result = await appearances.ReadAsync(http, execution, source);
            return new V2AlbumAppearances(V2Ids.Album(source), result.SongCount, Appearances(result));
        });
    }

    private static V2Appearance[] Appearances(ClientItemAppearances result) => result.Appearances.Select(item => new V2Appearance(item.Kind,
        item.Kind == "mix" ? V2Ids.Mix(Guid.Parse(item.Id)) : V2Ids.Playlist(item.Id), item.Title, item.Subtitle,
        item.Kind == "mix" ? $"/allstarr/v1/mixes/{V2Ids.Mix(Guid.Parse(item.Id))}/cover" : item.CoverUrl,
        item.MatchedSongCount, item.PlaylistId == null ? null : V2Ids.Playlist(item.PlaylistId))).ToArray();

    private async Task<V2Result> WithSourceAsync<T>(ProtocolExecutionContext execution, string id, Func<string, Task<T?>> read) where T : class
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out var decoded)) return new(400, null);
        var source = decoded.Recording is { } recording ? CanonicalRecordingRecord.DefaultPublicId(recording) : decoded.Source!;
        // A library song in a library closed to the listener answers as missing, like an id that names nothing.
        if (libraryAccess != null && !V2RowIds.IsExternal(source) && !await libraryAccess.ReadableSongAsync(execution, source))
            return new(404, null);
        return await ReadAsync(() => read(source));
    }

    internal static async Task<V2Result> ReadAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            var result = await read();
            return new(result == null ? 404 : 200, result);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException) { return new(404, null); }
        catch (LyricsChoiceConflictException) { return new(409, null); }
        catch (DbUpdateConcurrencyException) { return new(409, null); }
        catch (Exception error) when (DbErrors.IsTransientConflict(error) || DbErrors.IsUniqueViolation(error)) { return new(409, null); }
        catch (ArgumentException) { return new(400, null); }
        catch (HttpRequestException) { return new(503, null); }
    }
}
