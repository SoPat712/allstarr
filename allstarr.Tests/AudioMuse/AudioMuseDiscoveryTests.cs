using System.Net;
using System.Text.Json;
using static allstarr.Tests.AudioMuseTests;

namespace allstarr.Tests;

public sealed class AudioMuseDiscoveryTests
{
    private const string Servers = "{\"servers\":[{\"server_id\":\"home\",\"server_type\":\"jellyfin\",\"creds\":{\"url\":\"http://backend.example:8096\"}}]}";
    private const string Models = "{\"server_id\":\"home\",\"models\":{\"musicnn\":{\"enabled\":true,\"local\":{\"count\":20,\"total\":20}}}}";

    [Fact]
    public async Task Neighbors_drop_foreign_ids_keep_their_order_and_use_library_metadata()
    {
        await using var f = await ReadyAsync();
        await AddAsync(f, Track("seed"), Track("1"), Track("2"));
        var hidden = Track("hidden");
        hidden.BackendLibraryId = "restricted";
        var foreign = Track("foreign");
        foreign.BackendInstanceId = "other";
        await AddAsync(f, hidden, foreign);
        var original = f.Respond;
        f.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/similar_tracks" when r.RequestUri.Query.Contains("eliminate_duplicates=true", StringComparison.Ordinal) => Fixture.Json("[{\"item_id\":\"hidden\"}]"),
            "/api/similar_tracks" => Fixture.Json("[{\"item_id\":\"hidden\",\"title\":\"restricted title\"},{\"item_id\":\"foreign\"},{\"item_id\":\"fp_internal\"},{\"item_id\":\"seed\"},{\"item_id\":\"2\",\"title\":\"upstream title\"},{\"item_id\":\"1\"}]"),
            _ => original(r)
        };
        var similar = await f.Discovery.MixSimilarAsync(f.Context, "seed", default);
        Assert.Equal(new[] { "seed", "2", "1" }, similar.Select(t => t.BackendItemId));
        Assert.All(similar, t => Assert.StartsWith("Library ", t.Title));
        Assert.All(f.Requests.Where(p => p.StartsWith("/api/models", StringComparison.Ordinal) ||
            p.StartsWith("/external/get_embedding", StringComparison.Ordinal) || p.StartsWith("/api/similar_tracks", StringComparison.Ordinal)),
            p => Assert.Contains("server=home", p));
    }

