using allstarr.Core.Caching;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Models.Settings;
using allstarr.Core.Settings;
using Microsoft.Extensions.Options;
using allstarr.Services.Common;

namespace allstarr.Services.MusicBrainz;

public sealed record MusicBrainzRecordingMatch(
    MusicBrainzRecording Recording,
    double Confidence,
    string SourceRevision);

public sealed class MusicBrainzLookupException(
    string code,
    string message,
    bool retryable,
    TimeSpan? retryAfter = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    /// <summary>The service that did not answer, named as people know it.</summary>
    public string ServiceName { get; init; } = "MusicBrainz";
}

/// <summary>
/// Bounded MusicBrainz-compatible catalog client. Public reads never use stored credentials.
/// </summary>
public interface IMusicBrainzCatalogClient
{
    string ConfiguredSourceId { get; }
    string ConfiguredSourceRevision { get; }
    Task<MusicBrainzRecording?> LookupByIsrcAsync(string isrc, CancellationToken cancellationToken = default);
    Task<MusicBrainzRecording?> LookupByMbidAsync(string mbid, CancellationToken cancellationToken = default);
    Task<MusicBrainzArtist?> LookupArtistByMbidAsync(string mbid, CancellationToken cancellationToken = default);
    Task<MusicBrainzReleaseGroup?> LookupReleaseGroupByMbidAsync(string mbid, CancellationToken cancellationToken = default);
    Task<MusicBrainzRelease?> LookupReleaseByMbidAsync(string mbid, CancellationToken cancellationToken = default);

    /// <summary>A recording's relationships to other recordings (samples) and to the works it performs (covers).</summary>
    Task<MusicBrainzRelations?> LookupRecordingRelationsAsync(string mbid, CancellationToken cancellationToken = default) =>
        Task.FromResult<MusicBrainzRelations?>(null);

    /// <summary>A work's recordings, each marked when it is a cover.</summary>
    Task<MusicBrainzRelations?> LookupWorkRecordingsAsync(string mbid, CancellationToken cancellationToken = default) =>
        Task.FromResult<MusicBrainzRelations?>(null);

    /// <summary>
    /// The web addresses listed for an artist, such as its page on each streaming service, without those marked as ended; none
    /// for an unknown artist. Null when MusicBrainz isn't used in the background.
    /// </summary>
    Task<MusicBrainzArtistAddresses?> LookupArtistAddressesAsync(string mbid, CancellationToken cancellationToken = default) =>
        Task.FromResult<MusicBrainzArtistAddresses?>(null);

    /// <summary>
    /// The ids of the artists each of these addresses is listed for; an address nobody listed is absent. Null when
    /// MusicBrainz isn't used in the background.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> LookupAddressArtistsAsync(IReadOnlyCollection<string> addresses,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>?>(null);

    /// <summary>The recordings a search by title and artist finds, each with the releases it is on.</summary>
    Task<IReadOnlyList<MusicBrainzRecording>> SearchRecordingsAsync(string title, string artist, int limit = 10,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MusicBrainzRecording>>([]);

    /// <summary>One page of a release-group search (Lucene syntax), or null when the source is switched off.</summary>
    Task<MusicBrainzReleaseGroupSearchResponse?> SearchReleaseGroupsAsync(string query, int offset = 0,
        CancellationToken cancellationToken = default) => Task.FromResult<MusicBrainzReleaseGroupSearchResponse?>(null);

    /// <summary>One page of a release search (Lucene syntax), or null when the source is switched off.</summary>
    Task<MusicBrainzReleaseSearchResponse?> SearchReleasesAsync(string query, int offset = 0,
        CancellationToken cancellationToken = default) => Task.FromResult<MusicBrainzReleaseSearchResponse?>(null);

    /// <summary>Record labels found by name, or null when the source is switched off.</summary>
    Task<IReadOnlyList<MusicBrainzLabel>?> SearchLabelsAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MusicBrainzLabel>?>(null);
}

public sealed class MusicBrainzService : IMusicBrainzCatalogClient
{
    public const string HttpClientName = "MusicBrainz";
    public const string SourceRevision = "musicbrainz:ws2";
    public const int MaximumResponseBytes = 1024 * 1024;
    public static readonly string UserAgent = AppIdentity.UserAgent;
    /// <summary>MusicBrainz answered "busy" (503) or "too many requests" (429): it is shared and rate limited.</summary>
    public const string BusyCode = "catalog_source_busy";
    /// <summary>MusicBrainz failed with another server error or could not be reached.</summary>
    public const string UnreachableCode = "catalog_source_temporarily_unavailable";

    private static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromHours(6);
    // After a busy answer without Retry-After, the next request waits this long instead of the usual second.
    private static readonly TimeSpan DefaultBusyPause = TimeSpan.FromSeconds(2);
    // A wait up to this long is taken in place; a longer one answers "busy" at once without asking MusicBrainz, so
    // background work comes back later and a listener is not held up.
    private static readonly TimeSpan MaximumInlineWait = TimeSpan.FromSeconds(5);
    // How long the second server is left alone after it refused a program (a bot check included) or didn't answer in time.
    internal static readonly TimeSpan RefusedRest = TimeSpan.FromHours(1);
    internal static readonly TimeSpan TimeoutRest = TimeSpan.FromMinutes(5);
    // MusicBrainz can be overloaded for hours, and nearly every request then gets a busy answer.
    private static readonly TimeSpan BusyNoteInterval = TimeSpan.FromMinutes(10);
    private readonly HttpClient _httpClient;
    private readonly MusicBrainzSettings _settings;
    private readonly CacheSettings _cacheSettings;
    private readonly IApplicationCache _cache;
    private readonly ApplicationCacheRequestCoalescer _coalescer;
    private readonly ILogger<MusicBrainzService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IEffectiveProviderPolicyResolver? _providerPolicies;
    private readonly string _sourceId;
    private readonly string _sourceRevision;
    private readonly string _userAgent;
    private readonly Server[] _servers;

