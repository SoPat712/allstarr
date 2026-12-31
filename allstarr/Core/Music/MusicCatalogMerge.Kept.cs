using System.Collections.Concurrent;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Providers.Apple;
using allstarr.Models.Domain;

namespace allstarr.Core.Music;

/// <summary>
/// Keeps what the services added to a library page. Services answer at different speeds and pause after failures, so
/// asked anew on every visit the same artist showed 47 more albums, then none, then 66, and every visit waited for them.
/// </summary>
public sealed partial class MusicCatalogMerge
{
    // Only the first visit waits, and a library album's own songs are what it is opened for.
    internal static readonly TimeSpan AlbumAdditionsWait = TimeSpan.FromSeconds(1);
    // Every question is a search at each service, and services pause somebody who asks too much. An artist's new release,
    // or an album no service had, is worth looking for within the hour; an album's song list hardly ever changes.
    internal static readonly TimeSpan AskAgainAfter = TimeSpan.FromHours(1);
    internal static readonly TimeSpan AlbumAgainAfter = TimeSpan.FromDays(1);
    // Nothing may only mean that the services couldn't be reached.
    internal static readonly TimeSpan AskAgainAfterNothing = TimeSpan.FromMinutes(2);
    // A service that failed, or was slower than the others, has its answer ready by then: the search goes on without the
    // page and keeps what it finds.
    internal static readonly TimeSpan AskAgainAfterPart = TimeSpan.FromMinutes(10);
    // A search answers once a few services have, and the others' answers are there for the next one a moment later. Without
    // a second look the page would be missing them until somebody opens it again after the ten minutes above.
    internal TimeSpan LateAnswersAfter { get; init; } = TimeSpan.FromSeconds(4);
    // The page is put together a little before its wait is over, so what has arrived is on it. The second look has nobody
    // waiting and only gives up on a service that hangs, well before the time for the whole search is up.
    private static readonly TimeSpan PutTogetherIn = TimeSpan.FromMilliseconds(300), HangsAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);
    private static readonly TimeSpan GatherFor = TimeSpan.FromSeconds(30);

    // Sure: the services answered once, so nothing found means nothing is missing.
    internal sealed record KeptAdditions<T>(DateTimeOffset AskAgain, IReadOnlyList<T> Items, bool Sure = false);

    /// <summary>What the services gave, how long that answer stands, and whether some of them were still working on theirs.</summary>
    private sealed record Additions<T>(IReadOnlyList<T> Items, TimeSpan Stands, bool SomeLate = false)
    {
        /// <summary>The sources whose whole answer the items were chosen from.</summary>
        public IReadOnlyList<string> Heard { get; init; } = [];
    }

    private readonly ConcurrentDictionary<string, object> _gathering = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal bool IsGathering => !_gathering.IsEmpty;

    /// <summary>
    /// The additions found before, at once, while newer ones are gathered behind the page; without any yet, those found
    /// within <paramref name="wait"/>. What takes longer is there on the next visit. <paramref name="find"/> is also given
    /// the moment by which it should answer with what it has.
    /// </summary>
    private async Task<IReadOnlyList<T>> KeptAsync<T>(ProtocolExecutionContext context, string kind, string[] about, TimeSpan wait,
        Func<ProtocolExecutionContext, Task, Task<Additions<T>>> find, Func<IReadOnlyList<T>, Additions<T>, IReadOnlyList<T>> keep)
    {
        if (cache is not { IsEnabled: true } store || context.Actor?.EffectiveUserId is not { } listener || listener == Guid.Empty)
            return await WithinWaitAsync(context, async () => (await find(context, Task.Delay(wait - PutTogetherIn))).Items, wait);
        // Another choice of services or of explicit songs, or a change in the library, is another page.
        var sources = (await providers.GetAlbumSourcesAsync(context)).Where(source => source.Playable).Select(source => source.ProviderId);
        var key = $"protocol:metadata:v2:library-additions:{kind}:{listener:N}:" + CanonicalCatalogKeys.Hash(string.Join('\n',
            [string.Join(',', sources), $"{context.Policy?.Preferences.ExplicitFilter}", context.BackendInstanceId, .. about]));
        var kept = await store.GetAsync<KeptAdditions<T>>(key);
        if (kept != null && _clock.GetUtcNow() < kept.AskAgain) return kept.Items;
        var gathering = ((Lazy<Task<IReadOnlyList<T>>>)_gathering.GetOrAdd(key, _ => new Lazy<Task<IReadOnlyList<T>>>(GatherAsync))).Value;
        if (kept is { Items.Count: > 0 } or { Sure: true }) return kept.Items;
        return await WithinWaitAsync(context, () => gathering, wait);

        Task<IReadOnlyList<T>> GatherAsync()
        {
            var first = new TaskCompletionSource<IReadOnlyList<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
            // The page may be gone before the services have answered, so this has its own time and no request behind it.
            var asking = ProviderRequestPriority.StillWaitedFor(async () =>
            {
                try
                {
                    var (items, someLate) = await AskAsync(kept?.Items ?? [], wait - PutTogetherIn);
                    first.SetResult(items);
                    if (!someLate) return true;
                    await Task.Delay(LateAnswersAfter);
                    await AskAsync(items, HangsAfter);
                    return true;
                }
                catch (Exception error) { return first.TrySetException(error); }
                finally { _gathering.TryRemove(key, out _); }
            });
            using (ExecutionContext.SuppressFlow()) _ = Task.Run(asking);
            // A visit that had something to show doesn't wait for this, so nobody else looks at its failure.
            _ = first.Task.ContinueWith(late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return first.Task;
        }

        async Task<(IReadOnlyList<T> Items, bool SomeLate)> AskAsync(IReadOnlyList<T> before, TimeSpan patience)
        {
            using var stop = new CancellationTokenSource(GatherFor);
            var background = ClientApiV2.V2AutoplayReader.Bounded(context, DateTimeOffset.UtcNow.Add(GatherFor), stop.Token);
            Additions<T> found;
            try { found = await find(background, Task.Delay(patience, stop.Token)); }
            // A service that fails is as silent as one that isn't there; asking it on every visit doesn't help it.
            catch (Exception) { found = new([], AskAgainAfterNothing); }
            var items = keep(before, found);
            await store.SetAsync(key, new KeptAdditions<T>(_clock.GetUtcNow() + found.Stands, items,
                found.Stands >= AskAgainAfter || kept?.Sure == true), KeptFor);
            return (items, found.SomeLate);
        }
    }

    /// <summary>
    /// What a service gives before <paramref name="soon"/>, or null when it failed or is still at work: one service must
    /// never hold back what the others gave. A read that is still going finishes for the next visit.
    /// </summary>
    internal static async Task<T?> InTimeAsync<T>(ProtocolExecutionContext context, Func<Task<T>> ask, Task soon) where T : class
    {
        try
        {
            var asking = ask();
            if (await Task.WhenAny(asking, soon) == asking) return await asking;
            _ = asking.ContinueWith(late => _ = late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        // A service's own time limit looks like a cancellation, so only the page's own cancellation counts as one.
        catch (Exception) when (!context.CancellationToken.IsCancellationRequested) { }
        context.CancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    // One service's album gives all of the songs. They stay until that service has answered again: one that is paused for an
    // hour doesn't turn its songs into another service's.
    private static IReadOnlyList<Song> KeepAlbumSongs(IReadOnlyList<Song> before, Additions<Song> now) =>
        before.Count == 0 || now.Heard.Any(source => Source(source) == Source(before[0].ExternalProvider)) ? now.Items : before;

    // A service that didn't answer this time keeps the albums it gave before. It has answered whichever of its sources did.
    private static IReadOnlyList<Album> KeepArtistAlbums(IReadOnlyList<Album> before, Additions<Album> found)
    {
        var now = found.Items;
        var answered = now.Select(album => Service(album.ExternalProvider ?? "")).ToHashSet(StringComparer.Ordinal);
        var silent = before.Where(album => !answered.Contains(Service(album.ExternalProvider ?? ""))).ToArray();
        return silent.Length == 0 ? now : MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(now.Concat(silent)));
    }

    private static string Source(string? provider) => AppleMusicClient.NormalizeProviderId(provider ?? "");
}
