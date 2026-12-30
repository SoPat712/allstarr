using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Providers.Lyrics;

namespace allstarr.Tests;

public sealed class ZarzLrcLyricsCapabilityAdapterTests
{
    private const string Ttml = """<tt xmlns="http://www.w3.org/ns/ttml" xmlns:itunes="http://music.apple.com/lyric-ttml-internal" xmlns:ttm="http://www.w3.org/ns/ttml#metadata" itunes:timing="Word" xml:lang="en"><head><metadata><ttm:agent type="person" xml:id="v1"/></metadata></head><body dur="3:18.461"><div begin="5.376" end="7.018"><p begin="5.376" end="7.018" itunes:key="L1" ttm:agent="v1"><span begin="5.376" end="5.900">Synthetic</span> <span begin="5.900" end="7.018">words</span></p></div></body></tt>""";

    private const string Search = """
        {"resultCount":3,"results":[
          {"wrapperType":"track","kind":"song","trackId":111,"trackName":"Other song","artistName":"Artist","collectionName":"Album","trackTimeMillis":198000},
          {"wrapperType":"track","kind":"song","trackId":222,"trackName":"Fixture","artistName":"Artist","collectionName":"Album","trackTimeMillis":260000},
          {"wrapperType":"track","kind":"song","trackId":333,"trackName":"Fixture","artistName":"Artist","collectionName":"Album","trackTimeMillis":198400}]}
        """;