    /// <summary>
    /// One server of the catalog. Each has its own pace and its own pauses: they count requests separately, so a busy
    /// one doesn't hold back the other.
    /// </summary>
    private sealed class Server(string baseUrl, string name, TimeSpan interval, bool second)
    {
        public string BaseUrl { get; } = baseUrl;
        public string Name { get; } = name;
        public TimeSpan Interval { get; } = interval;
        public bool Second { get; } = second;
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public object Gate { get; } = new();
        public int Waiting;
        public DateTimeOffset LastRequestAt = DateTimeOffset.MinValue;
        public DateTimeOffset BusyUntil = DateTimeOffset.MinValue;
        public DateTimeOffset BusyNotedAt = DateTimeOffset.MinValue;
        public int BusyAnswers;

        /// <summary>About how long a request made now would wait here.</summary>
        public TimeSpan Wait(DateTimeOffset now)
        {
            lock (Gate)
            {
                var next = LastRequestAt == DateTimeOffset.MinValue ? now : LastRequestAt + Interval;
                if (BusyUntil > next) next = BusyUntil;
                return (next > now ? next - now : TimeSpan.Zero) + Volatile.Read(ref Waiting) * Interval;
            }
        }
    }

    public MusicBrainzService(
        IHttpClientFactory httpClientFactory,
        IOptions<MusicBrainzSettings> settings,
        IOptions<CacheSettings> cacheSettings,
        IApplicationCache cache,
        ApplicationCacheRequestCoalescer coalescer,
        ILogger<MusicBrainzService> logger,
        TimeProvider? timeProvider = null,
        IEffectiveProviderPolicyResolver? providerPolicies = null)
    {
        _settings = settings.Value;
        _sourceId = NormalizeSourceId(_settings.SourceId);
        _sourceRevision = $"{_sourceId}:ws2";
        _userAgent = ResolveUserAgent(_settings.AuthorizedUserAgentOverride);
        _httpClient = httpClientFactory.CreateClient(HttpClientName);
        _httpClient.DefaultRequestHeaders.Authorization = null;
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(_userAgent);
        if (_httpClient.DefaultRequestHeaders.Accept.Count == 0)
            _httpClient.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
        _cacheSettings = cacheSettings.Value;
        _cache = cache;
        _coalescer = coalescer;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _providerPolicies = providerPolicies;
        var first = new Server(_settings.BaseUrl, SourceName, TimeSpan.FromMilliseconds(
            Math.Clamp(_settings.RateLimitMs, MinimumIntervalMs(_settings.BaseUrl), 60_000)), second: false);
        // Somebody else's server is never asked more than once a second, whatever the first one allows.
        _servers = Uri.TryCreate(_settings.SecondBaseUrl?.Trim(), UriKind.Absolute, out var other) &&
            !SameServer(other, _settings.BaseUrl) && (_settings.SecondBaseUrl != MusicBrainzSettings.DefaultSecondBaseUrl ||
                Uri.TryCreate(_settings.BaseUrl, UriKind.Absolute, out var own) && IsOfficialHost(own.Host))
            ? [first, new Server(_settings.SecondBaseUrl!.Trim(), $"The second MusicBrainz server ({other.Host})",
                TimeSpan.FromMilliseconds(Math.Clamp(_settings.RateLimitMs, 1000, 60_000)), second: true)]
            : [first];
    }

    // The same server twice would be asked twice as often as it allows.
    private static bool SameServer(Uri other, string baseUrl) => Uri.TryCreate(baseUrl, UriKind.Absolute, out var first) &&
        (string.Equals(first.Host, other.Host, StringComparison.OrdinalIgnoreCase) && first.Port == other.Port ||
            IsOfficialHost(first.Host) && IsOfficialHost(other.Host));

    public string ConfiguredSourceId => _sourceId;

    public string ConfiguredSourceRevision => _sourceRevision;

    public string ConfiguredUserAgent => _userAgent;

    // The name people see in activity and logs; a mirror keeps its own id so it can be told apart.
    private string SourceName => _sourceId == "musicbrainz" ? "MusicBrainz" : $"The MusicBrainz source '{_sourceId}'";

    private static string ResolveUserAgent(string? authorizedOverride)
    {
        if (string.IsNullOrWhiteSpace(authorizedOverride)) return UserAgent;

        var candidate = authorizedOverride.Trim();
        if (candidate.Length > 256 || candidate.Contains('\r') || candidate.Contains('\n'))
            throw new InvalidOperationException("The authorized catalog User-Agent override is invalid.");
        return candidate;
    }

    public async Task<MusicBrainzRecording?> LookupByIsrcAsync(
        string isrc,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeIsrc(isrc) ??
            throw new ArgumentException("ISRC must contain a valid 12-character recording code.", nameof(isrc));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        // Answers kept under the earlier key are all "unknown", from the read MusicBrainz refused.
        var key = CacheKeyBuilder.BuildMusicBrainzIsrcKey(normalized, _sourceId) + ":exact-unique:2";
        return await GetCachedAsync(key, token => LookupIsrcUncachedAsync(normalized, token), cancellationToken);
    }

    public async Task<IReadOnlyList<MusicBrainzRecording>> SearchRecordingsAsync(
        string title,
        string artist,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        var normalizedTitle = NormalizeRequiredText(title, nameof(title));
        var normalizedArtist = NormalizeRequiredText(artist, nameof(artist));
        if (limit is < 1 or > 25)
            throw new ArgumentOutOfRangeException(nameof(limit), "MusicBrainz search limit must be between 1 and 25.");
        if (!await SourceAvailableAsync(false, cancellationToken)) return [];
        var key = CacheKeyBuilder.BuildMusicBrainzSearchKey(
            normalizedTitle,
            normalizedArtist,
            limit,
            _sourceId);
        return await GetCachedListAsync(key,
            token => SearchUncachedAsync(normalizedTitle, normalizedArtist, limit, token), cancellationToken);
    }

