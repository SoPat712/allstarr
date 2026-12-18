using System.Data.Common;
using System.Diagnostics;
using allstarr.Core.Music;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace allstarr.Tests;

public sealed partial class TasteServiceTests
{
    // Radio and autoplay rank inside a budget of a few seconds; a listener with a long history took longer than that to
    // read again after any new tag, so every ranking ran out of time and the radio answered nothing.
    [Fact]
    public async Task Ranking_AnswersFromTheLastReadTasteWhileALongHistoryIsReadAgain()
    {
        await using var fixture = await Fixture.Create();
        var history = new HeldHistory();
        var factory = new HeldFactory(fixture.Factory.Options, history);
        fixture.Service = new TasteService(factory, fixture.Tags, fixture.Clock);
        var rock = await fixture.Song("rock", "Rock singer");
        var pop = await fixture.Song("pop", "Pop singer");
        for (var i = 0; i < 6; i++)
        {
            fixture.Session = $"rock-{i}";
            await fixture.Play(rock);
        }
        Assert.Equal(rock.Id, (await fixture.Service.RankAsync(fixture.User, [pop, rock]))[0].Id);

        // A new tag a while later, as background tag work saves all the time.
        await fixture.Song("jazz", "Other singer");
        fixture.Clock.UtcNow += TimeSpan.FromMinutes(2);
        history.Hold();
        var watch = Stopwatch.StartNew();
        var ranked = await fixture.Service.RankAsync(fixture.User, [pop, rock]);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Ranking waited {watch.Elapsed} for the history");
        Assert.Equal(rock.Id, ranked[0].Id);
        // The newer taste is read in the background, where it waits on the held history.
        Assert.True(SpinWait.SpinUntil(() => history.Held > 0, TimeSpan.FromSeconds(10)), "The newer taste is read in the background");

        // A listener whose taste was never read is ranked by their saved learning once the brief wait runs out.
        var cold = new TasteService(factory, fixture.Tags, fixture.Clock);
        watch.Restart();
        ranked = await cold.RankAsync(fixture.User, [pop, rock]);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Ranking waited {watch.Elapsed} for the history");
        Assert.Equal(rock.Id, ranked[0].Id);
        history.Release();
    }

    private sealed class HeldHistory : DbCommandInterceptor
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool holding;
        private int held;
        public int Held => Volatile.Read(ref held);
        public void Hold() => holding = true;
        public void Release() => released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (holding && command.CommandText.Contains("\"listening_events\"", StringComparison.Ordinal) &&
                !command.CommandText.Contains("COUNT(", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref held);
                await released.Task;
            }
            return result;
        }
    }

    private sealed class HeldFactory(DbContextOptions<AllstarrDbContext> options, HeldHistory history) : IDbContextFactory<AllstarrDbContext>
    {
        private readonly DbContextOptions<AllstarrDbContext> held =
            new DbContextOptionsBuilder<AllstarrDbContext>(options).AddInterceptors(history).Options;
        public AllstarrDbContext CreateDbContext() => new(held);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
