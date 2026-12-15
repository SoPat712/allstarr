using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Models.Subsonic;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

public enum SearchLinkKind
{
    Song,
    Album,
    Artist,
    Playlist
}

/// <summary>A streaming service link typed or pasted into search: which service, what it points at, and its id there.</summary>
public sealed record SearchLink(string Service, SearchLinkKind Kind, string Id, string Url)
{
    private const int MaximumLength = 2048;

    public static SearchLink? Parse(string? query)
    {
        var text = query?.Trim().Trim('"', '\'', '<', '>');
        if (string.IsNullOrEmpty(text) || text.Length > MaximumLength || text.Any(char.IsWhiteSpace)) return null;
        if (text.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(text, UriKind.Absolute, out var spotifyUri) ? FromResource(PlaylistUrlResolver.ParseBuiltIn(spotifyUri, "spotify"), text) : null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort) return null;
        var host = uri.IdnHost.ToLowerInvariant();
        var service = host switch
        {
            "open.spotify.com" => "spotify",
            "music.apple.com" or "geo.music.apple.com" => ProviderIds.AppleMusicKit,
            "deezer.com" or "www.deezer.com" => "deezer",
            "qobuz.com" or "www.qobuz.com" or "play.qobuz.com" or "open.qobuz.com" => "qobuz",
            "tidal.com" or "www.tidal.com" or "listen.tidal.com" => "tidal",
            "music.youtube.com" or "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be" => "youtube",
            _ => null
        };
        if (service == null) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (service == "youtube") return ParseYouTube(uri, host, segments, text);
        // An artist link is the one kind the playlist importer has no use for, so it is read here.
        var artist = Array.FindIndex(segments, segment => segment == "artist");
        if (artist >= 0 && artist < segments.Length - 1)
        {
            var id = service is ProviderIds.AppleMusicKit or ProviderIds.Qobuz ? segments[^1] : segments[artist + 1];
            return Valid(id) ? new(service, SearchLinkKind.Artist, id, text) : null;
        }
        if (service == "tidal")
        {
            for (var index = 0; index < segments.Length - 1; index++)
            {
                var kind = KindOf(segments[index]);
                if (kind != null) return Valid(segments[index + 1]) && segments[index + 1].All(character =>
                    char.IsAsciiDigit(character) || kind == SearchLinkKind.Playlist && (char.IsAsciiHexDigit(character) || character == '-'))
                    ? new(service, kind.Value, segments[index + 1], text) : null;
            }
            return null;
        }
        uri = host == "geo.music.apple.com" ? new UriBuilder(uri) { Host = "music.apple.com" }.Uri : uri;
        return FromResource(PlaylistUrlResolver.ParseBuiltIn(uri, service), text);
    }

    private static SearchLink? ParseYouTube(Uri uri, string host, string[] segments, string text)
    {
        var query = QueryHelpers.ParseQuery(uri.Query);
        string? Single(string name) => query.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;
        if (host == "youtu.be")
            return segments.Length == 1 && VideoId(segments[0]) ? new("youtube", SearchLinkKind.Song, segments[0], text) : null;
        if (segments is ["watch"] && Single("v") is { } video)
            return VideoId(video) ? new("youtube", SearchLinkKind.Song, video, text) : null;
        if (segments is ["playlist"] && Single("list") is { } list)
            return Valid(list) ? new("youtube", list.StartsWith("OLAK5uy_", StringComparison.Ordinal)
                ? SearchLinkKind.Album : SearchLinkKind.Playlist, list, text) : null;
        if (host == "music.youtube.com" && segments is ["browse", var browse] && browse.StartsWith("MPREb_", StringComparison.Ordinal))
            return Valid(browse) ? new("youtube", SearchLinkKind.Album, browse, text) : null;
        if (segments is ["channel", var channel])
            return Valid(channel) ? new("youtube", SearchLinkKind.Artist, channel, text) : null;
        return null;
    }

