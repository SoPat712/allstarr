namespace allstarr.Models.Settings;

public enum BackendType
{
    Subsonic,
    Jellyfin
}

public enum DownloadMode
{
    Track,
    Album
}

public enum ExplicitFilter
{
    All,
    ExplicitOnly,
    CleanOnly
}

public enum StorageMode
{
    Permanent,
    Cache
}

public abstract class MediaBackendSettings
{
    public DownloadMode DownloadMode { get; set; } = DownloadMode.Track;
    public StorageMode StorageMode { get; set; } = StorageMode.Cache;
    public int CacheDurationHours { get; set; } = 72;
    public bool EnableExternalPlaylists { get; set; } = true;
    public string PlaylistsDirectory { get; set; } = "playlists";
}

public sealed class SubsonicSettings : MediaBackendSettings
{
    public string? Url { get; set; }
}
