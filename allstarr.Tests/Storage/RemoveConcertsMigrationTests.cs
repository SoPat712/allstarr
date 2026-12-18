using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class RemoveConcertsMigrationTests
{
    [Fact]
    public async Task ConcertSettingsPlacesAndTheTicketmasterKeyAreDeletedAndNothingElse()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261214070000_LibraryBetterCopies");
        var now = DateTimeOffset.UtcNow;
        var listener = new UserRecord
        {
            Id = Guid.CreateVersion7(),
            BackendType = "jellyfin",
            BackendInstanceId = "primary",
            BackendPrincipalId = "listener-one",
            DisplayName = "Listener One",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        };
        db.Users.Add(listener);
        RuntimeSettingRecord Setting(string key, string json) => new()
        {
            Id = Guid.CreateVersion7(),
            Key = key,
            ValueType = RuntimeSettingValueType.String,
            ValueJson = json,
            Source = "fixture",
            CreatedAt = now,
            UpdatedAt = now,
            Revision = 1
        };
        // The household's Ticketmaster key (and an older revoked one), and an AudioMuse key that must stay.
        SecretReferenceRecord Reference(string purpose, DateTimeOffset? revoked = null) =>
            new() { Id = Guid.CreateVersion7(), Purpose = purpose, ActiveVersion = 1, CreatedAt = now, UpdatedAt = now, RevokedAt = revoked };
        SecretVersionRecord Version(SecretReferenceRecord reference) => new()
        {
            Id = Guid.CreateVersion7(),
            SecretReferenceId = reference.Id,
            Version = 1,
            KeyId = "fixture-key",
            Nonce = [1, 2, 3],
            Ciphertext = [4, 5, 6],
            AuthenticationTag = [7, 8, 9],
            CreatedAt = now
        };
        var ticketmaster = Reference("ticketmaster-api-key");
        var revoked = Reference("ticketmaster-api-key", now);
        var audioMuse = Reference("audiomuse-api-key");
        db.SecretReferences.AddRange(ticketmaster, revoked, audioMuse);
        db.SecretVersions.AddRange(Version(ticketmaster), Version(revoked), Version(audioMuse));
        db.RuntimeSettings.AddRange(Setting("Concerts:Ticketmaster:KeyReference", $"\"{ticketmaster.Id:D}\""), Setting("Concerts:CountryCode", "\"DE\""),
            Setting("Concerts:City", "\"Berlin\""), Setting("AudioMuse:KeyReference", $"\"{audioMuse.Id:D}\""));
        ExternalMetadataSnapshotRecord Snapshot(string kind) => new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = listener.Id,
            Protocol = listener.BackendType,
            BackendInstanceId = listener.BackendInstanceId,
            BackendPrincipalId = listener.BackendPrincipalId,
            ProviderId = "allstarr",
            ResourceKind = kind,
            ExternalIdHash = new string('a', 64),
            SnapshotVersion = 1,
            ProviderRevision = "1",
            PayloadJson = "{}",
            PayloadSha256 = new string('b', 64),
            CorrelationId = "releases",
            RetrievedAt = now
        };
        db.ExternalMetadataSnapshots.AddRange(Snapshot("concert-place"), Snapshot("release-follows"));
        await db.SaveChangesAsync();

        await migrator.MigrateAsync("20261217090000_RemoveConcerts");

        db.ChangeTracker.Clear();
        Assert.Equal(["AudioMuse:KeyReference"], await db.RuntimeSettings.AsNoTracking().Select(item => item.Key).ToArrayAsync());
        Assert.Equal([audioMuse.Id], await db.SecretReferences.AsNoTracking().Select(item => item.Id).ToArrayAsync());
        Assert.Equal([audioMuse.Id], await db.SecretVersions.AsNoTracking().Select(item => item.SecretReferenceId).ToArrayAsync());
        Assert.Equal(["release-follows"], await db.ExternalMetadataSnapshots.AsNoTracking().Select(item => item.ResourceKind).ToArrayAsync());
    }
}
