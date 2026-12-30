using allstarr.Core.Capabilities;

namespace allstarr.Core.Providers.Deezer;

public sealed partial class DeezerProvider
{
    public static ProviderRegistration CreateRegistration(
        IProviderMetadataCapability provider,
        IProviderPlaylistCapability playlists,
        IProviderDownloadCapability download,
        IProviderStreamingCapability streaming) => new(
        new ProviderDescriptor(
            StableProviderId,
            "Deezer",
            "Deezer catalog, playlists, streaming, and managed downloads.",
            ProviderOrigin.BuiltIn,
            sdkVersion: "1",
            compatibilityVersion: "1",
            capabilities:
            [
                new ProviderCapabilityDescriptor(
                    ProviderCapabilityKind.Metadata,
                    ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.None,
                    compatibilityVersion: "1",
                    hooks:
                    [
                        "searchTracks",
                        "getTrack",
                        "lookupByIsrc",
                        "searchAlbums",
                        "getAlbum",
                        "searchArtists",
                        "getArtist",
                        "getArtistAlbums",
                        "getArtistTracks"
                    ]),
                ProviderCapabilityDescriptor.WithAccount(ProviderCapabilityKind.Streaming, "getStreamLease", "probeStream"),
                ProviderCapabilityDescriptor.WithAccount(ProviderCapabilityKind.Download, "checkAvailability", "download"),
                ProviderCapabilityDescriptor.WithAccount(ProviderCapabilityKind.Playlist, "getUserPlaylists", "searchPlaylists", "getPlaylistTracks")
            ],
            permissions: new ProviderPermissionDescriptor(
                networkOrigins:
                [
                    new Uri("https://api.deezer.com/"),
                    new Uri("https://media.deezer.com/"),
                    new Uri("https://www.deezer.com/")
                ],
                cache: true)),
        [provider, playlists, download, streaming]);
}
