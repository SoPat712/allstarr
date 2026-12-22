using System.Collections.Immutable;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Http;
using Moq;

namespace allstarr.Tests.Protocols;

public sealed class ServiceLyricsSearchTests
{
    private const string Query = "Something in the way that you walk";

    [Fact]
    public void NetEaseHitsUseTheMarkedLineAndItsHighlight()
    {
        using var json = JsonDocument.Parse("""
            {"result":{"songs":[
              {"name":"Dreamstate","ar":[{"name":"Stonefox"}],"lyrics":["intro\r","<b>something in the way that you walk</b> and you talk and\r"]},
              {"name":"No marks","ar":[{"name":"Someone"}],"lyrics":["nothing here"]},
              {"name":"","ar":[{"name":"Nameless"}],"lyrics":["<b>x</b>"]}]}}
            """);
        var hit = Assert.Single(V2ServiceLyricsSearch.NetEase(json.RootElement, Query));
        Assert.Equal(("Dreamstate", "Stonefox", "neteaselyrics"), (hit.Title, hit.Artist, hit.ProviderId));
        Assert.Equal("something in the way that you walk and you talk and", hit.Line);
        var highlight = Assert.Single(hit.Highlights);
        Assert.Equal("something in the way that you walk", hit.Line.Substring(highlight.Start, highlight.Length));
    }

    [Fact]
    public void QqHitsFindTheLineHoldingThePhraseInTheWholeLyrics()
    {
        using var json = JsonDocument.Parse("""
            {"data":{"lyric":{"list":[
              {"songname":"Walk","singer":[{"name":"Griff"}],"content":"Walk - Griff\\n Composed by：Griff\\n Something in the way that you walk, oh\\n You won't remember"},
              {"songname":"Higher Than This","singer":[{"name":"Vallis Alps"}],"content":"Higher Than This\\n Nothing alike"}]}}}
            """);
        var hit = Assert.Single(V2ServiceLyricsSearch.Qq(json.RootElement, Query));
        Assert.Equal(("Walk", "Griff", "qqlyrics"), (hit.Title, hit.Artist, hit.ProviderId));
        Assert.Equal("Something in the way that you walk, oh", hit.Line);
        Assert.Equal(new LyricsSearchHighlightValue(0, Query.Length), Value(Assert.Single(hit.Highlights)));
    }

    [Fact]
    public void QqMarkedWordsBecomeHighlightsOnPlainText()
    {
        using var json = JsonDocument.Parse("""
            {"data":{"lyric":{"list":[
              {"songname":"Walk","singer":[{"name":"Griff"}],"content":"Walk - Griff\\n <em>Something in the way that you walk</em>, oh"}]}}}
            """);
        var hit = Assert.Single(V2ServiceLyricsSearch.Qq(json.RootElement, Query));
        Assert.Equal("Something in the way that you walk, oh", hit.Line);
        Assert.Equal(new LyricsSearchHighlightValue(0, Query.Length), Value(Assert.Single(hit.Highlights)));
    }

    [Fact]
    public void HitsKeepTheServicesOwnCoverIdsAndNothingElse()
    {
        using var netEase = JsonDocument.Parse("""
            {"result":{"songs":[
              {"name":"Walk","ar":[{"name":"Griff"}],"al":{"picUrl":"http://p2.music.126.net/AbCdEfGhIjKlMnOpQrStUv==/109951100000000001.jpg"},"lyrics":["<b>something in the way that you walk</b>"]},
              {"name":"Elsewhere","ar":[{"name":"Griff"}],"al":{"picUrl":"https://images.example.com/AbCdEfGhIjKlMnOpQrStUv==/1.jpg"},"lyrics":["<b>something in the way that you walk</b>"]},
              {"name":"No album","ar":[{"name":"Griff"}],"lyrics":["<b>something in the way that you walk</b>"]}]}}
            """);
        Assert.Equal(["AbCdEfGhIjKlMnOpQrStUv==/109951100000000001", null, null],
            V2ServiceLyricsSearch.NetEase(netEase.RootElement, Query).Select(hit => hit.Cover));

        using var qq = JsonDocument.Parse("""
            {"data":{"lyric":{"list":[
              {"songname":"Walk","singer":[{"name":"Griff"}],"albummid":"000Example0001","content":"Something in the way that you walk"},
              {"songname":"Odd","singer":[{"name":"Griff"}],"albummid":"../../etc","content":"Something in the way that you walk"},
              {"songname":"Bare","singer":[{"name":"Griff"}],"albummid":"","content":"Something in the way that you walk"}]}}}
            """);
        Assert.Equal(["000Example0001", null, null], V2ServiceLyricsSearch.Qq(qq.RootElement, Query).Select(hit => hit.Cover));
    }

