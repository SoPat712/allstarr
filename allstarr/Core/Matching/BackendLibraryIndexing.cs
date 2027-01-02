using allstarr.Core.Configuration;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Matching;

/// <param name="OnlyIfChanged">A library the media server says is as it was at its last complete listing is not listed again.</param>
public sealed record LibraryCatalogScanRequest(string? BackendLibraryId, Guid? CredentialReferenceId = null, int PageSize = 200,
    bool OnlyIfChanged = false);
/// <summary>
/// One pass over the media server's listing. <paramref name="SkippedPathless"/> songs have no file path;
/// <paramref name="SkippedMalformed"/> songs lack an id, title or date, or the index refused them. An unchanged library
/// reports its last pass, with no pages read.
/// </summary>
public sealed record LibraryCatalogScanResult(int Seen, int Indexed, int SkippedPathless, int SkippedMalformed, int Pages,
    int IndexedWithoutArtist = 0)
{
    internal LibraryCatalogScanResult Plus(LibraryCatalogScanResult other) => new(Seen + other.Seen, Indexed + other.Indexed,
        SkippedPathless + other.SkippedPathless, SkippedMalformed + other.SkippedMalformed, Pages + other.Pages,
        IndexedWithoutArtist + other.IndexedWithoutArtist);
}

public interface IBackendLibraryCatalogScanner
{
    ProtocolKind Protocol { get; }
    Task<LibraryCatalogScanResult> ScanAsync(ProtocolExecutionContext context, LibraryCatalogScanRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The songs among these that the media server no longer has for this listener. A server that cannot say, or that
    /// does not answer for the library itself, names none: a song is only ever forgotten on the server's own word.
    /// </summary>
    Task<IReadOnlySet<string>> GoneAsync(ProtocolExecutionContext context, string backendLibraryId,
        IReadOnlyCollection<string> backendItemIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    /// <summary>
    /// The libraries among these that the media server no longer has for anybody. One that only this listener can't open
    /// is not among them, and a server that cannot say, or that knows none of these, names none.
    /// </summary>
    Task<IReadOnlySet<string>> GoneLibrariesAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> backendLibraryIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
}

public sealed class BackendLibraryCatalogScannerResolver(IEnumerable<IBackendLibraryCatalogScanner> scanners)
{
    private readonly IReadOnlyDictionary<ProtocolKind, IBackendLibraryCatalogScanner> _scanners = scanners.ToDictionary(item => item.Protocol);
    public IBackendLibraryCatalogScanner Resolve(ProtocolKind protocol) => _scanners.TryGetValue(protocol, out var scanner)
        ? scanner : throw new NotSupportedException("The backend library catalog protocol is unsupported.");
}

public abstract class JsonLibraryCatalogScanner(ILibraryIndexService index, IPlatformClock clock)
{
    // Reading a library costs the media server and Allstarr a minute or more for several thousand songs, while asking
    // whether anything changed takes milliseconds. A library is still listed whole once in a while, for a change its
    // server doesn't report.
    internal static readonly TimeSpan ListAgainAfter = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<string, LibraryListings> _libraries = new(StringComparer.Ordinal);

    protected sealed record CompleteListing(DateTimeOffset StartedAt, DateTimeOffset ServerTime, LibraryCatalogScanResult Result);

    // A library's complete listings, each under the state its server reported then, and the state each listener last saw.
    // Once a listener sees another state no earlier listing is right: a song added and deleted again brings back the old
    // number of songs.
    private sealed class LibraryListings
    {
        private readonly Dictionary<string, CompleteListing> _byState = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _seen = new(StringComparer.Ordinal);

        public CompleteListing? Last(string viewer, string state)
        {
            lock (_seen)
            {
                See(viewer, state);
                return _byState.GetValueOrDefault(state);
            }
        }

        public void Keep(string viewer, string state, CompleteListing listing)
        {
            lock (_seen)
            {
                See(viewer, state);
                _byState[state] = listing;
            }
        }

        private void See(string viewer, string state)
        {
            if (_seen.TryGetValue(viewer, out var before) && before != state) _byState.Clear();
            _seen[viewer] = state;
        }
    }

    protected ILibraryIndexService Index { get; } = index;
    protected IPlatformClock Clock { get; } = clock;
    protected static string ListingKey(params object[] parts) => JsonSerializer.Serialize(parts);
    protected void Remember(string library, string viewer, string state, CompleteListing listing) =>
        _libraries.GetOrAdd(library, _ => new()).Keep(viewer, state, listing);
    protected CompleteListing? LastListing(string library, string viewer, string state) =>
        _libraries.GetOrAdd(library, _ => new()).Last(viewer, state) is { } listing && Clock.UtcNow - listing.StartedAt < ListAgainAfter ? listing : null;

    /// <summary>The songs of an unchanged library count as seen now, as a listing would have left them.</summary>
    protected async Task<LibraryCatalogScanResult> KeepAsync(ProtocolExecutionContext context, string libraryId, CompleteListing listing,
        CancellationToken cancellationToken)
    {
        await Index.KeepListedAsync(context, libraryId, listing.StartedAt, cancellationToken);
        return listing.Result with { Pages = 0 };
    }
    protected static string? Text(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    protected static long? Number(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;
    protected static bool? Flag(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    protected static string[] Strings(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray() : [];
    // OpenSubsonic servers list a song's ISRCs, since a file can carry several; the first real one names the recording.
    protected static string? SubsonicIsrc(JsonElement song) => Strings(song, "isrc").Append(Text(song, "isrc"))
        .Select(TrackIdentityService.NormalizeLibraryIsrc).FirstOrDefault(code => code != null);
    // OpenSubsonic servers list every genre; classic Subsonic gives one.
    protected static string[] SubsonicGenres(JsonElement song) =>
        song.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array && genres.GetArrayLength() > 0
            ? genres.EnumerateArray().Select(genre => Text(genre, "name")).OfType<string>().ToArray()
            : Text(song, "genre") is { } genre ? [genre] : [];
    protected static DateTimeOffset? Date(JsonElement root, string name) => DateTimeOffset.TryParse(Text(root, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;
    protected static IReadOnlyDictionary<string, string> ProviderIds(JsonElement root)
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) return values;
        foreach (var property in root.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                values[property.Name.ToLowerInvariant()] = property.Value.GetString()!;
        return values;
    }
    /// <summary>
    /// The song's artist credit: its own artists, else its album artist, else empty. An empty artist reads as unknown
    /// everywhere matching looks at it, so a file without an artist tag is still indexed by its title and path.
    /// </summary>
    protected static string ArtistCredit(IReadOnlyCollection<string> artists, string? albumArtist) =>
        artists.Count > 0 ? string.Join(", ", artists) : albumArtist?.Trim() ?? string.Empty;
    protected static void ValidateRequest(ProtocolExecutionContext context, LibraryCatalogScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (request.BackendLibraryId is not null && string.IsNullOrWhiteSpace(request.BackendLibraryId) || request.PageSize is < 1 or > 500)
            throw new ArgumentException("The library scan scope or page size is invalid.", nameof(request));
    }
}

public sealed class JellyfinLibraryCatalogScanner : JsonLibraryCatalogScanner, IBackendLibraryCatalogScanner
{
    public const string HttpClientName = "JellyfinLibraryCatalog";
    private readonly HttpClient _http;
    private readonly JellyfinSettings _settings;
    private readonly IConfiguration? _configuration;
    public JellyfinLibraryCatalogScanner(IHttpClientFactory clients, IOptions<JellyfinSettings> settings, ILibraryIndexService index, IPlatformClock clock, IConfiguration? configuration = null)
        : this(clients.CreateClient(HttpClientName), settings.Value, index, clock, configuration) { }
    public JellyfinLibraryCatalogScanner(HttpClient http, JellyfinSettings settings, ILibraryIndexService index, IPlatformClock clock, IConfiguration? configuration = null) : base(index, clock) => (_http, _settings, _configuration) = (http, settings, configuration);
    public ProtocolKind Protocol => ProtocolKind.Jellyfin;

    public async Task<LibraryCatalogScanResult> ScanAsync(ProtocolExecutionContext context, LibraryCatalogScanRequest request, CancellationToken cancellationToken)
    {
        ValidateRequest(context, request);
        if (string.IsNullOrWhiteSpace(_settings.ApiKey)) throw new BackendAccessMissingException();
        if (context.Protocol != ProtocolKind.Jellyfin || string.IsNullOrWhiteSpace(_settings.Url))
            throw new InvalidOperationException("Jellyfin library indexing requires configured backend URL and API authentication.");
        var viewerId = Uri.EscapeDataString(context.VerifiedBackendPrincipalId);
        var discoveryUri = new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"),
            $"UserViews?UserId={viewerId}&IncludeExternalContent=false&IncludeHidden=true");
        using var discovery = new HttpRequestMessage(HttpMethod.Get, discoveryUri);
        discovery.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        using var discoveryResponse = await _http.SendAsync(discovery, cancellationToken);
        discoveryResponse.EnsureSuccessStatusCode();
        using var discoveryDocument = JsonDocument.Parse(await discoveryResponse.Content.ReadAsByteArrayAsync(cancellationToken));
        var libraries = BackendMusicLibraries.Select(BackendMusicLibraries.Read(Protocol, discoveryDocument.RootElement), _configuration, Protocol);
        if (request.BackendLibraryId is not null && !libraries.Contains(request.BackendLibraryId, StringComparer.Ordinal))
            throw new InvalidOperationException("The requested Jellyfin music library is unavailable or not selected.");
        if (request.BackendLibraryId is not null) libraries = [request.BackendLibraryId];
        var result = new LibraryCatalogScanResult(0, 0, 0, 0, 0);
        foreach (var libraryId in libraries)
        {
            if (request.OnlyIfChanged && await UnchangedAsync(context, viewerId, libraryId, cancellationToken) is { } unchanged)
            {
                result = result.Plus(await KeepAsync(context, libraryId, unchanged, cancellationToken));
                continue;
            }
            var seen = 0; var indexed = 0; var pathless = 0; var malformed = 0; var pages = 0; var withoutArtist = 0;
            var started = Clock.UtcNow; DateTimeOffset? serverTime = null;
            var offset = 0;
            while (true)
            {
                var uri = new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"),
                    $"Items?UserId={viewerId}&Recursive=true&IncludeItemTypes=Audio&ParentId={Uri.EscapeDataString(libraryId)}&StartIndex={offset}&Limit={request.PageSize}&Fields=Path,ProviderIds,DateModified,DateCreated,Album,AlbumArtist,Artists,RunTimeTicks,ImageTags,Genres");
                using var message = new HttpRequestMessage(HttpMethod.Get, uri);
                message.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
                using var response = await _http.SendAsync(message, cancellationToken);
                response.EnsureSuccessStatusCode();
                serverTime ??= response.Headers.Date;
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
                var items = document.RootElement.TryGetProperty("Items", out var data) && data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().ToArray() : [];
                pages++; seen += items.Length;
                var changed = new List<Guid>();
                try
                {
                    foreach (var item in items)
                    {
                        var path = Text(item, "Path");
                        if (string.IsNullOrWhiteSpace(path)) { pathless++; continue; }
                        var id = Text(item, "Id"); var title = Text(item, "Name");
                        // Jellyfin 10.11 does not populate DateModified for audio items even
                        // when requested explicitly. DateCreated is stable and universally
                        // returned, so use it as the source revision fallback.
                        var modified = Date(item, "DateModified") ?? Date(item, "DateCreated");
                        var artists = item.TryGetProperty("Artists", out var artistValues) && artistValues.ValueKind == JsonValueKind.Array
                            ? artistValues.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)
                                .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() : [];
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title) || modified == null) { malformed++; continue; }
                        var artist = ArtistCredit(artists, Text(item, "AlbumArtist"));
                        var providers = item.TryGetProperty("ProviderIds", out var providerRoot) ? ProviderIds(providerRoot) : new Dictionary<string, string>();
                        var ticks = Number(item, "RunTimeTicks");
                        var duration = ticks > 0 ? ticks / TimeSpan.TicksPerMillisecond : null;
                        var imageTag = item.TryGetProperty("ImageTags", out var tags) ? Text(tags, "Primary") : null;
                        try
                        {
                            await Index.UpsertAsync(context, new(libraryId, id, path, title, artist, Text(item, "Album"),
                                Text(item, "AlbumArtist"), duration, duration.HasValue ? "jellyfin" : null,
                                duration.HasValue ? Clock.UtcNow : null, Get(providers, "isrc"),
                                Get(providers, "musicbrainzrecording") ?? Get(providers, "musicbrainztrack"),
                                Get(providers, "musicbrainzalbum"), Get(providers, "musicbrainzartist"), providers, null, null,
                                imageTag == null ? null : $"jellyfin-cover:{id}:{imageTag}", modified.Value,
                                Strings(item, "Genres"), (int?)Number(item, "ProductionYear"), Date(item, "DateCreated"), Flag(item, "HasLyrics")), changed, cancellationToken);
                            indexed++;
                            if (artist.Length == 0) withoutArtist++;
                        }
                        catch (ArgumentException) { malformed++; }
                    }
                }
                // Also when the scan fails or is stopped halfway: the next one sees these songs as unchanged.
                finally { await Index.LinkAsync(context, changed, CancellationToken.None); }
                offset += items.Length;
                var total = Number(document.RootElement, "TotalRecordCount");
                if (items.Length != 0 && items.Length >= request.PageSize && !(total.HasValue && offset >= total)) continue;
                var listing = new LibraryCatalogScanResult(seen, indexed, pathless, malformed, pages, withoutArtist);
                // Only a listing that held as many songs as the server counts is one to compare with later.
                if (total == offset)
                    Remember(ListingKey(context.BackendInstanceId, libraryId), viewerId, State(offset), new(started, serverTime ?? started, listing));
                result = result.Plus(listing);
                break;
            }
        }
        return result;
    }

    // Library rows are shared by the listeners who can open the library, so listeners who see the same number of songs
    // share a listing too. Times are the server's own, with room for a save that was under way.
    private async Task<CompleteListing?> UnchangedAsync(ProtocolExecutionContext context, string viewerId, string libraryId,
        CancellationToken cancellationToken)
    {
        if (await CountAsync(viewerId, libraryId, null, cancellationToken) is not { } total ||
            LastListing(ListingKey(context.BackendInstanceId, libraryId), viewerId, State(total)) is not { } listing) return null;
        return await CountAsync(viewerId, libraryId, listing.ServerTime.AddMinutes(-2), cancellationToken) == 0 ? listing : null;
    }

    private static string State(int songs) => songs.ToString(CultureInfo.InvariantCulture);

    private async Task<int?> CountAsync(string viewerId, string libraryId, DateTimeOffset? savedSince, CancellationToken cancellationToken)
    {
        var since = savedSince is { } time ? "&MinDateLastSaved=" + Uri.EscapeDataString(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)) : "";
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(_settings.Url!.TrimEnd('/') + "/"),
            $"Items?UserId={viewerId}&Recursive=true&IncludeItemTypes=Audio&ParentId={Uri.EscapeDataString(libraryId)}&Limit=1&EnableImages=false&EnableUserData=false{since}"));
        message.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey!, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        using var response = await _http.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        return (int?)Number(document.RootElement, "TotalRecordCount");
    }

    public async Task<IReadOnlySet<string>> GoneAsync(ProtocolExecutionContext context, string backendLibraryId,
        IReadOnlyCollection<string> backendItemIds, CancellationToken cancellationToken)
    {
        var gone = new HashSet<string>(StringComparer.Ordinal);
        if (backendItemIds.Count == 0 || context.Protocol != ProtocolKind.Jellyfin ||
            string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.Url)) return gone;
        var viewerId = Uri.EscapeDataString(context.VerifiedBackendPrincipalId);
        foreach (var batch in backendItemIds.Distinct(StringComparer.Ordinal).Chunk(50))
        {
            // The library is asked for along with its songs: an answer without it says nothing about them.
            var ids = Uri.EscapeDataString(string.Join(',', batch.Append(backendLibraryId)));
            using var message = new HttpRequestMessage(HttpMethod.Get,
                new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), $"Items?UserId={viewerId}&Ids={ids}&Limit={batch.Length + 1}"));
            message.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
            using var response = await _http.SendAsync(message, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            var found = document.RootElement.TryGetProperty("Items", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Select(item => ItemKey(Text(item, "Id"))).ToHashSet(StringComparer.Ordinal) : [];
            if (!found.Contains(ItemKey(backendLibraryId))) continue;
            gone.UnionWith(batch.Where(id => !found.Contains(ItemKey(id))));
        }
        return gone;
    }

    public async Task<IReadOnlySet<string>> GoneLibrariesAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> backendLibraryIds, CancellationToken cancellationToken)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        if (backendLibraryIds.Count == 0 || context.Protocol != ProtocolKind.Jellyfin ||
            string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.Url)) return none;
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), "Library/VirtualFolders"));
        message.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        using var response = await _http.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        if (document.RootElement.ValueKind != JsonValueKind.Array) return none;
        var ids = document.RootElement.EnumerateArray().Select(item => Text(item, "ItemId")).ToArray();
        // A list with a library that has no id, or without any library known here, isn't one to forget songs by.
        if (ids.Any(string.IsNullOrWhiteSpace)) return none;
        var there = ids.Select(ItemKey).ToHashSet(StringComparer.Ordinal);
        return backendLibraryIds.Any(id => there.Contains(ItemKey(id)))
            ? backendLibraryIds.Where(id => !there.Contains(ItemKey(id))).ToHashSet(StringComparer.Ordinal) : none;
    }

    // Jellyfin writes one id with or without dashes.
    private static string ItemKey(string? id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id ?? string.Empty;
    private static string? Get(IReadOnlyDictionary<string, string> values, string name) => values.TryGetValue(name, out var value) ? value : null;
}

