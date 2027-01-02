using System.Text;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed class PlaylistFileReaderTests
{
    [Fact]
    public void AnExportifyCsvIsReadByItsHeadersWithLengthsInMilliseconds()
    {
        var read = PlaylistFileReader.Read("""
            "Track URI","Track Name","Artist Name(s)","Album Name","Duration (ms)","ISRC"
            "spotify:track:69kOkLUCkxIZYexIgSG8rq","Get Lucky (feat. Pharrell Williams)","Daft Punk, Pharrell Williams","Random Access Memories","369626","USQX91300108"
            "spotify:track:2cGxRwrMyEAp8dEbuZaVv6","Instant Crush (feat. Julian Casablancas)","Daft Punk, Julian Casablancas","Random Access Memories","337560","USQX91300104"
            """, "Road Trip.csv");

        Assert.Equal("exportify-csv", read.Format);
        Assert.Equal("Road Trip", read.Name);
        Assert.Equal(2, read.Rows.Count);
        var first = read.Rows[0];
        Assert.Equal("Get Lucky (feat. Pharrell Williams)", first.Title);
        Assert.Equal(["Daft Punk", "Pharrell Williams"], first.Artists);
        Assert.Equal(369_626, first.DurationMs);
        Assert.Equal("USQX91300108", first.Isrc);
        Assert.Equal("spotify:track:69kOkLUCkxIZYexIgSG8rq", first.SourceUrl);
        Assert.Equal(1, read.Mapping!.Title);
    }

    [Fact]
    public void ATableReadsAgainWithTheListenersColumnChoiceAndKeepsRowsWithoutATitleAside()
    {
        const string text = "Song;Band;Seconds\nOne More Time;Daft Punk;320\n;Daft Punk;100\n";
        var guessed = PlaylistFileReader.Read(text, "list.txt");
        Assert.Equal(2, guessed.Rows.Count + guessed.Unreadable.Count);

        var mapped = PlaylistFileReader.Read(text, "list.txt", new(Title: 0, Artist: 1, Duration: 2));
        var row = Assert.Single(mapped.Rows);
        Assert.Equal("One More Time", row.Title);
        Assert.Equal(["Daft Punk"], row.Artists);
        Assert.Equal(320_000, row.DurationMs);
        Assert.Single(mapped.Unreadable);
    }

    [Fact]
    public void PlainLinesAreArtistThenTitle()
    {
        var read = PlaylistFileReader.Read("Daft Punk - Digital Love\nnot a song line\nJustice - D.A.N.C.E.\n", "picks.txt");
        Assert.Equal(["Digital Love", "D.A.N.C.E."], read.Rows.Select(row => row.Title));
        Assert.Equal(["Daft Punk"], read.Rows[0].Artists);
        Assert.Equal(["not a song line"], read.Unreadable);
    }

    [Fact]
    public void AnM3u8ReadsItsTagsAndFallsBackToTheFilePathWhenThereAreNone()
    {
        var read = PlaylistFileReader.Read("""
            #EXTM3U
            #PLAYLIST:Evening
            #EXTINF:212,Daft Punk - Something About Us
            #EXTALB:Discovery
            /music/Daft Punk/Discovery/12 - Something About Us.flac
            /music/Justice/Cross/03 - D.A.N.C.E..mp3
            #EXTINF:-1,Digital Love - Daft Punk
            Digital Love.mp3
            """, "evening.m3u8");

        Assert.Equal("m3u", read.Format);
        Assert.Equal("Evening", read.Name);
        Assert.Equal(3, read.Rows.Count);
        Assert.Equal(("Something About Us", "Daft Punk", "Discovery", 212_000L), (read.Rows[0].Title, read.Rows[0].Artists[0], read.Rows[0].Album, read.Rows[0].DurationMs!.Value));
        Assert.Equal(("D.A.N.C.E.", "Justice", "Cross"), (read.Rows[1].Title, read.Rows[1].Artists[0], read.Rows[1].Album));
        // The file holds the song's name, so the tag's halves are the other way round.
        Assert.Equal(("Digital Love", "Daft Punk"), (read.Rows[2].Title, read.Rows[2].Artists[0]));
        Assert.Null(read.Rows[2].DurationMs);
    }

    [Fact]
    public void AllstarrsOwnJsonExportReadsBackSongForSong()
    {
        var read = PlaylistFileReader.Read("""
            {"name":"Saved","songs":[{"position":1,"title":"Get Lucky","artists":["Daft Punk"],"album":"Random Access Memories",
            "isrc":"USQX91300108","durationMilliseconds":369626,"sourceUrl":"https://open.spotify.com/track/69kOkLUCkxIZYexIgSG8rq"},
            {"position":2,"artists":["Nobody"]}]}
            """, "saved.json");

        Assert.Equal("json", read.Format);
        Assert.Equal("Saved", read.Name);
        var row = Assert.Single(read.Rows);
        Assert.Equal(("Get Lucky", 369_626L, "USQX91300108"), (row.Title, row.DurationMs!.Value, row.Isrc));
        Assert.Single(read.Unreadable);
    }
}

