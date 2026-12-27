using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Enrichment;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Tests.Matching;

public sealed class JellyfinSongPlaylistsTests
{
    [Fact]
    public async Task ASongGoesBackToItsPlacesInEveryListenersPlaylists()
    {
        var jellyfin = new Jellyfin();
        var playlists = new JellyfinSongPlaylists(new HttpClient(jellyfin), new() { Url = "http://media.test", ApiKey = "key" });

        var places = await playlists.FindAsync("old", default);

        Assert.Equal(["shared ada,ben 1", "twice ben 0,2"],
            places.Select(item => $"{item.PlaylistId} {string.Join(',', item.UserIds)} {string.Join(',', item.Positions)}"));

        foreach (var songs in jellyfin.Playlists.Values) songs.RemoveAll(id => id == "old");
        jellyfin.Playlists.Remove("gone");
        await playlists.PutAsync("new", [.. places, new("gone", ["ada"], [0])], default);
        // A second try, as after a lost answer, changes nothing.
        await playlists.PutAsync("new", places, default);

        Assert.Equal(["a", "new", "b"], jellyfin.Playlists["shared"]);
        Assert.Equal(["new", "a", "new"], jellyfin.Playlists["twice"]);
        Assert.Equal(["a"], jellyfin.Playlists["other"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task AServerThatDoesNotAnswerIsNotASongInNoPlaylists(HttpStatusCode status)
    {
        var playlists = new JellyfinSongPlaylists(new HttpClient(new Jellyfin { Status = status }), new() { Url = "http://media.test", ApiKey = "key" });

        await Assert.ThrowsAsync<HttpRequestException>(() => playlists.FindAsync("old", default));
        await Assert.ThrowsAsync<HttpRequestException>(() => playlists.PutAsync("new", [new("shared", ["ada"], [0])], default));
    }

    private sealed class Jellyfin : HttpMessageHandler
    {
        public HttpStatusCode? Status { get; init; }
        public Dictionary<string, List<string>> Playlists { get; } = new()
        {
            ["shared"] = ["a", "old", "b"],
            ["other"] = ["a"],
            ["twice"] = ["old", "a", "old"]
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status));
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var path = request.RequestUri.AbsolutePath.Trim('/').Split('/');
            if (path[0] == "Users") return Answer(Items("ada", "ben"));
            // One playlist is shared, and only its owner may change it; the two others are one listener's own.
            if (path[0] == "Items") return Answer(new { Items = Items(query["userId"] == "ada" ? ["shared"] : ["shared", "other", "twice"]) });
            if (!Playlists.TryGetValue(path[1], out var songs)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.Method == HttpMethod.Get) return Answer(new { Items = Items([.. songs]) });
            if (path[1] == "shared" && query["userId"] == "ada") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            songs.Insert(int.Parse(query["position"].ToString()), query["ids"].ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }

        private static object[] Items(params string[] ids) => [.. ids.Select(id => new { Id = id })];

        private static Task<HttpResponseMessage> Answer(object value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") });
    }
}