public sealed class SubsonicLibraryCatalogScanner : JsonLibraryCatalogScanner, IBackendLibraryCatalogScanner
{
    public const string HttpClientName = "SubsonicLibraryCatalog";
    private readonly HttpClient _http;
    private readonly SubsonicSettings _settings;
    private readonly IBackendPlaylistAuthenticationResolver _authentication;
    private readonly IConfiguration? _configuration;
    public SubsonicLibraryCatalogScanner(IHttpClientFactory clients, IOptions<SubsonicSettings> settings,
        IBackendPlaylistAuthenticationResolver authentication, ILibraryIndexService index, IPlatformClock clock, IConfiguration? configuration = null)
        : this(clients.CreateClient(HttpClientName), settings.Value, authentication, index, clock, configuration) { }
    public SubsonicLibraryCatalogScanner(HttpClient http, SubsonicSettings settings, IBackendPlaylistAuthenticationResolver authentication,
        ILibraryIndexService index, IPlatformClock clock, IConfiguration? configuration = null) : base(index, clock) => (_http, _settings, _authentication, _configuration) = (http, settings, authentication, configuration);
    public ProtocolKind Protocol => ProtocolKind.Subsonic;

    public async Task<LibraryCatalogScanResult> ScanAsync(ProtocolExecutionContext context, LibraryCatalogScanRequest request, CancellationToken cancellationToken)
    {
        ValidateRequest(context, request);
        if (context.Protocol != ProtocolKind.Subsonic || string.IsNullOrWhiteSpace(_settings.Url) || !request.CredentialReferenceId.HasValue)
            throw new InvalidOperationException("Subsonic library indexing requires a user-owned encrypted credential reference.");
        var authentication = await _authentication.ResolveAsync(new(context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            request.CredentialReferenceId.Value.ToString()), cancellationToken);
        var discoveryQuery = new List<KeyValuePair<string, string>>(authentication.FormParameters) { new("f", "json") };
        var discoveryUri = new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), "rest/getMusicFolders.view");
        using var discovery = new HttpRequestMessage(HttpMethod.Post, discoveryUri) { Content = new FormUrlEncodedContent(discoveryQuery) };
        foreach (var header in authentication.Headers) discovery.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var discoveryResponse = await _http.SendAsync(discovery, cancellationToken);
        discoveryResponse.EnsureSuccessStatusCode();
        using var discoveryDocument = JsonDocument.Parse(await discoveryResponse.Content.ReadAsByteArrayAsync(cancellationToken));
        var libraries = BackendMusicLibraries.Select(BackendMusicLibraries.Read(Protocol, discoveryDocument.RootElement), _configuration, Protocol);
        if (request.BackendLibraryId is not null && !libraries.Contains(request.BackendLibraryId, StringComparer.Ordinal))
            throw new InvalidOperationException("The requested Subsonic music library is unavailable or not selected.");
        if (request.BackendLibraryId is not null) libraries = [request.BackendLibraryId];
        var result = new LibraryCatalogScanResult(0, 0, 0, 0, 0);
        foreach (var libraryId in libraries)
        {
            var state = await StateAsync(authentication, libraryId, cancellationToken);
            var viewer = context.VerifiedBackendPrincipalId;
            var key = ListingKey(context.BackendInstanceId, viewer, libraryId);
            if (request.OnlyIfChanged && state != null && LastListing(key, viewer, state) is { } unchanged)
            {
                result = result.Plus(await KeepAsync(context, libraryId, unchanged, cancellationToken));
                continue;
            }
            var seen = 0; var indexed = 0; var pathless = 0; var malformed = 0; var pages = 0; var withoutArtist = 0;
            var started = Clock.UtcNow;
            var offset = 0;
            while (true)
            {
                var query = new List<KeyValuePair<string, string>>(authentication.FormParameters)
            { new("f", "json"), new("query", ""), new("musicFolderId", libraryId), new("songOffset", offset.ToString(CultureInfo.InvariantCulture)), new("songCount", request.PageSize.ToString(CultureInfo.InvariantCulture)) };
                var uri = new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), "rest/search3.view");
                using var message = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = new FormUrlEncodedContent(query)
                };
                foreach (var header in authentication.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
                using var response = await _http.SendAsync(message, cancellationToken);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
                var envelope = document.RootElement.TryGetProperty("subsonic-response", out var value) ? value : document.RootElement;
                if (Text(envelope, "status") == "failed") throw new HttpRequestException("The Subsonic catalog request failed.");
                var search = envelope.TryGetProperty("searchResult3", out var searchResult) ? searchResult : default;
                var items = search.ValueKind == JsonValueKind.Object && search.TryGetProperty("song", out var songs) && songs.ValueKind == JsonValueKind.Array ? songs.EnumerateArray().ToArray() : [];
                pages++; seen += items.Length;
                var changed = new List<Guid>();
                try
                {
                    foreach (var item in items)
                    {
                        var path = Text(item, "path");
                        if (string.IsNullOrWhiteSpace(path)) { pathless++; continue; }
                        var id = Text(item, "id"); var title = Text(item, "title"); var modified = Date(item, "created") ?? Date(item, "changed");
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title) || modified == null) { malformed++; continue; }
                        var artist = ArtistCredit(Text(item, "artist") is { } named && !string.IsNullOrWhiteSpace(named) ? [named] : [],
                            Text(item, "albumArtist"));
                        var providers = new SortedDictionary<string, string>(StringComparer.Ordinal);
                        Add(providers, "musicbrainztrack", Text(item, "musicBrainzId")); Add(providers, "isrc", SubsonicIsrc(item));
                        if (item.TryGetProperty("providerIds", out var providerRoot)) foreach (var pair in ProviderIds(providerRoot)) providers[pair.Key] = pair.Value;
                        try
                        {
                            var seconds = Number(item, "duration");
                            var duration = seconds > 0 ? checked(seconds * 1000) : null;
                            await Index.UpsertAsync(context, new(libraryId, id, path, title, artist, Text(item, "album"),
                                Text(item, "albumArtist"), duration, duration.HasValue ? "subsonic" : null,
                                duration.HasValue ? Clock.UtcNow : null, SubsonicIsrc(item),
                                Text(item, "musicBrainzId"), Text(item, "releaseMusicBrainzId"), Text(item, "artistMusicBrainzId"),
                                providers, null, null, Text(item, "coverArt") is { } cover ? $"subsonic-cover:{cover}" : null, modified.Value,
                                SubsonicGenres(item), (int?)Number(item, "year"), Date(item, "created")), changed, cancellationToken);
                            indexed++;
                            if (artist.Length == 0) withoutArtist++;
                        }
                        catch (ArgumentException) { malformed++; }
                    }
                }
                // Also when the scan fails or is stopped halfway: the next one sees these songs as unchanged.
                finally { await Index.LinkAsync(context, changed, CancellationToken.None); }
                offset += items.Length;
                if (items.Length < request.PageSize) break;
            }
            var listing = new LibraryCatalogScanResult(seen, indexed, pathless, malformed, pages, withoutArtist);
            if (state != null) Remember(key, viewer, state, new(started, started, listing));
            result = result.Plus(listing);
        }
        return result;
    }

    // A time before this is a placeholder for a server that doesn't keep track, not when its music last changed.
    private static readonly long EarliestChange = new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    // When the server last changed this music folder and how many songs it has scanned. A server that is scanning, or
    // that doesn't say both, gets its songs listed every time: what is listed during a scan is only part of the library,
    // and the server may date the change to the scan's beginning.
    private async Task<string?> StateAsync(BackendPlaylistAuthentication authentication, string libraryId, CancellationToken cancellationToken)
    {
        // Asked with the current time, it answers without the listing itself.
        var modified = await AskAsync(authentication, "rest/getIndexes.view", [new("musicFolderId", libraryId),
            new("ifModifiedSince", Clock.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))],
            answer => answer.TryGetProperty("indexes", out var indexes) ? Number(indexes, "lastModified") : null, cancellationToken);
        if (modified is not { } changedAt || changedAt < EarliestChange) return null;
        var songs = await AskAsync(authentication, "rest/getScanStatus.view", [],
            answer => answer.TryGetProperty("scanStatus", out var scan) && scan.ValueKind == JsonValueKind.Object &&
                scan.TryGetProperty("scanning", out var scanning) && scanning.ValueKind == JsonValueKind.False ? Number(scan, "count") : null, cancellationToken);
        return songs is { } count ? $"{changedAt}:{count}" : null;
    }

    private async Task<long?> AskAsync(BackendPlaylistAuthentication authentication, string path, KeyValuePair<string, string>[] about,
        Func<JsonElement, long?> read, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_settings.Url!.TrimEnd('/') + "/"), path))
        {
            Content = new FormUrlEncodedContent(new List<KeyValuePair<string, string>>(authentication.FormParameters) { new("f", "json") }.Concat(about))
        };
        foreach (var header in authentication.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        try
        {
            using var response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            var envelope = document.RootElement.TryGetProperty("subsonic-response", out var value) ? value : document.RootElement;
            return Text(envelope, "status") == "ok" ? read(envelope) : null;
        }
        catch (JsonException) { return null; }
    }

    // A song is gone only when the server says it has no such song (error 70) while still listing the music folder.
    // Each is one request, so a pass asks about a bounded number.
    public async Task<IReadOnlySet<string>> GoneAsync(ProtocolExecutionContext context, string backendLibraryId,
        IReadOnlyCollection<string> backendItemIds, CancellationToken cancellationToken)
    {
        var gone = new HashSet<string>(StringComparer.Ordinal);
        if (backendItemIds.Count == 0 || context.Protocol != ProtocolKind.Subsonic || string.IsNullOrWhiteSpace(_settings.Url) ||
            context.BackendCredentialReferenceId is not { } credential) return gone;
        var authentication = await _authentication.ResolveAsync(new(context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            credential.ToString()), cancellationToken);
        async Task<JsonElement?> CallAsync(string endpoint, params KeyValuePair<string, string>[] parameters)
        {
            var form = new List<KeyValuePair<string, string>>(authentication.FormParameters) { new("f", "json") };
            form.AddRange(parameters);
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), $"rest/{endpoint}.view"))
            { Content = new FormUrlEncodedContent(form) };
            foreach (var header in authentication.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            using var response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return document.RootElement.Clone();
        }
        static JsonElement Envelope(JsonElement root) => root.TryGetProperty("subsonic-response", out var envelope) ? envelope : root;
        var folders = await CallAsync("getMusicFolders");
        try
        {
            if (folders is not { } listed || Text(Envelope(listed), "status") != "ok" ||
                !BackendMusicLibraries.Read(Protocol, listed).Contains(backendLibraryId, StringComparer.Ordinal)) return gone;
        }
        catch (InvalidOperationException) { return gone; }
        foreach (var id in backendItemIds.Distinct(StringComparer.Ordinal).Take(200))
        {
            var song = await CallAsync("getSong", new KeyValuePair<string, string>("id", id));
            if (song is { } answer && Text(Envelope(answer), "status") == "failed" && Envelope(answer).TryGetProperty("error", out var error) &&
                Number(error, "code") == 70) gone.Add(id);
        }
        return gone;
    }

    private static void Add(IDictionary<string, string> values, string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) values[key] = value; }
}

