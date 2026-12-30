using allstarr.Providers.Contracts;
using allstarr.Core.Protocols;
using Microsoft.Win32.SafeHandles;

namespace allstarr.Core.Playback;

// An MP4 song is streamed in small pieces and rewritten once it is complete, so that apps can seek in the saved copy. The
// two are different files byte for byte. An app that began the song on the streamed one and asks for the rest later gets it
// from that one, for as long as a song and a pause usually last; a play that starts afterwards gets the saved copy.
public sealed partial class ManagedTrackCacheService
{
    private static readonly TimeSpan StreamedCopyLifetime = TimeSpan.FromMinutes(30);
    private const long StreamedCopyBytes = 256L * 1024 * 1024;
    private readonly List<StreamedCopy> streamedCopies = [];

    private sealed class StreamedCopy(PlaybackFileFacts served, SafeFileHandle file, long length, ProviderMediaFormat media)
    {
        // The list holds a copy as one user, every reader as another; the last one closes the file.
        private int users = 1;
        public PlaybackFileFacts Served => served;
        public SafeFileHandle File => file;
        public long Length => length;
        public ProviderMediaFormat Media => media;
        public ITimer? Expiry { get; set; }
        public void Use() => Interlocked.Increment(ref users);
        public void Release() { if (Interlocked.Decrement(ref users) == 0) file.Dispose(); }
    }

    /// <summary>Keeps the streamed bytes readable after their file is deleted; the disk gets the space back with the last reader.</summary>
    private void KeepStreamed(PlaybackFileFacts served, string path, ProviderMediaFormat media)
    {
        SafeFileHandle file;
        try { file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        var copy = new StreamedCopy(served, file, RandomAccess.GetLength(file), media);
        lock (streamedCopies)
        {
            streamedCopies.Add(copy);
            copy.Expiry = clock.CreateTimer(_ => DropStreamed(copy), null, StreamedCopyLifetime, Timeout.InfiniteTimeSpan);
            while (shutdown.IsCancellationRequested && streamedCopies.Count > 0 ||
                streamedCopies.Sum(item => item.Length) > StreamedCopyBytes) DropStreamed(streamedCopies[0]);
        }
    }

    /// <summary>The streamed bytes a listener's song began with, while they are still kept.</summary>
    internal ProtocolProviderStream? OpenStreamed(PlaybackStreamSource served)
    {
        lock (streamedCopies)
        {
            if (served.FileFacts is not { } facts || streamedCopies.Find(item => ReferenceEquals(item.Served, facts)) is not { } copy) return null;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new StreamedCopyReader(copy)) };
            response.Content.Headers.ContentLength = copy.Length;
            response.Content.Headers.ContentType = new(copy.Media.MimeType);
            return new(response, CacheLease(copy.Media, true), served.ProviderId, served.ExternalId, served.AccountId, IsCached: true,
                EffectiveQuality: served.SourceQuality, ServingAccountRevision: served.AccountRevision)
            { FileFacts = facts };
        }
    }

    private void DropStreamed(StreamedCopy copy)
    {
        lock (streamedCopies) if (!streamedCopies.Remove(copy)) return;
        copy.Expiry?.Dispose();
        copy.Release();
    }

    private void DropAllStreamed()
    {
        lock (streamedCopies) while (streamedCopies.Count > 0) DropStreamed(streamedCopies[0]);
    }

    /// <summary>Reads a copy at its own position.</summary>
    private sealed class StreamedCopyReader : Stream
    {
        private readonly StreamedCopy copy;
        private int disposed;

        public StreamedCopyReader(StreamedCopy copy)
        {
            this.copy = copy;
            copy.Use();
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => copy.Length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Advance(RandomAccess.Read(copy.File, buffer.AsSpan(offset, count), Position));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Advance(await RandomAccess.ReadAsync(copy.File, buffer, Position, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => copy.Length + offset
        };

        private int Advance(int read) { Position += read; return read; }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) copy.Release();
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
