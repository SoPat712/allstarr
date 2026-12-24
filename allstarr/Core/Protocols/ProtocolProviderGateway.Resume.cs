using System.Net;
using System.Net.Http.Headers;
using allstarr.Core.Capabilities;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Routing;

namespace allstarr.Core.Protocols;

// A request for the rest of a song reads the file its start came from. Another source's file is a different sequence of
// bytes even for the same recording, and joining the two is heard as noise or a jump, so it is used only when it is
// provably the same length and format.
public sealed partial class ProtocolProviderGateway
{
    /// <summary>Whether this source served the start of the song.</summary>
    private static bool ServedBy(PlaybackStreamSource? served, ProviderRouteCandidate<IProviderStreamingCapability> candidate,
        ProviderExternalResourceId track) =>
        served is { ManagedFileId: null } && served.ProviderId == candidate.Provider.Id && served.ExternalId == track.Value;

    /// <summary>
    /// Whether the source that served the start may be asked for the rest although the song is paused there. It paused
    /// because it just stopped; a wait the service itself asked for is still kept.
    /// </summary>
    private static bool MayResumePaused(ProviderError pause) => pause.Kind != ProviderErrorKind.RateLimited;

    /// <summary>The whole file's length, as the response declares it; null when it doesn't.</summary>
    private static long? FileLength(ProtocolProviderStream stream) =>
        stream.Response.StatusCode == HttpStatusCode.PartialContent
            ? stream.Response.Content.Headers.ContentRange?.Length
            : StreamDurationGuidance.DeclaredLength(stream.Response.Content) ?? stream.Response.Content.Headers.ContentLength;

    /// <summary>
    /// Whether the asked bytes lie inside the file that was served. A source that then calls them out of range has
    /// changed its file.
    /// </summary>
    private static bool IsWithinServedFile(PlaybackStreamSource? served, RangeHeaderValue? range) =>
        served?.DeliveredSize is { } length && range != null && StreamByteRanges.TryResolve(range, length, out _, out _);

    /// <summary>
    /// Whether this source calling the asked bytes out of range settles the request. Only the file the listener is
    /// hearing can say an offset lies past its end; when that file is unknown, the source the song was asked from most
    /// likely holds it.
    /// </summary>
    private static bool EndsAtRange(PlaybackStreamSource? served, bool servedStart, ProviderExternalResourceId track,
        ProviderExternalResourceId requested, RangeHeaderValue? range) =>
        served == null ? track == requested : servedStart && !IsWithinServedFile(served, range);

    /// <summary>
    /// Whether this stream carries on the file the listener already has the start of. The same song at the same source
    /// and quality does unless its length changed; any other file must match in length and format. Nothing is known about
    /// what was served after a restart, or an hour after the song was opened: the stream is then accepted, since
    /// refusing it would break every seek.
    /// </summary>
    private static bool ContinuesServedFile(PlaybackStreamSource? served, ProtocolProviderStream stream)
    {
        // A converted song is always sent whole from its beginning, so nothing is joined.
        if (served == null || served.SeekRung == "transcoded") return true;
        var sameRoute = stream.ServingProviderId == served.ProviderId && stream.ServingExternalId == served.ExternalId &&
            stream.ServingManagedFileId == served.ManagedFileId && stream.EffectiveQuality == served.SourceQuality;
        // Apple audio is streamed while it is prepared and rewritten once complete. A FLAC keeps its length and an MP4 is
        // continued from the streamed bytes; when those are gone, the rewritten file is the only one left.
        if (sameRoute && ProviderIds.IsAppleMusicKitOrDownload(served.ProviderId)) return true;
        // A source without byte ranges answers with the whole song again, which joins nothing.
        if (sameRoute && !stream.IsCached && stream.Response.StatusCode == HttpStatusCode.OK) return true;
        if (served.DeliveredSize is not { } expected || (stream.FileFacts.DeliveredSize ?? FileLength(stream)) is not { } actual)
            return sameRoute;
        return expected == actual && (sameRoute || SameFormat(served.Media, stream.FileFacts.Media ?? stream.Lease.Media));
    }

    /// <summary>
    /// Whether another source's file may carry on once the one that was served is gone for good. Players find the next
    /// MP3 frame by themselves, so a file of the same bitrate goes on with a short jump at most; no other format does.
    /// </summary>
    private static bool MayJoinLost(PlaybackStreamSource? served, ProtocolProviderStream stream) =>
        served?.Media is { Codec: "mp3" } media && SameFormat(media, stream.FileFacts.Media ?? stream.Lease.Media) &&
        served.DeliveredSize is { } expected && (stream.FileFacts.DeliveredSize ?? FileLength(stream)) is { } actual &&
        Math.Abs(expected - actual) <= expected * 0.03;

    private static bool SameFormat(ProviderMediaFormat? served, ProviderMediaFormat media) =>
        served != null && Same(ProviderAudioDeliveryRequest.Container(served.Container), ProviderAudioDeliveryRequest.Container(media.Container)) &&
        (served.Codec == "unknown" || media.Codec == "unknown" || Same(served.Codec, media.Codec)) &&
        (served.SampleRate == null || media.SampleRate == null || served.SampleRate == media.SampleRate) &&
        (served.BitDepth == null || media.BitDepth == null || served.BitDepth == media.BitDepth) &&
        (served.Channels == null || media.Channels == null || served.Channels == media.Channels);

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
}
