using allstarr.Core.Caching;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;

namespace allstarr.Core.ClientApiV2;

public sealed partial class V2LibraryAlbums
{
    // How long a whole search is good for; one a service missed is made again after SearchedFor.
    private static readonly TimeSpan ComparedFor = TimeSpan.FromDays(1);
    // An app that reads a page of albums at once must not crowd out what the listener searches for.
    private readonly SemaphoreSlim comparisons = new(2);

    /// <summary>What a service album was found to be on the other services, and when to look again.</summary>
    internal sealed record ServiceVersions(DateTimeOffset Again, List<RememberedTwin> Releases);

    /// <summary>
    /// A service album the library doesn't have, as every service has it: one release per service proven to be the album
    /// (<see cref="AlbumSongs.AreOneRelease"/>), in the listener's search order, with the album read as its own service's.
    /// Null while no other service is known to have it.
    /// <para>
    /// The album's page never waits for this. The services are searched and compared behind the first read, which says
    /// so with <c>Pending</c>, and what was found is remembered for the listener.
    /// </para>
    /// </summary>
    internal async Task<(IReadOnlyList<V2AlbumTwinRef>? Versions, bool Pending)> ServiceVersionsAsync(ProtocolExecutionContext execution, string id, Album album)
    {
        // The sources of one service read the same album, so they share what is known of it.
        if (catalog == null || cache is not { IsEnabled: true } store || RememberedKey(execution, CatalogKey(id)) is not { } remembered) return (null, false);
        var key = remembered + ":versions";
        var known = await store.GetAsync<ServiceVersions>(key);
        var running = !(known?.Again > DateTimeOffset.UtcNow) && CompareInBackground(store, execution, key, id, album, known?.Releases ?? []);
        if (known == null) return (null, running);

        var sources = await catalog.AlbumTwinSourcesAsync(execution);
        int Rank(string service) => sources.Select((source, index) => (source, index)).Where(item => ServiceCatalog.Of(item.source.ProviderId) == service)
            .Select(item => item.index).DefaultIfEmpty(int.MaxValue).First();
        bool Available(string service) => sources.Any(source => source.Available && ServiceCatalog.Of(source.ProviderId) == service);
        var opened = ServiceOf(id);
        var cleanOnly = execution.Policy?.Preferences.ExplicitFilter == "CleanOnly";
        var versions = known.Releases.GroupBy(release => ServiceOf(release.AlbumId), StringComparer.Ordinal)
            .Where(group => group.Key != opened && Rank(group.Key) != int.MaxValue).OrderBy(group => Rank(group.Key))
            .Select(group => (Rank: Rank(group.Key), Version: Remembered(Closest(group.Select(release => new Holding(release, null)), album.Title, Count(album), cleanOnly).Known) with
            {
                Current = false,
                Available = Available(group.Key)
            })).ToList();
        if (versions.Count == 0) return (null, false);
        var place = Rank(opened);
        versions.Insert(versions.Count(item => item.Rank < place), (place, ShapeRelease(execution, id, album) with
        {
            SongCount = album.Songs.Count > 0 ? V2AlbumEndpoints.Listed(execution, album) : album.SongCount,
            Current = true,
            // A service not used automatically still opened this album.
            Available = place == int.MaxValue || Available(opened)
        }));
        return ([.. versions.Select(item => item.Version)], false);
    }

    // The songs a listener may hear, and those the service left out of its list.
    private static int Count(Album album) => album.Songs.Count + ServiceAlbumReads.Unlisted(album);

