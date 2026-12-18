using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace allstarr.Tests;

public sealed partial class DurableJobQueueTests
{
    // A write the database refused because it was busy is not a duplicate request. Enqueueing must surface it as the
    // retryable storage conflict it is, not look the job up again and fail with an unrelated error.
    [Fact]
    public async Task Enqueue_ReportsABusyDatabaseAsARetryableConflict()
    {
        var options = new DbContextOptionsBuilder<AllstarrDbContext>(_database.Options)
            .AddInterceptors(new BusyOnSave()).Options;
        var queue = new DurableJobQueue(new TestDbContextFactory(options), _options, new JobPayloadPolicy(_options), _clock);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => queue.EnqueueAsync(new DurableJobEnqueueRequest<object>(
            "busy-write", "busy-1", new { itemId = "busy-1" }, _userId)));

        Assert.True(DbErrors.IsTransientConflict(error), error.GetType().Name + ": " + error.Message);
        await using var context = await _factory.CreateDbContextAsync();
        Assert.False(await context.Jobs.AnyAsync());
    }

    private sealed class BusyOnSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("An error occurred while saving the entity changes.",
                new SqliteException("SQLite Error 5: 'database is locked'.", 5));
    }
}
