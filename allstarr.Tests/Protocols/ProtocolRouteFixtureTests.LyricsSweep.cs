using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task LyricsSweep_ReadsEachSongOnceAndGoesOnAfterARestart()
    {
        var known = Guid.NewGuid();
        using var factory = ClientLyricsFactory(known, new());
        using var client = CreateClientApiClient(factory);
        var (owner, _) = await SeedClientLyricsAsync(factory, known);
        var now = DateTimeOffset.UtcNow;
        // One song shown three times: a sweep reads it once.
        for (var shown = 0; shown < 3; shown++) await AddShownSongAsync(factory, owner, known, now.AddHours(-shown));

        var read = new List<Guid>();
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(service => service.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderActorContext _, string id, CancellationToken _) =>
            {
                read.Add(Guid.Parse(id));
                return [new Song { Id = "ext-deezer-song-" + id, ExternalProvider = "deezer", ExternalId = id, Title = "Fixture", Artist = "Artist", CanonicalRecordingId = Guid.Parse(id) }];
            });
        string path = "";
        // Each run has its own worker and its own copy of the index, as after a restart.
        async Task<Guid[]> SweepAfterRestartAsync()
        {
            read.Clear();
            using var index = new LyricsSearchIndex(factory.Services.GetRequiredService<StorageOptions>());
            path = index.DatabasePath;
            await ActivatorUtilities.CreateInstance<LibraryLyricsIndexer>(factory.Services, identities.Object, index, new LyricsSearchChanges()).SweepAsync(default);
            return [.. read];
        }

        Assert.Equal([known], await SweepAfterRestartAsync());
        Assert.Empty(await SweepAfterRestartAsync());

        // New songs come first, the newest of them leading, before one that is only read again.
        var older = await AddSongAsync(factory, owner);
        await AddShownSongAsync(factory, owner, older, now.AddMinutes(1));
        var newer = await AddSongAsync(factory, owner);
        await AddShownSongAsync(factory, owner, newer, now.AddMinutes(2));
        await AddShownSongAsync(factory, owner, known, now.AddMinutes(3));
        Assert.Equal([newer, older, known], await SweepAfterRestartAsync());
        Assert.Empty(await SweepAfterRestartAsync());

        // Every song is read again once its last read is a week old.
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            await using var age = db.CreateCommand();
            age.CommandText = "UPDATE library_state SET read_at=read_at-$age";
            age.Parameters.AddWithValue("$age", (LibraryLyricsIndexer.ReadAgainAfter + TimeSpan.FromHours(1)).Ticks);
            Assert.Equal(3, await age.ExecuteNonQueryAsync());
        }
        Assert.Equal(3, (await SweepAfterRestartAsync()).Distinct().Count());
        Assert.Empty(await SweepAfterRestartAsync());
    }

    private static async Task<Guid> AddSongAsync(ProtocolFactory factory, Guid owner)
    {
        var recording = Guid.NewGuid();
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Title = "Fixture", Revision = 1 });
        db.ProviderTrackIdentities.Add(new()
        {
            Id = Guid.NewGuid(),
            CanonicalRecordingId = recording,
            ProviderId = "deezer",
            ExternalId = recording.ToString("N"),
            ExternalIdHash = CanonicalCatalogKeys.Hash(recording.ToString("N")),
            ResourceKind = ProviderResourceKind.Track,
            Scope = ProviderIdentityScope.Catalog,
            Verification = ProviderIdentityVerification.Verified,
            VerificationMethod = "isrc",
            DecisionVersion = 1,
            Revision = 1
        });
        await db.SaveChangesAsync();
        return recording;
    }

    private static async Task AddShownSongAsync(ProtocolFactory factory, Guid owner, Guid recording, DateTimeOffset at)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var identity = await db.ProviderTrackIdentities.AsNoTracking().SingleAsync(item => item.CanonicalRecordingId == recording);
        var version = await db.ExternalMetadataSnapshots.CountAsync(item => item.ProviderTrackIdentityId == identity.Id) + 1;
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            ProviderTrackIdentityId = identity.Id,
            BackendInstanceId = "primary",
            BackendPrincipalId = "listener",
            Protocol = "jellyfin",
            ProviderId = identity.ProviderId,
            ResourceKind = version == 1 ? "track" : "playback-metadata",
            ExternalIdHash = identity.ExternalIdHash,
            SnapshotVersion = version,
            ProviderRevision = "1",
            PayloadSha256 = CanonicalCatalogKeys.Hash("{}"),
            CorrelationId = "lyrics-sweep",
            RetrievedAt = at
        });
        await db.SaveChangesAsync();
    }
}
