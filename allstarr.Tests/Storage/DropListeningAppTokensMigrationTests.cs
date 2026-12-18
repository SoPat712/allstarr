using allstarr.Core.Intelligence;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class DropListeningAppTokensMigrationTests
{
    private const string Previous = "20261217020000_DropShelvedIntelligence";
    private const string Target = "20261217020100_DropListeningAppTokens";

    [Fact]
    public async Task UpgradeRemovesListeningAppTokensAndTheirSecretsButKeepsPlaysAndOtherSecrets()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        var listener = Guid.CreateVersion7();
        var tokenSecret = Guid.CreateVersion7();
        var otherSecret = Guid.CreateVersion7();
        db.Users.Add(new() { Id = listener, BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = "listener", Enabled = true });
        db.SecretReferences.Add(new() { Id = tokenSecret, UserId = listener, Purpose = "listening-intake-token", ActiveVersion = 1 });
        db.SecretReferences.Add(new() { Id = otherSecret, UserId = listener, Purpose = "provider-account", ActiveVersion = 1 });
        foreach (var reference in new[] { tokenSecret, otherSecret })
            db.Set<SecretVersionRecord>().Add(new()
            {
                Id = Guid.CreateVersion7(),
                SecretReferenceId = reference,
                Version = 1,
                KeyId = "fixture-key",
                Nonce = [1],
                Ciphertext = [2],
                AuthenticationTag = [3]
            });
        db.ListeningEvents.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = listener,
            Protocol = "jellyfin",
            BackendInstanceId = "fixture",
            OccurrenceKey = new string('a', 64),
            State = ListeningEventState.Completed,
            SourceKind = "listenbrainz-api",
            TrackReference = "listenbrainz:track"
        });
        await db.SaveChangesAsync();
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = $"""
                INSERT INTO listening_intake_tokens ("Id","OwnerUserId","Protocol","BackendInstanceId","SecretReferenceId","RelayExternally","CreatedAt")
                VALUES ('{Guid.CreateVersion7().ToString().ToUpperInvariant()}','{listener.ToString().ToUpperInvariant()}','jellyfin','fixture',
                    '{tokenSecret.ToString().ToUpperInvariant()}',0,0)
                """;
            await command.ExecuteNonQueryAsync();
        }

        await migrator.MigrateAsync(Target);

        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'listening_intake_tokens'";
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        Assert.Equal([otherSecret], await db.SecretReferences.AsNoTracking().Select(item => item.Id).ToArrayAsync());
        Assert.Equal([otherSecret], await db.Set<SecretVersionRecord>().AsNoTracking().Select(item => item.SecretReferenceId).ToArrayAsync());
        Assert.Equal("listenbrainz-api", (await db.ListeningEvents.AsNoTracking().SingleAsync()).SourceKind);
    }
}
