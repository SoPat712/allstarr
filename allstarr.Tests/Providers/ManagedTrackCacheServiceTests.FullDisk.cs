using System.Net;
using allstarr.Core.Playback;
using allstarr.Models.Domain;
using allstarr.Services.Local;
using Moq;

namespace allstarr.Tests;

public sealed partial class ManagedTrackCacheServiceTests
{
    // The disk holding the cache filling up mid-song is this server's problem. It must read as local capacity, and the
    // service the song came from must not be marked failing or paused for it.
    [Fact]
    public async Task FullDiskWhileCaching_IsLocalCapacityAndNeverBlamesTheService()
    {
        var root = CreateRoot();
        try
        {
            var local = new Mock<ILocalLibraryService>(MockBehavior.Strict);
            var service = CreateService(root, "Cache", local.Object);
            service.OpenCacheOutput = path => new FullDiskStream(path);
            using var response = Response(HttpStatusCode.OK, Enumerable.Range(0, 64).Select(value => (byte)value).ToArray());
            var provided = ProviderStream(response);
            var blamed = false;
            provided.FileFacts.SourceFailed = () => blamed = true;

            await service.WrapAsync(provided, Context(), "deezer", "track-full-disk", headOnly: false,
                () => Task.FromResult<Song?>(null), CancellationToken.None);
            Exception? error = null;
            await using (var stream = await response.Content.ReadAsStreamAsync())
            {
                try
                {
                    var buffer = new byte[64];
                    while (await stream.ReadAsync(buffer) > 0) { }
                }
                catch (Exception caught) { error = caught; }
            }
            await service.DisposeAsync();

            Assert.NotNull(error);
            Assert.True(LocalCapacityException.IsLocal(error), error.GetType().Name + ": " + error.Message);
            Assert.False(blamed);
            Assert.Empty(Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : []);
            local.VerifyNoOtherCalls();
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private sealed class FullDiskStream(string path) : FileStream(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("No space left on device", 28));
    }
}
