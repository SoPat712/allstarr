using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task JellyfinPlaylistItems_AnUpgradedInstallWithSpotifyImportOnLogsNothingPerOpen()
    {
        // Version 2's compose file keeps SpotifyImport__Enabled=true after an upgrade; opening a playlist must not log
        // the old import's settings at information level each time.
        const string playlistId = "0123456789abcdef0123456789abcdef";
        var logged = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            if (request.RequestUri.AbsolutePath == "/Items")
                return ItemLookup($$"""{"Id":"{{playlistId}}","Type":"Playlist"}""");
            return Json(StatusCodes.Status200OK,
                """{"Items":[{"Id":"song-1","Type":"Audio"}],"TotalRecordCount":1,"StartIndex":0}""");
        }, services => services.AddSingleton<ILoggerProvider>(new ControllerInformationLog(logged)),
            new Dictionary<string, string?> { ["SpotifyImport:Enabled"] = "true" });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Playlists/{playlistId}/Items?Limit=100&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(logged, line => line.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Playlist ID", StringComparison.Ordinal) || line.Contains("Is configured", StringComparison.Ordinal));
    }

    private sealed class ControllerInformationLog(ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Category(categoryName, lines);
        public void Dispose() { }

        private sealed class Category(string name, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information &&
                name.Contains("JellyfinController", StringComparison.Ordinal);
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) lines.Enqueue(formatter(state, exception));
            }
        }
    }
}