    public const int SearchPageSize = 100;

    public async Task<MusicBrainzReleaseGroupSearchResponse?> SearchReleaseGroupsAsync(string query, int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeQuery(query, offset);
        if (!await SourceAvailableAsync(true, cancellationToken)) return null;
        // A page that finds nothing is an answer too, so it is cached like one rather than asked again.
        return await GetCachedAsync(SearchKey("release-group-search", normalized, offset),
            async token => await GetJsonAsync<MusicBrainzReleaseGroupSearchResponse>(
                $"release-group?query={Uri.EscapeDataString(normalized)}&fmt=json&limit={SearchPageSize}&offset={offset}", token)
                ?? new MusicBrainzReleaseGroupSearchResponse(), cancellationToken);
    }

    public async Task<MusicBrainzReleaseSearchResponse?> SearchReleasesAsync(string query, int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeQuery(query, offset);
        if (!await SourceAvailableAsync(true, cancellationToken)) return null;
        return await GetCachedAsync(SearchKey("release-search", normalized, offset),
            async token => await GetJsonAsync<MusicBrainzReleaseSearchResponse>(
                $"release?query={Uri.EscapeDataString(normalized)}&fmt=json&limit={SearchPageSize}&offset={offset}", token)
                ?? new MusicBrainzReleaseSearchResponse(), cancellationToken);
    }

    public async Task<IReadOnlyList<MusicBrainzLabel>?> SearchLabelsAsync(string name, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeRequiredText(name, nameof(name));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var query = $"label:\"{EscapeLucene(normalized)}\"";
        var result = await GetCachedAsync(SearchKey("label-search", query, 0),
            async token => await GetJsonAsync<MusicBrainzLabelSearchResponse>(
                $"label?query={Uri.EscapeDataString(query)}&fmt=json&limit=10", token) ?? new MusicBrainzLabelSearchResponse(),
            cancellationToken);
        return result?.Labels ?? [];
    }

