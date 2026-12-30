namespace allstarr.Providers.MusicBrainz;

public sealed class MusicBrainzSettings
{
    // Source policy controls availability; accept older binders without retaining a second switch.
    public bool Enabled { get => true; set { } }
    public string SourceId { get; set; } = "musicbrainz";
    public string BaseUrl { get; set; } = "https://musicbrainz.org/ws/2";
    /// <summary>VideoLAN's copy of MusicBrainz, brought up to date once a day.</summary>
    public const string DefaultSecondBaseUrl = "https://mb.videolan.org/ws/2";
    /// <summary>
    /// A second server with the same catalog, asked alongside the first one; empty for none. The default only joins
    /// musicbrainz.org: whoever set up a server of their own chose where lookups go.
    /// </summary>
    public string? SecondBaseUrl { get; set; } = DefaultSecondBaseUrl;
    public int RateLimitMs { get; set; } = 1000;
    public string? AuthorizedUserAgentOverride { get; set; }
}
