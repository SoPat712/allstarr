using allstarr.Core.ListeningHistory;
using allstarr.Core.Identity;
using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class MusicRadioTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Radio_RemembersCandidatesOnlyForTheLinkedListener(bool linked)
    {
        var gateway = Gateway();
        var context = MusicObservationsTests.Context(linked);
        var retained = new List<(Guid? User, string Id)>();
        gateway.Setup(item => item.RememberListedTrack(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()))
            .Callback<ProtocolExecutionContext, string>((actor, id) => retained.Add((actor.Actor?.EffectiveUserId, id)));
        using var service = new MusicMixService(gateway.Object);

        var result = await Radio(service, context, 1);

        Assert.Equal("ext-deezer-song-seed", Assert.Single(result).Song!.Id);
        if (linked) Assert.Equal((context.Actor!.EffectiveUserId, "ext-deezer-song-seed"), Assert.Single(retained));
        else Assert.Empty(retained);
    }

    // The seed's playability check resolves a stream at a download source and the other songs were checked one at a
    // time after it, so a radio from such a song ran out of time with nothing.
    [Fact]
    public async Task SongRadio_ChecksTheSeedAndTheOtherSongsSideBySideAndTheSeedStillLeads()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .ReturnsAsync([Song("one"), Song("two"), Song("three"), Song("four")]);
        var checking = 0;
        var mostAtOnce = 0;
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()))
            .Returns(async (ProtocolExecutionContext _, Song song) =>
            {
                var now = Interlocked.Increment(ref checking);
                InterlockedMax(ref mostAtOnce, now);
                await Task.Delay(TimeSpan.FromMilliseconds(song.ExternalId == "seed" ? 600 : 400));
                Interlocked.Decrement(ref checking);
                return true;
            });
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await Radio(new MusicMixService(gateway.Object), Context(), 50);

        Assert.Equal(["ext-deezer-song-seed", "ext-deezer-song-one", "ext-deezer-song-two", "ext-deezer-song-three", "ext-deezer-song-four"],
            result.Select(row => row.Song!.Id));
        Assert.True(mostAtOnce > 2, "The seed and the other songs are checked side by side");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.6), $"Radio took {watch.Elapsed}");
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.Is<Song>(song => song.ExternalId == "seed")), Times.Once);

        static void InterlockedMax(ref int target, int value)
        {
            for (var seen = Volatile.Read(ref target); value > seen; seen = Volatile.Read(ref target))
                if (Interlocked.CompareExchange(ref target, value, seen) == seen) return;
        }
    }

    [Fact]
    public async Task SongRadio_SeedFirstDropsUnplayableAndDuplicateRecordingsAcrossProviders()
    {
        var gateway = Gateway();
        var recording = Guid.NewGuid();
        var first = Song("first");
        first.CanonicalRecordingId = recording;
        first.Isrc = "USABC2600001";
        var duplicate = Song("copy", "qobuz");
        duplicate.CanonicalRecordingId = recording;
        var isrcCopy = Song("isrc-copy", "qobuz");
        isrcCopy.Isrc = "US-ABC-26-00001";
        var live = Song("live");
        live.Title = "First (Live)";
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .ReturnsAsync([Song("seed"), Song("missing"), first, duplicate, isrcCopy, live]);
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.Is<Song>(song => song.ExternalId == "missing")))
            .ReturnsAsync(false);

        var result = await Radio(new MusicMixService(gateway.Object), Context(), 500);

        Assert.Equal(["ext-deezer-song-seed", "ext-deezer-song-first", "ext-deezer-song-live"], result.Select(row => row.Song!.Id));
    }

    [Fact]
    public async Task ArtistRadio_StartsWithTheArtistsTracksThenRelatedArtists()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ReturnsAsync(new Artist { Name = "Seed artist" });
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ReturnsAsync([Song("own")]);
        gateway.Setup(item => item.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 5))
            .ReturnsAsync([new Artist { Name = "Related", ExternalProvider = "deezer", ExternalId = "related" }]);
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "related"))
            .ReturnsAsync([Song("neighbor")]);

        var result = await new MusicMixService(gateway.Object).RadioAsync(Context(), "deezer", "artist", "seed",
            "ext-deezer-artist-seed", 50, Native());

        Assert.Equal(["ext-deezer-song-own", "ext-deezer-song-neighbor"], result.Select(row => row.Song!.Id));
    }

    // Fifteen songs by one artist came one after the other, because taste ranked that artist's songs together.
    [Fact]
    public async Task SongRadio_SpreadsArtistsAfterTheSeed()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .ReturnsAsync([.. Enumerable.Range(0, 15).Select(index => By("Favourite", index)),
                .. Enumerable.Range(0, 30).Select(index => By("Artist " + index % 10, index))]);

        var mix = await Radio(new MusicMixService(gateway.Object), Context(), 50);

        var artists = mix.Select(row => row.Song!.Artist).ToArray();
        Assert.Equal("ext-deezer-song-seed", mix[0].Song!.Id);
        Assert.Equal(46, artists.Length);
        Assert.DoesNotContain(artists.Zip(artists.Skip(1)), pair => pair.First == pair.Second);
        Assert.All(artists.Take(ArtistSpread.Stretch).GroupBy(name => name), group => Assert.InRange(group.Count(), 1, ArtistSpread.StretchLimit));
    }

    // Ten of an artist's own songs filled a mix of ten.
    [Fact]
    public async Task ArtistRadio_AShortOneStillReachesRelatedArtists()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(new Artist { Name = "Own" });
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => [.. Enumerable.Range(0, 10).Select(index => By(id == "seed" ? "Own" : id, index))]);
        gateway.Setup(item => item.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 5))
            .ReturnsAsync([.. Enumerable.Range(0, 5).Select(index => new Artist { Name = "Related " + index, ExternalProvider = "deezer", ExternalId = "Related " + index })]);

        var mix = await new MusicMixService(gateway.Object).RadioAsync(Context(), "deezer", "artist", "seed", "ext-deezer-artist-seed", 10, Native());

        Assert.Equal(10, mix.Count);
        Assert.Equal("Own", mix[0].Song!.Artist);
        Assert.InRange(mix.Count(row => row.Song!.Artist == "Own"), 1, 3);
        Assert.DoesNotContain(mix.Zip(mix.Skip(1)), pair => pair.First.Song!.Artist == pair.Second.Song!.Artist);
    }

    private static Song By(string artist, int index)
    {
        var song = Song(artist + "-" + index);
        song.Artist = artist;
        return song;
    }

    // Apple Music names no similar artists, so an artist's mix there was ten of the artist's own songs.
    [Fact]
    public async Task ArtistRadio_GoesOnFromTheArtistsFirstSongWhereAServiceNamesNoSimilarArtists()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(new Artist { Name = "Artist" });
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync([Song("top"), Song("second")]);
        gateway.Setup(item => item.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 5)).ReturnsAsync([]);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "top", 50)).ReturnsAsync([Song("second"), Song("like it")]);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 3, 0, 0, null))
            .ReturnsAsync((ProtocolExecutionContext _, string name, int _, int _, int _, string? _) =>
            {
                var song = Song("suggested", "qobuz");
                song.Title = "Suggested";
                return new() { Songs = name == "Artist Suggested" ? [song] : [] };
            });
        using var service = new MusicMixService(gateway.Object, Suggestions());

        var mix = await service.RadioAsync(MusicObservationsTests.Context(), "deezer", "artist", "seed", "ext-deezer-artist-seed", 50, Native());

        Assert.Equal(["ext-deezer-song-top", "ext-deezer-song-second", "ext-deezer-song-like it", "ext-qobuz-song-suggested"],
            mix.Select(row => row.Song!.Id));
    }

    // An album's mix was the album itself in another order, with a search for its artist added.
    [Fact]
    public async Task AlbumRadio_LeadsWithAFewAlbumSongsThenSimilarOnesAndTheAlbumFillsTheRest()
    {
        var gateway = Gateway();
        var album = Enumerable.Range(1, 8).Select(index => Song($"album-{index}")).ToList();
        var order = album.Select(song => song.Id).OrderBy(id => MusicMixService.StableOrder("ext-deezer-album-seed", id), StringComparer.Ordinal).ToArray();
        // Each read lists the songs in another order; the mix doesn't follow it.
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ReturnsAsync(() => new Album { Title = "Album", Artist = "Artist", Songs = [.. album.OrderBy(_ => Guid.NewGuid())] });
        var lead = order[0].Replace("ext-deezer-song-", "", StringComparison.Ordinal);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", lead, It.IsAny<int>()))
            .ReturnsAsync([Song("similar-1"), album[0], Song("similar-2")]);

        var mix = await AlbumRadio(new MusicMixService(gateway.Object), 50);
        var small = await AlbumRadio(new MusicMixService(gateway.Object), 6);

        string[] similar = ["ext-deezer-song-similar-1", "ext-deezer-song-similar-2"];
        var ids = mix.Select(row => row.Song!.Id).ToArray();
        Assert.True(mix.Complete);
        Assert.Equal(order[..5], ids[..5]);
        Assert.Equal(similar, ids.Where(similar.Contains));
        Assert.Equal(order.Concat(similar).Order(), ids.Order());
        Assert.Equal(order[..5], small.Select(row => row.Song!.Id).Take(5));
        Assert.Equal(6, small.Count);
    }

    [Fact]
    public async Task AlbumRadio_SimilarSongsThatHangLeaveTheWholeAlbum()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var hanging = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ReturnsAsync(new Album { Artist = "Artist", Songs = [.. Enumerable.Range(1, 8).Select(index => Song($"album-{index}"))] });
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), It.IsAny<int>()))
            .Returns(hanging.Task);

        var pending = AlbumRadio(new MusicMixService(gateway.Object, timeProvider: clock), 50);
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2.5));
        clock.Advance(TimeSpan.FromSeconds(2.5));
        await Task.Delay(200);
        clock.Advance(TimeSpan.FromSeconds(2.5));
        var mix = await pending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(8, mix.Count);
        Assert.False(mix.Complete);
        hanging.SetResult([]);
    }

    // Resolving a stream for every song used up the time limit: a mix of an album came back with two songs.
    [Theory]
    [InlineData("album")]
    [InlineData("song")]
    public async Task Radio_TakesSongsSearchWouldListWithoutResolvingAStream(string from)
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ReturnsAsync(new Album { Artist = "Artist", Songs = [Song("seed")] });
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>()))
            .ReturnsAsync([Song("listed"), Song("elsewhere", "qobuz"), Song("missing", "qobuz")]);
        gateway.Setup(item => item.ListPlayableSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> songs) => songs.Where(song => song.ExternalProvider == "deezer").ToList());
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()))
            .ReturnsAsync((ProtocolExecutionContext _, Song song) => song.ExternalId == "elsewhere");

        var service = new MusicMixService(gateway.Object);
        var mix = from == "album" ? await AlbumRadio(service, 50) : await Radio(service, Context(), 50);

        Assert.Equal(["ext-deezer-song-seed", "ext-deezer-song-listed", "ext-qobuz-song-elsewhere"], mix.Select(row => row.Song!.Id));
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.Is<Song>(song => song.ExternalProvider == "deezer")), Times.Never);
    }

    // The clean and explicit versions of one song, and its copies on two albums, played one after the other.
    [Fact]
    public async Task Radio_HasASongOnceWhateverItsVersion()
    {
        var gateway = Gateway();
        Song Copy(string id, string title, string album, string artist = "Artist", int? isExplicit = 0)
        {
            var song = Song(id);
            (song.Title, song.Album, song.Artist, song.Isrc, song.ExplicitContentLyrics) = (title, album, artist, "USUG1200000" + id, isExplicit);
            return song;
        }
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50)).ReturnsAsync(
        [
            Copy("1", "Same", "Album", isExplicit: 1), Copy("2", "Same", "Album"), Copy("3", "Same", "Single", "Artist, Guest"),
            Copy("4", "Same (Live)", "Album"), Copy("5", "Same", "Album", "Somebody Else"), Copy("6", "Seed", "Single")
        ]);
        var seed = Song("seed");
        seed.Title = "Seed";
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(seed);

        var mix = await Radio(new MusicMixService(gateway.Object), Context(), 50);

        Assert.Equal(["seed", "5", "1", "4"], mix.Select(row => row.Song!.ExternalId));
    }

    [Fact]
    public async Task AlbumRadio_AnAlbumTheServiceDoesNotKnowIsEmpty()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync((Album?)null);

        Assert.Empty(await AlbumRadio(new MusicMixService(gateway.Object), 50));
    }

    [Fact]
    public async Task Radio_TimeoutReturnsQualifiedPartialListEvenWhenSourceIgnoresCancellation()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var pending = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { started.SetResult(); return pending.Task; });
        var service = new MusicMixService(gateway.Object, timeProvider: clock);

        var request = Radio(service, Context(), 50);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(5));
        var result = await request.WaitAsync(TimeSpan.FromSeconds(10));
        pending.SetResult([Song("late")]);

        Assert.Equal("ext-deezer-song-seed", Assert.Single(result).Song!.Id);
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.Is<Song>(song => song.ExternalId == "late")), Times.Never);
    }

    [Fact]
    public async Task Radio_SourceTheBudgetCutOffIsAskedAgainOnTheNextRequest()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var pending = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { if (Interlocked.Increment(ref asked) == 1) started.SetResult(); return pending.Task; });
        var service = new MusicMixService(gateway.Object, timeProvider: clock);

        var first = Radio(service, Context(), 50);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Single(await first.WaitAsync(TimeSpan.FromSeconds(10)));

        // The service answers now; the next radio asks it again rather than reusing the seed-only list for a minute.
        pending.SetResult([Song("similar")]);
        var second = await Radio(service, Context(), 50).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["ext-deezer-song-seed", "ext-deezer-song-similar"], second.Select(row => row.Song!.Id));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task Radio_CacheIsScopedExpiresAndRechecksPlayability()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var service = new MusicMixService(gateway.Object, timeProvider: clock);
        var context = Context();
        Assert.Single(await Radio(service, context, 50));
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(false);
        Assert.Empty(await Radio(service, context, 50));
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"), Times.Once);

        await Radio(service, Context("other"), 50);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Radio(service, context, 50);
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"), Times.Exactly(3));
    }

    [Fact]
    public async Task Radio_CallerCancellationPropagates()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Radio(
            new MusicMixService(Gateway().Object), Context(), 50, cancelled.Token));
    }

    [Fact]
    public async Task Radio_BudgetExceeded_YieldsSongsGatheredBeforeTimeout()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var pending = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { started.SetResult(); return pending.Task; });
        var service = new MusicMixService(gateway.Object, timeProvider: clock);
        var context = MusicObservationsTests.Context(true);
        var boundedContext = new ProtocolExecutionContext(context.Protocol, context.BackendInstanceId,
            context.VerifiedBackendPrincipalId, context.Principal, context.CorrelationId,
            clock.GetUtcNow().AddMilliseconds(2700), default);

        var request = Radio(service, boundedContext, 50);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(2700));
        var result = await request.WaitAsync(TimeSpan.FromSeconds(10));
        pending.SetResult([Song("late")]);

        Assert.Equal("ext-deezer-song-seed", Assert.Single(result).Song!.Id);
    }

    [Fact]
    public async Task Radio_TotalFailure_ReturnsEmptyMixWithoutThrowing()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed"))
            .ThrowsAsync(new HttpRequestException("network down"));
        var service = new MusicMixService(gateway.Object);

        var result = await Radio(service, Context(), 50);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Radio_ClientAbortStopsWork()
    {
        var gateway = Gateway();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { started.SetResult(); return pending.Task; });
        var service = new MusicMixService(gateway.Object);
        using var cts = new CancellationTokenSource();

        var request = Radio(service, Context(), 50, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        pending.SetResult([]);
    }

    [Fact]
    public async Task Radio_CleanOnlySkipsExplicitCandidatesBeforeQualification()
    {
        var gateway = Gateway();
        var explicitSong = Song("explicit");
        explicitSong.ExplicitContentLyrics = 1;
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .ReturnsAsync([explicitSong, Song("clean")]);
        var context = Context() with
        {
            Policy = new EffectiveProviderPolicySnapshot(
            ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
            ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { Preferences = new("CleanOnly") }
        };

        var result = await Radio(new MusicMixService(gateway.Object), context, 50);

        Assert.Equal(["ext-deezer-song-seed", "ext-deezer-song-clean"], result.Select(row => row.Song!.Id));
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), explicitSong), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Radio_NativeCopyMustBeReadableBeforeItReplacesAnUnplayableProvider(bool readable)
    {
        var gateway = Gateway();
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(false);
        var index = new Mock<ILibraryIndexService>(MockBehavior.Strict);
        index.Setup(item => item.FindKnownRecordingTracksAsync(It.IsAny<ProtocolExecutionContext>(),
                It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["ext-deezer-song-seed"] = "native" });
        var native = new Mock<INativeMusicSearch<string>>(MockBehavior.Strict);
        native.Setup(item => item.GetSongAsync("native", It.IsAny<CancellationToken>()))
            .ReturnsAsync(readable ? new NativeMusicItem<string>(MusicItemKind.Song, "native", "Seed", "Artist", "preserved") : null);
        var service = new MusicMixService(gateway.Object, musicSearch: new MusicSearchService(gateway.Object, index.Object));

        var result = await service.RadioAsync(Context(), "deezer", "song", "seed", "ext-deezer-song-seed", 1, new DelegatingNative(native.Object));

        if (readable) Assert.Equal("preserved", Assert.Single(result).Native!.Payload);
        else Assert.Empty(result);
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()), readable ? Times.Never : Times.Once);
    }

    // A song whose check never finished held back every song after it, so the radio answered with the songs before it.
    [Fact]
    public async Task Radio_QualificationTimeoutKeepsEveryPlayableRowCheckedInTime()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .ReturnsAsync([Song("first"), Song("slow"), Song("later")]);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.Is<Song>(song => song.ExternalId == "slow")))
            .Returns(pending.Task);
        var stored = Stored(gateway, "ext-deezer-song-first", "ext-deezer-song-later");
        var linked = MusicObservationsTests.Context();
        var context = new ProtocolExecutionContext(linked.Protocol, linked.BackendInstanceId, linked.VerifiedBackendPrincipalId,
            linked.Principal, linked.CorrelationId, clock.GetUtcNow().AddMinutes(1), default);

        var request = Radio(new MusicMixService(gateway.Object, timeProvider: clock), context, 50);
        await stored.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(5));
        var result = await request.WaitAsync(TimeSpan.FromSeconds(10));
        pending.SetResult(true);

        Assert.Equal(["ext-deezer-song-seed", "ext-deezer-song-first", "ext-deezer-song-later"], result.Select(row => row.Song!.Id));
    }

    // The service's own similar songs were asked first and the Last.fm, ListenBrainz or Deezer suggestions only after
    // them, so a service that didn't answer in time left a streaming song's radio with the seed alone.
    [Fact]
    public async Task SongRadio_SlowServiceStillLeavesTheSuggestionsFoundInTime()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var slow = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50)).Returns(slow.Task);
        var studio = Song("studio", "qobuz");
        studio.Title = "Suggested";
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Suggested", 3, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [studio] });
        var missing = Song("missing", "qobuz");
        missing.Title = "Missing";
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Missing", 3, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [missing] });
        var stored = Stored(gateway, studio.Id, missing.Id);
        using var handler = new SuggestionsHandler();
        using var http = new HttpClient(handler);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(nameof(LastFmSimilarTracks))).Returns(http);
        var lastFm = new LastFmSimilarTracks(clients.Object, new SuggestionAccount(), NullLogger<LastFmSimilarTracks>.Instance);
        using var service = new MusicMixService(gateway.Object, new SimilarSongSources(lastFm), timeProvider: clock);
        var linked = MusicObservationsTests.Context();
        var context = new ProtocolExecutionContext(linked.Protocol, linked.BackendInstanceId, linked.VerifiedBackendPrincipalId,
            linked.Principal, linked.CorrelationId, clock.GetUtcNow().AddSeconds(2.5), default);

        var request = Radio(service, context, 50);
        // Both suggestions were found and checked while the service's own list was still being read.
        await stored.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(request.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(2.5));
        var result = await request.WaitAsync(TimeSpan.FromSeconds(10));
        slow.SetResult([Song("late")]);

        Assert.Equal(["ext-deezer-song-seed", "ext-qobuz-song-studio", "ext-qobuz-song-missing"], result.Select(row => row.Song!.Id));
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.Is<Song>(song => song.ExternalId == "late")), Times.Never);
    }

    // Completes once every listed song has been taken; a taken song is remembered for its listener.
    private static Task Stored(Mock<IProtocolProviderGateway> gateway, params string[] ids)
    {
        var waiting = new HashSet<string>(ids, StringComparer.Ordinal);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.RememberListedTrack(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()))
            .Callback<ProtocolExecutionContext, string>((_, id) =>
            {
                lock (waiting)
                    if (waiting.Remove(id) && waiting.Count == 0) done.TrySetResult();
            });
        return done.Task;
    }

    [Fact]
    public async Task SongRadio_ResolvesOptionalSuggestionsAcrossProvidersWithoutSubstitutingLiveVersions()
    {
        var gateway = Gateway();
        var studio = Song("studio", "qobuz");
        studio.Title = "Suggested";
        var live = Song("live");
        live.Title = "Suggested (Live)";
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Suggested", 3, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [live, studio] });
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Missing", 3, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult());
        using var handler = new SuggestionsHandler();
        using var http = new HttpClient(handler);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(nameof(LastFmSimilarTracks))).Returns(http);
        var lastFm = new LastFmSimilarTracks(clients.Object, new SuggestionAccount(), NullLogger<LastFmSimilarTracks>.Instance);

        var result = await Radio(new MusicMixService(gateway.Object, new SimilarSongSources(lastFm)), MusicObservationsTests.Context(), 50);

        Assert.Equal(["ext-deezer-song-seed", "ext-qobuz-song-studio"], result.Select(row => row.Song!.Id));
        gateway.Verify(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), live), Times.Never);
        gateway.VerifyAll();
    }

    [Fact]
    public async Task SongRadio_KeepsSuggestionsFoundBeforeASlowSearchAtItsDeadline()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        var studio = Song("studio", "qobuz");
        studio.Title = "Suggested";
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Suggested", 3, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [studio] });
        var hanging = new TaskCompletionSource<allstarr.Models.Search.SearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Missing", 3, 0, 0, null))
            .Returns(hanging.Task);
        // A taken song is remembered for its listener, which shows the radio has it before its deadline is reached.
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.RememberListedTrack(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()))
            .Callback<ProtocolExecutionContext, string>((_, id) => { if (id == studio.Id) taken.TrySetResult(); });
        using var handler = new SuggestionsHandler();
        using var http = new HttpClient(handler);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(nameof(LastFmSimilarTracks))).Returns(http);
        var lastFm = new LastFmSimilarTracks(clients.Object, new SuggestionAccount(), NullLogger<LastFmSimilarTracks>.Instance);
        using var service = new MusicMixService(gateway.Object, new SimilarSongSources(lastFm), timeProvider: clock);
        var linked = MusicObservationsTests.Context();
        var context = new ProtocolExecutionContext(linked.Protocol, linked.BackendInstanceId, linked.VerifiedBackendPrincipalId,
            linked.Principal, linked.CorrelationId, clock.GetUtcNow().AddSeconds(2.5), default);

        var request = Radio(service, context, 50);
        // The first suggestion's search answered while the second still runs: at its deadline the radio keeps the
        // song already found instead of answering with fewer songs.
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(2.5));
        var result = await request.WaitAsync(TimeSpan.FromSeconds(10));
        hanging.SetResult(new());

        Assert.Equal(["ext-deezer-song-seed", "ext-qobuz-song-studio"], result.Select(row => row.Song!.Id));
    }

    // Every suggestion was looked up at every service, ten requests for one song, which put slow services on hold for
    // searches as well.
    [Fact]
    public async Task SongRadio_AsksTheOtherSourcesOnlyForWhatTheListenersFirstOneDoesNotHave()
    {
        var gateway = Gateway();
        Song Named(string title, string provider)
        {
            var song = Song(title.ToLowerInvariant(), provider);
            song.Title = title;
            return song;
        }
        gateway.Setup(item => item.GetAlbumSourcesAsync(It.IsAny<ProtocolExecutionContext>()))
            .ReturnsAsync([new("tidal", true, false), new("qobuz", true, true), new("deezer", true, true)]);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Suggested", 3, 0, 0, "qobuz"))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [Named("Suggested", "qobuz")] });
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Missing", 3, 0, 0, "qobuz"))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [Named("Something else", "qobuz")] });
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Missing", 3, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Songs = [Named("Missing", "tidal")] });

        using var service = new MusicMixService(gateway.Object, Suggestions());
        var mix = await Radio(service, MusicObservationsTests.Context(), 50);

        Assert.Equal(["ext-deezer-song-seed", "ext-qobuz-song-suggested", "ext-tidal-song-missing"], mix.Select(row => row.Song!.Id));
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Suggested", 3, 0, 0, null), Times.Never);
    }

    /// <summary>Last.fm suggesting the songs "Suggested" and "Missing" by "Artist".</summary>
    internal static SimilarSongSources Suggestions()
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(nameof(LastFmSimilarTracks))).Returns(() => new HttpClient(new SuggestionsHandler()));
        return new(new LastFmSimilarTracks(clients.Object, new SuggestionAccount(), NullLogger<LastFmSimilarTracks>.Instance));
    }

    private sealed class SuggestionAccount : IScopedRecommendationAccountAccessor
    {
        public Task<bool> HasAccountAsync(IntelligenceScope scope, string providerId, CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task<T> UseAsync<T>(IntelligenceScope scope, string providerId,
            Func<JsonElement, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            using var secret = JsonDocument.Parse("""{"apiKey":"fixture-key"}""");
            return await operation(secret.RootElement, cancellationToken);
        }
    }

    private sealed class SuggestionsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"similartracks":{"track":[{"name":"Suggested","artist":{"name":"Artist"}},{"name":"Missing","artist":{"name":"Artist"}}]}}""")
            });
    }

    // The radio says when it isn't all it could be: its time ran out, or its service failed.
    [Theory]
    [InlineData("answers", 50, true)]
    [InlineData("fails", 50, false)]
    [InlineData("hangs", 50, false)]
    [InlineData("stops", 50, false)]
    [InlineData("stops first", 50, false)]
    [InlineData("hangs", 1, false)]
    public async Task SongRadio_SaysWhetherItIsComplete(string similar, int limit, bool complete)
    {
        var cutShort = similar is "hangs" or "stops" or "stops first";
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = Gateway();
        using var asked = new SemaphoreSlim(0);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>()))
            .Returns(async (ProtocolExecutionContext context, string _, string _, int _) =>
            {
                asked.Release();
                if (similar == "fails") throw new HttpRequestException("down");
                if (similar == "hangs") await new TaskCompletionSource().Task;
                // A service that heeds the budget ends with it.
                if (similar == "stops") await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                // It can answer that it stopped before the radio's own token has ended.
                if (similar == "stops first")
                {
                    var stopped = new TaskCompletionSource();
                    using var registration = context.CancellationToken.Register(() => stopped.SetCanceled(context.CancellationToken));
                    await stopped.Task;
                }
                return [Song("one")];
            });
        using var service = new MusicMixService(gateway.Object, timeProvider: clock);
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "listener", null, "radio", clock.GetUtcNow().AddMinutes(1), default);

        var pending = Radio(service, context, limit);
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(10)));
        if (cutShort) clock.Advance(TimeSpan.FromSeconds(5));
        var radio = await pending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("ext-deezer-song-seed", radio[0].Song!.Id);
        Assert.Equal(complete, radio.Complete);
        // A cut-short radio is asked again at once; one whose service failed only after a minute.
        using var leave = new CancellationTokenSource();
        var again = Radio(service, context, limit, leave.Token);
        Assert.Equal(cutShort, await asked.WaitAsync(cutShort ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(200)));
        await leave.CancelAsync();
        await again.ContinueWith(_ => { });
        gateway.Verify(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>()),
            Times.Exactly(cutShort ? 2 : 1));
    }

    private static Task<MusicRadio<string>> Radio(MusicMixService service,
        ProtocolExecutionContext context, int limit, CancellationToken token = default) =>
        service.RadioAsync(context, "deezer", "song", "seed", "ext-deezer-song-seed", limit, Native(), token);

    private static Task<MusicRadio<string>> AlbumRadio(MusicMixService service, int limit) =>
        service.RadioAsync(Context(), "deezer", "album", "seed", "ext-deezer-album-seed", limit, Native());

    private static Mock<IProtocolProviderGateway> Gateway()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(Song("seed"));
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>())).ReturnsAsync([]);
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(item => item.RememberListedTrack(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()));
        return gateway;
    }

    private sealed class DelegatingNative(INativeMusicSearch<string> single) : INativeMusicSearch<string>
    {
        public Task<IReadOnlyList<NativeMusicItem<string>>> SearchAsync(CancellationToken token) => single.SearchAsync(token);
        public Task<NativeMusicItem<string>?> GetSongAsync(string id, CancellationToken token) => single.GetSongAsync(id, token);
    }

    private static INativeMusicSearch<string> Native() => Mock.Of<INativeMusicSearch<string>>(MockBehavior.Strict);

    private static ProtocolExecutionContext Context(string principal = "listener") => new(
        ProtocolKind.Jellyfin, "backend", principal, null, "radio-test", DateTimeOffset.UtcNow.AddMinutes(10), default);

    private static Song Song(string id, string provider = "deezer") => new()
    {
        Id = $"ext-{provider}-song-{id}",
        Title = id,
        Artist = "Artist",
        Duration = 200,
        ExplicitContentLyrics = 0,
        ExternalProvider = provider,
        ExternalId = id
    };
}
