using allstarr.Core.Playback;

namespace allstarr.Services.Jellyfin;

public sealed class JellyfinPlaybackActivitySource(JellyfinSessionManager sessionManager) : IPlaybackActivitySource
{
    public IReadOnlyList<PlaybackActivityState> GetActivePlaybackStates(TimeSpan maxAge) => sessionManager.GetActivePlaybackStates(maxAge);
}