    [Theory]
    [InlineData("unreachable", "not_reachable")]
    [InlineData("auth", "key_rejected")]
    [InlineData("binding", "not_linked")]
    [InlineData("missing_api", "not_set_up")]
    [InlineData("malformed", "not_set_up")]
    [InlineData("ambiguous", "not_linked")]
    [InlineData("old", "unsupported_version")]
    [InlineData("next_major", "unsupported_version")]
    [InlineData("newer", null)]
    [InlineData("models", "not_set_up")]
    [InlineData("empty", "too_little_analyzed_music")]
    public async Task Status_explains_unavailability(string failure, string? reason)
    {
        await using var f = await ReadyAsync();
        var original = f.Respond;
        f.Respond = r => (failure, r.RequestUri!.AbsolutePath) switch
        {
            ("unreachable", _) => throw new HttpRequestException("private-fixture-key"),
            ("missing_api", "/api/version") => Fixture.Json("{}", HttpStatusCode.NotFound),
            ("malformed", "/api/version") => Fixture.Json("not json"),
            ("auth", "/api/version") => Fixture.Json("private-fixture-key", HttpStatusCode.Unauthorized),
            ("binding", "/api/servers") => Fixture.Json(Servers.Replace("jellyfin", "navidrome", StringComparison.Ordinal)),
            ("ambiguous", "/api/servers") => Fixture.Json(Servers.Replace("}]}", "},{\"server_id\":\"second\",\"server_type\":\"jellyfin\",\"creds\":{\"url\":\"http://backend.example:8096\"}}]}")),
            ("models", "/api/models") => Fixture.Json("{\"models\":[]}"),
            ("old", "/api/version") => Fixture.Json("{\"app_version\":\"v3.6.3\"}"),
            ("next_major", "/api/version") => Fixture.Json("{\"app_version\":\"v4.0.0\"}"),
            ("newer", "/api/version") => Fixture.Json("{\"app_version\":\"v3.7.1\"}"),
            ("empty", "/api/models") => Fixture.Json(Models.Replace("20", "0", StringComparison.Ordinal)),
            _ => original(r)
        };
        var result = await f.Discovery.StatusAsync(f.Context, default);
        Assert.Equal(reason, result.Reason);
        Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/external/get_embedding", "{}", HttpStatusCode.NotFound)]
    [InlineData("/api/similar_tracks", "{\"error_code\":3002}", HttpStatusCode.ServiceUnavailable)]
    [InlineData("/api/similar_tracks", "{\"error_code\":1004}", HttpStatusCode.NotFound)]
    public async Task Neighbors_stay_empty_when_the_song_or_the_index_is_missing(string path, string body, HttpStatusCode code)
    {
        await using var f = await ReadyAsync();
        await AddAsync(f, Track("seed"), Track("1"));
        var original = f.Respond;
        f.Respond = r => r.RequestUri!.AbsolutePath == path ? Fixture.Json(body, code)
            : r.RequestUri.AbsolutePath == "/api/similar_tracks" ? Fixture.Json("[{\"item_id\":\"1\"}]") : original(r);
        Assert.Empty(await f.Discovery.MixSimilarAsync(f.Context, "seed", default));
    }

    [Fact]
    public async Task Clean_only_drops_explicit_and_unknown_neighbors()
    {
        await using var f = await ReadyAsync();
        await AddAsync(f, Track("seed"), Track("clean"), Track("explicit"), Track("unknown"));
        await f.SetCleanOnlyAsync();
        var original = f.Respond;
        f.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/Items" => Fixture.Json("{\"Items\":[{\"Id\":\"seed\",\"Type\":\"Audio\",\"OfficialRating\":\"Clean\"},{\"Id\":\"clean\",\"Type\":\"Audio\",\"OfficialRating\":\"Edited\"},{\"Id\":\"explicit\",\"Type\":\"Audio\",\"OfficialRating\":\"Explicit\"},{\"Id\":\"unknown\",\"Type\":\"Audio\"}]}"),
            "/api/similar_tracks" => Fixture.Json("[{\"item_id\":\"clean\"},{\"item_id\":\"explicit\"},{\"item_id\":\"unknown\"}]"),
            _ => original(r)
        };
        Assert.Equal("clean", Assert.Single(await f.Discovery.MixSimilarAsync(f.Context, "seed", default)).BackendItemId);
    }

