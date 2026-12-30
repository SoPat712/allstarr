using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Protocols;
using allstarr.Core.Configuration;
using allstarr.Core.Settings;
using allstarr.Middleware;
using allstarr.Models.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests;

public sealed class ClientApiMiddlewareTests
{
    [Theory]
    [InlineData(StatusCodes.Status413PayloadTooLarge)]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status431RequestHeaderFieldsTooLarge)]
    public async Task ARequestTheServerWouldNotReadIsAnInvalidRequestAndNotAFailure(int refused)
    {
        // As a body over a route's size limit is refused while the request is read.
        var levels = new List<LogLevel>();
        var middleware = new ClientApiMiddleware(_ => throw new BadHttpRequestException("Request body too large.", refused),
            new BackendSelectionAuthority(BackendType.Jellyfin, "Jellyfin", "test", true, false, null),
            new ClientApiAvailability(Mock.Of<IDurableRuntimeSettings>()), new LevelLogger(levels));
        var context = Context();

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal("invalid_request", body.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(levels, level => level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AFailureInsideTheRouteIsStillTemporarilyUnavailable()
    {
        var levels = new List<LogLevel>();
        var middleware = new ClientApiMiddleware(_ => throw new InvalidOperationException("Something broke."),
            new BackendSelectionAuthority(BackendType.Jellyfin, "Jellyfin", "test", true, false, null),
            new ClientApiAvailability(Mock.Of<IDurableRuntimeSettings>()), new LevelLogger(levels));
        var context = Context();

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Contains(LogLevel.Error, levels);
    }

    [Fact]
    public async Task AClientThatLeftIs499WithoutABodyOrAWarning()
    {
        var levels = new List<LogLevel>();
        var middleware = new ClientApiMiddleware(_ => throw new TaskCanceledException("fixture"),
            new BackendSelectionAuthority(BackendType.Jellyfin, "Jellyfin", "test", true, false, null),
            new ClientApiAvailability(Mock.Of<IDurableRuntimeSettings>()), new LevelLogger(levels));
        var context = Context();
        context.RequestAborted = new CancellationToken(true);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
        Assert.DoesNotContain(levels, level => level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AClientThatLeftIsNotAnsweredByTheOuterClientApiLayer()
    {
        // The pipeline runs this middleware twice; the outer one sees the inner one's 499.
        var levels = new List<LogLevel>();
        var middleware = new ClientApiMiddleware(context =>
            {
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                return Task.CompletedTask;
            },
            new BackendSelectionAuthority(BackendType.Jellyfin, "Jellyfin", "test", true, false, null),
            new ClientApiAvailability(Mock.Of<IDurableRuntimeSettings>()), new LevelLogger(levels));
        var context = Context();

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task ATimeoutOrAnUnavailableServiceIsTemporarilyUnavailableAndOnlyAWarning()
    {
        foreach (var exception in new Exception[]
                 {
                     new TaskCanceledException("fixture"),
                     new ProtocolProviderUnavailableException(new(ProviderErrorKind.TransientFailure))
                 })
        {
            var levels = new List<LogLevel>();
            var middleware = new ClientApiMiddleware(_ => throw exception,
                new BackendSelectionAuthority(BackendType.Jellyfin, "Jellyfin", "test", true, false, null),
                new ClientApiAvailability(Mock.Of<IDurableRuntimeSettings>()), new LevelLogger(levels));
            var context = Context();

            await middleware.InvokeAsync(context);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.Equal([LogLevel.Warning], levels);
        }
    }

    [Theory]
    [InlineData("/allstarr/v1/capabilities", BackendType.Jellyfin, true)]
    [InlineData("/allstarr/v1/capabilities", BackendType.Subsonic, false)]
    [InlineData("/Items", BackendType.Jellyfin, false)]
    public async Task AnAppTurnedAwayWhileTheSettingIsOffIsRemembered(string path, BackendType backend, bool remembered)
    {
        var availability = new ClientApiAvailability(Mock.Of<IDurableRuntimeSettings>());
        var middleware = new ClientApiMiddleware(_ => Task.CompletedTask,
            new BackendSelectionAuthority(backend, backend.ToString(), "test", true, false, null), availability, new LevelLogger([]));
        var context = Context();
        context.Request.Path = path;
        context.Items["allstarr.client-api-enabled"] = false;

        await middleware.InvokeAsync(context);

        Assert.Equal(remembered, availability.TurnedAway);
    }

    private static DefaultHttpContext Context()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/allstarr/v1/library/additions";
        context.Request.Method = HttpMethods.Post;
        context.Connection.LocalPort = 8080;
        // The client API is switched on for this request, as the availability check remembers per request.
        context.Items["allstarr.client-api-enabled"] = true;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class LevelLogger(List<LogLevel> levels) : ILogger<ClientApiMiddleware>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            levels.Add(logLevel);
    }
}
