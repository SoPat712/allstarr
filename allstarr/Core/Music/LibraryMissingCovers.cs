using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Core.Artwork;
using allstarr.Providers.Contracts;
using allstarr.Core.Configuration;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace allstarr.Core.Music;

/// <param name="State">
/// <c>found</c>; <c>none</c> when no service has a picture for this album; <c>pending</c> when some didn't answer in time.
/// </param>
/// <param name="Title">The album the picture belongs to, as the service names it.</param>
/// <param name="FileName">What a media server expects the picture to be called in the album's folder.</param>
public sealed record CoverSuggestion(string State, string? Source = null, string? Title = null, string? Artist = null,
    int? Width = null, int? Height = null, int? Bytes = null, string? FileName = null, string? Revision = null);

/// <param name="Folder">Where the media server keeps the album, when it says.</param>
public sealed record AlbumWithoutCover(string Id, string Title, string Artist, string? Folder, CoverSuggestion? Suggestion = null);

public sealed record AlbumsWithoutCover(IReadOnlyList<AlbumWithoutCover> Albums, int Total);

/// <summary>
/// The library albums the media server has no picture for, and a cover suggested for one of them when an administrator
/// asks. A cover is only suggested: Allstarr writes pictures to albums it adds itself and has no way to put one on an
/// album that was already there, so the person saves it by hand.
/// </summary>
public sealed partial class LibraryMissingCovers(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver libraryAccess,
    IProtocolProviderGateway gateway, IHttpClientFactory clients, IOptions<JellyfinSettings> settings, ILogger<LibraryMissingCovers> logger,
    IProviderRegistry? registry = null) : IDisposable
{
    internal const int MaximumPage = 100;
    private const int ServerPage = 500;
    private const int MaximumBytes = 5 * 1024 * 1024;
    // Paging through the filter or a search reads one listing, not one per page.
    private static readonly TimeSpan ListedFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NothingKeptFor = TimeSpan.FromMinutes(10);
    private readonly MemoryCache listings = new(new MemoryCacheOptions { SizeLimit = 16 });
    private readonly MemoryCache covers = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });
    private readonly SemaphoreSlim listing = new(1);

    private sealed record KeptCover(CoverSuggestion Suggestion, byte[]? Bytes, string? ContentType);

    public void Dispose()
    {
        listings.Dispose();
        covers.Dispose();
        listing.Dispose();
    }

    public async Task<AlbumsWithoutCover> ListAsync(ProtocolExecutionContext execution, string? search, int offset, int limit, bool refresh = false)
    {
        var albums = await ListedAsync(execution, refresh);
        if (!string.IsNullOrWhiteSpace(search))
            albums = albums.Where(album => album.Title.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
                album.Artist.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        return new(albums.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, MaximumPage))
            .Select(album => album with { Suggestion = Kept(execution, album.Id)?.Suggestion }).ToArray(), albums.Length);
    }

    /// <summary>A cover for one listed album; null when the album isn't listed any more.</summary>
    public async Task<CoverSuggestion?> SuggestAsync(ProtocolExecutionContext execution, string albumId)
    {
        if ((await ListedAsync(execution, refresh: false)).FirstOrDefault(album => album.Id == albumId) is not { } album) return null;
        var known = Kept(execution, albumId);
        if (known?.Bytes != null) return known.Suggestion;
        // Asked again after nothing was found, the services are really asked again.
        var (cover, complete) = await FindAsync(known == null ? execution : execution with { RefreshSearch = true }, album);
        if (cover == null && !complete)
        {
            // What comes in late is kept by the search, so the next look can use it.
            covers.Remove(Key(execution, albumId));
            return new("pending");
        }
        var kept = cover ?? new(new("none"), null, null);
        covers.Set(Key(execution, albumId), kept, new MemoryCacheEntryOptions
        {
            Size = 1024 + (kept.Bytes?.Length ?? 0),
            AbsoluteExpirationRelativeToNow = kept.Bytes == null ? NothingKeptFor : KeptFor
        });
        return kept.Suggestion;
    }

    /// <summary>The picture that was suggested for an album, or null when it has to be asked for again.</summary>
    public (byte[] Bytes, string ContentType, string FileName)? Picture(ProtocolExecutionContext execution, string albumId) =>
        Administrator(execution) && Kept(execution, albumId) is { Bytes: { } bytes, ContentType: { } type } kept
            ? (bytes, type, kept.Suggestion.FileName!) : null;

    private async Task<(KeptCover? Cover, bool Complete)> FindAsync(ProtocolExecutionContext execution, AlbumWithoutCover album)
    {
        var token = execution.CancellationToken;
        var complete = true;
        // One quick source covers nearly everything; the rest are only asked when it comes up empty.
        foreach (var source in new[] { "deezer", null })
        {
            Album[] found;
            try
            {
                var answer = await gateway.SearchAsync(execution, $"{album.Artist} {album.Title}".Trim(), 0, 8, 0, source).WaitAsync(token);
                complete &= !answer.Incomplete;
                found = answer.Albums.Where(item => RecapArtworkReader.Credited(item.Artist, album.Artist) &&
                    !ProviderArtworkFallback.IsFallback(item.ExternalProvider, item.CoverArtUrl, "album")).ToArray();
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                logger.LogDebug("An album cover search failed ({ErrorType})", error.GetType().Name);
                // The quick source may simply be switched off; the search over all of them says what is missing.
                complete &= source != null;
                continue;
            }
            // The album itself first, then the same album in another edition; never one that only starts with its name.
            foreach (var item in found.Where(item => Name(item.Title) == Name(album.Title))
                         .Concat(found.Where(item => Name(item.Title) != Name(album.Title) && Edition(item.Title) == Edition(album.Title))).Take(3))
                if (await FetchAsync(item.CoverArtUrl, token) is { } bytes && Describe(item, bytes) is { } cover) return (cover, true);
        }
        return (null, complete);
    }

    private KeptCover? Describe(Album album, byte[] bytes)
    {
        if (!PromotionCover.IsCover(bytes)) return null;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        var jpeg = codec.EncodedFormat == SKEncodedImageFormat.Jpeg;
        var provider = album.ExternalProvider ?? "";
        var name = registry?.TryGet(provider, out var descriptor) == true ? descriptor!.DisplayName : provider;
        return new(new("found", name, album.Title, album.Artist, codec.Info.Width, codec.Info.Height, bytes.Length, jpeg ? "cover.jpg" : "cover.png",
            Convert.ToHexStringLower(SHA256.HashData(bytes))[..16]), bytes, jpeg ? "image/jpeg" : "image/png");
    }

    private async Task<byte[]?> FetchAsync(string? url, CancellationToken token)
    {
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(url, out var uri, out _) || uri == null) return null;
        try
        {
            using var response = await clients.CreateClient(OutboundRequestGuard.MetadataHttpClientName)
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes) return null;
            await response.Content.LoadIntoBufferAsync(MaximumBytes, token);
            return await response.Content.ReadAsByteArrayAsync(token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogDebug("An album cover could not be fetched ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    private static string Name(string title) => RecapArtworkReader.Key(title);
    private static string Edition(string title) => RecapArtworkReader.Key(EditionRegex().Replace(title, ""));

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*\b(deluxe|edition|expanded|anniversary|bonus|remaster(ed)?)\b[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex EditionRegex();

    private static (Guid, string) Key(ProtocolExecutionContext execution, string albumId) => (execution.Principal!.UserId, albumId);
    private KeptCover? Kept(ProtocolExecutionContext execution, string albumId) => covers.Get<KeptCover>(Key(execution, albumId));
    private static bool Administrator(ProtocolExecutionContext execution) => execution.Principal is { IsAdministrator: true };

    private async Task<AlbumWithoutCover[]> ListedAsync(ProtocolExecutionContext execution, bool refresh)
    {
        if (!Administrator(execution)) throw new UnauthorizedAccessException("Administrator access required.");
        var token = execution.CancellationToken;
        var user = execution.Principal!.UserId;
        if (!refresh && listings.TryGetValue(user, out AlbumWithoutCover[]? listed)) return listed!;
        var access = await libraryAccess.ResolveAsync(execution, token);
        if (!access.Succeeded) throw new BackendLibraryAccessException(access);
        await listing.WaitAsync(token);
        try
        {
            // Another page of the same visit may have read it while this one waited.
            if (!refresh && listings.TryGetValue(user, out listed)) return listed!;
            var albums = execution.Protocol == ProtocolKind.Jellyfin ? await FromJellyfinAsync(execution, access) : await FromIndexAsync(execution, access);
            return listings.Set(user, albums.OrderBy(album => album.Artist, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(album => album.Title, StringComparer.OrdinalIgnoreCase).ThenBy(album => album.Id, StringComparer.Ordinal).ToArray(),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = ListedFor });
        }
        finally { listing.Release(); }
    }

    // Jellyfin says which albums have a picture, in pages; one album is never asked about on its own.
    private async Task<IEnumerable<AlbumWithoutCover>> FromJellyfinAsync(ProtocolExecutionContext execution, BackendLibraryAccess access)
    {
        var (server, token) = (settings.Value, execution.CancellationToken);
        if (string.IsNullOrWhiteSpace(server.ApiKey)) throw new BackendAccessMissingException();
        if (string.IsNullOrWhiteSpace(server.Url)) throw new HttpRequestException("Jellyfin albums are not available.");
        using var client = clients.CreateClient(JellyfinLibraryCatalogScanner.HttpClientName);
        var albums = new Dictionary<string, AlbumWithoutCover>(StringComparer.Ordinal);
        foreach (var library in access.LibraryIds)
            for (var offset = 0; ;)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(server.Url.TrimEnd('/') + "/"),
                    $"Items?UserId={Uri.EscapeDataString(execution.VerifiedBackendPrincipalId)}&Recursive=true&IncludeItemTypes=MusicAlbum" +
                    $"&ParentId={Uri.EscapeDataString(library)}&StartIndex={offset}&Limit={ServerPage}&Fields=Path&EnableUserData=false&EnableImageTypes=Primary&ImageTypeLimit=1"));
                request.Headers.TryAddWithoutValidation("Authorization",
                    AuthHeaderHelper.CreateAuthHeader(server.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
                using var response = await client.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                var items = document.RootElement.TryGetProperty("Items", out var data) && data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().ToArray() : [];
                foreach (var item in items)
                    if (Text(item, "Id") is { } id && Text(item, "Name") is { } title &&
                        !(item.TryGetProperty("ImageTags", out var tags) && Text(tags, "Primary") != null))
                        albums.TryAdd(id, new(id, title, Text(item, "AlbumArtist") ?? Artists(item), Text(item, "Path")));
                offset += items.Length;
                if (items.Length < ServerPage) break;
            }
        return albums.Values;
    }

    // A Subsonic server names the picture of each song it has one for, and the library index keeps that name.
    private async Task<IEnumerable<AlbumWithoutCover>> FromIndexAsync(ProtocolExecutionContext execution, BackendLibraryAccess access)
    {
        var token = execution.CancellationToken;
        await using var db = await factory.CreateDbContextAsync(token);
        var songs = LibraryTrackAccess.Query(db, execution, access).Where(track => track.Album != null && track.Album != "");
        var without = (await songs.Where(track => track.CoverArtReference == null)
                .Select(track => new { track.BackendLibraryId, Album = track.Album!, track.AlbumArtist, track.Artist, track.FilePath }).ToArrayAsync(token))
            .GroupBy(track => (track.BackendLibraryId, track.Album, Folder: Folder(track.FilePath))).ToArray();
        // One song with a picture is enough for its album to show it.
        var covered = without.Length == 0 ? [] : (await songs.Where(track => track.CoverArtReference != null &&
                    songs.Any(bare => bare.CoverArtReference == null && bare.BackendLibraryId == track.BackendLibraryId && bare.Album == track.Album))
                .Select(track => new { track.BackendLibraryId, Album = track.Album!, track.FilePath }).ToArrayAsync(token))
            .Select(track => (track.BackendLibraryId, track.Album, Folder: Folder(track.FilePath))).ToHashSet();
        return without.Where(album => !covered.Contains(album.Key)).Select(album => new AlbumWithoutCover(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                new[] { album.Key.BackendLibraryId, album.Key.Album, album.Key.Folder }))))[..32],
            album.Key.Album, album.Select(track => track.AlbumArtist).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? album.First().Artist,
            album.Key.Folder.Length == 0 ? null : album.Key.Folder));
    }

    private static string Folder(string path) => path.LastIndexOfAny(['/', '\\']) is > 0 and var end ? path[..end] : "";
    private static string? Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
    private static string Artists(JsonElement item) => item.TryGetProperty("Artists", out var names) && names.ValueKind == JsonValueKind.Array
        ? string.Join(", ", names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString())) : "";
}
