using allstarr.Core.Artwork;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Services.Local;
using CsCheck;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace allstarr.Tests.PropertyBased;

/// <summary>Provider ids a song, link or stored row can carry, resolved through the registry the host builds.</summary>
public sealed class ProviderIdProperties(ProviderIdProperties.HostFixture host) : IClassFixture<ProviderIdProperties.HostFixture>
{
    // Every spelling the code base writes into a song, a link or a stored row, or accepts from older data: the
    // registered ids, their compatibility aliases, older Apple spellings and the SpotiFLAC ids the icon table names.
    private static readonly string[] CodeSpellings =
    [
        "apple-musickit", "apple-download", "applemusic", "apple-music", "apple_music", "deezer", "qobuz", "spotify",
        "allstarr", "artistgrid", "monochrome", "charts", "lastfm", "listenbrainz", "musixmatch", "spicylyrics",
        "lrclib", "jellyfin", "local", "native", "external", "unknown", "spotiflac-apple-music", "spotiflac-spotify-web",
        "spotiflac-deezer", "spotiflac-ytmusic-spotiflac", "spotiflac-tidal-web", "spotiflac-soundcloud",
        "spotiflac-amazon", "spotiflac-qobuz-web", "spotiflac-jiosaavn", "youtube", "ytmusic", "tidal", "amazon"
    ];

    private IProviderRegistry Registry => host.Registry;

    private Gen<string> Spellings => Gen.OneOf(CodeSpellings.Concat(Registry.Providers.Select(provider => provider.Id)).ToArray());

    // The ways a stored or client-sent id differs from the canonical spelling.
    private Gen<string> Variants => Gen.Frequency<string>(
        (6, Spellings),
        (2, Spellings.Select(value => value.ToUpperInvariant())),
        (2, Spellings.Select(value => $" {value} ")),
        (1, Spellings.Select(value => value.Replace('-', '_'))),
        (1, MusicText.AnyText),
        (1, MusicText.Name));

    [Fact]
    public void Resolution_NeverThrowsAndIsStable()
    {
        Variants.Sample(value =>
        {
            var resolved = Registry.ResolveProviderId(value);
            Assert.Equal(resolved, Registry.ResolveProviderId(resolved));
            Assert.True(resolved == value || Registry.Providers.Any(provider => provider.Id == resolved), resolved);
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void AppleSpellings_AgreeAcrossTheRegistryStatusKeysAndAppleClient()
    {
        Assert.True(Registry.TryGet(AppleMusicClient.ProviderId, out _));
        Variants.Sample(value =>
        {
            var apple = AppleMusicClient.NormalizeProviderId(value);
            var status = ProviderRuntimeStatusKey.CreateAccountFree(value, "metadata").Provider;
            Assert.Equal(Registry.ResolveProviderId(apple), Registry.ResolveProviderId(status));
            var spelling = value.Trim().ToLowerInvariant();
            if (apple == AppleMusicClient.ProviderId && IsProviderId(spelling))
                Assert.Equal(AppleMusicClient.ProviderId, Registry.ResolveProviderId(spelling));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void EverySpellingOfAProvider_ReachesTheSameCapabilitiesAndIcon()
    {
        Spellings.Where(spelling => IsProviderId(spelling) && Registry.TryGet(spelling, out _)).Sample(spelling =>
        {
            var canonical = Registry.ResolveProviderId(spelling);
            Assert.Equal(canonical, Registry.GetRequired(spelling).Id);
            foreach (var kind in Enum.GetValues<ProviderCapabilityKind>())
            {
                Registry.TryGetCapability<IProviderCapability>(spelling, kind, out var viaSpelling);
                Registry.TryGetCapability<IProviderCapability>(canonical, kind, out var viaCanonical);
                Assert.Same(viaCanonical, viaSpelling);
            }

            Assert.Equal(ProviderArtworkResolver.Brand(canonical), ProviderArtworkResolver.Brand(spelling));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void ExternalItemIds_RoundTripForEveryProviderAndExternalId()
    {
        var externalIds = Gen.Frequency<string>(
            (4, Gen.Char["ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"].Array[1, 40]
                .Select(characters => new string(characters))),
            (1, Gen.OneOf("song-1", "x-song-y", "a-album-b", "PLx-artist-1", "-playlist-9", "1-song-2-album-3")));
        Gen.Select(Spellings.Where(IsProviderId), Gen.OneOf("song", "album", "artist", "playlist"), externalIds)
            .Sample((provider, type, externalId) =>
            {
                var parsed = LocalLibraryService.ParseExternalResource($"ext-{provider}-{type}-{externalId}");
                Assert.Equal((true, provider, type, externalId), parsed);
            }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Theory]
    [InlineData("Apple_Music")]
    [InlineData("")]
    [InlineData(" deezer")]
    [InlineData("ext/../x")]
    public void ShrunkIds_ResolveToThemselves(string value)
    {
        Assert.Equal(value, Registry.ResolveProviderId(value));
    }

    [Fact]
    public void ShrunkCases_ResolveConsistently()
    {
        Assert.Equal(AppleMusicClient.ProviderId, Registry.ResolveProviderId("apple-music"));
        Assert.Equal("applemusic", ProviderArtworkResolver.Brand("apple-music"));
        Assert.Equal((true, "deezer", "album", "x-song-1"), LocalLibraryService.ParseExternalResource("ext-deezer-album-x-song-1"));
    }

    private static bool IsProviderId(string value) => value.Length is > 0 and <= 100 &&
        System.Text.RegularExpressions.Regex.IsMatch(value, "^[a-z0-9]+(?:-[a-z0-9]+)*$");

    public sealed class HostFixture : IDisposable
    {
        private readonly RegistryHost _host = new();

        public IProviderRegistry Registry => _host.Services.GetRequiredService<IProviderRegistry>();

        public void Dispose() => _host.Dispose();
    }

    private sealed class RegistryHost : WebApplicationFactory<Program>
    {
        private readonly SqliteTestDatabase _database =
            Task.Run(() => SqliteTestDatabase.CreateConfiguredBackendAsync("Jellyfin")).GetAwaiter().GetResult();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var data = _database.StorageOptions.DataDirectory;
            builder.UseEnvironment("Testing");
            builder.UseSetting("Storage:DataDirectory", data);
            builder.UseSetting("Backend:Type", "Jellyfin");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Backend:Type"] = "Jellyfin",
                    ["SpotifyApi:Enabled"] = "false",
                    ["SpotifyImport:Enabled"] = "false",
                    ["Extensions:Directory"] = Path.Combine(data, "extensions"),
                    ["Cache:GenreDirectory"] = Path.Combine(data, "genres")
                }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, TestRateLimiterCleanup>();
                services.RemoveAll<IHostedService>();
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing || !Directory.Exists(_database.StorageOptions.DataDirectory)) return;
            _database.ClearHostPool();
            _database.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