    [Fact]
    public async Task Status_uses_local_model_coverage_and_counts_accessible_library_separately()
    {
        await using var f = await ReadyAsync();
        var hidden = Track("hidden");
        hidden.BackendLibraryId = "restricted";
        await AddAsync(f, Enumerable.Range(0, 2942).Select(i => Track(i.ToString())).Append(hidden).ToArray());
        var original = f.Respond;
        f.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/servers" => Fixture.Json(Capture("servers")),
            "/api/models" => Fixture.Json(Capture("models")),
            "/external/get_embedding" => Fixture.Json("{}", HttpStatusCode.NotFound),
            _ => original(r)
        };
        var status = await f.Discovery.StatusAsync(f.Context, default);
        Assert.Null(status.Reason);
        Assert.Equal(2942, status.AccessibleLibrarySongs);
        Assert.Equal(1466, status.AnalyzedSongs);
        Assert.True(status.CoverageComplete);
        Assert.Equal("1,466 of your 2,942 library songs are analyzed", status.CoverageMessage);
        Assert.DoesNotContain(f.Requests, r => r.StartsWith("/external/get_embedding", StringComparison.Ordinal));
        Assert.Single(f.Requests, r => r.StartsWith("/api/models", StringComparison.Ordinal));
        Assert.Contains(f.Requests, r => r.Contains("server=ffc0b4a2c079e850cf329cdbaa2d465b", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_single_jellyfin_server_binds_without_credentials_in_the_payload()
    {
        await using var f = await ReadyAsync();
        await AddAsync(f, Track("indexed"));
        var original = f.Respond;
        var servers = System.Text.Json.Nodes.JsonNode.Parse(Capture("servers"))!;
        servers["servers"]![0]!.AsObject().Remove("creds");
        f.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/servers" => Fixture.Json(servers.ToJsonString()),
            "/api/models" => Fixture.Json(Capture("models")),
            _ => original(r)
        };
        Assert.Null((await f.Discovery.StatusAsync(f.Context, default)).Reason);
    }

    [Fact]
    public async Task Features_omit_songs_without_a_vector_or_a_score_and_ignore_placeholder_scores()
    {
        await using var f = await ReadyAsync();
        await AddAsync(f, Track("measured"), Track("placeholder"), Track("metadata"), Track("unscored"));
        var original = f.Respond;
        f.Respond = r => (r.RequestUri!.AbsolutePath, Id(r)) switch
        {
            ("/external/get_embedding", "metadata") => Fixture.Json("{\"item_id\":\"metadata\",\"embedding\":null}"),
            ("/external/get_score", "measured") => Fixture.Json("{\"item_id\":\"measured\",\"energy\":0.2,\"other_features\":\"relaxed:0.7,danceable:0.5,party:0.4\"}"),
            ("/external/get_score", "placeholder") => Fixture.Json("{\"item_id\":\"placeholder\",\"energy\":0.2,\"other_features\":\"danceable:0.00,aggressive:0.00,happy:0.00,party:0.00,relaxed:0.00,sad:0.00\"}"),
            ("/external/get_score", "unscored") => Fixture.Json("{\"energy\":0.2}"),
            _ => original(r)
        };
        var features = await f.Discovery.MixFeaturesAsync(f.Context, ["measured", "placeholder", "metadata", "unscored"], default);
        Assert.Equal(["measured", "placeholder"], features.Keys.Order());
        Assert.Equal((.2, .7, .5, .4), (features["measured"].Energy, features["measured"].Relaxed, features["measured"].Danceable, features["measured"].Party));
        Assert.Equal((.2, null, null, null), (features["placeholder"].Energy, features["placeholder"].Relaxed, features["placeholder"].Danceable, features["placeholder"].Party));
        Assert.DoesNotContain(f.Requests, r => r.StartsWith("/external/get_score?id=metadata", StringComparison.Ordinal));
    }

    private static string Id(HttpRequestMessage request) =>
        Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query).GetValueOrDefault("id").ToString();

    internal static async Task<Fixture> ReadyAsync()
    {
        var f = await Fixture.CreateAsync();
        await f.ConfigureAsync();
        f.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/health" => Fixture.Json("{\"status\":\"ok\"}"),
            "/api/version" => Fixture.Json("{\"app_version\":\"v3.6.4\"}"),
            "/api/servers" => Fixture.Json(Servers),
            "/api/models" => Fixture.Json(Models),
            "/external/get_embedding" => Fixture.Json(JsonSerializer.Serialize(new
            {
                item_id = Id(r),
                embedding = Enumerable.Repeat(.1, 200).ToArray()
            })),
            _ => Fixture.Json("[]")
        };
        return f;
    }

    internal static async Task AddAsync(Fixture f, params allstarr.Core.Storage.LibraryTrackRecord[] tracks)
    {
        await using var db = f.Factory.CreateDbContext();
        foreach (var track in tracks) track.OwnerUserId = f.Actor.AllstarrUserId!.Value;
        db.LibraryTracks.AddRange(tracks);
        await db.SaveChangesAsync();
    }
}
