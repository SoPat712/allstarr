using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Moq;

namespace allstarr.Tests;

/// <summary>What services add to a library page is the same on every visit, whichever of them answers this time.</summary>
public sealed class MusicCatalogMergeKeptTests
{
    private static readonly Guid Listener = Guid.CreateVersion7();
    private readonly ProtocolExecutionContext _context = new(
        ProtocolKind.Jellyfin, "backend", Listener.ToString(),
        new AllstarrPrincipal(Listener, "jellyfin", "backend", Listener.ToString(), "Listener", false), "kept-test",
        DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None);
    private readonly Clock _clock = new();
    private readonly Mock<IProtocolProviderGateway> _gateway = new();
    private readonly Dictionary<string, List<Album>?> _catalogs = new(StringComparer.Ordinal)
    {
        ["deezer"] = [Release("deezer", "d1", "Visions"), Release("deezer", "d2", "Halfaxa")],
        ["qobuz"] = [Release("qobuz", "q1", "Visions"), Release("qobuz", "q2", "Art Angels")]
    };
    private string[] _sources = ["deezer", "qobuz"];
    private bool _incomplete;
    private readonly MusicCatalogMerge _merge;

    public MusicCatalogMergeKeptTests()
    {
        _gateway.Setup(item => item.GetAlbumSourcesAsync(It.IsAny<ProtocolExecutionContext>()))
            .ReturnsAsync(() => _sources.Select(source => new ProtocolAlbumSource(source, true, true)).ToArray());
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, 20, null))
            .ReturnsAsync(() => new SearchResult
            {
                Artists = _catalogs.Where(catalog => catalog.Value != null).Select(catalog => new Artist
                { Id = $"ext-{catalog.Key}-artist-a", Name = "Grimes", ExternalProvider = catalog.Key, ExternalId = "a", AlbumCount = 2 }).ToList(),
                Incomplete = _incomplete
            });
        _gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), "a"))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string _) => _catalogs[provider] ?? throw new HttpRequestException("paused"));
        _gateway.Setup(item => item.ListPlayableSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> songs) => songs);
        _merge = new MusicCatalogMerge(_gateway.Object, cache: new TestMemoryApplicationCache(), clock: _clock)
        { LateAnswersAfter = TimeSpan.FromMilliseconds(50) };
    }

    [Fact]
    public async Task ArtistAlbums_StayTheSameWhenAServicePauses()
    {
        string[] both = ["Art Angels", "Halfaxa"];
        Assert.Equal(both, await ArtistPageAsync());
        Assert.Equal(both, await ArtistPageAsync());
        VerifySearches(1);

        // Every service is paused when the page is looked at much later: it still shows what it showed.
        var saved = _catalogs["qobuz"];
        _catalogs["qobuz"] = null;
        _clock.Now += MusicCatalogMerge.AskAgainAfter;
        Assert.Equal(both, await ArtistPageAsync());
        await GatheredAsync(2);
        Assert.Equal(both, await ArtistPageAsync());

        // Once it answers again, its new album is there on the visit after.
        _catalogs["qobuz"] = [.. saved!, Release("qobuz", "q3", "Miss Anthropocene")];
        _clock.Now += MusicCatalogMerge.AskAgainAfter;
        await ArtistPageAsync();
        await GatheredAsync(3);
        Assert.Equal(["Art Angels", "Halfaxa", "Miss Anthropocene"], await ArtistPageAsync());
        VerifySearches(3);
    }

    // One time Qobuz is read through its extension, the next through the built-in source.
    [Fact]
    public async Task ArtistAlbums_AServiceReadThroughAnotherSourceIsListedOnce()
    {
        _catalogs.Remove("qobuz");
        _catalogs["spotiflac-qobuz-web"] = [Release("spotiflac-qobuz-web", "q1", "Visions"), Release("spotiflac-qobuz-web", "q9", "Art Angels (Clean)")];
        Assert.Equal(["Art Angels (Clean)", "Halfaxa"], await ArtistPageAsync());

        _catalogs.Remove("spotiflac-qobuz-web");
        _catalogs["qobuz"] = [Release("qobuz", "q1", "Visions"), Release("qobuz", "q2", "Art Angels")];
        _clock.Now += MusicCatalogMerge.AskAgainAfter;
        await ArtistPageAsync();
        await GatheredAsync(2);
        Assert.Equal(["Art Angels", "Halfaxa"], await ArtistPageAsync());
    }

    // The first visit waits for the services, so what they are asked goes ahead of background work; a later visit shows what
    // is kept, and the services are asked behind it.
    [Fact]
    public async Task ArtistAlbums_AreAskedForAheadOfBackgroundWorkOnlyWhileThePageWaits()
    {
        var background = new List<bool>();
        _gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "a"))
            .Callback(() => background.Add(ProviderRequestPriority.IsBackground)).ReturnsAsync(_catalogs["qobuz"]!);

        using (ProviderRequestPriority.SomebodyWaits()) await ArtistPageAsync();
        _clock.Now += MusicCatalogMerge.AskAgainAfter;
        await ArtistPageAsync();
        await GatheredAsync(2);

        Assert.Equal([false, true], background);
    }

    [Fact]
    public async Task ArtistAlbums_AreAskedForAnewWhenTheListenersServicesOrLibraryChange()
    {
        await ArtistPageAsync();
        _sources = ["deezer"];
        _catalogs.Remove("qobuz");
        Assert.Equal(["Halfaxa"], await ArtistPageAsync());
        Assert.Empty(await ArtistPageAsync("Visions", "Halfaxa"));
        VerifySearches(3);
    }

    // A search answers once a few services have. The page is shown with those, and looked at once more for the others.
    [Fact]
    public async Task ArtistAlbums_AServiceStillAnsweringTheSearchJoinsAMomentLater()
    {
        var qobuz = _catalogs["qobuz"];
        _catalogs.Remove("qobuz");
        _incomplete = true;
        Assert.Equal(["Halfaxa"], await ArtistPageAsync());

        _incomplete = false;
        _catalogs["qobuz"] = qobuz;
        await GatheredAsync(2);
        Assert.Equal(["Art Angels", "Halfaxa"], await ArtistPageAsync());
        VerifySearches(2);
    }

    [Theory]
    [InlineData("slow search")]
    [InlineData("failed catalog")]
    public async Task ArtistAlbums_AServiceThatWasTooSlowJoinsWithinTheHour(string trouble)
    {
        var qobuz = _catalogs["qobuz"];
        if (trouble == "slow search")
        {
            _catalogs.Remove("qobuz");
            _incomplete = true;
        }
        else
            _gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "a")).ThrowsAsync(new HttpRequestException("busy"));
        Assert.Equal(["Halfaxa"], await ArtistPageAsync());
        // The search that left a service out is looked at once more a moment later, not on every visit.
        var searches = trouble == "slow search" ? 2 : 1;
        await GatheredAsync(searches);
        Assert.Equal(["Halfaxa"], await ArtistPageAsync());
        VerifySearches(searches);

        _incomplete = false;
        _catalogs["qobuz"] = qobuz;
        _gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "a")).ReturnsAsync(qobuz!);
        _clock.Now += MusicCatalogMerge.AskAgainAfterPart;
        await ArtistPageAsync();
        await GatheredAsync(searches + 1);
        Assert.Equal(["Art Angels", "Halfaxa"], await ArtistPageAsync());
    }

    // A service that hangs says nothing at all, which is not the same as one that fails: the quick ones are shown without it.
    [Fact]
    public async Task ArtistAlbums_AServiceThatHangsDoesNotHideTheOthers()
    {
        var hang = new TaskCompletionSource<List<Album>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "a")).Returns(hang.Task);

        // The first visit already has them, and the hanging service joins once it answers.
        Assert.Equal(["Art Angels"], await ArtistPageAsync());
        hang.SetResult(_catalogs["deezer"]!);
        await GatheredAsync(2);
        Assert.Equal(["Art Angels", "Halfaxa"], await ArtistPageAsync());
    }

    // What a service's own time limit throws looks like a cancelled request.
    [Fact]
    public async Task ArtistAlbums_AServiceThatTimesOutDoesNotHideTheOthers()
    {
        _gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "a")).ThrowsAsync(new TaskCanceledException());

        Assert.Equal(["Art Angels"], await ArtistPageAsync());
    }

    [Theory]
    [InlineData("cut short", 1)]
    [InlineData("empty", 0)]
    [InlineData("paused", 0)]
    public async Task AlbumSongs_AnAlbumReadInPartIsReadAgainSoon(string trouble, int first)
    {
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = [Release("deezer", "1", "Visions")] });
        var part = Release("deezer", "1", "Visions");
        part.SongCount = 3;
        part.Songs = trouble == "empty" ? [] : [Track("deezer", "1", "Oblivion"), Track("deezer", "2", "Genesis")];
        var whole = Release("deezer", "1", "Visions");
        whole.SongCount = 3;
        whole.Songs = [Track("deezer", "1", "Oblivion"), Track("deezer", "2", "Genesis"), Track("deezer", "3", "Eight")];
        var answer = trouble == "paused" ? whole : part;
        var playable = trouble != "paused";
        _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "1")).ReturnsAsync(() => answer);
        _gateway.Setup(item => item.ListPlayableSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> songs) => playable ? songs : []);

        Assert.Equal(first, (await AlbumPageAsync()).Length);
        (answer, playable) = (whole, true);
        _clock.Now += MusicCatalogMerge.AskAgainAfterPart;
        await AlbumPageAsync();
        await GatheredAsync(2, "Grimes Visions");
        Assert.Equal(2, (await AlbumPageAsync()).Length);
    }

    [Fact]
    public async Task AlbumSongs_KeptSongsGoByTheIdsTheyHaveNow()
    {
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = [Release("deezer", "1", "Visions")] });
        var album = Release("deezer", "1", "Visions");
        album.Songs = [Track("deezer", "1", "Oblivion"), Track("deezer", "2", "Genesis")];
        _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "1")).ReturnsAsync(album);
        Assert.Equal(["ext-deezer-song-2"], await AlbumPageAsync());

        // Playing the song made it a recording, and that is the id its heart is saved under.
        _gateway.Setup(item => item.UseKnownSongIdsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .Callback((ProtocolExecutionContext _, IReadOnlyList<Song> songs) => songs[0].Id = "ext-allstarr-song-recording").Returns(Task.CompletedTask);
        Assert.Equal(["ext-allstarr-song-recording"], await AlbumPageAsync());
        // The songs don't depend on it.
        _gateway.Setup(item => item.UseKnownSongIdsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ThrowsAsync(new InvalidOperationException("The database is busy."));
        Assert.Single(await AlbumPageAsync());
        VerifySearches(1, "Grimes Visions");
    }

    [Fact]
    public async Task ArtistAlbums_NothingFoundIsAskedForAgainSoon()
    {
        var saved = _catalogs.ToDictionary();
        _catalogs.Clear();
        Assert.Empty(await ArtistPageAsync());
        Assert.Empty(await ArtistPageAsync());
        VerifySearches(1);

        foreach (var (service, albums) in saved) _catalogs[service] = albums;
        _clock.Now += MusicCatalogMerge.AskAgainAfterNothing;
        Assert.Equal(["Art Angels", "Halfaxa"], await ArtistPageAsync());
    }

    [Fact]
    public async Task AlbumSongs_StayOneServicesAndLeaveOutALibrarySongCreditedDifferently()
    {
        var leading = "deezer";
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(() => new SearchResult { Albums = [Release(leading, "1", "Visions")] });
        _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), "1"))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string _) =>
            {
                var album = Release(provider, "1", "Visions");
                album.Songs = [Track(provider, "1", "Oblivion (feat. Janelle Monáe)"), Track(provider, "2", "Genesis"), Track(provider, "3", "Oblivion (Acoustic)")];
                return album;
            });

        Assert.Equal(["ext-deezer-song-2", "ext-deezer-song-3"], await AlbumPageAsync());
        leading = "qobuz";
        _clock.Now += MusicCatalogMerge.AlbumAgainAfter;
        await AlbumPageAsync();
        await GatheredAsync(2, "Grimes Visions");
        Assert.Equal(["ext-deezer-song-2", "ext-deezer-song-3"], await AlbumPageAsync());
    }

    [Fact]
    public async Task AlbumSongs_AreTheOnesTheServicesAgreeOnAndNotTheFirstServices()
    {
        ReleasesOfVisions(("deezer", ["Oblivion", "Genesis", "Older single"]), ("qobuz", ["Oblivion", "Genesis"]), ("tidal", ["Oblivion", "Genesis"]));

        Assert.Equal(["ext-qobuz-song-1"], await AlbumPageAsync());
    }

    [Fact]
    public async Task AlbumSongs_AServiceThatTakesTooLongHasItsSayOnTheNextVisit()
    {
        var late = new TaskCompletionSource<Album?>();
        ReleasesOfVisions(("deezer", ["Oblivion", "Genesis", "Older single"]), ("qobuz", ["Oblivion", "Genesis"]), ("tidal", ["Oblivion", "Genesis"]));
        foreach (var service in new[] { "qobuz", "tidal" })
            _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), service, "1"))
                .Returns(async () => { await late.Task; return Visions(service, "Oblivion", "Genesis"); });

        Assert.Equal(["ext-deezer-song-1", "ext-deezer-song-2"], await AlbumPageAsync());
        late.SetResult(null);
        await GatheredAsync(2, "Grimes Visions");
        Assert.Equal(["ext-qobuz-song-1"], await AlbumPageAsync());
    }

    [Fact]
    public async Task AlbumSongs_ASongTheServicesNoLongerAgreeOnGoesAway()
    {
        ReleasesOfVisions(("deezer", ["Oblivion", "Older single"]));
        Assert.Equal(["ext-deezer-song-1"], await AlbumPageAsync());

        ReleasesOfVisions(("deezer", ["Oblivion", "Older single"]), ("qobuz", ["Oblivion"]), ("tidal", ["Oblivion"]));
        _clock.Now += MusicCatalogMerge.AlbumAgainAfter;
        await AlbumPageAsync();
        await GatheredAsync(2, "Grimes Visions");
        Assert.Empty(await AlbumPageAsync());
    }

    [Fact]
    public async Task AlbumSongs_ACompleteAlbumIsntAskedForAgainTheSameDay()
    {
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = [Release("deezer", "1", "Visions")] });
        var single = Release("deezer", "1", "Visions");
        single.Songs = [Track("deezer", "1", "Oblivion")];
        _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "1")).ReturnsAsync(single);

        Assert.Empty(await AlbumPageAsync());
        _clock.Now += MusicCatalogMerge.AskAgainAfter;
        Assert.Empty(await AlbumPageAsync());
        VerifySearches(1, "Grimes Visions");
    }

    [Fact]
    public async Task AlbumSongs_ACompleteAlbumOpensAtOnceWhileItIsCheckedAgain()
    {
        var answer = Task.FromResult(new SearchResult { Albums = [Release("deezer", "1", "Visions")] });
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null)).Returns(() => answer);
        var album = Release("deezer", "1", "Visions");
        album.Songs = [Track("deezer", "1", "Oblivion")];
        _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "1")).ReturnsAsync(album);
        Assert.Empty(await AlbumPageAsync());

        var late = new TaskCompletionSource<SearchResult>();
        var first = answer;
        answer = late.Task;
        _clock.Now += MusicCatalogMerge.AlbumAgainAfter;
        var page = AlbumPageAsync();
        Assert.Same(page, await Task.WhenAny(page, Task.Delay(MusicCatalogMerge.AlbumAdditionsWait / 2)));
        Assert.Empty(await page);

        // A song the service added since is there on the visit after.
        album.Songs = [.. album.Songs, Track("deezer", "2", "Genesis")];
        late.SetResult(await first);
        await GatheredAsync(2, "Grimes Visions");
        Assert.Equal(["ext-deezer-song-2"], await AlbumPageAsync());
    }

    [Fact]
    public async Task AlbumSongs_AServiceThatFailsIsntAskedOnEveryVisit()
    {
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = [Release("deezer", "1", "Visions")] });
        _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "1")).ThrowsAsync(new HttpRequestException("paused"));

        Assert.Empty(await AlbumPageAsync());
        Assert.Empty(await AlbumPageAsync());
        VerifySearches(1, "Grimes Visions");
        _clock.Now += MusicCatalogMerge.AskAgainAfterNothing;
        Assert.Empty(await AlbumPageAsync());
        VerifySearches(2, "Grimes Visions");
    }

    private async Task<string[]> ArtistPageAsync(params string[] owned) =>
        (await _merge.MissingArtistAlbumsAsync(_context, "Grimes", (owned.Length == 0 ? ["Visions"] : owned)
            .Select(title => new Album { Id = "native-" + title, Title = title, Artist = "Grimes", IsLocal = true }).ToArray()))
        .Select(album => album.Title).Order(StringComparer.Ordinal).ToArray();

    private static Album Visions(string service, params string[] titles)
    {
        var album = Release(service, "1", "Visions");
        album.Songs = [.. titles.Select((title, index) => Track(service, $"{index}", title))];
        return album;
    }

    private void ReleasesOfVisions(params (string Service, string[] Titles)[] releases)
    {
        _gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = [.. releases.Select(release => Release(release.Service, "1", "Visions"))] });
        foreach (var (service, titles) in releases)
            _gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), service, "1")).ReturnsAsync(Visions(service, titles));
    }

    private async Task<string[]> AlbumPageAsync() =>
        (await _merge.MissingAlbumSongsAsync(_context, "Visions", "Grimes", ["Oblivion"])).Select(song => song.Id).ToArray();

    private void VerifySearches(int times, string query = "Grimes") => _gateway.Verify(item =>
        item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), query, 0, It.IsAny<int>(), It.IsAny<int>(), null), Times.Exactly(times));

    // The visit that starts a new round doesn't wait for it.
    private async Task GatheredAsync(int round, string query = "Grimes")
    {
        for (var tries = 0; tries < 200 && (_merge.IsGathering || _gateway.Invocations.Count(call =>
                 call.Method.Name == nameof(IProtocolProviderGateway.SearchAsync) && Equals(call.Arguments[1], query)) < round); tries++)
            await Task.Delay(25);
        VerifySearches(round, query);
    }

    private static Album Release(string service, string id, string title) => new()
    { Id = $"ext-{service}-album-{id}", Title = title, Artist = "Grimes", ExternalProvider = service, ExternalId = id };

    private static Song Track(string service, string id, string title) => new()
    { Id = $"ext-{service}-song-{id}", Title = title, Artist = "Grimes", ExternalProvider = service, ExternalId = id };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
