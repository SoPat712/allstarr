namespace allstarr.Models.Domain;

public sealed class Song
{
    internal Song Copy() => (Song)MemberwiseClone();

    public string Id { get; set; } = string.Empty;
    public Guid? CanonicalRecordingId { get; set; }
    public string? OriginalItemId { get; set; }
    public string? TasteReason { get; set; }

    internal Song WithTasteReason(string? reason)
    {
        var copy = (Song)MemberwiseClone();
        copy.TasteReason = reason;
        return copy;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public List<allstarr.Core.Capabilities.ProviderExternalResourceId> SearchRoutes { get; set; } = [];

    public string Title { get; set; } = string.Empty;
    public List<string> AlternateTitles { get; set; } = [];
    public bool IsBestVersion { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string? ArtistId { get; set; }

    public List<string> Artists { get; set; } = [];
    public List<string> ArtistAliases { get; set; } = [];

    // Index-matched with Artists.
    public List<string> ArtistIds { get; set; } = [];

    public string Album { get; set; } = string.Empty;
    public string? AlbumId { get; set; }
    public int? Duration { get; set; } // In seconds
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan? PreciseDuration { get; set; }
    public int? Bitrate { get; set; } // In bits per second
    public long? Size { get; set; }
    public string? Container { get; set; }
    public string? Codec { get; set; }
    public int? SampleRate { get; set; }
    public int? BitDepth { get; set; }
    public int? Channels { get; set; }
    public int? Track { get; set; }
    public int? DiscNumber { get; set; }
    public int? TotalTracks { get; set; }
    public int? TotalDiscs { get; set; }
    public string? Upc { get; set; }
    public string? MusicalKey { get; set; }
    public string? Notes { get; set; }
    public allstarr.Core.Capabilities.ProviderReplayGain? ReplayGain { get; set; }
    /// <summary>Where the song fades in and out, measured from a complete copy Allstarr read.</summary>
    public allstarr.Core.Music.TrackTransitions? Transitions { get; set; }
    public List<string> Genres { get; set; } = [];
    public int? Year { get; set; }
    public string? Genre { get; set; }
    public string? CoverArtUrl { get; set; }

    public string? CoverArtUrlLarge { get; set; }
    public int? Bpm { get; set; }
    public string? Isrc { get; set; }
    public string? SpotifyId { get; set; }
    public string? ReleaseDate { get; set; }
    public string? AlbumArtist { get; set; }
    public List<Artist> AlbumArtists { get; set; } = [];
    public Dictionary<string, string> ProviderIds { get; set; } = [];
    public string? Composer { get; set; }
    public string? Label { get; set; }
    public string? Copyright { get; set; }
    public List<string> Contributors { get; set; } = [];
    public bool IsLocal { get; set; }
    public string? ExternalProvider { get; set; }
    public string? ExternalId { get; set; }
    public string? LocalPath { get; set; }

    // Deezer: 0 clean, 1 explicit, 2 unknown, 3 edited, 6/7 no advice.
    public int? ExplicitContentLyrics { get; set; }

    // Preserves the complete local Jellyfin object across cache round-trips.
    public Dictionary<string, object?>? JellyfinMetadata { get; set; }
}
