using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Providers.Deezer;
using allstarr.Core.Providers.Qobuz;

namespace allstarr.Tests;

public sealed class ProviderDownloadGuardsTests : IAsyncLifetime
{
    private static readonly Guid Account = Guid.Parse("4d7b2f60-8a3e-4c1d-9b5f-2e6a7c8d9e01");
    private SqliteTestDatabase database = null!;
    private ProviderDownloadGuards guards = null!;

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        guards = new ProviderDownloadGuards(new TestDbContextFactory(database.Options), new TestClock(new(2026, 12, 7, 18, 0, 0, TimeSpan.Zero)));
    }

    public async Task DisposeAsync() => await database.DisposeAsync();

    [Fact]
    public async Task AStoppedAccountStaysStoppedUntilItIsSignedInAgain()
    {
        await guards.StopAsync("qobuz", Account, 3, "Downloads from Qobuz are stopped.", default);

        Assert.Equal("Downloads from Qobuz are stopped.", (await guards.FindAsync("qobuz", Account, 3, default))?.Reason);
        Assert.Null(await guards.FindAsync("qobuz", Guid.NewGuid(), 3, default));
        // Signing in again moves the account's revision, which ends the stop.
        Assert.Null(await guards.FindAsync("qobuz", Account, 4, default));
        Assert.Empty(await guards.ListAsync(default));
    }

    [Fact]
    public async Task AnAdministratorCanResumeAStoppedAccount()
    {
        await guards.StopAsync("deezer", Account, 1, "Downloads from Deezer are stopped.", default);
        Assert.Single(await guards.ListAsync(default));

        Assert.True(await guards.ResumeAsync("deezer", Account, default));
        Assert.False(await guards.ResumeAsync("deezer", Account, default));
        Assert.Null(await guards.FindAsync("deezer", Account, 1, default));
    }

    [Theory]
    [InlineData(27, 27, true, new string[0], ProviderError.AccountPreviewsOnlyCode)]
    [InlineData(27, 27, true, new[] { "TrackRestrictedByPurchaseCredentials" }, null)]
    [InlineData(27, 5, false, new string[0], ProviderError.AccountLowerQualityCode)]
    [InlineData(27, 5, false, new[] { "FormatRestrictedByFormatAvailability" }, null)]
    [InlineData(5, 5, false, new string[0], null)]
    [InlineData(27, 6, false, new string[0], null)]
    public void QobuzTellsAnAccountThatLapsedFromATrackThatIsLimited(int asked, int returned, bool sample, string[] restrictions, string? code)
    {
        Assert.Equal(code, QobuzMediaClient.AccountDowngrade(asked, returned, sample, restrictions.ToHashSet())?.Code);
    }

    [Theory]
    [InlineData("FLAC", false, true, ProviderError.AccountLowerQualityCode)]
    [InlineData("FLAC", null, null, null)]
    [InlineData("FLAC", true, true, null)]
    [InlineData("MP3_320", true, false, ProviderError.AccountLowerQualityCode)]
    [InlineData("MP3_128", false, false, null)]
    public void DeezerStopsOnlyWhenTheAccountLostTheFormatItIsSetTo(string wanted, bool? lossless, bool? highQuality, string? code)
    {
        Assert.Equal(code, DeezerMediaClient.AccountDowngrade(wanted, lossless, highQuality)?.Code);
    }
}
