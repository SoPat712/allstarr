using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;

namespace allstarr.Tests;

public sealed class SqliteConnectionPoolTests
{
    // Up to Microsoft.Data.Sqlite 10.0.12 the pool could give one connection to two openers while it grew, so one
    // request's work ran inside another's transaction, or failed because the connection was busy.
    [Fact]
    public async Task ConnectionsOpenedTogetherAreNeverTheSameOne()
    {
        const int openers = 32;
        await using var database = await SqliteTestDatabase.CreateAsync();
        var connectionString = new StorageOptions
        {
            DataDirectory = Path.GetDirectoryName(database.DatabasePath)!,
            DatabaseFileName = Path.GetFileName(database.DatabasePath)
        }.ConnectionString;
        var shared = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var together = new Barrier(openers);
        for (var round = 0; round < 1500 && shared == 0 && clock.Elapsed < TimeSpan.FromSeconds(8); round++)
        {
            using (var pooled = new SqliteConnection(connectionString)) SqliteConnection.ClearPool(pooled);
            var handles = new nint[openers];
            await Task.WhenAll(Enumerable.Range(0, openers).Select(index => Task.Factory.StartNew(() =>
            {
                using var connection = new SqliteConnection(connectionString);
                together.SignalAndWait();
                connection.Open();
                handles[index] = connection.Handle!.DangerousGetHandle();
                together.SignalAndWait();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
            shared = openers - handles.Distinct().Count();
        }

        Assert.Equal(0, shared);
    }
}
