namespace allstarr.Models.Settings;

public sealed class PlaybackSettings
{
    public bool LastFmSimilarEnabled { get; set; } = true;
    public bool ListenBrainzSimilarEnabled { get; set; } = true;
    public bool DeezerSimilarEnabled { get; set; } = true;
}