    [Fact]
    public void CoverUrlsRoundTripAndRefuseAnythingButAServicePictureId()
    {
        var artwork = Assert.IsType<V2Artwork>(V2ServiceLyricsArtwork.For("qqlyrics", "000Example0001"));
        Assert.StartsWith(V2ServiceLyricsArtwork.PathPrefix, artwork.Url);
        Assert.Equal(("qqlyrics", "000Example0001"), V2ServiceLyricsArtwork.Resolve(artwork.Url[V2ServiceLyricsArtwork.PathPrefix.Length..]));
        Assert.Null(V2ServiceLyricsArtwork.For("lrclib", "000Example0001"));
        Assert.Null(V2ServiceLyricsArtwork.For("qqlyrics", null));
        Assert.Null(V2ServiceLyricsArtwork.For("neteaselyrics", "AbCdEfGhIjKlMnOpQrStUv==/../1"));
        Assert.Null(V2ServiceLyricsArtwork.Resolve("not base64!"));
        Assert.Equal((32, 600, 2048), (V2ServiceLyricsArtwork.Width("1"), V2ServiceLyricsArtwork.Width(null), V2ServiceLyricsArtwork.Width("9000")));
    }

    [Fact]
    public void WholePhraseHitsComeFirstAndTheSameSongAppearsOnce()
    {
        var ranked = V2ServiceLyricsSearch.Rank([
            new("Next To Me", "Imagine Dragons", "the way that you", [], "neteaselyrics"),
            new("Walk", "Griff", "something in the way that you walk", [], "neteaselyrics"),
            new("Walk (In The Room)", "Griff", "Something in the way that you walk", [], "qqlyrics"),
            new("Dreamstate", "Stonefox, Tep No", "something in the way that you walk and you talk", [], "qqlyrics")], Query).ToArray();
        Assert.Equal(["Walk", "Dreamstate", "Next To Me"], ranked.Select(hit => hit.Title));
    }

    [Theory]
    [InlineData("Walk", "Griff", true)]
    [InlineData("Walk (Acoustic)", "Griff & Friends", true)]
    [InlineData("Walk", "Someone Else", false)]
    [InlineData("Walking", "Griff", false)]
    public void ASongMatchesByTitleAndFirstArtist(string title, string artist, bool same) =>
        Assert.Equal(same, V2ServiceLyricsSearch.Same(new("Walk", "Griff, Ines Dunn", "line", [], "qqlyrics"), title, artist));

    [Fact]
    public async Task HitsCanComeFirstWithoutTracksAndTheServicesAreAskedOnce()
    {
        var asked = 0;
        var handler = new AnswerHandler(request =>
        {
            Interlocked.Increment(ref asked);
            return request.RequestUri!.Host == "music.163.com"
                ? """{"result":{"songs":[{"name":"Walk","ar":[{"name":"Griff"}],"lyrics":["<b>something in the way that you walk</b>"]}]}}"""
                : """{"data":{"lyric":{"list":[]}}}""";
        });
        var search = new V2ServiceLyricsSearch(new Clients(handler), new TestMemoryApplicationCache(), null!, null!, null!, null!,
            new LyricsSearchOrder(null!, new TestMemoryApplicationCache(), null!,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LyricsSearchOrder>.Instance));
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?q=walk&resolve=false");
        var owner = Guid.CreateVersion7();
        var execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", owner.ToString("N"),
            new AllstarrPrincipal(owner, "jellyfin", "backend", owner.ToString("N"), "Owner", false), "lyrics", DateTimeOffset.UtcNow.AddMinutes(1), default);

