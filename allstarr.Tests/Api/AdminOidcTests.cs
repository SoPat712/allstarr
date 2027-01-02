using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Middleware;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace allstarr.Tests;

public sealed class AdminOidcTests
{
    [Theory]
    [InlineData("https://admin.test/callback?code=private-code&state=private-state")]
    [InlineData("?code=private-code&state=private-state")]
    [InlineData("nonce=private-nonce")]
    [InlineData("code_verifier=private-verifier")]
    [InlineData("client_secret=private-client-secret")]
    [InlineData("?Limit=20&access_token=private-token")]
    [InlineData("accessToken: private-token")]
    [InlineData("Authorization: Bearer private-token")]
    public void CallbackSecretsAreRedacted(string value)
    {
        var sanitized = allstarr.Core.Operations.SafeOperationalText.Sanitize(value);
        Assert.DoesNotContain("private-", sanitized);
    }

    [Theory]
    [InlineData("http://idp.test", "https://admin.test/allstarr")]
    [InlineData("https://idp.test", "http://admin.test/allstarr")]
    [InlineData("http://user@identity.lan", "http://localhost/allstarr")]
    [InlineData("http://identity.lan?query=value", "http://localhost/allstarr")]
    [InlineData("http://identity.lan#fragment", "http://localhost/allstarr")]
    [InlineData("https://idp.test", "https://admin.test/wrong")]
    [InlineData("https://idp.test", "https://admin.test/allstarr?redirect=elsewhere")]
    [InlineData("https://idp.test", "https://user@admin.test/allstarr")]
    [InlineData("http://identity.lan", "http://localhost/allstarr#fragment")]
    public void InvalidConfigurationFailsClosed(string authority, string publicUrl)
    {
        var options = new AdminOidcOptions
        {
            Enabled = true,
            Authority = authority,
            PublicUrl = publicUrl,
            ClientId = "app",
            ClientSecret = "fixture"
        };
        Assert.Throws<InvalidOperationException>(() => options.Validate("/allstarr"));
    }

    [Fact]
    public void DisabledOidcDoesNotRequireConfiguration() => new AdminOidcOptions().Validate("");

    [Fact]
    public void IdentityUsesIssuerSubjectAndClient_NotEmailOrRoles()
    {
        static ClaimsPrincipal Identity(string issuer, string subject, string email) => new(new ClaimsIdentity(
            [new("iss", issuer), new("sub", subject), new("email", email), new(ClaimTypes.Role, "admin")], "oidc"));
        var key = AdminOidcLinks.IdentityKey(Identity("one", "alice", "same@test"), "app");
        Assert.Equal(key, AdminOidcLinks.IdentityKey(Identity("one", "alice", "changed@test"), "app"));
        Assert.NotEqual(key, AdminOidcLinks.IdentityKey(Identity("two", "alice", "same@test"), "app"));
        Assert.NotEqual(key, AdminOidcLinks.IdentityKey(Identity("one", "bob", "same@test"), "app"));
        Assert.NotEqual(key, AdminOidcLinks.IdentityKey(Identity("one", "alice", "same@test"), "other-app"));
        Assert.Null(AdminOidcLinks.IdentityKey(new ClaimsPrincipal(new ClaimsIdentity([new("iss", "one"), new("sub", "alice")])), "app"));
    }

