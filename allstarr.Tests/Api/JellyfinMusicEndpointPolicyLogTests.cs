using allstarr.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed class JellyfinMusicEndpointPolicyLogTests
{
    [Theory]
    [InlineData("/main.jellyfin.bundle.js", LogLevel.Debug, 404)]
    [InlineData("/themes/dark/theme.css", LogLevel.Debug, 404)]
    [InlineData("/assets/fonts/inter.woff2", LogLevel.Debug, 404)]
    [InlineData("/favicon.ico", LogLevel.Debug, 404)]
    [InlineData("/Videos/fixture-video/stream", LogLevel.Warning, 403)]
    [InlineData("/LiveTv/Channels", LogLevel.Warning, 403)]
    public async Task RefusedWebAppFilesAreDebugAndRefusedApiRoutesStayWarnings(string path, LogLevel expected, int status)
    {
        var levels = new List<LogLevel>();
        var middleware = new JellyfinMusicEndpointPolicyMiddleware(_ => Task.CompletedTask, new LevelLogger(levels));
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 8080;
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        // Neither the media server, the cache nor the client API is consulted for a route refused outright.
        await middleware.InvokeAsync(context, null!, null!, null!);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal([expected], levels);
    }

    [Theory]
    [InlineData("/web/index.html", true)]
    [InlineData("/apple-touch-icon.png", true)]
    [InlineData("/manifest.webmanifest", true)]
    [InlineData("/Items/fixture/Images/Primary", false)]
    [InlineData("/Audio/fixture/stream.mp3", false)]
    [InlineData("/System/Info", false)]
    public void StaticWebAssetsAreRecognisedByPathAlone(string path, bool expected) =>
        Assert.Equal(expected, JellyfinMusicEndpointPolicyMiddleware.IsStaticWebAsset(path));

    private sealed class LevelLogger(List<LogLevel> levels) : ILogger<JellyfinMusicEndpointPolicyMiddleware>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            levels.Add(logLevel);
    }
}
