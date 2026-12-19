using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Models.Settings;

namespace allstarr.Tests;

public sealed class BackendConnectionVerifierTests
{
    [Fact]
    public async Task Jellyfin_VerifiesTheExactActivePrincipalAfterAuthentication()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("AuthenticateByName", StringComparison.Ordinal)
            ? Json(new { AccessToken = "private-token-fixture", User = new { Id = "principal-fixture" } })
            : Json(new { Id = "principal-fixture", Name = "Administrator", Policy = new { IsAdministrator = true, IsDisabled = false } }));
        var factory = new Clients(handler);
        var identity = await new BackendConnectionVerifier(factory).VerifyAsync(BackendType.Jellyfin,
            "http://backend.test", "administrator", "private-password-fixture", default);
        Assert.NotNull(identity);
        Assert.True(identity.IsAdministrator);
        Assert.Equal("principal-fixture", identity.UserId);
        Assert.Equal("private-token-fixture", identity.AccessToken);
        Assert.Equal(BackendConnectionVerifier.HttpClientName, factory.Name);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("POST", handler.Requests[0].Method);
        Assert.Equal("GET", handler.Requests[1].Method);
        Assert.Contains("private-password-fixture", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("private-token-fixture", handler.Requests[1].Authorization, StringComparison.Ordinal);
        Assert.All(handler.Requests, request => Assert.DoesNotContain("private-", request.Address, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Jellyfin_RejectsDisabledOrDifferentPrincipals(bool disabled, bool different)
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("AuthenticateByName", StringComparison.Ordinal)
            ? Json(new { AccessToken = "private-token-fixture", User = new { Id = "principal-fixture" } })
            : Json(new { Id = different ? "other-principal" : "principal-fixture", Name = "Administrator", Policy = new { IsAdministrator = true, IsDisabled = disabled } }));
        Assert.Null(await new BackendConnectionVerifier(new Clients(handler)).VerifyAsync(BackendType.Jellyfin,
            "http://backend.test", "administrator", "private-password-fixture", default));
        // The session that sign-in opened is never used, so it is signed out at once.
        var logout = handler.Requests[^1];
        Assert.Equal(("POST", "http://backend.test/Sessions/Logout"), (logout.Method, logout.Address));
        Assert.Contains("private-token-fixture", logout.Authorization, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Jellyfin_EndSessionSignsOutTheVerifiedToken_AndIgnoresAnUnreachableServer()
    {
        var handler = new Handler(_ => new(HttpStatusCode.NoContent));
        var verified = new allstarr.Services.Admin.AdminOidcBackendUser("principal-fixture", "Administrator", true, "private-token-fixture");
        await new BackendConnectionVerifier(new Clients(handler)).EndSessionAsync(BackendType.Jellyfin, "http://backend.test", verified, default);
        var logout = Assert.Single(handler.Requests);
        Assert.Equal(("POST", "http://backend.test/Sessions/Logout"), (logout.Method, logout.Address));
        Assert.Contains("private-token-fixture", logout.Authorization, StringComparison.Ordinal);

        // Subsonic has no session to end; a server that is gone leaves nothing to do.
        await new BackendConnectionVerifier(new Clients(handler)).EndSessionAsync(BackendType.Subsonic, "http://backend.test", verified, default);
        Assert.Single(handler.Requests);
        var unreachable = new Handler(_ => throw new HttpRequestException("unreachable fixture"));
        await new BackendConnectionVerifier(new Clients(unreachable)).EndSessionAsync(BackendType.Jellyfin, "http://backend.test", verified, default);
        Assert.Single(unreachable.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Subsonic_UsesVerifiedBackendRolesAndKeepsCredentialsOutOfTheAddress(bool administrator)
    {
        var handler = new Handler(_ => Json(new Dictionary<string, object>
        {
            ["subsonic-response"] = new { status = "ok", user = new { username = "admin-fixture", adminRole = administrator } }
        }));
        var result = await new BackendConnectionVerifier(new Clients(handler)).VerifyAsync(BackendType.Subsonic,
            "http://backend.test", "admin-fixture", "private-password-fixture", default);
        Assert.NotNull(result);
        Assert.Equal(administrator, result.IsAdministrator);
        Assert.Equal("", result.AccessToken);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://backend.test/rest/getUser.view", request.Address);
        Assert.Contains("p=private-password-fixture", request.Body, StringComparison.Ordinal);
        Assert.Contains("username=admin-fixture", request.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failed", "admin-fixture")]
    [InlineData("ok", "other-principal")]
    public async Task Subsonic_RejectsFailedOrUnrelatedAuthentication(string status, string username)
    {
        var handler = new Handler(_ => Json(new Dictionary<string, object>
        {
            ["subsonic-response"] = new { status, user = new { username, adminRole = true } }
        }));
        Assert.Null(await new BackendConnectionVerifier(new Clients(handler)).VerifyAsync(BackendType.Subsonic,
            "http://backend.test", "admin-fixture", "private-password-fixture", default));
    }

    [Fact]
    public async Task Playlists_AreReadWithTheGivenKeyAndOnlyTheExactNameIsAskedAboutWriteAccess()
    {
        object[] playlists =
        [
            new { Id = "jf-exact", Name = "Discover Weekly" },
            new { Id = "jf-near", Name = "Discover Weekly (old)" },
            new { Id = "", Name = "Discover Weekly" }
        ];
        var handler = new Handler(request => request.Method == HttpMethod.Post
            ? new(HttpStatusCode.NoContent)
            : Json(new { Items = playlists }));
        var found = await new BackendConnectionVerifier(new Clients(handler)).FindPlaylistsAsync(
            "http://backend.test", "admin-fixture", "private-service-key", "Discover Weekly", default);
        Assert.NotNull(found);
        Assert.Equal(new[] { ("jf-exact", true), ("jf-near", false) }, found.Select(item => (item.BackendPlaylistId, item.Writable)).ToArray());
        Assert.Equal(2, handler.Requests.Count);
        Assert.StartsWith("http://backend.test/Items?userId=admin-fixture&IncludeItemTypes=Playlist", handler.Requests[0].Address, StringComparison.Ordinal);
        Assert.Contains("SearchTerm=Discover", handler.Requests[0].Address, StringComparison.Ordinal);
        Assert.Equal(("POST", "http://backend.test/Playlists/jf-exact/Items?UserId=admin-fixture"),
            (handler.Requests[1].Method, handler.Requests[1].Address));
        Assert.Equal("", handler.Requests[1].Body);
        Assert.All(handler.Requests, request =>
        {
            Assert.Contains("private-service-key", request.Authorization, StringComparison.Ordinal);
            Assert.DoesNotContain("private-service-key", request.Address, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Playlists_ThatCannotBeReadAreNotGuessed(HttpStatusCode status)
    {
        var handler = new Handler(_ => new(status));
        Assert.Null(await new BackendConnectionVerifier(new Clients(handler)).FindPlaylistsAsync(
            "http://backend.test", "admin-fixture", "private-service-key", "Discover Weekly", default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AuthenticationFailureNeverAttemptsTheIdentityRead()
    {
        var handler = new Handler(_ => new(HttpStatusCode.Unauthorized));
        Assert.Null(await new BackendConnectionVerifier(new Clients(handler)).VerifyAsync(BackendType.Jellyfin,
            "http://backend.test", "admin-fixture", "private-password-fixture", default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task VerificationRejectsOversizedResponses()
    {
        var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 1024 * 1024 + 1)) });
        await Assert.ThrowsAsync<HttpRequestException>(() => new BackendConnectionVerifier(new Clients(handler)).VerifyAsync(
            BackendType.Jellyfin, "http://backend.test", "admin-fixture", "private-password-fixture", default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task ServiceAccess_RequiresTheExactActiveAdministrator(bool administrator, bool disabled, bool wrongUser, bool expected)
    {
        var handler = new Handler(_ => Json(new
        {
            Id = wrongUser ? "other-fixture" : "admin-fixture",
            Name = "Administrator",
            Policy = new { IsAdministrator = administrator, IsDisabled = disabled }
        }));
        var result = await new BackendConnectionVerifier(new Clients(handler)).VerifyServiceAsync(
            "http://backend.test", "admin-fixture", "private-service-key", default);
        Assert.Equal(expected, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://backend.test/Users/admin-fixture", request.Address);
        Assert.Contains("private-service-key", request.Authorization, StringComparison.Ordinal);
        Assert.DoesNotContain("private-service-key", request.Address, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task UserToken_RequiresTheCurrentActiveAdministrator(bool administrator, bool disabled, bool wrongUser, bool expected)
    {
        var handler = new Handler(_ => Json(new
        {
            Id = wrongUser ? "other-fixture" : "admin-fixture",
            Name = "Administrator",
            Policy = new { IsAdministrator = administrator, IsDisabled = disabled }
        }));
        var result = await new BackendConnectionVerifier(new Clients(handler)).VerifyUserTokenAsync(
            "http://backend.test", "admin-fixture", "private-user-token", default);
        Assert.Equal(expected, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://backend.test/Users/Me", request.Address);
        Assert.Equal("MediaBrowser Token=\"private-user-token\"", request.Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task UserToken_RejectsServerKeysWithoutACurrentUser(HttpStatusCode status)
    {
        var handler = new Handler(_ => new(status));
        Assert.False(await new BackendConnectionVerifier(new Clients(handler)).VerifyUserTokenAsync(
            "http://backend.test", "admin-fixture", "private-server-key", default));
        Assert.Equal("http://backend.test/Users/Me", Assert.Single(handler.Requests).Address);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private sealed record Request(string Method, string Address, string Body, string Authorization);
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public List<Request> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(new(request.Method.Method, request.RequestUri!.AbsoluteUri,
                request.Content == null ? "" : await request.Content.ReadAsStringAsync(token), request.Headers.Authorization?.ToString() ?? ""));
            return response(request);
        }
    }
    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public string? Name { get; private set; }
        public HttpClient CreateClient(string name) { Name = name; return new(handler, false); }
    }
}
