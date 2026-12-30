using System.Text.Json.Serialization;

namespace allstarr.Core.ClientApiV2;

public sealed record V2PlaybackStatus(
    [property: JsonPropertyName("playbackId")] string PlaybackId,
    [property: JsonPropertyName("delivered")] V2PlaybackFormat? Delivered,
    [property: JsonPropertyName("serving")] V2ServingFacts? Serving)
{
    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("The service that served a media-server stream; set when read by its X-Allstarr-Playback-Request id.")]
    public V2Provider? Provider { get; init; }

    [JsonPropertyName("cached"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Cached { get; init; }

    [JsonPropertyName("routeReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RouteReason { get; init; }

    [JsonPropertyName("trackId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("The id the stream was requested by.")]
    public string? TrackId { get; init; }

    [JsonPropertyName("startedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StartedAt { get; init; }

    [JsonPropertyName("outcome"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("For a media-server stream: played when a source served it, failed when none could.")]
    public string? Outcome { get; init; }

    [JsonPropertyName("retryAfterSeconds"),
     System.ComponentModel.Description("For a failed play: seconds until the soonest source tried takes requests again, when every source tried said when; otherwise null.")]
    public int? RetryAfterSeconds { get; init; }

    [JsonPropertyName("attempts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("The sources that did not serve this play, in the order they were tried; set on a failed play, and on a play served after others failed.")]
    public IReadOnlyList<V2PlaybackAttempt>? Attempts { get; init; }

    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("In a failed stream's error body only: a short message for people.")]
    public string? Error { get; init; }

    [JsonPropertyName("code"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("In a failed stream's error body only: a stable error code.")]
    public string? Code { get; init; }
}

/// <summary>A source that did not serve a play: why, and the wait it asked for, as of <see cref="At"/>.</summary>
public sealed record V2PlaybackAttempt(
    [property: JsonPropertyName("providerId")] string ProviderId,
    [property: JsonPropertyName("providerName")] string ProviderName,
    [property: JsonPropertyName("outcome"),
     System.ComponentModel.Description("rate-limited, blocked, not-found, unplayable (it sent a file that can't be played), timed-out, unavailable, or paused (skipped while the source waits out an earlier refusal).")]
    string Outcome,
    [property: JsonPropertyName("retryAfterSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("The wait the source asked for, counted from at.")]
    int? RetryAfterSeconds,
    [property: JsonPropertyName("at")] DateTimeOffset At);
