using System.Collections.Concurrent;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed class AdminFormTokenTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("no-store")]
    [InlineData("private, no-store")]
    public void Issue_SetsTheNoCacheHeadersItselfSoAntiforgeryHasNothingToOverrideOrWarnAbout(string? earlier)
    {
        var logs = new Collector();
        using var services = new ServiceCollection()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs))
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddAntiforgery().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        if (earlier != null) context.Response.Headers.CacheControl = earlier;

        var token = AdminFormToken.Issue(services.GetRequiredService<IAntiforgery>(), context);

        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal("no-cache, no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-cache", context.Response.Headers.Pragma.ToString());
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    private sealed class Collector : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(Entries);
        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
