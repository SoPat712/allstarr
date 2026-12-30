using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Providers.Lyrics;

namespace allstarr.Tests;

public sealed class PaxsenixLyricsCapabilityAdapterTests
{
    private const string Ttml = """<tt xmlns="http://www.w3.org/ns/ttml" xmlns:itunes="http://music.apple.com/lyric-ttml-internal" xmlns:ttm="http://www.w3.org/ns/ttml#metadata" itunes:timing="Word" xml:lang="en"><head><metadata><ttm:agent type="person" xml:id="v1"/></metadata></head><body dur="3:18.461"><div begin="5.376" end="7.018"><p begin="5.376" end="7.018" itunes:key="L1" ttm:agent="v1"><span begin="5.376" end="5.900">Synthetic</span> <span begin="5.900" end="7.018">words</span></p></div></body></tt>""";

    private const string Search = """
        {"resultCount":1,"results":[
          {"wrapperType":"track","kind":"song","trackId":333,"trackName":"Fixture","artistName":"Artist","collectionName":"Album","trackTimeMillis":198400}]}
        """;

    [Fact]
    public async Task AppleIdReadsWordTimedLyricsWithoutSearching()
    {
        using var handler = new Handler(_ => (HttpStatusCode.OK, Answer("Syllable")));
        var result = await ReadAsync(new(new HttpClient(handler), null), "apple:123");
        Assert.Equal("https://lyrics.paxsenix.org/apple-music/lyrics?id=123", Assert.Single(handler.Uris).AbsoluteUri);
        Assert.Equal("paxsenix", result.Source);
        Assert.Equal(new[] { "Synthetic", "words" }, Assert.Single(result.TimedLines!).Segments!.Select(segment => segment.Text.Trim()));
    }

    [Theory]
    [InlineData("Line", ProviderLyricsFormat.LineTimed, "[00:05.37]Synthetic words")]
    [InlineData("None", ProviderLyricsFormat.PlainText, "Synthetic words")]
    public async Task WithoutTtmlTheTimingSaysWhichTextIsUsed(string type, ProviderLyricsFormat format, string content)
    {
        using var handler = new Handler(_ => (HttpStatusCode.OK, Answer(type, ttml: null)));
        var result = await ReadAsync(new(new HttpClient(handler), null), "apple:123");
        Assert.Equal(format, result.Format);
        Assert.Equal(content, result.Content);
    }

    [Fact]
    public async Task ASongItDoesNotHaveIsUnavailableAndABusyServiceIsAFailure()
    {
        using var missing = new Handler(_ => (HttpStatusCode.NotFound, """{"error":true,"message":"Track not found"}"""));
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable,
            (await ReadAsync(new(new HttpClient(missing), null), "apple:123")).Availability);

        using var busy = new Handler(_ => (HttpStatusCode.ServiceUnavailable, """{"error":true}"""));
        var failed = await new PaxsenixLyricsCapabilityAdapter(new HttpClient(busy), null).FetchLyricsAsync(Context("paxsenix"), Request("paxsenix"));
        Assert.False(failed.IsSuccess);

        using var changed = new Handler(_ => (HttpStatusCode.OK, """{"lines":[]}"""));
        var unknown = await new PaxsenixLyricsCapabilityAdapter(new HttpClient(changed), null)
            .FetchLyricsAsync(Context("paxsenix"), new(Guid.CreateVersion7(), new("paxsenix", ProviderResourceKind.Track, "apple:123")));
        Assert.Equal("provider-contract-changed", unknown.Error!.Code);
    }

    [Fact]
    public async Task TheAppleSongIsSearchedOnceForEveryServiceThatNeedsIt()
    {
        var cache = new TestMemoryApplicationCache();
        using var handler = new Handler(uri => (HttpStatusCode.OK, uri.Host == "itunes.apple.com" ? Search : Answer("Syllable")));
        var http = new HttpClient(handler);
        await Task.WhenAll(
            new PaxsenixLyricsCapabilityAdapter(http, cache).FetchLyricsAsync(Context("paxsenix"), Request("paxsenix")),
            new ZarzLrcLyricsCapabilityAdapter(http, cache).FetchLyricsAsync(Context("zarzlrc"), Request("zarzlrc")));
        Assert.Single(handler.Uris, uri => uri.Host == "itunes.apple.com");
        Assert.Single(handler.Uris, uri => uri.Host == "lyrics.paxsenix.org" && uri.Query == "?id=333");
        Assert.Single(handler.Uris, uri => uri.Host == "api.zarz.moe");
    }

    private static async Task<ProviderLyricsResult> ReadAsync(PaxsenixLyricsCapabilityAdapter adapter, string id) =>
        (await adapter.FetchLyricsAsync(Context("paxsenix"), new(Guid.CreateVersion7(), new("paxsenix", ProviderResourceKind.Track, id)))).RequireValue();

    // Built by hand from the fields the service answers with.
    private static string Answer(string type, string? ttml = Ttml) => JsonSerializer.Serialize(new
    {
        type,
        source = "apple_music",
        content = new[] { new { text = new[] { new { text = "Synthetic words" } }, timestamp = 5376, endtime = 7018 } },
        metadata = new { language = "en" },
        ttmlContent = ttml,
        lrc = "[00:05.37]Synthetic words",
        plain = "Synthetic words"
    });

    private static ProviderLyricsRequest Request(string provider) => new(Guid.CreateVersion7(), new(provider, ProviderResourceKind.Track, "lookup"),
        trackTitle: "Fixture", artistNames: ["Artist"], albumTitle: "Album", durationSeconds: 198, isrc: "USXXX0000001");

    private static ProviderExecutionContext Context(string provider) => new(new(ProviderActorKind.PublicRead, null), provider, null,
        new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true), ProviderExplicitContentPolicy.Allow,
            true, true, false, [provider]), "lyrics-test", "lyrics-test", DateTimeOffset.UtcNow.AddMinutes(1), default);

    private sealed class Handler(Func<Uri, (HttpStatusCode Status, string Body)> response) : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        public List<Uri> Uris { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            lock (_gate) Uris.Add(request.RequestUri!);
            var (status, body) = response(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(body) });
        }
    }
}
