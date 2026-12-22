using System.Diagnostics;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;

namespace allstarr.Core.Music;

/// <summary>
/// A service album page's read of the album from its source, shared by the media-server album routes and the client
/// API. A page never waits on services for longer than <see cref="Wait"/>: a source that is cooling down, failing or
/// slow gives way to the album as stored, then to another source's copy of the same service album, then to the
/// listener's saved songs of it, and otherwise to the source's own error. Only a copy with songs stands in, so an album
/// never opens empty. A read still running carries on and fills the cache, so the next open is quick.
/// </summary>
internal static class ServiceAlbumReads
{
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan Slow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether the album says it has more songs than were read, as a service's cut-off answer leaves it. Songs the
    /// listener's own choice hides were read, so they never make an album look cut short.
    /// </summary>
    internal static bool IsPartial(Album album) => Unlisted(album) > 0;

    /// <summary>How many songs the service says the album has beyond the ones it gave.</summary>
    internal static int Unlisted(Album album) => Math.Max(0, (album.SongCount ?? 0) - album.Songs.Count - album.HiddenSongs);

    /// <summary>Keeps the songs this listener's explicit-music choice allows, and how many it leaves out.</summary>
    internal static void KeepAllowed(Album album, Settings.EffectiveProviderPolicySnapshot? policy)
    {
        var allowed = album.Songs.Where(song => policy?.Includes(song) != false).ToList();
        album.HiddenSongs += album.Songs.Count - allowed.Count;
        album.Songs = allowed;
    }

    /// <summary>
    /// An album's songs as its page lists them: every place on it once. Two places of one recording both stay; the second
    /// goes by the service's own id, since an app tells the rows of a list apart by id.
    /// </summary>
    internal static List<Song> Places(IEnumerable<Song> songs)
    {
        var ids = new HashSet<string>(Services.Jellyfin.JellyfinItemIdComparer.Instance);
        var places = new List<Song>();
        foreach (var place in songs)
        {
            var song = place;
            if (!ids.Add(song.Id))
            {
                var own = $"ext-{song.ExternalProvider}-song-{song.ExternalId}";
                if (string.IsNullOrEmpty(song.ExternalProvider) || string.IsNullOrEmpty(song.ExternalId) || !ids.Add(own)) continue;
                song = place.Copy();
                song.Id = own;
            }
            places.Add(song);
        }
        return places;
    }

    /// <summary>
    /// The album as a media-server page lists it, counted as listed, so the album and its song list always agree, also
    /// when nothing on it may be shown.
    /// </summary>
    internal static Album AsListed(Album album)
    {
        album.Songs = Places(album.Songs);
        album.SongCount = album.Songs.Count;
        return album;
    }

    internal static async Task<Album?> ReadAsync(IProtocolProviderGateway providers, ProtocolExecutionContext execution,
        string provider, string externalId, Func<Task<Album?>> saved)
    {
        var started = Stopwatch.GetTimestamp();
        Exception failure;
        try { return await WithinAsync(() => providers.GetAlbumAsync(execution, provider, externalId), Wait, execution) ?? await saved(); }
        catch (Exception error) when (IsTrouble(error, execution))
        {
            failure = error is TimeoutException or OperationCanceledException
                ? new ProtocolProviderUnavailableException(new ProviderError(ProviderErrorKind.TransientFailure)) : error;
        }
        var stored = await QuietlyAsync(() => providers.GetStoredAlbumAsync(execution, provider, externalId), execution);
        if (stored is { Songs.Count: > 0 } && !IsPartial(stored)) return stored;
        var copy = await OtherSourceAsync(providers, execution, provider, externalId, started);
        if (copy is { Songs.Count: > 0 } && copy.Songs.Count > (stored?.Songs.Count ?? 0))
        {
            // The page keeps the album id it was opened by.
            copy.Id = $"ext-{provider}-album-{externalId}";
            copy.ExternalProvider = provider;
            copy.ExternalId = externalId;
            return copy;
        }
        if (stored is { Songs.Count: > 0 }) return stored;
        if (await QuietlyAsync(saved, execution) is { Songs.Count: > 0 } kept) return kept;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return null;
    }

