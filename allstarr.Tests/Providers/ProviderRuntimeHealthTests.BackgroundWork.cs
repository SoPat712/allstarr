using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProviderRuntimeHealthTests
{
    [Theory]
    [InlineData(ProviderErrorKind.TransientFailure)]
    [InlineData(ProviderErrorKind.RateLimited)]
    public async Task MatchingThatFailsPausesTheCatalogForItselfButNotForListeners(ProviderErrorKind failure)
    {
        var store = Store();
        var context = Context();
        var catalog = Catalog(store, new(failure, failure == ProviderErrorKind.RateLimited ? TimeSpan.FromMinutes(5) : null));
        for (var song = 0; song < 3; song++) await catalog.LookupByIsrcAsync(context, new("USFIX0000001"));

        Assert.True(CatalogPaused(store));
        using (ProviderRequestPriority.SomebodyWaits())
        {
            Assert.False(CatalogPaused(store));
            // What matching ran into does not count against the listener's own reads either.
            await Catalog(store, new(ProviderErrorKind.TransientFailure)).LookupByIsrcAsync(context, new("USFIX0000001"));
            Assert.False(CatalogPaused(store));
        }
        Assert.True(CatalogPaused(store));
    }

    [Fact]
    public async Task ReadsListenersWaitForPauseAFailingCatalogForEveryoneAndMatchingNeverLengthensThat()
    {
        var store = Store();
        var context = Context();
        var catalog = Catalog(store, new(ProviderErrorKind.TransientFailure));
        using (ProviderRequestPriority.SomebodyWaits())
        {
            for (var song = 0; song < 3; song++) await catalog.LookupByIsrcAsync(context, new("USFIX0000001"));
            Assert.True(CatalogPaused(store));
        }
        Assert.True(CatalogPaused(store));
        var pause = store.GetPauseRemaining("deezer", _account, ProviderCapabilityKind.Metadata)!.Value;
        _clock.UtcNow += pause / 2;
        await catalog.LookupByIsrcAsync(context, new("USFIX0000001"));
        _clock.UtcNow += pause / 2;
        using (ProviderRequestPriority.SomebodyWaits()) Assert.False(CatalogPaused(store));
    }

    [Fact]
    public async Task ASignInMatchingFindsExpiredPausesTheCatalogForListenersToo()
    {
        var store = Store();
        await Catalog(store, new(ProviderErrorKind.Unauthorized)).LookupByIsrcAsync(Context(), new("USFIX0000001"));
        using (ProviderRequestPriority.SomebodyWaits()) Assert.True(CatalogPaused(store));
    }

    private bool CatalogPaused(ProviderRuntimeHealth store) =>
        store.GetRouteStatus("deezer", _account, ProviderCapabilityKind.Metadata).CircuitOpen;

    private static IProviderMetadataCapability Catalog(IProviderOutcomeObserver store, ProviderError error)
    {
        var catalog = new Mock<IProviderMetadataCapability>();
        catalog.SetupGet(item => item.ProviderId).Returns("deezer");
        catalog.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        catalog.Setup(item => item.LookupByIsrcAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderIsrcLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Failure(error));
        return ObservedProviderCapabilities.Wrap(catalog.Object, store);
    }
}
