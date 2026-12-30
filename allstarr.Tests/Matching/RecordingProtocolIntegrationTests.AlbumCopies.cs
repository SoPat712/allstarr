using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    private static Song AlbumCopy(string provider, string id, string? isrc) => new()
    {
        Id = $"ext-{provider}-song-{id}",
        Title = "The Black Dog",
        Artist = "Taylor Swift",
        Artists = ["Taylor Swift"],
        Album = "The Tortured Poets Department",
        Duration = 238,
        Isrc = isrc,
        ExternalProvider = provider,
        ExternalId = id
    };

    private async Task<Guid?[]> AlbumRecordingsAsync(ProtocolExecutionContext context, IReadOnlyList<Song> copies)
    {
        var known = await _service.ResolveRecordingsAsync(context.RequireActor(), copies.Select(song => song.Id).ToArray());
        return [.. copies.Select(song => known[song.Id]?.Id)];
    }

    // One service's album list often leaves the ISRC out; the album proved the songs one, so they are joined without it too.
    [Theory]
    [InlineData("USUG12401028", "USUG12401028")]
    [InlineData(null, "USUG12401028")]
    [InlineData(null, null)]
    public async Task AlbumCopies_NameOneRecordingBeforeAnyoneHasPlayedThem(string? first, string? others)
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true }, null, "tidal");
        Song[] copies = [AlbumCopy("tidal", "shown", first), AlbumCopy("qobuz", "found", others), AlbumCopy("deezer", "also-found", others)];
        // Only one of the services marks it.
        copies[1].ExplicitContentLyrics = 1;
        Assert.All(await AlbumRecordingsAsync(context(), copies), Assert.Null);

        gateway.RememberAlbumCopies(context(), [copies]);
        await gateway.WhenPlayedTracksRememberedAsync();

        var recording = Assert.Single((await AlbumRecordingsAsync(context(), copies)).Distinct());
        Assert.NotNull(recording);
        // Read by its recording alone it still says what it is, whichever copy answers.
        var stored = await _service.GetStoredSongsAsync(context().RequireActor(), recording.Value.ToString("D"));
        Assert.Equal(3, stored.Count);
        Assert.All(stored, song => Assert.Equal(("The Black Dog", "The Tortured Poets Department", 238, 1),
            (song.Title, song.Album, song.Duration, song.ExplicitContentLyrics)));
    }

    // Joined to a known song before its own source has said anything, a copy is described by title, artist and length only.
    [Fact]
    public async Task ACopysFirstDescriptionIsCompletedByWhatItsOwnSourceSays()
    {
        var context = Context(Actor(_userA), "deezer");
        ProviderExternalResourceId known = new("deezer", ProviderResourceKind.Track, "known"), copy = new("deezer", ProviderResourceKind.Track, "copy");
        var recording = await _service.RememberSourceAsync(context, known, "ext-deezer-song-known", ProviderIdentityScope.Catalog);
        await _service.RememberPlaybackMetadataAsync(context, known, new() { Title = "The Black Dog", Artist = "Taylor Swift", Duration = 238 });
        await _service.RememberSourceAsync(context, copy, CanonicalRecordingRecord.DefaultPublicId(recording), ProviderIdentityScope.Catalog);
        var first = await FirstAsync();
        Assert.Null(first.Song!.ExplicitContentLyrics);

        var described = AlbumCopy("deezer", "copy", "USUG12401028");
        described.ExplicitContentLyrics = 1;
        await _service.RememberPlaybackMetadataAsync(context, copy, described);

        var completed = await FirstAsync();
        Assert.Equal(first.Id, completed.Id);
        Assert.Equal(("The Tortured Poets Department", 1, 238), (completed.Song!.Album, completed.Song.ExplicitContentLyrics, completed.Song.Duration));

        async Task<(Guid Id, Song? Song)> FirstAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var row = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash("copy"));
            return (row.Id, TrackIdentityService.ReadDisplaySong(row.PayloadJson, "deezer", "copy"));
        }
    }

    [Fact]
    public async Task AlbumCopies_JoinTheRecordingOneOfThemAlreadyHas()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true }, null, "tidal");
        await gateway.RememberTrackAsync(context(), "ext-qobuz-song-found");
        Song[] copies = [AlbumCopy("tidal", "shown", null), AlbumCopy("qobuz", "found", null), AlbumCopy("deezer", "also-found", null)];
        var played = (await AlbumRecordingsAsync(context(), copies))[1];
        Assert.NotNull(played);

        gateway.RememberAlbumCopies(context(), [copies]);
        await gateway.WhenPlayedTracksRememberedAsync();

        Assert.Equal([played, played, played], await AlbumRecordingsAsync(context(), copies));
    }

    [Fact]
    public async Task AlbumCopies_AlreadyKnownAsTwoRecordingsStayApart()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true }, null, "tidal");
        Song[] copies = [AlbumCopy("tidal", "shown", null), AlbumCopy("qobuz", "found", null), AlbumCopy("deezer", "also-found", null)];
        gateway.RememberAlbumCopies(context(), [[copies[0], copies[1]]]);
        await gateway.WhenPlayedTracksRememberedAsync();
        gateway.RememberAlbumCopies(context(), [[copies[2], AlbumCopy("qobuz", "another", null)]]);
        await gateway.WhenPlayedTracksRememberedAsync();
        var before = await AlbumRecordingsAsync(context(), copies);
        Assert.NotEqual(before[0], before[2]);
        Song[] all = [.. copies, AlbumCopy("tidal", "third", null)];

        gateway.RememberAlbumCopies(context(), [all]);
        await gateway.WhenPlayedTracksRememberedAsync();

        Assert.Equal([.. before, null], await AlbumRecordingsAsync(context(), all));
    }

    [Fact]
    public async Task AlbumCopies_WithACodeOfAnotherRecordingAreLeftOut()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true }, null, "tidal");
        Song[] copies = [AlbumCopy("tidal", "shown", "USUG12401028"), AlbumCopy("qobuz", "found", "USUG12401999"), AlbumCopy("deezer", "also-found", "USUG12401028")];

        gateway.RememberAlbumCopies(context(), [copies]);
        await gateway.WhenPlayedTracksRememberedAsync();

        var recordings = await AlbumRecordingsAsync(context(), copies);
        Assert.NotNull(recordings[0]);
        Assert.Equal([recordings[0], null, recordings[0]], recordings);
    }

    // The service's own setting says it is used only when picked by hand, or not at all.
    [Fact]
    public async Task AlbumCopies_OfAServiceThatIsOffAreNotRemembered()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, ServiceOff = true }, null, "tidal");
        Song[] copies = [AlbumCopy("tidal", "shown", null), AlbumCopy("qobuz", "found", null)];

        gateway.RememberAlbumCopies(context(), [copies]);
        await gateway.WhenPlayedTracksRememberedAsync();

        Assert.All(await AlbumRecordingsAsync(context(), copies), Assert.Null);
    }
}
