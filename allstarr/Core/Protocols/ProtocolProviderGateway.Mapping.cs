using allstarr.Core.Artwork;
using allstarr.Core.Music;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Core.ManagedFiles;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    internal static Song Map(ProviderTrackMetadata item)
    {
        var artists = item.Artists.Select(artist => artist.Name).ToList();
        return new Song
        {
            Id = ProtocolItemId(item.Id),
            ExternalProvider = PublicProviderId(item.Id),
            ExternalId = item.Id.Value,
            Title = item.Title,
            AlternateTitles = item.AlternateTitles.ToList(),
            IsBestVersion = item.IsBestVersion,
            Artist = artists.FirstOrDefault() ?? string.Empty,
            Artists = artists,
            ArtistId = item.Artists.FirstOrDefault()?.ArtistId is { } primaryArtist
                ? ProtocolItemId(primaryArtist)
                : null,
            ArtistIds = item.Artists
                .Select(artist => artist.ArtistId is { } artistId ? ProtocolItemId(artistId) : string.Empty)
                .ToList(),
            Album = item.AlbumTitle ?? string.Empty,
            AlbumId = item.AlbumId is { } albumId ? ProtocolItemId(albumId) : null,
            Duration = item.Duration.HasValue ? (int)item.Duration.Value.TotalSeconds : null,
            PreciseDuration = item.Duration,
            Bitrate = item.Media?.Bitrate ?? item.Bitrate,
            Size = item.Size,
            Container = item.Media?.Container,
            Codec = item.Media?.Codec,
            SampleRate = item.Media?.SampleRate,
            BitDepth = item.Media?.BitDepth,
            Channels = item.Media?.Channels,
            TotalDiscs = item.TotalDiscs,
            Upc = item.Upc,
            MusicalKey = item.MusicalKey,
            Notes = item.Notes,
            ReplayGain = item.ReplayGain,
            Genres = item.Genres.ToList(),
            Isrc = item.Isrc,
            CoverArtUrl = item.Artwork?.PublicUri?.ToString() ?? ProviderArtworkFallback.CoverPath(item.Id.ProviderId),
            CoverArtUrlLarge = item.Artwork?.PublicUri?.ToString() ?? ProviderArtworkFallback.CoverPath(item.Id.ProviderId),
            Track = item.TrackNumber,
            DiscNumber = item.DiscNumber,
            TotalTracks = item.TotalTracks,
            Year = item.Year,
            Genre = item.Genre,
            Bpm = item.Bpm,
            SpotifyId = item.SpotifyId,
            ReleaseDate = item.ReleaseDate,
            AlbumArtist = item.AlbumArtist,
            AlbumArtists = item.AlbumArtists.Select(artist => artist.ArtistId is { } artistId
                ? Map(new ProviderArtistMetadata(artistId, artist.Name))
                : new Artist { Name = artist.Name }).ToList(),
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.Ordinal),
            Composer = item.Composer,
            Label = item.Label,
            Copyright = item.Copyright,
            Contributors = item.Contributors.ToList(),
            ExplicitContentLyrics = item.ExplicitContentLyrics ?? (item.IsExplicit switch
            {
                true => 1,
                false => 0,
                null => null
            }),
            IsLocal = false
        };
    }

    internal static Album Map(ProviderAlbumMetadata item)
    {
        var artists = item.Artists.Select(artist => artist.ArtistId is { } creditId
            ? Map(new ProviderArtistMetadata(creditId, artist.Name))
            : new Artist { Name = artist.Name }).ToList();
        var songs = item.Tracks.Select(Map).ToList();
        foreach (var song in songs)
        {
            song.AlbumId ??= ProtocolItemId(item.Id);
            if (string.IsNullOrWhiteSpace(song.Album))
                song.Album = item.Title;
            song.ReleaseDate ??= item.ReleaseDate;
            if (song.Year is null or <= 0) song.Year = item.Year ?? ReleaseYear(item.ReleaseDate);
            song.TotalTracks ??= item.TrackCount;
            if (string.IsNullOrWhiteSpace(song.AlbumArtist))
                song.AlbumArtist = item.Artists.FirstOrDefault()?.Name;
            if (song.AlbumArtists.Count == 0)
                song.AlbumArtists = artists.ToList();
        }

        return new Album
        {
            Id = ProtocolItemId(item.Id),
            ExternalProvider = PublicProviderId(item.Id),
            ExternalId = item.Id.Value,
            Title = item.Title,
            Artist = item.Artists.FirstOrDefault()?.Name ?? string.Empty,
            ArtistId = item.Artists.FirstOrDefault()?.ArtistId is { } artistId
                ? ProtocolItemId(artistId)
                : null,
            Artists = artists,
            Label = item.Label,
            IsExplicit = item.IsExplicit,
            Upc = item.Upc,
            Edition = item.Edition,
            ReleaseType = item.ReleaseType,
            ExclusionReason = item.ExclusionReason,
            Notes = item.Notes,
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.Ordinal),
            LastFmUrl = item.LastFmUrl,
            SongCount = item.TrackCount is > 0 ? item.TrackCount : null,
            CoverArtUrl = item.Artwork?.PublicUri?.ToString() ?? ProviderArtworkFallback.CoverPath(item.Id.ProviderId),
            Year = item.Year,
            ReleaseDate = item.ReleaseDate,
            Genre = item.Genre,
            Songs = songs,
            IsLocal = false
        };
    }

    internal static Artist Map(ProviderArtistMetadata item) => new()
    {
        Id = ProtocolItemId(item.Id),
        ExternalProvider = PublicProviderId(item.Id),
        ExternalId = item.Id.Value,
        Name = item.Name,
        Genres = item.Genres.ToList(),
        Biography = item.Biography,
        ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.Ordinal),
        LastFmUrl = item.LastFmUrl,
        ImageUrl = item.Artwork?.PublicUri?.ToString(),
        IsLocal = false
    };

    private static string PublicProviderId(ProviderExternalResourceId id) =>
        id.ProviderId == ProviderIds.AppleMusicKit && !allstarr.Core.Providers.AppleMusicKit.AppleMusicKitMetadataCapabilityAdapter.IsLibrary(id.Value)
            ? ProviderIds.AppleDownload : id.ProviderId;

    private static int? ReleaseYear(string? date) =>
        date?.Length >= 4 && int.TryParse(date[..4], out var year) && year > 0 ? year : null;

    internal static string ProtocolItemId(ProviderExternalResourceId id) =>
        $"ext-{PublicProviderId(id)}-{id.ResourceKind switch
        {
            ProviderResourceKind.Track => "song",
            ProviderResourceKind.Album => "album",
            ProviderResourceKind.Artist => "artist",
            ProviderResourceKind.Playlist => "playlist",
            _ => throw new ArgumentOutOfRangeException(nameof(id), id.ResourceKind, "Unsupported protocol resource kind.")
        }}-{id.Value}";

    internal static ExternalPlaylist Map(ProviderPlaylistSummary item) => new()
    {
        Id = ProtocolItemId(item.Id),
        Provider = PublicProviderId(item.Id),
        ExternalId = item.Id.Value,
        Name = item.Name,
        Description = item.Description,
        CuratorName = item.Owner.DisplayName,
        TrackCount = item.TrackCount ?? 0,
        Duration = item.DurationSeconds ?? 0,
        CoverUrl = item.Artwork?.PublicUri?.ToString(),
        CreatedDate = item.CreatedDate
    };
}