    private static string NormalizeQuery(string query, int offset)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 4000 || query.Any(char.IsControl))
            throw new ArgumentException("A MusicBrainz search query is required.", nameof(query));
        if (offset is < 0 or > 10_000) throw new ArgumentOutOfRangeException(nameof(offset));
        return query.Trim();
    }

    private string SearchKey(string kind, string query, int offset) => CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, kind,
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(query + "|" + offset))));

    public async Task<MusicBrainzRecording?> LookupByMbidAsync(
        string mbid,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz recording ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzMbidKey(normalized, _sourceId);
        return await GetCachedAsync(key, token => LookupMbidUncachedAsync(normalized, token), cancellationToken);
    }

    public async Task<MusicBrainzArtist?> LookupArtistByMbidAsync(
        string mbid,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz artist ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "artist", normalized);
        return await GetCachedAsync(
            key,
            token => GetJsonAsync<MusicBrainzArtist>(
                $"artist/{normalized}?fmt=json&inc=aliases+genres+tags",
                token),
            cancellationToken);
    }

    public async Task<MusicBrainzReleaseGroup?> LookupReleaseGroupByMbidAsync(
        string mbid,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz release-group ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "release-group", normalized);
        return await GetCachedAsync(
            key,
            token => GetJsonAsync<MusicBrainzReleaseGroup>(
                $"release-group/{normalized}?fmt=json&inc=artist-credits+aliases",
                token),
            cancellationToken);
    }

    public async Task<MusicBrainzRelease?> LookupReleaseByMbidAsync(
        string mbid,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz release ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "release", normalized);
        return await GetCachedAsync(
            key,
            token => GetJsonAsync<MusicBrainzRelease>(
                $"release/{normalized}?fmt=json&inc=artist-credits+release-groups+recordings+media+labels",
                token),
            cancellationToken);
    }

    // A credits view waits on these while a listener looks at a song, so a slow answer is given up on instead of held.
    private static readonly TimeSpan RelationsTimeout = TimeSpan.FromSeconds(6);

    public async Task<MusicBrainzRelations?> LookupRecordingRelationsAsync(string mbid, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz recording ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "recording-relations", normalized);
        return await GetCachedAsync(key, token => GetJsonAsync<MusicBrainzRelations>(
            $"recording/{normalized}?fmt=json&inc=artists+recording-rels+work-rels", token, RelationsTimeout), cancellationToken);
    }

    public async Task<MusicBrainzRelations?> LookupWorkRecordingsAsync(string mbid, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz work ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(false, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "work-recordings", normalized);
        return await GetCachedAsync(key, token => GetJsonAsync<MusicBrainzRelations>(
            $"work/{normalized}?fmt=json&inc=recording-rels", token, RelationsTimeout), cancellationToken);
    }

    public async Task<MusicBrainzArtistAddresses?> LookupArtistAddressesAsync(string mbid, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeMbid(mbid) ??
            throw new ArgumentException("MusicBrainz artist ID must be a non-empty UUID.", nameof(mbid));
        if (!await SourceAvailableAsync(true, cancellationToken)) return null;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "artist-addresses", normalized);
        var artist = await GetCachedAsync(key, token => GetJsonAsync<MusicBrainzUrlRelations>(
            $"artist/{normalized}?fmt=json&inc=url-rels", token, RelationsTimeout), cancellationToken);
        return new(NormalizeMbid(artist?.Id) ?? normalized, (artist?.Relations ?? [])
            .Where(relation => !relation.Ended).Select(relation => relation.Url?.Resource).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray());
    }

    /// <summary>How many addresses one request asks about; MusicBrainz takes up to a hundred.</summary>
    public const int AddressesPerLookup = 60;

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> LookupAddressArtistsAsync(IReadOnlyCollection<string> addresses,
        CancellationToken cancellationToken = default)
    {
        if (!await SourceAvailableAsync(true, cancellationToken)) return null;
        var found = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var asked = addresses.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(AddressesPerLookup).ToArray();
        if (asked.Length == 0) return found;
        var key = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "address-artists",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', asked)))));
        var answer = await GetCachedAsync(key, token => GetJsonAsync<MusicBrainzUrls>(
            $"url?fmt=json&inc=artist-rels&{string.Join('&', asked.Select(address => "resource=" + Uri.EscapeDataString(address)))}",
            token, RelationsTimeout), cancellationToken);
        // Several addresses are answered as a list, and a single one as itself.
        foreach (var url in answer?.Urls ?? (answer?.Resource == null ? [] : [new() { Resource = answer.Resource, Relations = answer.Relations }]))
            if (url.Resource is { } resource)
                found[resource] = (url.Relations ?? []).Where(relation => !relation.Ended)
                    .Select(relation => NormalizeMbid(relation.Artist?.Id)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return found;
    }

    public async Task<IReadOnlyList<string>> LookupPlatformLinksAsync(string? isrc, string? title, string? artist,
        CancellationToken cancellationToken = default)
    {
        if (!await SourceAvailableAsync(true, cancellationToken)) return [];
        var requestTimeout = TimeSpan.FromSeconds(6);
        MusicBrainzRecording? recording = null;
        if (NormalizeIsrc(isrc) is { } normalizedIsrc)
        {
            var key = CacheKeyBuilder.BuildMusicBrainzIsrcKey(normalizedIsrc, _sourceId) + ":exact-unique:2";
            recording = await GetCachedAsync(key,
                token => LookupIsrcUncachedAsync(normalizedIsrc, token, requestTimeout), cancellationToken);
        }
        if (recording == null && !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist))
        {
            var normalizedTitle = NormalizeRequiredText(title, nameof(title));
            var normalizedArtist = NormalizeRequiredText(artist, nameof(artist));
            var key = CacheKeyBuilder.BuildMusicBrainzSearchKey(normalizedTitle, normalizedArtist, 5, _sourceId);
            var candidates = await GetCachedListAsync(key,
                token => SearchUncachedAsync(normalizedTitle, normalizedArtist, 5, token, requestTimeout), cancellationToken);
            recording = SelectCandidate(candidates.Where(item => item.Score >= 90).ToArray(),
                normalizedTitle, normalizedArtist, null)?.Recording;
        }
        if (NormalizeMbid(recording?.Id) is not { } mbid) return [];
        var relationsKey = CacheKeyBuilder.BuildMusicBrainzResourceKey(_sourceId, "recording-links", mbid);
        var result = await GetCachedAsync(relationsKey,
            token => GetJsonAsync<MusicBrainzRecordingLinks>($"recording/{mbid}?fmt=json&inc=url-rels+isrcs", token, requestTimeout),
            cancellationToken);
        return result?.Relations?.Select(item => item.Url?.Resource).OfType<string>().Take(64).ToArray() ?? [];
    }

    public async Task<MusicBrainzRecordingMatch?> ResolveRecordingAsync(
        string? recordingMbid,
        string? isrc,
        string? title,
        string? artist,
        long? durationMilliseconds = null,
        CancellationToken cancellationToken = default)
    {
        if (durationMilliseconds is <= 0 or > 24 * 60 * 60 * 1000L)
            throw new ArgumentOutOfRangeException(nameof(durationMilliseconds));

        if (!string.IsNullOrWhiteSpace(recordingMbid))
        {
            var recording = await LookupByMbidAsync(recordingMbid, cancellationToken);
            if (recording != null) return new(recording, 1, _sourceRevision);
        }

        if (!string.IsNullOrWhiteSpace(isrc))
        {
            var recording = await LookupByIsrcAsync(isrc, cancellationToken);
            if (recording != null) return new(recording, .98, _sourceRevision);
        }

        var normalizedTitle = NormalizeRequiredText(title, nameof(title));
        var normalizedArtist = NormalizeRequiredText(artist, nameof(artist));
        var candidates = await SearchRecordingsAsync(
            normalizedTitle, normalizedArtist, cancellationToken: cancellationToken);
        var selected = SelectCandidate(candidates, normalizedTitle, normalizedArtist, durationMilliseconds);
        if (selected == null) return null;
        var full = await LookupByMbidAsync(selected.Value.Recording.Id!, cancellationToken);
        return full == null ? null : new(full, selected.Value.Confidence, _sourceRevision);
    }

    private async Task<bool> SourceAvailableAsync(bool automatic, CancellationToken cancellationToken)
    {
        if (_providerPolicies == null) return true;
        var policy = await _providerPolicies.ResolveAsync(cancellationToken);
        return automatic ? policy.IsAutomatic("musicbrainz") : policy.IsEnabled("musicbrainz");
    }

    private async Task<MusicBrainzRecording?> LookupIsrcUncachedAsync(
        string isrc,
        CancellationToken cancellationToken,
        TimeSpan? requestTimeout = null)
    {
        // MusicBrainz refuses release groups, genres and tags on an ISRC read with a 400, which answered every ISRC as
        // unknown. The recording found here is read by its id when those are wanted.
        var response = await GetJsonAsync<MusicBrainzIsrcResponse>(
            $"isrc/{isrc}?fmt=json&inc=artists+releases+isrcs",
            cancellationToken, requestTimeout);
        var recordings = response?.Recordings;
        if (recordings is not { Count: > 0 }) return null;
        var exact = recordings.Where(recording => NormalizeMbid(recording.Id) != null &&
                recording.Isrcs?.Any(value => NormalizeIsrc(value) == isrc) == true)
            .DistinctBy(recording => NormalizeMbid(recording.Id)).Take(2).ToArray();
        return exact.Length == 1 ? exact[0] : null;
    }

    private async Task<IReadOnlyList<MusicBrainzRecording>?> SearchUncachedAsync(
        string title,
        string artist,
        int limit,
        CancellationToken cancellationToken,
        TimeSpan? requestTimeout = null)
    {
        var query = $"recording:\"{EscapeLucene(title)}\" AND artist:\"{EscapeLucene(artist)}\"";
        var response = await GetJsonAsync<MusicBrainzSearchResponse>(
            $"recording?query={Uri.EscapeDataString(query)}&fmt=json&limit={limit}",
            cancellationToken, requestTimeout);
        return response?.Recordings;
    }

    private Task<MusicBrainzRecording?> LookupMbidUncachedAsync(
        string mbid,
        CancellationToken cancellationToken) =>
        GetJsonAsync<MusicBrainzRecording>(
            $"recording/{mbid}?fmt=json&inc=artists+releases+release-groups+isrcs+genres+tags",
            cancellationToken);

    private async Task<T?> GetJsonAsync<T>(string relativeUrl, CancellationToken cancellationToken, TimeSpan? requestTimeout = null)
        where T : class
    {
        if (_servers.Length == 1) return await GetJsonAsync<T>(_servers[0], relativeUrl, cancellationToken, requestTimeout);
        // The one that is free sooner is asked, and the other one if that fails. What the first server says is what counts
        // when both do.
        var now = _timeProvider.GetUtcNow();
        MusicBrainzLookupException? failure = null;
        foreach (var server in _servers.OrderBy(item => item.Wait(now)).ThenBy(item => item.Second).ToArray())
        {
            try { return await GetJsonAsync<T>(server, relativeUrl, cancellationToken, requestTimeout); }
            catch (MusicBrainzLookupException exception) { if (failure == null || !server.Second) failure = exception; }
            catch (OperationCanceledException) when (server.Second && !cancellationToken.IsCancellationRequested)
            {
                Rest(server, TimeoutRest);
                throw;
            }
        }
        throw failure!;
    }

    private async Task<T?> GetJsonAsync<T>(Server server, string relativeUrl, CancellationToken cancellationToken,
        TimeSpan? requestTimeout) where T : class
    {
        await RateLimitAsync(server, cancellationToken);
        using var deadline = new CancellationTokenSource(requestTimeout ?? Timeout.InfiniteTimeSpan, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = linked.Token;
        try
        {
            var uri = BuildUri(server, relativeUrl);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            // MusicBrainz answers a lookup of a merged entity's old id with 301 to the id it was merged into. The
            // client follows no redirect by itself, so one hop is followed here, and only to the same source.
            if (IsRedirect(response.StatusCode) && SameSourceRedirect(server, uri, response.Headers.Location) is { } moved)
            {
                response.Dispose();
                await RateLimitAsync(server, cancellationToken);
                using var redirected = new HttpRequestMessage(HttpMethod.Get, moved);
                response = await _httpClient.SendAsync(
                    redirected, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            using var answer = response;
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Rest(server, RefusedRest);
                throw Lookup("catalog_source_access_denied", $"{server.Name} refused Allstarr's requests.", false);
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retryAfter = RetryAfter(response);
                PauseAfterBusy(server, retryAfter ?? DefaultBusyPause, (int)response.StatusCode);
                throw Busy(server, retryAfter);
            }
            if ((int)response.StatusCode is >= 500 and <= 599)
            {
                _logger.LogInformation("{Source} answered {StatusCode}; Allstarr will try again later ({Code}).",
                    server.Name, (int)response.StatusCode, UnreachableCode);
                Rest(server, TimeoutRest);
                throw Unreachable(server, RetryAfter(response));
            }
            // A page instead of data is a server asking for a browser: it doesn't want programs, so it is left alone.
            if (server.Second && (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is "text/html"))
            {
                _logger.LogInformation("{Source} doesn't answer programs ({StatusCode}); Allstarr leaves it alone for {Minutes} minutes.",
                    server.Name, (int)response.StatusCode, RefusedRest.TotalMinutes);
                Rest(server, RefusedRest);
                throw Lookup("catalog_source_access_denied", $"{server.Name} refused Allstarr's requests.", false);
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MusicBrainz read failed with {StatusCode}.", response.StatusCode);
                return null;
            }
            if (response.Content.Headers.ContentLength > MaximumResponseBytes)
                throw TooLarge(server);
            try
            {
                await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, cancellationToken);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            }
            catch (HttpRequestException exception)
            {
                throw TooLarge(server, exception);
            }
            catch (JsonException exception)
            {
                throw Lookup("catalog_source_response_invalid",
                    $"{server.Name} sent song details Allstarr could not read.", false, inner: exception);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MusicBrainzLookupException)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            _logger.LogInformation("{Source} could not be reached ({ErrorType}); Allstarr will try again later ({Code}).",
                server.Name, exception.GetType().Name, UnreachableCode);
            Rest(server, TimeoutRest);
            throw Unreachable(server, null, exception);
        }
    }

    private MusicBrainzLookupException Lookup(string code, string message, bool retryable, TimeSpan? retryAfter = null,
        Exception? inner = null) => new(code, message, retryable, retryAfter, inner) { ServiceName = SourceName };

    private MusicBrainzLookupException Busy(Server server, TimeSpan? retryAfter) =>
        Lookup(BusyCode, $"{server.Name} is busy; Allstarr will try again later.", true, retryAfter);

    private MusicBrainzLookupException Unreachable(Server server, TimeSpan? retryAfter, Exception? inner = null) =>
        Lookup(UnreachableCode, $"{server.Name} could not be reached; Allstarr will try again later.", true, retryAfter, inner);

    private MusicBrainzLookupException TooLarge(Server server, Exception? inner = null) =>
        Lookup("catalog_source_response_too_large", $"{server.Name} sent more data than Allstarr can safely read.", false,
            inner: inner);

    // Only the second server rests this way. Without the first there may be nobody else to ask, so that one is tried
    // again at its usual pace.
    private void Rest(Server server, TimeSpan rest)
    {
        if (!server.Second) return;
        var until = _timeProvider.GetUtcNow() + rest;
        lock (server.Gate) if (until > server.BusyUntil) server.BusyUntil = until;
    }

    // A busy answer holds back every request to that server, not just the one that got it: MusicBrainz counts
    // requests per address, so asking again at once only keeps it busy.
    private void PauseAfterBusy(Server server, TimeSpan pause, int statusCode)
    {
        var now = _timeProvider.GetUtcNow();
        var answers = 0;
        lock (server.Gate)
        {
            if (now + pause > server.BusyUntil) server.BusyUntil = now + pause;
            server.BusyAnswers++;
            if (now - server.BusyNotedAt >= BusyNoteInterval)
                (answers, server.BusyAnswers, server.BusyNotedAt) = (server.BusyAnswers, 0, now);
        }
        if (answers > 0)
            _logger.LogInformation("{Source} is busy; Allstarr will wait {PauseSeconds} seconds before asking again ({Code}, {StatusCode}). Busy answers since the last note: {Answers}; noted every {Minutes} minutes at most.",
                server.Name, Math.Ceiling(pause.TotalSeconds), BusyCode, statusCode, answers, BusyNoteInterval.TotalMinutes);
    }

    private async Task<T?> GetCachedAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> fetch,
        CancellationToken cancellationToken) where T : class
    {
        var cached = await _cache.GetAsync<MusicBrainzCacheEntry<T>>(key);
        if (cached is not null && cached.SourceRevision == _sourceRevision) return cached.Value;
        var negativeKey = CacheKeyBuilder.BuildMusicBrainzNegativeKey(key);
        if (await _cache.ExistsAsync(negativeKey)) return null;
        return await _coalescer.RunAsync(key, async () =>
        {
            cached = await _cache.GetAsync<MusicBrainzCacheEntry<T>>(key);
            if (cached is not null && cached.SourceRevision == _sourceRevision) return cached.Value;
            if (await _cache.ExistsAsync(negativeKey)) return null;
            var result = await fetch(cancellationToken);
            if (result == null)
                await _cache.SetStringAsync(negativeKey, _sourceRevision, NegativeCacheDuration);
            else
                await _cache.SetAsync(key, new MusicBrainzCacheEntry<T>(
                    result, _sourceRevision), _cacheSettings.GenreTTL);
            return result;
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<MusicBrainzRecording>> GetCachedListAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<MusicBrainzRecording>?>> fetch,
        CancellationToken cancellationToken)
    {
        var result = await GetCachedAsync<List<MusicBrainzRecording>>(
            key,
            async token => (await fetch(token))?.ToList() is { Count: > 0 } values ? values : null,
            cancellationToken);
        return result ?? [];
    }

    internal const int MinimumMirrorIntervalMs = 100;

    /// <summary>The shortest wait between requests to a service: a second for musicbrainz.org, less for a mirror.</summary>
    internal static int MinimumIntervalMs(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && !IsOfficialHost(uri.Host) ? MinimumMirrorIntervalMs : 1000;

    private static bool IsOfficialHost(string host) =>
        host.Equals("musicbrainz.org", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".musicbrainz.org", StringComparison.OrdinalIgnoreCase);

    private async Task RateLimitAsync(Server server, CancellationToken cancellationToken)
    {
        // One request at a time leaves for each server, at least its interval after the last one started, and never
        // before a busy pause ends. musicbrainz.org allows one request a second; a mirror can be asked faster.
        Interlocked.Increment(ref server.Waiting);
        try
        {
            await server.Turn.WaitAsync(cancellationToken);
            try { await TakeTurnAsync(server, cancellationToken); }
            finally { server.Turn.Release(); }
        }
        finally { Interlocked.Decrement(ref server.Waiting); }
    }

    private async Task TakeTurnAsync(Server server, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var delay = server.Interval - (now - server.LastRequestAt);
        TimeSpan busy;
        lock (server.Gate) busy = server.BusyUntil - now;
        if (busy > MaximumInlineWait) throw Busy(server, busy);
        if (busy > delay) delay = busy;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, _timeProvider, cancellationToken);
        lock (server.Gate) server.LastRequestAt = _timeProvider.GetUtcNow();
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    // The redirect's path and query, sent to the configured source itself: never another host, and never outside the
    // configured web service path.
    private static Uri? SameSourceRedirect(Server server, Uri requested, Uri? location)
    {
        if (location == null) return null;
        var target = location.IsAbsoluteUri ? location : new Uri(requested, location);
        var baseUri = BuildUri(server, string.Empty);
        if (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp ||
            !string.IsNullOrEmpty(target.UserInfo) ||
            !string.Equals(target.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            !target.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.Ordinal) ||
            target.AbsolutePath.Length == baseUri.AbsolutePath.Length)
            return null;
        return new UriBuilder(baseUri) { Path = target.AbsolutePath, Query = target.Query.TrimStart('?') }.Uri;
    }

    private static Uri BuildUri(Server server, string relativeUrl)
    {
        if (!Uri.TryCreate(server.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp ||
            !string.IsNullOrEmpty(baseUri.UserInfo))
            throw new InvalidOperationException("MusicBrainz base URL is invalid.");
        return new Uri(baseUri, relativeUrl);
    }

    private static (MusicBrainzRecording Recording, double Confidence)? SelectCandidate(
        IReadOnlyList<MusicBrainzRecording> candidates,
        string title,
        string artist,
        long? durationMilliseconds)
    {
        var normalizedTitle = CanonicalText(title);
        var normalizedArtist = CanonicalText(artist);
        var tolerance = durationMilliseconds.HasValue
            ? Math.Max(5_000L, durationMilliseconds.Value / 10)
            : 0;
        var ranked = candidates
            .Where(candidate => NormalizeMbid(candidate.Id) != null &&
                                candidate.Score is >= 80 &&
                                CanonicalText(candidate.Title) == normalizedTitle &&
                                CanonicalText(ArtistCredit(candidate)) == normalizedArtist &&
                                (!durationMilliseconds.HasValue || candidate.Length.HasValue &&
                                 Math.Abs((long)candidate.Length.Value - durationMilliseconds.Value) <= tolerance))
            .Select(candidate => new
            {
                Recording = candidate,
                Difference = durationMilliseconds.HasValue
                    ? Math.Abs((long)candidate.Length!.Value - durationMilliseconds.Value)
                    : 0L,
                Confidence = durationMilliseconds.HasValue
                    ? .9 + .1 * (1 - Math.Min(1, (double)Math.Abs(
                        (long)candidate.Length!.Value - durationMilliseconds.Value) / tolerance))
                    : .9
            })
            .OrderBy(candidate => candidate.Difference)
            .ThenByDescending(candidate => candidate.Recording.Score)
            .ThenBy(candidate => candidate.Recording.Id, StringComparer.Ordinal)
            .ToArray();
        if (ranked.Length == 0) return null;
        if (ranked.Length > 1 &&
            ranked[0].Difference == ranked[1].Difference &&
            ranked[0].Recording.Score == ranked[1].Recording.Score)
            return null;
        return (ranked[0].Recording, ranked[0].Confidence);
    }

    private static string ArtistCredit(MusicBrainzRecording recording) =>
        string.Concat(recording.ArtistCredit?.Select(credit =>
            (credit.Name ?? credit.Artist?.Name ?? string.Empty) + (credit.JoinPhrase ?? string.Empty)) ?? []);

    internal static string? NormalizeMbid(string? value) =>
        Guid.TryParseExact(value?.Trim(), "D", out var id) && id != Guid.Empty
            ? id.ToString("D")
            : null;

    internal static string? NormalizeIsrc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return normalized.Length == 12 &&
               normalized[..2].All(char.IsAsciiLetter) &&
               normalized[2..5].All(char.IsAsciiLetterOrDigit) &&
               normalized[5..].All(char.IsAsciiDigit)
            ? normalized
            : null;
    }

    internal static string EscapeLucene(string value)
    {
        const string special = "+-&|!(){}[]^\"~*?:\\/";
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (special.Contains(character, StringComparison.Ordinal)) builder.Append('\\');
            builder.Append(character);
        }
        return builder.ToString();
    }

    private static string NormalizeRequiredText(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("MusicBrainz title and artist are required.", parameter);
        var normalized = string.Join(' ', value.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (normalized.Length > 500) throw new ArgumentException("MusicBrainz title and artist are limited to 500 characters.", parameter);
        return normalized;
    }

    private static string CanonicalText(string? value) =>
        UnicodeText.LettersAndSigns(UnicodeText.Normalize(value ?? string.Empty, NormalizationForm.FormKC)).ToUpperInvariant();

    private static string NormalizeSourceId(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Length > 50 ||
            normalized.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new InvalidOperationException("MusicBrainz source ID is invalid.");
        }

        return normalized;
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta) return delta > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delta;
        if (retry?.Date is { } date)
        {
            var delay = date - _timeProvider.GetUtcNow();
            return delay <= TimeSpan.Zero ? TimeSpan.Zero :
                delay > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delay;
        }
        return null;
    }

    private sealed record MusicBrainzCacheEntry<T>(T Value, string SourceRevision) where T : class;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 64
    };
}

