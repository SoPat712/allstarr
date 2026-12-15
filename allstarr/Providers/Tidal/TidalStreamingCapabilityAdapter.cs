// The playback-info request, quality ladder and manifest handling follow V1ck3s/octo-fiesta
// (octo-fiesta/Services/Tidal/TidalDownloadService.cs and TidalOfficialApi.cs), revision
// 7d7bd1a01a62538f752f1bb28cc64bf62f96b586, licensed under GPL-3.0.
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Operations;
using allstarr.Core.Providers.Spotify;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Core.Providers.Tidal;

/// <summary>
/// Streams a Tidal track with the selected listener's account at the best quality it allows. Lossless and lossy
/// tiers arrive as one signed file and keep real byte ranges; hi-res FLAC arrives as DASH segments, which are
/// relayed in order as one fragmented MP4 with its length filled in, like other sequential sources.
/// </summary>
public sealed class TidalStreamingCapabilityAdapter : IProviderStreamingCapability, IProviderAudioFormatSource
{
    public const string MediaClientName = "TidalMedia";
    private const int MaximumInitializationBytes = 1024 * 1024;
    private const int MaximumManifestBytes = 4 * 1024 * 1024;
    internal const long MaximumAudioBytes = 2L * 1024 * 1024 * 1024;
    private readonly HttpClient _api;
    private readonly HttpClient _media;
    private readonly TidalAuthClient _auth;
    private readonly IProviderAccountSecretAccessor _secrets;
    private readonly ILogger _logger;

