using System.Text.Json;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    private static readonly DateTimeOffset FirstAdded = new(2026, 2, 16, 5, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FirstSyncThatLearnsAddedTimesPublishesOnceWithoutRedoingSongsAndThenStaysPut()
    {
        // The playlist as it was stored before entries carried their added times.
        _source.Snapshot = Snapshot("added-at", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 9401));
        int songRecords, decisions;
        await using (var before = await _factory.CreateDbContextAsync())
        {
            songRecords = await before.ExternalMetadataSnapshots.CountAsync();
            decisions = await before.TrackMatches.CountAsync();
        }

        _source.Snapshot = Snapshot("added-at",
            Entry(0, "one", "source-1", "One") with { SourceAddedAt = FirstAdded },
            Entry(1, "two", "source-2", "Two") with { SourceAddedAt = FirstAdded.AddDays(3) });
        await _service.RunAsync(Context(), new(_link, 9402));
        await _service.RunAsync(Context(), new(_link, 9403));

        await using var db = await _factory.CreateDbContextAsync();
        var snapshots = await db.PlaylistSourceSnapshots.AsNoTracking().Where(item => item.PlaylistLinkId == _link)
            .OrderBy(item => item.SnapshotVersion).ToArrayAsync();
        Assert.Equal(2, snapshots.Length);
        Assert.All(snapshots, snapshot => Assert.NotNull(snapshot.PublishedAt));
        var dated = await db.PlaylistSourceEntries.AsNoTracking().Where(item => item.PlaylistSourceSnapshotId == snapshots[1].Id)
            .OrderBy(item => item.SourcePosition).ToArrayAsync();
        Assert.Equal(new DateTimeOffset?[] { FirstAdded, FirstAdded.AddDays(3) }, dated.Select(item => item.SourceAddedAt));
        Assert.All(await db.PlaylistSourceEntries.AsNoTracking().Where(item => item.PlaylistSourceSnapshotId == snapshots[0].Id).ToArrayAsync(),
            entry => Assert.Null(entry.SourceAddedAt));
        // Times are stored like every other time column, as UTC ticks.
        Assert.Equal(FirstAdded.UtcTicks, await db.Database.SqlQueryRaw<long>(
            "SELECT min(\"SourceAddedAt\") AS Value FROM playlist_source_entries").SingleAsync());
        // Song records and match decisions belong to songs, so the new publication reuses them.
        Assert.Equal(songRecords, await db.ExternalMetadataSnapshots.CountAsync());
        Assert.Equal(decisions, await db.TrackMatches.CountAsync());
        Assert.Equal(dated.Select(item => item.ExternalMetadataSnapshotId), await db.PlaylistSourceEntries.AsNoTracking()
            .Where(item => item.PlaylistSourceSnapshotId == snapshots[0].Id).OrderBy(item => item.SourcePosition)
            .Select(item => item.ExternalMetadataSnapshotId).ToArrayAsync());
    }

    [Fact]
    public async Task PlaylistsWithoutAddedTimesKeepTheFingerprintTheyHadBefore()
    {
        _source.Snapshot = Snapshot("no-times", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        await _service.RunAsync(Context(), new(_link, 9411));

        await using var db = await _factory.CreateDbContextAsync();
        var snapshot = await db.PlaylistSourceSnapshots.AsNoTracking().SingleAsync(item => item.PlaylistLinkId == _link);
        var entries = await db.PlaylistSourceEntries.AsNoTracking().Where(item => item.PlaylistSourceSnapshotId == snapshot.Id)
            .OrderBy(item => item.SourcePosition).ToArrayAsync();
        var songHashes = await db.ExternalMetadataSnapshots.AsNoTracking().ToDictionaryAsync(item => item.Id, item => item.PayloadSha256);
        var earlier = JsonSerializer.Serialize(new
        {
            Name = "Provider Mix",
            Description = "Description",
            ArtworkReferenceKey = "provider-artwork:stable:key",
            entries = _source.Snapshot.Entries.Select((item, index) => new
            {
                item.SourcePosition,
                item.SourceEntryIdHash,
                item.ProviderTrackIdHash,
                metadataSha256 = songHashes[entries[index].ExternalMetadataSnapshotId]
            })
        });
        Assert.Equal(Hash(earlier), snapshot.PayloadSha256);
    }

    [Fact]
    public async Task SyncedPlaylistRowsSayWhenEachSongWasAddedInPlaylistOrder()
    {
        _source.Snapshot = Snapshot("rows-added-at",
            Entry(0, "one", "source-1", "One") with { SourceAddedAt = FirstAdded },
            Entry(1, "two", "source-2", "Two")) with
        { SourceKind = PlaylistSourceKinds.Feed };
        await _service.RunAsync(Context(), new(_link, 9421));

        var access = new TestBackendLibraryAccess(_factory, "music");
        var playlists = new PlaylistVirtualizationService(_factory, new(_factory, access), access);
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(playlists, Mock.Of<IPlaylistMutationResolver>());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(), PlaylistVirtualizationService.CreateProtocolId(_link), default)).Value));
        var rows = json.RootElement.GetProperty("Items").EnumerateArray().ToArray();

        Assert.Equal(["One", "Two"], rows.Select(row => row.GetProperty("Name").GetString()));
        Assert.Equal("2026-02-16T05:00:00.0000000Z", rows[0].GetProperty("AllstarrPlaylistAddedAt").GetString());
        Assert.False(rows[1].TryGetProperty("AllstarrPlaylistAddedAt", out _));
    }
}
