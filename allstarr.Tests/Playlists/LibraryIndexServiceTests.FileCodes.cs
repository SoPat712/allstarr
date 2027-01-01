using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Enrichment;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryIndexServiceTests
{
    [Fact]
    public async Task AFilesRecordingCodeFillsTheSongAndStaysThroughLaterScans()
    {
        var context = Context(_userA, "principal-a");
        using var music = new MusicFolder();
        var path = music.Song("artist/song.mp3", "US-RC1-76-07839");
        var written = File.GetLastWriteTimeUtc(path);
        var bytes = await File.ReadAllBytesAsync(path);
        var input = Input() with { FilePath = "/media/music/artist/song.mp3", Isrc = null };
        var song = await _service.UpsertAsync(context, input);
        Assert.Null(song.Isrc);
        var codes = Codes(music);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        Assert.Equal(1, await codes.RunAsync(context, ["music"], default));

        var stored = await StoredAsync(song.Id);
        Assert.Equal("USRC17607839", stored.FileIsrc);
        Assert.Null(stored.Isrc);
        Assert.Equal(_clock.UtcNow, stored.UpdatedAt);
        // The media server still gives no code, so the scan keeps the file's and the song doesn't count as changed.
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _service.UpsertAsync(context, input);
        var scanned = await StoredAsync(song.Id);
        Assert.Equal(("USRC17607839", stored.UpdatedAt), (scanned.FileIsrc, scanned.UpdatedAt));
        Assert.Equal(0, await codes.RunAsync(context, ["music"], default));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ACodeFromTheFileTiesTheSongToTheServiceSongThatHasIt()
    {
        var context = Context(_userA, "principal-a");
        using var music = new MusicFolder();
        music.Song("artist/song.mp3", "USRC17607839");
        var song = await _service.UpsertAsync(context, Input() with { FilePath = "/media/music/artist/song.mp3", Isrc = null });
        var recording = await _identities.CreateRecordingAsync(context.RequireActor(), "source", "USRC17607839", null);
        await _identities.LinkAsync(ReindexingSourceContext(context.RequireActor()), new(recording.Recording.Id,
            new("deezer", ProviderResourceKind.Track, "new-source"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "isrc-lookup", 1));
        Assert.Null((await StoredAsync(song.Id)).CanonicalRecordingId);

        Assert.Equal(1, await Codes(music).RunAsync(context, ["music"], default));

        Assert.Equal(recording.Recording.Id, (await StoredAsync(song.Id)).CanonicalRecordingId);
    }

    [Theory]
    // A service's code for the clean version, or for a re-release, is another one: the song is still in the library.
    [InlineData("GBAYE6800011")]
    [InlineData("USRC17607839")]
    public async Task ACodeFromTheFileNeverTakesAKnownSongOutOfTheLibrary(string service)
    {
        var context = Context(_userA, "principal-a");
        using var music = new MusicFolder();
        music.Song("artist/song.mp3", "USRC17607839");
        var song = await _service.UpsertAsync(context, Input() with { FilePath = "/media/music/artist/song.mp3", Isrc = null });
        var recording = await _identities.CreateRecordingAsync(context.RequireActor(), "source", service, null);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.LibraryTracks.Where(item => item.Id == song.Id).ExecuteUpdateAsync(update =>
                update.SetProperty(item => item.CanonicalRecordingId, recording.Recording.Id));
        var lookup = new LibraryRecordingLookup("song", recording.Recording.Id, service, null, null);
        Assert.Equal("local-item", (await _service.FindKnownRecordingTracksAsync(context, [lookup])).GetValueOrDefault("song"));

        Assert.Equal(1, await Codes(music).RunAsync(context, ["music"], default));

        var state = new DurableStorageState(_database.StorageOptions);
        state.Set(DurableStorageReadiness.Ready, "fixture");
        var fresh = new LibraryIndexService(_factory, state, _clock, _identities, _libraryAccess.Object);
        Assert.Equal("local-item", (await fresh.FindKnownRecordingTracksAsync(context, [lookup])).GetValueOrDefault("song"));
    }

    private const string FileRecording = "00000000-0000-4000-8000-000000000001", OtherRecording = "00000000-0000-4000-8000-000000000002";

    [Theory]
    // The remix with a guest, named in the artists or only in the title, before and after MusicBrainz lists two recordings.
    [InlineData("bad guy", "Billie Eilish & Justin Bieber", "Makeup Music", "USUM71900764", OtherRecording, false)]
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", "bad guy (with Justin Bieber)", "USUM71900764", OtherRecording, false)]
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", "bad guy (with Justin Bieber)", "USUM71900764", null, false)]
    // The clean version of a track of the same album is a recording of its own too.
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", "Album", "USUM71900764", OtherRecording, true)]
    // A file that only leaves the guest out: MusicBrainz has one recording.
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", "Hits", "USUM71900764", FileRecording, true)]
    // Without a code in the file, or with the same artists, a second MusicBrainz recording is only another release.
    [InlineData("bad guy", "Billie Eilish & Justin Bieber", "Hits", null, OtherRecording, true)]
    [InlineData("bad guy", "Billie Eilish", "Hits", "USUM71900764", OtherRecording, true)]
    public async Task ASongWithAGuestIsNotTheLibrarySongWithoutOneUnlessMusicBrainzSaysSo(
        string title, string artist, string album, string? fileCode, string? musicBrainz, bool owned)
    {
        var viewer = Context(_userA, "principal-a");
        var song = await _service.UpsertAsync(viewer, Input() with { Title = "bad guy", Artist = "Billie Eilish", Album = "Album", Isrc = null });
        var recording = await _identities.CreateRecordingAsync(viewer.RequireActor(), "playback", "USUM71912813", musicBrainz);
        var identity = ReadIdentity(recording.Recording.Id, "deezer", "remix");
        var snapshot = ReadSnapshot(identity);
        snapshot.PayloadJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            Title = title,
            Artist = artist,
            Album = album,
            Isrc = "USUM71912813",
            DurationMilliseconds = 195000
        });
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderTrackIdentities.Add(identity);
            db.ExternalMetadataSnapshots.Add(snapshot);
            await db.LibraryTracks.Where(item => item.Id == song.Id).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.FileIsrc, fileCode).SetProperty(item => item.DurationMilliseconds, 194087)
                .SetProperty(item => item.MusicBrainzRecordingId, FileRecording));
            await db.SaveChangesAsync();
        }

        // Playback asks by the recording first, then by the code alone.
        foreach (var asked in new Guid?[] { recording.Recording.Id, null })
        {
            var found = await _service.FindKnownRecordingTracksAsync(viewer, [new("song", asked, "USUM71912813", "deezer", "remix")]);
            Assert.Equal(owned ? "local-item" : null, found.GetValueOrDefault("song"));
        }
    }

    [Theory]
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", "USUM71912813", false)]
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", "USUM71900764", true)]
    [InlineData("bad guy (with Justin Bieber)", "Billie Eilish", null, true)]
    [InlineData("bad guy", "Billie Eilish", "USUM71912813", true)]
    public async Task SearchDoesNotTakeASongWithAGuestAndItsOwnCodeForTheLibrarySongWithoutOne(string title, string artist, string? code, bool owned)
    {
        var viewer = Context(_userA, "principal-a");
        var song = await _service.UpsertAsync(viewer, Input() with { Title = "bad guy", Artist = "Billie Eilish", Album = "Album", Isrc = null });
        await using (var db = await _factory.CreateDbContextAsync())
            await db.LibraryTracks.Where(item => item.Id == song.Id).ExecuteUpdateAsync(update => update
                .SetProperty(item => item.FileIsrc, "USUM71900764").SetProperty(item => item.DurationMilliseconds, 194087));

        var found = await _service.FindKnownRecordingTracksAsync(viewer,
            [new("song", null, code, "deezer", "remix", new LibraryRecordingFacts(title, artist, null, 195))]);

        Assert.Equal(owned ? "local-item" : null, found.GetValueOrDefault("song"));
    }

    [Fact]
    public async Task ARetaggedFileGivesItsNewCodeAndOneWithoutACodeGivesNone()
    {
        var context = Context(_userA, "principal-a");
        using var music = new MusicFolder();
        music.Song("artist/song.mp3", "USRC17607839");
        var song = await _service.UpsertAsync(context, Input() with { FilePath = "/media/music/artist/song.mp3", Isrc = null });
        var codes = Codes(music);
        await codes.RunAsync(context, ["music"], default);

        music.Song("artist/song.mp3", "GBAYE6800011", _clock.UtcNow.AddHours(1));
        // Looked at once a day, since the media server may not notice a retagged file.
        Assert.Equal(0, await codes.RunAsync(context, ["music"], default));
        _clock.UtcNow = _clock.UtcNow.Add(LibraryFileCodes.LookAgainAfter).AddMinutes(1);
        Assert.Equal(1, await codes.RunAsync(context, ["music"], default));
        Assert.Equal("GBAYE6800011", (await StoredAsync(song.Id)).FileIsrc);

        music.Song("artist/song.mp3", null, _clock.UtcNow.AddHours(1));
        _clock.UtcNow = _clock.UtcNow.Add(LibraryFileCodes.LookAgainAfter).AddMinutes(1);
        Assert.Equal(1, await codes.RunAsync(context, ["music"], default));
        Assert.Null((await StoredAsync(song.Id)).FileIsrc);
    }

    [Fact]
    public async Task TheMediaServersOwnCodeStaysAndAnUnreachableFileIsLeftAlone()
    {
        var context = Context(_userA, "principal-a");
        using var music = new MusicFolder();
        music.Song("artist/song.mp3", "GBAYE6800011");
        var named = await _service.UpsertAsync(context, Input() with { FilePath = "/media/music/artist/song.mp3" });
        var elsewhere = await _service.UpsertAsync(context, Input() with { BackendItemId = "elsewhere", FilePath = "/other/song.mp3", Isrc = null });
        var gone = await _service.UpsertAsync(context, Input() with { BackendItemId = "gone", FilePath = "/media/music/artist/gone.mp3", Isrc = null });

        Assert.Equal(1, await Codes(music).RunAsync(context, ["music"], default));

        Assert.Equal("USRC17607839", (await StoredAsync(named.Id)).Isrc);
        Assert.Null((await StoredAsync(elsewhere.Id)).FileIsrc);
        Assert.Null((await StoredAsync(gone.Id)).FileIsrc);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal("local-item", (await db.LibraryFileCodes.SingleAsync()).BackendItemId);
    }

    [Theory]
    [InlineData("USRC17607839; US-RC1-76-07839", "USRC17607839")]
    [InlineData("USRC17607839;GBAYE6800011", null)]
    [InlineData("not a code", null)]
    [InlineData("", null)]
    public void OneCodeInAFileCountsAndSeveralDifferentOnesDoNot(string tag, string? expected)
    {
        using var music = new MusicFolder();
        Assert.Equal(expected, LibraryFileCodes.Read(music.Song("song.mp3", tag)));
        var broken = Path.Combine(music.Root, "broken.flac");
        File.WriteAllText(broken, "no audio in here");
        Assert.Null(LibraryFileCodes.Read(broken));
    }

    private async Task<LibraryTrackRecord> StoredAsync(Guid id)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == id);
    }

    private LibraryFileCodes Codes(MusicFolder music)
    {
        var settings = new Mock<IDurableRuntimeSettings>();
        var value = JsonSerializer.Serialize(new[] { new PromotionRoot(Guid.CreateVersion7(), "Music", music.Root, "/media/music", "music") });
        settings.Setup(item => item.GetAsync(PromotionRoots.Key, It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveRuntimeSetting(PromotionRoots.Key, RuntimeSettingValueType.String, value, value, RuntimeSettingOrigin.Durable, 1, "test", null, null));
        var roots = new PromotionRoots(settings.Object, _factory, new ConfigurationBuilder().Build());
        return new(_factory, new LibraryFileLyrics(roots), _identities, _clock);
    }

    private sealed class MusicFolder : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("allstarr-codes-").FullName;

        public string Song(string name, string? code, DateTimeOffset? modified = null)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, ManagedTrackCacheServiceTests.ConstantBitrateMp3());
            if (code is { Length: > 0 })
            {
                using var file = TagLib.File.Create(path);
                file.Tag.ISRC = code;
                file.Save();
            }
            if (modified is { } moment) File.SetLastWriteTimeUtc(path, moment.UtcDateTime);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
