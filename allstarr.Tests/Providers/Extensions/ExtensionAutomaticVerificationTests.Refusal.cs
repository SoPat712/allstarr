using System.Net;

namespace allstarr.Tests;

public sealed partial class ExtensionAutomaticVerificationTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "SESSION_INVALID", "bootstrap_session")]
    [InlineData(HttpStatusCode.PreconditionRequired, "VERIFY_REQUIRED", "verify")]
    public async Task ARequestRefusedBeforeTheSignInExpiresAsksForVerificationAtOnce(
        HttpStatusCode status, string code, string action)
    {
        var client = await ExpiredClientAsync(expire: false);
        var asked = 0;
        client.VerificationNeeded = () => asked++;
        _handler.RejectCatalog = true;
        _handler.CatalogStatus = status;
        _handler.CatalogCode = code;
        _handler.CatalogAction = action;
        client.SignedFetch("GET", "/catalog", null, null);

        Assert.Equal(1, asked);
        Assert.Equal(_handler.OriginalExpiry, await client.AutomaticVerificationExpiryAsync(default));
    }

    [Fact]
    public async Task ARequestWithNoUsableSignInAsksForVerification()
    {
        var client = await ExpiredClientAsync();
        var asked = 0;
        client.VerificationNeeded = () => asked++;
        _handler.RefreshStatus = HttpStatusCode.PreconditionRequired;

        client.SignedFetch("GET", "/catalog", null, null);

        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task AFailingVerificationRequestDoesNotFailTheSignedRequest()
    {
        var client = await ExpiredClientAsync(expire: false);
        client.VerificationNeeded = () => throw new InvalidOperationException("fixture");
        _handler.RejectCatalog = true;

        Assert.NotNull(client.SignedFetch("GET", "/catalog", null, null));
    }
}
