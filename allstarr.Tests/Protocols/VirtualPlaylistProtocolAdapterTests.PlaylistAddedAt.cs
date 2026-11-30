using System.Text.Json;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Tests;

public sealed partial class VirtualPlaylistProtocolAdapterTests
{
    [Fact]
    public async Task PlaylistRowsSayWhenTheServiceAddedEachSongAndLeaveHandAddedSongsUnknown()
    {
        var added = new DateTimeOffset(2026, 2, 16, 5, 0, 0, TimeSpan.Zero);
        // A song added on the media server reaches the playlist from the server's own playlist, with its own fields.
        var handAdded = PlaylistVirtualizationService.ToTargetVirtualTracks(new BackendPlaylistSnapshot("target", "Road Trip",
            [new BackendPlaylistMember("hand-added", "entry-hand", 1000,
                """{"Id":"hand-added","Name":"Hand added","Type":"Audio","DateCreated":"2025-05-01T00:00:00.0000000Z"}""")],
            "fingerprint")).Single() with
        { SourcePosition = 13 };
        var model = Model() with
        {
            Tracks =
            [
                Model().Tracks[0] with { SourceAddedAt = added },
                Model().Tracks[1],
                Model().Tracks[2] with { SourceAddedAt = added.AddDays(3).ToOffset(TimeSpan.FromHours(-5)) },
                handAdded
            ]
        };
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model), new StubJellyfinMutationResolver(null));

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(
            await adapter.ReadItemsAsync(Context(ProtocolKind.Jellyfin), ProtocolId, default)).Value));
        var rows = json.RootElement.GetProperty("Items").EnumerateArray().ToArray();

        Assert.Equal(["jellyfin-local-b", "jellyfin-local-a", "allstarr-unresolved-source-hash", "hand-added"],
            rows.Select(row => row.GetProperty("Id").GetString()));
        Assert.Equal("2026-02-16T05:00:00.0000000Z", rows[0].GetProperty("AllstarrPlaylistAddedAt").GetString());
        Assert.False(rows[1].TryGetProperty("AllstarrPlaylistAddedAt", out _));
        Assert.Equal("2026-02-19T05:00:00.0000000Z", rows[2].GetProperty("AllstarrPlaylistAddedAt").GetString());
        Assert.False(rows[3].TryGetProperty("AllstarrPlaylistAddedAt", out _));
        Assert.Equal("2025-05-01T00:00:00.0000000Z", rows[3].GetProperty("DateCreated").GetString());
    }
}