public sealed class MusicBrainzIsrcResponse
{
    [JsonPropertyName("recordings")]
    public List<MusicBrainzRecording>? Recordings { get; set; }
}

public sealed class MusicBrainzSearchResponse
{
    [JsonPropertyName("recordings")]
    public List<MusicBrainzRecording>? Recordings { get; set; }
    [JsonPropertyName("count")]
    public int Count { get; set; }
    [JsonPropertyName("created")]
    public DateTimeOffset? Created { get; set; }
}

public sealed class MusicBrainzReleaseGroupSearchResponse
{
    [JsonPropertyName("count")]
    public int Count { get; set; }
    [JsonPropertyName("release-groups")]
    public List<MusicBrainzReleaseGroup>? ReleaseGroups { get; set; }
}

public sealed class MusicBrainzReleaseSearchResponse
{
    [JsonPropertyName("count")]
    public int Count { get; set; }
    [JsonPropertyName("releases")]
    public List<MusicBrainzRelease>? Releases { get; set; }
}

public sealed class MusicBrainzLabelSearchResponse
{
    [JsonPropertyName("labels")]
    public List<MusicBrainzLabel>? Labels { get; set; }
}

public sealed class MusicBrainzRecording
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("disambiguation")]
    public string? Disambiguation { get; set; }
    [JsonPropertyName("length")]
    public int? Length { get; set; }
    [JsonPropertyName("score")]
    public int? Score { get; set; }
    [JsonPropertyName("first-release-date")]
    public string? FirstReleaseDate { get; set; }
    [JsonPropertyName("video")]
    public bool? Video { get; set; }
    [JsonPropertyName("artist-credit")]
    public List<MusicBrainzArtistCredit>? ArtistCredit { get; set; }
    [JsonPropertyName("releases")]
    public List<MusicBrainzRelease>? Releases { get; set; }
    [JsonPropertyName("isrcs")]
    public List<string>? Isrcs { get; set; }
    [JsonPropertyName("aliases")]
    public List<MusicBrainzAlias>? Aliases { get; set; }
    [JsonPropertyName("genres")]
    public List<MusicBrainzGenre>? Genres { get; set; }
    [JsonPropertyName("tags")]
    public List<MusicBrainzTag>? Tags { get; set; }
}

