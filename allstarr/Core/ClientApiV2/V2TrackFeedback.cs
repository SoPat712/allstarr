using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;

namespace allstarr.Core.ClientApiV2;

public sealed record V2SetTrackFeedback(
    [property: JsonPropertyName("kind"), Description("`more` for more music like this song, `less` for less of this song.")] string? Kind,
    [property: JsonPropertyName("todayOnly"), Description("Forgets the choice at the listener's midnight. Needs `timeZoneId`.")] bool TodayOnly = false,
    [property: JsonPropertyName("timeZoneId"), Description("The listener's time zone, such as `Europe/Berlin`.")] string? TimeZoneId = null);

[Description("What the listener said about a song, which autoplay and mixes go by.")]
public sealed record V2TrackFeedback(
    [property: JsonPropertyName("kind"), Description("`more`, `less` or null when nothing was said.")] string? Kind,
    [property: JsonPropertyName("about"), Description("For `more`, the style or artist there will be more of, such as `indie pop`. Another song of the same style shows the same choice.")] string? About,
    [property: JsonPropertyName("until"), Description("When a choice for today ends; null for one that stays.")] DateTimeOffset? Until);

public sealed class V2TrackFeedbackEndpoints(V2TrackReader reader, TasteService taste)
{
    public Task<V2Result> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string id) =>
        ExecuteAsync(http, execution, id, (_, _) => Task.CompletedTask);

    public Task<V2Result> SetAsync(HttpContext http, ProtocolExecutionContext execution, string id, V2SetTrackFeedback? request) =>
        request?.Kind is not ("more" or "less") ? Task.FromResult(new V2Result(400, null))
            : ExecuteAsync(http, execution, id, (owner, song) => taste.ChooseForSongAsync(owner, song, request.Kind == "more",
                request.TodayOnly, request.TimeZoneId, execution.CancellationToken));

    /// <summary>Takes back the choice a read shows.</summary>
    public Task<V2Result> ClearAsync(HttpContext http, ProtocolExecutionContext execution, string id) =>
        ExecuteAsync(http, execution, id, async (owner, song) =>
        {
            if (await taste.ChoiceForSongAsync(owner, song, execution.CancellationToken) is { } choice)
                await taste.DeleteNudgeAsync(owner, choice.Kind, choice.Name, execution.CancellationToken);
        });

    private async Task<V2Result> ExecuteAsync(HttpContext http, ProtocolExecutionContext execution, string id, Func<Guid, Song, Task> change)
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out _)) return new(400, null);
        if (execution.Actor?.EffectiveUserId is not { } owner) return new(404, null);
        var (read, sources) = await reader.ReadWithSourcesAsync(http, execution, [id], false);
        if (read.Tracks.FirstOrDefault() is not { } track) return new(404, null);
        var artists = track.Artists.Select(artist => artist.Name).ToList();
        var song = new Song
        {
            Id = sources[track.Id],
            CanonicalRecordingId = Guid.TryParse(track.CanonicalRecordingId, out var recording) ? recording : null,
            Title = track.Title,
            Artist = artists.FirstOrDefault() ?? "",
            Artists = artists
        };
        try
        {
            await change(owner, song);
            var choice = await taste.ChoiceForSongAsync(owner, song, execution.CancellationToken);
            return new(200, choice == null ? new V2TrackFeedback(null, null, null)
                : new V2TrackFeedback(choice.Mode == "more" ? "more" : "less", choice.Kind == "song" ? null : choice.Name, choice.ExpiresAt));
        }
        catch (ArgumentException) { return new(400, null); }
    }
}
