using allstarr.Core.Releases;
using allstarr.Services.MusicBrainz;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    private const string LabelId = "20000000-0000-0000-0000-000000000001", OtherLabelId = "20000000-0000-0000-0000-000000000002";

    private static MusicBrainzRelease LabelRelease(string groupId, string title, string date, string labelId = LabelId, params string[] secondary) => new()
    {
        Id = Guid.NewGuid().ToString("D"),
        Title = title,
        Date = date,
        Status = "Official",
        ArtistCredit = [new() { Name = "Label Artist", Artist = new() { Id = Mbid(7), Name = "Label Artist" } }],
        ReleaseGroup = new() { Id = groupId, Title = title, PrimaryType = "Album", SecondaryTypes = secondary.ToList() },
        LabelInfo = [new() { Label = new() { Id = labelId, Name = "Example Records" } }]
    };

    [Fact]
    public async Task Followed_labels_bring_their_new_releases_into_the_inbox_from_one_search_a_day()
    {
        var queries = new List<string>();
        var musicBrainz = new Mock<IMusicBrainzCatalogClient>();
        musicBrainz.Setup(item => item.SearchLabelsAsync("Example", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicBrainzLabel> { new() { Id = LabelId.ToUpperInvariant(), Name = "Example Records", Country = "GB" }, new() { Id = "not-an-id", Name = "Broken" } });
        musicBrainz.Setup(item => item.SearchReleasesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string query, int _, CancellationToken _) =>
            {
                queries.Add(query);
                return new MusicBrainzReleaseSearchResponse
                {
                    Count = 4,
                    Releases =
                    [
                        LabelRelease("30000000-0000-0000-0000-000000000001", "Label Album", "2026-10-21"),
                        LabelRelease("30000000-0000-0000-0000-000000000001", "Label Album", "2026-10-25"),
                        LabelRelease("30000000-0000-0000-0000-000000000002", "Label Hits", "2026-10-22", LabelId, "Compilation"),
                        LabelRelease("30000000-0000-0000-0000-000000000003", "Elsewhere", "2026-10-23", OtherLabelId)
                    ]
                };
            });
        _service = new(_factory, _clock, _router.Object, _settings.Object, musicBrainz: musicBrainz.Object);

        var found = Assert.Single(await _service.SearchLabelsAsync("Example"));
        Assert.Equal((LabelId, "Example Records", "GB"), (found.MusicBrainzLabelId, found.Name, found.Country));
        await _service.FollowLabelAsync(_first, found, true);
        await _service.RefreshLabelReleasesAsync(_first);
        await _service.RefreshLabelReleasesAsync(_first);
        Assert.Equal($"laid:({LabelId}) AND date:[2026-08-29 TO 2026-10-28] AND status:official", Assert.Single(queries));

        var inbox = await _service.ReadAsync(_first);
        var entry = Assert.Single(inbox.Entries);
        Assert.Equal(("Label Album", "Label Artist", "2026-10-21"), (entry.Title, entry.Artist, entry.ReleaseDate));
        Assert.Equal("Example Records", entry.Sources.Single().Label);
        Assert.Equal("compilation", Assert.Single(inbox.Excluded).ExclusionReason);
        var status = Assert.Single(await _service.ListLabelsAsync(_first));
        Assert.Equal(("known", 2), (status.Status, status.Releases));

        await _service.FollowLabelAsync(_first, new(LabelId, ""), false);
        Assert.Empty(await _service.ListLabelsAsync(_first));
        Assert.Empty((await _service.ReadAsync(_first)).Entries);
        await Assert.ThrowsAsync<ArgumentException>(() => _service.FollowLabelAsync(_first, new("not-an-id", "Broken"), true));
    }
}
