using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class MixHistoryTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheStampIgnoresTheOrderPlaysAreReadIn()
    {
        var plays = Enumerable.Range(0, 5).Select(index => Play("song-" + index)).ToArray();

        Assert.Equal(Stamp(plays), Stamp(plays.Reverse()));
    }

    [Fact]
    public void TheStampChangesWithEveryFactAMixDependsOn()
    {
        var play = Play("song");
        var other = Play("other");
        var before = Stamp([play, other]);
        var changes = new Action<ListeningEventRecord>[]
        {
            item => item.Id = Guid.NewGuid(),
            item => item.Revision++,
            item => item.UpdatedAt = item.UpdatedAt.AddTicks(1),
            item => item.CanonicalRecordingId = Guid.NewGuid(),
            item => item.LibraryTrackId = Guid.NewGuid(),
            item => item.TrackReference = "another"
        };

        foreach (var change in changes)
        {
            var changed = Copy(play);
            change(changed);
            Assert.NotEqual(before, Stamp([changed, other]));
        }
        Assert.NotEqual(before, Stamp([play]));
        Assert.NotEqual(before, Stamp([play, other, other]));
        Assert.NotEqual(before, Stamp([play, other], imported: false));
        Assert.Equal(before, Stamp([Copy(play), Copy(other)]));
    }

    [Fact]
    public void ASongIsFoundWithAllItsPlaysUnderEveryKeyItIsKnownBy()
    {
        var recording = Guid.NewGuid();
        ListeningEventRecord Heard(string reference, string? isrc = null, Guid? id = null) =>
            Play(reference, "Midnight City", "M83", isrc, id);
        var plays = new[]
        {
            Heard("library-1", "FR6V81141061", recording), Heard("ext-deezer-song-1"), Heard("library-1", "FR6V81141061", recording),
            Play("ext-deezer-song-2", "Wait", "M83")
        };

        var songs = MixHistory.PlaysBySong(plays);

        foreach (var key in PersonalMixRules.IdentityKeys(new Song
        { Id = "library-1", CanonicalRecordingId = recording, Title = "Midnight City", Artist = "M83", Isrc = "FR6V81141061" }))
            Assert.Subset(songs[key].SelectMany(group => group).Select(play => play.Id).ToHashSet(), new HashSet<Guid> { plays[0].Id, plays[2].Id });
        // The same title and artist joins the copy heard from another source, and leaves the other song out.
        var named = PersonalMixRules.IdentityKeys(new Song { Id = "x", Title = "Midnight City", Artist = "M83" })
            .SelectMany(key => songs[key]).SelectMany(group => group).Select(play => play.Id).ToHashSet();
        Assert.Equal(plays.Take(3).Select(play => play.Id).ToHashSet(), named);
        Assert.Empty(songs["no such song"]);
        Assert.Same(songs, MixHistory.PlaysBySong(plays));
        Assert.NotSame(songs, MixHistory.PlaysBySong([.. plays]));
    }

    private static string Stamp(IEnumerable<ListeningEventRecord> plays, bool imported = true)
    {
        using var stamp = new MixHistoryStamp(imported);
        foreach (var play in plays) stamp.Add(play);
        return stamp.ToString();
    }

    private static ListeningEventRecord Play(string reference, string title = "Song", string artist = "Artist", string? isrc = null, Guid? recording = null) => new()
    {
        Id = Guid.NewGuid(),
        State = ListeningEventState.Completed,
        SourceKind = "import",
        TrackReference = reference,
        Title = title,
        Artist = artist,
        Isrc = isrc,
        CanonicalRecordingId = recording,
        UpdatedAt = Noon,
        Revision = 1
    };

    private static ListeningEventRecord Copy(ListeningEventRecord play) => new()
    {
        Id = play.Id,
        State = play.State,
        SourceKind = play.SourceKind,
        TrackReference = play.TrackReference,
        Title = play.Title,
        Artist = play.Artist,
        CanonicalRecordingId = play.CanonicalRecordingId,
        LibraryTrackId = play.LibraryTrackId,
        UpdatedAt = play.UpdatedAt,
        Revision = play.Revision
    };
}