public sealed record LibraryIndexJobPayload(
    string? BackendLibraryId,
    string BackendInstanceId,
    string BackendPrincipalId,
    Guid? CredentialReferenceId = null,
    int PageSize = 200,
    bool OnlyIfChanged = false);

public sealed class LibraryIndexJobHandler(IDbContextFactory<AllstarrDbContext> factory,
    BackendLibraryCatalogScannerResolver scanners, IPlatformClock clock, LibraryIndexDiagnostics? diagnostics = null,
    LibraryGoneTracks? goneTracks = null, LibraryMovedTracks? movedTracks = null, LibraryFileCodes? fileCodes = null,
    IBackendLibraryAccessResolver? libraryAccess = null) : IDurableJobHandler
{
    private readonly LibraryIndexDiagnostics _diagnostics = diagnostics ?? new(factory, clock,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryIndexDiagnostics>.Instance);
    public string JobType => "library.index";
    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        LibraryIndexJobPayload? payload;
        try { payload = context.Claim.Payload.Deserialize<LibraryIndexJobPayload>(); } catch (JsonException) { payload = null; }
        if (payload == null || payload.BackendLibraryId is not null && string.IsNullOrWhiteSpace(payload.BackendLibraryId) || string.IsNullOrWhiteSpace(payload.BackendInstanceId) ||
            string.IsNullOrWhiteSpace(payload.BackendPrincipalId) || payload.PageSize is < 1 or > 500 ||
            context.Claim.OwnerUserId == null)
            return DurableJobCompletion.Failure("library_index_payload_invalid", "The library index payload is invalid.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var identity = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Enabled &&
            item.Id == context.Claim.OwnerUserId && item.BackendInstanceId == payload.BackendInstanceId &&
            item.BackendPrincipalId == payload.BackendPrincipalId, cancellationToken);
        if (identity == null) return await FailureAsync("library_index_identity_unavailable", "The linked backend identity is unavailable.");
        var protocol = identity.BackendType.Trim().ToLowerInvariant() switch
        {
            "jellyfin" => ProtocolKind.Jellyfin,
            "subsonic" => ProtocolKind.Subsonic,
            _ => ProtocolKind.Unknown
        };
        if (protocol == ProtocolKind.Unknown)
            return await FailureAsync("library_index_identity_unsupported", "The linked backend type does not support library indexing.");
        if (protocol == ProtocolKind.Subsonic)
        {
            var credentialAvailable = payload.CredentialReferenceId.HasValue &&
                await db.SecretReferences.AsNoTracking().AnyAsync(secret =>
                    secret.Id == payload.CredentialReferenceId.Value &&
                    secret.UserId == identity.Id &&
                    secret.Purpose == BackendCredentialScope.SubsonicPurpose &&
                    secret.RevokedAt == null,
                    cancellationToken);
            if (!credentialAvailable)
                return await FailureAsync("library_index_credential_unavailable", "The linked Subsonic credential is unavailable.");
        }
        else if (payload.CredentialReferenceId.HasValue)
        {
            return DurableJobCompletion.Failure("library_index_payload_invalid", "Jellyfin library indexing does not accept a credential reference.");
        }
        var execution = LibraryIndexExecution.Create(identity, payload.CredentialReferenceId, context.Claim.CorrelationId, clock, cancellationToken);
        try
        {
            var started = clock.UtcNow;
            var result = await scanners.Resolve(protocol).ScanAsync(
                execution,
                new(payload.BackendLibraryId, payload.CredentialReferenceId, payload.PageSize, payload.OnlyIfChanged),
                cancellationToken);
            await FollowSongsAsync(execution, protocol, started, cancellationToken);
            await using var summaryDb = await factory.CreateDbContextAsync(cancellationToken);
            summaryDb.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = identity.Id,
                Category = "library-index",
                Action = "scan.completed",
                Outcome = "succeeded",
                CorrelationId = context.Claim.CorrelationId,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    payload.BackendLibraryId,
                    payload.BackendInstanceId,
                    result.Seen,
                    result.Indexed,
                    result.SkippedPathless,
                    result.SkippedMalformed,
                    result.Pages,
                    result.IndexedWithoutArtist
                }),
                CreatedAt = clock.UtcNow
            });
            await summaryDb.SaveChangesAsync(cancellationToken);
            return DurableJobCompletion.Success();
        }
        catch (BackendLibraryAccessException error)
        {
            return await FailureAsync(error.ErrorCode, error.Message, error.Retryable);
        }
        catch (UnauthorizedAccessException)
        {
            return await FailureAsync("library_index_access_denied", "The backend library is not available to this user.");
        }
        catch (BackendAccessMissingException)
        {
            return await FailureAsync(BackendAccessMissingException.Code, BackendAccessMissingException.MessageText);
        }
        catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
        {
            return await FailureAsync("library_index_access_denied", "The backend catalog is not available to this user.");
        }
        catch (HttpRequestException)
        {
            return await FailureAsync("library_index_backend_unavailable", "The backend catalog is temporarily unavailable.", true);
        }
        catch (InvalidOperationException)
        {
            return await FailureAsync("library_index_not_configured", "The backend catalog scanner is not configured.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await FailureAsync("library_index_backend_unavailable", "The backend catalog request timed out.", true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return await FailureAsync("library_index_handler_exception", $"The library scanner failed ({error.GetType().Name}).", true);
        }

        async Task<DurableJobCompletion> FailureAsync(string code, string message, bool retryable = false)
        {
            await _diagnostics.ReportAsync(context.Claim.OwnerUserId, payload, code, retryable, context.Claim.CorrelationId, cancellationToken);
            return retryable ? DurableJobCompletion.Retry(code, message) : DurableJobCompletion.Failure(code, message);
        }
    }

    // Songs that left the library since the last scan, and those that came back under another id.
    private async Task FollowSongsAsync(ProtocolExecutionContext execution, ProtocolKind protocol, DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        if (goneTracks != null)
        {
            // The listing is complete; a song it did not show is asked about. A server that cannot say leaves it.
            try { await goneTracks.SweepAsync(execution, started, cancellationToken); }
            catch (HttpRequestException) { }
        }
        if (fileCodes != null && libraryAccess != null)
        {
            // Before moved songs are looked for, since a code can tie the song under its new id to the recording it had.
            try { await fileCodes.RunAsync(execution, (await libraryAccess.ResolveAsync(execution, cancellationToken)).LibraryIds, cancellationToken); }
            catch (Exception error) when (error is IOException or DbUpdateException or System.Data.Common.DbException or InvalidOperationException) { }
        }
        if (movedTracks != null)
        {
            // Hearts and plays on a song the server now lists under a new id follow it there.
            try { await movedTracks.RunAsync(protocol, execution.BackendInstanceId, cancellationToken); }
            catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException or DbUpdateException ||
                error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            { }
        }
    }
}

