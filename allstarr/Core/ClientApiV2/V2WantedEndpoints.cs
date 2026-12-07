using allstarr.Core.Protocols;
using allstarr.Core.Wanted;

namespace allstarr.Core.ClientApiV2;

/// <summary>The listener's wanted list, shared by its routes and batched reads.</summary>
public sealed class V2WantedEndpoints(WantedSongs wanted)
{
    public async Task<V2Result> ListAsync(ProtocolExecutionContext execution)
    {
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        var songs = await wanted.ListAsync(owner, execution.CancellationToken);
        return new(200, new V2WantedList(songs.Select(From).ToArray()));
    }

    public async Task<V2Result> RetryAsync(ProtocolExecutionContext execution, string id)
    {
        if (!Guid.TryParseExact(id, "D", out var parsed) && !Guid.TryParseExact(id, "N", out parsed)) return new(400, null);
        try { return new(200, From(await wanted.RetryNowAsync(execution.RequireActor().EffectiveUserId!.Value, parsed, execution.CancellationToken))); }
        catch (KeyNotFoundException) { return new(404, null); }
    }

    internal static V2WantedSong From(WantedSong song) => new(song.Id, song.Kind, song.Cause, song.Reason, song.Title, song.Artist,
        song.Attempts, song.FirstSeenAt, song.NextTryAt)
    {
        Album = song.Album,
        LastTriedAt = song.LastTriedAt,
        WaitingOn = song.WaitingOn,
        MixId = song.PlaylistLinkId is { } link ? V2Ids.Mix(link) : null,
        PlaylistName = song.PlaylistName,
        AdditionId = song.PromotionRunId,
        TrackId = song.ItemId is { } item && item.StartsWith("ext-allstarr-song-", StringComparison.Ordinal) &&
            Guid.TryParse(item["ext-allstarr-song-".Length..], out var recording) ? V2Ids.Track(recording) : null
    };
}
