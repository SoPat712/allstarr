using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.MusicBrainz;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed class V2TrackCreditsTests
{
    private const string Song = "11111111-1111-4111-8111-111111111111";
    private const string Sampled = "22222222-2222-4222-8222-222222222222";
    private const string Sampler = "33333333-3333-4333-8333-333333333333";
    private const string Work = "44444444-4444-4444-8444-444444444444";
    private const string CoverOne = "55555555-5555-4555-8555-555555555555";
    private const string CoverTwo = "66666666-6666-4666-8666-666666666666";
    private const string Original = "77777777-7777-4777-8777-777777777777";
    private const string LibraryOnly = "88888888-8888-4888-8888-888888888888";

    [Fact]
    public async Task An_original_lists_what_it_samples_who_sampled_it_and_its_covers_with_known_songs_playable()
    {
        await using var fixture = await Fixture.CreateAsync();
        var known = await fixture.KnownRecordingAsync(Sampled);
        await fixture.LibrarySongAsync(LibraryOnly, "lib-item-1");
        fixture.MusicBrainz.Setup(item => item.LookupRecordingRelationsAsync(Song, It.IsAny<CancellationToken>())).ReturnsAsync(Relations(
            Relation("samples material", "forward", Recording(Sampled, "Funky Drummer", "James Brown")),
            Relation("samples material", "backward", Recording(Sampler, "Later Song", null)),
            Relation("samples material", "backward", Recording(LibraryOnly, "Library Remix", "Someone")),
            new MusicBrainzRelation { Type = "performance", Direction = "forward", Work = new() { Id = Work, Title = "The Song" } }));
        fixture.MusicBrainz.Setup(item => item.LookupWorkRecordingsAsync(Work, It.IsAny<CancellationToken>())).ReturnsAsync(Relations(
            Relation("performance", "backward", Recording(Song, "The Song", "First Singer")),
            Relation("performance", "backward", Recording(CoverOne, "The Song", "Second Singer"), "cover"),
            Relation("performance", "backward", Recording(CoverTwo, "The Song (live)", "Third Singer"), "live", "cover"),
            Relation("performance", "backward", Recording(Original, "The Song (remaster)", "First Singer"))));

        var credits = (await fixture.Credits.ReadAsync(fixture.Execution, Track(new() { ["musicbrainzRecording"] = Song }), "ext-deezer-song-1"))!;

        var sample = Assert.Single(credits.Samples);
        Assert.Equal(V2Ids.Track(known), sample.TrackId);
        Assert.Equal("Funky Drummer", sample.Title);
        Assert.Equal("James Brown", sample.Artist);
        // Songs Allstarr knows come first; one only in this listener's library plays by its library id.
        Assert.Equal(2, credits.SampledBy.Count);
        Assert.Equal(V2Ids.TrackSource("lib-item-1"), credits.SampledBy[0].TrackId);
        Assert.Null(credits.SampledBy[1].TrackId);
        Assert.Null(credits.SampledBy[1].Artist);
        Assert.Equal([CoverOne, CoverTwo], credits.CoveredBy.Select(item => item.MusicBrainzRecording).ToArray());
        Assert.Empty(credits.Covers);
    }

    [Fact]
    public async Task A_cover_lists_the_originals_of_the_song_it_covers()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.MusicBrainz.Setup(item => item.LookupRecordingRelationsAsync(CoverOne, It.IsAny<CancellationToken>())).ReturnsAsync(Relations(
            new MusicBrainzRelation { Type = "performance", Direction = "forward", Attributes = ["cover"], Work = new() { Id = Work } }));
        fixture.MusicBrainz.Setup(item => item.LookupWorkRecordingsAsync(Work, It.IsAny<CancellationToken>())).ReturnsAsync(Relations(
            Relation("performance", "backward", Recording(CoverOne, "The Song", "Second Singer"), "cover"),
            Relation("performance", "backward", Recording(CoverTwo, "The Song", "Third Singer"), "cover"),
            Relation("performance", "backward", Recording(Original, "The Song", "First Singer"))));

        var credits = (await fixture.Credits.ReadAsync(fixture.Execution, Track(new() { ["musicbrainzRecording"] = CoverOne }), "ext-deezer-song-2"))!;

        Assert.Equal([Original], credits.Covers.Select(item => item.MusicBrainzRecording).ToArray());
        Assert.Empty(credits.CoveredBy);
        Assert.Empty(credits.Samples);
    }

    [Fact]
    public async Task A_song_is_found_in_MusicBrainz_by_its_ISRC_when_nothing_names_its_recording()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.MusicBrainz.Setup(item => item.LookupByIsrcAsync("USABC1200001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MusicBrainzRecording { Id = Song });
        fixture.MusicBrainz.Setup(item => item.LookupRecordingRelationsAsync(Song, It.IsAny<CancellationToken>())).ReturnsAsync(Relations(
            Relation("samples material", "forward", Recording(Sampled, "Funky Drummer", "James Brown"))));

        var credits = await fixture.Credits.ReadAsync(fixture.Execution, Track(new() { ["isrc"] = "USABC1200001" }), "ext-deezer-song-3");

        Assert.Equal(Sampled, Assert.Single(credits!.Samples).MusicBrainzRecording);
        Assert.Null(credits.Samples[0].TrackId);
    }

    [Fact]
    public async Task A_song_MusicBrainz_does_not_know_has_no_credits()
    {
        await using var fixture = await Fixture.CreateAsync();

        Assert.Null(await fixture.Credits.ReadAsync(fixture.Execution, Track([]), "ext-deezer-song-4"));
        fixture.MusicBrainz.Verify(item => item.LookupRecordingRelationsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static MusicBrainzRelations Relations(params MusicBrainzRelation[] relations) => new() { Relations = [.. relations] };

    private static MusicBrainzRelation Relation(string type, string direction, MusicBrainzRelatedRecording recording, params string[] attributes) =>
        new() { Type = type, Direction = direction, Recording = recording, Attributes = [.. attributes] };

    private static MusicBrainzRelatedRecording Recording(string id, string title, string? artist) => new()
    {
        Id = id,
        Title = title,
        ArtistCredit = artist == null ? null : [new() { Name = artist }]
    };

    private static V2Track Track(Dictionary<string, string> externalIds) => new("trk_fixture", [], true, null, null, externalIds,
        "Fixture song", [], [], [], null, null, null, null, null, null, null, null, null, null, false, null, null,
        new("none", null), null, new(false, null, null));

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteTestDatabase database;
        private readonly Factory factory;
        private readonly Guid user;

        private Fixture(SqliteTestDatabase database, Guid user)
        {
            this.database = database;
            this.user = user;
            factory = new Factory(database.Options);
            var principal = new AllstarrPrincipal(user, "jellyfin", "primary", "listener-1", "Listener", false);
            Execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "primary", "listener-1", principal, "credits",
                DateTimeOffset.UtcNow.AddMinutes(5), default);
            Credits = new V2TrackCredits(MusicBrainz.Object, Identities.Object, factory);
        }

        public Mock<IMusicBrainzCatalogClient> MusicBrainz { get; } = new();
        public Mock<ITrackIdentityService> Identities { get; } = new();
        public ProtocolExecutionContext Execution { get; }
        public V2TrackCredits Credits { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var database = await SqliteTestDatabase.CreateAsync();
            var user = Guid.NewGuid();
            await using var db = new AllstarrDbContext(database.Options);
            var now = DateTimeOffset.UtcNow;
            db.Users.Add(new() { Id = user, DisplayName = "Listener", Enabled = true, BackendType = "jellyfin", BackendInstanceId = "primary", BackendPrincipalId = "listener-1", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
            return new(database, user);
        }

        public async Task<Guid> KnownRecordingAsync(string mbid)
        {
            var id = Guid.NewGuid();
            await using var db = factory.CreateDbContext();
            db.CanonicalRecordings.Add(new() { Id = id, CreatedByUserId = user, Title = "Known", PublicId = CanonicalRecordingRecord.DefaultPublicId(id) });
            db.RecordingIdentifiers.Add(new() { Id = Guid.NewGuid(), RecordingId = id, Kind = RecordingIdentifierKinds.MusicBrainz, Value = mbid, Source = "fixture", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task LibrarySongAsync(string mbid, string itemId)
        {
            await using var db = factory.CreateDbContext();
            db.LibraryTracks.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = user,
                BackendLibraryId = "music",
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendItemId = itemId,
                FilePath = "/music/remix.flac",
                Title = "Library Remix",
                Artist = "Someone",
                MusicBrainzRecordingId = mbid,
                IndexedAt = DateTimeOffset.UtcNow,
                SourceModifiedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync() => await database.DisposeAsync();
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