    [Theory]
    [InlineData("", "none", false)]
    [InlineData("/allstarr", "none", false)]
    [InlineData("/allstarr", "signature", false)]
    [InlineData("/allstarr", "issuer", false)]
    [InlineData("/allstarr", "audience", false)]
    [InlineData("/allstarr", "nonce", false)]
    [InlineData("/allstarr", "state", false)]
    [InlineData("/allstarr", "cookie", false)]
    [InlineData("", "none", true)]
    [InlineData("/allstarr", "none", true)]
    [InlineData("", "secret", false)]
    [InlineData("", "secret", true)]
    [InlineData("/allstarr", "wrong-secret", false)]
    // A token for another client: named as the authorized party, or sharing the audience without saying who it is for.
    [InlineData("", "azp", false)]
    [InlineData("", "multi-aud", false)]
    [InlineData("", "multi-aud-azp", false)]
    // The identity provider's own error, and a callback played back after it already worked.
    [InlineData("/allstarr", "idp-error", false)]
    [InlineData("", "replay", false)]
    [InlineData("/allstarr", "replay", true)]
    public async Task AuthorizationCodeFlowVerifiesTokenAndPreservesPrefix(string prefix, string failure, bool privateHttp)
    {
        var authority = privateHttp ? "http://identity.lan" : "https://idp.test";
        var publicUrl = (privateHttp ? "http://192.168.1.50:5275" : "https://admin.test") + prefix;
        using var signingRsa = RSA.Create(2048);
        using var wrongRsa = RSA.Create(2048);
        var key = new RsaSecurityKey(signingRsa) { KeyId = "fixture" };
        var tokenKey = failure == "signature" ? new RsaSecurityKey(wrongRsa) { KeyId = "fixture" } : key;
        string? nonce = null;
        const string secret = "fixture-secret-long-enough-for-hmac-sha256";
        var signing = failure switch
        {
            "secret" => new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256),
            "wrong-secret" => new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret + "-other")), SecurityAlgorithms.HmacSha256),
            _ => new SigningCredentials(tokenKey, SecurityAlgorithms.RsaSha256)
        };
        var backchannel = new TokenHandler(() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = failure == "issuer" ? "https://wrong-issuer.test" : authority,
            Audience = failure switch
            {
                "audience" => "other-application",
                "multi-aud" or "multi-aud-azp" => null,
                _ => "allstarr-test"
            },
            Expires = DateTime.UtcNow.AddMinutes(5),
            IssuedAt = DateTime.UtcNow,
            Claims = TokenClaims(failure, nonce!),
            SigningCredentials = signing
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Admin:BasePath"] = prefix,
            ["Admin:Oidc:Enabled"] = "true",
            ["Admin:Oidc:Authority"] = authority,
            ["Admin:Oidc:PublicUrl"] = publicUrl,
            ["Admin:Oidc:ClientId"] = "allstarr-test",
            ["Admin:Oidc:ClientSecret"] = secret
        }).Build();
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services =>
        {
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton<AdminBasePath>();
            services.AddAdminOidc(config);
            services.Configure<OpenIdConnectOptions>(AdminOidcOptions.Scheme, options =>
            {
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = authority,
                    AuthorizationEndpoint = authority + "/authorize",
                    TokenEndpoint = authority + "/token"
                };
                options.Configuration.SigningKeys.Add(key);
                options.Backchannel = new HttpClient(backchannel);
            });
        }).Configure(app =>
        {
            app.Use((context, next) =>
            {
                context.Connection.LocalPort = context.Request.Headers.ContainsKey("X-Test-Native-Port") ? 8080 : 5275;
                return next(context);
            });
            app.UseMiddleware<AdminBasePathMiddleware>();
            app.UseAuthentication();
            app.Run(async context =>
            {
                if (context.Connection.LocalPort == 8080) await context.Response.WriteAsync("native");
                else if (context.Request.Path == "/login")
                    await context.ChallengeAsync(AdminOidcOptions.Scheme, new AuthenticationProperties { RedirectUri = prefix + "/complete" });
                else
                {
                    var pending = await context.AuthenticateAsync(AdminOidcOptions.PendingScheme);
                    await context.Response.WriteAsJsonAsync(new
                    {
                        authenticated = pending.Succeeded,
                        claims = pending.Principal?.Claims.Select(claim => claim.Type).ToArray(),
                        tokens = pending.Properties?.GetTokens().Count(),
                        expires = pending.Properties?.ExpiresUtc
                    });
                }
            });
        })).StartAsync();
        using var client = host.GetTestClient();
        client.BaseAddress = new Uri(privateHttp ? "http://untrusted-host.test" : "https://untrusted-host.test");
        using var nativeRequest = new HttpRequestMessage(HttpMethod.Get, AdminOidcOptions.CallbackPath + "?code=ignored&state=ignored");
        nativeRequest.Headers.Add("X-Test-Native-Port", "true");
        using var nativeResponse = await client.SendAsync(nativeRequest);
        Assert.Equal(HttpStatusCode.OK, nativeResponse.StatusCode);
        Assert.Equal("native", await nativeResponse.Content.ReadAsStringAsync());
        Assert.False(nativeResponse.Headers.Contains("Set-Cookie"));
        using var challenge = await client.GetAsync(prefix + "/login");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var parameters = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        Assert.Equal("code", parameters["response_type"]);
        Assert.Equal("S256", parameters["code_challenge_method"]);
        Assert.Equal(publicUrl + AdminOidcOptions.CallbackPath, parameters["redirect_uri"]);
        nonce = parameters["nonce"];
        var cookies = challenge.Headers.GetValues("Set-Cookie").ToArray();
        Assert.All(cookies, cookie => Assert.Contains("path=" + prefix + AdminOidcOptions.CallbackPath, cookie));
        Assert.All(cookies, cookie =>
        {
            Assert.Equal(!privateHttp, cookie.Contains("; secure", StringComparison.Ordinal));
            Assert.Contains(privateHttp ? "samesite=lax" : "samesite=none", cookie);
        });
        HttpRequestMessage Callback()
        {
            var query = failure == "idp-error"
                ? new Dictionary<string, string?>
                {
                    ["error"] = "access_denied",
                    ["error_description"] = "private-detail",
                    ["state"] = parameters["state"]
                }
                : new Dictionary<string, string?>
                {
                    ["code"] = "fixture-code",
                    ["state"] = failure == "state" ? "invalid-state" : parameters["state"]
                };
            var message = new HttpRequestMessage(HttpMethod.Get, QueryHelpers.AddQueryString(prefix + AdminOidcOptions.CallbackPath, query));
            if (failure != "cookie") message.Headers.Add("Cookie", string.Join("; ", cookies.Select(cookie => cookie.Split(';')[0])));
            return message;
        }
        using var callback = Callback();
        using var response = await client.SendAsync(callback);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        if (failure == "replay")
        {
            Assert.Equal(prefix + "/complete", response.Headers.Location!.ToString());
            // The same answer again, cookies and all, as someone who copied it would send it.
            using var replay = Callback();
            using var replayed = await client.SendAsync(replay);
            Assert.Equal(HttpStatusCode.Redirect, replayed.StatusCode);
            Assert.EndsWith("/?oidc=failed", replayed.Headers.Location!.ToString());
            Assert.DoesNotContain(replayed.Headers.TryGetValues("Set-Cookie", out var replayCookies) ? replayCookies : [],
                cookie => cookie.StartsWith("allstarr_oidc_pending=", StringComparison.Ordinal));
            return;
        }
        if (failure is not ("none" or "secret" or "multi-aud-azp"))
        {
            Assert.EndsWith("/?oidc=failed", response.Headers.Location!.ToString());
            Assert.DoesNotContain("private", response.Headers.Location!.ToString());
            Assert.DoesNotContain("access_denied", response.Headers.Location!.ToString());
            Assert.DoesNotContain(response.Headers.TryGetValues("Set-Cookie", out var failedCookies) ? failedCookies : [],
                cookie => cookie.StartsWith("allstarr_oidc_pending=", StringComparison.Ordinal));
            return;
        }
        Assert.Equal(prefix + "/complete", response.Headers.Location!.ToString());
        var pendingCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("allstarr_oidc_pending=", StringComparison.Ordinal));
        Assert.Equal(!privateHttp, pendingCookie.Contains("; secure", StringComparison.Ordinal));
        Assert.Contains("samesite=lax", pendingCookie);
        Assert.Contains("httponly", pendingCookie);
        using var complete = new HttpRequestMessage(HttpMethod.Get, prefix + "/complete");
        complete.Headers.Add("Cookie", pendingCookie.Split(';')[0]);
        using var completeResponse = await client.SendAsync(complete);
        using var result = JsonDocument.Parse(await completeResponse.Content.ReadAsStringAsync());
        Assert.True(result.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal(new[] { "iss", "sub" }, result.RootElement.GetProperty("claims").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(0, result.RootElement.GetProperty("tokens").GetInt32());
        Assert.InRange(result.RootElement.GetProperty("expires").GetDateTimeOffset(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Contains("code_verifier=", backchannel.RequestBody);
        Assert.Equal(publicUrl + AdminOidcOptions.CallbackPath, QueryHelpers.ParseQuery(backchannel.RequestBody)["redirect_uri"]);
    }

    private static Dictionary<string, object> TokenClaims(string failure, string nonce)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = "subject-1",
            ["nonce"] = failure == "nonce" ? "wrong-nonce" : nonce,
            ["email"] = "not-an-identity@test",
            ["role"] = "admin"
        };
        if (failure is "multi-aud" or "multi-aud-azp") claims["aud"] = new[] { "allstarr-test", "other-application" };
        if (failure == "azp") claims["azp"] = "other-application";
        if (failure == "multi-aud-azp") claims["azp"] = "allstarr-test";
        return claims;
    }

    [Theory]
    [InlineData(new[] { "allstarr-test" }, null, true)]
    [InlineData(new[] { "allstarr-test" }, "allstarr-test", true)]
    [InlineData(new[] { "allstarr-test" }, "other-application", false)]
    [InlineData(new[] { "allstarr-test", "other-application" }, null, false)]
    [InlineData(new[] { "allstarr-test", "other-application" }, "allstarr-test", true)]
    [InlineData(new[] { "other-application" }, "allstarr-test", false)]
    public void OnlyTokensIssuedToThisClientAreAccepted(string[] audiences, string? authorizedParty, bool accepted)
    {
        var claims = audiences.Select(audience => new Claim("aud", audience)).ToList();
        if (authorizedParty != null) claims.Add(new("azp", authorizedParty));
        Assert.Equal(accepted, AdminOidcRegistration.IssuedToThisClient(new(new ClaimsIdentity(claims, "oidc")), "allstarr-test"));
    }

    [Fact]
    public void ASignInAnswerIsUsedOnce()
    {
        var guard = new AdminOidcReplayGuard(TimeProvider.System);
        Assert.True(guard.TryUse("https://idp.test", "nonce-1"));
        Assert.False(guard.TryUse("https://idp.test", "nonce-1"));
        Assert.True(guard.TryUse("https://idp.test", "nonce-2"));
        Assert.True(guard.TryUse("https://other-idp.test", "nonce-1"));
    }

    private sealed class TokenHandler(Func<string> token) : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { access_token = "unused", token_type = "Bearer", id_token = token() }), Encoding.UTF8, "application/json")
            };
        }
    }
}
