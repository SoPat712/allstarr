using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using allstarr.Controllers.ClientApi;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Xunit.Abstractions;

namespace allstarr.Tests;

[Collection("Performance")]
public sealed class RankedSearchSnapshotsPerformanceTests(ITestOutputHelper output)
{
    private const string Query = "silver river";

    [Fact]
    public async Task ThirteenAnswersMakeOneListWhicheverComesFirstAndEachOfTwoThousandRowsIsScoredOnce()
    {
        var forward = await FinalSongsAsync(Enumerable.Range(0, 13).ToArray());
        var backward = await FinalSongsAsync(Enumerable.Range(0, 13).Reverse().ToArray());

        Assert.Equal(2000, forward.Length);
        Assert.Equal(forward, backward);
        var bands = forward.Select(row => SearchResultOrder.Band(row.Score)).ToArray();
        // Only what most sources have at the top stands before rows that fit one step better, and only its first copy.
        var early = Enumerable.Range(0, bands.Length).Where(at => bands[at..].Max() > bands[at]).ToArray();
        Assert.All(early, at => Assert.Equal(bands[at] + 5, bands[at..].Max()));
        Assert.Equal(early.Length, early.Select(at => int.Parse(forward[at].Id["song-".Length..], System.Globalization.CultureInfo.InvariantCulture) % 5).Distinct().Count());
    }

    private async Task<(string Id, double Score)[]> FinalSongsAsync(int[] answering)
    {
        using var process = Process.GetCurrentProcess();
        var rows = MakeRows();
        var clock = new ManualTimeProvider();
        var emitted = Channel.CreateUnbounded<JsonNode>();
        var snapshots = new RankedSearchSnapshots(Query, rows.Length, ["songs"], "missing", clock,
            (value, _) => { emitted.Writer.TryWrite(RankedSearchSnapshotJson.Of(value)); return Task.CompletedTask; },
            sourceOrder: Enumerable.Range(0, 13).Select(batch => "source-" + batch).ToArray());
        var cpu = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var running = snapshots.RunAsync(CancellationToken.None);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        (string Id, double Score)[] last = [];
        for (var answer = 0; answer < answering.Length; answer++)
        {
            await snapshots.AddAsync("source-" + answering[answer], Batch(rows, answering[answer]), CancellationToken.None);
            if (answer == 12) snapshots.Complete([]);
            var delay = TimeSpan.FromMilliseconds(answer == 0 ? 400 : 250);
            if (answer != 12)
            {
                await clock.WaitForTimersAsync(delay);
                clock.Advance(delay);
            }
            var value = await emitted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(answer + 1, value["revision"]!.GetValue<int>());
            Assert.Equal(answer == 12, value["done"]!.GetValue<bool>());
            last = ReadRows(value["sections"]!["songs"]!);
        }
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        process.Refresh();
        Assert.All(rows, row => Assert.Single(row.Scores));
        Assert.False(emitted.Reader.TryRead(out _));
        output.WriteLine($"2000 songs in 13 snapshots: CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds:F1} ms, wall {watch.Elapsed.TotalMilliseconds:F1} ms");
        return last;
    }

    [Fact]
    public async Task CancellationAfterFirstWriteStopsPublishingAndReleasesAnUnacceptedAdd()
    {
        var clock = new ManualTimeProvider();
        using var stop = new CancellationTokenSource();
        var writes = 0;
        Task? pending = null;
        RankedSearchSnapshots? snapshots = null;
        snapshots = new(Query, 10, ["songs"], "missing", clock, (_, _) =>
        {
            writes++;
            pending = snapshots!.AddAsync("unfinished", [MakeRow(1)], stop.Token);
            stop.Cancel();
            return Task.CompletedTask;
        });
        var running = snapshots.RunAsync(stop.Token);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        await snapshots.AddAsync("first", [MakeRow(0)], stop.Token);
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(400));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, writes);
    }

    private static RankedSearchRow[] MakeRows() => Enumerable.Range(0, 2000).Select(MakeRow).ToArray();
    private static RankedSearchRow MakeRow(int index)
    {
        var song = new Song
        {
            Id = "song-" + index,
            Title = (index % 5) switch
            {
                0 => "Silver River",
                1 => "Silver Rivers",
                2 => "Riverbank",
                3 => "Silver River Evening",
                _ => "Silver Night"
            },
            Artist = "North Ensemble",
            Duration = 200
        };
        return new RankedSearchRow(new JsonObject { ["Id"] = song.Id, ["score"] = 0d }, "songs", Song: song);
    }

    private static RankedSearchRow[] Batch(RankedSearchRow[] rows, int batch) => rows[(batch * rows.Length / 13)..((batch + 1) * rows.Length / 13)];
    private static (string Id, double Score)[] ReadRows(JsonNode value) => value.AsArray()
        .Select(row => (row!["Id"]!.GetValue<string>(), row["score"]!.GetValue<double>())).ToArray();
}
