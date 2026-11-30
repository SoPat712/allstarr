using allstarr.Core.Configuration;
using allstarr.Core.Providers;
using System.Net;
using System.Text.Json;

namespace allstarr.Tests;

public sealed partial class ProviderStatusManagerTests
{
    [Theory]
    [InlineData(42, LegacyAccountCheckOutcome.Verified)]
    [InlineData(0, LegacyAccountCheckOutcome.SignInRejected)]
    public async Task ImportCheck_DeezerVerifiesTheSavedSignInNotJustTheCatalog(int userId, LegacyAccountCheckOutcome expected)
    {
        var handler = DeezerHandler(userId);
        var manager = CreateManager(new Dictionary<string, string?>(), httpClientFactory: new HandlerHttpClientFactory(handler));

        var result = await new LegacyAccountVerifier(manager).VerifyAsync("deezer", Guid.CreateVersion7(),
            JsonSerializer.SerializeToUtf8Bytes(new { arl = "fixture-arl-value" }), CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Contains(handler.Requests, uri => uri.AbsolutePath == "/ajax/gw-light.php");
    }

    [Fact]
    public async Task ImportCheck_ExampleArlPassingOnlyTheCatalogSearchIsNotVerified()
    {
        var handler = DeezerHandler(42);
        var manager = CreateManager(new Dictionary<string, string?>(), httpClientFactory: new HandlerHttpClientFactory(handler));
        var accountId = Guid.CreateVersion7();
        var secrets = new Dictionary<string, string> { ["arl"] = "your-deezer-arl-token" };

        var details = await manager.TestManagedProviderConnectionDetailsAsync("deezer", accountId, secrets);
        var result = await new LegacyAccountVerifier(manager).VerifyAsync("deezer", Guid.CreateVersion7(),
            JsonSerializer.SerializeToUtf8Bytes(new { arl = "your-deezer-arl-token" }), CancellationToken.None);

        // The connection test only reached the public catalog: the sign-in was never sent anywhere.
        Assert.True(details.Healthy);
        Assert.False(details.SignInProven);
        Assert.DoesNotContain(handler.Requests, uri => uri.AbsolutePath == "/ajax/gw-light.php");
        Assert.Equal(LegacyAccountCheckOutcome.SignInIncomplete, result.Outcome);
    }

    private static RepeatingResponseHandler DeezerHandler(int userId) => new(request =>
        request.RequestUri!.AbsolutePath == "/ajax/gw-light.php"
            ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { results = new { USER = new { USER_ID = userId } } }))
            : Json(HttpStatusCode.OK, """{"data":[{"id":3135556}]}"""));
}
