using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApiV2;

public sealed record V2MixRow(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("libraryItemId"), Description("The media server item when the song is in the library.")] string? LibraryItemId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artists")] IReadOnlyList<V2Ref> Artists,
    [property: JsonPropertyName("album")] V2AlbumRef? Album,
    [property: JsonPropertyName("durationMs")] long? DurationMs,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork,
    [property: JsonPropertyName("isExternal")] bool IsExternal,
    [property: JsonPropertyName("provider")] V2Provider? Provider);

public sealed record V2MixRows(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("rows")] IReadOnlyList<V2MixRow> Rows);

/// <summary>A song's ids as a full track read gives them.</summary>
public sealed record V2RowId(string Id, IReadOnlyList<string> Aliases, string? LibraryItemId);

/// <summary>
/// Works out the track id a full read gives each song without reading the songs: its recording when one is known, the
/// library copy of a service song the listener owns, and otherwise the song's own id. Light rows use it so their ids
/// match the tracks an app reads later.
/// </summary>
public sealed class V2RowIds(ITrackIdentityService identities, ILibraryIndexService libraryIndex, IProviderRegistry registry,
    IDbContextFactory<AllstarrDbContext> factory)
{
    public async Task<IReadOnlyDictionary<string, V2RowId>> ResolveAsync(ProtocolExecutionContext execution, IEnumerable<string> ids)
    {
        var token = execution.CancellationToken;
        var sources = ids.Distinct(StringComparer.Ordinal).ToArray();
        var resolveAs = await ResolveAsAsync(libraryIndex, execution, sources.ToDictionary(id => id, id => id, StringComparer.Ordinal));
        var external = resolveAs.Values.Where(IsExternal).Distinct(StringComparer.Ordinal).ToArray();
        IReadOnlyDictionary<string, CanonicalRecordingIdentity?> known = external.Length == 0
            ? new Dictionary<string, CanonicalRecordingIdentity?>()
            : await identities.ResolveRecordingsAsync(execution.RequireActor(), external, token);
        // As the full read does: a song from a service that can't play it reads as its recording, and a service song that is
        // also in the library reads as the library copy.
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in external)
            if (known.GetValueOrDefault(id) is { } recording &&
                RecordingOnlySongs.IsRecordingOnly(registry, LocalLibraryService.ParseExternalResource(id).provider))
                targets[id] = CanonicalRecordingRecord.DefaultPublicId(recording.Id);
        var lookups = external.Where(id => known.GetValueOrDefault(id) != null).Select(id =>
        {
            var parsed = LocalLibraryService.ParseExternalResource(id);
            var identity = known[id]!;
            return new LibraryRecordingLookup(id, identity.Id, identity.Isrc, registry.ResolveProviderId(parsed.provider!), parsed.externalId);
        }).ToArray();
        if (lookups.Length > 0)
            foreach (var pair in await libraryIndex.FindKnownRecordingTracksAsync(execution, lookups, token)) targets[pair.Key] = pair.Value;
        // A library song read as its recording keeps its own file when the recording names no copy.
        string Target(string source) => targets.GetValueOrDefault(resolveAs[source]) ?? source;
        var native = sources.Select(Target).Where(id => !IsExternal(id)).Distinct(StringComparer.Ordinal).ToArray();
        var stored = await LibraryRecordingsAsync(execution, native, token);
        var result = new Dictionary<string, V2RowId>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var target = Target(source);
            var inLibrary = !IsExternal(target);
            var recording = (inLibrary && stored.TryGetValue(NativeKey(target), out var owned) ? owned : null) ?? known.GetValueOrDefault(resolveAs[source])?.Id;
            var id = recording is { } value ? V2Ids.Track(value) : V2Ids.TrackSource(target);
            var aliases = new[] { source, target, recording is { } canonical ? CanonicalRecordingRecord.DefaultPublicId(canonical) : null }
                .OfType<string>().Where(alias => alias != id).Distinct(StringComparer.Ordinal).ToArray();
            result[source] = new(id, aliases, inLibrary ? target : null);
        }
        return result;
    }

    private async Task<Dictionary<string, Guid?>> LibraryRecordingsAsync(ProtocolExecutionContext execution, string[] ids, CancellationToken token)
    {
        if (ids.Length == 0 || execution.Actor?.EffectiveUserId is not { } owner) return [];
        var lookupIds = ids.SelectMany(id => Guid.TryParse(id, out var parsed) ? new[] { id, parsed.ToString("N"), parsed.ToString("D") } : [id])
            .Distinct(StringComparer.Ordinal).ToArray();
        var protocol = execution.Protocol.ToString().ToLowerInvariant();
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await db.LibraryTracks.AsNoTracking().Where(item => item.OwnerUserId == owner && item.Protocol == protocol &&
                item.BackendInstanceId == execution.BackendInstanceId && lookupIds.Contains(item.BackendItemId))
            .Select(item => new { item.BackendItemId, item.CanonicalRecordingId }).ToArrayAsync(token);
        return rows.GroupBy(item => NativeKey(item.BackendItemId)).ToDictionary(group => group.Key,
            group => group.Select(item => item.CanonicalRecordingId).FirstOrDefault(item => item != null), StringComparer.Ordinal);
    }

    /// <summary>
    /// The id each song's library copy is worked out from: the song itself, except a library song whose recording the
    /// listener also has in another file (a single and the deluxe album, say). Its track id is the recording's, so it is
    /// worked out from the recording, as a read of that id is, and every route names the one copy the id resolves to.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string>> ResolveAsAsync(ILibraryIndexService libraryIndex,
        ProtocolExecutionContext execution, IReadOnlyDictionary<string, string> sources)
    {
        var native = sources.Values.Where(id => !IsExternal(id)).Distinct(StringComparer.Ordinal).ToArray();
        var shared = native.Length == 0 ? null : await libraryIndex.FindSharedRecordingsAsync(execution, native, execution.CancellationToken);
        return sources.ToDictionary(pair => pair.Key, pair => shared != null && shared.TryGetValue(pair.Value, out var recording)
            ? CanonicalRecordingRecord.DefaultPublicId(recording) : pair.Value, StringComparer.Ordinal);
    }

    internal static bool IsExternal(string id) => id.StartsWith("ext-", StringComparison.Ordinal);

    internal static bool SameItem(string first, string second) => NativeKey(first) == NativeKey(second);

    private static string NativeKey(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;
}

