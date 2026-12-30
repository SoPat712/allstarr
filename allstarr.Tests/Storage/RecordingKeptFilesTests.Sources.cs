using allstarr.Providers.Contracts;
using allstarr.Core.ManagedFiles;
using Moq;

namespace allstarr.Tests;

public sealed partial class RecordingKeptFilesTests
{
    // A kept song plays from its copy, so the listener is told the service the copy was downloaded from; a service that
    // cannot deliver audio is never that answer, and a recording with no kept copy has none.
    [Fact]
    public async Task KeptSourcesNameTheServiceTheCopyWasDownloadedFrom()
    {
        await Service().PublishAsync(Request());
        var unknown = Guid.CreateVersion7();

        var sources = await new KeptRecordingSources(factory, SourceRegistry(delivers: true)).FindAsync([recordingId, unknown], CancellationToken.None);
        Assert.Equal("deezer", Assert.Single(sources, pair => pair.Key == recordingId).Value);
        Assert.False(sources.ContainsKey(unknown));

        Assert.Empty(await new KeptRecordingSources(factory, SourceRegistry(delivers: false)).FindAsync([recordingId], CancellationToken.None));
    }

    private static IProviderRegistry SourceRegistry(bool delivers)
    {
        ProviderDescriptor? descriptor = new ProviderDescriptor("deezer", "Deezer", "Kept source fixture", ProviderOrigin.BuiltIn, "1", "1",
            [new ProviderCapabilityDescriptor(delivers ? ProviderCapabilityKind.Download : ProviderCapabilityKind.Playlist,
                ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1")],
            new ProviderPermissionDescriptor());
        var registry = new Mock<IProviderRegistry>();
        registry.Setup(item => item.TryGet("deezer", out descriptor)).Returns(true);
        registry.Setup(item => item.ResolveProviderId(It.IsAny<string>())).Returns((string id) => id);
        return registry.Object;
    }
}
