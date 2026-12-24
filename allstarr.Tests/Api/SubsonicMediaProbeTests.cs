using System.Net;
using System.Net.Http.Headers;
using System.Text;
using allstarr.Core.Playlists.Targets;
using allstarr.Models.Settings;
using allstarr.Services.Subsonic;

namespace allstarr.Tests;

public sealed class SubsonicMediaProbeTests
{
    private const string OneSong = """{"subsonic-response":{"status":"ok","randomSongs":{"song":[{"id":"bare"},{"id":"song-1","coverArt":"al-1"}]}}}""";
    private const string Refusal = """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Wrong username or password"}}}""";

    [Fact]
    public async Task AServerThatPlaysPasses()
    {
        var server = new Server { Songs = OneSong };

        var result = await server.CheckAsync();

        Assert.True(result.Success);
        Assert.Equal("Song details, artwork and playback all work through Allstarr.", result.Message);
        Assert.Equal(["getRandomSongs", "getCoverArt", "stream"], server.Asked.Select(item => item.Endpoint));
        Assert.Contains("id=al-1", server.Asked[1].Form, StringComparison.Ordinal);
        Assert.Contains("id=song-1", server.Asked[2].Form, StringComparison.Ordinal);
        Assert.All(server.Asked, item => Assert.Contains("u=listener", item.Form, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusalSentAsANormalAnswerIsNoSong()
    {
        Assert.Equal("stream_probe_failed", (await new Server { Songs = OneSong, Audio = null }.CheckAsync()).Code);
        Assert.Equal("artwork_probe_failed", (await new Server { Songs = OneSong, Cover = null }.CheckAsync()).Code);
        Assert.Equal("sign_in_refused", (await new Server { Songs = Refusal }.CheckAsync()).Code);
    }

    [Fact]
    public async Task ANewServerWithoutMusicIsSaidToBeEmpty() =>
        Assert.Equal("no_songs", (await new Server { Songs = """{"subsonic-response":{"status":"ok","randomSongs":{}}}""" }.CheckAsync()).Code);

    [Fact]
    public async Task WithoutASavedSignInItSaysWhereToAllowOne()
    {
        var server = new Server { Songs = OneSong, Allowed = false };

        var result = await server.CheckAsync();

        Assert.Equal("access_not_allowed", result.Code);
        Assert.Contains("Sources › Accounts", result.Message, StringComparison.Ordinal);
        Assert.Equal("ping", Assert.Single(server.Asked).Endpoint);
    }

    [Fact]
    public async Task AServerThatIsAwayIsSaidNotToAnswer()
    {
        Assert.Equal("server_unreachable", (await new Server { Songs = "<html>Not here</html>" }.CheckAsync()).Code);
        Assert.Equal("server_unreachable", (await new Server { Songs = OneSong, Away = true }.CheckAsync()).Code);
    }

    private sealed class Server : HttpMessageHandler, IBackendPlaylistAuthenticationResolver
    {
        public required string Songs { get; init; }
        public string? Audio { get; init; } = "audio/flac";
        public string? Cover { get; init; } = "image/jpeg";
        public bool Allowed { get; init; } = true;
        public bool Away { get; init; }
        public List<(string Endpoint, string Form)> Asked { get; } = [];

        public async Task<SubsonicMediaProbeResult> CheckAsync()
        {
            using var client = new HttpClient(this, disposeHandler: false);
            return await new SubsonicMediaProbe(client, new SubsonicSettings { Url = "https://navidrome.example.test" }, this).CheckAsync("primary", "listener", default);
        }

        public ValueTask<BackendPlaylistAuthentication> ResolveAsync(BackendPlaylistTargetContext context, CancellationToken cancellationToken) => Allowed
            ? ValueTask.FromResult(new BackendPlaylistAuthentication(new Dictionary<string, string>(), [new("u", context.VerifiedPrincipalId), new("p", "secret")]))
            : throw new UnauthorizedAccessException("This listener has not allowed Subsonic access.");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Away) throw new HttpRequestException("Connection refused");
            var endpoint = Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            Asked.Add((endpoint, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return endpoint switch
            {
                "getCoverArt" => Media(Cover),
                "stream" => Media(Audio),
                "ping" => Json(Refusal),
                _ => Json(Songs)
            };
        }

        private static HttpResponseMessage Media(string? type)
        {
            if (type == null) return Json(Refusal);
            var content = new ByteArrayContent([1, 2, 3, 4]);
            content.Headers.ContentType = new MediaTypeHeaderValue(type);
            return new(HttpStatusCode.OK) { Content = content };
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
