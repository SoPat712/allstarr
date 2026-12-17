using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class DurableStorageInitialCreateTests
{
    [Fact]
    public async Task ANewDatabaseIsBuiltWithoutMigrationWarnings_TheirNotesStayAtDebug()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        var logs = new CapturingLoggerFactory();
        var factory = new Factory(new DbContextOptionsBuilder<AllstarrDbContext>(database.Options).UseLoggerFactory(logs).Options);
        var storage = database.StorageOptions;
        var state = new DurableStorageState(storage);

        await new DurableStorageInitializer(factory, storage, state, NullLogger<DurableStorageInitializer>.Instance,
                new DurableBackupService(factory, storage, state,
                    new SecretStoreOptions { KeyRingPath = Path.Combine(storage.DataDirectory, "keyring.json") }))
            .StartAsync(CancellationToken.None);

        Assert.Equal(DurableStorageReadiness.Ready, state.GetSnapshot().Readiness);
        var migrations = logs.Entries.Where(entry => entry.Category.StartsWith(DbLoggerCategory.Migrations.Name, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(migrations, entry => entry.Level >= LogLevel.Warning);
        // The notes are still written, at debug, so the change is a level and not a lost message.
        Assert.Contains(migrations, entry => entry.Level == LogLevel.Debug &&
            entry.EventId == RelationalEventId.NonTransactionalMigrationOperationWarning.Id);
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }

    private sealed record Entry(string Category, LogLevel Level, int EventId);

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private readonly List<Entry> _entries = [];
        public IReadOnlyList<Entry> Entries { get { lock (_entries) return _entries.ToArray(); } }
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        private sealed class Logger(CapturingLoggerFactory owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner._entries) owner._entries.Add(new(category, logLevel, eventId.Id));
            }
        }
    }
}
