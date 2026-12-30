using allstarr.Core.Caching;
using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Favorites;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace allstarr.Core.Music;

public sealed class SavedLibraryReader(IDbContextFactory<AllstarrDbContext> factory,
    IBackendPlaylistTargetResolver? targets = null, IEffectiveProviderPolicyResolver? effectivePolicies = null,
    ITrackIdentityService? identities = null, TimeProvider? timeProvider = null,
    IApplicationCache? cache = null, ApplicationCacheRequestCoalescer? readCoalescer = null)
{
    private sealed record SavedDatesEntry(IReadOnlyDictionary<string, DateTimeOffset> Dates, bool SharedScope);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan SearchIndexFreshFor = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(Guid Owner, string Protocol, string Instance, string Principal), SearchIndexEntry> searchIndexes = new();

    private sealed record IndexedTrack(int Order, FavoriteViewItem Item, Song Song);
    private sealed record IndexedAlbum(int Order, FavoriteViewItem Item, Album Album);

    private sealed record SearchIndex(ILookup<string, IndexedTrack> TracksById, ILookup<string, IndexedTrack> TracksByRecording,
        ILookup<string, IndexedAlbum> AlbumsByFamily, ILookup<string, IndexedTrack> TracksByAlbum,
        ILookup<string, IndexedAlbum> AlbumsById);

    private sealed class SearchIndexEntry(Lazy<Task<SearchIndex>> index, DateTimeOffset loadedAt, int favoriteEvents)
    {
        public Lazy<Task<SearchIndex>> Index { get; } = index;
        public DateTimeOffset LoadedAt { get; } = loadedAt;
        public int FavoriteEvents { get; } = favoriteEvents;
        public int Refreshing;
    }

    private async Task<SearchIndex> LoadSearchIndexAsync(ProtocolExecutionContext execution)
    {
        var saved = await ReadAsync(execution, CancellationToken.None);
        var tracks = saved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Track)
            .Select((item, order) => new IndexedTrack(order, item, item.Song())).ToArray();
        var albums = saved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Album).Select((item, order) =>
        {
            var album = item.Album();
            album.SongCount = null;
            return new IndexedAlbum(order, item, album);
        }).ToArray();
        return new(tracks.ToLookup(track => track.Item.ItemId, StringComparer.Ordinal),
            tracks.ToLookup(track => MusicSearchService.RecordingKey(track.Song), StringComparer.Ordinal),
            albums.ToLookup(album => MusicAlbumReleases.FamilyKey(album.Album), StringComparer.Ordinal),
            tracks.Where(track => track.Song.AlbumId != null).ToLookup(track => track.Song.AlbumId!, StringComparer.Ordinal),
            albums.ToLookup(album => album.Item.ItemId, StringComparer.Ordinal));
    }

    // Searches run far more often than a saved library changes, and loading it means reading every playlist's members. A search
    // uses the index it finds and an old one refreshes behind the scenes. A new heart replaces it straight away, since that's visible.
    private async Task<SearchIndex> SearchIndexAsync(ProtocolExecutionContext execution, Guid owner, CancellationToken cancellationToken)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var protocol = execution.Principal?.BackendType ?? "";
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var favoriteEvents = await db.Set<FavoriteEventRecord>().AsNoTracking().CountAsync(item => item.OwnerUserId == owner &&
            item.Protocol == protocol && item.BackendInstanceId == execution.BackendInstanceId, cancellationToken);
        var key = (owner, protocol, execution.BackendInstanceId, execution.VerifiedBackendPrincipalId ?? "");
        var entry = searchIndexes.AddOrUpdate(key, _ => new(new(() => LoadSearchIndexAsync(execution)), clock.GetUtcNow(), favoriteEvents),
            (_, known) => (known.Index.IsValueCreated && (known.Index.Value.IsFaulted || known.Index.Value.IsCanceled)) || known.FavoriteEvents != favoriteEvents
                ? new(new(() => LoadSearchIndexAsync(execution)), clock.GetUtcNow(), favoriteEvents) : known);
        var index = entry.Index.Value;
        if (clock.GetUtcNow() - entry.LoadedAt >= SearchIndexFreshFor && index.IsCompletedSuccessfully &&
            Interlocked.Exchange(ref entry.Refreshing, 1) == 0)
            _ = Task.Run(async () =>
            {
                try
                {
                    var refreshed = await LoadSearchIndexAsync(execution);
                    searchIndexes.TryUpdate(key, new(new(() => Task.FromResult(refreshed)), clock.GetUtcNow(), favoriteEvents), entry);
                }
                catch (Exception) { Volatile.Write(ref entry.Refreshing, 0); }
            }, CancellationToken.None);
        return await index.WaitAsync(cancellationToken);
    }

    internal async Task WarmSearchAsync(ProtocolExecutionContext execution, CancellationToken cancellationToken = default)
    {
        if (execution.Protocol == ProtocolKind.Jellyfin && execution.Actor?.EffectiveUserId is { } owner)
            await SearchIndexAsync(execution, owner, cancellationToken);
    }

    // An album built from its saved songs, in saved order. Albums from playlist songs can come from a source that
    // can't describe the album itself.
    internal async Task<Album?> AlbumAsync(ProtocolExecutionContext execution, string albumId, CancellationToken cancellationToken)
    {
        if (execution.Actor?.EffectiveUserId is not { } owner) return null;
        var index = await SearchIndexAsync(execution, owner, cancellationToken);
        var songs = index.TracksByAlbum[albumId].OrderBy(track => track.Order).Select(track => track.Song).ToList();
        if (songs.Count == 0) return null;
        var first = songs[0];
        var album = index.AlbumsById[albumId].Select(item => item.Item.Album()).FirstOrDefault() ?? new Album
        {
            Id = albumId,
            ExternalProvider = FavoriteDisplaySnapshot.Resource(albumId)?.ProviderId,
            ExternalId = FavoriteDisplaySnapshot.Resource(albumId)?.Value,
            Title = first.Album,
            Artist = first.AlbumArtist ?? first.Artist,
            ArtistId = first.AlbumArtists.FirstOrDefault()?.Id ?? first.ArtistId,
            Genre = first.Genre,
            Year = first.Year
        };
        album.Songs = songs;
        album.SongCount = songs.Count;
        return album;
    }

    public Task<IReadOnlyList<FavoriteViewItem>> ReadForRequestAsync(HttpContext http)
    {
        var execution = http.GetProtocolExecutionContext();
        if (execution == null || new[] { http.Request.RouteValues.GetValueOrDefault("userId")?.ToString(),
                http.Request.Query["UserId"].ToString() }.Any(user => !string.IsNullOrEmpty(user) && user != execution.VerifiedBackendPrincipalId))
            return Task.FromResult<IReadOnlyList<FavoriteViewItem>>([]);
        if (http.Items[typeof(SavedLibraryReader)] is Task<IReadOnlyList<FavoriteViewItem>> cached) return cached;
        var read = ReadCurrentAsync();
        http.Items[typeof(SavedLibraryReader)] = read;
        return read;

        async Task<IReadOnlyList<FavoriteViewItem>> ReadCurrentAsync() =>
            await ReadAsync(execution, http.RequestAborted, await new FavoriteViewReader(factory).ReadForRequestAsync(http));
    }

    internal async Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadDatesForRequestAsync(HttpContext http)
    {
        var execution = http.GetProtocolExecutionContext();
        if (execution == null || execution.Principal == null || new[] { http.Request.RouteValues.GetValueOrDefault("userId")?.ToString(),
                http.Request.Query["UserId"].ToString() }.Any(user => !string.IsNullOrEmpty(user) && user != execution.VerifiedBackendPrincipalId)) return new Dictionary<string, DateTimeOffset>();
        return Dates(await ReadCurrentAsync());

        static IReadOnlyDictionary<string, DateTimeOffset> Dates(SavedDatesEntry entry) =>
            new Dictionary<string, DateTimeOffset>(entry.Dates, FavoriteViewReader.ItemComparer(entry.SharedScope));

        async Task<SavedDatesEntry> ReadCurrentAsync()
        {
            if (cache?.IsEnabled != true || readCoalescer == null || execution.Protocol != ProtocolKind.Jellyfin || execution.Principal == null)
                return await LoadAsync();
            await using var db = await factory.CreateDbContextAsync(http.RequestAborted);
            HashSet<string>? visible = null;
            if (targets != null && (await db.PlaylistLinks.AsNoTracking().AnyAsync(link => link.TargetBackendInstanceId == execution.BackendInstanceId &&
                link.TargetProtocol == execution.Principal!.BackendType && link.Enabled && link.TargetPlaylistId != null, http.RequestAborted) ||
                await db.ExternalMetadataSnapshots.AsNoTracking().AnyAsync(item => item.Protocol == execution.Principal!.BackendType &&
                    item.BackendInstanceId == execution.BackendInstanceId && item.ResourceKind == "playlist-membership" && item.ProviderId == "allstarr", http.RequestAborted)))
                visible = await VisiblePlaylistKeysAsync(execution, http.RequestAborted);
            var scope = "saved-dates:" + CanonicalCatalogKeys.Hash(string.Join(',', (visible ?? []).Order(StringComparer.Ordinal)));
            string Key() => db.FeedReadKey(execution, scope) + ":" + db.FeedReadLibraryRevisionFor(execution.Actor?.EffectiveUserId);
            var key = Key();
            if (await cache.GetAsync<SavedDatesEntry>(key) is { } retained) return retained;
            return await readCoalescer.RunAsync(key, async () =>
            {
                if (await cache.GetAsync<SavedDatesEntry>(key) is { } shared) return shared;
                var entry = await LoadAsync(visible);
                if (key == Key()) await cache.SetAsync(key, entry, TimeSpan.FromSeconds(60));
                return entry;
            }, http.RequestAborted);
        }

        async Task<SavedDatesEntry> LoadAsync(HashSet<string>? visible = null)
        {
            var view = await ReadAsync(execution, http.RequestAborted, await new FavoriteViewReader(factory).ReadForRequestAsync(http), visible);
            return new(view.GroupBy(item => item.ItemId, FavoriteViewReader.ItemComparer(view))
                .ToDictionary(group => group.Key, group => group.Min(item => item.FavoritedAt), StringComparer.Ordinal), view.Any(item => item.SharedScope));
        }
    }

    public Task<IReadOnlyList<FavoriteViewItem>> ReadAsync(ProtocolExecutionContext execution,
        CancellationToken cancellationToken = default) => ReadAsync(execution, cancellationToken, null);

    private async Task<IReadOnlyList<FavoriteViewItem>> ReadAsync(ProtocolExecutionContext execution,
        CancellationToken cancellationToken, IReadOnlyList<FavoriteViewItem>? favoriteView, HashSet<string>? visible = null)
    {
        if (execution.Principal is not { } principal || execution.Actor?.EffectiveUserId is not { } owner) return [];
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == owner && user.Enabled &&
            user.BackendType == principal.BackendType && user.BackendInstanceId == execution.BackendInstanceId &&
            user.BackendPrincipalId == execution.VerifiedBackendPrincipalId, cancellationToken);
        if (user == null) return [];
        var sharedScope = await FavoriteLinkScope.MemberAsync(db, user, cancellationToken) != null;
        var favorites = favoriteView ?? await new FavoriteViewReader(factory).ReadAsync(execution, cancellationToken);
        var states = await db.Set<FavoriteStateRecord>().AsNoTracking().Where(item => item.OwnerUserId == owner &&
            item.Protocol == principal.BackendType && item.BackendInstanceId == execution.BackendInstanceId).ToArrayAsync(cancellationToken);
        var displays = states.Select(item => FavoriteDisplaySnapshot.Read(item.ItemId, item.DisplayMetadataJson))
            .OfType<FavoriteDisplaySnapshot>().ToDictionary(item => item.ItemId, StringComparer.Ordinal);
        foreach (var favorite in favorites) displays[favorite.ItemId] = favorite.Display;
        var currentEvents = states.Select(item => item.LastEventId).ToHashSet();
        var changes = new List<MembershipChange>();
        var events = await db.Set<FavoriteEventRecord>().AsNoTracking().Where(item => item.OwnerUserId == owner &&
            item.Protocol == principal.BackendType && item.BackendInstanceId == execution.BackendInstanceId &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId).ToArrayAsync(cancellationToken);
        foreach (var item in events)
        {
            var resource = FavoriteDisplaySnapshot.Resource(item.ItemId);
            if (resource == null || resource.ResourceKind == ProviderResourceKind.Playlist) continue;
            var display = displays.GetValueOrDefault(item.ItemId) ?? FavoriteDisplaySnapshot.Placeholder(item.ItemId, resource.ResourceKind);
            changes.Add(new(item.CreatedAt, (currentEvents.Contains(item.Id) ? "1" : "0") + item.Id, "heart:" + item.ItemId,
                item.Operation == FavoriteOperation.Favorite ? [display] : []));
        }
        var excludedSources = new HashSet<string>(StringComparer.Ordinal);
        visible = await ReadPlaylistChangesAsync(db, execution, owner, changes, excludedSources, visible, cancellationToken);
        await ReadSourceChangesAsync(db, execution, owner, changes, excludedSources, visible, cancellationToken);
        var archives = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner &&
            item.Protocol == principal.BackendType && item.BackendInstanceId == execution.BackendInstanceId &&
            item.BackendPrincipalId == execution.VerifiedBackendPrincipalId && item.ProviderId == "allstarr" &&
            item.ResourceKind == "library-membership-history").ToArrayAsync(cancellationToken);
        foreach (var archive in archives)
        {
            try { changes.AddRange(JsonSerializer.Deserialize<MembershipChange[]>(archive.PayloadJson, JsonOptions) ?? []); }
            catch (JsonException) { }
        }
        var membership = new Membership(displays);
        foreach (var change in changes.OrderBy(item => item.At).ThenBy(item => item.Order, StringComparer.Ordinal)) membership.Apply(change);
        foreach (var favorite in favorites.Where(item => item.SharedScope))
            membership.Apply(new(favorite.FavoritedAt, "current", "heart:" + favorite.ItemId, [favorite.Display]));
        // Current accepted state is authoritative even when old event rows were retained out of order.
        var hearted = favorites.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
        bool Unhearted(string source) => source.StartsWith("heart:", StringComparison.Ordinal) && !hearted.Contains(source[6..]);
        membership.Leave(Unhearted);
        membership.Leave(excludedSources.Contains);
        membership.CombineDetails(source => !excludedSources.Contains(source) && !Unhearted(source));
        var dates = membership.Dates;
        var itemComparer = FavoriteViewReader.ItemComparer(sharedScope);
        if (sharedScope) JoinLinkedIds(dates, displays, itemComparer);
        var rememberedAlbums = states.Select(item => FavoriteDisplaySnapshot.Read(item.ItemId, item.DisplayMetadataJson))
            .Where(item => item?.Kind == "album").OfType<FavoriteDisplaySnapshot>()
            .ToDictionary(item => item.ItemId, StringComparer.Ordinal);
        foreach (var id in dates.Keys)
        {
            if (displays[id].Kind != "album" || !rememberedAlbums.TryGetValue(id, out var remembered)) continue;
            var current = displays[id];
            displays[id] = current with
            {
                Upc = current.Upc ?? remembered.Upc,
                IsExplicit = current.IsExplicit ?? remembered.IsExplicit,
                Edition = current.Edition ?? remembered.Edition,
                ProviderIds = current.ProviderIds.Count > 0 ? current.ProviderIds : remembered.ProviderIds
            };
        }
        var currentDisplays = dates.Keys.Select(id => displays[id]).ToArray();
        var songCounts = currentDisplays.Where(item => item.Kind == "song" && item.AlbumId != null)
            .GroupBy(item => item.AlbumId!, itemComparer).ToDictionary(group => group.Key, group => group.Count(), itemComparer);
        var albumCounts = currentDisplays.Where(item => item.Kind == "album")
            .SelectMany(item => item.ArtistIds.Concat(item.AlbumArtistIds).Distinct(itemComparer))
            .GroupBy(id => id, itemComparer).ToDictionary(group => group.Key, group => group.Count(), itemComparer);
        foreach (var id in dates.Keys)
        {
            var display = displays[id];
            if (display.Kind == "album") displays[id] = display with
            {
                Count = songCounts.GetValueOrDefault(id)
            };
            else if (display.Kind == "artist") displays[id] = display with
            {
                Count = albumCounts.GetValueOrDefault(id)
            };
        }
        var saved = dates.OrderByDescending(item => item.Value).ThenBy(item => item.Key, StringComparer.Ordinal)
            .Where(item => FavoriteDisplaySnapshot.Resource(item.Key) != null)
            .Select(item => new FavoriteViewItem(item.Key, FavoriteDisplaySnapshot.Resource(item.Key)!, item.Value, displays[item.Key])
            { SharedScope = sharedScope }).ToArray();
        var policy = effectivePolicies == null ? null : await effectivePolicies.ResolveForUserAsync(owner, cancellationToken);
        return WithoutDuplicates(saved, hearted, policy, itemComparer);
    }

    /// <summary>Which hearts and playlists hold each item, and since when at least one of them has.</summary>
    private sealed class Membership(Dictionary<string, FavoriteDisplaySnapshot> displays)
    {
        private readonly Dictionary<string, HashSet<string>> sources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FavoriteDisplaySnapshot[]> sourceDisplays = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> active = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> Dates { get; } = new(StringComparer.Ordinal);

        public void Apply(MembershipChange change)
        {
            var members = Expand(change.Items).GroupBy(item => item.ItemId, StringComparer.Ordinal)
                .Select(group => group.First() with { Genres = group.SelectMany(item => item.Genres).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() }).ToArray();
            var current = members.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            foreach (var display in members) displays[display.ItemId] = display;
            var previous = sources.GetValueOrDefault(change.Source) ?? [];
            foreach (var id in previous.Except(current))
            {
                if (--active[id] == 0) Dates.Remove(id);
            }
            foreach (var id in current.Except(previous))
            {
                if (active.GetValueOrDefault(id) == 0) Dates[id] = change.At;
                active[id] = active.GetValueOrDefault(id) + 1;
            }
            sources[change.Source] = current;
            sourceDisplays[change.Source] = members;
        }

        public void Leave(Func<string, bool> leaves)
        {
            foreach (var source in sources.Where(pair => leaves(pair.Key)))
                foreach (var id in source.Value)
                    if (--active[id] == 0) Dates.Remove(id);
        }

        // Shows an item with the fullest details any of the sources that count has for it.
        public void CombineDetails(Func<string, bool> counts)
        {
            foreach (var group in sourceDisplays.Where(pair => counts(pair.Key))
                .SelectMany(pair => pair.Value).GroupBy(item => item.ItemId, StringComparer.Ordinal))
            {
                var best = group.OrderByDescending(item => item.Title != FavoriteDisplaySnapshot.Placeholder(item.ItemId,
                    FavoriteDisplaySnapshot.Resource(item.ItemId)!.ResourceKind).Title)
                    .ThenByDescending(item => item.Upc != null).ThenByDescending(item => item.IsExplicit.HasValue)
                    .ThenByDescending(item => item.ArtistIds.Length).First();
                var ratings = group.Where(item => item.IsExplicit.HasValue).Select(item => item.IsExplicit).Distinct().ToArray();
                displays[group.Key] = best with
                {
                    IsExplicit = ratings.Length == 1 ? ratings[0] : null,
                    Genres = group.SelectMany(item => item.Genres).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                };
            }
        }
    }

    private async Task<HashSet<string>?> ReadPlaylistChangesAsync(AllstarrDbContext db, ProtocolExecutionContext execution,
        Guid owner, List<MembershipChange> changes, HashSet<string> excludedSources, HashSet<string>? visible,
        CancellationToken cancellationToken)
    {
        var snapshots = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            item.Protocol == execution.Principal!.BackendType && item.BackendInstanceId == execution.BackendInstanceId &&
            item.ResourceKind == "playlist-membership" &&
            item.ProviderId == "allstarr").ToArrayAsync(cancellationToken);
        if (snapshots.Length > 0 && visible == null) visible = await VisiblePlaylistKeysAsync(execution, cancellationToken);
        foreach (var snapshot in snapshots)
        {
            var owned = snapshot.OwnerUserId == owner && snapshot.BackendPrincipalId == execution.VerifiedBackendPrincipalId;
            var accessible = targets == null ? owned : visible!.Contains(snapshot.ExternalIdHash);
            if (!owned && !accessible) continue;
            if (!accessible) excludedSources.Add("playlist:" + snapshot.ExternalIdHash);
            try
            {
                var state = JsonSerializer.Deserialize<WritablePlaylistState>(snapshot.PayloadJson, JsonOptions);
                var members = state?.Members?.Where(member => member.Song != null).Select(member => Display(member.ItemId, member.Song!)).ToArray() ?? [];
                changes.Add(new(snapshot.RetrievedAt, snapshot.SnapshotVersion.ToString("D10", CultureInfo.InvariantCulture), "playlist:" + snapshot.ExternalIdHash, members));
            }
            catch (JsonException) { }
        }
        return visible;
    }

    // One entry for each item that linked listeners saved under different ids, with its album and artists pointing at the ids kept.
    private static void JoinLinkedIds(Dictionary<string, DateTimeOffset> dates, Dictionary<string, FavoriteDisplaySnapshot> displays,
        IEqualityComparer<string> itemComparer)
    {
        foreach (var group in dates.Keys.ToArray().GroupBy(id => id, itemComparer).Where(group => group.Count() > 1))
        {
            var best = group.OrderByDescending(id => displays[id].Title != FavoriteDisplaySnapshot.Placeholder(id,
                FavoriteDisplaySnapshot.Resource(id)!.ResourceKind).Title)
                .ThenByDescending(id => displays[id].ArtistIds.Length + displays[id].AlbumArtistIds.Length)
                .ThenByDescending(id => displays[id].Album != null).ThenBy(id => id, StringComparer.Ordinal).First();
            var added = group.Min(id => dates[id]);
            displays[best] = displays[best] with { Genres = group.SelectMany(id => displays[id].Genres).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
            foreach (var id in group.Where(id => id != best)) dates.Remove(id);
            dates[best] = added;
        }
        var visibleIds = dates.Keys.ToDictionary(id => id, id => id, itemComparer);
        string Visible(string id) => visibleIds.GetValueOrDefault(id) ?? id;
        foreach (var id in dates.Keys)
        {
            var display = displays[id];
            displays[id] = display with
            {
                AlbumId = display.AlbumId == null ? null : Visible(display.AlbumId),
                ArtistIds = display.ArtistIds.Select(Visible).ToArray(),
                AlbumArtistIds = display.AlbumArtistIds.Select(Visible).ToArray()
            };
        }
    }

    // Leaves out songs and albums saved twice from different sources, and counts what is left.
    private static FavoriteViewItem[] WithoutDuplicates(FavoriteViewItem[] saved, HashSet<string> hearted,
        EffectiveProviderPolicySnapshot? policy, IEqualityComparer<string> itemComparer)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var replacements = new Dictionary<string, FavoriteViewItem>(StringComparer.Ordinal);
        var candidates = saved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Track &&
                     (item.Resource.ProviderId == "allstarr" || policy?.IsAutomatic(ProviderKey(item.Resource.ProviderId)) != false))
                 .OrderByDescending(item => hearted.Contains(item.ItemId)).ThenBy(item => item.FavoritedAt)
                 .ThenBy(item => item.ItemId, StringComparer.Ordinal).ToArray();
        var displaysBySong = candidates.ToDictionary(item => item.Song(), item => item);
        foreach (var group in MusicSearchService.PartitionMetadataRecordings(displaysBySong.Keys).Where(group => group.Count > 1))
        {
            var members = group.Select(song => displaysBySong[song]).ToArray();
            var chosen = members.OrderByDescending(item => hearted.Contains(item.ItemId)).ThenBy(item => item.FavoritedAt)
                .ThenBy(item => item.ItemId, StringComparer.Ordinal).First();
            var anchor = members.First(item => item.Display.DurationMilliseconds is > 0);
            replacements[chosen.ItemId] = chosen with
            {
                Display = chosen.Display with
                {
                    Album = string.IsNullOrWhiteSpace(chosen.Display.Album) ? anchor.Display.Album : chosen.Display.Album,
                    AlbumId = chosen.Display.AlbumId ?? anchor.Display.AlbumId,
                    DurationMilliseconds = chosen.Display.DurationMilliseconds is > 0 ? chosen.Display.DurationMilliseconds : anchor.Display.DurationMilliseconds
                }
            };
            foreach (var item in members.Where(item => item.ItemId != chosen.ItemId)) hidden.Add(item.ItemId);
        }
        var albumViews = saved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Album)
            .ToDictionary(item => item.Album(), item => item);
        foreach (var album in albumViews.Keys) album.SongCount = null;
        var albumParents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in albumViews.Keys.GroupBy(MusicAlbumReleases.FamilyKey).SelectMany(group => MusicAlbumReleases.Partition(group)).Where(group => group.Count > 1))
        {
            var members = group.Select(album => albumViews[album]).ToArray();
            var chosen = members.OrderByDescending(item => hearted.Contains(item.ItemId)).ThenBy(item => item.FavoritedAt)
                .ThenBy(item => item.ItemId, StringComparer.Ordinal).First();
            foreach (var item in members.Where(item => item.ItemId != chosen.ItemId))
            {
                hidden.Add(item.ItemId);
                albumParents[item.ItemId] = chosen.ItemId;
            }
        }
        foreach (var item in saved.Where(item => item.Display.AlbumId != null && albumParents.ContainsKey(item.Display.AlbumId)))
        {
            var current = replacements.GetValueOrDefault(item.ItemId, item);
            replacements[item.ItemId] = current with
            { Display = current.Display with { AlbumId = albumParents[item.Display.AlbumId!] } };
        }
        var visibleSaved = saved.Where(item => !hidden.Contains(item.ItemId))
            .Select(item => replacements.GetValueOrDefault(item.ItemId, item)).ToArray();
        var visibleSongCounts = visibleSaved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Track && item.Display.AlbumId != null)
            .GroupBy(item => item.Display.AlbumId!, itemComparer).ToDictionary(group => group.Key, group => group.Count(), itemComparer);
        var albumLabels = visibleSaved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Album)
            .Select(item => item.Album()).GroupBy(MusicAlbumReleases.FamilyKey).SelectMany(group => MusicAlbumReleases.Collapse(group)).ToDictionary(album => album.Id, album => album.Title, StringComparer.Ordinal);
        var visibleAlbumCounts = visibleSaved.Where(item => item.Resource.ResourceKind == ProviderResourceKind.Album)
            .SelectMany(item => item.Display.ArtistIds.Concat(item.Display.AlbumArtistIds).Distinct(itemComparer))
            .GroupBy(id => id, itemComparer).ToDictionary(group => group.Key, group => group.Count(), itemComparer);
        return visibleSaved.Select(item => item.Resource.ResourceKind == ProviderResourceKind.Album
            ? item with { Display = item.Display with { Count = visibleSongCounts.GetValueOrDefault(item.ItemId), Title = albumLabels[item.ItemId] } }
            : item.Resource.ResourceKind == ProviderResourceKind.Artist
                ? item with { Display = item.Display with { Count = visibleAlbumCounts.GetValueOrDefault(item.ItemId) } }
                : item).ToArray();
    }

    /// <returns>The ids of the albums that the listener saved.</returns>
    internal async Task<IReadOnlySet<string>> PreferSavedIdsAsync(ProtocolExecutionContext execution, IReadOnlyList<Song> songs,
        IReadOnlyList<Album> albums, CancellationToken cancellationToken)
    {
        var savedAlbums = new HashSet<string>(StringComparer.Ordinal);
        if (songs.Count == 0 && albums.Count == 0 || execution.Actor?.EffectiveUserId is not { } owner) return savedAlbums;
        var saved = await SearchIndexAsync(execution, owner, cancellationToken);
        var policy = effectivePolicies == null ? null : await effectivePolicies.ResolveForUserAsync(owner, cancellationToken);
        var matchedSongs = new List<(Song Song, FavoriteViewItem Match)>();
        foreach (var song in songs.Where(song => policy?.IsAutomatic(ProviderKey(song.ExternalProvider ?? "")) != false))
        {
            // Only the same title and artist can match, so nothing else in the library needs comparing.
            var match = saved.TracksById[song.Id].Concat(saved.TracksByRecording[MusicSearchService.RecordingKey(song)])
                .OrderBy(track => track.Order).FirstOrDefault(track =>
                {
                    var item = track.Item;
                    return (item.Resource.ProviderId == "allstarr" || policy?.IsAutomatic(ProviderKey(item.Resource.ProviderId)) != false) &&
                        (song.ExplicitContentLyrics is not (0 or 1 or 3) || item.Display.IsExplicit != null || item.ItemId == song.Id ||
                         ProviderKey(item.Resource.ProviderId) == ProviderKey(song.ExternalProvider ?? "") && item.Resource.Value == song.ExternalId) &&
                        (item.ItemId == song.Id ||
                         (ProviderKey(item.Resource.ProviderId) != ProviderKey(song.ExternalProvider ?? "") || item.Resource.Value == song.ExternalId) &&
                         (item.Display.DurationMilliseconds is > 0 || song.PreciseDuration?.TotalSeconds is > 0 || song.Duration is > 0) &&
                         MusicSearchService.MetadataRecordingsMatch(track.Song, song, allowSparse: true));
                })?.Item;
            if (match == null || match.ItemId == song.Id) continue;
            matchedSongs.Add((song, match));
        }
        var recordingIds = matchedSongs.Select(item => item.Match.ItemId).Distinct(StringComparer.Ordinal).ToArray();
        var recordings = identities == null || recordingIds.Length == 0 ? new Dictionary<string, CanonicalRecordingIdentity?>() :
            await identities.ResolveRecordingsAsync(execution.Actor!, recordingIds, cancellationToken);
        foreach (var (song, match) in matchedSongs)
        {
            var recording = recordings.GetValueOrDefault(match.ItemId);
            song.Id = match.ItemId;
            song.CanonicalRecordingId = recording?.Id ??
                (match.Resource.ProviderId == "allstarr" && Guid.TryParse(match.Resource.Value, out var id) ? id : null);
            if (song.PreciseDuration?.TotalSeconds is not > 0 && song.Duration is not > 0 && match.Display.DurationMilliseconds is > 0)
            {
                song.PreciseDuration = TimeSpan.FromMilliseconds(match.Display.DurationMilliseconds.Value);
                song.Duration = (int)(match.Display.DurationMilliseconds.Value / 1000);
            }
            if (string.IsNullOrWhiteSpace(song.Album)) song.Album = match.Display.Album ?? string.Empty;
        }
        foreach (var album in albums.Where(album => policy?.IsAutomatic(ProviderKey(album.ExternalProvider ?? "")) != false))
        {
            var match = saved.AlbumsByFamily[MusicAlbumReleases.FamilyKey(album)].OrderBy(known => known.Order).FirstOrDefault(known =>
            {
                if (policy?.IsAutomatic(ProviderKey(known.Item.Resource.ProviderId)) == false) return false;
                return MusicAlbumReleases.SameRelease(known.Album, album) &&
                    (known.Album.IsExplicit != null || album.IsExplicit == null || MusicAlbumReleases.SameCatalog(known.Album, album) ||
                     !albums.Any(other => other.IsExplicit != null && other.IsExplicit != album.IsExplicit &&
                         MusicAlbumReleases.NormalizeUpc(album.Upc) is { } upc && MusicAlbumReleases.NormalizeUpc(other.Upc) == upc));
            })?.Item;
            if (match == null) continue;
            album.Id = match.ItemId;
            savedAlbums.Add(match.ItemId);
        }
        return savedAlbums;
    }

    private static string ProviderKey(string provider) =>
        allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(provider);

    private async Task<HashSet<string>> VisiblePlaylistKeysAsync(ProtocolExecutionContext execution, CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (targets == null) return keys;
        var target = targets.Resolve(execution.Principal!.BackendType);
        var context = new BackendPlaylistTargetContext(execution.BackendInstanceId, execution.VerifiedBackendPrincipalId);
        for (var offset = 0; ; offset += 200)
        {
            var page = target is JellyfinPlaylistTarget jellyfin
                ? await jellyfin.ListPageAsync(context, null, offset, 200, cancellationToken, includeWriteAccess: false)
                : await target.ListPageAsync(context, null, offset, 200, cancellationToken);
            if (!page.IsSuccess || page.Value == null) return [];
            foreach (var playlist in page.Value) keys.Add(WritablePlaylistMembership.Key(execution, playlist.BackendPlaylistId));
            if (page.Value.Count < 200) return keys;
        }
    }

    private async Task ReadSourceChangesAsync(AllstarrDbContext db, ProtocolExecutionContext execution,
        Guid owner, List<MembershipChange> changes, HashSet<string> excludedSources, HashSet<string>? visible,
        CancellationToken cancellationToken)
    {
        var candidates = await db.PlaylistLinks.AsNoTracking().Where(link =>
            link.TargetBackendInstanceId == execution.BackendInstanceId &&
            (execution.Protocol == ProtocolKind.Jellyfin ? link.TargetProtocol == "jellyfin" :
                link.TargetProtocol == "subsonic" || link.TargetProtocol == "opensubsonic" || link.TargetProtocol == "navidrome"))
            .ToArrayAsync(cancellationToken);
        if (execution.Protocol == ProtocolKind.Jellyfin && visible == null && targets != null &&
            candidates.Any(link => link.Enabled && link.TargetPlaylistId != null))
            visible = await VisiblePlaylistKeysAsync(execution, cancellationToken);
        var links = new List<PlaylistLinkRecord>();
        foreach (var link in candidates)
        {
            if (link.TargetPlaylistId == null)
            {
                if (link.OwnerUserId == owner)
                {
                    links.Add(link);
                    if (!link.Enabled) changes.Add(new(link.UpdatedAt, "removed", "source:" + link.Id, []));
                }
                continue;
            }
            var accessible = false;
            if (visible != null && execution.Protocol == ProtocolKind.Jellyfin)
                accessible = link.Enabled && visible.Contains(WritablePlaylistMembership.Key(execution, link.TargetPlaylistId));
            else if (targets != null && link.Enabled)
            {
                var authorized = await targets.Resolve(link.TargetProtocol).ReadAsync(
                    new BackendPlaylistTargetContext(execution.BackendInstanceId, execution.VerifiedBackendPrincipalId),
                    link.TargetPlaylistId, cancellationToken);
                accessible = authorized.IsSuccess && authorized.Value != null;
            }
            if (!accessible && link.OwnerUserId != owner) continue;
            links.Add(link);
            if (!accessible) excludedSources.Add("source:" + link.Id);
            if (!link.Enabled) changes.Add(new(link.UpdatedAt, "removed", "source:" + link.Id, []));
        }
        // Feeds and playlists followed from someone else stay playlists; their songs don't fill the library unless chosen.
        var kinds = await PlaylistSourceKinds.LatestAsync(db, links.Select(link => link.Id).ToArray(), cancellationToken);
        await LoadSourceChangesAsync(db, links
            .Where(link => PlaylistSourceKinds.CountsTowardLibrary(link.CountsTowardLibrary, kinds.GetValueOrDefault(link.Id)))
            .Select(link => link.Id).ToArray(), changes, cancellationToken);
    }

    private static async Task LoadSourceChangesAsync(AllstarrDbContext db, Guid[] linkIds,
        List<MembershipChange> changes, CancellationToken cancellationToken)
    {
        if (linkIds.Length == 0) return;
        // Every published version of every playlist is read, so the same song appears once per version that held it;
        // each song's stored payload is read and parsed once, not once per version.
        var snapshots = await db.PlaylistSourceSnapshots.AsNoTracking().Where(snapshot => EF.Parameter(linkIds).Contains(snapshot.PlaylistLinkId) &&
            snapshot.PublishedAt != null).ToArrayAsync(cancellationToken);
        var snapshotIds = snapshots.Select(snapshot => snapshot.Id).ToArray();
        if (snapshotIds.Length == 0) return;
        var rows = await (from entry in db.PlaylistSourceEntries.AsNoTracking()
                          join metadata in db.ExternalMetadataSnapshots.AsNoTracking() on entry.ExternalMetadataSnapshotId equals metadata.Id
                          join identity in db.ProviderTrackIdentities.AsNoTracking() on metadata.ProviderTrackIdentityId equals identity.Id
                          join snapshot in db.PlaylistSourceSnapshots.AsNoTracking() on entry.PlaylistSourceSnapshotId equals snapshot.Id
                          join link in db.PlaylistLinks.AsNoTracking() on snapshot.PlaylistLinkId equals link.Id
                          where EF.Parameter(snapshotIds).Contains(entry.PlaylistSourceSnapshotId) && metadata.ResourceKind == "track" &&
                              metadata.OwnerUserId == link.OwnerUserId && snapshot.OwnerUserId == link.OwnerUserId &&
                              metadata.ProviderAccountId == link.ProviderAccountId && metadata.Protocol == link.TargetProtocol &&
                              metadata.BackendInstanceId == link.TargetBackendInstanceId && identity.ProviderId == metadata.ProviderId &&
                              identity.ResourceKind == ProviderResourceKind.Track && identity.ExternalIdHash == metadata.ExternalIdHash &&
                              (identity.ProviderAccountId == metadata.ProviderAccountId || identity.ProviderAccountId == null && identity.Scope == ProviderIdentityScope.Catalog) &&
                              (identity.Verification == ProviderIdentityVerification.Verified || identity.Verification == ProviderIdentityVerification.Pinned)
                          select new { entry.PlaylistSourceSnapshotId, entry.ExternalMetadataSnapshotId, identity.ProviderId, identity.ExternalId, identity.VerificationMethod, identity.CanonicalRecordingId })
            .ToArrayAsync(cancellationToken);
        var metadataIds = rows.Select(row => row.ExternalMetadataSnapshotId).Distinct().ToArray();
        var payloads = metadataIds.Length == 0 ? new Dictionary<Guid, string>() : await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(item => EF.Parameter(metadataIds).Contains(item.Id))
            .Select(item => new { item.Id, item.PayloadJson })
            .ToDictionaryAsync(item => item.Id, item => item.PayloadJson, cancellationToken);
        // A song whose published match is a copy in the listener's media server library is that library item, which the
        // media server lists itself with its own album; listing it here too made a second, unplayable song and album.
        var local = (await (from entry in db.PlaylistSourceEntries.AsNoTracking()
                            join match in db.TrackMatches.AsNoTracking() on entry.PublishedTrackMatchId equals match.Id
                            where EF.Parameter(snapshotIds).Contains(entry.PlaylistSourceSnapshotId) && match.LibraryTrackId != null &&
                                (match.State == TrackMatchState.Accepted || match.State == TrackMatchState.Pinned)
                            select new { entry.PlaylistSourceSnapshotId, entry.ExternalMetadataSnapshotId })
                .ToArrayAsync(cancellationToken)).Select(item => (item.PlaylistSourceSnapshotId, item.ExternalMetadataSnapshotId)).ToHashSet();
        // The identity joined to a stored song is the one its metadata links to, so its display is the same in every version.
        var parsed = new Dictionary<Guid, FavoriteDisplaySnapshot?>();
        var songs = new List<(Guid Snapshot, FavoriteDisplaySnapshot Display, bool Local)>();
        foreach (var row in rows)
        {
            if (!parsed.TryGetValue(row.ExternalMetadataSnapshotId, out var display))
            {
                display = payloads.TryGetValue(row.ExternalMetadataSnapshotId, out var payloadJson)
                    ? SourceDisplay(payloadJson, row.ProviderId, row.ExternalId, row.VerificationMethod, row.CanonicalRecordingId)
                    : null;
                parsed[row.ExternalMetadataSnapshotId] = display;
            }
            if (display != null)
                songs.Add((row.PlaylistSourceSnapshotId, display, local.Contains((row.PlaylistSourceSnapshotId, row.ExternalMetadataSnapshotId))));
        }
        // An album with any song in the library is the library's album, so its other songs don't build a second one.
        var localAlbums = songs.Where(song => song.Local && song.Display.AlbumId != null).Select(song => song.Display.AlbumId!)
            .ToHashSet(StringComparer.Ordinal);
        var songsBySnapshot = songs.Where(song => !song.Local).ToLookup(song => song.Snapshot);
        foreach (var snapshot in snapshots)
        {
            var members = songsBySnapshot[snapshot.Id]
                .Select(song => song.Display.AlbumId is { } album && localAlbums.Contains(album) ? song.Display with { AlbumId = null } : song.Display)
                .ToList();
            changes.Add(new(snapshot.PublishedAt!.Value, snapshot.SnapshotVersion.ToString("D10", CultureInfo.InvariantCulture), "source:" + snapshot.PlaylistLinkId, members));
        }
    }

    private static FavoriteDisplaySnapshot? SourceDisplay(string payloadJson, string providerId, string externalId,
        string verificationMethod, Guid canonicalRecordingId)
    {
        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            var song = payload.RootElement.Deserialize<Song>(JsonOptions);
            if (song == null || string.IsNullOrWhiteSpace(song.Title)) return null;
            // A source that only gave a private track key keeps that key, not the provider's id, so the song is
            // offered as its recording, which plays through its matched source.
            var id = verificationMethod == "source-snapshot-hash"
                ? CanonicalRecordingRecord.DefaultPublicId(canonicalRecordingId)
                : $"ext-{providerId}-song-{externalId}";
            var display = Display(id, song);
            // Some services store an unknown length as null; reading a number from it would throw past the catch below.
            if (payload.RootElement.TryGetProperty("DurationMilliseconds", out var duration) && duration.ValueKind == JsonValueKind.Number &&
                duration.TryGetInt64(out var milliseconds))
                display = display with { DurationMilliseconds = milliseconds };
            if (payload.RootElement.TryGetProperty("IsExplicit", out var explicitValue) &&
                explicitValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
                display = display with { IsExplicit = explicitValue.GetBoolean() };
            return display;
        }
        catch (JsonException) { return null; }
    }

    internal static async Task ArchiveSourceAsync(AllstarrDbContext db, ProtocolExecutionContext execution,
        PlaylistLinkRecord link, DateTimeOffset removedAt, CancellationToken cancellationToken)
    {
        var changes = new List<MembershipChange>();
        await LoadSourceChangesAsync(db, [link.Id], changes, cancellationToken);
        if (changes.Count == 0) return;
        changes.Add(new(removedAt, "removed", "source:" + link.Id, []));
        var payload = JsonSerializer.Serialize(changes);
        static string Hash(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = link.OwnerUserId,
            Protocol = execution.Protocol.ToString().ToLowerInvariant(),
            BackendInstanceId = link.TargetBackendInstanceId,
            BackendPrincipalId = execution.VerifiedBackendPrincipalId,
            ProviderId = "allstarr",
            ResourceKind = "library-membership-history",
            ExternalIdHash = Hash(link.Id.ToString()),
            SnapshotVersion = 1,
            ProviderRevision = "1",
            PayloadJson = payload,
            PayloadSha256 = Hash(payload),
            CorrelationId = execution.CorrelationId,
            RetrievedAt = removedAt
        });
    }

    private static FavoriteDisplaySnapshot Display(string id, Song song) => new(1, id, "song", song.Title,
        song.Artists is { Count: > 0 } ? song.Artists.ToArray() : string.IsNullOrWhiteSpace(song.Artist) ? [] : [song.Artist],
        song.Album, song.PreciseDuration is { } duration ? (long)duration.TotalMilliseconds : song.Duration * 1000L, song.Year)
    {
        ArtistIds = song.ArtistIds is { Count: > 0 } ? song.ArtistIds.ToArray() : song.ArtistId == null ? [] : [song.ArtistId],
        AlbumArtists = song.AlbumArtists is { Count: > 0 } ? song.AlbumArtists.Select(artist => artist.Name).ToArray()
            : string.IsNullOrWhiteSpace(song.AlbumArtist) ? [] : [song.AlbumArtist],
        AlbumArtistIds = song.AlbumArtists is { Count: > 0 } ? song.AlbumArtists.Select(artist => artist.Id).ToArray()
            : song.ArtistId == null ? [] : [song.ArtistId],
        AlbumId = song.AlbumId,
        Genres = song.Genre == null ? [] : [song.Genre],
        IsExplicit = song.ExplicitContentLyrics switch { 1 => true, 0 or 3 => false, _ => null },
        Upc = song.Upc
    };

    private static IEnumerable<FavoriteDisplaySnapshot> Expand(IEnumerable<FavoriteDisplaySnapshot> items)
    {
        foreach (var item in items)
        {
            if (FavoriteDisplaySnapshot.Resource(item.ItemId) is not { } resource || resource.ResourceKind == ProviderResourceKind.Playlist) continue;
            yield return item;
            if (resource.ResourceKind != ProviderResourceKind.Track) continue;
            if (item.AlbumId is { } album && FavoriteDisplaySnapshot.Resource(album)?.ResourceKind == ProviderResourceKind.Album)
                yield return new(1, album, "album", item.Album ?? "Saved album", item.AlbumArtists.Length > 0 ? item.AlbumArtists : item.Artists, Year: item.Year)
                {
                    ArtistIds = item.ArtistIds,
                    AlbumArtistIds = item.AlbumArtistIds,
                    AlbumArtists = item.AlbumArtists,
                    Genres = item.Genres,
                    Upc = item.Upc
                };
            foreach (var id in item.ArtistIds.Concat(item.AlbumArtistIds).Distinct(StringComparer.Ordinal))
                if (FavoriteDisplaySnapshot.Resource(id)?.ResourceKind == ProviderResourceKind.Artist)
                {
                    var index = Array.IndexOf(item.ArtistIds, id);
                    var albumIndex = Array.IndexOf(item.AlbumArtistIds, id);
                    var name = index >= 0 ? item.Artists.ElementAtOrDefault(index) : albumIndex >= 0 ? item.AlbumArtists.ElementAtOrDefault(albumIndex) : null;
                    yield return new(1, id, "artist", name ?? "Saved artist", []) { Genres = item.Genres };
                }
        }
    }

    private sealed record MembershipChange(DateTimeOffset At, string Order, string Source, IReadOnlyList<FavoriteDisplaySnapshot> Items);
}
