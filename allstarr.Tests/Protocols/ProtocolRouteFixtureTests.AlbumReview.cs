using allstarr.Controllers;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Providers.MusicBrainz;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // The library album with the MusicBrainz ids of its tags.
    private static readonly string TaggedAlbum = TwinLibraryAlbum[..^1] +
        ""","ProviderIds":{"MusicBrainzAlbum":"5b11f4ce-a62d-471e-81fc-a69a8278c7da","MusicBrainzReleaseGroup":"9c1f7a52-0000-4000-8000-000000000002"}}""";

    private static async Task<Guid> AdministratorAsync(TwinClient twins)
    {
        await using var db = await twins.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var user = await db.Users.SingleAsync(item => item.BackendPrincipalId == "listener");
        user.IsAdmin = true;
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static AlbumLinksController AlbumLinksPage(IServiceProvider services, Guid user, bool administrator = true, string backend = "Jellyfin")
    {
        var page = ActivatorUtilities.CreateInstance<AlbumLinksController>(services);
        page.ControllerContext = new() { HttpContext = new DefaultHttpContext { RequestServices = services } };
        page.HttpContext.SignIn(user, administrator, backendType: backend, instance: "primary");
        return page;
    }

    // What an app shows of the album. The app's request signs the listener in as no administrator, so that is put back.
    private static async Task<string[]> AppVersionsAsync(TwinClient twins)
    {
        var versions = VersionIds(await ReadAlbumAsync(twins, "album1"));
        await AdministratorAsync(twins);
        return versions;
    }

    private static T Answer<T>(IActionResult result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result).Value);

    private static async Task<int> RunAlbumReviewAsync(TwinClient twins)
    {
        var queue = twins.Services.GetRequiredService<DurableJobQueue>();
        var job = twins.Services.GetRequiredService<LibraryAlbumReviewJob>();
        var claim = (await queue.ClaimNextAsync("album-review", [LibraryAlbumReviewJob.Type]))!;
        for (var steps = 1; ; steps++)
        {
            var result = await job.ExecuteAsync(new(claim, twins.Services), default);
            if (result.IsContinuation) continue;
            await queue.CompleteAsync(claim, result);
            Assert.Null(result.ErrorCode);
            return steps;
        }
    }

    [Fact]
    public async Task AlbumReview_AsksAboutAnAlbumItsSongsDoNotSettleAndAppsFollowTheAnswer()
    {
        var songs = TwinSongs("deezer", sameSongs: false);
        songs[0].Title = "Stored song";
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);

        var empty = Answer<AlbumReviewPage>(await page.Get());
        Assert.Equal((0, 1, 1, false), (empty.Counts.NeedsLook, empty.Counts.Unchecked, empty.Counts.All, empty.Checking));
        Assert.Empty(empty.Albums);

        await page.Review();
        Assert.True(Answer<AlbumReviewPage>(await page.Get()).Checking);
        Assert.Equal(1, await RunAlbumReviewAsync(twins));

        var asked = Answer<AlbumReviewPage>(await page.Get());
        Assert.Equal((1, 0, false), (asked.Counts.NeedsLook, asked.Counts.Unchecked, asked.Checking));
        var row = Assert.Single(asked.Albums);
        Assert.Equal(("album1", "Stored album", "Stored artist", 2020, 2, "needs-look"), (row.Id, row.Title, row.Artist, row.Year, row.SongCount, row.Status));
        var candidate = Assert.Single(row.Services);
        Assert.Equal(("deezer", "7", "candidate", 4), (candidate.ProviderId, candidate.AlbumId, candidate.State, candidate.SongCount));
        Assert.Equal("Same title and artist. Has 1 of the 2 songs here.", candidate.Reason);
        Assert.Equal("/api/admin/releases/artwork/deezer/7", candidate.ImageUrl);
        // The library's "Bonus song" isn't the live one there.
        Assert.Equal([new("Bonus song", 150_000)], candidate.OnlyHere!);
        Assert.Equal([new("Second song", 180_000), new("Bonus song (Live)", 150_000), new("Another song", 200_000)], candidate.OnlyThere!);

        var same = Answer<AlbumReviewRow>(await page.Put("album1", "deezer", "7", new() { Same = true, Scope = "household" }, default));
        Assert.Equal(("decided", "same", "household"), (same.Status, same.Services[0].State, same.Services[0].Scope));
        Assert.Equal(["album1", "ext-deezer-album-7"], await AppVersionsAsync(twins));
        // A check after the answer leaves it an answer, not something the songs say.
        await page.Review();
        await RunAlbumReviewAsync(twins);

        var undone = Answer<AlbumReviewRow>(await page.Delete("album1", "deezer", "7", "household", default));
        Assert.Equal(("needs-look", "candidate"), (undone.Status, undone.Services[0].State));
        Assert.Equal(["album1"], await AppVersionsAsync(twins));

        var apart = Answer<AlbumReviewRow>(await page.Put("album1", "deezer", "7", new() { Same = false, Scope = "you" }, default));
        Assert.Equal(("apart", "not-same", "you"), (apart.Status, apart.Services[0].State, apart.Services[0].Scope));
        Assert.Equal((1, 0), (Answer<AlbumReviewPage>(await page.Get("apart", "stored")).Counts.Apart, Answer<AlbumReviewPage>(await page.Get("all", "nothing like it")).Counts.All));
    }

    [Fact]
    public async Task AlbumReview_ALinkedAlbumIsntAskedAboutAndCanBeKeptApart()
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);

        // Opening an album no check has reached yet looks at it there and then.
        var row = Answer<AlbumReviewRow>(await page.Detail("album1", default));
        Assert.Equal(("linked", "songs", null), (row.Status, row.Services[0].State, row.Services[0].Scope));
        Assert.Equal("apart", Answer<AlbumReviewRow>(await page.Put("album1", "deezer", "7", new() { Same = false, Scope = "household" }, default)).Status);
        Assert.Equal(["album1"], await AppVersionsAsync(twins));
        Assert.Equal("linked", Answer<AlbumReviewRow>(await page.Delete("album1", "deezer", "7", "household", default)).Status);
    }

    [Fact]
    public async Task AlbumReview_ChecksOneAlbumAtATimeAndOnlyWhatIsDue()
    {
        var songs = TwinSongs("deezer");
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        using var twins = await AlbumLinksClientAsync(gateway, songs, () => true, TwinLibraryAlbum + "," + TwinLibraryAlbum.Replace("album1", "album2"));
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);
        var jobs = twins.Services.GetRequiredService<LibraryAlbumReviewJob>();

        Assert.Equal((true, false), await jobs.RequestAsync(owner, true, default));
        Assert.Equal((false, true), await jobs.RequestAsync(owner, false, default));
        Assert.Equal(2, await RunAlbumReviewAsync(twins));
        Assert.Equal((2, 0), (Answer<AlbumReviewPage>(await page.Get()).Counts.Linked, Answer<AlbumReviewPage>(await page.Get()).Counts.Unchecked));

        // Both are linked and were just checked, so neither run asks a service again.
        gateway.Invocations.Clear();
        foreach (var newOnly in new[] { true, false })
        {
            Assert.True((await jobs.RequestAsync(owner, newOnly, default)).Queued);
            Assert.Equal(1, await RunAlbumReviewAsync(twins));
        }
        gateway.Verify(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    // No service gives an album any more; the search itself fails, misses a service, or still names the album.
    private static void TakeServiceDown(Mock<IProtocolProviderGateway> gateway, string how, Album album)
    {
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new HttpRequestException("down"));
        if (how == "named")
        {
            SetSearch(gateway, album);
            return;
        }
        var search = gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>()));
        if (how == "fails") search.ThrowsAsync(new HttpRequestException("down"));
        else search.ReturnsAsync(() => new SearchResult { Incomplete = true });
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("misses")]
    [InlineData("named")]
    public async Task AlbumReview_AServiceThatIsDownTakesNothingAway(string how)
    {
        var songs = TwinSongs("deezer", sameSongs: false);
        songs[0].Title = "Stored song";
        var album = TwinAlbum("deezer", "7", songs);
        var gateway = TwinGateway([album], "deezer");
        using var twins = await AlbumLinksClientAsync(gateway, songs, () => true);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);
        await page.Review();
        await RunAlbumReviewAsync(twins);
        var asked = Assert.Single(Assert.Single(Answer<AlbumReviewPage>(await page.Get()).Albums).Services);

        TakeServiceDown(gateway, how, album);
        await page.Review();
        Assert.Equal(1, await RunAlbumReviewAsync(twins));

        var kept = Assert.Single(Answer<AlbumReviewPage>(await page.Get()).Albums);
        Assert.Equal("needs-look", kept.Status);
        Assert.Equal((asked.AlbumId, asked.Reason, "candidate"), (kept.Services[0].AlbumId, kept.Services[0].Reason, Assert.Single(kept.Services).State));
        Assert.NotNull(kept.CheckedAt);
    }

    [Fact]
    public async Task AlbumReview_AnAlbumNoServiceCouldBeAskedAboutIsStillUnchecked()
    {
        var songs = TwinSongs("deezer");
        var album = TwinAlbum("deezer", "7", songs);
        var gateway = TwinGateway([album], "deezer");
        TakeServiceDown(gateway, "fails", album);
        using var twins = await AlbumLinksClientAsync(gateway, songs, () => true, TwinLibraryAlbum + "," + TwinLibraryAlbum.Replace("album1", "album2"));
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);

        // Each is tried once; one that fails doesn't hold up the next or keep the check going.
        await page.Review(newOnly: true);
        Assert.Equal(2, await RunAlbumReviewAsync(twins));
        var failed = Answer<AlbumReviewPage>(await page.Get("all"));
        Assert.Equal((2, 0), (failed.Counts.Unchecked, failed.Counts.Linked));
        Assert.All(failed.Albums, row => Assert.Null(row.CheckedAt));

        SetSearch(gateway, album);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(album);
        // Opening one looks at it there and then; the next visit's check takes the other.
        Assert.Equal("linked", Answer<AlbumReviewRow>(await page.Detail("album1", default)).Status);
        await page.Review(newOnly: true);
        Assert.Equal(1, await RunAlbumReviewAsync(twins));
        var found = Answer<AlbumReviewPage>(await page.Get());
        Assert.Equal((0, 2), (found.Counts.Unchecked, found.Counts.Linked));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task AlbumReview_AnAdministratorsOwnAnswerIsTheOneAnAppChanges(bool? then)
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);
        Assert.Equal("apart", Answer<AlbumReviewRow>(await page.Put("album1", "deezer", "7", new() { Same = false, Scope = "you" }, default)).Status);

        var body = await AnswerAlbumAsync(twins, "ext-deezer-album-7", then);

        Assert.Empty(body["notSame"]!.AsArray());
        Assert.Equal(["ext-deezer-album-7"], LinkIds(body, "links"));
        Assert.Equal(then == null ? null : "you", body["links"]![0]!["scope"]?.GetValue<string>());
    }

    [Fact]
    public async Task AlbumReview_SaysWhyACheckStopped()
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);
        await page.Review();
        var queue = twins.Services.GetRequiredService<DurableJobQueue>();
        var claim = (await queue.ClaimNextAsync("album-review", [LibraryAlbumReviewJob.Type]))!;
        await queue.CompleteAsync(claim, DurableJobCompletion.Failure("library_index_access_denied", "The backend library is not available to this user."));

        var stopped = Answer<AlbumReviewPage>(await page.Get());
        Assert.Equal((false, "The backend library is not available to this user."), (stopped.Checking, stopped.Problem));
        // Asking again starts a new check, and the old problem is gone with it.
        await page.Review();
        Assert.Equal((true, null), (Answer<AlbumReviewPage>(await page.Get()).Checking, Answer<AlbumReviewPage>(await page.Get()).Problem));
    }

    [Theory]
    [InlineData(false, "Jellyfin", 403)]
    [InlineData(true, "Subsonic", 403)]
    public async Task AlbumReview_IsAnAdministratorsOnAJellyfinServer(bool administrator, string backend, int expected)
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => administrator);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        Assert.Equal(expected, Assert.IsType<StatusCodeResult>(await AlbumLinksPage(scope.ServiceProvider, owner, administrator, backend).Get()).StatusCode);
    }

    [Theory]
    [InlineData("nowhere", "7", "household")]
    [InlineData("deezer", "7", "everyone")]
    [InlineData("deezer", " ", "you")]
    public async Task AlbumReview_RefusesAnAnswerItCannotRead(string provider, string album, string scopeName)
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        Assert.IsType<BadRequestResult>(await AlbumLinksPage(scope.ServiceProvider, owner).Put("album1", provider, album, new() { Same = true, Scope = scopeName }, default));
    }

    [Theory]
    // The barcode of the library album's own release, however many songs the service lists.
    [InlineData("5b11f4ce-a62d-471e-81fc-a69a8278c7da", "602435 123455", 4, "linked")]
    // Another release of its group counts only with as many songs.
    [InlineData("0a1b2c3d-0000-4000-8000-000000000001", "602435123455", 4, "needs-look")]
    [InlineData("0a1b2c3d-0000-4000-8000-000000000001", "602435123455", 2, "linked")]
    [InlineData("5b11f4ce-a62d-471e-81fc-a69a8278c7da", "602435999999", 2, "needs-look")]
    [InlineData(null, null, 2, "needs-look")]
    public async Task AlbumReview_ABarcodeSettlesWhatTheSongsLeaveOpen(string? release, string? barcode, int listed, string expected)
    {
        var songs = TwinSongs("deezer", sameSongs: false)[..listed];
        var album = TwinAlbum("deezer", "7", songs);
        album.Upc = "0602435123455";
        var musicBrainz = new Mock<IMusicBrainzCatalogClient>();
        var asked = musicBrainz.Setup(item => item.SearchReleasesAsync("rgid:9c1f7a52-0000-4000-8000-000000000002", 0, It.IsAny<CancellationToken>()));
        if (release == null) asked.ThrowsAsync(new MusicBrainzLookupException(MusicBrainzService.BusyCode, "busy", true));
        else asked.ReturnsAsync(new MusicBrainzReleaseSearchResponse { Releases = [new() { Id = release, Barcode = barcode }] });
        using var twins = await AlbumLinksClientAsync(TwinGateway([album], "deezer"), songs, () => true, TaggedAlbum, services =>
        {
            services.RemoveAll<IMusicBrainzCatalogClient>();
            services.AddSingleton(musicBrainz.Object);
        }, $"{Numbered(FirstSong, 1)},{Numbered(BonusSong, 2)}");
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);
        static string Numbered(string song, int track) => song.Replace("\"RunTimeTicks\"", $"\"IndexNumber\":{track},\"RunTimeTicks\"");

        // An album page never asks MusicBrainz.
        Assert.Equal(["album1"], await AppVersionsAsync(twins));
        Assert.Equal("needs-look", Answer<AlbumReviewRow>(await page.Detail("album1", default)).Status);
        musicBrainz.Verify(item => item.SearchReleasesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        await page.Review();
        await RunAlbumReviewAsync(twins);
        Assert.Equal(expected, Answer<AlbumReviewRow>(await page.Detail("album1", default)).Status);
        // Apps go by it from both sides.
        var same = expected == "linked";
        Assert.Equal(same ? ["album1", "ext-deezer-album-7"] : ["album1"], await AppVersionsAsync(twins));
        Assert.Equal(same, (await ReadAlbumAsync(twins, "ext-deezer-album-7")).ContainsKey("libraryAlbum"));
        // The first songs are one song under two titles, so the album doesn't lack it. The second ones differ in length too.
        if (same) Assert.Equal(songs.Length - 1, (await ReadAlbumAsync(twins, "album1"))["missingSongs"]!.AsArray().Count);
        musicBrainz.Verify(item => item.SearchReleasesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AlbumReview_AnAnswerSurvivesARenamedFolder()
    {
        var songs = TwinSongs("deezer", sameSongs: false);
        // The media server names both: the album under its old id, and as it is after the move.
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true,
            TaggedAlbum + "," + TaggedAlbum.Replace("album1", "album2"));
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        var page = AlbumLinksPage(scope.ServiceProvider, owner);
        await page.Put("album1", "deezer", "7", new() { Same = true, Scope = "household" }, default);

        var renamed = Answer<AlbumReviewRow>(await page.Detail("album2", default));
        Assert.Equal(("decided", "same", "household"), (renamed.Status, renamed.Services[0].State, renamed.Services[0].Scope));
        Assert.Equal(["album2", "ext-deezer-album-7"], VersionIds(await ReadAlbumAsync(twins, "album2")));
    }

    [Fact]
    public async Task AlbumReview_SuggestsASongUnderAnotherTitleByItsPlaceOnALinkedAlbum()
    {
        Song[] songs = [TwinSong("deezer", "t1", "Stored song", 200, 1, 1, 1), TwinSong("deezer", "t2", "Second song", 180, 1, 2, 2), TwinSong("deezer", "t3", "Night Drive", 200, 1, 3, 3)];
        var own = string.Join(",", new[] { ("Stored song", 200), ("Second song", 180), ("Yakou", 203) }.Select((song, index) =>
            $$"""{"Id":"own{{index + 1}}","Type":"Audio","Name":"{{song.Item1}}","ArtistItems":[{"Name":"Stored artist","Id":"artist1"}],"RunTimeTicks":{{song.Item2}}0000000,"IndexNumber":{{index + 1}}}"""));
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => true, librarySongs: own);
        var owner = await AdministratorAsync(twins);
        await using var scope = twins.Services.CreateAsyncScope();
        await using var db = await twins.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var copy = Guid.CreateVersion7();
        db.LibraryTracks.Add(new()
        {
            Id = copy,
            OwnerUserId = owner,
            Protocol = "jellyfin",
            BackendInstanceId = "primary",
            BackendLibraryId = "music",
            BackendItemId = "own3",
            FilePath = "/music/own3.flac",
            Title = "Yakou",
            Artist = "Stored artist",
            DurationMilliseconds = 203_000,
            ProviderIdsJson = "{}"
        });
        await db.SaveChangesAsync();
        // A playlist has the song, and the matcher found nothing in the library for it.
        var song = await db.ExternalMetadataSnapshots.SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash("t3"));
        await db.ManualTrackOverrides.ExecuteDeleteAsync();
        await db.TrackMatches.Where(item => item.ExternalSnapshotId == song.Id).ExecuteUpdateAsync(item => item
            .SetProperty(match => match.State, TrackMatchState.Unresolved).SetProperty(match => match.SourceSnapshotVersion, 1).SetProperty(match => match.PolicyVersion, "default"));

        await AlbumLinksPage(scope.ServiceProvider, owner).Review();
        await RunAlbumReviewAsync(twins);

        var latest = await db.TrackMatches.AsNoTracking().Where(item => item.ExternalSnapshotId == song.Id).OrderByDescending(item => item.DecisionVersion).FirstAsync();
        Assert.Equal((TrackMatchState.Suggested, null), (latest.State, latest.LibraryTrackId));
        Assert.Equal(copy, TrackMatchOverridePolicy.TopCandidateLibraryTrackId(latest.CandidateResultsJson));
    }

    [Theory]
    // Three songs named after a twelve-song album are its single; after a four-song one they could be the album.
    [InlineData(12, 0)]
    [InlineData(4, 1)]
    public async Task AlbumReview_DoesntAskAboutASingleNamedAfterTheAlbum(int librarySongs, int asked)
    {
        Song[] single = [TwinSong("deezer", "t1", "Stored album", 200, 1, 1, 1), TwinSong("deezer", "t2", "Stored album (Remix)", 180, 1, 2, 2), TwinSong("deezer", "t3", "Stored album (Live)", 180, 1, 3, 3)];
        var own = string.Join(",", Enumerable.Range(1, librarySongs).Select(number =>
            $$"""{"Id":"own{{number}}","Type":"Audio","Name":"Own song number {{number}}","ArtistItems":[{"Name":"Stored artist","Id":"artist1"}],"RunTimeTicks":2010000000}"""));
        using var twins = await TwinClientAsync(TwinGateway([TwinAlbum("deezer", "7", single)], "deezer"), single, librarySongs: own);
        Assert.Equal(asked, CouldBeIds(await ReadAlbumAsync(twins, "album1")).Length);
    }
}
