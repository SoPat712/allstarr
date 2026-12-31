using allstarr.Core.ListeningHistory;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace allstarr.Tests;

public sealed class BasicListeningHistoryImporterTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SpotifysBasicExportReadsEachPlayFromItsEndMinuteAndCountsShortPlaysAsSkipped()
    {
        var rows = new List<ListeningHistoryImportRow>();
        var scan = await new SpotifyBasicListeningHistoryImporter().ScanAsync(Json(new object[]
        {
            new { endTime = "2026-07-01 12:04", artistName = "Daft Punk", trackName = "Get Lucky", msPlayed = 240_000 },
            new { endTime = "2026-07-01 12:05", artistName = "Daft Punk", trackName = "Instant Crush", msPlayed = 12_000 },
            new { endTime = "not a time", artistName = "Daft Punk", trackName = "Contact", msPlayed = 1 }
        }), new(Now), (row, _) => { rows.Add(row); return ValueTask.CompletedTask; });

        Assert.NotNull(scan);
        Assert.Equal(SpotifyBasicListeningHistoryImporter.FormatName, scan.Format);
        Assert.Equal(2, scan.MusicRows);
        Assert.Equal(1, scan.Completed);
        Assert.Equal(1, scan.Skipped);
        Assert.Equal(1, scan.Malformed);
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 12, 4, 0, TimeSpan.Zero), rows[0].ListenedAt);
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), rows[0].StartedAt);
        Assert.Equal(ListeningHistoryImportClassification.Skipped, rows[1].Classification);
    }

    [Fact]
    public async Task YouTubeMusicTakeoutKeepsOnlyMusicPlaysAndNamesTheArtistWithoutTopic()
    {
        var rows = new List<ListeningHistoryImportRow>();
        var scan = await new YouTubeMusicListeningHistoryImporter().ScanAsync(Zip("Takeout/YouTube and YouTube Music/history/watch-history.json", new object[]
        {
            new { header = "YouTube Music", title = "Watched Get Lucky", titleUrl = "https://music.youtube.com/watch?v=example",
                subtitles = new[] { new { name = "Daft Punk - Topic", url = "https://www.youtube.com/channel/UCexample" } },
                time = "2026-07-01T12:00:30.123Z", products = new[] { "YouTube" } },
            new { header = "YouTube", title = "Watched a cooking video", titleUrl = "https://www.youtube.com/watch?v=other",
                subtitles = new[] { new { name = "Example Kitchen", url = "https://www.youtube.com/channel/UCother" } },
                time = "2026-07-01T13:00:00Z", products = new[] { "YouTube" } },
            new { header = "YouTube Music", title = "Watched a video that has been removed", titleUrl = (string?)null,
                subtitles = Array.Empty<object>(), time = "2026-07-01T14:00:00Z", products = new[] { "YouTube" } }
        }), new(Now), (row, _) => { rows.Add(row); return ValueTask.CompletedTask; });

        Assert.NotNull(scan);
        Assert.Equal(1, scan.MusicRows);
        Assert.Equal(1, scan.NonTrack);
        Assert.Equal(1, scan.Malformed);
        var row = Assert.Single(rows);
        Assert.Equal("Get Lucky", row.Title);
        Assert.Equal("Daft Punk", row.Artist);
        Assert.Equal("youtube", row.SourceService);
    }

    [Fact]
    public async Task OtherExportsAreLeftToTheirOwnReadersAndTheRoughExportsGetWiderWindows()
    {
        var extended = Json(new object[] { new { ts = "2026-07-01T12:00:00Z", ms_played = 1000, master_metadata_track_name = "Song" } });
        Assert.Null(await new SpotifyBasicListeningHistoryImporter().ScanAsync(extended, new(Now)));
        Assert.Null(await new YouTubeMusicListeningHistoryImporter().ScanAsync(Json(new object[]
            { new { endTime = "2026-07-01 12:04", artistName = "A", trackName = "B", msPlayed = 1 } }), new(Now)));
        Assert.Equal(TimeSpan.FromSeconds(90), ListeningHistoryDuplicateWindows.For(SpotifyBasicListeningHistoryImporter.FormatName));
        Assert.Equal(TimeSpan.FromSeconds(240), ListeningHistoryDuplicateWindows.For(YouTubeMusicListeningHistoryImporter.FormatName));
        Assert.Equal(TimeSpan.FromSeconds(10), ListeningHistoryDuplicateWindows.For("spotify-extended-streaming-history"));
    }

    private static MemoryStream Json(object[] rows) => new(JsonSerializer.SerializeToUtf8Bytes(rows));

    private static MemoryStream Zip(string name, object[] rows)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry(name).Open();
            entry.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows)));
        }
        stream.Position = 0;
        return stream;
    }
}