    public TidalStreamingCapabilityAdapter(HttpClient api, HttpClient media, TidalAuthClient auth,
        IProviderAccountSecretAccessor secrets, ILogger<TidalStreamingCapabilityAdapter>? logger = null)
    {
        _api = api;
        _media = media;
        _auth = auth;
        _secrets = secrets;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    public string ProviderId => TidalProvider.StableProviderId;
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Streaming;

    public ProviderMediaFormat? PreferredFormat(ProviderAudioQuality quality) => quality switch
    {
        ProviderAudioQuality.DataSaver => new("audio/mp4", "m4a", "aac", bitrate: 96_000),
        ProviderAudioQuality.Lossy => new("audio/mp4", "m4a", "aac", bitrate: 320_000),
        ProviderAudioQuality.Lossless => new("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16),
        // A forecast only: hi-res masters arrive in MP4, the rest of the catalog as plain FLAC.
        _ => new("audio/flac", "flac", "flac", sampleRate: 96000, bitDepth: 24)
    };

    public async Task<ProviderOutcome<ProviderStreamLease>> GetStreamLeaseAsync(
        ProviderExecutionContext context, ProviderStreamLeaseRequest request)
    {
        var error = Validate(context, request.TrackId);
        if (error != null) return ProviderOutcome<ProviderStreamLease>.Failure(error);
        try
        {
            var resolved = await ResolveAsync(context, request);
            if (resolved.Error != null) return ProviderOutcome<ProviderStreamLease>.Failure(resolved.Error);
            var playback = resolved.Playback!;
            var lease = playback.Segmented
                ? new ProviderStreamLease($"tidal-stream-{Guid.CreateVersion7():N}", playback.Urls[0],
                    DateTimeOffset.UtcNow.AddMinutes(1), supportsByteRanges: false, supportsSeeking: false, playback.Media,
                    ProviderStreamRetryBehavior.RefreshLease,
                    (outbound, token) => OpenSegmentsAsync(outbound, playback, token), playback.Downgrade)
                : new ProviderStreamLease($"tidal-stream-{Guid.CreateVersion7():N}", playback.Urls[0],
                    DateTimeOffset.UtcNow.AddMinutes(1), supportsByteRanges: true, supportsSeeking: true, playback.Media,
                    ProviderStreamRetryBehavior.RefreshLease,
                    (outbound, token) => OpenFileAsync(outbound, playback.Urls[0], token), playback.Downgrade);
            return ProviderOutcome<ProviderStreamLease>.Success(lease);
        }
        catch (Exception exception)
        {
            return ProviderOutcome<ProviderStreamLease>.Failure(Classify(exception, context));
        }
    }

    public async Task<ProviderOutcome<ProviderStreamProbeResult>> ProbeStreamAsync(
        ProviderExecutionContext context, ProviderStreamLeaseRequest request)
    {
        var error = Validate(context, request.TrackId);
        if (error != null) return ProviderOutcome<ProviderStreamProbeResult>.Failure(error);
        try
        {
            var resolved = await ResolveAsync(context, request);
            return resolved.Error != null
                ? ProviderOutcome<ProviderStreamProbeResult>.Failure(resolved.Error)
                : ProviderOutcome<ProviderStreamProbeResult>.Success(new(true, DateTimeOffset.UtcNow, resolved.Playback!.Media));
        }
        catch (Exception exception)
        {
            return ProviderOutcome<ProviderStreamProbeResult>.Failure(Classify(exception, context));
        }
    }

    internal static string Tier(ProviderAudioQuality requested, ProviderQualityPolicy policy)
    {
        var effective = requested == ProviderAudioQuality.Any ? ProviderAudioQuality.HighResolution : requested;
        if (policy.Maximum != ProviderAudioQuality.Any && policy.Maximum < effective) effective = policy.Maximum;
        return effective switch
        {
            ProviderAudioQuality.DataSaver => "LOW",
            ProviderAudioQuality.Lossy => "HIGH",
            ProviderAudioQuality.Lossless => "LOSSLESS",
            _ => "HI_RES_LOSSLESS"
        };
    }

    private async Task<(TidalPlayback? Playback, ProviderError? Error)> ResolveAsync(
        ProviderExecutionContext context, ProviderStreamLeaseRequest request)
    {
        var account = context.Account!;
        var credential = await TidalProvider.ReadCredentialAsync(_secrets, account, context.CancellationToken);
        var session = await _auth.GetSessionAsync(account, credential, false, context.CancellationToken);
        var tier = Tier(request.RequestedQuality, context.Policy.Quality);
        for (var attempt = 0; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Get,
                $"{TidalAuthClient.ApiBaseUrl}tracks/{request.TrackId.Value}/playbackinfopostpaywall" +
                $"?audioquality={tier}&playbackmode=STREAM&assetpresentation=FULL&countryCode={session.CountryCode}");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _api.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, context.CancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                session = await _auth.GetSessionAsync(account, credential, true, context.CancellationToken);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Tidal playback info returned status {Status}.", (int)response.StatusCode);
                return (null, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => new(ProviderErrorKind.Unauthorized),
                    HttpStatusCode.TooManyRequests => new(ProviderErrorKind.RateLimited,
                        response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30)),
                    HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => new(ProviderErrorKind.TransientFailure),
                    // Tidal answers 403 and 404 for recordings this account or region cannot play.
                    _ => new(ProviderErrorKind.NotFound)
                });
            }
            if (response.Content.Headers.ContentLength is > MaximumManifestBytes)
                return (null, new(ProviderErrorKind.IncompatibleMedia));
            var body = await response.Content.ReadAsByteArrayAsync(context.CancellationToken);
            if (body.Length > MaximumManifestBytes) return (null, new(ProviderErrorKind.IncompatibleMedia));
            var playback = TidalPlayback.Read(body, request.RequestedQuality);
            if (playback == null) return (null, new(ProviderErrorKind.IncompatibleMedia));
            if (playback.Media.Codec == "aac" && context.Policy.Quality.Minimum >= ProviderAudioQuality.Lossless)
                return (null, new(ProviderErrorKind.IncompatibleMedia));
            return (playback, null);
        }
    }

    private async Task<HttpResponseMessage> OpenFileAsync(HttpRequestMessage request, Uri source, CancellationToken cancellationToken)
    {
        if (request.RequestUri != source || request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            throw new HttpRequestException("The provider stream request is invalid.");
        var response = await SendFollowingAsync(source, request.Method, request.Headers.Range, cancellationToken);
        if (response.IsSuccessStatusCode && (!AudioTransport(response) ||
            response.Content.Headers.ContentLength is > MaximumAudioBytes || response.Content.Headers.ContentRange?.Length is > MaximumAudioBytes))
        {
            response.Dispose();
            throw new InvalidDataException("The Tidal stream transport is incompatible.");
        }
        if (response.IsSuccessStatusCode) response.RequestMessage = request;
        return response;
    }

    private async Task<HttpResponseMessage> OpenSegmentsAsync(HttpRequestMessage request, TidalPlayback playback, CancellationToken cancellationToken)
    {
        if (request.RequestUri != playback.Urls[0] || request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            throw new HttpRequestException("The provider stream request is invalid.");
        HttpResponseMessage relay;
        if (request.Method == HttpMethod.Head)
        {
            relay = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new UnknownLengthContent() };
            relay.Content.Headers.ContentType = new(playback.Media.MimeType);
            return relay;
        }
        byte[] head;
        using (var initialization = await SendFollowingAsync(playback.Urls[0], HttpMethod.Get, null, cancellationToken))
        {
            if (!initialization.IsSuccessStatusCode)
                return new HttpResponseMessage(initialization.StatusCode) { RequestMessage = request };
            if (initialization.Content.Headers.ContentLength is > MaximumInitializationBytes)
                throw new InvalidDataException("The Tidal initialization segment is too large.");
            head = await ReadBoundedAsync(initialization.Content, MaximumInitializationBytes, cancellationToken);
        }
        if (playback.DurationSeconds is { } seconds) TidalMp4Duration.Patch(head, seconds);
        relay = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StreamContent(new TidalSegmentStream(head, playback.Urls.Skip(1).ToArray(),
                (uri, token) => SendFollowingAsync(uri, HttpMethod.Get, null, token)))
        };
        relay.Content.Headers.ContentType = new(playback.Media.MimeType);
        return relay;
    }

    private async Task<HttpResponseMessage> SendFollowingAsync(Uri uri, HttpMethod method, RangeHeaderValue? range, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            if (!TidalPlayback.SafeUri(uri)) throw new HttpRequestException("The provider target is unavailable.");
            using var request = new HttpRequestMessage(method, uri);
            if (range != null) request.Headers.Range = range;
            var response = await _media.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (hop >= 3 || location == null) throw new HttpRequestException("The provider redirect is unavailable.");
            uri = new Uri(uri, location);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) return buffer.ToArray();
            if (buffer.Length + read > limit) throw new InvalidDataException("The Tidal segment is too large.");
            buffer.Write(chunk, 0, read);
        }
    }

    private static bool AudioTransport(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is null or "audio/flac" or "audio/x-flac" or "audio/mp4" or "audio/m4a" or
            "audio/aac" or "application/octet-stream" or "binary/octet-stream";

    private static ProviderError? Validate(ProviderExecutionContext context, ProviderExternalResourceId trackId)
    {
        ArgumentNullException.ThrowIfNull(context);
        try { context.RequireResourceOwner(trackId, ProviderResourceKind.Track); }
        catch (Exception exception) when (exception is ArgumentException or UnauthorizedAccessException)
        { return new(ProviderErrorKind.Forbidden); }
        if (!context.ProviderId.Equals(TidalProvider.StableProviderId, StringComparison.Ordinal) ||
            !context.Policy.AllowsProvider(TidalProvider.StableProviderId))
            return new(ProviderErrorKind.Forbidden);
        if (!TidalProvider.ValidId(trackId.Value)) return new(ProviderErrorKind.NotFound);
        if (context.CancellationToken.IsCancellationRequested) return new(ProviderErrorKind.Canceled);
        if (context.IsExpired(DateTimeOffset.UtcNow)) return new(ProviderErrorKind.CapabilityUnavailable);
        return context.Account == null ? new(ProviderErrorKind.AccountNeedsConfiguration) : null;
    }

    private static ProviderError Classify(Exception exception, ProviderExecutionContext context) => exception switch
    {
        OperationCanceledException when context.CancellationToken.IsCancellationRequested => new(ProviderErrorKind.Canceled),
        OperationCanceledException => new(ProviderErrorKind.TransientFailure),
        KeyNotFoundException => new(ProviderErrorKind.AccountNeedsConfiguration),
        InvalidDataException or FormatException or JsonException => new(ProviderErrorKind.IncompatibleMedia),
        HttpRequestException http => ProviderCatalogMetadata.HttpError(http),
        IOException => new(ProviderErrorKind.TransientFailure),
        _ => new(ProviderErrorKind.PermanentFailure)
    };
}

