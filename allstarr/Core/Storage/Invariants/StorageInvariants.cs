using allstarr.Core.Capabilities;
using allstarr.Core.Operations;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage.Invariants;

/// <summary>
/// One state the database should never hold, with the query that finds it. Foreign keys and triggers already guard
/// most ownership; these cover what they cannot: work records whose durable job ended, references kept by convention,
/// and service names only the provider registry can resolve.
/// </summary>
public sealed record StorageInvariant(
    string Id,
    string Description,
    Func<StorageInvariantScope, CancellationToken, Task<StorageInvariantFinding>> FindAsync);

/// <summary>How many rows break an invariant, with a few row ids or service names to start looking from.</summary>
public sealed record StorageInvariantFinding(int Count, IReadOnlyList<string> Examples, string? Skipped = null)
{
    public static readonly StorageInvariantFinding None = new(0, []);
}

public sealed record StorageInvariantResult(
    string Id,
    string Description,
    int Count,
    IReadOnlyList<string> Examples,
    string? Skipped = null,
    string? Error = null)
{
    public bool Passed => Count == 0 && Error == null;
}

/// <summary>
/// What a check reads: the database, the time it treats as now, and whether a service id is registered (aliases
/// included). Without a registry the service-name check reports itself skipped.
/// </summary>
public sealed class StorageInvariantScope(AllstarrDbContext db, DateTimeOffset now, Func<string, bool>? isRegisteredProvider = null)
{
    public AllstarrDbContext Db { get; } = db;
    public DateTimeOffset Now { get; } = now;
    public Func<string, bool>? IsRegisteredProvider { get; } = isRegisteredProvider;
}

public static class StorageInvariants
{
    public const int ExampleLimit = 5;

    public static IReadOnlyList<StorageInvariant> All => StorageInvariantCatalog.All;

    /// <summary>Runs every check; one that fails to run reports its error and the rest still run.</summary>
    public static async Task<IReadOnlyList<StorageInvariantResult>> RunAsync(StorageInvariantScope scope, CancellationToken token)
    {
        var results = new List<StorageInvariantResult>(All.Count);
        foreach (var invariant in All)
        {
            try
            {
                var finding = await invariant.FindAsync(scope, token);
                results.Add(new(invariant.Id, invariant.Description, finding.Count, finding.Examples, finding.Skipped));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                results.Add(new(invariant.Id, invariant.Description, 0, [],
                    Error: $"{error.GetType().Name}: {SafeOperationalText.Sanitize(error.Message, 300)}"));
            }
        }
        return results;
    }

    /// <summary>
    /// The newest durable job change, which stands in for now when checking a copy of a database: ages are measured
    /// from when the copy was taken, not from when it is read.
    /// </summary>
    public static async Task<DateTimeOffset?> LatestActivityAsync(AllstarrDbContext db, CancellationToken token) =>
        await db.Jobs.AsNoTracking().MaxAsync(job => (DateTimeOffset?)job.UpdatedAt, token);

    internal static async Task<StorageInvariantFinding> FindAsync(IQueryable<Guid> ids, CancellationToken token, string? label = null)
    {
        var count = await ids.CountAsync(token);
        if (count == 0) return StorageInvariantFinding.None;
        var examples = await ids.OrderBy(id => id).Take(ExampleLimit).ToListAsync(token);
        return new(count, examples.Select(id => label == null ? id.ToString("D") : $"{label}:{id:D}").ToArray());
    }

    internal static StorageInvariantFinding Combine(params StorageInvariantFinding[] findings) =>
        new(findings.Sum(item => item.Count), findings.SelectMany(item => item.Examples).Take(ExampleLimit).ToArray());
}

/// <summary>Runs the catalogue against the application's own database, with its provider registry and clock.</summary>
public sealed class StorageInvariantChecker(
    IDbContextFactory<AllstarrDbContext> factory,
    IProviderRegistry registry,
    IPlatformClock clock)
{
    public async Task<IReadOnlyList<StorageInvariantResult>> RunAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await StorageInvariants.RunAsync(new(db, clock.UtcNow, id => registry.TryGet(id, out _)), token);
    }
}
