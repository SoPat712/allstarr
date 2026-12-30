using allstarr.Providers.Contracts;

namespace allstarr.Tests;

public sealed class ProviderNamesTests
{
    private static readonly ProviderRegistry Registry = new([new ProviderRegistration(new("sample-music", "Sample Music", "An extension",
        ProviderOrigin.Extension, "1", "1", [new(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Unavailable,
            ProviderAccountRequirement.None, "1", [], [])], new(), entryPoint: "index.js"))]);

    [Theory]
    [InlineData("sample-music", "Sample Music")]
    [InlineData("spotify", "Spotify")]
    [InlineData("apple-download", "Apple Music")]
    [InlineData("Last.fm", "Last.fm")]
    [InlineData("removed-extension", null)]
    [InlineData("not a provider id", null)]
    [InlineData(null, null)]
    public void AServiceHasOneNameEverywhere(string? id, string? name) => Assert.Equal(name, ProviderNames.Find(Registry, id));
}
