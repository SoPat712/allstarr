using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed class OperationalObservabilityTests
{
    [Fact]
    public async Task CorrelationMiddleware_PreservesSafeIdInRequestScope()
    {
        var observed = string.Empty;
        var middleware = new CorrelationMiddleware(
            context =>
            {
                observed = context.Items[CorrelationMiddleware.HttpContextItemKey]?.ToString() ?? string.Empty;
                return Task.CompletedTask;
            },
            NullLogger<CorrelationMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationMiddleware.HeaderName] = "fixture.trace-123";

        await middleware.InvokeAsync(context);

        Assert.Equal("fixture.trace-123", observed);
    }

    [Fact]
    public async Task CorrelationMiddleware_RejectsHeaderInjection()
    {
        var observed = string.Empty;
        var middleware = new CorrelationMiddleware(
            context =>
            {
                observed = context.Items[CorrelationMiddleware.HttpContextItemKey]?.ToString() ?? string.Empty;
                return Task.CompletedTask;
            },
            NullLogger<CorrelationMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationMiddleware.HeaderName] = "bad\r\nsecret: value";

        await middleware.InvokeAsync(context);

        Assert.NotEqual("bad\r\nsecret: value", observed);
        Assert.DoesNotContain('\r', observed);
        Assert.DoesNotContain('\n', observed);
    }

    [Fact]
    public void RuntimeLogger_RedactsSecretsButKeepsUsefulUrlAndPathContext()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Debug"
            }).Build(),
            output,
            error);
        var logger = provider.CreateLogger("allstarr.fixture");

        logger.LogError(
            new InvalidOperationException(
                "request https://provider.invalid/media?token=private-token failed"),
            "Provider {Provider} request {Url} token={Token} failed at {Path} using {ConnectionString}",
            "deezer",
            "https://provider.invalid/media?token=private-token",
            "private-token",
            "/media/private/track.flac",
            "Host=database;Password=database-secret");

        var log = error.ToString();
        Assert.Contains("InvalidOperationException", log, StringComparison.Ordinal);
        Assert.Contains("deezer", log, StringComparison.Ordinal);
        Assert.Contains("redacted", log, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", log, StringComparison.Ordinal);
        Assert.Contains("provider.invalid", log, StringComparison.Ordinal);
        Assert.Contains("/media/private", log, StringComparison.Ordinal);
        Assert.DoesNotContain("request https", log, StringComparison.Ordinal);
        Assert.DoesNotContain("database-secret", log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://fixture-user:fixture-password@provider.invalid/media?opaque=fixture-query&signature=fixture-signature#fixture-fragment")]
    [InlineData("https://provider.invalid/media?opaque=fixture-query,fixture-comma-secret")]
    [InlineData("https://provider.invalid/media?opaque=fixture-query;fixture-semicolon-secret#fixture-fragment")]
    [InlineData("https://provider.invalid/media?opaque=fixture-query#fixture-fragment,fixture-comma-secret;fixture-semicolon-secret")]
    public void RuntimeLogger_RedactsOpaqueUrlCredentialsAndKeepsSafeContext(string url)
    {
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Debug"
            }).Build(),
            TextWriter.Null,
            error);
        var logger = provider.CreateLogger("allstarr.fixture");

        logger.LogWarning(
            "Provider failed with status={Status} reason={Reason} url={Url}",
            403,
            "network",
            url);

        var safeUrl = SafeOperationalText.Sanitize(url);
        Assert.Equal("https://provider.invalid/media?<redacted>", safeUrl);
        Assert.Equal(safeUrl, SafeOperationalText.Sanitize(safeUrl));
        var log = error.ToString();
        Assert.Contains("403", log, StringComparison.Ordinal);
        Assert.Contains("network", log, StringComparison.Ordinal);
        Assert.Contains("provider.invalid", log, StringComparison.Ordinal);
        Assert.Contains("/media", log, StringComparison.Ordinal);
        Assert.Contains("redacted", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-user", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-password", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-query", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-signature", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-fragment", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-comma-secret", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-semicolon-secret", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeLogger_KeepsNonsecretContentAndMultipleAddresses()
    {
        var output = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information"
            }).Build(), output, TextWriter.Null);
        var logger = provider.CreateLogger("allstarr.fixture");

        logger.LogInformation("Serving {ContentRoot} on {Addresses}", "/app", "http://[::]:8080/;http://[::]:5275/");

        var log = output.ToString();
        Assert.Contains("/app", log, StringComparison.Ordinal);
        Assert.Contains("http://[::]:8080/", log, StringComparison.Ordinal);
        Assert.Contains("http://[::]:5275/", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeLogger_NamesADatabaseErrorByItsNumberAndNeverQuotesItsMessage()
    {
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(new ConfigurationBuilder().Build(), TextWriter.Null, error);
        var logger = provider.CreateLogger("allstarr.fixture");

        logger.LogError(new InvalidOperationException("outer",
            new Microsoft.Data.Sqlite.SqliteException("near 'private-value'", 5, 261)), "Query failed");
        logger.LogError(new InvalidOperationException("other"), "Something else failed");

        var lines = error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("\"sqliteCode\":261", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("private-value", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("sqliteCode", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeLogger_AWriteThatStopsWithTheServerIsNoError()
    {
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(new ConfigurationBuilder().Build(), TextWriter.Null, error);
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(provider));
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>(database.Options)
            .UseLoggerFactory(loggers).Options);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction.CommitAsync(new CancellationToken(true)));

        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task RuntimeLogger_ARowThatIsAlreadyThereIsNoError_WhileOtherFailedSavesAndQueriesAre()
    {
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(new ConfigurationBuilder().Build(), TextWriter.Null, error);
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(provider));
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>(database.Options)
            .UseLoggerFactory(loggers).Options);
        AuditEventRecord Row(Guid id) => new() { Id = id, Category = "fixture", Action = "fixture", Outcome = "fixture", CorrelationId = "fixture", CreatedAt = DateTimeOffset.UtcNow };
        var id = Guid.CreateVersion7();
        db.AuditEvents.Add(Row(id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        db.AuditEvents.Add(Row(id));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("", error.ToString());
        db.ChangeTracker.Clear();

        db.ProviderAccounts.Add(new ProviderAccountRecord { Id = Guid.CreateVersion7(), OwnerUserId = Guid.CreateVersion7() });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains("\"sqliteCode\":787", Assert.Single(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)), StringComparison.Ordinal);

        error.GetStringBuilder().Clear();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.Users.FromSqlRaw("SELECT * FROM nowhere").ToArrayAsync());
        Assert.Contains("\"sqliteCode\":1", Assert.Single(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)), StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeLogger_KeepsTheDeliberatelyUnencryptedCookieKeysOutOfTheWarningsAndOtherKeyWarningsIn()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information"
            }).Build(), output, error);
        var keys = provider.CreateLogger("Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager");

        keys.LogWarning("No XML encryptor configured. Key {KeyId:B} may be persisted to storage in unencrypted form.", Guid.NewGuid());
        Assert.Equal("", error.ToString());
        Assert.Equal("", output.ToString());

        keys.LogWarning("Storing keys in a directory '{Path}' that may not be persisted outside of the container.", "/fixture");
        provider.CreateLogger("allstarr.fixture").LogWarning("No XML encryptor configured. Key {KeyId:B} may be persisted to storage in unencrypted form.", Guid.NewGuid());
        var warnings = error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, warnings.Length);
    }

    [Fact]
    public void RuntimeLogger_AStaleFormCookieIsInformation_WhileOtherAntiforgeryErrorsStayErrors()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information"
            }).Build(), output, error);
        var antiforgery = provider.CreateLogger("Microsoft.AspNetCore.Antiforgery.DefaultAntiforgery");

        // The framework's own message when a browser sends a form cookie from before the cookie keys changed.
        antiforgery.LogError(new EventId(7, "TokenDeserializeException"),
            new InvalidOperationException("The key was not found in the key ring."),
            "An exception was thrown while deserializing the token.");
        Assert.Equal("", error.ToString());
        using (var line = System.Text.Json.JsonDocument.Parse(output.ToString()))
        {
            Assert.Equal("information", line.RootElement.GetProperty("level").GetString());
            Assert.Equal(7, line.RootElement.GetProperty("eventId").GetInt32());
        }

        antiforgery.LogError("Some other antiforgery failure.");
        Assert.Single(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void RuntimeLogger_IncludesSafeCorrelationScopeAndRedactsScopedSecrets()
    {
        var output = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information"
            }).Build(),
            output,
            TextWriter.Null);
        var logger = provider.CreateLogger("allstarr.fixture");

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = "fixture-correlation-123",
            ["ConnectionString"] = "Host=database;Password=scoped-secret"
        }))
        {
            logger.LogInformation("Scoped operation completed");
        }

        var log = output.ToString();
        Assert.Contains("fixture-correlation-123", log, StringComparison.Ordinal);
        Assert.Contains("redacted", log, StringComparison.Ordinal);
        Assert.DoesNotContain("scoped-secret", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeLogger_RedactsGenericMessageAndResponseFields()
    {
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Debug"
            }).Build(),
            TextWriter.Null,
            error);
        var logger = provider.CreateLogger("allstarr.fixture");

        logger.LogWarning(
            "Provider failed with {Message}; response was {Response}",
            "opaque-private-token",
            "raw upstream account payload");

        var log = error.ToString();
        Assert.Contains("redacted", log, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-private-token", log, StringComparison.Ordinal);
        Assert.DoesNotContain("raw upstream account payload", log, StringComparison.Ordinal);
    }

    private enum FixtureReadiness { NeedsAuthentication }

    [Fact]
    public void RuntimeLogger_KeepsExceptionTypesStatesAndPlaceholdersButStillRedactsSecrets()
    {
        var error = new StringWriter();
        var output = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Debug"
            }).Build(),
            output,
            error);
        var logger = provider.CreateLogger("allstarr.fixture");

        logger.LogWarning("Typed provider stream route failed safely for {Provider} ({ExceptionType})", "deezer",
            nameof(UnauthorizedAccessException));
        logger.LogInformation("Apple download readiness: {State} ({ReasonCode})", FixtureReadiness.NeedsAuthentication, "ready");
        logger.LogWarning("Removing session with expired token: {DeviceId}", "fixture-device");
        logger.LogWarning("Sign-in answered with {State} and {Exception} for token={Token}; raw text token: fixture-raw-secret",
            "fixture-oauth-state", "fixture exception text", "fixture-private-token");

        var log = error + output.ToString();
        Assert.Contains("\"ExceptionType\":\"UnauthorizedAccessException\"", log, StringComparison.Ordinal);
        Assert.Contains("\"State\":\"NeedsAuthentication\"", log, StringComparison.Ordinal);
        Assert.Contains("Removing session with expired token: {DeviceId}", log, StringComparison.Ordinal);
        Assert.Contains("fixture-device", log, StringComparison.Ordinal);
        Assert.Contains("token={Token}", log, StringComparison.Ordinal);
        // A string state, an exception's text, a token field and a token written into the text stay hidden.
        Assert.DoesNotContain("fixture-oauth-state", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture exception text", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-private-token", log, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-raw-secret", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeLogger_HonorsLongestCategoryOverride()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        using var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information",
                ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Warning",
                ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Error"
            }).Build(),
            output,
            error);
        var logger = provider.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");

        logger.LogInformation("Routine database command");
        logger.LogWarning("Routine database warning");
        logger.LogError("Database command failed");

        Assert.Empty(output.ToString());
        Assert.DoesNotContain("Routine database warning", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Database command failed", error.ToString(), StringComparison.Ordinal);
    }

    // What a client sends is logged as data: no value, scope, category or template can start a line of its own or send a
    // terminal control sequence, in the console and in the lines kept for the support bundle.
    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    [InlineData("\u001b[2K\u001b[1G")]
    public void RuntimeLogger_KeepsEveryEntryOnOneLine(string separator)
    {
        const string forged = "{\"level\":\"error\",\"messageTemplate\":\"forged\"}";
        var hostile = "Fixture" + separator + forged;
        var output = new StringWriter();
        var error = new StringWriter();
        var recent = new RecentLogLines();
        using var provider = new RedactingConsoleLoggerProvider(new ConfigurationBuilder().Build(), output, error, recent);
        var logger = provider.CreateLogger("allstarr.fixture" + separator + forged);

        using (logger.BeginScope(new Dictionary<string, object> { ["Client"] = hostile }))
        {
            logger.Log(LogLevel.Information, default,
                new Dictionary<string, object?> { ["Path"] = hostile, ["Object"] = new Version(1, 0), ["{OriginalFormat}"] = "Asked for {Path}" + separator + forged },
                new InvalidOperationException(hostile), (_, _) => hostile);
            logger.Log(LogLevel.Warning, default, hostile, null, (state, _) => state);
        }

        foreach (var line in new[] { Written(output), Written(error) }.Concat(recent.Lines(10).Select(item => item.Line)))
        {
            Assert.DoesNotContain(line, character => char.IsControl(character) || character is '\u2028' or '\u2029');
            using var entry = System.Text.Json.JsonDocument.Parse(line);
            Assert.NotEqual("forged", entry.RootElement.GetProperty("messageTemplate").GetString());
        }
        Assert.Equal(2, recent.Lines(10).Count);

        static string Written(StringWriter writer)
        {
            var text = writer.ToString();
            Assert.EndsWith(Environment.NewLine, text, StringComparison.Ordinal);
            return text[..^Environment.NewLine.Length];
        }
    }

    [Fact]
    public async Task GlobalExceptionHandler_LogsSafeRoutePatternAndErrorClassification()
    {
        var error = new StringWriter();
        var provider = new RedactingConsoleLoggerProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information"
            }).Build(),
            TextWriter.Null,
            error);
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.AddProvider(provider);
        });
        var handler = new GlobalExceptionHandler(loggerFactory.CreateLogger<GlobalExceptionHandler>());
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse("api/admin/extensions/registries"),
            order: 0,
            EndpointMetadataCollection.Empty,
            displayName: "fixture"));

        await handler.TryHandleAsync(context, new InvalidOperationException("private detail"), default);

        var log = error.ToString();
        Assert.Contains("InvalidOperationException", log, StringComparison.Ordinal);
        Assert.Contains("api/admin/extensions/registries", log, StringComparison.Ordinal);
        Assert.Contains("400", log, StringComparison.Ordinal);
        Assert.DoesNotContain("private detail", log, StringComparison.Ordinal);
    }

}