public sealed class MusicBrainzArtistCredit
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("joinphrase")]
    public string? JoinPhrase { get; set; }
    [JsonPropertyName("artist")]
    public MusicBrainzArtist? Artist { get; set; }
}

public sealed class MusicBrainzArtist
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("sort-name")]
    public string? SortName { get; set; }
    [JsonPropertyName("disambiguation")]
    public string? Disambiguation { get; set; }
    [JsonPropertyName("aliases")]
    public List<MusicBrainzAlias>? Aliases { get; set; }
    [JsonPropertyName("genres")]
    public List<MusicBrainzGenre>? Genres { get; set; }
    [JsonPropertyName("tags")]
    public List<MusicBrainzTag>? Tags { get; set; }
}

public sealed class MusicBrainzAlias
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("sort-name")]
    public string? SortName { get; set; }
    [JsonPropertyName("locale")]
    public string? Locale { get; set; }
    [JsonPropertyName("primary")]
    public bool? Primary { get; set; }
}

public sealed class MusicBrainzRelease
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("date")]
    public string? Date { get; set; }
    [JsonPropertyName("country")]
    public string? Country { get; set; }
    [JsonPropertyName("status")]
    public string? Status { get; set; }
    [JsonPropertyName("barcode")]
    public string? Barcode { get; set; }
    [JsonPropertyName("release-group")]
    public MusicBrainzReleaseGroup? ReleaseGroup { get; set; }
    [JsonPropertyName("artist-credit")]
    public List<MusicBrainzArtistCredit>? ArtistCredit { get; set; }
    [JsonPropertyName("label-info")]
    public List<MusicBrainzLabelInfo>? LabelInfo { get; set; }
    [JsonPropertyName("media")]
    public List<MusicBrainzMedium>? Media { get; set; }
    [JsonPropertyName("text-representation")]
    public MusicBrainzTextRepresentation? TextRepresentation { get; set; }
}

