using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Services.Local;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed partial class ManagedTrackCacheServiceTests
{
    [Fact]
    public async Task UpgradedLayout_CachesPlayedSongsInTheDataFolderNotTheDownloadMount()
    {
        var root = CreateRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(downloads);
            string? registeredPath = null;
            var local = new Mock<ILocalLibraryService>(MockBehavior.Strict);
            local.Setup(item => item.GetLocalPathForExternalSongAsync(
                    It.IsAny<DownloadedSongMappingScope>(), "artistgrid", "track-1"))
                .ReturnsAsync(() => registeredPath);
            local.Setup(item => item.RegisterDownloadedSongAsync(
                    It.IsAny<DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
                .Callback<DownloadedSongMappingScope, Song, string>((_, _, path) => registeredPath = path)
                .Returns(Task.CompletedTask);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Library:DownloadPath"] = Path.Combine(downloads, "Allstarr"),
                    ["Storage:DataDirectory"] = data,
                    ["Storage:LegacyLayout"] = "true"
                })
                .Build();
            await using var service = new ManagedTrackCacheService(configuration,
                Options.Create(new SubsonicSettings { StorageMode = StorageMode.Cache }), local.Object,
                NullLogger<ManagedTrackCacheService>.Instance, audioVerifier: FixtureAudioVerifier.Instance);
            var bytes = "fixture-audio"u8.ToArray();
            using var response = Response(HttpStatusCode.OK, bytes);
            var media = new ProviderMediaFormat("audio/flac", "flac", "flac");
            var stream = new ProtocolProviderStream(response,
                new("direct", new Uri("https://media.example.test/track"), DateTimeOffset.UtcNow.AddMinutes(1),
                    true, true, media, ProviderStreamRetryBehavior.DoNotRetry), "artistgrid", "track-1");
            await service.WrapAsync(stream, Context(), "artistgrid", "track-1", false,
                () => Task.FromResult<Song?>(new Song { Title = "Track", Artist = "Artist" }), CancellationToken.None);
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());

            Assert.StartsWith(Path.Combine(data, "cache", "audio") + Path.DirectorySeparatorChar, registeredPath, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(downloads, "*", SearchOption.AllDirectories));
            var cached = await service.TryOpenAsync(new("artistgrid", ProviderResourceKind.Track, "track-1"),
                new DownloadedSongMappingScope(null, ProviderAudioQuality.Any), CancellationToken.None);
            Assert.NotNull(cached);
            using var replay = cached.Response;
            Assert.True(cached.IsCached);
            Assert.Equal(bytes, await replay.Content.ReadAsByteArrayAsync());
        }
        finally { DeleteRoot(root); }
    }
}
