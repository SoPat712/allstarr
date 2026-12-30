using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.NewReleases;
using allstarr.Core.Settings;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    private ProviderAlbumMetadata Titled(string id, string title, string type = "album", string date = "2026-10-20",
        params (string Title, string? Isrc, int Seconds)[] songs) =>
        new(new("deezer", ProviderResourceKind.Album, id), title, [new("Artist", new("deezer", ProviderResourceKind.Artist, "a"))],
            trackCount: songs.Length == 0 ? null : songs.Length, releaseDate: date, isExplicit: false, releaseType: type,
            tracks: songs.Select((song, index) => new ProviderTrackMetadata(new("deezer", ProviderResourceKind.Track, id + index),
                song.Title, [new("Artist")], duration: TimeSpan.FromSeconds(song.Seconds), isrc: song.Isrc, isExplicit: false)));

    private void HouseholdSwitches(bool live = false, bool remixes = false, bool compilations = false) =>
        _settings.Setup(value => value.GetManyAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, EffectiveRuntimeSetting>
            {
                [ReleaseSettingKeys.IncludeLive] = Setting(ReleaseSettingKeys.IncludeLive, live),
                [ReleaseSettingKeys.IncludeRemixes] = Setting(ReleaseSettingKeys.IncludeRemixes, remixes),
                [ReleaseSettingKeys.IncludeCompilations] = Setting(ReleaseSettingKeys.IncludeCompilations, compilations)
            });

    private EffectiveRuntimeSetting Setting(string key, bool value) => new(key, RuntimeSettingValueType.Boolean, value,
        value ? "true" : "false", RuntimeSettingOrigin.Durable, 0, null, _clock.UtcNow, _clock.UtcNow);

    [Theory]
    [InlineData("Night Drive (Deluxe Edition)", "Night Drive")]
    [InlineData("Night Drive [Remastered] (Bonus Track Version)", "Night Drive")]
    [InlineData("Night Drive - Clean", "Night Drive")]
    [InlineData("Night Drive (Live at the Hall)", "Night Drive (Live at the Hall)")]
    [InlineData("Night Drive (Taylor's Version)", "Night Drive (Taylor's Version)")]
    public void Edition_words_are_taken_out_of_titles_until_nothing_changes(string title, string expected) =>
        Assert.Equal(FuzzyMatch(expected), ReleaseQuieting.BaseTitle(title));

    private static string FuzzyMatch(string value) => allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(value);

    [Fact]
    public async Task Live_remix_and_compilation_releases_are_left_out_until_the_household_switches_them_on()
    {
        await Follow(_first);
        _albums = [Titled("studio", "Night Drive"), Titled("live", "Night Drive (Live at the Hall)", "album", "2026-10-19"),
            Titled("remix", "Night Drive Remixes", "ep", "2026-10-18"),
            new(new("deezer", ProviderResourceKind.Album, "comp"), "Best Of", [new("Artist", new("deezer", ProviderResourceKind.Artist, "a"))],
                releaseDate: "2026-10-17", isExplicit: false, releaseType: "compilation")];
        await Poll(_first);
        var quiet = await _service.ReadAsync(_first);
        Assert.Equal("Night Drive", Assert.Single(quiet.Entries).Title);
        Assert.Equal(["compilation", "live", "remix"], quiet.Excluded.Select(item => item.ExclusionReason).Order(StringComparer.Ordinal));

        HouseholdSwitches(live: true, remixes: true, compilations: true);
        var everything = await _service.ReadAsync(_first);
        Assert.Equal(4, everything.Entries.Count);
        Assert.Empty(everything.Excluded);
    }

    [Fact]
    public async Task A_single_whose_songs_are_on_a_listed_album_is_left_out_as_covered()
    {
        await Follow(_first);
        _albums = [Titled("album", "Night Drive", "album", "2026-10-20", ("Night Drive", "XXTST2600001", 200), ("Other", "XXTST2600002", 180)),
            Titled("single", "Night Drive", "single", "2026-10-01", ("Night Drive", "XXTST2600001", 200)),
            Titled("new-single", "Morning", "single", "2026-10-02", ("Morning", "XXTST2600003", 190))];
        await Poll(_first);
        var inbox = await _service.ReadAsync(_first);
        Assert.Equal(["Night Drive", "Morning"], inbox.Entries.Select(item => item.Title));
        Assert.Equal("album", inbox.Entries[0].Type);
        var covered = Assert.Single(inbox.Excluded);
        Assert.Equal(("single", "covered"), (covered.Sources.Single().AlbumId, covered.ExclusionReason));
    }

    [Fact]
    public async Task A_single_already_in_the_library_by_isrc_or_by_title_within_three_seconds_is_left_out()
    {
        await Follow(_first);
        _albums = [Titled("by-isrc", "First Light", "single", "2026-10-20", ("First Light", "XXTST2600011", 200)),
            Titled("by-title", "Second Wind", "single", "2026-10-19", ("Second Wind", null, 201)),
            Titled("too-long", "Third Act", "single", "2026-10-18", ("Third Act", null, 240)),
            Titled("not-owned", "Fourth Wall", "single", "2026-10-17", ("Fourth Wall", null, 200))];
        await Poll(_first);
        await using (var db = _factory.CreateDbContext())
        {
            foreach (var (title, isrc, seconds) in new[] { ("Opening", "xxtst2600011", 200), ("Second Wind", (string?)null, 199), ("Third Act", null, 200) })
                db.LibraryTracks.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = _first,
                    BackendLibraryId = "music",
                    Protocol = "subsonic",
                    BackendInstanceId = "main",
                    BackendItemId = "track-" + title,
                    FilePath = "/music/" + title + ".flac",
                    Title = title,
                    Artist = "Artist",
                    Album = "The Album",
                    Isrc = isrc,
                    DurationMilliseconds = seconds * 1000L,
                    IndexedAt = _clock.UtcNow,
                    SourceModifiedAt = _clock.UtcNow,
                    UpdatedAt = _clock.UtcNow
                });
            await db.SaveChangesAsync();
        }
        var principal = new AllstarrPrincipal(_first, "subsonic", "main", _first.ToString(), "Listener", false);
        var context = new ProtocolExecutionContext(ProtocolKind.Subsonic, "main", _first.ToString(), principal,
            "releases", _clock.UtcNow.AddMinutes(5), default);

        var withoutLibrary = await _service.ReadAsync(_first);
        Assert.Equal(4, withoutLibrary.Entries.Count);
        var hidden = await _service.ReadAsync(_first, default, new(context, new(true, ["other-library"])));
        Assert.Equal(4, hidden.Entries.Count);
        var inbox = await _service.ReadAsync(_first, default, new(context, new(true, ["music"])));
        Assert.Equal(["Third Act", "Fourth Wall"], inbox.Entries.Select(item => item.Title));
        Assert.Equal(["by-isrc", "by-title"], inbox.Excluded.Select(item => item.Sources.Single().AlbumId).Order(StringComparer.Ordinal));
        Assert.All(inbox.Excluded, item => Assert.Equal("covered", item.ExclusionReason));
    }

    [Fact]
    public async Task Dismissing_a_release_dismisses_the_editions_shown_under_it()
    {
        await Follow(_first);
        _albums = [Titled("standard", "Night Drive"), Titled("deluxe", "Night Drive (Deluxe)", "album", "2026-10-21")];
        await Poll(_first);
        var release = Assert.Single((await _service.ReadAsync(_first)).Entries);
        Assert.Equal("standard", release.Sources.Single().AlbumId);
        Assert.Single(release.Editions);
        Assert.True(await _service.DismissAsync(_first, release.Id));
        var inbox = await _service.ReadAsync(_first);
        Assert.Empty(inbox.Entries);
        Assert.Null(inbox.Find(release.Editions[0].Id));
    }
}