public sealed class MusicBrainzTextRepresentation
{
    [JsonPropertyName("language")]
    public string? Language { get; set; }
    [JsonPropertyName("script")]
    public string? Script { get; set; }
}

public sealed class MusicBrainzReleaseGroup
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("primary-type")]
    public string? PrimaryType { get; set; }
    [JsonPropertyName("secondary-types")]
    public List<string>? SecondaryTypes { get; set; }
    [JsonPropertyName("first-release-date")]
    public string? FirstReleaseDate { get; set; }
    [JsonPropertyName("artist-credit")]
    public List<MusicBrainzArtistCredit>? ArtistCredit { get; set; }
    [JsonPropertyName("aliases")]
    public List<MusicBrainzAlias>? Aliases { get; set; }
    [JsonPropertyName("genres")]
    public List<MusicBrainzGenre>? Genres { get; set; }
    [JsonPropertyName("tags")]
    public List<MusicBrainzTag>? Tags { get; set; }
}

public sealed class MusicBrainzMedium
{
    [JsonPropertyName("position")]
    public int Position { get; set; }
    [JsonPropertyName("format")]
    public string? Format { get; set; }
    [JsonPropertyName("track-count")]
    public int TrackCount { get; set; }
    [JsonPropertyName("tracks")]
    public List<MusicBrainzReleaseTrack>? Tracks { get; set; }
}