/// <summary>Headers for a sequential body whose length is only known once every segment has arrived.</summary>
internal sealed class UnknownLengthContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

/// <summary>What a playback-info answer resolved to: the files to read, their format and how they are delivered.</summary>
internal sealed record TidalPlayback(ProviderMediaFormat Media, IReadOnlyList<Uri> Urls, bool Segmented, double? DurationSeconds, string? Downgrade)
{
    public override string ToString() => $"TidalPlayback {{ Media = {Media.Codec}, Segments = {Urls.Count}, Urls = <redacted> }}";

    public static TidalPlayback? Read(byte[] body, ProviderAudioQuality requested)
    {
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        // A track the account cannot play in full comes back as a short preview.
        if (TidalCredential.Text(root, "assetPresentation") is { } presentation &&
            !presentation.Equals("FULL", StringComparison.OrdinalIgnoreCase)) return null;
        var manifestType = TidalCredential.Text(root, "manifestMimeType") ?? string.Empty;
        var encoded = TidalCredential.Text(root, "manifest");
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        var manifest = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        var delivered = TidalCredential.Text(root, "audioQuality")?.ToUpperInvariant();
        var bitDepth = Positive(root, "bitDepth");
        var sampleRate = Positive(root, "sampleRate");
        if (manifestType.Contains("dash", StringComparison.OrdinalIgnoreCase))
        {
            var dash = TidalDashManifest.Parse(manifest);
            var urls = Uris(dash.Urls);
            if (urls == null) return null;
            var media = Format(dash.Codecs, dash.MimeType, delivered, bitDepth, sampleRate, true);
            return media == null ? null : new(media, urls, urls.Count > 1, dash.DurationSeconds, DowngradeReason(requested, media));
        }
        if (!manifestType.Contains("bts", StringComparison.OrdinalIgnoreCase)) return null;
        using var bts = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
        var item = bts.RootElement;
        if (item.ValueKind != JsonValueKind.Object) return null;
        // Encrypted files need a device client's key; the web player client receives plain files.
        if (TidalCredential.Text(item, "encryptionType") is { } encryption && !encryption.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!item.TryGetProperty("urls", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var files = Uris(list.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToArray());
        if (files == null) return null;
        var format = Format(TidalCredential.Text(item, "codecs"), TidalCredential.Text(item, "mimeType"), delivered, bitDepth, sampleRate, false);
        return format == null ? null : new(format, [files[0]], false, null, DowngradeReason(requested, format));
    }

    private static ProviderMediaFormat? Format(string? codecs, string? mimeType, string? delivered, int? bitDepth, int? sampleRate, bool fragmented)
    {
        var codec = codecs?.ToLowerInvariant() ?? string.Empty;
        var mime = mimeType?.ToLowerInvariant() ?? string.Empty;
        if (codec.Contains("flac") || mime.Contains("flac"))
        {
            var depth = bitDepth ?? (delivered == "HI_RES_LOSSLESS" ? 24 : 16);
            var rate = sampleRate ?? (depth > 16 ? null : 44100);
            return mime.Contains("mp4") || fragmented
                ? new("audio/mp4", "mp4", "flac", sampleRate: rate, bitDepth: depth)
                : new("audio/flac", "flac", "flac", sampleRate: rate, bitDepth: depth);
        }
        if (codec.StartsWith("mp4a", StringComparison.Ordinal) || codec.Contains("aac") || mime.Contains("mp4"))
            return new("audio/mp4", "m4a", "aac", bitrate: delivered == "LOW" ? 96_000 : 320_000);
        return null;
    }

    private static string? DowngradeReason(ProviderAudioQuality requested, ProviderMediaFormat media) => requested switch
    {
        ProviderAudioQuality.HighResolution when media.Codec == "flac" && media.BitDepth is <= 16 =>
            "Tidal has this recording in CD quality only.",
        ProviderAudioQuality.HighResolution or ProviderAudioQuality.Lossless when media.Codec == "aac" =>
            "Tidal returned lossy AAC for this recording.",
        _ => null
    };

    private static List<Uri>? Uris(IReadOnlyList<string> values)
    {
        if (values.Count is 0 or > TidalDashManifest.MaximumSegments) return null;
        var uris = new List<Uri>(values.Count);
        foreach (var value in values)
        {
            if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || !SafeUri(uri)) return null;
            uris.Add(uri);
        }
        return uris;
    }

    internal static bool SafeUri(Uri uri) =>
        OutboundRequestGuard.TryCreateSafeHttpUri(uri.AbsoluteUri, out var safe, out _) &&
        safe!.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(safe.UserInfo);

    private static int? Positive(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0
            ? number : null;
}

/// <summary>
/// Relays a fragmented MP4 one segment at a time: the patched initialization bytes, then each media segment
/// as it arrives. A segment that fails ends the stream with an error rather than leaving a gap.
/// </summary>
internal sealed class TidalSegmentStream(
    byte[] head, IReadOnlyList<Uri> segments, Func<Uri, CancellationToken, Task<HttpResponseMessage>> open) : Stream
{
    private static readonly TimeSpan SegmentReadTimeout = TimeSpan.FromSeconds(15);
    private int _headOffset;
    private int _next;
    private long _delivered;
    private HttpResponseMessage? _response;
    private Stream? _current;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        if (_headOffset < head.Length)
        {
            var count = Math.Min(buffer.Length, head.Length - _headOffset);
            head.AsMemory(_headOffset, count).CopyTo(buffer);
            _headOffset += count;
            return Delivered(count);
        }
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SegmentReadTimeout);
            if (_current == null)
            {
                if (_next >= segments.Count) return 0;
                var response = await open(segments[_next++], timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    response.Dispose();
                    throw new IOException("A Tidal media segment is unavailable.");
                }
                _response = response;
                _current = await response.Content.ReadAsStreamAsync(timeout.Token);
            }
            var read = await _current.ReadAsync(buffer, timeout.Token);
            if (read > 0) return Delivered(read);
            CloseCurrent();
        }
    }

    private int Delivered(int count)
    {
        _delivered += count;
        if (_delivered > TidalStreamingCapabilityAdapter.MaximumAudioBytes)
            throw new IOException("The provider audio exceeded the size limit.");
        return count;
    }

    private void CloseCurrent()
    {
        _current?.Dispose();
        _response?.Dispose();
        _current = null;
        _response = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CloseCurrent();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
