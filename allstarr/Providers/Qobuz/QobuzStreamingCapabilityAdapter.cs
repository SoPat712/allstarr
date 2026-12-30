using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Providers.Qobuz;

public sealed class QobuzStreamingCapabilityAdapter : IProviderStreamingCapability, IProviderAudioFormatSource
{
    private readonly HttpClient http;
    private readonly IProviderAccountSecretAccessor secrets;
    private readonly QobuzMediaClient downloads;
    private readonly string? configuredQuality;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public QobuzStreamingCapabilityAdapter(
        IHttpClientFactory clients,
        IProviderAccountSecretAccessor secrets,
        QobuzMediaClient downloads,
        IOptions<QobuzSettings> settings)
        : this(clients.CreateClient(QobuzDownloadCapabilityAdapter.HttpClientName),
            secrets, downloads, settings.Value.Quality)
    { }

    public QobuzStreamingCapabilityAdapter(
        HttpClient http,
        IProviderAccountSecretAccessor secrets,
        QobuzMediaClient downloads,
        string? configuredQuality)
    {
        this.http = http;
        this.secrets = secrets;
        this.downloads = downloads;
        this.configuredQuality = configuredQuality;
    }

    public string ProviderId => QobuzDownloadCapabilityAdapter.StableProviderId;
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Streaming;

    public ProviderMediaFormat? PreferredFormat(ProviderAudioQuality quality)
    {
        var declared = QobuzDownloadCapabilityAdapter.Quality(quality, configuredQuality) switch
        {
            "FLAC_24_LOW" => "FLAC 24 96",
            "FLAC_24_HIGH" => "FLAC 24 192",
            var other => other
        };
        return ProviderDeclaredAudio.Parse(declared);
    }

    public async Task<ProviderOutcome<ProviderStreamLease>> GetStreamLeaseAsync(
        ProviderExecutionContext context,
        ProviderStreamLeaseRequest request)
    {
        var error = ProviderAccountMedia.Validate(context, request.TrackId, ProviderId);
        if (error != null) return ProviderOutcome<ProviderStreamLease>.Failure(error);
        try
        {
            var resolved = await ResolveAsync(context, request);
            if (resolved == null)
                return ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration));
            return ProviderOutcome<ProviderStreamLease>.Success(new(
                $"qobuz-stream-{Guid.CreateVersion7():N}",
                resolved.Value.Source,
                DateTimeOffset.UtcNow.AddMinutes(1),
                supportsByteRanges: true,
                supportsSeeking: true,
                resolved.Value.Media,
                ProviderStreamRetryBehavior.RefreshLease,
                (outbound, token) => OpenAsync(
                    outbound, resolved.Value.Media, token))
            { ProvesDownload = resolved.Value.FullQuality });
        }
        catch (Exception exception)
        {
            return ProviderOutcome<ProviderStreamLease>.Failure(ProviderAccountMedia.StreamError(
                exception, context, QobuzDownloadCapabilityAdapter.HttpError, ProviderErrorKind.PermanentFailure));
        }
    }

    public async Task<ProviderOutcome<ProviderStreamProbeResult>> ProbeStreamAsync(
        ProviderExecutionContext context,
        ProviderStreamLeaseRequest request)
    {
        var error = ProviderAccountMedia.Validate(context, request.TrackId, ProviderId);
        if (error != null) return ProviderOutcome<ProviderStreamProbeResult>.Failure(error);
        try
        {
            var resolved = await ResolveAsync(context, request);
            return resolved == null
                ? ProviderOutcome<ProviderStreamProbeResult>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration))
                : ProviderOutcome<ProviderStreamProbeResult>.Success(new(
                    true, DateTimeOffset.UtcNow, resolved.Value.Media));
        }
        catch (Exception exception)
        {
            return ProviderOutcome<ProviderStreamProbeResult>.Failure(ProviderAccountMedia.StreamError(
                exception, context, QobuzDownloadCapabilityAdapter.HttpError, ProviderErrorKind.TransientFailure));
        }
    }

    private async Task<(Uri Source, ProviderMediaFormat Media, bool FullQuality)?> ResolveAsync(
        ProviderExecutionContext context,
        ProviderStreamLeaseRequest request)
    {
        var credential = await QobuzDownloadCapabilityAdapter.ReadCredentialAsync(secrets, context);
        if (credential == null) return null;
        var prepared = await downloads.ResolveDownloadAsync(
            request.TrackId.Value,
            credential.UserAuthToken,
            QobuzDownloadCapabilityAdapter.Quality(request.RequestedQuality, configuredQuality),
            context.CancellationToken);
        if (prepared.IsSample ||
            !QobuzDownloadCapabilityAdapter.TryMedia(prepared, out var media, out _) ||
            !ProviderAccountMedia.TryHttpsUri(prepared.Url, out var source))
            throw new InvalidDataException("The Qobuz stream response is incompatible.");
        // A download refuses what an account was stepped down to; playback takes it.
        return (source, media!, prepared.AccountDowngrade == null);
    }

    private async Task<HttpResponseMessage> OpenAsync(
        HttpRequestMessage request,
        ProviderMediaFormat media,
        CancellationToken cancellationToken)
    {
        var response = await http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) return response;
        if (response.RequestMessage?.RequestUri != request.RequestUri ||
            !QobuzDownloadCapabilityAdapter.ValidTransportType(
                response.Content.Headers.ContentType?.MediaType, media.MimeType))
        {
            response.Dispose();
            throw new InvalidDataException("The Qobuz stream transport is incompatible.");
        }
        return response;
    }
}
