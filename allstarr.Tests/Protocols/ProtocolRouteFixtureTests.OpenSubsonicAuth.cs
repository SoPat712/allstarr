using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

// OpenSubsonic apiKeyAuthentication: apiKey replaces u/p/t/s, a username alongside it is error 43
// ("Multiple conflicting authentication mechanisms provided"), and a key the server rejects is error 44 ("Invalid API key").
public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("u=fixture-user")]
    [InlineData("p=secret")]
    [InlineData("t=token-hash&s=token-salt")]
    public async Task SubsonicApiKey_WithAnyOtherCredentialIsErrorFortyThreeBeforeTheBackend(string other)
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            observed.Add(request.RequestUri!.PathAndQuery);
            return Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/rest/getAlbumList2.view?apiKey=valid-key&{other}&v=1.16.1&c=fixture&f=json&type=newest");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var error = body.RootElement.GetProperty("subsonic-response").GetProperty("error");
        Assert.Equal(43, error.GetProperty("code").GetInt32());
        Assert.Equal("failed", body.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        Assert.Empty(observed);
    }

    [Fact]
    public async Task SubsonicApiKey_RejectedKeyReturnsTheBackendsInvalidKeyError()
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            observed.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri!.AbsolutePath == "/rest/ping.view"
                ? Json(StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"failed","version":"1.16.1","openSubsonic":true,"error":{"code":44,"message":"Invalid API key."}}}""")
                : throw new InvalidOperationException("A rejected key must not reach any other endpoint.");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/getAlbumList2.view?apiKey=revoked-key&v=1.16.1&c=fixture&f=json&type=newest");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(44, body.RootElement.GetProperty("subsonic-response").GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(["/rest/ping.view"], observed);
    }

    [Fact]
    public async Task SubsonicApiKey_TokenInfoAnswersWithTheKeysUser()
    {
        using var factory = new ProtocolFactory("Subsonic", request => request.RequestUri!.AbsolutePath switch
        {
            "/rest/ping.view" => Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""),
            "/rest/tokenInfo.view" => Json(StatusCodes.Status200OK,
                """{"subsonic-response":{"status":"ok","version":"1.16.1","type":"Fixture","serverVersion":"0.1.3","openSubsonic":true,"tokenInfo":{"username":"fixture-user"}}}"""),
            _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/tokenInfo.view?apiKey=valid-key&v=1.16.1&c=fixture&f=json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("fixture-user", body.RootElement.GetProperty("subsonic-response").GetProperty("tokenInfo")
            .GetProperty("username").GetString());
    }
}
