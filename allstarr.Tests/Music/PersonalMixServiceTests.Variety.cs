using allstarr.Core.Capabilities;
using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Moq;

namespace allstarr.Tests;

public sealed partial class PersonalMixServiceTests
{
    // Every played artist has its own related artists, each with a few songs nobody has played.
    private void RelatedArtists(int perSeed, int songsEach)
    {
        gateway.Setup(x => x.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 5, "deezer"))
            .Returns((ProtocolExecutionContext _, string query, int _, int _, int _, string? _) => Task.FromResult(new allstarr.Models.Search.SearchResult
            { Artists = [new Artist { Name = query, ExternalId = query, ExternalProvider = "deezer" }] }));
        gateway.Setup(x => x.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 50))
            .Returns((ProtocolExecutionContext _, string _, string id, int _) => Task.FromResult(Enumerable.Range(0, perSeed)
                .Select(i => new Artist { Name = $"Near {id} {i}", ExternalId = $"Near {id} {i}", ExternalProvider = "deezer" }).ToList()));
        gateway.Setup(x => x.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 100))
            .Returns((ProtocolExecutionContext _, string _, string query, int _) => Task.FromResult(ProviderOutcome<IReadOnlyList<Song>>.Success(
                query.StartsWith("Near ", StringComparison.Ordinal) ? Enumerable.Range(0, songsEach).Select(i => new Song
                {
                    Id = "ext-deezer-song-" + query + i,
                    ExternalProvider = "deezer",
                    ExternalId = query + i,
                    Title = $"Unheard {query} {i}",
                    Artist = query,
                    ExplicitContentLyrics = 0
                }).ToArray() : [])));
    }

    [Fact]
    public async Task Uncharted_brings_fifty_new_songs_by_several_artists_kin_five_weeks_in_a_row()
    {
        await Seed(count: 8);
        RelatedArtists(perSeed: 40, songsEach: 6);
        var id = (await service.ListAsync(owner)).Single(x => x.Kind == "discover-weekly").Id;
        var offered = new HashSet<string>();
        var artists = new HashSet<string>();
        var firsts = new HashSet<string>();
        for (var week = 1; week <= 5; week++)
        {
            var mix = (await service.GenerateAsync(owner, id, scheduled: true)).Single(x => x.Id == id);
            Assert.Equal(50, mix.Songs.Count);
            Assert.InRange(mix.Evidence!.ProviderReads!.Value, 1, MixRecipes.RecipeReads);
            Assert.All(mix.Songs, x => Assert.True(offered.Add(x.Song.Id), $"{x.Song.Title} came back in week {week}"));
            Assert.True(mix.Songs.Count(x => artists.Add(x.Song.Artist)) >= 10, $"Week {week} brought no new artists");
            var seeds = mix.Songs.GroupBy(x => x.Reason).ToArray();
            Assert.True(seeds.Length >= 2, $"Week {week} came from one played artist");
            if (week > 1) Assert.True(seeds.Length >= 4, $"Week {week} came from {seeds.Length} played artists");
            firsts.Add(mix.Songs[0].Reason);
            // Made again without looking for songs, as after new tags, the week's mix stays as it is.
            clock.UtcNow += TimeSpan.FromHours(20);
            var again = (await service.GenerateAsync(owner, allowProviderReads: false)).Single(x => x.Id == id);
            Assert.Equal(mix.Songs.Select(x => x.Song.Id), again.Songs.Select(x => x.Song.Id));
            clock.UtcNow += TimeSpan.FromDays(7) - TimeSpan.FromHours(20);
        }
        Assert.True(firsts.Count >= 3, "Another played artist comes first each week");
    }

    [Fact]
    public async Task Uncharted_offers_its_oldest_picks_again_rather_than_a_short_mix()
    {
        await Seed(count: 1);
        RelatedArtists(perSeed: 25, songsEach: 6);
        var id = (await service.ListAsync(owner)).Single(x => x.Kind == "discover-weekly").Id;
        var weeks = new List<string[]>();
        for (var week = 0; week < 4; week++)
        {
            var mix = (await service.GenerateAsync(owner, id, scheduled: true)).Single(x => x.Id == id);
            weeks.Add(mix.Songs.Select(x => x.Song.Id).ToArray());
            clock.UtcNow += TimeSpan.FromDays(7);
        }
        Assert.All(weeks, week => Assert.Equal(50, week.Length));
        Assert.Equal(150, weeks.Take(3).SelectMany(week => week).Distinct().Count());
        Assert.Equal(weeks[0].Order(), weeks[3].Order());
    }

    [Fact]
    public async Task Blend_changes_the_next_day_but_not_while_its_songs_are_played()
    {
        await Seed(count: 120, age: 20);
        var first = (await service.GenerateAsync(owner)).Single(x => x.Kind == "daily-1");
        Assert.Equal(25, first.Songs.Count);
        await using (var db = factory.CreateDbContext())
        {
            foreach (var item in first.Songs.Take(5)) db.ListeningEvents.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                Protocol = protocol,
                BackendInstanceId = "main",
                OccurrenceKey = "today-" + item.Song.Id,
                State = ListeningEventState.Completed,
                TrackReference = item.Song.Id,
                CanonicalRecordingId = item.Song.CanonicalRecordingId,
                Title = item.Song.Title,
                Artist = item.Song.Artist,
                SourceKind = "protocol",
                ListenedAt = clock.UtcNow.AddMinutes(1),
                UpdatedAt = clock.UtcNow.AddMinutes(1)
            });
            await db.SaveChangesAsync();
        }
        clock.UtcNow += TimeSpan.FromMinutes(16);
        var later = (await service.GenerateAsync(owner)).Single(x => x.Kind == "daily-1");
        Assert.Equal(first.Songs.Select(x => x.Song.Id), later.Songs.Select(x => x.Song.Id));

        clock.UtcNow += TimeSpan.FromDays(1);
        var next = (await service.GenerateAsync(owner)).Single(x => x.Kind == "daily-1");
        Assert.Equal(25, next.Songs.Count);
        Assert.InRange(next.Songs.Select(x => x.Song.Id).Intersect(first.Songs.Select(x => x.Song.Id)).Count(), 0, 20);
        Assert.DoesNotContain(next.Songs, x => first.Songs.Take(5).Any(played => played.Song.Id == x.Song.Id));
    }

    [Fact]
    public async Task More_like_this_keeps_the_song_and_brings_its_artists_forward()
    {
        await Seed(count: 60, plays: 6, age: 300);
        var rewind = (await service.GenerateAsync(owner)).Single(x => x.Kind == "rewind");
        var wanted = rewind.Songs[^1].Song;
        await service.FeedbackAsync(owner, rewind.Id, new(wanted.Id, "moreLikeThis"), default);
        Assert.Contains((await service.GetAsync(owner, rewind.Id)).Songs, x => x.Song.Id == wanted.Id);
        clock.UtcNow += TimeSpan.FromMinutes(16);
        var next = (await service.GenerateAsync(owner)).Single(x => x.Kind == "rewind");
        // Half of the songs share its style; all of those now come first.
        Assert.Equal(50, next.Songs.Count);
        Assert.All(next.Songs.Take(30), x => Assert.Equal(int.Parse(wanted.ExternalId!) % 2, int.Parse(x.Song.ExternalId!) % 2));
    }
}