        var first = await search.SearchAsync(http, execution, Query, 10, resolve: false);
        var again = await search.SearchAsync(http, execution, Query, 10, resolve: false);

        var body = Assert.IsType<V2ServiceLyricsSearchResponse>(first.Body);
        Assert.False(body.Resolved);
        var hit = Assert.Single(body.Results);
        Assert.Equal(("Walk", "Griff"), (hit.Title, hit.Artist));
        Assert.Null(hit.Track);
        Assert.Equal("pending", hit.MatchState);
        Assert.Null(hit.Artwork);
        Assert.Equal(["ok", "ok"], body.Providers.Select(provider => provider.State));
        Assert.Equal(200, again.Status);
        Assert.Equal(2, asked);

        // The listener switches one service off: the answer kept from both isn't theirs any more.
        var changed = new ProtocolExecutionContext(execution.Protocol, execution.BackendInstanceId, execution.VerifiedBackendPrincipalId,
            execution.Principal, execution.CorrelationId, execution.Deadline, default)
        { Policy = new(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty, ["neteaselyrics"], "High", 0) };
        var without = Assert.IsType<V2ServiceLyricsSearchResponse>((await search.SearchAsync(http, changed, Query, 10, resolve: false)).Body);
        Assert.Empty(without.Results);
        Assert.Equal(["off", "ok"], without.Providers.Select(provider => provider.State));
    }

    // A song matched earlier at a source that has since paused (its sign-in needs verifying again, say) is matched
    // again: only service copies whose source no longer streams to this listener are, never library copies.
    [Fact]
    public async Task AKeptMatchAtASourceThatNoLongerStreamsIsMatchedAgain()
    {
        var providers = new Mock<IProtocolProviderGateway>();
        IReadOnlyList<Song>? asked = null;
        providers.Setup(item => item.ListPlayableSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> songs) =>
            {
                asked = songs;
                return songs.Where(song => song.ExternalProvider != "paused-source").ToArray();
            });
        var search = new V2ServiceLyricsSearch(new Clients(new AnswerHandler(_ => "{}")), new TestMemoryApplicationCache(), null!,
            providers.Object, null!, null!, null!);
        var owner = Guid.CreateVersion7();
        var execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", owner.ToString("N"),
            new AllstarrPrincipal(owner, "jellyfin", "backend", owner.ToString("N"), "Owner", false), "lyrics", DateTimeOffset.UtcNow.AddMinutes(1), default);
        string?[] ids = ["ext-paused-source-song-deezer:1", "ext-qobuz-song-2", "library-item-3", null];
        V2Track?[] found = [Track(ids[0]!, external: true, explicitContent: false), Track(ids[1]!, external: true, explicitContent: null),
            Track(ids[2]!, external: false, explicitContent: null), null];

        var stale = await search.NoLongerPlayableAsync(execution, ids, found);

        Assert.Equal([0], stale);
        Assert.Equal([("paused-source", "deezer:1", (int?)0), ("qobuz", "2", (int?)null)],
            asked!.Select(song => (song.ExternalProvider, song.ExternalId, song.ExplicitContentLyrics)));
    }

    private static V2Track Track(string id, bool external, bool? explicitContent) => new(id, [], external, external ? null : id, null,
        new Dictionary<string, string>(), "Walk", [], [], [], null, null, null, null, null, explicitContent, null, null, null, null,
        false, null, null, new V2Keep("none", null), null, new V2LyricsAvailability(false, null, null));

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class AnswerHandler(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer(request)) });
    }

    private sealed record LyricsSearchHighlightValue(int Start, int Length);
    private static LyricsSearchHighlightValue Value(allstarr.Core.ClientApi.LyricsSearchHighlight highlight) => new(highlight.Start, highlight.Length);
}
