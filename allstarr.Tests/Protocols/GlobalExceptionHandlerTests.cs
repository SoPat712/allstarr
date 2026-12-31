using System.Diagnostics;
using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Middleware;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class GlobalExceptionHandlerTests
{
    [Fact]
    public async Task SavedSubsonicEndpoint_UsesSubsonicErrorsWithoutVerifiedExecution()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/getPlaylists";
        context.Response.Body = new MemoryStream();
        var error = new UnauthorizedAccessException();
        context.Features.Set<IExceptionHandlerFeature>(new ExceptionHandlerFeature
        {
            Error = error,
            Endpoint = new Endpoint(_ => Task.CompletedTask,
                new EndpointMetadataCollection(new ControllerActionDescriptor { ControllerName = "Subsonic" }), "fixture")
        });
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance);
        Assert.True(await handler.TryHandleAsync(context, error, default));
        Assert.Equal(401, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(40, body.RootElement.GetProperty("subsonic-response").GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData("/Items")]
    [InlineData("/rest/getPlaylists")]
    public async Task AMediaServerThatIsAwayIsNotAWrongPassword(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance);

        Assert.True(await handler.TryHandleAsync(context, new BackendLibraryAccessException(BackendLibraryAccess.Unavailable), default));

        Assert.Equal(503, context.Response.StatusCode);
    }

    [Fact]
    public async Task ClientMistakesAreWarningsAndServerFaultsStayErrors()
    {
        var logger = new LevelLogger();
        var handler = new GlobalExceptionHandler(logger);
        var mistake = new DefaultHttpContext();
        mistake.Request.Path = "/Items";
        mistake.Response.Body = new MemoryStream();
        Assert.True(await handler.TryHandleAsync(mistake, new InvalidOperationException("fixture"), default));
        Assert.Equal(400, mistake.Response.StatusCode);
        var fault = new DefaultHttpContext();
        fault.Request.Path = "/Items";
        fault.Response.Body = new MemoryStream();
        Assert.True(await handler.TryHandleAsync(fault, new NotSupportedException("fixture"), default));
        Assert.Equal(500, fault.Response.StatusCode);
        Assert.Equal([LogLevel.Warning, LogLevel.Error], logger.Levels);
    }

    [Theory]
    [InlineData("/Items")]
    [InlineData("/Playlists/fixture-playlist")]
    [InlineData("/allstarr/v1/library/additions")]
    public async Task AClientThatLeftIs499WithoutAnErrorOrABody(string path)
    {
        var logger = new LevelLogger();
        var handler = new GlobalExceptionHandler(logger);
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(true) };
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        Assert.True(await handler.TryHandleAsync(context, new TaskCanceledException("fixture"), default));

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
        Assert.All(logger.Levels, level => Assert.True(level <= LogLevel.Debug));
    }

    [Fact]
    public async Task AnInternalTimeoutIsAGatewayTimeoutWarningNotA500()
    {
        var logger = new LevelLogger();
        var handler = new GlobalExceptionHandler(logger);
        var context = new DefaultHttpContext();
        context.Request.Path = "/Items/fixture-item";
        context.Response.Body = new MemoryStream();

        Assert.True(await handler.TryHandleAsync(context, new TaskCanceledException("fixture"), default));

        Assert.Equal(StatusCodes.Status504GatewayTimeout, context.Response.StatusCode);
        Assert.Equal([LogLevel.Warning], logger.Levels);
    }

    [Theory]
    [InlineData("/Items/ext-artistgrid-album-fixture", 12.2, "13")]
    [InlineData("/Items/ext-artistgrid-album-fixture", null, null)]
    [InlineData("/rest/getAlbum", 12.2, "13")]
    public async Task APausedSourceIsA503WithTheTimeToAskAgain(string path, double? seconds, string? retryAfter)
    {
        var logger = new LevelLogger();
        var handler = new GlobalExceptionHandler(logger);
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        var paused = new ProtocolProviderUnavailableException(new(allstarr.Providers.Contracts.ProviderErrorKind.CapabilityUnavailable,
            seconds is { } wait ? TimeSpan.FromSeconds(wait) : null));

        Assert.True(await handler.TryHandleAsync(context, paused, default));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal(retryAfter, context.Response.Headers.RetryAfter.FirstOrDefault());
        Assert.Equal([LogLevel.Warning], logger.Levels);
    }

    [Fact]
    public async Task ABusyServerIsA503NotABadRequest()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/Items/fixture-item";
        context.Response.Body = new MemoryStream();

        Assert.True(await new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance)
            .TryHandleAsync(context, new allstarr.Core.Playback.LocalCapacityException(), default));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("5", context.Response.Headers.RetryAfter.FirstOrDefault());
    }

    [Fact]
    public async Task ExpectedClientApiUnavailabilityIsAWarningAndFaultsStayErrors()
    {
        var logger = new LevelLogger();
        var handler = new GlobalExceptionHandler(logger);
        foreach (var exception in new Exception[]
                 {
                     new ProtocolProviderUnavailableException(new(allstarr.Providers.Contracts.ProviderErrorKind.TransientFailure)),
                     new OperationCanceledException("fixture"),
                     new NotSupportedException("fixture")
                 })
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/allstarr/v1/search";
            context.Response.Body = new MemoryStream();
            Assert.True(await handler.TryHandleAsync(context, exception, default));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        }

        Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Error], logger.Levels);
        Assert.Equal([false, false, true], logger.HadException);
    }

    [Fact]
    public async Task TheLoggedLineNamesTheCodeThatThrew()
    {
        // The console log keeps no stack, so without the origin an unhandled 400 cannot be traced to its cause.
        var logger = new LevelLogger();
        var handler = new GlobalExceptionHandler(logger);
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/admin/ui/activity";
        context.Response.Body = new MemoryStream();
        Exception thrown;
        try { ThrowFromFixture(); throw new UnreachableException(); }
        catch (InvalidOperationException error) { thrown = error; }

        Assert.True(await handler.TryHandleAsync(context, thrown, default));

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Contains("(from GlobalExceptionHandlerTests.ThrowFromFixture", Assert.Single(logger.Messages), StringComparison.Ordinal);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowFromFixture() => throw new InvalidOperationException("fixture");

    private sealed class LevelLogger : ILogger<GlobalExceptionHandler>
    {
        public List<LogLevel> Levels { get; } = [];
        public List<bool> HadException { get; } = [];
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
            HadException.Add(exception != null);
            Messages.Add(formatter(state, exception));
        }
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin, "/Items", 0, 403, false)]
    [InlineData(ProtocolKind.Subsonic, "/getPlaylists", 0, 401, true)]
    [InlineData(ProtocolKind.Unknown, "/rest/getPlaylists.view", 0, 401, true)]
    [InlineData(ProtocolKind.Unknown, "/api/admin/config", 5275, 401, true)]
    public async Task PermissionErrors_RespectProtocolAndAdminBoundary(ProtocolKind protocol, string path, int port, int status, bool subsonic)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = port;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (protocol != ProtocolKind.Unknown)
            context.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = new ProtocolExecutionContext(
                protocol, "primary", "listener", null, "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance);
        Assert.True(await handler.TryHandleAsync(context, new UnauthorizedAccessException("Private permission detail"), default));
        Assert.Equal(status, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(subsonic, body.RootElement.TryGetProperty("subsonic-response", out _));
        if (!subsonic)
        {
            Assert.StartsWith("application/problem+json", context.Response.ContentType);
            Assert.Equal(status, body.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("Forbidden", body.RootElement.GetProperty("title").GetString());
            Assert.False(body.RootElement.TryGetProperty("detail", out _));
        }
    }
}