    /// <returns>Whether the album is being compared now.</returns>
    private bool CompareInBackground(IApplicationCache store, ProtocolExecutionContext execution, string key, string id, Album album,
        List<RememberedTwin> known)
    {
        var title = FuzzyMatcher.AlbumNameForMatching(album.Title);
        var artist = FuzzyMatcher.SplitCredits(ArtistName(album) ?? "").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return false;
        if (!searchedBehind.TryAdd(key, 0)) return true;
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                var (releases, complete) = (known, false);
                await comparisons.WaitAsync();
                try
                {
                    using var stop = new CancellationTokenSource(BackgroundSearch);
                    var background = V2AutoplayReader.Bounded(execution, DateTimeOffset.UtcNow.Add(BackgroundSearch), stop.Token) with { SearchEveryService = true };
                    (releases, complete) = await CompareAsync(background, id, album, title, artist, known);
                }
                // What was known stays, and a later read tries again.
                catch (Exception) { }
                finally { comparisons.Release(); }
                try { await store.SetAsync(key, new ServiceVersions(DateTimeOffset.UtcNow + (complete ? ComparedFor : SearchedFor), releases), RememberedFor); }
                catch (Exception) { }
                finally { searchedBehind.TryRemove(key, out _); }
            });
        return true;
    }

    private async Task<(List<RememberedTwin> Releases, bool Complete)> CompareAsync(ProtocolExecutionContext execution, string id, Album album,
        string title, string artist, List<RememberedTwin> known)
    {
        var service = ServiceOf(id);
        Task<IReadOnlyList<Album>> Read(IEnumerable<string> ids) => catalog!.ReadAlbumsAsync(execution,
            [.. ids.Select(LocalLibraryService.ParseExternalResource).Where(parsed => parsed.isExternal).Select(parsed => (parsed.provider!, parsed.externalId!))],
            wait: BackgroundSearch);
        var report = new AlbumSearchReport();
        var searching = catalog!.AlbumTwinCandidatesAsync(execution, title, artist, Compared, BackgroundSearch, report);
        var recalling = Read(known.Select(release => release.AlbumId));
        // An album's line in a search or on an artist's page comes without its songs.
        var opened = album.Songs.Count > 0 && !ServiceAlbumReads.IsPartial(album) ? album : (await Read([id])).FirstOrDefault() ?? album;
        var sources = await catalog.AlbumTwinSourcesAsync(execution);
        int Rank(string albumId) => sources.Select((source, index) => (source, index))
            .Where(item => item.source.ProviderId == AppleMusicClient.NormalizeProviderId(ProviderOf(albumId)))
            .Select(item => item.index).DefaultIfEmpty(int.MaxValue).First();
        var candidates = (await searching).Concat(await recalling)
            .Where(item => V2Ids.IsValidSource(item.Id, V2IdKind.Album) && LocalLibraryService.ParseExternalResource(item.Id).isExternal && ServiceOf(item.Id) != service)
            .GroupBy(item => CatalogKey(item.Id), StringComparer.Ordinal)
            .Select(group => (Id: group.Select(item => item.Id).MinBy(Rank)!, Album: group.OrderBy(ServiceAlbumReads.IsPartial).ThenBy(item => Rank(item.Id)).First()))
            .OrderBy(item => Rank(item.Id)).ToArray();
        if (opened.Songs.Count == 0) return (known, false);

        var proven = new List<Album>();
        var releases = new List<RememberedTwin>();
        foreach (var (releaseId, release) in candidates)
        {
            var (shared, recorded) = AlbumSongs.Shared(opened, release);
            if (!AlbumSongs.AreOneRelease(shared, recorded, Count(opened), Count(release)))
            {
                // One proven before stands while its service gives only a part of its songs.
                if (ServiceAlbumReads.IsPartial(release) && known.Find(item => SameRelease(item.AlbumId, releaseId)) is { } before) releases.Add(before);
                continue;
            }
            proven.Add(release);
            releases.Add(new(releaseId, release.Title, release.Year, V2AlbumEndpoints.Listed(execution, release), recorded > 0 ? "songs" : "titles",
                ArtistName(release), release.IsExplicit));
        }
        // One that couldn't be read this time is still the album.
        releases.AddRange(known.Where(release => !candidates.Any(item => SameRelease(item.Id, release.AlbumId))));
        // The releases' songs are one another's copies, so a song played from one is known on all of them.
        if (proven.Count > 0) catalog.RememberAlbumCopies(execution, AlbumSongs.Copies(proven.Prepend(opened)));
        return (releases, report.Complete);
    }
}
