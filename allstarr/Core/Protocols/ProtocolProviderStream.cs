using allstarr.Core.ClientApi;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using System.Net;
using allstarr.Core.Music;
using allstarr.Core.Capabilities;
using allstarr.Core.Storage;
using allstarr.Core.ManagedFiles;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed class ProtocolProviderAccountAccessException()
    : UnauthorizedAccessException("This song plays from another listener's Apple Music account. Ask an administrator to share it.");

public sealed class ProtocolProviderUnavailableException(ProviderError error)
    : HttpRequestException(error.SafeMessage, null, HttpStatusCode.ServiceUnavailable)
{
    /// <summary>When the cause clears by itself (a source that is unwell or rate limited), how long to wait first.</summary>
    public TimeSpan? RetryAfter => error.RetryAfter;

    /// <summary>Tells the app when to ask again, when that is known.</summary>
    internal void MarkResponse(HttpResponse response)
    {
        if (RetryAfter is { } wait)
            response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The song can't play until someone changes a setting: no source may play it (each is off, manual-only or has no
    /// account), or Apple needs a sign-in or a gateway update. Asking again soon won't help, so apps can skip it.
    /// </summary>
    public bool Lasting => error.Code is "no-playable-source" || error.Code == ProviderError.AppleDownloadSignInRequired().Code ||
        error.Code == ProviderError.AppleDownloadGatewayUpdateRequired().Code;
}

public sealed record ProtocolProviderStream(
    HttpResponseMessage Response,
    ProviderStreamLease Lease,
    string ServingProviderId,
    string? ServingExternalId = null,
    Guid? ServingAccountId = null,
    bool IsCached = false,
    ProviderAudioQuality EffectiveQuality = ProviderAudioQuality.Any,
    string SelectionReason = "provider-priority",
    long? ServingAccountRevision = null)
{
    internal object ObservationToken { get; } = new();
    internal PlaybackFileFacts FileFacts { get; init; } = new();
    internal Func<CancellationToken, Task<HttpResponseMessage>>? OpenOriginalResponseAsync { get; init; }
    public Guid? ServingManagedFileId { get; init; }
    internal string? StoredFilePath { get; init; }
}

internal sealed class PlaybackFileFacts
{
    internal Song? Catalog { get; init; }
    internal Func<TrackMediaFacts, CancellationToken, Task>? RecordAsync { get; set; }
    internal TrackMediaFacts? Measured { get; set; }
    internal double? ExpectedDurationSeconds { get; set; }
    internal bool DurationIsDerived { get; set; }
    internal Action? SourceFailed { get; set; }
    internal bool Failed { get; set; }
    /// <summary>
    /// The length of the file the listener was sent, as its source declared it. Unlike <see cref="Size"/> it never
    /// comes from what was stored about the song before, so it can prove that a later request reads the same file.
    /// </summary>
    internal long? DeliveredSize { get; set; }
    private long size = -1;
    public long? Size
    {
        get { var value = Interlocked.Read(ref size); return value < 0 ? null : value; }
        set => Interlocked.Exchange(ref size, value ?? -1);
    }
    public ProviderMediaFormat? Media { get; set; }
}
