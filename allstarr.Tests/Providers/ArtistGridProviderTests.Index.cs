using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.ArtistGrid;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit.Abstractions;

namespace allstarr.Tests.Providers;

public sealed partial class ArtistGridProviderTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "allstarr-artistgrid", Guid.NewGuid().ToString("N"));

    private string IndexFolder => Path.Combine(_data, "cache", "artistgrid");

    public void Dispose()
    {
        if (Directory.Exists(_data)) Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public async Task IndexBuild_StoresEveryListPolitelyAndSurvivesOneThatFails()
    {
        var site = new Site(("Mira Vane", "mira"), ("Broken Act", "broken"), ("Otto Lark", "otto"));
        site.Songs["mira"] = ["Glass Harbor"];
        site.Songs["otto"] = ["Paper Moons", "Night Ferry"];
        site.Answers["broken"] = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var store = Store();

        var build = await BuildAsync(site, store);

        Assert.Equal(DurableJobCompletionKind.Succeeded, build.Completion.Kind);
        var index = (await Store().GetIndexAsync())!;
        Assert.Equal((2, 3, 1, false), (index.Lists, index.Songs, index.UnreadLists, index.SizeLimitReached));
        Assert.Equal(3, site.Requests.Count(path => path == "/sh/broken/"));
        // A pause before every request but the first: one second, and longer after a failure.
        Assert.Equal(site.Requests.Count - 1, build.Waits.Count);
        Assert.All(build.Waits, wait => Assert.True(wait >= TimeSpan.FromSeconds(1)));
        Assert.Contains(TimeSpan.FromSeconds(4), build.Waits);
        Assert.Equal((3, 3), (build.Progress[^1].Completed, build.Progress[^1].Total));
        Assert.Equal("Stored 2 of 3 ArtistGrid lists. 1 could not be read.", build.Progress[^1].Message);
        Assert.Empty(Partials());
    }

    [Fact]
    public async Task IndexBuild_GivesUpAfterSeveralFailuresAndGoesOnFromThereNextTime()
    {
        var artists = Enumerable.Range(0, 8).Select(number => ($"Act {number}", $"act-{number}")).ToArray();
        var site = new Site(artists);
        foreach (var (_, tracker) in artists.Skip(2))
            site.Answers[tracker] = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var store = Store();

        var failed = await BuildAsync(site, store);

        Assert.Equal(DurableJobCompletionKind.Failed, failed.Completion.Kind);
        Assert.Equal(ArtistGridIndexJobHandler.UnavailableCode, failed.Completion.ErrorCode);
        Assert.Equal(1 + 2 + ArtistGridIndexJobHandler.FailuresInARow, site.Requests.Count);
        Assert.Contains(TimeSpan.FromSeconds(30), failed.Waits);
        // What was stored stays for the next build, but searches don't use half an index.
        Assert.Null(await store.GetIndexAsync());
        Assert.Equal(2, store.Measure().Lists);

        site.Answers.Clear();
        site.Requests.Clear();
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await BuildAsync(site, store)).Completion.Kind);
        Assert.DoesNotContain("/sh/act-0/", site.Requests);
        Assert.DoesNotContain("/sh/act-1/", site.Requests);
        Assert.Equal(6, site.Requests.Count(path => path.StartsWith("/sh/", StringComparison.Ordinal)));
        Assert.Equal(8, (await store.GetIndexAsync())!.Lists);
    }

    [Fact]
    public async Task IndexBuild_SkipsStoredListsUnlessItIsARefreshThatHasNotReachedThem()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        var store = Store();
        await BuildAsync(site, store);

        site.Requests.Clear();
        await BuildAsync(site, store);
        Assert.DoesNotContain(site.Requests, path => path.StartsWith("/sh/", StringComparison.Ordinal));

        // A refresh asks for every list again, and only for changes to the ones it has.
        site.Songs["mira"] = ["Glass Harbor", "Copper Rain"];
        var refresh = Guid.CreateVersion7();
        await BuildAsync(site, store, refresh: true, job: refresh);
        Assert.Equal(["/sh/mira/", "/sh/otto/"], site.Requests.Where(path => path.StartsWith("/sh/", StringComparison.Ordinal)));
        Assert.Equal(1, site.NotModified);
        Assert.Equal(3, (await store.GetIndexAsync())!.Songs);

        // The same refresh, run again after a restart, has nothing left to ask for.
        site.Requests.Clear();
        await BuildAsync(site, store, refresh: true, job: refresh);
        Assert.DoesNotContain(site.Requests, path => path.StartsWith("/sh/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IndexBuild_LeavesOutListsThatNoLongerExistWithoutCountingThemAsFailures()
    {
        var gone = Enumerable.Range(0, 7).Select(number => ($"Gone {number}", $"gone-{number}")).ToArray();
        var site = new Site([("Mira Vane", "mira"), .. gone, ("Otto Lark", "otto"), .. Enumerable.Range(0, 8).Select(number => ($"Act {number}", $"act-{number}"))]);
        var store = Store();
        await BuildAsync(site, store);
        Assert.Equal(17, (await store.GetIndexAsync())!.Lists);

        // Seven lists in a row are taken down (422) or deleted (404): more than the failures a build gives up after.
        foreach (var (_, tracker) in gone)
            site.Answers[tracker] = _ => new HttpResponseMessage(tracker.EndsWith('3') ? HttpStatusCode.NotFound : HttpStatusCode.UnprocessableEntity);
        site.Requests.Clear();
        var build = await BuildAsync(site, store, refresh: true);

        Assert.Equal(DurableJobCompletionKind.Succeeded, build.Completion.Kind);
        var index = (await Store().GetIndexAsync())!;
        Assert.Equal((10, 0), (index.Lists, index.UnreadLists));
        Assert.Equal("Stored 10 of 10 ArtistGrid lists.", build.Progress[^1].Message);
        // Each is asked for once, at the usual pace, and what was stored of it is removed.
        Assert.Equal(17, site.Requests.Count(path => path.StartsWith("/sh/", StringComparison.Ordinal)));
        Assert.All(build.Waits, wait => Assert.Equal(TimeSpan.FromSeconds(1), wait));
        Assert.Equal(11, Directory.GetFiles(IndexFolder).Length);
    }

    [Fact]
    public async Task IndexBuild_KeepsTheEarlierCopyWhenMostListsAreSaidToBeGone()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"), ("Act One", "act-1"));
        var store = Store();
        await BuildAsync(site, store);
        foreach (var tracker in new[] { "mira", "otto" })
            site.Answers[tracker] = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        var build = await BuildAsync(site, store, refresh: true);

        Assert.Equal(DurableJobCompletionKind.Failed, build.Completion.Kind);
        Assert.Equal(ArtistGridIndexJobHandler.UnavailableCode, build.Completion.ErrorCode);
        Assert.Equal(3, (await Store().GetIndexAsync())!.Lists);
    }

    [Fact]
    public async Task IndexBuild_StopsStoringAtItsSizeLimitAndStillServesWhatFits()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        await BuildAsync(site, Store());
        var one = Directory.GetFiles(IndexFolder).Where(file => !file.Contains("index", StringComparison.Ordinal)).Max(file => new FileInfo(file).Length);
        Directory.Delete(IndexFolder, recursive: true);
        // A list is a few bytes longer or shorter each time, as its build's id compresses; two never fit in this.
        var store = new ArtistGridStoredLists(new StorageOptions { DataDirectory = _data }) { MaximumBytes = one * 3 / 2 };

        var build = await BuildAsync(site, store);

        Assert.Equal(DurableJobCompletionKind.Succeeded, build.Completion.Kind);
        var index = (await store.GetIndexAsync())!;
        Assert.Equal((1, true), (index.Lists, index.SizeLimitReached));
        Assert.Empty(Partials());
    }

    [Fact]
    public async Task IndexBuild_CancelledPartWayLeavesNoPartialFile()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        using var cancellation = new CancellationTokenSource();
        site.Answers["otto"] = _ =>
        {
            cancellation.Cancel();
            return Response(site.Payload("otto"), null, "application/json");
        };
        var store = Store();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BuildAsync(site, store, token: cancellation.Token));

        Assert.Single(Directory.GetFiles(IndexFolder));
        Assert.Empty(Partials());
        Assert.Null(await store.GetIndexAsync());

        // The same while a list is being written.
        var list = ArtistGridStoredList.From(Guid.NewGuid(), new("Otto Lark", "otto", null, null),
            new("otto", "g-1", "Otto Lark", [], null, 0));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveListAsync(list, cancellation.Token));
        Assert.Single(Directory.GetFiles(IndexFolder));
    }

    [Fact]
    public async Task Search_ReadsAListAsLongAsTheLongestRealOne()
    {
        var site = new Site(("Mira Vane", "mira"));
        site.Songs["mira"] = Enumerable.Range(0, 12_000).Select(number => $"Demo {number}").ToArray();
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client));

        var page = (await metadata.SearchTracksAsync(Context(), new("Mira Vane Demo 11999", new(20)))).RequireValue();

        Assert.Equal("Demo 11999", Assert.Single(page.Items).Title);
    }

    [Fact]
    public async Task TitleSearch_IsAnsweredFromTheStoredCopyWithoutTheNetwork()
    {
        var site = new Site([("Mira Vane", "mira"), ("Otto Lark", "otto"), .. Enumerable.Range(0, 20).Select(number => ($"Act {number:D2}", $"act-{number}"))]);
        site.Songs["otto"] = ["Glass Harbor Reprise"];
        site.Songs["mira"] = ["Glass Harbor", "Copper Rain"];
        await BuildAsync(site, Store());
        site.Requests.Clear();
        using var client = site.Client();
        // A new process: nothing of the build is left in memory.
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));

        var page = (await metadata.SearchTracksAsync(Context(), new("glass harbor", new(20)))).RequireValue();

        Assert.Equal(["Mira Vane", "Otto Lark"], page.Items.Select(track => track.Artists[0].Name));
        Assert.Equal(["Glass Harbor", "Glass Harbor Reprise"], page.Items.Select(track => track.Title));
        Assert.All(page.Items, track => Assert.Null(track.SnapshotVersion));
        Assert.Empty(site.Requests);

        // The stored song is the one a search by its artist finds, down to its id.
        var named = (await metadata.SearchTracksAsync(Context(), new("Mira Vane Glass Harbor", new(20)))).RequireValue();
        Assert.Equal(page.Items[0].Id, Assert.Single(named.Items).Id);
        Assert.Equal(["/artists.csv", "/sh/mira/"], site.Requests);
    }

    /// <summary>The artists are in the opposite order of how well their song fits, since songs that fit alike go by name.</summary>
    [Fact]
    public async Task TitleSearch_PutsTheSongWithThatTitleFirst()
    {
        var site = new Site(("Anna Reed", "anna"), ("Bo Lind", "bo"), ("Cara Moss", "cara"), ("Dana Voss", "dana"), ("Edda Holt", "edda"));
        site.Songs["anna"] = ["Low Tide\n(You Never Row The Boat For Me)"];
        site.Songs["bo"] = ["Please Row For Me Again"];
        site.Songs["cara"] = ["Harbor Song\n(Row For Me)"];
        site.Songs["dana"] = ["✨ Row For Me [V2] [OG File]"];
        site.Songs["edda"] = ["Edda Holt - Row For Me [V1]"];
        await BuildAsync(site, Store());
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));

        var found = (await metadata.SearchTracksAsync(Context(), new("row for me", new(20)))).RequireValue().Items;

        // "Low Tide" has the words somewhere in another title, so nobody could see why it was found.
        Assert.Equal(["Row For Me [V2] [OG File]", "Edda Holt - Row For Me [V1]", "Harbor Song", "Please Row For Me Again"],
            found.Select(track => track.Title));
    }

    /// <summary>What was typed may be out of order or miss a word, and a title half remembered is better than nothing.</summary>
    [Theory]
    [InlineData("me row for", "Row For Me", "Row And Go For Me")]
    [InlineData("row me", "Row For Me")]
    [InlineData("row row row for", "Row And Go For Me", "Row For Me")]
    [InlineData("go me", "Row And Go For Me")]
    [InlineData("row boat", "You Never Row Out In The Boat")]
    [InlineData("never boat", "You Never Row Out In The Boat")]
    public async Task TitleSearch_LeavesOutScatteredWordsOnlyWhenASongHasThemTogether(string query, params string[] titles)
    {
        var site = new Site(("Anna Reed", "anna"), ("Bo Lind", "bo"));
        site.Songs["anna"] = ["You Never Row Out In The Boat", "Row Until It Is All Over For Me"];
        site.Songs["bo"] = ["Row For Me", "Row And Go For Me"];
        await BuildAsync(site, Store());
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));

        var found = (await metadata.SearchTracksAsync(Context(), new(query, new(20)))).RequireValue().Items;

        Assert.Equal(titles, found.Select(track => track.Title));
    }

    /// <summary>What an app gets, and what the client API gives: the services' answers are put in order once more there.</summary>
    [Fact]
    public async Task WholeSearch_KeepsTheSongWithThatTitleFirst()
    {
        var site = new Site(("Anna Reed", "anna"), ("Bo Lind", "bo"), ("Cara Moss", "cara"), ("Dana Voss", "dana"));
        site.Songs["anna"] = ["✨ Low Tide\n(You Never Row The Boat For Me)"];
        site.Songs["bo"] = ["Row Until It's Over For Me"];
        site.Songs["cara"] = ["Harbor Song [V1]\n(Row For Me)"];
        site.Songs["dana"] = ["Row For Me [V1]", "Row For Me [V2] [OG File]"];
        await BuildAsync(site, Store());
        using var client = site.Client();
        var catalog = new ArtistGridCatalog(client, stored: Store());
        var registry = new ProviderRegistry([ArtistGridProviderRegistration.CreateRegistration(
            new ArtistGridMetadataCapabilityAdapter(catalog), new ArtistGridStreamingCapabilityAdapter(catalog, client))]);
        var user = Guid.CreateVersion7();
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(new EffectiveProviderPolicySnapshot(
            ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty, ImmutableHashSet<string>.Empty, "High", 0.07)
        { ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("artistgrid", ProviderUseMode.ManualOnly) });
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
            .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy, false));
        var gateway = new ProtocolProviderGateway(new ProviderRouter(registry, Mock.Of<IProviderRouteAccountResolver>(), health.Object,
                Mock.Of<IProviderRouteSidecarSource>(), Mock.Of<ITrackIdentityService>(), effectivePolicies: policies.Object),
            registry, Mock.Of<IHttpClientFactory>(), effectivePolicies: policies.Object, audioVerifier: FixtureAudioVerifier.Instance);
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", "listener",
            new AllstarrPrincipal(user, "jellyfin", "fixture", "listener", "Listener", false), "search", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var native = new Mock<INativeMusicSearch<string>>();
        native.Setup(item => item.SearchAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var app = await gateway.SearchAsync(context, "row for me", 20, 0, 0);
        var api = await new MusicSearchService(gateway).SearchAsync(context,
            new("row for me", new(20), new(0), new(0), new(0)), native.Object);

        string[] expected = ["Row For Me [V1]", "Row For Me [V2] [OG File]", "Harbor Song [V1]"];
        Assert.Equal(expected, app.Songs.Select(song => song.Title));
        Assert.Equal(expected, api.Songs.Select(row => row.Song!.Title));
    }

    [Theory]
    [InlineData("✨ Glass Harbor", "Glass Harbor")]
    [InlineData("🗑️ Glass Harbor [Remix]", "Glass Harbor [Remix]")]
    [InlineData("🏆🥇Glass Harbor", "Glass Harbor")]
    [InlineData("\uFE0F Glass Harbor", "Glass Harbor")]
    [InlineData("🗑️🤖 Glass Harbor", "🤖 Glass Harbor")]
    [InlineData("¥$ - Glass Harbor", "¥$ - Glass Harbor")]
    [InlineData("✨", "✨")]
    public void RatingMarks_AreNoPartOfATitle(string listed, string title)
    {
        Assert.Equal(title, ArtistGridCatalog.WithoutRatingMarks(listed));

        // A list stored before the marks were taken off reads the same.
        var track = new ArtistGridRawTrack(listed, [], ArtistGridCatalog.ParseSources(["https://pillows.su/f/song"]), null, null, null, null);
        var stored = ArtistGridStoredList.From(Guid.NewGuid(), new ArtistGridArtist("Mira Vane", "mira", null, null),
            new ArtistGridTracker("mira", "g-1", "Mira Vane", [track], null, 0));
        Assert.Equal(title, Assert.Single(stored.ToTracker().Tracks).Title);
    }

    [Fact]
    public async Task TitleSearch_ThatFindsNothingStoredNeverFetchesUnrelatedLists()
    {
        var site = new Site(("Mira Vane", "mira"));
        await BuildAsync(site, Store());
        site.Artists = [("Mira Vane", "mira"), ("Newcomer", "newcomer")];
        site.Songs["newcomer"] = ["First Light"];
        site.Requests.Clear();
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));

        Assert.Empty((await metadata.SearchTracksAsync(Context(), new("no such song", new(20)))).RequireValue().Items);
        Assert.Equal(["/artists.csv"], site.Requests);

        // An artist added since the index was built is still found by name.
        Assert.Equal("First Light", Assert.Single((await metadata.SearchTracksAsync(Context(), new("newcomer first light", new(20)))).RequireValue().Items).Title);
    }

    [Fact]
    public async Task TitleSearch_FindsASongByPartOfItsArtistsName()
    {
        var site = new Site(("Mira Vane", "mira"), ("The Otto Larks", "otto"), ("Harbor", "harbor"));
        site.Songs["mira"] = ["Glass Harbor", "Paper Moons"];
        site.Songs["otto"] = ["Glass Harbor", "Mira"];
        site.Songs["harbor"] = ["Copper Rain"];
        await BuildAsync(site, Store());
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));
        async Task<(string Title, string Artist)[]> Find(string query) =>
            (await metadata.SearchTracksAsync(Context(), new(query, new(20)))).RequireValue().Items
                .Select(track => (track.Title, track.Artists[0].Name)).ToArray();

        site.Requests.Clear();
        Assert.Equal([("Paper Moons", "Mira Vane")], await Find("paper moons mira"));
        Assert.Equal([("Paper Moons", "Mira Vane")], await Find("vane paper moons"));
        Assert.Empty(site.Requests);
        // "Harbor" is an artist too, but has no such song.
        Assert.Equal([("Glass Harbor", "Mira Vane")], await Find("glass harbor mira"));
        // A title as a whole comes before a part of a name, and "the" is none.
        Assert.Equal([("Mira", "The Otto Larks")], await Find("mira"));
        Assert.Empty(await Find("paper moons otto"));
        Assert.Empty(await Find("the paper moons"));
        Assert.Empty(await Find("the mira"));
    }

    [Fact]
    public async Task TitleSearch_FindsASongWhoseTitleHoldsAnotherArtistsName()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        site.Songs["mira"] = ["Otto Lark Lullaby", "Copper Rain"];
        site.Songs["otto"] = ["Paper Moons"];
        await BuildAsync(site, Store());
        site.Requests.Clear();
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));

        var found = Assert.Single((await metadata.SearchTracksAsync(Context(), new("otto lark lullaby", new(20)))).RequireValue().Items);

        Assert.Equal(("Otto Lark Lullaby", "Mira Vane"), (found.Title, found.Artists[0].Name));
        // The named artist's own list was asked first, and nothing else was fetched.
        Assert.Equal(["/artists.csv", "/sh/otto/"], site.Requests);
        // A song the named artist does have is still the only answer.
        Assert.Equal("Paper Moons", Assert.Single((await metadata.SearchTracksAsync(Context(), new("otto lark paper moons", new(20)))).RequireValue().Items).Title);
    }

    [Fact]
    public async Task StoredAlbum_OpensWhileTheListCannotBeFetched()
    {
        var site = new Site(("Mira Vane", "mira"));
        site.Songs["mira"] = ["Glass Harbor", "Copper Rain"];
        await BuildAsync(site, Store());
        using var client = site.Client();
        var found = Assert.Single((await new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()))
            .SearchTracksAsync(Context(), new("glass harbor", new(20)))).RequireValue().Items);
        var online = (await Metadata(client).GetAlbumAsync(Context(), new(found.AlbumId!))).RequireValue();

        site.Answers["mira"] = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        var album = (await new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()))
            .GetAlbumAsync(Context(), new(found.AlbumId!))).RequireValue();

        Assert.Equal(("Demos", "Mira Vane", 2), (album.Title, album.Artists[0].Name, album.Tracks.Count));
        Assert.Equal(online.Tracks.Select(track => track.Id), album.Tracks.Select(track => track.Id));
        Assert.Equal(ProviderErrorKind.TransientFailure, (await Metadata(client).GetAlbumAsync(Context(), new(found.AlbumId!))).Error!.Kind);
    }

    [Fact]
    public async Task TitleSearch_WithoutAnIndexKeepsAskingForTheDiscoveryLists()
    {
        var site = new Site([.. Enumerable.Range(0, 12).Select(number => ($"Act {number:D2}", $"act-{number}"))]);
        using var client = site.Client();
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()));

        Assert.NotEmpty((await metadata.SearchTracksAsync(Context(), new("song", new(20)))).RequireValue().Items);

        Assert.Equal(9, site.Requests.Count);
        // Searching never starts or stores anything by itself.
        Assert.False(Directory.Exists(IndexFolder));
    }

    [Fact]
    public async Task StoredResult_PlaysWithAColdCacheAndWhileTheListCannotBeFetched()
    {
        var site = new Site(("Mira Vane", "mira"));
        site.Songs["mira"] = ["Glass Harbor"];
        await BuildAsync(site, Store());
        using var client = site.Client();
        var found = Assert.Single((await new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()))
            .SearchTracksAsync(Context(), new("glass harbor", new(20)))).RequireValue().Items);

        site.Requests.Clear();
        var online = new ArtistGridStreamingCapabilityAdapter(new ArtistGridCatalog(client, stored: Store()), client);
        var expected = (await online.GetStreamLeaseAsync(Context(), new(found.Id))).RequireValue();
        Assert.Equal(["/sh/mira/gid/g-1"], site.Requests);

        site.Answers["mira"] = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        var catalog = new ArtistGridCatalog(client, stored: Store());
        var lease = (await new ArtistGridStreamingCapabilityAdapter(catalog, client).GetStreamLeaseAsync(Context(), new(found.Id))).RequireValue();
        Assert.Equal(expected.ProtectedSourceUri, lease.ProtectedSourceUri);
        var track = (await new ArtistGridMetadataCapabilityAdapter(catalog).GetTrackAsync(Context(), new(found.Id))).RequireValue();
        Assert.Equal(("Glass Harbor", "Mira Vane"), (track.Title, track.Artists[0].Name));

        // Without the stored copy the failure is passed on as before.
        var bare = new ArtistGridStreamingCapabilityAdapter(new ArtistGridCatalog(client), client);
        Assert.Equal(ProviderErrorKind.TransientFailure, (await bare.GetStreamLeaseAsync(Context(), new(found.Id))).Error!.Kind);
    }

    [Fact]
    public async Task StoredList_KeepsEverythingASearchShows()
    {
        using var client = CommunicateClient();
        var context = Context();
        var expected = (await Metadata(client).SearchTracksAsync(context, new("Ariana Grande Communicate", new(50)))).RequireValue().Items;
        var store = Store();
        var handler = new ArtistGridIndexJobHandler(new ArtistGridCatalog(client), store) { Wait = (_, _) => Task.CompletedTask };
        await handler.ExecuteAsync(new(Claim(false, Guid.NewGuid()), null!), default);

        var stored = (await new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: store))
            .SearchTracksAsync(context, new("Communicate", new(50)))).RequireValue().Items;

        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(stored));
    }

    [Fact]
    public async Task IndexDelete_RemovesOnlyItsOwnFiles()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        var store = Store();
        await BuildAsync(site, store);
        var neighbour = Path.Combine(_data, "cache", "media", "cover.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(neighbour)!);
        await File.WriteAllTextAsync(neighbour, "cover");
        var foreign = Path.Combine(IndexFolder, "notes.txt");
        await File.WriteAllTextAsync(foreign, "somebody else's");

        await store.DeleteAsync(default);

        Assert.Null(await store.GetIndexAsync());
        Assert.Equal([foreign], Directory.GetFileSystemEntries(IndexFolder));
        Assert.True(File.Exists(neighbour));

        File.Delete(foreign);
        await BuildAsync(site, store);
        await store.DeleteAsync(default);
        Assert.False(Directory.Exists(IndexFolder));
        Assert.True(File.Exists(neighbour));
    }

    [Fact]
    public async Task IndexFolder_ThatIsALinkIsLeftAlone()
    {
        var elsewhere = Path.Combine(_data, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.GetDirectoryName(IndexFolder)!);
        var other = Path.Combine(elsewhere, "index.json.gz");
        await File.WriteAllTextAsync(other, "not ours");
        Directory.CreateSymbolicLink(IndexFolder, elsewhere);
        var site = new Site(("Mira Vane", "mira"));

        var build = await BuildAsync(site, Store());

        Assert.Equal((DurableJobCompletionKind.Failed, ArtistGridIndexJobHandler.FolderCode), (build.Completion.Kind, build.Completion.ErrorCode));
        Assert.Empty(site.Requests);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store().DeleteAsync(default));
        Assert.Equal("not ours", await File.ReadAllTextAsync(other));
    }

    [Fact]
    public void TitleIndex_OrdersWholeTitlesFirstThenSongCountThenBestThenName()
    {
        ArtistGridArtist Artist(string name, string? best = null) => new(name, name.ToLowerInvariant(), null, best);
        ArtistGridListTitles Titles(string tracker, params string[] titles) => ArtistGridTitleIndex.Pack(tracker,
            titles.Select(title => new ArtistGridRawTrack(title.Split('|')[0], [], [], null, null, null, null)
            { AlternateTitles = title.Split('|')[1..] }).ToArray());
        var index = new ArtistGridTitleIndex(new(ArtistGridStoredLists.Version, DateTimeOffset.UnixEpoch, 0, false,
            [Artist("Two"), Artist("Best", "true"), Artist("Abe"), Artist("Alias"), Artist("Near"), Artist("Split")],
            [
                Titles("two", "Good Ones [V1]", "Good Ones [V2]"),
                Titles("best", "The Good Ones"),
                Titles("abe", "Ones So Good"),
                Titles("alias", "Working Title|Góod Ones"),
                Titles("near", "Goodones", "Good One"),
                Titles("split", "Good Day", "Other Ones")
            ]));

        Assert.Equal(["Alias", "Two", "Best", "Abe"], index.Find(["good", "ones"], 10).Select(artist => artist.Name));
        Assert.Equal(["Alias", "Two"], index.Find(["good", "ones"], 2).Select(artist => artist.Name));
        Assert.Empty(index.Find(["ones", "absent"], 10));
    }

    [Fact]
    public async Task TitleIndex_SearchesEveryListWithinTensOfMilliseconds()
    {
        const int Lists = 606;
        const int SongsPerList = 500;
        string[] words = ["amber", "river", "ghost", "paper", "neon", "violet", "harbor", "signal", "winter", "copper", "mirror", "static"];
        var random = new Random(20261226);
        var store = Store();
        store.Prepare();
        var artists = new List<ArtistGridArtist>();
        var titles = new List<ArtistGridListTitles>();
        for (var list = 0; list < Lists; list++)
        {
            var artist = new ArtistGridArtist($"Performer{list}", $"list-{list}", null, null);
            var tracks = Enumerable.Range(0, SongsPerList).Select(song => new ArtistGridRawTrack(
                $"{words[random.Next(words.Length)]} {words[random.Next(words.Length)]} {song} [V{random.Next(1, 5)}]", [],
                ArtistGridCatalog.ParseSources([$"https://pillows.su/f/{list}-{song}"]), TimeSpan.FromSeconds(180), "Demos", "High Quality", "Full")
            { Notes = "Recorded during the second week of sessions; never released in this form." }).ToArray();
            var stored = ArtistGridStoredList.From(Guid.Empty, artist, new(artist.Tracker, "g-1", artist.Name, tracks, null, 0));
            Assert.True(await store.SaveListAsync(stored, default));
            artists.Add(artist);
            titles.Add(ArtistGridTitleIndex.Pack(artist.Tracker, tracks));
        }
        await store.PublishAsync(new(ArtistGridStoredLists.Version, DateTimeOffset.UnixEpoch, 0, false, artists, titles), default);

        var fresh = Store();
        var timer = Stopwatch.StartNew();
        var index = (await fresh.GetIndexAsync())!;
        var load = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(Lists * SongsPerList, index.Songs);
        using var client = Client(_ => throw new InvalidOperationException("A stored search must not use the network."));
        var metadata = new ArtistGridMetadataCapabilityAdapter(new ArtistGridCatalog(client, stored: fresh));

        // A word in one song of every list, words in thousands of songs, and one that is nowhere.
        foreach (var query in new[] { "417", "amber river", "nowhere" })
        {
            var tokens = query.Split(' ');
            index.Find(tokens, ArtistGridConstants.MaximumStoredSearchLists);
            var scans = Times(25, () => { index.Find(tokens, ArtistGridConstants.MaximumStoredSearchLists); return Task.CompletedTask; });
            var scan = await scans;
            var whole = query == "nowhere" ? 0 : await Times(10, async () =>
                Assert.NotEmpty((await metadata.SearchTracksAsync(Context(), new(query, new(20)))).RequireValue().Items));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{query}: title scan {scan:F2} ms, whole search {whole:F1} ms (medians); index load {load:F0} ms; {fresh.Measure().Bytes / 1024} KiB on disk"));
            // Generous, since test runs share their machine; the measured numbers are in the output.
            Assert.True(scan < 100, $"The scan for '{query}' took {scan} ms.");
        }

        static async Task<double> Times(int count, Func<Task> run)
        {
            var times = new List<double>();
            for (var turn = 0; turn < count; turn++)
            {
                var turnTimer = Stopwatch.StartNew();
                await run();
                times.Add(turnTimer.Elapsed.TotalMilliseconds);
            }
            return times.Order().ElementAt(count / 2);
        }
    }

    [Fact]
    public async Task IndexEndpoints_StartDescribeAndDeleteForAnAdministratorOnly()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new IndexFactory(database.Options);
        var administrator = Guid.CreateVersion7();
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new UserRecord
            {
                Id = administrator,
                DisplayName = "Ada",
                Enabled = true,
                IsAdmin = true,
                BackendType = "jellyfin",
                BackendInstanceId = "backend",
                BackendPrincipalId = "principal-ada",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var options = new DurableJobOptions();
        var clock = new SystemPlatformClock();
        var jobs = new DurableJobQueue(factory, options, new JobPayloadPolicy(options), clock);
        var store = Store();
        var service = new ArtistGridIndexService(store, jobs, factory, clock);
        var admin = IndexController(service, administrator, isAdministrator: true);

        foreach (var refused in new[] { IndexController(service, administrator, isAdministrator: false) })
            foreach (var answer in new[] { await refused.Get(default), await refused.Build(default), await refused.Refresh(default), await refused.Delete(default) })
                Assert.Equal(403, Assert.IsType<ObjectResult>(answer).StatusCode);
        var forged = IndexController(service, administrator, isAdministrator: true, validToken: false);
        foreach (var answer in new[] { await forged.Build(default), await forged.Refresh(default), await forged.Delete(default) })
            Assert.IsType<BadRequestObjectResult>(answer);

        var before = Status(await admin.Get(default));
        Assert.Equal("not_built", before.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("build").ValueKind);
        Assert.Null(await jobs.ClaimNextAsync("worker", [ArtistGridIndexJobHandler.Type]));

        var started = Assert.IsType<AcceptedResult>(await admin.Build(default));
        var job = JsonSerializer.SerializeToElement(started.Value, JsonSerializerOptions.Web).GetProperty("jobId").GetGuid();
        // A second click, and a refresh meanwhile, join the build that is already waiting.
        Assert.Equal(job, JsonSerializer.SerializeToElement(Assert.IsType<AcceptedResult>(await admin.Refresh(default)).Value,
            JsonSerializerOptions.Web).GetProperty("jobId").GetGuid());
        Assert.IsType<ConflictObjectResult>(await admin.Delete(default));

        var claim = (await jobs.ClaimNextAsync("worker", [ArtistGridIndexJobHandler.Type]))!;
        await jobs.ReportProgressAsync(claim, new("Lists", "Stored 1 of 2 ArtistGrid lists.", 1, 2));
        // Nor does a click while it runs start another one.
        foreach (var again in new[] { await admin.Build(default), await admin.Refresh(default) })
            Assert.Equal(job, JsonSerializer.SerializeToElement(Assert.IsType<AcceptedResult>(again).Value,
                JsonSerializerOptions.Web).GetProperty("jobId").GetGuid());
        await using (var db = factory.CreateDbContext()) Assert.Equal(1, await db.Jobs.CountAsync());
        var building = Status(await admin.Get(default));
        Assert.Equal("building", building.GetProperty("state").GetString());
        Assert.Equal((job, 1, 2), (building.GetProperty("build").GetProperty("jobId").GetGuid(),
            building.GetProperty("build").GetProperty("done").GetInt32(), building.GetProperty("build").GetProperty("total").GetInt32()));

        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        using var client = site.Client();
        var handler = new ArtistGridIndexJobHandler(new ArtistGridCatalog(client), store) { Wait = (_, _) => Task.CompletedTask };
        await jobs.CompleteAsync(claim, await handler.ExecuteAsync(new(claim, null!), default));
        var built = Status(await admin.Get(default));
        Assert.Equal("built", built.GetProperty("state").GetString());
        Assert.Equal((2, 2), (built.GetProperty("index").GetProperty("lists").GetInt32(), built.GetProperty("index").GetProperty("songs").GetInt32()));
        Assert.True(built.GetProperty("bytes").GetInt64() > 0);
        Assert.Equal("succeeded", built.GetProperty("lastBuild").GetProperty("state").GetString());

        // A failed refresh is reported, and the index it was meant to replace stays.
        await admin.Refresh(default);
        claim = (await jobs.ClaimNextAsync("worker", [ArtistGridIndexJobHandler.Type]))!;
        Assert.True(claim.Payload.Deserialize<ArtistGridIndexPayload>()!.Refresh);
        await jobs.CompleteAsync(claim, DurableJobCompletion.Failure(ArtistGridIndexJobHandler.UnavailableCode, "ArtistGrid stopped answering."));
        var failed = Status(await admin.Get(default));
        Assert.Equal("built", failed.GetProperty("state").GetString());
        Assert.Equal("failed", failed.GetProperty("lastBuild").GetProperty("state").GetString());
        Assert.Equal("ArtistGrid stopped answering.", failed.GetProperty("lastBuild").GetProperty("message").GetString());

        Assert.Equal("not_built", Status(await admin.Delete(default)).GetProperty("state").GetString());
        Assert.False(Directory.Exists(IndexFolder));
    }

    private ArtistGridStoredLists Store() => new(new StorageOptions { DataDirectory = _data });

    private string[] Partials() => Directory.GetFiles(IndexFolder, "*.partial");

    private static DurableJobClaim Claim(bool refresh, Guid job) => new(job, 1, ArtistGridIndexJobHandler.Type,
        JsonSerializer.SerializeToElement(new ArtistGridIndexPayload(refresh)), Guid.NewGuid(), null, null,
        JsonSerializer.SerializeToElement(new { }), "correlation");

    private static async Task<(DurableJobCompletion Completion, List<TimeSpan> Waits, List<DurableJobProgressUpdate> Progress)> BuildAsync(
        Site site, ArtistGridStoredLists store, bool refresh = false, Guid? job = null, CancellationToken token = default)
    {
        using var client = site.Client();
        var waits = new List<TimeSpan>();
        var progress = new List<DurableJobProgressUpdate>();
        var handler = new ArtistGridIndexJobHandler(new ArtistGridCatalog(client), store)
        {
            Wait = (wait, _) => { waits.Add(wait); return Task.CompletedTask; }
        };
        var completion = await handler.ExecuteAsync(new(Claim(refresh, job ?? Guid.CreateVersion7()), null!)
        {
            ReportProgressAsync = (update, _) => { progress.Add(update); return Task.FromResult(true); }
        }, token);
        return (completion, waits, progress);
    }

    private static JsonElement Status(IActionResult answer) => JsonSerializer.SerializeToElement(
        Assert.IsType<OkObjectResult>(answer).Value, JsonSerializerOptions.Web).GetProperty("status");

    private static ArtistGridIndexController IndexController(ArtistGridIndexService service, Guid user, bool isAdministrator, bool validToken = true)
    {
        var context = new DefaultHttpContext();
        context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "session",
            UserId = user.ToString("N"),
            UserName = "Fixture",
            IsAdministrator = isAdministrator,
            AllstarrUserId = user,
            JellyfinAccessToken = "",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var antiforgery = new Mock<IAntiforgery>();
        antiforgery.Setup(item => item.GetAndStoreTokens(It.IsAny<HttpContext>()))
            .Returns(new AntiforgeryTokenSet("csrf-fixture", "cookie-fixture", "field", "X-Allstarr-CSRF"));
        antiforgery.Setup(item => item.IsRequestValidAsync(It.IsAny<HttpContext>())).ReturnsAsync(validToken);
        return new(service, antiforgery.Object) { ControllerContext = new() { HttpContext = context } };
    }

    private sealed class IndexFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }

    /// <summary>A made-up ArtistGrid whose lists each hold one song called "Song" unless they are given others.</summary>
    private sealed class Site(params (string Name, string Tracker)[] artists)
    {
        public (string Name, string Tracker)[] Artists { get; set; } = artists;
        public Dictionary<string, string[]> Songs { get; } = [];
        public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Answers { get; } = [];
        public List<string> Requests { get; } = [];
        public int NotModified { get; private set; }

        public HttpClient Client() => ArtistGridProviderTests.Client(Answer);

        public string Payload(string tracker) => JsonSerializer.Serialize(new
        {
            name = Artists.First(artist => artist.Tracker == tracker).Name,
            tab = new { name = "Demos", gid = "g-1" },
            tracks = Songs.GetValueOrDefault(tracker, ["Song"]).Select((title, number) => new
            {
                name = new { raw = title },
                available_length = "Full",
                links = new[] { new { url = $"https://pillows.su/f/{tracker}-{number}" } }
            })
        });

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests) Requests.Add(path);
            if (path == "/artists.csv")
                return Response("name,url,best\n" + string.Join('\n', Artists.Select(artist => $"{artist.Name},{artist.Tracker},false")), null, "text/csv");
            var tracker = path.Split('/')[2];
            if (Answers.TryGetValue(tracker, out var answer)) return answer(request);
            var etag = $"\"{tracker}-{Songs.GetValueOrDefault(tracker, ["Song"]).Length}\"";
            if (request.Headers.IfNoneMatch.ToString() != etag) return Response(Payload(tracker), etag, "application/json");
            NotModified++;
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        }
    }
}
