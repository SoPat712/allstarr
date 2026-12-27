using allstarr.Core.Caching;
using allstarr.Core.Operations;
using allstarr.Core.Capabilities;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.Providers.Lyrics;

public sealed class LyricsPlusCapabilityAdapter(
    HttpClient http,
    IApplicationCache? cache,
    Func<CancellationToken, Task<string>> configuredEndpoint,
    Func<TimeSpan>? lyricsTtl = null,
    CloudflareChallengeSolver? solver = null) : IProviderLyricsCapability, IInternalLyricsCapability
{
    public const string HttpClientName = "LyricsPlus";
    private const int MaximumBytes = 2_000_000;
    private static readonly string[] PublicEndpoints =
        ["https://lyricsplus.binimum.org/", "https://lyricsplus.prjktla.my.id/"];
    public string ProviderId => "lyricsplus";
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Lyrics;
    internal sealed record EndpointConfiguration(string Endpoint, string Binding, long Revision);
    internal Func<CancellationToken, Task<EndpointConfiguration>>? EndpointReader { get; init; }
    private sealed record SourceSnapshot(IReadOnlyList<Uri> Endpoints, ChallengeSolverConfiguration? Solver,
        LyricsConfigurationId Id, bool Ready) : LyricsSourceSnapshot(Id, LyricsSpeculationMode.RecentHealthy, Ready);
    internal static async Task<EndpointConfiguration> ReadEndpointAsync(allstarr.Core.Settings.IDurableRuntimeSettings settings, CancellationToken token)
    {
        var value = await settings.GetAsync("LyricsPlus:BaseUrl", token);
        return new(value.NormalizedValue, value.Origin + ":" + value.Revision + ":" + value.NormalizedValue, value.Revision ?? 0);
    }

    internal static string StoredCacheKey(string configuredEndpoint, ProviderLyricsRequest request) =>
        CacheKey((string.IsNullOrWhiteSpace(configuredEndpoint) ? PublicEndpoints : [configuredEndpoint])
            .Select(endpoint => OutboundRequestGuard.TryCreateConfiguredServiceUri(endpoint, out var uri, out _)
                ? uri! : throw new ArgumentException("Lyrics endpoint is unavailable.")).ToArray(), request);

    private static string CacheKey(IReadOnlyList<Uri> endpoints, ProviderLyricsRequest request) =>
        "lyrics:v4:lyricsplus:" + Hash(JsonSerializer.Serialize(new
        {
            Endpoints = endpoints.Select(uri => uri.AbsoluteUri),
            request.Isrc,
            request.TrackTitle,
            request.ArtistNames,
            request.AlbumTitle,
            request.DurationSeconds,
            request.PreferredFormat
        }));
    private static bool CanSolve(Uri endpoint) => endpoint.Scheme == "https" && endpoint.IsDefaultPort &&
        endpoint.UserInfo.Length == 0 && endpoint.IdnHost.Equals("lyricsplus.binimum.org", StringComparison.OrdinalIgnoreCase);
    async ValueTask<LyricsSourceSnapshot> IInternalLyricsCapability.CaptureSourceAsync(CancellationToken token) => await CaptureAsync(token);
    private async ValueTask<SourceSnapshot> CaptureAsync(CancellationToken token)
    {
        var configured = EndpointReader != null ? await EndpointReader(token) : new EndpointConfiguration(await configuredEndpoint(token), "", 0);
        var endpoints = string.IsNullOrWhiteSpace(configured.Endpoint) ? PublicEndpoints : [configured.Endpoint];
        var bases = endpoints.Select(endpoint => OutboundRequestGuard.TryCreateConfiguredServiceUri(endpoint, out var uri, out _)
            ? uri! : throw new ArgumentException("Lyrics endpoint is unavailable.")).ToArray();
        var configuration = solver == null ? null : await solver.CaptureConfigurationAsync(token);
        var solving = bases.Any(CanSolve) && !string.IsNullOrWhiteSpace(configuration?.Options.Url);
        var ready = !solving || solver!.IsReady("lyricsplus.binimum.org", configuration!);
        var id = LyricsConfigurationId.From("lyricsplus:1:" + configured.Binding + ":" + string.Join("\n", bases.Select(uri => uri.AbsoluteUri)) +
            ":" + configuration?.ConfigurationId.Value, configured.Revision + (configuration?.ConfigurationId.Revision ?? 0));
        return new(bases, configuration, id, ready);
    }
    Task<ProviderOutcome<ProviderLyricsResult>> IInternalLyricsCapability.FetchAsync(ProviderExecutionContext context,
        ProviderLyricsRequest request, LyricsExecution execution) => FetchCoreAsync(context, request, execution.Completion, (SourceSnapshot)execution.Source);

    public async Task<ProviderOutcome<ProviderLyricsResult>> FetchLyricsAsync(ProviderExecutionContext context, ProviderLyricsRequest request)
    {
        try { return await FetchCoreAsync(context, request, LyricsCompletionMode.RequestBound, await CaptureAsync(context.CancellationToken)); }
        catch (OperationCanceledException) { return Failure(ProviderErrorKind.Canceled); }
        catch (ArgumentException) { return Failure(ProviderErrorKind.AccountNeedsConfiguration); }
        catch { return Failure(ProviderErrorKind.TransientFailure); }
    }
    private async Task<ProviderOutcome<ProviderLyricsResult>> FetchCoreAsync(ProviderExecutionContext context,
        ProviderLyricsRequest request, LyricsCompletionMode completion, SourceSnapshot snapshot)
    {
        if (context.ProviderId != ProviderId || !context.Policy.AllowsProvider(ProviderId) ||
            request.ProviderTrackId.ProviderId != ProviderId || request.ProviderTrackId.ResourceKind != ProviderResourceKind.Track)
            return Failure(ProviderErrorKind.Forbidden);
        if (context.CancellationToken.IsCancellationRequested) return Failure(ProviderErrorKind.Canceled);
        if (context.IsExpired(DateTimeOffset.UtcNow)) return Failure(ProviderErrorKind.CapabilityUnavailable);
        if (request.ArtistNames.Count == 0 &&
            (!string.IsNullOrWhiteSpace(request.TrackTitle) || !string.IsNullOrWhiteSpace(request.Isrc)))
            return ProviderOutcome<ProviderLyricsResult>.Failure(ProviderError.LyricsArtistRequired());
        if (string.IsNullOrWhiteSpace(request.TrackTitle) || request.ArtistNames.Count == 0)
            return Unavailable();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(context.Remaining(DateTimeOffset.UtcNow));
        var token = deadline.Token;
        try
        {
            var bases = snapshot.Endpoints;
            var key = CacheKey(bases, request);
            try
            {
                var cached = cache == null || request.Refresh ? null : await LyricsAwait.CompleteAsync(cache.GetAsync<ProviderLyricsResult>(key), completion, token);
                token.ThrowIfCancellationRequested();
                if (cached?.Content != null) return Project(cached, request);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { }

            if (completion == LyricsCompletionMode.CacheOnly)
                return Unavailable();

            ProviderOutcome<ProviderLyricsResult>? lastFailure = null;
            foreach (var baseUri in bases)
            {
                token.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                var solveTimeout = CanSolve(baseUri) && !string.IsNullOrWhiteSpace(snapshot.Solver?.Options.Url)
                    ? TimeSpan.FromSeconds(snapshot.Solver!.Options.TimeoutSeconds) : (TimeSpan?)null;
                // A slow mirror gives way to the next one; the last has none to give way to and gets longer.
                attempt.CancelAfter((solveTimeout ?? TimeSpan.Zero) + TimeSpan.FromSeconds(ReferenceEquals(baseUri, bases[^1]) ? 6 : 3));
                ProviderOutcome<ProviderLyricsResult> result;
                try
                {
                    result = Unavailable();
                    foreach (var query in LyricsCandidateMatcher.Queries(request))
                    {
                        result = await ReadAsync(baseUri, query, request, snapshot.Solver, attempt.Token);
                        if (!result.IsSuccess || result.RequireValue().Availability != ProviderLyricsAvailabilityState.Unavailable) break;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { result = Failure(ProviderErrorKind.TransientFailure); }
                if (!result.IsSuccess) { lastFailure = result; continue; }
                if (result.RequireValue().Content == null) continue;
                token.ThrowIfCancellationRequested();
                try { if (cache != null) await LyricsAwait.CompleteAsync(cache.SetAsync(key, result.RequireValue(), lyricsTtl?.Invoke() ?? TimeSpan.FromDays(7)), completion, token); }
                catch (Exception exception) when (exception is not OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                return Project(result.RequireValue(), request);
            }
            return lastFailure ?? Unavailable();
        }
        catch (OperationCanceledException) { return Failure(ProviderErrorKind.Canceled); }
        catch { return Failure(ProviderErrorKind.TransientFailure); }
    }

    private async Task<ProviderOutcome<ProviderLyricsResult>> ReadAsync(
        Uri baseUri, ProviderLyricsRequest request, ProviderLyricsRequest identity, ChallengeSolverConfiguration? configuration, CancellationToken token)
    {
        var query = $"title={Uri.EscapeDataString(request.TrackTitle!)}&artist={Uri.EscapeDataString(string.Join(", ", request.ArtistNames))}" +
            $"&album={Uri.EscapeDataString(request.AlbumTitle ?? "")}" +
            (request.DurationSeconds.HasValue ? $"&duration={request.DurationSeconds.Value.ToString(CultureInfo.InvariantCulture)}" : "");
        if (!string.IsNullOrWhiteSpace(request.Isrc)) query += "&isrc=" + Uri.EscapeDataString(request.Isrc);
        var endpoint = new Uri(baseUri, "v2/lyrics/get?" + query);
        using var outbound = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (configuration != null && CanSolve(baseUri)) outbound.Options.Set(CloudflareChallengeSolver.ExpectedConfiguration, configuration);
        outbound.Headers.Accept.ParseAdd("application/json");
        outbound.Headers.UserAgent.ParseAdd(AppIdentity.UserAgent);
        try
        {
            using var response = await http.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.RequestMessage?.RequestUri is { } actual && actual != endpoint)
                return Failure(ProviderErrorKind.PermanentFailure);
            if (response.StatusCode == HttpStatusCode.NotFound) return Unavailable();
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return ProviderOutcome<ProviderLyricsResult>.Failure(new(ProviderErrorKind.RateLimited,
                    TimeSpan.FromSeconds(Math.Clamp(response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 30, 0, 300))));
            if (!response.IsSuccessStatusCode || response.Headers.Location != null)
                return Failure((int)response.StatusCode >= 500 ? ProviderErrorKind.TransientFailure : ProviderErrorKind.PermanentFailure);
            if (response.Content.Headers.ContentLength > MaximumBytes) return ContractFailure();
            await response.Content.LoadIntoBufferAsync(MaximumBytes, token);
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            if (bytes.Length > MaximumBytes) return ContractFailure();
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            return Parse(document.RootElement, identity);
        }
        catch (CloudflareChallengeException) { return ProviderOutcome<ProviderLyricsResult>.Failure(ProviderError.BlockedByChallenge()); }
        catch (JsonException) { return ContractFailure(); }
        catch (HttpRequestException) { return Failure(ProviderErrorKind.TransientFailure); }
        catch (IOException) { return Failure(ProviderErrorKind.TransientFailure); }
    }

    private static ProviderOutcome<ProviderLyricsResult> Parse(JsonElement root, ProviderLyricsRequest request)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || !root.TryGetProperty("lyrics", out var lines) || lines.ValueKind != JsonValueKind.Array)
            return ContractFailure();
        var typeName = type.GetString();
        var timed = typeName is "Word" or "Line" or "syllable";
        if (!timed && typeName != "None") return ContractFailure();
        if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            if (!string.IsNullOrWhiteSpace(request.Isrc) && metadata.TryGetProperty("isrc", out var isrc) &&
                isrc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(isrc.GetString()) &&
                !string.Equals(request.Isrc.Trim(), isrc.GetString()!.Trim(), StringComparison.OrdinalIgnoreCase)) return Unavailable();
            string? Text(string key) => metadata.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if ((Text("title") != null || Text("artist") != null || Text("album") != null) &&
                !LyricsCandidateMatcher.Matches(request.TrackTitle, request.ArtistNames.Take(1).ToArray(), request.AlbumTitle, Text("title") ?? request.TrackTitle,
                    Text("artist") ?? string.Join(", ", request.ArtistNames), Text("album"))) return Unavailable();
        }
        var format = timed && request.PreferredFormat != ProviderLyricsFormat.PlainText
            ? ProviderLyricsFormat.LineTimed : ProviderLyricsFormat.PlainText;
        var performers = new Dictionary<string, (string Voice, string? Singer)>(StringComparer.Ordinal);
        var performerCount = 0;
        if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("agents", out var people) && people.ValueKind == JsonValueKind.Object)
        {
            foreach (var person in people.EnumerateObject())
            {
                if (person.Value.ValueKind != JsonValueKind.Object) continue;
                var voice = "v" + (++performerCount).ToString(CultureInfo.InvariantCulture);
                var name = person.Value.TryGetProperty("name", out var display) && display.ValueKind == JsonValueKind.String
                    ? display.GetString() : null;
                var singer = string.IsNullOrWhiteSpace(name) ? null : name;
                performers[person.Name] = (voice, singer);
                if (person.Value.TryGetProperty("alias", out var alias) && alias.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(alias.GetString())) performers[alias.GetString()!] = (voice, singer);
            }
        }
        var output = new List<string>();
        var timedLines = timed ? new List<ProviderLyricsTimedLine>() : null;
        var hasSegments = false;
        var invalidSegments = false;
        var hasWords = false;
        foreach (var line in lines.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object || !line.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
                return ContractFailure();
            long ms = 0;
            if (timed && (!line.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.Number ||
                !time.TryGetInt64(out ms) || ms is < 0 or > 86_400_000)) return ContractFailure();
            var words = text.GetString()!;
            hasWords |= !string.IsNullOrWhiteSpace(words);
            if (words.Contains('\r') || words.Contains('\n')) return ContractFailure();
            TimeSpan? duration = null;
            if (timed && line.TryGetProperty("duration", out var durationValue))
            {
                if (!TryReadMilliseconds(durationValue, out var durationMs) ||
                    durationMs < 0 || durationMs > 86_400_000 - ms)
                    invalidSegments = true;
                else duration = TimeSpan.FromMilliseconds(durationMs);
            }

            IReadOnlyList<ProviderLyricsTimedSegment>? segments = null;
            if (timed && line.TryGetProperty("syllabus", out var syllabus))
            {
                if (syllabus.ValueKind != JsonValueKind.Array ||
                    !TryReadSegments(syllabus, out var parsedSegments))
                {
                    invalidSegments = true;
                }
                else
                {
                    segments = parsedSegments;
                    hasSegments |= parsedSegments.Count != 0;
                }
            }

            (string? Voice, string? Singer) performer = (null, null);
            if (line.TryGetProperty("element", out var element) && element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty("singer", out var reference) && reference.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(reference.GetString()))
            {
                var id = reference.GetString()!;
                if (!performers.TryGetValue(id, out var known))
                {
                    known = ("v" + (++performerCount).ToString(CultureInfo.InvariantCulture), null);
                    performers[id] = known;
                }
                performer = known;
            }
            if (timed)
                timedLines!.Add(new(
                    words,
                    TimeSpan.FromMilliseconds(ms),
                    duration,
                    segments, voice: performer.Voice, singer: performer.Singer));
            output.Add(format == ProviderLyricsFormat.LineTimed
                ? FormattableString.Invariant($"[{ms / 60_000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]{words}") : words);
        }
        if (!hasWords) return Unavailable();
        var content = string.Join('\n', output);
        IReadOnlyList<ProviderLyricsTimedLine>? retainedTiming =
            timed && (hasSegments || timedLines!.Any(line => line.Voice != null)) && !invalidSegments ? timedLines : null;
        return Available(format, content, retainedTiming);
    }

    private static ProviderOutcome<ProviderLyricsResult> Available(
        ProviderLyricsFormat format, string content, IReadOnlyList<ProviderLyricsTimedLine>? timedLines)
    {
        try
        {
            return ProviderOutcome<ProviderLyricsResult>.Success(new(
                ProviderLyricsAvailabilityState.Available, "lyricsplus", format, content,
                Revision(content, timedLines?.Any(line => line.Segments is { Count: > 0 }) == true ? timedLines : null), timedLines));
        }
        catch (ArgumentException)
        {
            return timedLines == null ? ContractFailure() : Available(format, content, null);
        }
    }

    private static bool TryReadSegments(
        JsonElement syllabus,
        out IReadOnlyList<ProviderLyricsTimedSegment> segments)
    {
        if (syllabus.GetArrayLength() > LyricsTimingLimits.MaximumElements)
        {
            segments = [];
            return false;
        }
        var parsed = new List<ProviderLyricsTimedSegment>();
        foreach (var segment in syllabus.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object ||
                !segment.TryGetProperty("time", out var time) ||
                !TryReadMilliseconds(time, out var milliseconds) ||
                milliseconds < 0 || milliseconds > 86_400_000 ||
                !segment.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String)
            {
                segments = [];
                return false;
            }

            var value = text.GetString()!;
            if (value.Contains('\r') || value.Contains('\n'))
            {
                segments = [];
                return false;
            }

            TimeSpan? duration = null;
            if (segment.TryGetProperty("duration", out var durationValue))
            {
                if (!TryReadMilliseconds(durationValue, out var durationMs) ||
                    durationMs < 0 || durationMs > 86_400_000 - milliseconds)
                {
                    segments = [];
                    return false;
                }
                duration = TimeSpan.FromMilliseconds(durationMs);
            }

            bool? isBackground = null;
            if (segment.TryGetProperty("isBackground", out var background))
            {
                if (background.ValueKind != JsonValueKind.True && background.ValueKind != JsonValueKind.False)
                {
                    segments = [];
                    return false;
                }
                isBackground = background.GetBoolean();
            }

            bool? synthetic = null;
            if (segment.TryGetProperty("synthetic", out var interpolated))
            {
                if (interpolated.ValueKind != JsonValueKind.True && interpolated.ValueKind != JsonValueKind.False)
                {
                    segments = [];
                    return false;
                }
                synthetic = interpolated.GetBoolean();
            }

            parsed.Add(new(
                value,
                TimeSpan.FromMilliseconds(milliseconds),
                duration,
                isBackground,
                synthetic));
        }

        segments = parsed;
        return true;
    }

    private static bool TryReadMilliseconds(JsonElement value, out long milliseconds)
    {
        milliseconds = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out milliseconds);
    }

    private static string Revision(
        string content,
        IReadOnlyList<ProviderLyricsTimedLine>? timedLines)
    {
        var input = timedLines == null
            ? content
            : JsonSerializer.Serialize(new { Content = content, TimedLines = LyricsTimingRevision.Lines(timedLines) });
        return "sha256:" + Hash(input);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static ProviderOutcome<ProviderLyricsResult> Project(
        ProviderLyricsResult result,
        ProviderLyricsRequest request)
    {
        if (request.AvailabilityOnly && result.Availability == ProviderLyricsAvailabilityState.Available)
            return ProviderOutcome<ProviderLyricsResult>.Success(new(
                ProviderLyricsAvailabilityState.Available,
                result.Source,
                revision: result.Revision));
        if (request.PreferredFormat == ProviderLyricsFormat.PlainText && result.TimedLines != null)
            return ProviderOutcome<ProviderLyricsResult>.Success(new(
                result.Availability,
                result.Source,
                result.Format,
                result.Content,
                result.Revision));
        return ProviderOutcome<ProviderLyricsResult>.Success(result);
    }
    private static ProviderOutcome<ProviderLyricsResult> Unavailable() =>
        ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Unavailable, "lyricsplus"));
    private static ProviderOutcome<ProviderLyricsResult> Failure(ProviderErrorKind kind) => ProviderOutcome<ProviderLyricsResult>.Failure(new(kind));
    private static ProviderOutcome<ProviderLyricsResult> ContractFailure() => ProviderOutcome<ProviderLyricsResult>.Failure(ProviderError.CompatibilityContractChanged());
}
