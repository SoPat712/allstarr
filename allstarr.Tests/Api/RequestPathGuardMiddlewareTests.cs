using allstarr.Middleware;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public class RequestPathGuardMiddlewareTests
{
    [Theory]
    [InlineData("/Users/..\\System\\Configuration")]
    [InlineData("/Genres/..\\Items")]
    [InlineData("/Users/?/Items")]
    [InlineData("/Sessions/..\\System\\Ping?/Command")]
    [InlineData("/Artists/abc#/Similar")]
    [InlineData("/Playlists/%2E%2E/Items")]
    [InlineData("/Users/a%41/Items")]
    [InlineData("/Items/a\tb")]
    [InlineData("/Items/a\u007Fb")]
    public async Task APathThatWouldMeanAnotherRouteUpstreamIsRefused(string path)
    {
        var nextInvoked = false;
        var middleware = new RequestPathGuardMiddleware(_ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext();
        context.Request.Path = new PathString(path);

        await middleware.InvokeAsync(context);

        Assert.False(nextInvoked);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/Items/0123456789abcdef0123456789abcdef/Images/Primary")]
    [InlineData("/Audio/0123456789abcdef0123456789abcdef/stream.mp3")]
    [InlineData("/Artists/AC%2FDC")]
    [InlineData("/Artists/ac%2fdc")]
    [InlineData("/Artists/Sigur Rós")]
    [InlineData("/Artists/...And You Will Know Us by the Trail of Dead")]
    [InlineData("/Genres/100% Electronica")]
    [InlineData("/Genres/100%")]
    [InlineData("/allstarr/v1/tracks/trk_c29tZS1pZA/lyrics")]
    public async Task OrdinaryPathsPass(string path)
    {
        var nextInvoked = false;
        var middleware = new RequestPathGuardMiddleware(_ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext();
        context.Request.Path = new PathString(path);

        await middleware.InvokeAsync(context);

        Assert.True(nextInvoked);
    }

    [Theory]
    [InlineData("Users/..\\System\\Configuration", true)]
    [InlineData("Users/../System/Configuration", true)]
    [InlineData("Playlists/%2E%2E/Items", true)]
    [InlineData("Playlists/%2e./Items?ids=a", true)]
    [InlineData("./Items", true)]
    [InlineData("web/..%2FUsers", true)]
    [InlineData("web/x%2f..%2f..%2fUsers", true)]
    [InlineData("Items?searchTerm=..%5C&path=../x", false)]
    [InlineData("Audio/0123456789abcdef0123456789abcdef/stream.mp3", false)]
    [InlineData("Artists/...And%20You%20Will%20Know%20Us", false)]
    [InlineData("Artists/AC%2FDC", false)]
    [InlineData("Users/user-1/Items/item-1", false)]
    public void AnUpstreamPathThatParsingWouldFoldIsRecognised(string endpoint, bool folds) =>
        Assert.Equal(folds, JellyfinProxyService.FoldsIntoAnotherPath(endpoint));
}