public sealed class PlaylistFilesTests : IAsyncLifetime
{
    private readonly Guid _listener = Guid.CreateVersion7();
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private PlaylistFiles _files = null!;
    private readonly Mock<IPlaylistPersistenceService> _playlists = new();
    private PlaylistLinkInput? _created;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            db.Users.Add(TestRows.User(_listener, "listener", "Listener", at: now, instance: "main"));
            await db.SaveChangesAsync();
        }
        var clock = new SystemPlatformClock();
        var options = new DurableJobOptions();
        _playlists.Setup(item => item.CreateLinkAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<PlaylistLinkInput>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolExecutionContext, PlaylistLinkInput, CancellationToken>((_, input, _) => _created = input)
            .ReturnsAsync((ProtocolExecutionContext _, PlaylistLinkInput input, CancellationToken _) => new PlaylistLinkRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _listener,
                SourceProviderId = input.SourceProviderId,
                SourcePlaylistId = input.SourcePlaylistId,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        _files = new(_factory, clock, new PlaylistImports(_playlists.Object, new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), clock)));
    }

    [Fact]
    public async Task APreviewedFileImportsAsAOneTimePlaylistWhoseSourceReadsItsSongs()
    {
        var preview = await _files.PreviewAsync(_listener, "road trip.txt", Text("Daft Punk - Digital Love\nJustice - D.A.N.C.E.\n"), default);
        Assert.Equal(2, preview.SongCount);

        var imported = await _files.ImportAsync(Context(_listener), preview.UploadId, "Road trip", default);

        Assert.NotNull(imported);
        Assert.Equal(PlaylistFiles.ProviderId, _created!.SourceProviderId);
        Assert.Equal(preview.UploadId.ToString("N"), _created.SourcePlaylistId);
        Assert.Equal(PlaylistImportMode.OneTime, _created.ImportMode);
        Assert.Null(_created.ProviderAccountId);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Contains(await db.Jobs.ToListAsync(), job => job.Type == "playlist.materialize");

        var source = new FilePlaylistCapability(_factory);
        var playlist = new ProviderExternalResourceId(PlaylistFiles.ProviderId, ProviderResourceKind.Playlist, preview.UploadId.ToString("N"));
        var page = (await source.GetPlaylistTracksAsync(SourceContext(_listener), new(playlist, new(1)))).RequireValue();
        Assert.Equal("Road trip", page.Playlist.Name);
        Assert.Equal(2, page.Playlist.TrackCount);
        Assert.Equal("Digital Love", Assert.Single(page.Tracks.Items).Metadata!.Title);
        Assert.NotNull(page.Tracks.NextCursor);
        var rest = (await source.GetPlaylistTracksAsync(SourceContext(_listener), new(playlist, new(50, page.Tracks.NextCursor)))).RequireValue();
        Assert.Equal(1, Assert.Single(rest.Tracks.Items).Position);
        Assert.False((await source.GetPlaylistTracksAsync(SourceContext(Guid.CreateVersion7()), new(playlist, new()))).IsSuccess);
        Assert.False((await source.GetPlaylistTracksAsync(SourceContext(null), new(playlist, new()))).IsSuccess);
    }

    [Fact]
    public async Task AnImportedFilesSongsAreCollectedForItsPlaylist()
    {
        var preview = await _files.PreviewAsync(_listener, "road trip.txt", Text("Daft Punk - Digital Love\nJustice - D.A.N.C.E.\n"), default);
        await _files.ImportAsync(Context(_listener), preview.UploadId, "Road trip", default);
        var link = new PlaylistLinkRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _listener,
            SourceProviderId = PlaylistFiles.ProviderId,
            SourcePlaylistId = preview.UploadId.ToString("N"),
            TargetProtocol = "jellyfin",
            TargetBackendInstanceId = "main",
            ImportMode = PlaylistImportMode.OneTime
        };
        var gateway = new ProviderPlaylistSourceGateway(new ProviderRegistry([FilePlaylistCapability.Registration(new(_factory))]),
            new ProviderPlaylistSnapshotCollector(), _factory, new SystemPlatformClock());

        var collected = await gateway.CollectAsync(Context(_listener), link, default);

        Assert.Equal("Road trip", collected.Name);
        Assert.Equal(2, collected.Entries.Count);
        link.OwnerUserId = Guid.CreateVersion7();
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.CollectAsync(Context(link.OwnerUserId), link, default));
    }

    [Fact]
    public async Task AnotherListenerCannotImportAPreviewAndAFileNotImportedIsNoSource()
    {
        var preview = await _files.PreviewAsync(_listener, "list.txt", Text("Daft Punk - Digital Love\n"), default);
        Assert.Null(await _files.ImportAsync(Context(Guid.CreateVersion7()), preview.UploadId, null, default));
        var playlist = new ProviderExternalResourceId(PlaylistFiles.ProviderId, ProviderResourceKind.Playlist, preview.UploadId.ToString("N"));
        Assert.False((await new FilePlaylistCapability(_factory).GetPlaylistTracksAsync(SourceContext(_listener), new(playlist, new()))).IsSuccess);
    }

    [Fact]
    public async Task OnlyAListenersNewestPreviewsWaitToBeImported()
    {
        var other = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.Add(TestRows.User(other, "other", "Other"));
            await db.SaveChangesAsync();
        }
        await _files.PreviewAsync(other, "other.txt", Text("Daft Punk - Digital Love\n"), default);
        var previews = new List<Guid>();
        for (var index = 0; index < 12; index++)
            previews.Add((await _files.PreviewAsync(_listener, "list.txt", Text("Daft Punk - Digital Love\n"), default)).UploadId);

        await using var saved = await _factory.CreateDbContextAsync();
        Assert.Equal(previews.Skip(2).Order(), (await saved.PlaylistFileUploads.Where(item => item.OwnerUserId == _listener).Select(item => item.Id).ToArrayAsync()).Order());
        Assert.Equal(1, await saved.PlaylistFileUploads.CountAsync(item => item.OwnerUserId == other));
    }

    [Fact]
    public async Task BinaryOversizedOrSonglessFilesAreRefused()
    {
        var binary = await Assert.ThrowsAsync<PlaylistFileException>(() =>
            _files.PreviewAsync(_listener, "cover.png", new MemoryStream([137, 80, 78, 71, 0, 0, 0, 13]), default));
        Assert.Equal("playlist_file_unsupported", binary.Code);
        var large = await Assert.ThrowsAsync<PlaylistFileException>(() =>
            _files.PreviewAsync(_listener, "big.txt", new MemoryStream(Encoding.UTF8.GetBytes(new string('a', PlaylistFiles.MaximumBytes + 1))), default));
        Assert.Equal("playlist_file_too_large", large.Code);
        var refused = await Assert.ThrowsAsync<PlaylistFileException>(() => _files.PreviewAsync(_listener, "empty.txt", Text("nothing here\n"), default));
        Assert.Equal("playlist_file_empty", refused.Code);
    }

    private static MemoryStream Text(string value) => new(Encoding.UTF8.GetBytes(value));

    private static ProtocolExecutionContext Context(Guid owner) => new(ProtocolKind.Jellyfin, "main", "listener",
        new AllstarrPrincipal(owner, "jellyfin", "main", "listener", "Listener", false), "file-import-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    private static ProviderExecutionContext SourceContext(Guid? listener) => new(listener is { } id
            ? new(ProviderActorKind.User, id, new("jellyfin", "main", "listener")) : new(ProviderActorKind.PublicRead, null), PlaylistFiles.ProviderId, null,
        new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true), ProviderExplicitContentPolicy.Allow, true, true, false,
            [PlaylistFiles.ProviderId]), "playlist-read", "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default);

    public async Task DisposeAsync()
    {
        if (_database != null) await _database.DisposeAsync();
    }
}
