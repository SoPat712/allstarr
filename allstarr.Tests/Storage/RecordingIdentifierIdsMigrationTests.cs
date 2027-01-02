using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class RecordingIdentifierIdsMigrationTests
{
    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task UpgradeMakesIdentifiersWithSmallLetterIdsChangeable()
    {
        await using var database = await SqliteTestDatabase.CreateAtAsync("20261231020000_ProviderTrackReferenceIndex");
        var user = new UserRecord { Id = Guid.CreateVersion7(), BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = "listener" };
        var recording = new CanonicalRecordingRecord { Id = Guid.CreateVersion7(), CreatedByUserId = user.Id, PublicId = "ext-allstarr-song-fixture" };
        var id = new Guid("abcdefab-cdef-4abc-8def-abcdefabcdef");
        await using (var before = new AllstarrDbContext(database.Options))
        {
            before.AddRange(user, recording);
            before.Add(new RecordingIdentifierRecord { Id = id, RecordingId = recording.Id, Kind = "isrc", Value = "USRC17607839", Source = "migration" });
            await before.SaveChangesAsync();
            Assert.Equal(1, await before.Database.ExecuteSqlRawAsync("UPDATE recording_identifiers SET Id = lower(Id)"));
            await before.Database.MigrateAsync();
        }

        await using var db = new AllstarrDbContext(database.Options);
        (await db.RecordingIdentifiers.SingleAsync(item => item.Id == id)).Source = "changed";
        Assert.Equal(1, await db.SaveChangesAsync());
    }
}
