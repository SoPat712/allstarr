using allstarr.Core.Capabilities;
using allstarr.Core.Storage;
using allstarr.Core.Storage.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class ProviderIdentityHashIndexMigrationTests
{
    private const string Previous = "20261214020000_StoredDocumentKindIndex";

    [Fact]
    public async Task PlaylistReadsFindSourceIdentitiesByIdOrHashWithoutReadingEveryIdentity()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        // The same query shape the playlist readers send: identities linked by id, or found by their source hash.
        var identityIds = new[] { Guid.CreateVersion7() };
        var hashes = new[] { new string('a', 64) };
        var lines = db.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                (EF.Parameter(identityIds).Contains(item.Id) || EF.Parameter(hashes).Contains(item.ExternalIdHash)))
            .ToQueryString().Split('\n');
        var parameters = lines.Where(line => line.StartsWith(".param set ", StringComparison.Ordinal))
            .Select(line => line.Split(' ', 4)).Select(parts => (Name: parts[2], Value: parts[3].Trim().Trim('\'').Replace("''", "'")))
            .ToArray();
        var lookup = string.Join('\n', lines.Where(line => !line.StartsWith(".param", StringComparison.Ordinal)));
        Assert.Equal(2, parameters.Length);
        Assert.Contains("SCAN p", await PlanAsync());

        await migrator.MigrateAsync();

        var plan = await PlanAsync();
        Assert.Contains("MULTI-INDEX OR", plan);
        Assert.Contains($"USING INDEX {ProviderIdentityHashIndex.HashIndexName} (ExternalIdHash=?)", plan);
        Assert.DoesNotContain("SCAN p ", plan + " ");
        await migrator.MigrateAsync(Previous);
        Assert.Contains("SCAN p", await PlanAsync());

        async Task<string> PlanAsync()
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + lookup;
            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync()) rows.Add(reader.GetString(3));
            return string.Join(" | ", rows);
        }
    }
}
