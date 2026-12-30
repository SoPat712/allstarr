namespace allstarr.Providers.Contracts;

public enum ProviderStreamRetryBehavior
{
    DoNotRetry,
    RetrySameLeaseOnce,
    RefreshLease
}

public delegate Task<HttpResponseMessage> ProviderStreamResponseFactory(
    HttpRequestMessage request,
    CancellationToken cancellationToken);

public sealed record ProviderStreamLeaseRequest
{
    public ProviderStreamLeaseRequest(
        ProviderExternalResourceId trackId,
        ProviderAudioQuality requestedQuality = ProviderAudioQuality.Any,
        long? rangeStart = null)
    {
        ArgumentNullException.ThrowIfNull(trackId);
        trackId.RequireOwner(trackId.ProviderId, ProviderResourceKind.Track);
        if (!Enum.IsDefined(requestedQuality))
        {
            throw new ArgumentOutOfRangeException(nameof(requestedQuality));
        }

        if (rangeStart is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeStart));
        }

        TrackId = trackId;
        RequestedQuality = requestedQuality;
        RangeStart = rangeStart;
    }

    public ProviderExternalResourceId TrackId { get; }

    public ProviderAudioQuality RequestedQuality { get; }

    public long? RangeStart { get; }
}

/// <summary>
/// A protected proxy-boundary lease. SourceUri may be signed and must never be logged or returned by a controller.
/// </summary>
public sealed class ProviderStreamLease
{
    public ProviderStreamLease(
        string leaseId,
        Uri sourceUri,
        DateTimeOffset expiresAt,
        bool supportsByteRanges,
        bool supportsSeeking,
        ProviderMediaFormat media,
        ProviderStreamRetryBehavior retryBehavior,
        ProviderStreamResponseFactory? responseFactory = null,
        string? qualityDowngradeReason = null)
    {
        ArgumentNullException.ThrowIfNull(sourceUri);
        ArgumentNullException.ThrowIfNull(media);
        if (!sourceUri.IsAbsoluteUri ||
            sourceUri.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(sourceUri.UserInfo))
        {
            throw new ArgumentException("Stream lease sources must use HTTP or HTTPS.", nameof(sourceUri));
        }

        if (expiresAt == default)
        {
            throw new ArgumentException("A stream lease expiry is required.", nameof(expiresAt));
        }

        if (!Enum.IsDefined(retryBehavior))
        {
            throw new ArgumentOutOfRangeException(nameof(retryBehavior));
        }

        LeaseId = ProviderContractValidation.RequiredText(leaseId, nameof(leaseId), 200);
        ProtectedSourceUri = sourceUri;
        ExpiresAt = expiresAt;
        SupportsByteRanges = supportsByteRanges;
        SupportsSeeking = supportsSeeking;
        Media = media;
        RetryBehavior = retryBehavior;
        ProtectedResponseFactory = responseFactory;
        QualityDowngradeReason = qualityDowngradeReason == null
            ? null
            : ProviderContractValidation.SafeMessage(
                qualityDowngradeReason,
                nameof(qualityDowngradeReason));
    }

    public string LeaseId { get; }

    internal Uri ProtectedSourceUri { get; }

    public DateTimeOffset ExpiresAt { get; }

    public bool SupportsByteRanges { get; }

    public bool SupportsSeeking { get; }

    public ProviderMediaFormat Media { get; }

    public ProviderStreamRetryBehavior RetryBehavior { get; }

    public string? QualityDowngradeReason { get; }

    /// <summary>
    /// Whether a download of this song would fetch the very same file: the source plays and downloads the same way, and
    /// the account delivered the quality a download insists on. Hearing it then proves downloads too.
    /// </summary>
    public bool ProvesDownload { get; init; }

    internal ProviderStreamResponseFactory? ProtectedResponseFactory { get; }

    public override string ToString() =>
        $"ProviderStreamLease {{ LeaseId = {LeaseId}, ExpiresAt = {ExpiresAt:O}, SourceUri = \u003Credacted\u003E }}";
}

public sealed record ProviderStreamProbeResult(
    bool Available,
    DateTimeOffset ObservedAt,
    ProviderMediaFormat? Media = null);

public interface IProviderStreamingCapability : IProviderCapability
{
    Task<ProviderOutcome<ProviderStreamLease>> GetStreamLeaseAsync(
        ProviderExecutionContext context,
        ProviderStreamLeaseRequest request);

    Task<ProviderOutcome<ProviderStreamProbeResult>> ProbeStreamAsync(
        ProviderExecutionContext context,
        ProviderStreamLeaseRequest request);
}

public sealed record ProviderRecordingAvailabilityRequest(
    string SampleId,
    string Title,
    IReadOnlyList<string> ArtistNames,
    string? Isrc,
    long? DurationMilliseconds,
    IReadOnlyDictionary<string, string> ProviderIds)
{
    public int? ExplicitContentLyrics { get; init; }

    public string? Album { get; init; }

    // Every code the recording is known by: a remaster or another release often has one of its own.
    public IReadOnlyList<string> Isrcs { get; init; } = Isrc == null ? [] : [Isrc];
}

public sealed record ProviderRecordingAvailability(ProviderExternalResourceId? TrackId, string? Reason = null);

public interface IProviderRecordingStreamingCapability : IProviderStreamingCapability
{
    bool SupportsRecordingAvailability => false;

    Task<ProviderOutcome<ProviderRecordingAvailability>> ResolveRecordingAsync(
        ProviderExecutionContext context, ProviderRecordingAvailabilityRequest recording, ProviderAudioQuality quality) =>
        Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Failure(new ProviderError(ProviderErrorKind.NotSupported)));
}

public interface IProviderDownloadStreamingCapability : IProviderRecordingStreamingCapability
{
}

public interface IProviderDiagnosticSampleSearch
{
    Task<ProviderOutcome<ProviderRecordingAvailability>> DiscoverSampleAsync(
        ProviderExecutionContext context, string query, ProviderAudioQuality quality);
}
