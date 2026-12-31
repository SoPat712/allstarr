using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

public sealed partial class TasteService
{
    /// <summary>
    /// Less is about this song alone. More is about its main style, or its artist while the song has no tags.
    /// </summary>
    internal async Task ChooseForSongAsync(Guid user, Song song, bool more, bool todayOnly, string? timeZoneId, CancellationToken token)
    {
        var name = PersonalMixRules.Key(song);
        if (!more)
        {
            await PutNudgeAsync(user, new("song", name, "less", todayOnly, timeZoneId), token);
            return;
        }
        var style = song.CanonicalRecordingId is { } recording ? (await tags.GetTags(recording, token)).Tags.FirstOrDefault()?.Tag : null;
        await PutNudgeAsync(user, new(style == null ? "artist" : "tag", style ?? song.Artist, "more", todayOnly, timeZoneId), token);
        await DeleteNudgeAsync(user, "song", name, token);
    }

    /// <summary>The listener's own choice that applies to a song: one about the song itself before one about its style or artist.</summary>
    internal async Task<TasteNudge?> ChoiceForSongAsync(Guid user, Song song, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await RequireUser(db, user, token);
        var document = Read(await db.TasteProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == user, token));
        Prune(document);
        var features = (await FeaturesAsync([song], token))[song];
        return document.Nudges.Where(item => (item.Kind == "song" || item.Mode == "more") && features.ContainsKey(Key(item.Kind, item.Name)))
            .OrderByDescending(item => item.Kind == "song").FirstOrDefault();
    }
}
