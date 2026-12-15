using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Providers.Tidal;
using allstarr.Core.Secrets;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed partial class ProviderAccountsControllerTests
{
    [Fact]
    public async Task Tidal_CreateChecksThePastedSignInAndKeepsItWhenTheFormLeavesItBlank()
    {
        var tokens = new TidalTokenEndpoint();
        var (controller, _) = TidalController(tokens);
        using var input = JsonDocument.Parse("""{"refreshToken":"private-fixture-refresh","clientId":""}""");

        var created = Assert.IsType<CreatedAtActionResult>(await controller.Create(new() { ProviderId = "tidal", Secret = input.RootElement }));
        await using var db = await _factory.CreateDbContextAsync();
        var account = await db.ProviderAccounts.AsNoTracking().SingleAsync();
        using var blank = JsonDocument.Parse("""{"clientId":""}""");
        Assert.IsType<OkObjectResult>(await controller.ReplaceSecret(account.Id, new() { Secret = blank.RootElement }));

        using var lease = await _secretStore.OpenAsync((await db.ProviderAccounts.AsNoTracking().SingleAsync()).SecretReferenceId!.Value,
            new SecretAccessContext(_userId, $"provider-account:tidal:{account.Id:N}"));
        using var saved = JsonDocument.Parse(lease.Value);
        Assert.Equal("private-fixture-refresh", saved.RootElement.GetProperty("refreshToken").GetString());
        Assert.Equal("NO", saved.RootElement.GetProperty("countryCode").GetString());
        Assert.Equal(["private-fixture-refresh", "private-fixture-refresh"], tokens.RefreshTokens);
        Assert.DoesNotContain("private-fixture-refresh", JsonSerializer.Serialize(created.Value));
        Assert.DoesNotContain("private-fixture-refresh", Encoding.UTF8.GetString((await db.SecretVersions.FirstAsync()).Ciphertext));
        Assert.Equal("{}", account.SettingsJson);
    }

    [Fact]
    public async Task Tidal_CreateRejectsASignInTidalRefusesBeforeStoringAnything()
    {
        var (controller, _) = TidalController(new TidalTokenEndpoint { Status = HttpStatusCode.BadRequest });
        using var input = JsonDocument.Parse("""{"refreshToken":"private-fixture-refresh"}""");

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Create(new() { ProviderId = "tidal", Secret = input.RootElement }));

        Assert.DoesNotContain("private-fixture-refresh", JsonSerializer.Serialize(result.Value));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.ProviderAccounts.ToListAsync());
        Assert.Empty(await db.SecretVersions.ToListAsync());
    }

    [Fact]
    public async Task Tidal_SignInLinkSendsTheDashboardUserToTidalAndTheRedirectCompletesTheAccount()
    {
        var tokens = new TidalTokenEndpoint();
        var (controller, _) = TidalController(tokens);

        var redirect = Assert.IsType<RedirectResult>(controller.StartTidalSignIn());
        using var input = JsonDocument.Parse("""{"refreshToken":"https://tidal.com/login/auth?code=fixture-code"}""");
        Assert.IsType<CreatedAtActionResult>(await controller.Create(new() { ProviderId = "tidal", Secret = input.RootElement }));

        Assert.StartsWith("https://login.tidal.com/authorize?", redirect.Url, StringComparison.Ordinal);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal(["authorization_code"], tokens.GrantTypes);
        await using var db = await _factory.CreateDbContextAsync();
        var account = await db.ProviderAccounts.AsNoTracking().SingleAsync();
        using var lease = await _secretStore.OpenAsync(account.SecretReferenceId!.Value,
            new SecretAccessContext(_userId, $"provider-account:tidal:{account.Id:N}"));
        Assert.Equal("issued-fixture-refresh", JsonDocument.Parse(lease.Value).RootElement.GetProperty("refreshToken").GetString());
    }

    private (ProviderAccountsController Controller, ServiceProvider Services) TidalController(TidalTokenEndpoint tokens)
    {
        var http = new HttpClient(tokens);
        var auth = new TidalAuthClient(http);
        var secrets = new EncryptedProviderAccountSecretAccessor(_secretStore);
        var registry = new ProviderRegistry([TidalProviderRegistration.CreateRegistration(
            new TidalProvider(http, auth, secrets, NullLogger<TidalProvider>.Instance),
            new TidalStreamingCapabilityAdapter(http, http, auth, secrets))]);
        var services = new ServiceCollection().AddSingleton(new TidalSignIn(auth)).BuildServiceProvider();
        var controller = Controller(Session(_userId), providerRegistry: registry);
        controller.HttpContext.RequestServices = services;
        return (controller, services);
    }

    private sealed class TidalTokenEndpoint : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public List<string> RefreshTokens { get; } = [];
        public List<string> GrantTypes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://auth.tidal.com/v1/oauth2/token", request.RequestUri!.AbsoluteUri);
            var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            GrantTypes.Add(form["grant_type"].ToString());
            if (form.TryGetValue("refresh_token", out var refresh)) RefreshTokens.Add(refresh.ToString());
            if (Status != HttpStatusCode.OK) return new(Status) { Content = new StringContent("""{"error":"invalid_grant"}""") };
            var issued = form["grant_type"] == "authorization_code" ? "\"refresh_token\":\"issued-fixture-refresh\"," : "";
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"access_token":"fixture-access",{{{issued}}}"expires_in":3600,"user":{"userId":7,"countryCode":"NO"}}""")
            };
        }
    }
}
