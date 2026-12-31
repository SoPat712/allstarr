using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;

namespace allstarr.Core.Operations;

public sealed class RedactingConsoleLoggerProvider : ILoggerProvider
{
    private readonly IReadOnlyDictionary<string, LogLevel> _levels;
    private readonly TextWriter _output;
    private readonly TextWriter _error;
    private readonly RecentLogLines? _recent;

    public RedactingConsoleLoggerProvider(
        IConfiguration configuration,
        TextWriter? output = null,
        TextWriter? error = null,
        RecentLogLines? recent = null)
    {
        _levels = configuration.GetSection("Logging:LogLevel")
            .GetChildren()
            .Select(item => new
            {
                item.Key,
                Parsed = Enum.TryParse<LogLevel>(item.Value, true, out var parsed)
                    ? parsed
                    : LogLevel.Information
            })
            .ToDictionary(item => item.Key, item => item.Parsed, StringComparer.OrdinalIgnoreCase);
        _output = output ?? Console.Out;
        _error = error ?? Console.Error;
        _recent = recent;
    }

    public ILogger CreateLogger(string categoryName) =>
        new RedactingConsoleLogger(categoryName, MinimumLevel(categoryName), _output, _error, _recent);

    public void Dispose()
    {
    }

    private LogLevel MinimumLevel(string category)
    {
        var match = _levels
            .Where(item => !item.Key.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
                           category.StartsWith(item.Key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.Key.Length)
            .Select(item => (LogLevel?)item.Value)
            .FirstOrDefault();
        return match ?? (_levels.TryGetValue("Default", out var fallback)
            ? fallback
            : LogLevel.Information);
    }
}

internal sealed partial class RedactingConsoleLogger(
    string category,
    LogLevel minimumLevel,
    TextWriter output,
    TextWriter error,
    RecentLogLines? recent = null) : ILogger
{
    private static readonly object WriteGate = new();
    private static readonly AsyncLocal<LogScope?> CurrentScope = new();

    public IDisposable BeginScope<TState>(TState state) where TState : notnull
    {
        var scope = new LogScope(state, CurrentScope.Value);
        CurrentScope.Value = scope;
        return new ScopeLease(scope);
    }

    public bool IsEnabled(LogLevel logLevel) =>
        logLevel != LogLevel.None && logLevel >= minimumLevel;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        logLevel = ExpectedLevel(category, logLevel, state, exception);
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var fields = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        string? template = null;
        AddScopeFields(fields);
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var (key, value) in values)
            {
                if (key == "{OriginalFormat}")
                {
                    template = SafeOperationalText.Sanitize(value?.ToString(), 2000, template: true);
                    continue;
                }

                fields[key] = Field(key, value);
            }
        }
        else
        {
            template = $"Unstructured log state ({state?.GetType().Name ?? "unknown"})";
        }

        var payload = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["timestamp"] = DateTimeOffset.UtcNow,
            ["level"] = logLevel.ToString().ToLowerInvariant(),
            ["category"] = category,
            ["eventId"] = eventId.Id,
            ["messageTemplate"] = template,
            ["fields"] = fields.Count == 0 ? null : fields,
            ["exceptionType"] = exception?.GetType().Name
        };
        // The message of a database error can quote values. Its number can't, and tells a busy database from a damaged one.
        if (exception != null && DbErrors.Chain(exception).OfType<SqliteException>().FirstOrDefault() is { } database)
            payload["sqliteCode"] = database.SqliteExtendedErrorCode;
        var writer = logLevel >= LogLevel.Warning ? error : output;
        var line = JsonSerializer.Serialize(payload);
        lock (WriteGate)
        {
            writer.WriteLine(line);
            writer.Flush();
        }
        recent?.Add(new((DateTimeOffset)payload["timestamp"]!, logLevel, category, template, line));
    }

    internal const string DataProtectionKeyManager = "Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager";

    internal const string Antiforgery = "Microsoft.AspNetCore.Antiforgery.DefaultAntiforgery";

    // Some framework messages about something expected are logged at a lower level: the warning that the cookie keys are kept
    // unencrypted in the data folder (Program explains it once), and antiforgery's error for a form cookie from before those
    // keys changed, which it replaces in the same answer.
    internal static LogLevel ExpectedLevel<TState>(string category, LogLevel level, TState state, Exception? exception) =>
        IsRepeatedDatabaseError(category, level, state, exception) ||
        level == LogLevel.Warning && category == DataProtectionKeyManager &&
        Format(state)?.StartsWith("No XML encryptor configured", StringComparison.Ordinal) == true
            ? LogLevel.Debug
            : level == LogLevel.Error && category == Antiforgery &&
              Format(state)?.StartsWith("An exception was thrown while deserializing the token", StringComparison.Ordinal) == true
                ? LogLevel.Information
                : level;

    // A failed command is logged without its number, and without its SQL here, and a failed transaction without any reason;
    // the save, the query or the code that asked gets the error itself. A transaction also "fails" when the server stops
    // during it. A row that is already there is how two writers settle who was first, and the saving code handles it.
    private static bool IsRepeatedDatabaseError<TState>(string category, LogLevel level, TState state, Exception? exception) =>
        level == LogLevel.Error && (category == "Microsoft.EntityFrameworkCore.Database.Command" &&
                Format(state)?.StartsWith("Failed executing DbCommand", StringComparison.Ordinal) == true ||
            category == "Microsoft.EntityFrameworkCore.Database.Transaction" &&
                Format(state)?.StartsWith("An error occurred using a transaction", StringComparison.Ordinal) == true ||
            category == "Microsoft.EntityFrameworkCore.Update" && exception != null && DbErrors.IsUniqueViolation(exception));

    private static string? Format<TState>(TState state) =>
        state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.FirstOrDefault(item => item.Key == "{OriginalFormat}").Value as string
            : null;

    private static object? SafeValue(object? value)
    {
        if (value == null)
        {
            return null;
        }

        return value switch
        {
            bool or byte or sbyte or short or ushort or int or uint or long or ulong or
                float or double or decimal => value,
            Guid guid => guid.ToString("N"),
            DateTime dateTime => dateTime.ToUniversalTime().ToString("O"),
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToUniversalTime().ToString("O"),
            _ => SafeOperationalText.Sanitize(value.ToString(), 500)
        };
    }

    private static void AddScopeFields(IDictionary<string, object?> fields)
    {
        var scopes = new Stack<LogScope>();
        for (var scope = CurrentScope.Value; scope != null; scope = scope.Parent)
        {
            scopes.Push(scope);
        }

        while (scopes.TryPop(out var scope))
        {
            if (scope.State is not IEnumerable<KeyValuePair<string, object>> values)
            {
                continue;
            }

            foreach (var (key, value) in values)
            {
                fields[key] = Field(key, value);
            }
        }
    }

    // A field whose name suggests a secret is redacted, unless its value is one of the program's own enum names (a
    // readiness state, say), which can never hold one.
    private static object? Field(string key, object? value) =>
        value is Enum known ? known.ToString() : SensitiveFieldName().IsMatch(key) ? "<redacted>" : SafeValue(value);

    private sealed record LogScope(object State, LogScope? Parent);

    private sealed class ScopeLease(LogScope scope) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (ReferenceEquals(CurrentScope.Value, scope))
            {
                CurrentScope.Value = scope.Parent;
            }
        }
    }

    [GeneratedRegex(
        "(^key$)|(^error$)|(^message$)|([.]message$)|token|password|secret|cookie|authorization|credential|api.?key|client.?id|private.?key|cachekey|connectionstring|dsn|arl|(^body$)|([.]body$)|(^xml$)|([.]xml$)|(^json$)|([.]json$)|header|commandtext|parameters|sessionid|playsessionid|(^response$)|([.]response$)|(^content$)|([.]content$)|payload|exception(?!type$)|preview|reasonphrase|querystring|^code$|^state$|nonce|code_verifier",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveFieldName();
}