    // Two sources reading one service (the built-in Apple Music and an extension, say) share its album ids: the first
    // one in the listener's order with the album stored answers for it, else the first that can be asked now.
    private static async Task<Album?> OtherSourceAsync(IProtocolProviderGateway providers, ProtocolExecutionContext execution,
        string provider, string externalId, long started)
    {
        var service = ServiceCatalog.Of(provider);
        var others = (await QuietlyAsync(async () => await providers.GetAlbumSourcesAsync(execution), execution) ?? [])
            .Where(source => source.ProviderId != provider && ServiceCatalog.Of(source.ProviderId) == service).ToArray();
        if (others.Length == 0) return null;
        // Some extensions spell their ids "deezer:123"; the built-in sources write "123".
        var bare = ServiceCatalog.Key(provider, externalId)[(service.Length + 1)..];
        string[] Spellings(string source) => source == service ? [bare] : [service + ":" + bare, bare];
        Album? partial = null;
        foreach (var other in others)
            foreach (var id in Spellings(other.ProviderId))
                if (await QuietlyAsync(() => providers.GetStoredAlbumAsync(execution, other.ProviderId, id), execution) is { Songs.Count: > 0 } stored)
                {
                    if (!IsPartial(stored)) return stored;
                    partial ??= stored;
                }
        foreach (var other in others.Where(source => source.Available))
            foreach (var id in Spellings(other.ProviderId))
            {
                var left = Wait - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) return partial;
                if (await QuietlyAsync(() => WithinAsync(() => providers.GetAlbumAsync(execution, other.ProviderId, id), left, execution), execution)
                    is { Songs.Count: > 0 } read) return read;
            }
        return partial;
    }

    private static async Task<Album?> WithinAsync(Func<Task<Album?>> read, TimeSpan wait, ProtocolExecutionContext execution)
    {
        // Some sources do real work before their first await, so this runs off the request to keep the wait honest.
        var work = Task.Run(read);
        // A late failure belongs to the source alone; observing it keeps it out of the unobserved-task log.
        _ = work.ContinueWith(late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return await work.WaitAsync(wait, execution.CancellationToken);
    }

    // Trouble finding a stand-in never replaces the source's own answer.
    private static async Task<T?> QuietlyAsync<T>(Func<Task<T?>> read, ProtocolExecutionContext execution) where T : class
    {
        try { return await read(); }
        catch (Exception) when (!execution.CancellationToken.IsCancellationRequested) { return null; }
    }

    /// <summary>A source's own trouble with a read, rather than a fault here or a listener who left.</summary>
    internal static bool IsTrouble(Exception error, ProtocolExecutionContext execution) =>
        !execution.CancellationToken.IsCancellationRequested && error is HttpRequestException or UnauthorizedAccessException or
            NotSupportedException or FileNotFoundException or TimeoutException or OperationCanceledException;

    /// <summary>
    /// Leaves one line for an album request that takes over two seconds, answered or failed, with its phases from the
    /// request's timing: the route kind and the source only, never ids, tokens or addresses.
    /// </summary>
    internal static SlowRead Watch(ILogger? logger, string route, string source) => new(logger, route, source, Stopwatch.GetTimestamp());

    internal readonly struct SlowRead(ILogger? logger, string route, string source, long started) : IDisposable
    {
        public void Dispose()
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (logger == null || elapsed < Slow) return;
            var timing = RequestTiming.Current?.Snapshot(route);
            logger.LogInformation("Slow {Route} from {Source} took {ElapsedMs:F0} ms: provider {ProviderMs:F0} ms, media server {JellyfinMs:F0} ms, db {DbMs:F0} ms, stages {Stages}",
                route, source, elapsed.TotalMilliseconds, timing?.ProviderMs ?? 0, timing?.JellyfinMs ?? 0, timing?.DbMs ?? 0,
                timing?.StageSummary is { Length: > 0 } stages ? stages : "none");
        }
    }
}
