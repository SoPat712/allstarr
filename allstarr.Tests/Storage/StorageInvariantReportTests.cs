using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using allstarr.Core.Storage.Invariants;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace allstarr.Tests;

/// <summary>
/// Checks a real database file, such as a copy of a deployment's data, against every storage invariant. It opens the
/// file read-only and writes nothing; ages are measured from the newest job change in the file. Opt-in:
/// <c>ALLSTARR_INVARIANTS_DB=/path/to/allstarr.db dotnet test --filter FullyQualifiedName~StorageInvariantReportTests</c>
/// with <c>--logger "console;verbosity=detailed"</c> to see the report. It fails when any invariant finds rows.
/// </summary>
public sealed class StorageInvariantReportTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReportInvariantsForDatabaseFile()
    {
        var path = Environment.GetEnvironmentVariable("ALLSTARR_INVARIANTS_DB");
        if (string.IsNullOrWhiteSpace(path))
        {
            output.WriteLine("The database report is opt-in and was not run; set ALLSTARR_INVARIANTS_DB to run it.");
            return;
        }
        path = Path.GetFullPath(path);
        Assert.True(File.Exists(path), "ALLSTARR_INVARIANTS_DB must name an existing database file.");

        // The running app's own registry knows every built-in service and alias; installed extensions are read from
        // the checked file itself.
        using var host = new RegistryHost();
        var registry = host.Services.GetRequiredService<IProviderRegistry>();

        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var db = new AllstarrDbContext(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite(connection).Options);
        var now = await StorageInvariants.LatestActivityAsync(db, default) ?? DateTimeOffset.UtcNow;
        var results = await StorageInvariants.RunAsync(new(db, now, id => registry.TryGet(id, out _)), default);

        output.WriteLine($"Checked {results.Count} invariants as of {now:u}.");
        foreach (var result in results)
        {
            var status = result.Error != null ? "ERROR" : result.Skipped != null ? "SKIPPED" : result.Count == 0 ? "ok" : "FOUND";
            output.WriteLine($"{status,-7} {result.Id}: {result.Count}");
            foreach (var example in result.Examples) output.WriteLine($"          {example}");
            if (result.Error != null) output.WriteLine($"          {result.Error}");
            if (result.Skipped != null) output.WriteLine($"          {result.Skipped}");
        }
        Assert.All(results, result => Assert.True(result.Passed, $"{result.Id}: {result.Count} {result.Error}"));
    }
}