    private static SearchLink? FromResource(ProviderExternalResourceId? resource, string url) => resource == null ? null :
        resource.ResourceKind switch
        {
            ProviderResourceKind.Track => new(resource.ProviderId, SearchLinkKind.Song, resource.Value, url),
            ProviderResourceKind.Album => new(resource.ProviderId, SearchLinkKind.Album, resource.Value, url),
            ProviderResourceKind.Playlist => new(resource.ProviderId, SearchLinkKind.Playlist, resource.Value, url),
            _ => null
        };

    private static SearchLinkKind? KindOf(string segment) => segment switch
    {
        "track" or "song" => SearchLinkKind.Song,
        "album" => SearchLinkKind.Album,
        "playlist" or "mix" => SearchLinkKind.Playlist,
        _ => null
    };

    private static bool VideoId(string value) => value.Length is > 0 and <= 64 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool Valid(string value) => value.Length is > 0 and <= 200 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
}

/// <summary>
/// What a link names, read from a service the household can read: the words search looks for and the facts that tell
/// the right row from the rest.
/// </summary>
public sealed record SearchLinkTarget(SearchLinkKind Kind, string Text, string? Title = null, string? Artist = null,
    string? Isrc = null, double? DurationSeconds = null);

/// <summary>
/// Turns a pasted streaming link into the thing it names. The link's own service is read when the household can read
/// it; otherwise the cross-service link chain finds the same song elsewhere. Search then looks for that song by its words
/// and keeps only the rows that are it: the same ISRC first, then the same title, main artist and length.
/// </summary>
public sealed class SearchLinkResolver(IProtocolProviderGateway providers, OdesliService? links = null,
    IApplicationCache? cache = null, ILogger<SearchLinkResolver>? logger = null, IProviderRegistry? registry = null,
    Routing.IProviderRouter? router = null, Settings.IEffectiveProviderPolicyResolver? policies = null,
    IDbContextFactory<Storage.AllstarrDbContext>? factory = null)
{
    /// <summary>
    /// The playlist a playlist link names, read as the playlist import reads it, so search can offer to add it. Null
    /// when no source the listener can use reads the link.
    /// </summary>
    public async Task<ExternalPlaylist?> PlaylistAsync(ProtocolExecutionContext context, SearchLink link, CancellationToken cancellationToken)
    {
        if (link.Kind != SearchLinkKind.Playlist || registry == null || router == null || factory == null ||
            context.Actor is not { EffectiveUserId: { } owner } actor) return null;
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var accounts = await db.ProviderAccounts.AsNoTracking().Where(item => item.Enabled &&
                (item.OwnerUserId == null || item.OwnerUserId == owner)).ToListAsync(cancellationToken);
            var preview = await new PlaylistUrlResolver(registry, router, policies)
                .PreviewAsync(link.Url, actor, accounts, context.CorrelationId, cancellationToken);
            return preview.Playlist == null ? null : ProtocolProviderGateway.Map(preview.Playlist);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug("Search link playlist read failed ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    private const double DurationTolerance = 3;

    public async Task<SearchLinkTarget?> ResolveAsync(ProtocolExecutionContext context, SearchLink link,
        CancellationToken cancellationToken)
    {
        if (link.Kind == SearchLinkKind.Playlist) return new(SearchLinkKind.Playlist, "");
        var key = $"search-link:v1:{link.Service}:{link.Kind}:{link.Id}";
        if (cache != null && await cache.GetAsync<SearchLinkTarget>(key) is { } cached) return cached;
        var target = link.Kind switch
        {
            SearchLinkKind.Song => await SongAsync(context, link, cancellationToken),
            SearchLinkKind.Album => await ReadAsync(context, link.Service, async provider =>
                await providers.GetAlbumAsync(context, provider, link.Id) is { } album && album.Title.Length > 0
                    ? new SearchLinkTarget(SearchLinkKind.Album, Words(album.Artist, album.Title), album.Title, album.Artist) : null,
                cancellationToken),
            SearchLinkKind.Artist => await ReadAsync(context, link.Service, async provider =>
                await providers.GetArtistAsync(context, provider, link.Id) is { Name.Length: > 0 } artist
                    ? new SearchLinkTarget(SearchLinkKind.Artist, artist.Name, Artist: artist.Name) : null,
                cancellationToken),
            _ => null
        };
        // A link names the same thing tomorrow; a link nobody could read is asked again next time.
        if (target != null && cache != null) await cache.SetAsync(key, target, TimeSpan.FromDays(1));
        return target;
    }

    private async Task<SearchLinkTarget?> SongAsync(ProtocolExecutionContext context, SearchLink link, CancellationToken cancellationToken)
    {
        var song = await ReadAsync(context, link.Service, provider => ReadSongAsync(context, provider, link.Id), cancellationToken);
        if (song == null && links != null && OdesliService.BuildTrackUrl(link.Service, link.Id) is { } url)
        {
            IReadOnlyDictionary<string, string> elsewhere;
            try { elsewhere = await links.GetTrackLinksAsync(url, cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger?.LogDebug("Search link lookup unavailable ({ErrorType})", error.GetType().Name);
                elsewhere = new Dictionary<string, string>();
            }
            foreach (var (service, id) in elsewhere.Where(item => item.Key != link.Service))
                if ((song = await ReadAsync(context, service, provider => ReadSongAsync(context, provider, id), cancellationToken)) != null)
                    break;
        }
        return song == null || song.Title.Length == 0 ? null : new(SearchLinkKind.Song, Words(song.Artist, song.Title), song.Title,
            song.Artist, song.Isrc, song.PreciseDuration?.TotalSeconds ?? song.Duration);
    }

    private async Task<Song?> ReadSongAsync(ProtocolExecutionContext context, string provider, string id) =>
        await providers.GetSongAsync(context, provider, id) ??
        await providers.GetPublicSongAsync(provider, id, context.CancellationToken);

    // The link's service under its own name first, then any source that reads the same service (an extension's copy of it).
    private async Task<T?> ReadAsync<T>(ProtocolExecutionContext context, string service, Func<string, Task<T?>> read,
        CancellationToken cancellationToken) where T : class
    {
        var readers = new[] { service }.Concat((providers.GetProviderOrder(ProviderCapabilityKind.Metadata) ?? [])
            .Where(provider => provider != service && OdesliService.NormalizeProviderId(provider) == service)).ToArray();
        foreach (var provider in readers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await read(provider) is { } found) return found;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger?.LogDebug("Search link read failed on {ProviderId} ({ErrorType})", provider, error.GetType().Name);
            }
        }
        return null;
    }

    private static string Words(string? artist, string title) =>
        string.Join(' ', new[] { FuzzyMatcher.SplitCredits(artist).FirstOrDefault(), title }.Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>Only the rows that are the linked thing: for a song the same ISRC first, then the same title, main artist and length.</summary>
    public static MusicSearchResult<TPayload> Keep<TPayload>(MusicSearchResult<TPayload> result, SearchLinkTarget target) => target.Kind switch
    {
        SearchLinkKind.Song => new(result.Songs.Select(entry => (Entry: entry, Rank: SongRank(entry, target)))
            .Where(item => item.Rank >= 0).OrderBy(item => item.Rank).ThenBy(item => item.Entry.Native == null)
            .Select(item => item.Entry).ToArray(), [], []),
        SearchLinkKind.Album => new([], result.Albums.Where(entry => entry.Playlist == null && SameAlbum(entry, target)).ToArray(), []),
        SearchLinkKind.Artist => new([], [], result.Artists.Where(entry => SameName(entry.Native?.Name ?? entry.Artist?.Name, target.Artist)).ToArray()),
        _ => new([], [], [])
    };

    /// <summary>The service rows of one answer that are the linked thing, for search that adds rows as answers arrive.</summary>
    public static allstarr.Models.Search.SearchResult Keep(allstarr.Models.Search.SearchResult result, SearchLinkTarget target) => new()
    {
        Songs = target.Kind == SearchLinkKind.Song
            ? result.Songs.Where(song => SongRank(new MusicSearchEntry<object> { Song = song }, target) >= 0).ToList() : [],
        Albums = target.Kind == SearchLinkKind.Album
            ? result.Albums.Where(album => SameAlbum(new MusicSearchEntry<object> { Album = album }, target)).ToList() : [],
        Artists = target.Kind == SearchLinkKind.Artist ? result.Artists.Where(artist => SameName(artist.Name, target.Artist)).ToList() : []
    };

    /// <summary>Whether a library row is the linked thing.</summary>
    public static bool Keeps<TPayload>(NativeMusicItem<TPayload> item, SearchLinkTarget target) => (item.Kind, target.Kind) switch
    {
        (MusicItemKind.Song, SearchLinkKind.Song) => SongFacts(item.Name, item.ArtistText, item.DurationSeconds, target),
        (MusicItemKind.Album, SearchLinkKind.Album) => SameAlbum(new MusicSearchEntry<TPayload> { Native = item }, target),
        (MusicItemKind.Artist, SearchLinkKind.Artist) => SameName(item.Name, target.Artist),
        _ => false
    };

    /// <summary>0 for the same ISRC, 1 for the same title, main artist and length, -1 for anything else.</summary>
    public static int SongRank<TPayload>(MusicSearchEntry<TPayload> entry, SearchLinkTarget target)
    {
        var isrc = entry.Song?.Isrc ?? entry.Origin?.Isrc;
        if (Isrc(isrc) is { } found && found == Isrc(target.Isrc)) return 0;
        var title = entry.Native?.Name ?? entry.Song?.Title;
        var artist = entry.Native?.ArtistText ?? entry.Song?.Artist;
        var duration = entry.Native?.DurationSeconds ?? entry.Song?.PreciseDuration?.TotalSeconds ?? entry.Song?.Duration;
        return SongFacts(title, artist, duration, target) ? 1 : -1;
    }

    public static bool SongFacts(string? title, string? artist, double? duration, SearchLinkTarget target) =>
        SameTitle(title, target.Title) && SameName(FuzzyMatcher.SplitCredits(artist).FirstOrDefault(),
            FuzzyMatcher.SplitCredits(target.Artist).FirstOrDefault()) &&
        (duration is not > 0 || target.DurationSeconds is not > 0 || Math.Abs(duration.Value - target.DurationSeconds.Value) <= DurationTolerance);

    private static bool SameAlbum<TPayload>(MusicSearchEntry<TPayload> entry, SearchLinkTarget target)
    {
        var title = entry.Native?.Name ?? entry.Album?.Title;
        var artist = entry.Native?.ArtistText ?? entry.Album?.Artist;
        var album = FuzzyMatcher.NormalizeAlbumForMatching(title);
        return album.Length > 0 && album == FuzzyMatcher.NormalizeAlbumForMatching(target.Title) &&
            SameName(FuzzyMatcher.SplitCredits(artist).FirstOrDefault(), FuzzyMatcher.SplitCredits(target.Artist).FirstOrDefault());
    }

    private static bool SameTitle(string? left, string? right)
    {
        var first = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(left ?? ""));
        return first.Length > 0 && first == FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(right ?? ""));
    }

    private static bool SameName(string? left, string? right)
    {
        var first = FuzzyMatcher.NormalizeForMatching(left ?? "");
        return first.Length > 0 && first == FuzzyMatcher.NormalizeForMatching(right ?? "");
    }

    private static string? Isrc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = new string(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return normalized.Length == 12 ? normalized : null;
    }
}