internal static class LibraryIndexExecution
{
    internal static ProtocolExecutionContext Create(UserRecord identity, Guid? credentialReferenceId, string correlationId,
        IPlatformClock clock, CancellationToken cancellationToken) => new(
            Enum.Parse<ProtocolKind>(identity.BackendType, true), identity.BackendInstanceId, identity.BackendPrincipalId,
            new AllstarrPrincipal(identity.Id, identity.BackendType, identity.BackendInstanceId, identity.BackendPrincipalId, identity.DisplayName, identity.IsAdmin),
            correlationId, clock.UtcNow.AddMinutes(30), cancellationToken)
        {
            UseStoredBackendCredentials = true,
            BackendCredentialReferenceId = credentialReferenceId
        };
}

/// <summary>Keeps each linked user's durable audio index warm.</summary>
public sealed class LibraryIndexMaintenanceService(
    IDbContextFactory<AllstarrDbContext> factory,
    DurableJobQueue jobs,
    DurableStorageState storageState,
    IPlatformClock clock,
    ILogger<LibraryIndexMaintenanceService> logger, IBackendLibraryAccessResolver libraryAccess,
    LibraryIndexDiagnostics diagnostics, BackgroundTaskActivity? taskActivity = null,
    ILibraryIndexService? libraryIndex = null, LibraryIndexRefreshSignal? refreshSignal = null) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = LocalLibraryAvailability.RefreshInterval;
    // The saved index serves pages right after a restart, so its refresh waits for the first page loads.
    internal static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(3);
    // A sign-in asks for a refresh at once; several sign-ins together still refresh at most this often.
    internal static readonly TimeSpan SignInRefreshGap = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long the first refresh waits after a start. An empty index has no pages to serve, so a fresh installation
    /// indexes at once instead of showing no songs for minutes after setup.
    /// </summary>
    internal async Task<TimeSpan> FirstRunDelayAsync(CancellationToken cancellationToken)
    {
        if (storageState.GetSnapshot().Readiness != DurableStorageReadiness.Ready) return StartupGrace;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.LibraryTracks.AsNoTracking().AnyAsync(cancellationToken) ? StartupGrace : TimeSpan.Zero;
    }

    /// <summary>
    /// How long a sign-in's refresh waits after the pass that began at <paramref name="started"/>. While nothing is indexed
    /// yet it doesn't wait, so a fresh installation is indexed at the administrator's first sign-in.
    /// </summary>
    internal async Task<TimeSpan> SignInWaitAsync(DateTimeOffset started, CancellationToken cancellationToken)
    {
        var remaining = SignInRefreshGap - (clock.UtcNow - started);
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        try { return await FirstRunDelayAsync(cancellationToken) == TimeSpan.Zero ? TimeSpan.Zero : remaining; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug("The library index state could not be read for a sign-in refresh ({ExceptionType})", exception.GetType().Name);
            return remaining;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan firstDelay;
        try { firstDelay = await FirstRunDelayAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            logger.LogDebug("The library index state could not be read before the first refresh ({ExceptionType})", exception.GetType().Name);
            firstDelay = StartupGrace;
        }
        taskActivity?.Register("library-index", "Library index refresh", RefreshInterval, initialDelay: firstDelay);
        try { await Task.Delay(firstDelay, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            var started = clock.UtcNow;
            try
            {
                if (storageState.GetSnapshot().Readiness == DurableStorageReadiness.Ready)
                {
                    taskActivity?.Started("library-index");
                    await EnqueueStaleIndexesAsync(stoppingToken);
                    if (taskActivity != null) await taskActivity.CompletedAsync("library-index", true, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Durable backend audio index maintenance failed; it will retry");
                if (taskActivity != null) await taskActivity.CompletedAsync("library-index", false, stoppingToken);
            }

            try
            {
                if (refreshSignal == null) await Task.Delay(RefreshInterval, stoppingToken);
                else if (await refreshSignal.WaitAsync(RefreshInterval, stoppingToken) &&
                         await SignInWaitAsync(started, stoppingToken) is var wait && wait > TimeSpan.Zero)
                    await Task.Delay(wait, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    internal async Task<int> EnqueueStaleIndexesAsync(CancellationToken cancellationToken)
    {
        if (libraryIndex is LibraryIndexService concreteLibraryIndex)
        {
            var summary = await concreteLibraryIndex.ConsolidateJellyfinDuplicatesAsync(cancellationToken);
            if (summary.GroupsConsolidated > 0 || summary.RowsRemoved > 0 || summary.GroupsDeferred > 0)
                logger.LogInformation("Reconciled Jellyfin library index duplicates: {GroupsConsolidated} groups, {RowsRemoved} rows removed, {GroupsDeferred} groups deferred",
                    summary.GroupsConsolidated, summary.RowsRemoved, summary.GroupsDeferred);
        }
        await jobs.ReconcileLibraryIndexesAsync(cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var identities = await db.Users.AsNoTracking()
            .Where(identity => identity.Enabled && (identity.BackendType == "jellyfin" || identity.BackendType == "subsonic"))
            .OrderBy(identity => identity.Id)
            .ToListAsync(cancellationToken);
        var subsonicIdentityIds = identities.Where(identity => identity.BackendType == "subsonic")
            .Select(identity => identity.Id).ToArray();
        var credentialRows = await db.SecretReferences.AsNoTracking()
            .Where(secret => secret.UserId.HasValue &&
                subsonicIdentityIds.Contains(secret.UserId.Value) &&
                secret.Purpose == BackendCredentialScope.SubsonicPurpose && secret.RevokedAt == null)
            .OrderByDescending(secret => secret.UpdatedAt)
            .Select(secret => new { secret.Id, UserId = secret.UserId!.Value })
            .ToListAsync(cancellationToken);
        var credentials = credentialRows.GroupBy(secret => secret.UserId)
            .ToDictionary(group => group.Key, group => group.First().Id);
        var now = clock.UtcNow;
        var enqueued = 0;

        foreach (var identity in identities)
        {
            Guid? credentialReferenceId = null;
            if (identity.BackendType == "subsonic")
            {
                if (credentials.TryGetValue(identity.Id, out var credential)) credentialReferenceId = credential;
            }
            var payload = new LibraryIndexJobPayload(null, identity.BackendInstanceId, identity.BackendPrincipalId, credentialReferenceId, 200, OnlyIfChanged: true);
            var execution = LibraryIndexExecution.Create(identity, credentialReferenceId, "library-index-maintenance", clock, cancellationToken);
            var access = identity.BackendType == "subsonic" && !credentialReferenceId.HasValue
                ? new BackendLibraryAccess(false, [], "library_index_credential_unavailable")
                : await libraryAccess.ResolveAsync(execution, cancellationToken);
            if (!access.Succeeded || access.LibraryIds.Length == 0)
            {
                var failure = new BackendLibraryAccessException(access);
                await diagnostics.ReportAsync(identity.Id, payload, failure.ErrorCode, failure.Retryable,
                    execution.CorrelationId, cancellationToken);
                if (!failure.Retryable)
                    await jobs.CloseUnavailableLibraryIndexesAsync(identity.Id, payload, failure.ErrorCode, cancellationToken);
                continue;
            }
            var indexedTracks = db.LibraryTracks.AsNoTracking()
                .Where(track => track.Protocol == identity.BackendType &&
                    track.BackendInstanceId == identity.BackendInstanceId);
            indexedTracks = identity.BackendType == "subsonic"
                ? indexedTracks.Where(track => track.OwnerUserId == identity.Id)
                : indexedTracks.Where(track => access.LibraryIds.Contains(track.BackendLibraryId));
            var lastIndexedAt = await indexedTracks
                .MaxAsync(track => (DateTimeOffset?)track.IndexedAt, cancellationToken);
            if (lastIndexedAt.HasValue && now - lastIndexedAt.Value < RefreshInterval) continue;

            var generation = now.UtcTicks / RefreshInterval.Ticks;
            var result = await jobs.EnqueueLibraryIndexAsync(new DurableJobEnqueueRequest<LibraryIndexJobPayload>(
                "library.index",
                $"library-index:auto:{identity.Id:N}:{generation}",
                payload,
                identity.Id,
                CorrelationId: $"library-index-auto-{identity.Id:N}-{generation}"), cancellationToken);
            if (result.Created) enqueued++;
        }

        if (enqueued > 0) logger.LogInformation("Enqueued {Count} stale backend audio index jobs", enqueued);
        return enqueued;
    }
}

public static class BackendLibraryIndexingRegistration
{
    public static IServiceCollection AddBackendLibraryIndexing(this IServiceCollection services)
    {
        services.AddHttpClient(JellyfinLibraryCatalogScanner.HttpClientName);
        services.AddHttpClient(SubsonicLibraryCatalogScanner.HttpClientName);
        services.AddSingleton<IBackendLibraryCatalogScanner, JellyfinLibraryCatalogScanner>();
        services.AddSingleton<IBackendLibraryCatalogScanner, SubsonicLibraryCatalogScanner>();
        services.AddSingleton<BackendLibraryCatalogScannerResolver>();
        services.AddSingleton<LibraryGoneTracks>();
        services.AddSingleton<ILibraryListenerMarksBackend, allstarr.Services.Jellyfin.JellyfinListenerMarks>();
        services.AddSingleton<ILibraryListenerMarksBackend, allstarr.Services.Subsonic.SubsonicListenerMarks>();
        services.AddSingleton<allstarr.Services.Subsonic.SubsonicMediaProbe>();
        services.AddSingleton<LibraryMovedTracks>();
        services.AddSingleton<LibraryFileCodes>();
        services.AddSingleton<LibraryIndexDiagnostics>();
        services.AddSingleton<IDurableJobHandler, LibraryIndexJobHandler>();
        services.AddSingleton<LibraryIndexRefreshSignal>();
        services.AddHostedService<LibraryIndexMaintenanceService>();
        return services;
    }
}

/// <summary>
/// Asks the library index refresh to look again now, so a listener who just signed in is indexed at once. Requests made
/// while one is pending are merged.
/// </summary>
public sealed class LibraryIndexRefreshSignal
{
    private readonly SemaphoreSlim _requested = new(0, 1);

    public void Request()
    {
        try { _requested.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Waits for a request or the timeout; true when a request ended the wait.</summary>
    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _requested.WaitAsync(timeout, cancellationToken);
}