public sealed class MusicBrainzReleaseTrack
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("position")]
    public int Position { get; set; }
    [JsonPropertyName("number")]
    public string? Number { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("length")]
    public int? Length { get; set; }
    [JsonPropertyName("recording")]
    public MusicBrainzRecording? Recording { get; set; }
    [JsonPropertyName("artist-credit")]
    public List<MusicBrainzArtistCredit>? ArtistCredit { get; set; }
}

public sealed class MusicBrainzLabelInfo
{
    [JsonPropertyName("catalog-number")]
    public string? CatalogNumber { get; set; }
    [JsonPropertyName("label")]
    public MusicBrainzLabel? Label { get; set; }
}

public sealed class MusicBrainzLabel
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("disambiguation")]
    public string? Disambiguation { get; set; }
    [JsonPropertyName("country")]
    public string? Country { get; set; }
}

public sealed class MusicBrainzGenre
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("count")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Count { get; set; }
}

public sealed class MusicBrainzTag
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("count")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Count { get; set; }
}

internal sealed class MusicBrainzRecordingLinks
{
    [JsonPropertyName("relations")]
    public List<MusicBrainzUrlRelation>? Relations { get; set; }
}

internal sealed class MusicBrainzUrlRelation
{
    [JsonPropertyName("url")]
    public MusicBrainzUrlResource? Url { get; set; }
    [JsonPropertyName("artist")]
    public MusicBrainzArtist? Artist { get; set; }
    [JsonPropertyName("ended")]
    public bool Ended { get; set; }
}

/// <summary>The web addresses listed for an artist; <paramref name="ArtistId"/> is its id today, also when it was asked for by an older one.</summary>
public sealed record MusicBrainzArtistAddresses(string ArtistId, IReadOnlyList<string> Addresses);

/// <summary>An artist with the addresses listed for it, or an address with the artists it is listed for.</summary>
internal class MusicBrainzUrlRelations
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("resource")]
    public string? Resource { get; set; }
    [JsonPropertyName("relations")]
    public List<MusicBrainzUrlRelation>? Relations { get; set; }
}

internal sealed class MusicBrainzUrls : MusicBrainzUrlRelations
{
    [JsonPropertyName("urls")]
    public List<MusicBrainzUrlRelations>? Urls { get; set; }
}

internal sealed class MusicBrainzUrlResource
{
    [JsonPropertyName("resource")]
    public string? Resource { get; set; }
}

/// <summary>A recording or work with its relationships to other recordings and works.</summary>
public sealed class MusicBrainzRelations
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("relations")]
    public List<MusicBrainzRelation>? Relations { get; set; }
}

public sealed class MusicBrainzRelation
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }
    [JsonPropertyName("direction")]
    public string? Direction { get; set; }
    [JsonPropertyName("attributes")]
    public List<string>? Attributes { get; set; }
    [JsonPropertyName("recording")]
    public MusicBrainzRelatedRecording? Recording { get; set; }
    [JsonPropertyName("work")]
    public MusicBrainzRelatedWork? Work { get; set; }
}

public sealed class MusicBrainzRelatedRecording
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("artist-credit")]
    public List<MusicBrainzArtistCredit>? ArtistCredit { get; set; }
}

public sealed class MusicBrainzRelatedWork
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
}