/// <summary>
/// Each listener's recently read row refs: a song's artists, album and picture as a track read gives them. They
/// rarely change, and reading them again costs a media-server read or a whole track read, so they are kept for a while.
/// </summary>
public sealed class V2RowRefs(TimeProvider? clock = null)
{
    public sealed record Entry(IReadOnlyList<V2Ref> Artists, V2AlbumRef? Album, V2Artwork? Artwork);

    /// <summary>Stands for a song no read found, so a recap does not ask for it again on every open.</summary>
    public static readonly Entry Missing = new([], null, null);

    // A song's artists, album and picture rarely change, and the warm-up reads them again as they age out, so a
    // listener's own read finds them.
    private static readonly TimeSpan Kept = TimeSpan.FromHours(12);
    // A song that was not found may come back, so it is asked for again sooner; the warm-up always asks again.
    private static readonly TimeSpan MissingKept = TimeSpan.FromMinutes(10);
    private const int MaximumEntries = 20_000;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(Guid, string), (DateTimeOffset At, Entry Entry)> entries = new();

    /// <summary>The kept refs; <see cref="Missing"/> only when <paramref name="missing"/> asks for songs not found too.</summary>
    public Entry? Get(Guid owner, string source, bool missing = false)
    {
        if (!entries.TryGetValue((owner, source), out var kept)) return null;
        var notFound = ReferenceEquals(kept.Entry, Missing);
        return (!notFound || missing) && time.GetUtcNow() - kept.At < (notFound ? MissingKept : Kept) ? kept.Entry : null;
    }

    public void Set(Guid owner, string source, Entry entry)
    {
        if (entries.Count >= MaximumEntries) entries.Clear();
        entries[(owner, source)] = (time.GetUtcNow(), entry);
    }
}

/// <summary>
/// The track ids last worked out for each listener's songs. Working them out again after every play means matching
/// the whole library afresh, which takes most of a second, so a recap answers from these and the warm-up, which runs
/// right after a play, works them out again behind it.
/// </summary>
public sealed class V2RowIdMemo(TimeProvider? clock = null)
{
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(30);
    // Past that an id still answers a recap, for as long as row refs are kept, while the warm-up works it out again.
    private static readonly TimeSpan Served = TimeSpan.FromHours(12);
    private const int MaximumEntries = 50_000;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(Guid, string), (DateTimeOffset At, V2RowId Id)> entries = new();

    /// <summary>The id last worked out; <paramref name="due"/> says it is old enough to be worked out again.</summary>
    public V2RowId? Get(Guid owner, string source, out bool due)
    {
        due = false;
        if (!entries.TryGetValue((owner, source), out var kept)) return null;
        var age = time.GetUtcNow() - kept.At;
        if (age >= Served) return null;
        due = age >= Kept;
        return kept.Id;
    }

