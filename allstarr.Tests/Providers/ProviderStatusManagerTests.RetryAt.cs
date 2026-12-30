using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Providers;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProviderStatusManagerTests
{
    // An extension's catalog search refused every sample with an hour's wait. The check pauses the capability for that
    // hour, as real use does, and every status says when Allstarr uses it again; the time is gone once the pause ends.
    [Fact]
    public async Task ARateLimitedCheckSaysWhenAllstarrUsesTheCapabilityAgain()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var search = new Mock<IProviderMetadataCapability>();
        search.SetupGet(item => item.ProviderId).Returns("fixture-extension");
        search.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        search.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(
                new(ProviderErrorKind.RateLimited, TimeSpan.FromHours(1))));
        var registry = new ProviderRegistry([new ProviderRegistration(new ProviderDescriptor(
            "fixture-extension", "Fixture", "Fixture extension", ProviderOrigin.Extension, "1", "1.0",
            [new(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None, "1.0", ["searchTracks", "getTrack"], [])],
            new ProviderPermissionDescriptor(), entryPoint: "index.js"), [search.Object])]);
        var health = new ProviderRuntimeHealth(clock: clock);
        var manager = CreateManager(new Dictionary<string, string?>(), providerRegistry: registry, clock: clock, health: health);
        var back = clock.UtcNow.AddHours(1);

        var tested = await manager.TestAccountFreeProviderCapabilityAsync("fixture-extension", "metadata");

        Assert.Equal("rate-limited", tested.ReasonCode);
        Assert.Equal(back, tested.RetryAt);
        var shown = manager.GetAccountFreeStatus("fixture-extension", "metadata");
        Assert.Equal(back, shown.RetryAt);
        Assert.False(shown.CanAttempt);
        clock.UtcNow = back;
        Assert.Null(manager.GetAccountFreeStatus("fixture-extension", "metadata").RetryAt);
    }

    // Only a rate limit gives a time: a source paused after repeated failures says nothing about when it works again.
    [Fact]
    public void APauseForFailuresHasNoRetryTime()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var health = new ProviderRuntimeHealth(clock: clock);
        var manager = CreateManager(new Dictionary<string, string?>(), clock: clock, health: health);
        var key = ProviderRuntimeStatusKey.CreateAccountFree("deezer", "metadata");
        for (var index = 0; index < 3; index++) health.Record(key, null, false, 10, "transient-failure");

        var failing = manager.GetAccountFreeStatus("deezer", "metadata");
        Assert.True(failing.CircuitOpen);
        Assert.Null(failing.RetryAt);

        health.Record(key, null, false, 10, "rate-limited", retryAfter: TimeSpan.FromMinutes(20));
        Assert.Equal(clock.UtcNow.AddMinutes(20), manager.GetAccountFreeStatus("deezer", "metadata").RetryAt);
    }
}
