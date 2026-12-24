using allstarr.Core.Artwork;
using allstarr.Core.Operations;
using allstarr.Core.Intelligence;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Storage;
using allstarr.Core.Protocols;
using allstarr.Services.Jellyfin;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playback;

// Artist pictures come from the identities and covers in the listener's own plays.
public sealed class RecapArtworkReader(IProtocolProviderGateway gateway, IMediaAssetResolver media, IHttpClientFactory clients,
    IDbContextFactory<AllstarrDbContext>? factory = null, JellyfinProxyService? jellyfin = null,
    IBackendLibraryAccessResolver? libraryAccess = null, IHttpContextAccessor? http = null, TimeProvider? time = null) : IDisposable
{
    /// <summary>
    /// Part of every stats and Recap picture address. Raise it when what an address shows changes (a new picture order or
    /// size), so apps and browsers that keep pictures by address fetch the new one instead of a copy kept for days.
    /// </summary>
    internal const string AddressVersion = "2";

    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly SemaphoreSlim creditsGate = new(1, 1);
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(10);
    // A song or album cover is looked for by asking the services. One that none of them has is not asked for again for
    // half a day: asking every ten minutes found nothing new and kept the slower services in cool-down.
    private static readonly TimeSpan MissingCoverFor = TimeSpan.FromHours(12);

    internal DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();
    internal bool IsNegative(MediaAssetIdentity identity) => IsMissing(identity);

    /// <summary>
    /// Whether preparing this picture ahead of a visit would find nothing. An artist's library photo needs the listener's
    /// sign-in, which preparing doesn't have, so what it couldn't find says nothing to a visit.
    /// </summary>
    internal bool IsNegativeAhead(MediaAssetIdentity identity) => IsMissing(identity) || IsMissing(new Ahead(identity));

    private sealed record Ahead(MediaAssetIdentity Identity);
    private bool IsMissing(object key) => cache.TryGetValue(key, out DateTimeOffset until) && until > Now;

    private const int MaximumBytes = 8 * 1024 * 1024, MinimumBytes = 1024;

    /// <param name="backendHeaders">The listener's media server sign-in; omitted, the current request's headers are used.</param>
    public async Task<ResolvedMediaAsset?> ReadAsync(ProtocolExecutionContext protocol, string artist, string? title, string? album, CancellationToken token,
        string? libraryArtistId = null, IHeaderDictionary? backendHeaders = null)
    {
        try
        {
            return await ResolveAsync(protocol, artist, title, album, libraryArtistId, TimeSpan.FromSeconds(5),
                    backendHeaders ?? Copy(http?.HttpContext?.Request.Headers))
                .WaitAsync(TimeSpan.FromSeconds(5), time ?? TimeProvider.System, token);
        }
        catch (TimeoutException) { return null; }
    }

    internal Task<ResolvedMediaAsset?> PrepareAsync(ProtocolExecutionContext protocol, string artist, string? title, string? album,
        CancellationToken token, string? libraryArtistId = null) =>
        ResolveAsync(protocol, artist, title, album, libraryArtistId, TimeSpan.FromSeconds(30), Copy(http?.HttpContext?.Request.Headers), token);

    // A lookup can outlive its request, whose headers are then reused for another request, so they are copied up front.
    private static HeaderDictionary? Copy(IHeaderDictionary? headers) =>
        headers == null ? null : new HeaderDictionary(headers.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase));

    private async Task<ResolvedMediaAsset?> ResolveAsync(ProtocolExecutionContext protocol, string artist, string? title, string? album,
        string? libraryArtistId, TimeSpan budget, IHeaderDictionary? headers, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(artist) || artist.Length > 500 || title?.Length > 500 || album?.Length > 500 || libraryArtistId?.Length > 500)
            throw new ArgumentException("The artwork request is invalid.");
        var identity = Identity(protocol.RequireActor().EffectiveUserId, artist, title, album, libraryArtistId);
        var ahead = headers == null && title == null && album == null;
        if (ahead ? IsNegativeAhead(identity) : IsNegative(identity)) return null;
        var empty = false;
        var asset = await media.ResolveAsync(identity, async _ =>
        {
            // The media resolver shares this fetch; an image loader disconnecting must not cancel other waiters.
            var clock = time ?? TimeProvider.System;
            using var timeout = new CancellationTokenSource(budget, clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            var deadline = clock.GetUtcNow().Add(budget);
            if (protocol.Deadline < deadline) deadline = protocol.Deadline;
            var context = new ProtocolExecutionContext(protocol.Protocol, protocol.BackendInstanceId, protocol.VerifiedBackendPrincipalId,
                protocol.Principal, protocol.CorrelationId, deadline, stop.Token, protocol.Client)
            {
                Policy = protocol.Policy,
                IsReadOnly = protocol.IsReadOnly,
                RequestedItemId = protocol.RequestedItemId,
                UseStoredBackendCredentials = protocol.UseStoredBackendCredentials,
                BackendCredentialReferenceId = protocol.BackendCredentialReferenceId
            };
            try
            {
                // Some providers do work before returning a task; that must stay inside the wait budget too.
                var work = Task.Run(() => ReadSourceAsync(context, artist, title, album, libraryArtistId, headers, context.CancellationToken), stop.Token);
                var source = title == null && album == null ? await work : await work.WaitAsync(stop.Token);
                empty = source == null || source.Bytes.Length < MinimumBytes;
                return source;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return null; }
        }, MaximumBytes, CancellationToken.None);
        token.ThrowIfCancellationRequested();
        // Some sources hold a blank picture for an artist; use the placeholder instead.
        if (asset is { Bytes.Length: >= MinimumBytes }) return asset;
        if (empty || asset != null)
        {
            var missingFor = title == null && album == null && !ahead ? KeptFor : MissingCoverFor;
            cache.Set(ahead ? new Ahead(identity) : (object)identity, Now + missingFor,
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = missingFor });
        }
        return null;
    }

    public void Dispose() { cache.Dispose(); creditsGate.Dispose(); }

    internal static MediaAssetIdentity Identity(Guid? owner, string artist, string? title, string? album, string? libraryArtistId)
    {
        var kind = title != null ? "recap-song" : album != null ? "recap-album" : "recap-artist-photo";
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Key(artist)}|{Key(title)}|{Key(album)}|{libraryArtistId}")));
        // Apps show an artist as a large round photo; covers stay at the size of a list row.
        return new(owner, null, "recap", kind, id, Width: kind == "recap-artist-photo" ? 384 : 192);
    }

    private async Task<MediaAssetSource?> ReadSourceAsync(ProtocolExecutionContext protocol, string artist, string? title, string? album,
        string? libraryArtistId, IHeaderDictionary? headers, CancellationToken token) => title == null && album == null
        ? await ArtistAsync(protocol, artist, libraryArtistId, headers, token)
        : await FetchAsync(await FindAsync(protocol, artist, title, album), token);

    private async Task<MediaAssetSource?> ArtistAsync(ProtocolExecutionContext protocol, string artist, string? requestedId,
        IHeaderDictionary? headers, CancellationToken token)
    {
        // A named library artist's own photo needs nothing from the listening history.
        if (requestedId != null && await LibraryArtistPhotoAsync(protocol, requestedId, headers, token) is { } photo) return photo;
        if (factory == null) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var scope = new allstarr.Core.Intelligence.IntelligenceScope(protocol.Principal!.UserId, protocol.Protocol.ToString().ToLowerInvariant(), protocol.BackendInstanceId);
        var stamp = await db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == scope.OwnerUserId)
            .GroupBy(item => item.OwnerUserId).Select(group => new
            { Plays = group.LongCount(), Finished = group.LongCount(item => item.State == ListeningEventState.Completed) }).SingleOrDefaultAsync(token);
        // Credits read without the listener's sign-in miss their library artists, so they are kept apart.
        var key = (scope, stamp?.Plays ?? 0, stamp?.Finished ?? 0, headers != null);
        ListeningArtist[] all;
        await creditsGate.WaitAsync(token);
        try
        {
            if (!cache.TryGetValue(key, out ListeningArtist[]? saved))
            {
                saved = (await ListeningStatsService.ArtistCreditsAsync(db, scope, ListeningStatsService.CountedPlays(db, scope), token,
                    jellyfin, libraryAccess, headers)).Values.SelectMany(items => items).ToArray();
                token.ThrowIfCancellationRequested();
                cache.Set(key, saved, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = KeptFor });
            }
            all = saved!;
        }
        finally { creditsGate.Release(); }
        var credits = all.Where(item => item.Name.Equals(artist, StringComparison.OrdinalIgnoreCase)).ToArray();
        var ids = credits.Select(item => item.Id).OfType<string>().Where(id => !id.StartsWith("ext-", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (requestedId == null && ids.Length == 1 && await LibraryArtistPhotoAsync(protocol, ids[0], headers, token) is { } credited) return credited;
        // A service's photo of the artist reads better than one of their album covers, which may be a duet's.
        if (await ServiceArtistPhotoAsync(protocol, artist, token) is { } servicePhoto) return servicePhoto;
        foreach (var credit in credits.DistinctBy(item => (item.LibraryCover, item.CoverUrl)))
        {
            token.ThrowIfCancellationRequested();
            if (jellyfin != null && credit.LibraryCover is { } cover)
            {
                var image = await jellyfin.GetImageAsync(cover, clientHeaders: headers).WaitAsync(token);
                if (image.Body is { Length: >= MinimumBytes } && image.ContentType != null) return new(image.Body, image.ContentType);
            }
            if (await FetchAsync(credit.CoverUrl, token) is { } asset) return asset;
        }
        return null;
    }

    // The artist's Primary image, when the listener's media server shows this artist and has one.
    private async Task<MediaAssetSource?> LibraryArtistPhotoAsync(ProtocolExecutionContext protocol, string artistId, IHeaderDictionary? headers,
        CancellationToken token)
    {
        if (jellyfin == null || protocol.Protocol != ProtocolKind.Jellyfin) return null;
        var (body, status) = await jellyfin.GetJsonAsync(JellyfinItemRoutes.Item(protocol.VerifiedBackendPrincipalId, artistId),
            clientHeaders: headers, cancellationToken: token);
        using (body)
        {
            if (status != 200 || body == null || !body.RootElement.TryGetProperty("Id", out var id) || id.GetString() != artistId ||
                !body.RootElement.TryGetProperty("Type", out var type) || type.GetString() != "MusicArtist" ||
                !body.RootElement.TryGetProperty("ImageTags", out var tags) || !tags.TryGetProperty("Primary", out var primary))
                return null;
            var image = await jellyfin.GetImageAsync(artistId, imageTag: primary.GetString(), clientHeaders: headers).WaitAsync(token);
            return image.Body is { Length: >= MinimumBytes } && image.ContentType != null ? new(image.Body, image.ContentType) : null;
        }
    }

    // The photo a service has for an artist of exactly this name: one quick source first, the rest only when it has none.
    private async Task<MediaAssetSource?> ServiceArtistPhotoAsync(ProtocolExecutionContext protocol, string artist, CancellationToken token)
    {
        foreach (var source in new[] { "deezer", null })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var found = await gateway.SearchAsync(protocol, artist, 0, 0, 5, source).WaitAsync(token);
                var url = found.Artists.Where(item => Key(item.Name) == Key(artist)).Select(item => item.ImageUrl).FirstOrDefault(Usable);
                if (url != null && await FetchAsync(url, token) is { Bytes.Length: >= MinimumBytes } photo) return photo;
            }
            // A service that can't answer leaves the album covers to try.
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
        }
        return null;
    }

    private async Task<MediaAssetSource?> FetchAsync(string? url, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(url, out var uri, out _) || uri == null) return null;
        using var response = await clients.CreateClient(OutboundRequestGuard.MetadataHttpClientName).GetAsync(uri, token);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true ||
            response.Content.Headers.ContentLength > MaximumBytes) return null;
        await response.Content.LoadIntoBufferAsync(MaximumBytes, token);
        return new(await response.Content.ReadAsByteArrayAsync(token), contentType);
    }

    private async Task<string?> FindAsync(ProtocolExecutionContext protocol, string artist, string? title, string? album)
    {
        // One quick source covers nearly everything; the rest are only asked when it comes up empty.
        foreach (var source in new[] { "deezer", null })
        {
            var query = title != null ? $"{artist} {title}" : $"{artist} {album}";
            protocol.CancellationToken.ThrowIfCancellationRequested();
            var found = await gateway.SearchAsync(protocol, query, title != null ? 8 : 0, title == null ? 8 : 0, 0, source)
                .WaitAsync(protocol.CancellationToken);
            protocol.CancellationToken.ThrowIfCancellationRequested();
            var url = title != null
                ? found.Songs.Where(song => Credited(song.Artist, artist) && Close(song.Title, title)).Select(song => song.CoverArtUrlLarge ?? song.CoverArtUrl).FirstOrDefault(Usable)
                : found.Albums.Where(item => Credited(item.Artist, artist) && Close(item.Title, album!)).Select(item => item.CoverArtUrl).FirstOrDefault(Usable);
            if (url != null) return url;
        }
        return null;
    }

    private static bool Usable(string? url) => !string.IsNullOrWhiteSpace(url);
    internal static bool Credited(string? credit, string artist) => Key(credit) == Key(artist) ||
        FuzzyMatcher.SplitCredits(credit).Any(name => Key(name) == Key(artist)) || FuzzyMatcher.SplitCredits(artist).Any(name => Key(name) == Key(credit));
    private static bool Close(string? found, string wanted)
    {
        var (left, right) = (Key(found), Key(wanted));
        return left.Length > 0 && right.Length > 0 && (left == right || left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal));
    }
    internal static string Key(string? value) => new((value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