    public void Set(Guid owner, string source, V2RowId id)
    {
        if (entries.Count >= MaximumEntries) entries.Clear();
        entries[(owner, source)] = (time.GetUtcNow(), id);
    }
}

/// <summary>A mix's songs as light rows read from the stored mix, for apps that read listener facts separately.</summary>
public sealed class V2MixRowsReader(MixReader mixes, V2RowIds rowIds, LibraryProviderResolver libraryProviders,
    V2TrackReader? tracks = null, V2RowRefs? rowRefs = null)
{
    public async Task<V2MixRows> ReadAsync(HttpContext http, ProtocolExecutionContext execution, Guid mixId)
    {
        var mix = await mixes.ItemsAsync(http, execution, mixId);
        var ids = await rowIds.ResolveAsync(execution, mix.Items.Select(item => item.ItemId));
        var libraryProvider = ids.Values.Any(id => id.LibraryItemId != null) ? await libraryProviders.ResolveAsync(http, execution) : null;
        // Rows read through another item: a service song's library copy, or the copy a library song's recording names.
        var copies = await CopyRefsAsync(http, execution, mix.Items.Select(item => item.ItemId)
            .Where(source => ids[source].LibraryItemId is { } copy && (V2RowIds.IsExternal(source) || !V2RowIds.SameItem(source, copy)))
            .Distinct(StringComparer.Ordinal).ToDictionary(source => source, source => ids[source].LibraryItemId!));
        var rows = new List<V2MixRow>();
        foreach (var item in mix.Items)
        {
            var row = ids[item.ItemId];
            var inLibrary = row.LibraryItemId != null;
            var provider = inLibrary ? libraryProvider : item.Provider;
            // A library song credits every artist the library names; otherwise the one credit the mix kept.
            IReadOnlyList<V2Ref> artists = item.Artists is { Count: > 0 } credits
                ? credits.Select(artist => new V2Ref(V2Ids.ArtistRef(artist.Id), artist.Name)).ToArray()
                : string.IsNullOrWhiteSpace(item.Artist) ? [] : [new(V2Ids.ArtistRef(item.ArtistId), item.Artist)];
            // A row read through a copy shows that copy's album and picture, as its track read does.
            var copy = copies.GetValueOrDefault(item.ItemId);
            var album = copy?.Album ?? (string.IsNullOrWhiteSpace(item.Album) ? null
                : new V2AlbumRef(Valid(item.AlbumId, V2IdKind.Album) ? V2Ids.Album(item.AlbumId!) : null, item.Album));
            rows.Add(new(row.Id, row.Aliases, row.LibraryItemId, item.Title, artists, album,
                item.DurationMs, copy != null ? copy.Artwork : V2ArtworkUrls.FromImagePath(item.ArtworkUrl), !inLibrary, provider == null ? null : Provider(provider)));
        }
        return new(V2Ids.Mix(mixId), mix.UpdatedAt, rows);
    }

    /// <summary>
    /// A song read through a library copy shows that copy's album and picture, as its track read does, so the row and the
    /// track name one cover. The copies' refs are read once and kept with the ones history rows keep.
    /// </summary>
    private async Task<Dictionary<string, V2RowRefs.Entry>> CopyRefsAsync(HttpContext http, ProtocolExecutionContext execution,
        Dictionary<string, string> copies)
    {
        var result = new Dictionary<string, V2RowRefs.Entry>(StringComparer.Ordinal);
        if (copies.Count == 0 || tracks == null) return result;
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        string Kept(string source) => source + "\n" + copies[source];
        var unread = new List<string>();
        foreach (var source in copies.Keys)
            if (rowRefs?.Get(owner, Kept(source)) is { } known) result[source] = known;
            else unread.Add(source);
        if (unread.Count == 0) return result;
        var read = await tracks.LibraryRefsAsync(http, execution, unread.Select(source => copies[source]).Distinct(StringComparer.Ordinal).ToArray());
        foreach (var source in unread)
        {
            if (read.GetValueOrDefault(copies[source]) is not { } local) continue;
            result[source] = new(local.Artists, local.Album, local.Artwork);
            rowRefs?.Set(owner, Kept(source), result[source]);
        }
        return result;
    }

    private static V2Provider Provider(ItemDetailsProvider source)
    {
        var provider = V2ProviderUrls.For(source);
        return new(provider.Id, provider.Name, provider.IconUrl, provider.GlyphUrl);
    }

    private static bool Valid(string? id, V2IdKind kind) => !string.IsNullOrWhiteSpace(id) && V2Ids.IsValidSource(id, kind);
}
