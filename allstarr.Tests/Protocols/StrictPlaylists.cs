using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using Moq;

namespace allstarr.Tests;

/// <summary>A strict playlist reader whose playlists aren't kept in the media server, unless a test says so.</summary>
internal static class StrictPlaylists
{
    public static Mock<IPlaylistVirtualizationService> Create()
    {
        var playlists = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        playlists.Setup(item => item.TargetRevisionAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        return playlists;
    }
}