    [Fact]
    public async Task AppleIdReadsWordTimedLyricsWithoutSearching()
    {
        using var handler = new Handler(_ => (HttpStatusCode.OK, Answer("123")));
        var adapter = new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null);
        var result = (await adapter.FetchLyricsAsync(Context(), new(Guid.CreateVersion7(),
            new("zarzlrc", ProviderResourceKind.Track, "apple:123")))).RequireValue();
        var uri = Assert.Single(handler.Uris);
        Assert.Equal("https://api.zarz.moe/apple-music/lyrics?id=123&v=2", uri.AbsoluteUri);
        Assert.Equal(ProviderLyricsAvailabilityState.Available, result.Availability);
        Assert.Equal("zarzlrc", result.Source);
        Assert.Equal(ProviderLyricsFormat.LineTimed, result.Format);
        Assert.Equal("[00:05.376]Synthetic words", result.Content);
        var line = Assert.Single(result.TimedLines!);
        Assert.Equal(new[] { "Synthetic", "words" }, line.Segments!.Select(segment => segment.Text.Trim()));
        Assert.Equal(TimeSpan.FromMilliseconds(5900), line.Segments![1].Start);
        Assert.Equal(new ProviderLyricsMetadata("123", "Fixture", "Artist", "Album", 198461), result.Metadata);
    }

    [Fact]
    public async Task SearchPicksTheMatchingSongClosestInLength()
    {
        using var handler = new Handler(uri => uri.Host == "itunes.apple.com" ? (HttpStatusCode.OK, Search) : (HttpStatusCode.OK, Answer("333")));
        var result = (await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null)
            .FetchLyricsAsync(Context(), Request())).RequireValue();
        Assert.Equal(ProviderLyricsAvailabilityState.Available, result.Availability);
        Assert.Equal(2, handler.Uris.Count);
        Assert.Equal("itunes.apple.com", handler.Uris[0].Host);
        Assert.Equal("/search", handler.Uris[0].AbsolutePath);
        Assert.Contains("term=Artist%20Fixture", handler.Uris[0].Query);
        Assert.Contains("entity=song", handler.Uris[0].Query);
        Assert.Equal("https://api.zarz.moe/apple-music/lyrics?id=333&v=2", handler.Uris[1].AbsoluteUri);
    }

    [Fact]
    public async Task AVersionWithAGuestComesAfterTheSongItself()
    {
        var search = """
            {"resultCount":2,"results":[
              {"wrapperType":"track","kind":"song","trackId":555,"trackName":"Fixture (feat. Guest)","artistName":"Artist","collectionName":"Album","trackTimeMillis":198000},
              {"wrapperType":"track","kind":"song","trackId":333,"trackName":"Fixture","artistName":"Artist","collectionName":"Album","trackTimeMillis":199400}]}
            """;
        using var handler = new Handler(uri => uri.Host == "itunes.apple.com" ? (HttpStatusCode.OK, search) : (HttpStatusCode.OK, Answer("333")));
        await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null).FetchLyricsAsync(Context(), Request());
        Assert.Equal("https://api.zarz.moe/apple-music/lyrics?id=333&v=2", handler.Uris[1].AbsoluteUri);
    }

    [Fact]
    public async Task SearchWithoutAMatchingSongNeverAsksForLyrics()
    {
        using var handler = new Handler(uri => uri.Host == "itunes.apple.com"
            ? (HttpStatusCode.OK, Search.Replace("\"Fixture\"", "\"Different\"", StringComparison.Ordinal))
            : throw new InvalidOperationException("Lyrics must not be requested."));
        var result = (await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null)
            .FetchLyricsAsync(Context(), Request())).RequireValue();
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable, result.Availability);
        Assert.Equal("itunes.apple.com", Assert.Single(handler.Uris).Host);
    }

    [Fact]
    public async Task SongWithoutKnownLengthIsNotSearched()
    {
        using var handler = new Handler(_ => throw new InvalidOperationException("Nothing must be requested."));
        var request = new ProviderLyricsRequest(Guid.CreateVersion7(), new("zarzlrc", ProviderResourceKind.Track, "lookup"),
            trackTitle: "Fixture", artistNames: ["Artist"]);
        var result = (await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null)
            .FetchLyricsAsync(Context(), request)).RequireValue();
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable, result.Availability);
        Assert.Empty(handler.Uris);
    }

    [Fact]
    public async Task DifferentIsrcOnTheAppleSongIsRejected()
    {
        using var handler = new Handler(uri => uri.Host == "itunes.apple.com" ? (HttpStatusCode.OK, Search)
            : (HttpStatusCode.OK, Answer("333", isrc: "USXXX0000999")));
        var result = (await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null)
            .FetchLyricsAsync(Context(), Request())).RequireValue();
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable, result.Availability);
    }

    [Fact]
    public async Task CachedLyricsAndAppleIdsAreNotFetchedAgain()
    {
        using var handler = new Handler(uri => uri.Host == "itunes.apple.com" ? (HttpStatusCode.OK, Search) : (HttpStatusCode.OK, Answer("333")));
        var adapter = new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), new TestMemoryApplicationCache());
        var first = (await adapter.FetchLyricsAsync(Context(), Request())).RequireValue();
        var second = (await adapter.FetchLyricsAsync(Context(), Request())).RequireValue();
        Assert.Equal(2, handler.Uris.Count);
        Assert.Equal(first.Revision, second.Revision);
        // Another album changes the lyrics cache entry but not the Apple id lookup.
        var other = new ProviderLyricsRequest(Guid.CreateVersion7(), new("zarzlrc", ProviderResourceKind.Track, "lookup"),
            trackTitle: "Fixture", artistNames: ["Artist"], albumTitle: "Deluxe", durationSeconds: 198, isrc: "USXXX0000001");
        Assert.Equal(ProviderLyricsAvailabilityState.Available, (await adapter.FetchLyricsAsync(Context(), other)).RequireValue().Availability);
        Assert.Equal(3, handler.Uris.Count);
        Assert.Equal("api.zarz.moe", handler.Uris[2].Host);
    }

    [Fact]
    public async Task LineLyricsWithoutTtmlUseTheLrcText()
    {
        var answer = JsonSerializer.Serialize(new
        {
            provider = "apple_music",
            syncType = "Line",
            lyrics = Array.Empty<object>(),
            metadata = new { translations = Array.Empty<object>(), transliterations = Array.Empty<object>() },
            lrc = "[00:05.37]Synthetic words",
            plain = "Synthetic words",
            trackInfo = new { id = "123", name = "Fixture", artistName = "Artist", durationInMillis = 198461 }
        });
        using var handler = new Handler(_ => (HttpStatusCode.OK, answer));
        var result = (await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null).FetchLyricsAsync(Context(),
            new(Guid.CreateVersion7(), new("zarzlrc", ProviderResourceKind.Track, "apple:123")))).RequireValue();
        Assert.Equal(ProviderLyricsFormat.LineTimed, result.Format);
        Assert.Equal("[00:05.37]Synthetic words", result.Content);
    }

    [Fact]
    public async Task MissingLyricsAreUnavailable()
    {
        using var handler = new Handler(_ => (HttpStatusCode.NotFound, "{}"));
        var result = (await new ZarzLrcLyricsCapabilityAdapter(new HttpClient(handler), null).FetchLyricsAsync(Context(),
            new(Guid.CreateVersion7(), new("zarzlrc", ProviderResourceKind.Track, "apple:123")))).RequireValue();
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable, result.Availability);
    }

    // Built by hand from the documented answer fields.
    private static string Answer(string id, string isrc = "USXXX0000001") => JsonSerializer.Serialize(new
    {
        provider = "apple_music",
        syncType = "Syllable",
        lyricVariant = "syllable-lyrics",
        source = "api",
        storefront = "us",
        lyrics = new[]
        {
            new
            {
                key = "L1", timestamp = 5376, endtime = 7018, duration = 1642, agent = "v1", background = false,
                text = new[]
                {
                    new { text = "Synthetic", timestamp = 5376, endtime = 5900, duration = 524, part = false },
                    new { text = "words", timestamp = 5900, endtime = 7018, duration = 1118, part = false }
                }
            }
        },
        metadata = new
        {
            language = "en",
            duration = 198461,
            songwriters = new[] { "Writer" },
            translations = Array.Empty<object>(),
            transliterations = Array.Empty<object>()
        },
        plain = "Synthetic words",
        lrc = "[00:05.37]Synthetic words",
        elrc = "[00:05.37]<00:05.37>Synthetic <00:05.90>words",
        ttmlContent = Ttml,
        trackInfo = new { id, name = "Fixture", artistName = "Artist", albumName = "Album", isrc, durationInMillis = 198461 }
    });

    private static ProviderLyricsRequest Request() => new(Guid.CreateVersion7(), new("zarzlrc", ProviderResourceKind.Track, "lookup"),
        trackTitle: "Fixture", artistNames: ["Artist"], albumTitle: "Album", durationSeconds: 198, isrc: "USXXX0000001");

    private static ProviderExecutionContext Context() => new(new(ProviderActorKind.PublicRead, null), "zarzlrc", null,
        new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true), ProviderExplicitContentPolicy.Allow,
            true, true, false, ["zarzlrc"]), "lyrics-test", "lyrics-test", DateTimeOffset.UtcNow.AddMinutes(1), default);

    private sealed class Handler(Func<Uri, (HttpStatusCode Status, string Body)> response) : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uris.Add(request.RequestUri!);
            var (status, body) = response(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(body) });
        }
    }
}
